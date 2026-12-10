using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Http;

internal enum HeaderWireOpKind : byte
{
    Remove = 1,
    Set = 2,
    Append = 3,
}

internal struct HeaderWireOp
{
    public HeaderWireOpKind Kind;
    public string Name;
    public string? Value;
}

/// <summary>
///     Bounded header edit log. Up to <see cref="MaxOps"/> collapsed operations splice into the
///     original header bytes. Past the cap, <see cref="Overflow"/> is set and
///     <see cref="Write"/> rewrites the header block from the parsed lines instead of splicing.
/// </summary>
internal struct HeaderWirePatch
{
    public const int MaxOps = 8;

    private HeaderWireOp _0, _1, _2, _3, _4, _5, _6, _7;
    private List<HeaderWireOp>? _overflow;

    public int Count { get; private set; }
    public bool Overflow { get; private set; }
    public string? MethodOverride;
    public string? TargetOverride;
    public string? VersionOverride;

    public readonly bool HasLineOverride =>
        MethodOverride != null || TargetOverride != null || VersionOverride != null;

    public readonly bool IsEmpty => Count == 0 && !HasLineOverride && !Overflow;

    public readonly bool HasRemoveOrSet
    {
        get
        {
            for (var i = 0; i < Count; i++)
            {
                var kind = OpAt(i).Kind;
                if (kind is HeaderWireOpKind.Remove or HeaderWireOpKind.Set)
                    return true;
            }

            return false;
        }
    }

    public bool TryRemove(string name) => TryAdd(HeaderWireOpKind.Remove, name, null);

    public bool TrySet(string name, string value) => TryAdd(HeaderWireOpKind.Set, name, value);

    public bool TryAppend(string name, string value) => TryAdd(HeaderWireOpKind.Append, name, value);

    public readonly bool Contains(string name)
    {
        for (var i = 0; i < Count; i++)
        {
            if (NameEquals(OpAt(i).Name, name))
                return true;
        }

        return false;
    }

    public void Drop(string name)
    {
        if (_overflow != null)
        {
            for (var i = _overflow.Count - 1; i >= 0; i--)
            {
                if (NameEquals(_overflow[i].Name, name))
                    _overflow.RemoveAt(i);
            }

            Count = _overflow.Count;
            return;
        }

        var kept = 0;
        HeaderWireOp k0 = default, k1 = default, k2 = default, k3 = default, k4 = default, k5 = default, k6 = default, k7 = default;
        for (var i = 0; i < Count; i++)
        {
            var op = OpAt(i);
            if (NameEquals(op.Name, name))
                continue;
            switch (kept++)
            {
                case 0: k0 = op; break;
                case 1: k1 = op; break;
                case 2: k2 = op; break;
                case 3: k3 = op; break;
                case 4: k4 = op; break;
                case 5: k5 = op; break;
                case 6: k6 = op; break;
                default: k7 = op; break;
            }
        }

        _0 = k0; _1 = k1; _2 = k2; _3 = k3; _4 = k4; _5 = k5; _6 = k6; _7 = k7;
        Count = kept;
    }

    public readonly HeaderWireOp OpAt(int index)
    {
        if (_overflow != null)
            return _overflow[index];

        return index switch
        {
            0 => _0,
            1 => _1,
            2 => _2,
            3 => _3,
            4 => _4,
            5 => _5,
            6 => _6,
            _ => _7,
        };
    }

    /// <summary>
    ///     Writes the start line, untouched header spans, patched lines, the blank line, and the body.
    ///     Returns the byte count, or -1 when <paramref name="destination"/> is too small or a line cannot be encoded.
    /// </summary>
    public readonly int Write(
        Span<byte> destination,
        ReadOnlySpan<byte> message,
        int headLength,
        ReadOnlySpan<byte> bodyTail,
        int bodyLength,
        int bodyInBuffer)
    {
        if (headLength < 0 || headLength > message.Length)
            return -1;

        return Overflow
            ? WriteRebuilt(destination, message, headLength, bodyTail, bodyLength, bodyInBuffer)
            : WriteSpliced(destination, message, headLength, bodyTail, bodyLength, bodyInBuffer);
    }

    public readonly int EstimateExtra()
    {
        var extra = 64;
        if (MethodOverride != null)
            extra += MethodOverride.Length;
        if (TargetOverride != null)
            extra += TargetOverride.Length;
        if (VersionOverride != null)
            extra += VersionOverride.Length;
        for (var i = 0; i < Count; i++)
        {
            var op = OpAt(i);
            extra += op.Name.Length + (op.Value?.Length ?? 0) + 8;
        }

        return extra;
    }

    private bool TryAdd(HeaderWireOpKind kind, string name, string? value)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        for (var i = 0; i < Count; i++)
        {
            var existing = OpAt(i);
            if (!NameEquals(existing.Name, name))
                continue;

            var collapsed = Collapse(existing, kind, value);
            Assign(i, collapsed);
            return true;
        }

        var added = new HeaderWireOp { Kind = kind, Name = name, Value = value };
        if (Count >= MaxOps || Overflow)
        {
            OverflowOnto(added);
            return false;
        }

        Assign(Count, added);
        Count++;
        return true;
    }

    private void OverflowOnto(HeaderWireOp added)
    {
        if (_overflow == null)
        {
            var migrated = new List<HeaderWireOp>(MaxOps + 4);
            for (var i = 0; i < Count; i++)
                migrated.Add(OpAt(i));
            _overflow = migrated;
        }

        _overflow.Add(added);
        Count = _overflow.Count;
        Overflow = true;
    }

    private void Assign(int index, HeaderWireOp op)
    {
        if (_overflow != null)
        {
            _overflow[index] = op;
            return;
        }

        switch (index)
        {
            case 0: _0 = op; break;
            case 1: _1 = op; break;
            case 2: _2 = op; break;
            case 3: _3 = op; break;
            case 4: _4 = op; break;
            case 5: _5 = op; break;
            case 6: _6 = op; break;
            default: _7 = op; break;
        }
    }

    private static HeaderWireOp Collapse(HeaderWireOp existing, HeaderWireOpKind kind, string? value)
    {
        if (kind == HeaderWireOpKind.Remove)
            return new HeaderWireOp { Kind = HeaderWireOpKind.Remove, Name = existing.Name };

        if (kind == HeaderWireOpKind.Set)
            return new HeaderWireOp { Kind = HeaderWireOpKind.Set, Name = existing.Name, Value = value };

        if (existing.Kind == HeaderWireOpKind.Remove)
            return new HeaderWireOp { Kind = HeaderWireOpKind.Set, Name = existing.Name, Value = value };

        var joined = string.IsNullOrEmpty(existing.Value) ? value : existing.Value + ", " + value;
        var kept = existing.Kind == HeaderWireOpKind.Set ? HeaderWireOpKind.Set : HeaderWireOpKind.Append;
        return new HeaderWireOp { Kind = kept, Name = existing.Name, Value = joined };
    }

    private readonly int WriteSpliced(
        Span<byte> destination,
        ReadOnlySpan<byte> message,
        int headLength,
        ReadOnlySpan<byte> bodyTail,
        int bodyLength,
        int bodyInBuffer)
    {
        var lineEnd = message.IndexOf("\r\n"u8);
        if (lineEnd < 0 || lineEnd >= headLength)
            return -1;

        var written = WriteStartLine(destination, message.Slice(0, lineEnd));
        if (written < 0)
            return -1;

        var headerEnd = headLength - 2;
        var pos = lineEnd + 2;
        var copyFrom = pos;
        string?[]? captured = null;
        while (pos < headerEnd && pos < message.Length)
        {
            var next = message.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                break;

            var line = message.Slice(pos, next);
            if (Match(line, out var opIndex, out var capture))
            {
                if (pos > copyFrom)
                {
                    if (!CopyTo(destination, ref written, message.Slice(copyFrom, pos - copyFrom)))
                        return -1;
                }

                if (capture)
                {
                    captured ??= new string?[Count];
                    var text = Latin1(HeaderValue(line));
                    var prior = captured[opIndex];
                    captured[opIndex] = prior == null ? text : prior + ", " + text;
                }

                pos += next + 2;
                copyFrom = pos;
                continue;
            }

            pos += next + 2;
        }

        if (copyFrom < headerEnd && copyFrom < message.Length)
        {
            var tail = Math.Min(headerEnd, message.Length) - copyFrom;
            if (tail > 0 && !CopyTo(destination, ref written, message.Slice(copyFrom, tail)))
                return -1;
        }

        if (!WriteOps(destination, ref written, captured))
            return -1;

        if (written + 2 > destination.Length)
            return -1;
        destination[written++] = (byte)'\r';
        destination[written++] = (byte)'\n';
        return AppendBody(destination, written, message, headLength, bodyTail, bodyLength, bodyInBuffer);
    }

    private readonly int WriteRebuilt(
        Span<byte> destination,
        ReadOnlySpan<byte> message,
        int headLength,
        ReadOnlySpan<byte> bodyTail,
        int bodyLength,
        int bodyInBuffer)
    {
        var lineEnd = message.IndexOf("\r\n"u8);
        if (lineEnd < 0 || lineEnd >= headLength)
            return -1;

        var written = WriteStartLine(destination, message.Slice(0, lineEnd));
        if (written < 0)
            return -1;

        var headerEnd = headLength - 2;
        var pos = lineEnd + 2;
        string?[]? captured = null;
        var kept = new List<(int Start, int Length)>();
        while (pos < headerEnd && pos < message.Length)
        {
            var next = message.Slice(pos).IndexOf("\r\n"u8);
            if (next < 0)
                break;

            var line = message.Slice(pos, next);
            if (Match(line, out var opIndex, out var capture))
            {
                if (capture)
                {
                    captured ??= new string?[Count];
                    var text = Latin1(HeaderValue(line));
                    var prior = captured[opIndex];
                    captured[opIndex] = prior == null ? text : prior + ", " + text;
                }
            }
            else
            {
                kept.Add((pos, next + 2));
            }

            pos += next + 2;
        }

        foreach (var (start, length) in kept)
        {
            if (!CopyTo(destination, ref written, message.Slice(start, length)))
                return -1;
        }

        if (!WriteOps(destination, ref written, captured))
            return -1;
        if (written + 2 > destination.Length)
            return -1;
        destination[written++] = (byte)'\r';
        destination[written++] = (byte)'\n';
        return AppendBody(destination, written, message, headLength, bodyTail, bodyLength, bodyInBuffer);
    }

    private readonly bool Match(ReadOnlySpan<byte> line, out int opIndex, out bool capture)
    {
        opIndex = -1;
        capture = false;
        if (!TryHeaderName(line, out var name))
            return false;

        for (var i = 0; i < Count; i++)
        {
            var op = OpAt(i);
            if (!NameEqualsAscii(name, op.Name))
                continue;

            if (op.Kind == HeaderWireOpKind.Append && NameEquals(op.Name, "Set-Cookie"))
            {
                opIndex = i;
                return false;
            }

            opIndex = i;
            capture = op.Kind == HeaderWireOpKind.Append;
            return true;
        }

        return false;
    }

    private readonly bool WriteOps(Span<byte> destination, ref int written, string?[]? captured)
    {
        for (var i = 0; i < Count; i++)
        {
            var op = OpAt(i);
            if (op.Kind == HeaderWireOpKind.Remove)
                continue;

            var value = op.Value ?? string.Empty;
            if (op.Kind == HeaderWireOpKind.Append)
            {
                var existing = captured?[i];
                if (!string.IsNullOrEmpty(existing))
                    value = existing + ", " + value;
            }

            if (!WriteHeaderLine(destination, ref written, op.Name, value))
                return false;
        }

        return true;
    }

    private readonly int WriteStartLine(Span<byte> destination, ReadOnlySpan<byte> line)
    {
        if (!HasLineOverride)
        {
            if (line.Length + 2 > destination.Length)
                return -1;
            line.CopyTo(destination);
            destination[line.Length] = (byte)'\r';
            destination[line.Length + 1] = (byte)'\n';
            return line.Length + 2;
        }

        var sp1 = line.IndexOf((byte)' ');
        var second = sp1 < 0 ? -1 : line.Slice(sp1 + 1).IndexOf((byte)' ');
        var sp2 = second < 0 ? -1 : second + sp1 + 1;
        var method = MethodOverride != null
            ? MethodOverride
            : sp1 > 0 ? Latin1(line.Slice(0, sp1)) : Latin1(line);
        string target;
        string version;
        if (sp1 > 0 && sp2 > sp1)
        {
            target = TargetOverride ?? Latin1(line.Slice(sp1 + 1, sp2 - sp1 - 1));
            version = VersionOverride ?? Latin1(line.Slice(sp2 + 1));
        }
        else
        {
            target = TargetOverride ?? "/";
            version = VersionOverride ?? "HTTP/1.1";
        }

        var written = 0;
        if (!WriteAscii(destination, ref written, method)
            || !WriteByte(destination, ref written, (byte)' ')
            || !WriteAscii(destination, ref written, target)
            || !WriteByte(destination, ref written, (byte)' ')
            || !WriteAscii(destination, ref written, version)
            || !WriteByte(destination, ref written, (byte)'\r')
            || !WriteByte(destination, ref written, (byte)'\n'))
            return -1;

        return written;
    }

    private static int AppendBody(
        Span<byte> destination,
        int written,
        ReadOnlySpan<byte> message,
        int headLength,
        ReadOnlySpan<byte> bodyTail,
        int bodyLength,
        int bodyInBuffer)
    {
        if (bodyInBuffer > 0)
        {
            if (written + bodyInBuffer > destination.Length || headLength + bodyInBuffer > message.Length)
                return -1;
            message.Slice(headLength, bodyInBuffer).CopyTo(destination.Slice(written));
            written += bodyInBuffer;
        }

        if (!bodyTail.IsEmpty)
        {
            var tailCount = Math.Min(bodyTail.Length, Math.Max(0, bodyLength - bodyInBuffer));
            if (written + tailCount > destination.Length)
                return -1;
            bodyTail.Slice(0, tailCount).CopyTo(destination.Slice(written));
            written += tailCount;
        }

        return written;
    }

    private static bool WriteHeaderLine(Span<byte> destination, ref int written, string name, string value)
    {
        return WriteAscii(destination, ref written, name)
               && WriteAscii(destination, ref written, ": ")
               && WriteAscii(destination, ref written, value)
               && WriteByte(destination, ref written, (byte)'\r')
               && WriteByte(destination, ref written, (byte)'\n');
    }

    private static bool WriteAscii(Span<byte> destination, ref int written, string value)
    {
        if (written + value.Length > destination.Length)
            return false;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch > 255)
                return false;
            destination[written++] = (byte)ch;
        }

        return true;
    }

    private static bool WriteByte(Span<byte> destination, ref int written, byte value)
    {
        if (written >= destination.Length)
            return false;
        destination[written++] = value;
        return true;
    }

    private static bool CopyTo(Span<byte> destination, ref int written, ReadOnlySpan<byte> source)
    {
        if (written + source.Length > destination.Length)
            return false;
        source.CopyTo(destination.Slice(written));
        written += source.Length;
        return true;
    }

    private static bool TryHeaderName(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> name)
    {
        var colon = line.IndexOf((byte)':');
        if (colon <= 0)
        {
            name = default;
            return false;
        }

        name = line.Slice(0, colon);
        return true;
    }

    private static ReadOnlySpan<byte> HeaderValue(ReadOnlySpan<byte> line)
    {
        var colon = line.IndexOf((byte)':');
        if (colon < 0 || colon + 1 >= line.Length)
            return default;
        var raw = line.Slice(colon + 1);
        var start = 0;
        while (start < raw.Length && (raw[start] == (byte)' ' || raw[start] == (byte)'\t'))
            start++;
        var end = raw.Length;
        while (end > start && (raw[end - 1] == (byte)' ' || raw[end - 1] == (byte)'\t'))
            end--;
        return raw.Slice(start, end - start);
    }

    private static string Latin1(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return string.Empty;
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
            chars[i] = (char)bytes[i];
        return new string(chars);
    }

    private static bool NameEquals(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static bool NameEqualsAscii(ReadOnlySpan<byte> ascii, string text)
    {
        if (ascii.Length != text.Length)
            return false;
        for (var i = 0; i < ascii.Length; i++)
        {
            var a = ascii[i];
            var b = (byte)text[i];
            if ((uint)(a - (byte)'A') <= 25)
                a = (byte)(a + 32);
            if ((uint)(b - (byte)'A') <= 25)
                b = (byte)(b + 32);
            if (a != b)
                return false;
        }

        return true;
    }
}
