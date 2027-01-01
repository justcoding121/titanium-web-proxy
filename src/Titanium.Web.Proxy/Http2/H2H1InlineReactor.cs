using System;
using System.Net;
using System.Threading;
using Titanium.Quic.UdpOffload;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.Http2;

/// <summary>
///     Owns the epoll loops for the inline H2→H1c shards of one listener. It mirrors the H1 handoff reactor:
///     connections are offered round-robin to a shard, and each shard thread polls its epoll set and dial deadlines
///     without blocking or awaiting.
/// </summary>
internal sealed class H2H1InlineReactor
{
    private readonly H1InlineEndpoint endpoint;
    private readonly Shard[] shards;
    private int nextShard = -1;
    private int stop;

    private H2H1InlineReactor(ProxyServer server, H1InlineEndpoint endpoint, IPAddress originAddress, int originPort,
        int shardCount, string? originHost, bool originTls, bool originHttp2)
    {
        this.endpoint = endpoint;
        var address = new byte[H1InlineNative.SockAddrInBytes];
        H1InlineNative.WriteAddress(address, originAddress, originPort);
        shards = new Shard[shardCount];
        for (var i = 0; i < shardCount; i++)
        {
            shards[i] = new Shard(this, server, endpoint, address, i, originHost, originPort, originTls, originHttp2);
        }
    }

    internal H1InlineEndpoint EndPoint => endpoint;

    internal int ShardCount => shards.Length;

    internal static H2H1InlineReactor? TryStart(ProxyServer server, H1InlineEndpoint endpoint,
        IPAddress originAddress, int originPort, int shardCount, string? originHost = null, bool originTls = false, bool originHttp2 = false)
    {
        if (!OperatingSystem.IsLinux() || shardCount <= 0)
        {
            return null;
        }

        var reactor = new H2H1InlineReactor(server, endpoint, originAddress, originPort, shardCount, originHost,
            originTls, originHttp2);
        for (var i = 0; i < reactor.shards.Length; i++)
        {
            if (!reactor.shards[i].TryCreate())
            {
                for (var j = 0; j <= i; j++)
                {
                    reactor.shards[j].DisposeResources();
                }

                return null;
            }
        }

        foreach (var shard in reactor.shards)
        {
            shard.StartThread();
        }

        return reactor;
    }

    internal bool OfferTls(int clientDescriptor, H1InlineTlsHandoff handoff)
    {
        if (Volatile.Read(ref stop) != 0)
        {
            return false;
        }

        var server = shards[0].Server;
        if (!server.TryAdmitInlineClient(endpoint.EndPoint))
        {
            return false;
        }

        var next = (uint)Interlocked.Increment(ref nextShard);
        var shard = shards[(int)(next % (uint)shards.Length)];
        if (!shard.OfferTls(clientDescriptor, handoff))
        {
            server.ReleaseInlineClient(endpoint.EndPoint);
            return false;
        }

        return true;
    }

    internal void BeginDrain()
    {
        foreach (var shard in shards)
        {
            shard.Wake();
        }
    }

    internal void Stop()
    {
        if (Interlocked.Exchange(ref stop, 1) != 0)
        {
            return;
        }

        foreach (var shard in shards)
        {
            shard.Wake();
        }

        foreach (var shard in shards)
        {
            shard.JoinThread();
        }
    }

    private sealed class Shard
    {
        private const int PollCeilingMilliseconds = 50;
        private readonly H2H1InlineReactor reactor;
        private readonly H2H1InlineLinuxShardOps ops;
        private readonly H2H1InlineShard shard;
        private readonly byte[] events = new byte[LinuxEpollNative.WaitSlots * LinuxEpollNative.EventStride];
        private Thread? thread;
        private int disposed;

        internal Shard(H2H1InlineReactor reactor, ProxyServer server, H1InlineEndpoint endpoint,
            byte[] originAddress, int index, string? originHost, int originPort, bool originTls, bool originHttp2)
        {
            this.reactor = reactor;
            Server = server;
            Index = index;
            ops = new H2H1InlineLinuxShardOps();
            var dialer = originTls
                ? new ProxyServerOriginTlsDialer(server, endpoint.EndPoint,
                    originHost ?? endpoint.EndPoint.ForwardHost ?? string.Empty, originPort)
                : null;
            var hostText = originHost ?? endpoint.EndPoint.ForwardHost ?? string.Empty;
            if (originHttp2)
            {
                shard = new H2H1InlineShard(
                    ops,
                    originAddress,
                    connectTimeoutMilliseconds: H1InlineEndpoint.ResolveConnectTimeoutMilliseconds(server.ConnectTimeOutSeconds),
                    onConnectionClosed: () => server.ReleaseInlineClient(endpoint.EndPoint),
                    originLegFactory: descriptor => new H2H2InlineOriginLeg(descriptor, ops, server, hostText, endpoint.EndPoint));
            }
            else
            {
                shard = new H2H1InlineShard(
                    ops,
                    originAddress,
                    connectTimeoutMilliseconds: H1InlineEndpoint.ResolveConnectTimeoutMilliseconds(server.ConnectTimeOutSeconds),
                    onConnectionClosed: () => server.ReleaseInlineClient(endpoint.EndPoint),
                    originTls: originTls,
                    originTlsDialer: dialer);
            }
        }

        internal ProxyServer Server { get; }

        internal int Index { get; }

        internal bool TryCreate()
        {
            if (ops.EpollDescriptor < 0)
            {
                DisposeResources();
                return false;
            }

            return true;
        }

        internal bool OfferTls(int clientDescriptor, H1InlineTlsHandoff handoff) =>
            Volatile.Read(ref disposed) == 0 && shard.OfferTls(clientDescriptor, handoff);

        internal void StartThread()
        {
            thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "titanium-inline-h2-" + Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            thread.Start();
        }

        internal void JoinThread()
        {
            var current = thread;
            if (current is null || current == Thread.CurrentThread)
            {
                return;
            }

            current.Join(H1InlineReactor.Shard.JoinTimeoutMilliseconds);
        }

        internal void Wake() => shard.Wake();

        internal void DisposeResources()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            shard.Dispose();
            ops.Dispose();
        }

        private void Loop()
        {
            try
            {
                while (Volatile.Read(ref reactor.stop) == 0)
                {
                    var now = Environment.TickCount64;
                    var timeout = shard.WaitTimeoutMilliseconds(now, PollCeilingMilliseconds);
                    var count = ops.Wait(events, LinuxEpollNative.WaitSlots, timeout);
                    for (var i = 0; i < count; i++)
                    {
                        var slot = events.AsSpan(i * LinuxEpollNative.EventStride, LinuxEpollNative.EventStride);
                        var descriptor = (int)LinuxEpollNative.ReadData(slot);
                        var mask = LinuxEpollNative.ReadEvents(slot);
                        var read = (mask & (LinuxEpollNative.EpollIn | LinuxEpollNative.EpollErr | LinuxEpollNative.EpollHup)) != 0;
                        var write = (mask & LinuxEpollNative.EpollOut) != 0;
                        shard.Dispatch(descriptor, read, write);
                    }

                    shard.SweepDeadlines(Environment.TickCount64);
                    shard.ProcessOriginTlsCompletions();
                }
            }
            catch (Exception)
            {
                // A shard failure disposes its resources below; the listener keeps its other shards.
            }
            finally
            {
                DisposeResources();
            }
        }
    }
}
