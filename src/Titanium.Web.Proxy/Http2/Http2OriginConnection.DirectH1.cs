using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Streams;

namespace Titanium.Web.Proxy.Http2;

internal readonly struct DirectH1Send
{
    internal bool UsedWire { get; init; }
    internal byte[]? Wire { get; init; }
    internal int WireLength { get; init; }
    internal Http2OriginExchange? Exchange { get; init; }
    internal List<(int Code, HeaderCollection Headers)>? Interims { get; init; }
    internal int Status { get; init; }
    internal bool CloseAfter { get; init; }
}

internal sealed partial class Http2OriginConnection
{
    /// <summary>Warm H1 wire exchanges that skipped <see cref="Request"/> and <see cref="PendingStream"/>.</summary>
    internal static long DirectH1Sends;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<DirectH1Send> SendDirectH1Async(
        ReadOnlyMemory<byte> message,
        H1FlatRequestHead head,
        int bodyLength,
        bool https,
        ReadOnlyMemory<byte> authorityFallback,
        CancellationToken cancellationToken)
    {
        if (!IsUsable)
            throw new Http2OriginGoAwayException("The origin h2 connection is no longer usable.");

        Touch();
        AcquireLease();
        var pending = DirectH1PendingStream.Rent();
        pending.Prepare(head.IsHead, clientClose: head.CloseAfter);
        var streamId = 0;
        var opened = false;
        var registeredFailed = false;
        var gateHeld = false;
        SemaphoreSlim? gate = null;
        byte[]? heldBody = null;
        try
        {
            await initialSettingsReceived.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            gate = concurrencyGate ?? throw new InvalidOperationException("Origin settings were never processed.");
            if (!gate.Wait(0, CancellationToken.None))
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateHeld = true;

            var frameHeader = encodeFrameHeader ??= new Http2FrameHeader();
            var frameHeaderBuffer = encodeFrameHeaderBuffer;
            var headersEnd = bodyLength <= 0;
            await WaitWriteLockAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                streamId = Interlocked.Add(ref lastStreamId, 2);
                if (goingAway && streamId > goAwayLastStreamId)
                    throw new Http2OriginGoAwayException(
                        $"The origin sent GOAWAY before stream {streamId} could be opened; it was never processed.");

                RegisterDirect(streamId, pending);
                sendFlow.RegisterStream(streamId);
                opened = true;
                if (faulted)
                    throw new Http2OriginGoAwayException("The origin h2 connection is no longer usable.");
                frameHeader.StreamId = streamId;
                Http2Helper.EnqueueDirectRequest(originSettings, frameHeader, frameHeaderBuffer, streamId, headersEnd,
                    Writer, message, head, https, authorityFallback);
                if (bodyLength > 0 && sendFlow.TryReserve(streamId, bodyLength))
                {
                    Http2Helper.EnqueueDataFrames(Writer, streamId, message.Slice(head.HeadLength, bodyLength),
                        endStream: true, SafeMaxFrameSize);
                    headersEnd = true;
                    Interlocked.Increment(ref CoalescedBodySends);
                }
                else if (bodyLength > 0)
                {
                    heldBody = Http2WireBufferPool.Shared.Rent(bodyLength);
                    message.Span.Slice(head.HeadLength, bodyLength).CopyTo(heldBody);
                }
            }
            finally
            {
                writeLock.Release();
            }

            if (heldBody != null)
            {
                await EnqueueDataWithFlowAsync(streamId, heldBody.AsMemory(0, bodyLength), endStream: true,
                    cancellationToken).ConfigureAwait(false);
            }

            await pending.WaitAsync().ConfigureAwait(false);
            Interlocked.Increment(ref DirectH1Sends);
            var interims = pending.CopyInterims();
            if (pending.UseWire)
            {
                var wire = pending.DetachWire(out var length);
                return new DirectH1Send
                {
                    UsedWire = true,
                    Wire = wire,
                    WireLength = length,
                    Interims = interims,
                    Status = pending.Status,
                    CloseAfter = pending.CloseAfter || head.CloseAfter,
                };
            }

            var exchange = pending.BuildExchange();
            return new DirectH1Send
            {
                UsedWire = false,
                Exchange = exchange,
                Interims = interims,
                Status = exchange.Response.StatusCode,
                CloseAfter = pending.CloseAfter || head.CloseAfter,
            };
        }
        catch
        {
            if (opened)
            {
                ReleaseDirect(streamId);
                registeredFailed = true;
            }

            pending.Fail(new IOException("The direct HTTP/2 origin exchange failed."));
            throw;
        }
        finally
        {
            if (heldBody != null && !registeredFailed)
                Http2WireBufferPool.Shared.Return(heldBody);
            if (gateHeld)
                gate!.Release();
            if (!registeredFailed)
                pending.Return();
            ReleaseLease();
        }
    }

    private void RegisterDirect(int streamId, DirectH1PendingStream pending)
    {
        // Allocated lazily: the H1→H2 direct path is the only user, so connections that never take
        // it pay nothing for this table.
        var table = directTable;
        if (table == null)
        {
            var created = new StreamSlotTable<DirectH1PendingStream>();
            table = Interlocked.CompareExchange(ref directTable, created, null) ?? created;
        }

        if (!table.TryAdd(streamId, pending))
            throw new InvalidOperationException($"HTTP/2 stream {streamId} is already registered on this origin connection.");
        Interlocked.Increment(ref activeStreamCount);
    }

    private bool TryGetDirect(int streamId, out DirectH1PendingStream pending)
    {
        var table = directTable;
        if (table != null && table.TryGet(streamId, out var found))
        {
            pending = found;
            return true;
        }

        pending = null!;
        return false;
    }

    private bool TryUnregisterDirect(int streamId, out DirectH1PendingStream? pending)
    {
        var table = directTable;
        if (table == null)
        {
            pending = null;
            return false;
        }

        if (!table.TryRemove(streamId, out pending))
            return false;
        Interlocked.Decrement(ref activeStreamCount);
        return true;
    }

    private void ReleaseDirect(int streamId)
    {
        if (TryUnregisterDirect(streamId, out _))
            sendFlow.RemoveStream(streamId);
    }

    private void DecodeDirectHeaders(int streamId, DirectH1PendingStream pending, ReadOnlySpan<byte> compressed, bool endStream)
    {
        try
        {
            decoder ??= new Hpack.Decoder(maxDecodedHeaderListBytes, 4096);
            decoder.Decode(compressed, pending);
            if (decoder.EndHeaderBlock())
            {
                pending.Fail(new ProxyHttpException(
                    "Origin HTTP/2 header list exceeded maxDecodedHeaderListBytes.", null, null));
                ReleaseDirect(streamId);
                return;
            }
        }
        catch (Exception ex)
        {
            Fail(new ProxyHttpException("Failed to decode HTTP/2 headers from the origin.", ex, null));
            return;
        }

        pending.FinishHeaders(endStream);
        if (endStream || pending.Fallback && pending.SawTrailers)
            ReleaseDirect(streamId);
    }

    private void FailDirectAbove(int lastId, Http2ErrorCode errorCode)
    {
        var table = directTable;
        if (table == null)
            return;
        foreach (var (sid, _) in table.SnapshotEntries())
        {
            if (sid <= lastId)
                continue;
            if (TryUnregisterDirect(sid, out var removed) && removed != null)
            {
                removed.Fail(new Http2OriginGoAwayException(
                    $"The origin sent GOAWAY ({errorCode}) before stream {sid} was processed; it is safe to retry."));
            }
        }
    }

    private void FailAllDirect(Exception ex)
    {
        var table = directTable;
        if (table == null)
            return;
        var drained = table.DrainAll();
        if (drained.Count == 0)
            return;
        Interlocked.Add(ref activeStreamCount, -drained.Count);
        foreach (var pending in drained)
            pending.Fail(ex);
    }

    internal static byte[] AuthorityBytes(string host, int port, bool https)
    {
        var standard = https ? port == 443 : port == 80;
        return standard
            ? Encoding.ASCII.GetBytes(host)
            : Encoding.ASCII.GetBytes($"{host}:{port}");
    }
}
