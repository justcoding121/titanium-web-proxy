using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Http3;
using Decoder = Titanium.Web.Proxy.Http2.Hpack.Decoder;
using Titanium.Web.Proxy.Http3.Qpack;

namespace Titanium.Web.Proxy.Http2;

internal sealed partial class Http2OriginConnection
{
    /// <summary>
    ///     Sends <paramref name="request"/> and captures the origin response as QPACK plus a body,
    ///     without building a <see cref="Response"/>. <paramref name="mark"/> flips once the HEADERS
    ///     frame has been queued so a later failure does not replay a non-idempotent write.
    /// </summary>
    internal async Task<H3H2DirectResult> SendDirectQpackAsync(
        Request request,
        HeaderWirePatch responsePatch,
        H3SessionlessDispatch.OriginWriteMark mark,
        CancellationToken cancellationToken)
    {
        if (!IsUsable)
            throw new Http2OriginGoAwayException("The origin h2 connection is no longer usable.");

        Touch();
        AcquireLease();
        var leaseOwned = true;
        var gateHeld = false;
        SemaphoreSlim? gate = null;
        try
        {
            await initialSettingsReceived.Task.WaitAsync(cancellationToken);
            gate = concurrencyGate ?? throw new InvalidOperationException("Origin settings were never processed.");
            // The take and the flag sit in this try. The outer finally releases whenever gateHeld is still set,
            // including when the pending stream fails to construct or a later await throws.
            if (gate.Wait(0, CancellationToken.None))
                gateHeld = true;
            else
            {
                await gate.WaitAsync(cancellationToken);
                gateHeld = true;
            }

            var pending = new PendingStream(createInterimChannel: false)
            {
                QpackCapture = new H3H2QpackCapture(),
                DirectResponsePatch = responsePatch,
                DirectNoBody = request.Method == "HEAD",
            };
            var streamId = 0;
            var opened = false;
            var handed = false;
            byte[]? bufferedBody = null;
            var coalesced = false;
            try
            {
                var enqueueTrailers = request.HasTrailingHeaders && request.TrailingHeaders.Any();
                if (request.HasBody)
                {
                    var body = request.CompressBodyAndUpdateContentLength();
                    bufferedBody = request.IsBodyRead ? body : null;
                }

                await WaitWriteLockAsync(cancellationToken);
                try
                {
                    streamId = Interlocked.Add(ref lastStreamId, 2);
                    if (goingAway && streamId > goAwayLastStreamId)
                    {
                        throw new Http2OriginGoAwayException(
                            $"The origin sent GOAWAY before stream {streamId} could be opened; it was never processed.");
                    }

                    pending.AttachCredit(this, streamId);
                    RegisterOpenedStream(streamId, pending);
                    sendFlow.RegisterStream(streamId);
                    opened = true;
                    if (faulted)
                        throw new Http2OriginGoAwayException("The origin h2 connection is no longer usable.");
                    var frameHeader = encodeFrameHeader ??= new Http2FrameHeader();
                    frameHeader.StreamId = streamId;
                    var headersEndStream = bufferedBody == null && !enqueueTrailers;
                    Http2Helper.EnqueueHeader(originSettings, frameHeader, encodeFrameHeaderBuffer, request,
                        headersEndStream, Writer, encoderAlreadyExclusive: true);
                    mark.Written = true;
                    if (bufferedBody is { Length: > 0 } && !enqueueTrailers
                        && sendFlow.TryReserve(streamId, bufferedBody.Length))
                    {
                        Http2Helper.EnqueueDataFrames(Writer, streamId, bufferedBody, endStream: true, SafeMaxFrameSize);
                        coalesced = true;
                        Interlocked.Increment(ref CoalescedBodySends);
                    }
                }
                finally
                {
                    writeLock.Release();
                }

                if (bufferedBody != null && !coalesced)
                {
                    await EnqueueDataWithFlowAsync(streamId, bufferedBody, endStream: !enqueueTrailers,
                        cancellationToken);
                }

                if (enqueueTrailers)
                {
                    await WaitWriteLockAsync(cancellationToken);
                    try
                    {
                        var frameHeader = encodeFrameHeader ??= new Http2FrameHeader { StreamId = streamId };
                        frameHeader.StreamId = streamId;
                        Http2Helper.EnqueueTrailer(originSettings, frameHeader, encodeFrameHeaderBuffer, streamId,
                            request.TrailingHeaders, true, Writer);
                    }
                    finally
                    {
                        writeLock.Release();
                    }
                }
            }
            catch (Exception) when (opened)
            {
                TryUnregisterStream(streamId, out _);
                pending.Dispose();
                sendFlow.RemoveStream(streamId);
                throw;
            }
            finally
            {
                if (!opened)
                    pending.Dispose();
            }

            try
            {
                var result = await CollectDirectAsync(pending, cancellationToken);
                if (result.StreamBody != null)
                {
                    handed = true;
                    leaseOwned = false;
                    var copy = result.StreamBody;
                    var trailers = result.TrailersAfterBody;
                    var released = 0;
                    result.StreamBody = copy;
                    result.TrailersAfterBody = async ct =>
                    {
                        if (Interlocked.Exchange(ref released, 1) != 0)
                            return null;

                        try
                        {
                            return trailers == null ? null : await trailers(ct);
                        }
                        finally
                        {
                            TryUnregisterStream(streamId, out _);
                            pending.Dispose();
                            sendFlow.RemoveStream(streamId);
                            gate!.Release();
                            ReleaseLease();
                        }
                    };
                    // The trailer callback now owns the slot. Clearing the flag keeps the outer finally from releasing twice.
                    gateHeld = false;
                }

                return result;
            }
            finally
            {
                if (!handed)
                {
                    TryUnregisterStream(streamId, out _);
                    pending.Dispose();
                    sendFlow.RemoveStream(streamId);
                }
            }
        }
        finally
        {
            if (gateHeld)
                gate!.Release();
            if (leaseOwned)
                ReleaseLease();
        }
    }

    private void ProcessDirectQpackBlock(int streamId, PendingStream pending, ReadOnlySpan<byte> compressed, bool endStream)
    {
        var capture = pending.QpackCapture ?? throw new InvalidOperationException("Direct QPACK capture is missing.");
        capture.Begin(pending.DirectHeadersFinished ? default : pending.DirectResponsePatch);
        try
        {
            decoder ??= new Decoder(maxDecodedHeaderListBytes, 4096);
            decoder.Decode(compressed, capture);
            if (decoder.EndHeaderBlock())
            {
                capture.Abandon();
                FailStream(streamId, new ProxyHttpException(
                    "Origin HTTP/2 header list exceeded maxDecodedHeaderListBytes.", null, null));
                return;
            }
        }
        catch (Exception ex)
        {
            capture.Abandon();
            Fail(new ProxyHttpException("Failed to decode HTTP/2 headers from the origin.", ex, null));
            return;
        }

        capture.Finish();
        if (!pending.DirectHeadersFinished)
            AcceptDirectHeaders(streamId, pending, capture, endStream);
        else
        {
            pending.DirectTrailerQpack = capture.Block;
            if (endStream)
                CompleteStream(streamId);
        }
    }

    private void AcceptDirectHeaders(int streamId, PendingStream pending, H3H2QpackCapture capture, bool endStream)
    {
        if (capture.IsInterim)
            return;

        pending.DirectHeadersFinished = true;
        pending.DirectStatus = capture.StatusCode == 0 ? 502 : capture.StatusCode;
        pending.DirectContentLength = capture.ContentLength;
        pending.DirectQpackBlock = capture.Block;
        var noBody = pending.DirectNoBody
                     || pending.DirectStatus is 204 or 304
                     || capture.ContentLength == 0
                     || endStream && capture.ContentLength < 0;
        if (!noBody && pending.PrepareInlineBodyForLength(capture.ContentLength) && !endStream)
            return;

        if (!noBody && capture.ContentLength > PendingStream.InlineBodyThresholdBytes)
            pending.PipedContentLength = capture.ContentLength;

        pending.HeadersReceived.TrySetResult(true);
        if (endStream)
            CompleteStream(streamId);
    }

    private static async Task<H3H2DirectResult> CollectDirectAsync(PendingStream pending, CancellationToken cancellationToken)
    {
        // Headers usually land before the caller collects. Skip Task.WaitAsync's per-request
        // CancellationPromise on that fast path; otherwise register the token against the TCS directly.
        var headersTask = pending.HeadersReceived.Task;
        if (!headersTask.IsCompletedSuccessfully)
        {
            if (!cancellationToken.CanBeCanceled)
            {
                await headersTask.ConfigureAwait(false);
            }
            else
            {
                using var registration = cancellationToken.UnsafeRegister(
                    static (state, ct) => ((PendingStream)state!).CancelHeaders(ct), pending);
                await headersTask.ConfigureAwait(false);
            }
        }

        var status = pending.DirectStatus == 0 ? 502 : pending.DirectStatus;
        var qpack = pending.DirectQpackBlock ?? QpackEncoder.Encode(
            [(":status", Titanium.Http3.QpackEncoder.StatusCodeToString(status))]);
        var noBody = pending.DirectNoBody || status is 204 or 304 || pending.DirectContentLength == 0;
        if (noBody)
        {
            return new H3H2DirectResult
            {
                StatusCode = status,
                QpackHeaders = qpack,
                Interims = pending.QpackCapture?.Interims,
                TrailerQpack = pending.DirectTrailerQpack,
            };
        }

        if (pending.InlineBody != null || pending.DirectContentLength is >= 0 and <= PendingStream.InlineBodyThresholdBytes)
        {
            if (!pending.IsInboundComplete)
                await ((IOriginTrailerSource)pending).WhenInboundCompleteAsync(cancellationToken);
            var body = pending.TakeInlineBody();
            return new H3H2DirectResult
            {
                StatusCode = status,
                QpackHeaders = qpack,
                Body = body,
                BodyLength = body.Length,
                Interims = pending.QpackCapture?.Interims,
                TrailerQpack = pending.DirectTrailerQpack,
            };
        }

        var pipe = pending.EnsureBodyPipe();
        return new H3H2DirectResult
        {
            StatusCode = status,
            QpackHeaders = qpack,
            Interims = pending.QpackCapture?.Interims,
            StreamBody = (dest, ct) => pipe.CopyToAsync(dest, ct),
            TrailersAfterBody = async ct =>
            {
                await ((IOriginTrailerSource)pending).WhenInboundCompleteAsync(ct);
                return pending.DirectTrailerQpack;
            },
        };
    }
}
