using System;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http2.Hpack;
using Titanium.Web.Proxy.Http3.Qpack;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     HPACK response listener that writes a QPACK block directly. Used by the H3→H2 reverse
///     fast path so a <see cref="Response"/> and <see cref="HeaderCollection"/> are not built.
/// </summary>
internal sealed class H3H2QpackCapture : IHeaderListener
{
    /// <inheritdoc />
    public bool RetainsHeaderBuffers => false;
    public int StatusCode { get; private set; }
    public long ContentLength { get; private set; } = -1;
    public bool IsInterim { get; private set; }
    public bool IsTrailer { get; private set; }
    public byte[]? Block { get; private set; }
    public List<byte[]>? Interims { get; private set; }

    private HeaderWirePatch _patch;
    private bool[]? _used;
    private bool _sawStatus;
    private bool _sawContentLength;
    private List<(string Name, string Value)>? _loose;
    private Titanium.Http3.QpackEncoder.ResponseBlockBuilder? _builder;

    /// <summary>Bounded shared pool of captures; the H3→H2 fast path rents one per request.</summary>
    private const int PoolCap = 64;
    private static readonly ConcurrentStack<H3H2QpackCapture> Pool = new();
    private static int _poolCount;

    /// <summary>Test hook: captures currently parked in the shared pool.</summary>
    internal static int PooledCount => Volatile.Read(ref _poolCount);

    internal static H3H2QpackCapture Rent()
    {
        if (Pool.TryPop(out var capture))
        {
            Interlocked.Decrement(ref _poolCount);
            return capture;
        }

        return new H3H2QpackCapture();
    }

    /// <summary>Resets every per-request field and returns the capture to the bounded pool.</summary>
    internal void Return()
    {
        Reset();
        if (Interlocked.Increment(ref _poolCount) <= PoolCap)
        {
            Pool.Push(this);
        }
        else
        {
            Interlocked.Decrement(ref _poolCount);
        }
    }

    private void Reset()
    {
        _builder?.Dispose();
        _builder = null;
        _patch = default;
        _used = null;
        _sawStatus = false;
        _sawContentLength = false;
        _loose = null;
        StatusCode = 0;
        ContentLength = -1;
        IsInterim = false;
        IsTrailer = false;
        Block = null;
        Interims = null;
    }

    public void Begin(HeaderWirePatch patch)
    {
        Abandon();
        _patch = patch;
        _used = patch.Count > 0 ? new bool[patch.Count] : null;
        _sawStatus = false;
        _sawContentLength = false;
        StatusCode = 0;
        ContentLength = -1;
        IsInterim = false;
        IsTrailer = false;
        _loose = null;
        Block = null;
    }

    public void AddHeader(ByteString name, ByteString value, bool sensitive)
    {
        _ = sensitive;
        var n = name.Span;
        var v = value.Span;
        if (n.IsEmpty || n[0] == (byte)':')
        {
            if (n.SequenceEqual(":status"u8)
                && Utf8Parser.TryParse(v, out int code, out var used)
                && used == v.Length)
            {
                _sawStatus = true;
                StatusCode = code;
                IsInterim = code is >= 100 and <= 199;
            }

            return;
        }

        if (HasUpper(n) || IsForbidden(n))
            return;

        if (!_sawStatus || IsInterim)
        {
            if (!_sawStatus)
                IsTrailer = true;
            AddLoose(n, v);
            return;
        }

        if (TryConsumePatch(n, v))
            return;

        NoteLength(n, v);
        EnsureBuilder().AddHeader(Ascii(n), v);
    }

    public void Finish()
    {
        if (IsInterim || IsTrailer || !_sawStatus)
        {
            if (IsTrailer || !_sawStatus)
            {
                Block = _loose is { Count: > 0 } ? QpackEncoder.Encode(_loose) : null;
            }
            else
            {
                var interim = new List<(string, string)>((_loose?.Count ?? 0) + 1)
                {
                    (":status", StatusCode.ToString(CultureInfo.InvariantCulture)),
                };
                if (_loose != null)
                    interim.AddRange(_loose);
                Block = QpackEncoder.Encode(interim);
                Interims ??= new List<byte[]>(1);
                Interims.Add(Block);
            }

            return;
        }

        var builder = EnsureBuilder();
        AppendUnseen(builder);
        Block = builder.Finish();
        builder.Dispose();
        _builder = null;
    }

    public void Abandon()
    {
        _builder?.Dispose();
        _builder = null;
    }

    private Titanium.Http3.QpackEncoder.ResponseBlockBuilder EnsureBuilder() =>
        _builder ??= QpackEncoder.RentResponseBlockBuilder(StatusCode == 0 ? 502 : StatusCode, context: null);

    private void AddLoose(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        _loose ??= new List<(string, string)>(4);
        _loose.Add((Ascii(name), Encoding.ASCII.GetString(value)));
    }

    private bool TryConsumePatch(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (_used == null)
            return false;

        for (var i = 0; i < _patch.Count && i < _used.Length; i++)
        {
            var op = _patch.OpAt(i);
            if (_used[i] || !NameEquals(name, op.Name))
                continue;

            _used[i] = true;
            if (op.Kind == HeaderWireOpKind.Remove)
                return true;

            if (op.Kind == HeaderWireOpKind.Set)
            {
                if (!string.IsNullOrEmpty(op.Value))
                {
                    NoteLength(name, op.Value);
                    EnsureBuilder().AddHeader(Ascii(name), op.Value);
                }

                return true;
            }

            NoteLength(name, value);
            EnsureBuilder().AddHeader(Ascii(name), value);
            if (op.Kind == HeaderWireOpKind.Append && !string.IsNullOrEmpty(op.Value))
                EnsureBuilder().AddHeader(Ascii(name), op.Value);
            return true;
        }

        return false;
    }

    private void AppendUnseen(Titanium.Http3.QpackEncoder.ResponseBlockBuilder builder)
    {
        if (_used == null)
            return;

        for (var i = 0; i < _patch.Count && i < _used.Length; i++)
        {
            if (_used[i])
                continue;
            var op = _patch.OpAt(i);
            if (op.Kind == HeaderWireOpKind.Remove || string.IsNullOrEmpty(op.Value))
                continue;
            if (op.Kind is not (HeaderWireOpKind.Set or HeaderWireOpKind.Append))
                continue;
            builder.AddHeader(Lower(op.Name), op.Value);
        }
    }

    private void NoteLength(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        if (_sawContentLength || !name.SequenceEqual("content-length"u8))
            return;
        if (!Utf8Parser.TryParse(value, out long parsed, out var used) || used != value.Length || parsed < 0)
            return;
        _sawContentLength = true;
        ContentLength = parsed;
    }

    private void NoteLength(ReadOnlySpan<byte> name, string value)
    {
        if (_sawContentLength || !name.SequenceEqual("content-length"u8))
            return;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            return;
        _sawContentLength = true;
        ContentLength = parsed;
    }

    private static bool HasUpper(ReadOnlySpan<byte> name)
    {
        foreach (var b in name)
        {
            if (b is >= (byte)'A' and <= (byte)'Z')
                return true;
        }

        return false;
    }

    internal static bool IsForbidden(ReadOnlySpan<byte> name) =>
        name.SequenceEqual("connection"u8)
        || name.SequenceEqual("keep-alive"u8)
        || name.SequenceEqual("proxy-connection"u8)
        || name.SequenceEqual("transfer-encoding"u8)
        || name.SequenceEqual("upgrade"u8)
        || name.SequenceEqual("proxy-authenticate"u8)
        || name.SequenceEqual("proxy-authorization"u8)
        || name.SequenceEqual("te"u8);

    private static bool NameEquals(ReadOnlySpan<byte> lowerName, string patched)
    {
        if (lowerName.Length != patched.Length)
            return false;
        for (var i = 0; i < patched.Length; i++)
        {
            var c = patched[i];
            if (c is >= 'A' and <= 'Z')
                c = (char)(c + 32);
            if (c > 255 || lowerName[i] != (byte)c)
                return false;
        }

        return true;
    }

    private static string Ascii(ReadOnlySpan<byte> bytes) =>
        bytes.IsEmpty ? string.Empty : Encoding.ASCII.GetString(bytes);

    private static string Lower(string name)
    {
        for (var i = 0; i < name.Length; i++)
        {
            if (name[i] is >= 'A' and <= 'Z')
                return name.ToLowerInvariant();
        }

        return name;
    }
}

/// <summary>Headers and body captured without a <see cref="Response"/> graph.</summary>
internal sealed class H3H2DirectResult
{
    public int StatusCode { get; init; }
    public byte[] QpackHeaders { get; init; } = [];
    public byte[]? Body { get; init; }
    public int BodyLength { get; init; }
    public Func<Stream, CancellationToken, Task>? StreamBody { get; set; }
    public byte[]? TrailerQpack { get; init; }
    public List<byte[]>? Interims { get; init; }
    public Func<CancellationToken, Task<byte[]?>>? TrailersAfterBody { get; set; }
}
