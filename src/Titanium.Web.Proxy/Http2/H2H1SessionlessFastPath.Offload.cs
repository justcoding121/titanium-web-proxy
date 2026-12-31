using System;
using System.Collections.Concurrent;
using System.Threading;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Logging;

namespace Titanium.Web.Proxy.Http2;

internal static partial class H2H1SessionlessFastPath
{
    private const int OffloadPoolCapacity = 128;
    private static readonly ConcurrentStack<OffloadWorkItem> OffloadPool = new();
    private static int offloadPooled;
    private static long offloadedRequests;
    private static int lastOffloadedThreadId;
    private static int offloadOverrideForTests;

    /// <summary>Requests whose upstream H1 exchange was started on a worker thread.</summary>
    internal static long OffloadedRequests => Volatile.Read(ref offloadedRequests);

    internal static int LastOffloadedThreadIdForTests => Volatile.Read(ref lastOffloadedThreadId);

    /// <summary>
    ///     Test-only override: 0 uses the platform default, 1 forces the offload, -1 forces the inline path.
    /// </summary>
    internal static int OffloadOverrideForTests
    {
        get => Volatile.Read(ref offloadOverrideForTests);
        set => Volatile.Write(ref offloadOverrideForTests, value);
    }

    private static bool ShouldOffloadUpstream
    {
        get
        {
            var overrideValue = Volatile.Read(ref offloadOverrideForTests);
            if (overrideValue != 0)
                return overrideValue > 0;
            return OperatingSystem.IsMacOS();
        }
    }

    private static void QueueOffload(
        H2H1BridgeContext context,
        Http2ConnectionState connectionState,
        ILogger logger,
        ConcurrentDictionary<int, byte> syntheticStreams,
        int streamId,
        Http2StreamState state,
        in FastWork work,
        BodilessFastRunner? runner,
        CancellationToken cancellationToken)
    {
        if (OffloadPool.TryPop(out var item))
            Interlocked.Decrement(ref offloadPooled);
        else
            item = new OffloadWorkItem();

        item.Init(context, connectionState, logger, syntheticStreams, streamId, state, work, runner,
            cancellationToken);
        ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false);
    }

    private sealed class OffloadWorkItem : IThreadPoolWorkItem
    {
        private H2H1BridgeContext? context;
        private Http2ConnectionState? connectionState;
        private ILogger? logger;
        private ConcurrentDictionary<int, byte>? syntheticStreams;
        private Http2StreamState? state;
        private FastWork work;
        private BodilessFastRunner? runner;
        private CancellationToken cancellationToken;
        private int streamId;

        internal void Init(
            H2H1BridgeContext bridgeContext,
            Http2ConnectionState h2ConnectionState,
            ILogger log,
            ConcurrentDictionary<int, byte> synthetics,
            int id,
            Http2StreamState streamState,
            in FastWork streamWork,
            BodilessFastRunner? bodilessRunner,
            CancellationToken token)
        {
            context = bridgeContext;
            connectionState = h2ConnectionState;
            logger = log;
            syntheticStreams = synthetics;
            streamId = id;
            state = streamState;
            work = streamWork;
            runner = bodilessRunner;
            cancellationToken = token;
        }

        public void Execute()
        {
            var context = this.context!;
            var connectionState = this.connectionState!;
            var logger = this.logger!;
            var syntheticStreams = this.syntheticStreams!;
            var streamId = this.streamId;
            var state = this.state!;
            var work = this.work;
            var runner = this.runner;
            var cancellationToken = this.cancellationToken;
            this.context = null;
            this.connectionState = null;
            this.logger = null;
            this.syntheticStreams = null;
            this.streamId = 0;
            this.state = null;
            this.work = default;
            this.runner = null;
            this.cancellationToken = default;

            Interlocked.Increment(ref offloadedRequests);
            Volatile.Write(ref lastOffloadedThreadId, Environment.CurrentManagedThreadId);
            try
            {
                if (runner != null)
                {
                    runner.Begin(context, connectionState, logger, syntheticStreams, state, work, cancellationToken);
                    return;
                }

                connectionState.PendingSynthetics.Consume(
                    RunAsync(context, connectionState, logger, syntheticStreams, streamId, state, work,
                        cancellationToken));
            }
            catch (Exception ex)
            {
                ProxyDiagnostics.ReportCaught(logger, "HTTP/2-to-HTTP/1.1 offloaded sessionless exchange failed", ex);
            }
            finally
            {
                ReturnToPool();
            }
        }

        private void ReturnToPool()
        {
            if (Interlocked.Increment(ref offloadPooled) > OffloadPoolCapacity)
            {
                Interlocked.Decrement(ref offloadPooled);
                return;
            }

            OffloadPool.Push(this);
        }
    }
}
