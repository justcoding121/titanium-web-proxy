using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Extensions;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Ordered byte sink for one RFC 8441 h2→h1 tunnel. The HTTP/2 reader enqueues payload bytes; a single writer
///     drains them to the origin. Frames that arrive before the origin socket exists stay queued, in order, and a
///     write that is already in flight does not start a second one. The queue is bounded so a stalled origin resets
///     only this stream.
/// </summary>
internal sealed class ExtendedConnectOriginSink
{
    internal const int MaxQueued = 256;

    private readonly ConcurrentQueue<byte[]> _pending = new();
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Stream? _destination;
    private SessionEventArgs? _session;
    private CancellationToken _cancellation;
    private int _queued;
    private int _writer;
    private int _attached;
    private volatile bool _inputClosed;
    private bool _stop;

    internal Task Completed => _completed.Task;

    internal bool InputClosed => _inputClosed;

    internal void Attach(Stream destination, SessionEventArgs session, CancellationToken cancellationToken)
    {
        _destination = destination;
        _session = session;
        _cancellation = cancellationToken;
        if (cancellationToken.CanBeCanceled)
            cancellationToken.Register(static state => ((ExtendedConnectOriginSink)state!).Stop(), this);
        Volatile.Write(ref _attached, 1);
        Kick();
    }

    internal bool TryWrite(byte[] payload)
    {
        if (payload.Length == 0)
            return true;
        if (_inputClosed)
            return false;
        if (Volatile.Read(ref _queued) >= MaxQueued)
            return false;

        _pending.Enqueue(payload);
        Interlocked.Increment(ref _queued);
        if (Volatile.Read(ref _attached) == 1)
            Kick();
        return true;
    }

    internal void CompleteInput()
    {
        _inputClosed = true;
        if (Volatile.Read(ref _attached) == 1)
            Kick();
    }

    private void Stop()
    {
        _stop = true;
        _inputClosed = true;
        Kick();
    }

    private void Kick()
    {
        if (Volatile.Read(ref _attached) == 0)
            return;
        if (Interlocked.CompareExchange(ref _writer, 1, 0) != 0)
            return;
        _ = DrainAsync();
    }

    private async Task DrainAsync()
    {
        var owner = true;
        try
        {
            while (true)
            {
                while (_pending.TryDequeue(out var chunk))
                {
                    Interlocked.Decrement(ref _queued);
                    if (_stop || _destination is null)
                        continue;

                    try
                    {
                        var write = _destination.WriteAsync(chunk, _cancellation);
                        if (!write.IsCompletedSuccessfully)
                            await write.ConfigureAwait(false);
                        if (StreamExtensions.RequiresExplicitFlush(_destination))
                        {
                            var flush = _destination.FlushAsync(_cancellation);
                            if (!flush.IsCompletedSuccessfully)
                                await flush.ConfigureAwait(false);
                        }

                        _session?.OnDataSent(chunk, 0, chunk.Length);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                    {
                        _stop = true;
                        _inputClosed = true;
                        _completed.TrySetResult();
                        return;
                    }
                }

                Interlocked.Exchange(ref _writer, 0);
                owner = false;
                if (!_pending.IsEmpty && Interlocked.CompareExchange(ref _writer, 1, 0) == 0)
                {
                    owner = true;
                    continue;
                }

                if (_inputClosed && _pending.IsEmpty)
                    _completed.TrySetResult();
                else if (_inputClosed && !_pending.IsEmpty &&
                         Interlocked.CompareExchange(ref _writer, 1, 0) == 0)
                {
                    owner = true;
                    continue;
                }

                return;
            }
        }
        finally
        {
            if (owner)
                Interlocked.Exchange(ref _writer, 0);
        }
    }
}

/// <summary>Hands an extended-CONNECT DATA payload to the direct sink or the legacy channel.</summary>
internal static class ExtendedConnectIngress
{
    internal static bool TryWrite(Http2StreamState state, byte[] payload)
    {
        if (state.OriginSink is { } sink)
            return sink.TryWrite(payload);

        var channel = state.InboundTunnelChannel;
        if (channel is null)
            return false;
        return channel.Writer.TryWrite(payload) || channel.Reader.Completion.IsCompleted;
    }

    internal static bool IsClosed(Http2StreamState state)
    {
        if (state.OriginSink is { } sink)
            return sink.InputClosed;
        var channel = state.InboundTunnelChannel;
        return channel is not null && channel.Reader.Completion.IsCompleted;
    }

    internal static void Complete(Http2StreamState state)
    {
        if (state.OriginSink is { } sink)
            sink.CompleteInput();
        else
            state.InboundTunnelChannel?.Writer.TryComplete();
    }
}
