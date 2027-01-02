using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     The Darwin half of the inline relay: the <c>kevent</c> ABI the interop declares, the shard-count policy, and the
///     readiness translation, plus a live end-to-end pass over the <c>kqueue</c> shard on a macOS host.
///     <para>
///         The ABI and policy tests are unconditional. A wrong constant here is a silent wrong answer on Darwin — the
///         reactor would register the wrong filter or read the port from the wrong offset and every relay would fail at
///         run time — so the numbers the SDK actually produces are asserted rather than assumed. The live tests report
///         Inconclusive off macOS, because the backend refuses to start anywhere else.
///     </para>
/// </summary>
[TestClass]
[DoNotParallelize]
public class MacH1InlineReactorTests
{
    private static readonly int[] EvenShardCounts = new[] { 100, 100, 100, 100 };

    private static bool IsMac => OperatingSystem.IsMacOS();

    /// <summary>
    ///     <c>struct kevent</c> is 32 bytes on both arm64 and x64 Darwin, and the interop reads fields by that layout.
    ///     If the runtime ever laid the struct out differently, <c>kevent</c> would write past a field boundary and the
    ///     reactor would dispatch on a garbage identity, so the size and the offsets are asserted directly.
    /// </summary>
    [TestMethod]
    public void KeventStruct_MatchesTheDarwinAbi()
    {
        Assert.AreEqual(32, Marshal.SizeOf<MacKevent>(), "struct kevent is 32 bytes on Darwin");
        Assert.AreEqual(16, Marshal.SizeOf<MacTimespec>(), "struct timespec is two nint fields");
        Assert.AreEqual(2, Marshal.SizeOf<MacTimespec>() / IntPtr.Size, "timespec is exactly two machine words");
    }

    /// <summary>
    ///     The filter and flag values <c>sys/event.h</c> defines. These are asserted as literals on purpose: reading them
    ///     back from the same constant would prove nothing, and a host without the SDK cannot compile the header.
    /// </summary>
    [TestMethod]
    public void KeventConstants_MatchTheDarwinHeader()
    {
        var filterRead = (int)MacKqueueInterop.FilterRead;
        var filterWrite = (int)MacKqueueInterop.FilterWrite;
        var filterUser = (int)MacKqueueInterop.FilterUser;
        var flagAdd = (int)MacKqueueInterop.FlagAdd;
        var flagEnable = (int)MacKqueueInterop.FlagEnable;
        var flagDisable = (int)MacKqueueInterop.FlagDisable;
        var flagOneShot = (int)MacKqueueInterop.FlagOneShot;
        var flagClear = (int)MacKqueueInterop.FlagClear;
        var flagError = (int)MacKqueueInterop.FlagError;
        var flagEof = (int)MacKqueueInterop.FlagEof;
        var noteTrigger = MacKqueueInterop.NoteTrigger;
        var flagDelete = (int)MacKqueueInterop.FlagDelete;
        var shutWr = MacKqueueInterop.ShutWr;
        var soLinger = MacKqueueInterop.SoLinger;
        Assert.AreEqual(-1, filterRead);
        Assert.AreEqual(-2, filterWrite);
        Assert.AreEqual(-10, filterUser);
        Assert.AreEqual(0x0001, flagAdd);
        Assert.AreEqual(0x0004, flagEnable);
        Assert.AreEqual(0x0008, flagDisable);
        Assert.AreEqual(0x0010, flagOneShot);
        Assert.AreEqual(0x0020, flagClear);
        Assert.AreEqual(0x4000, flagError);
        Assert.AreEqual(0x8000, flagEof);
        Assert.AreEqual(0x01000000u, noteTrigger);
        Assert.AreEqual(0x0002, flagDelete, "EV_DELETE removes a filter from the queue");
        Assert.AreEqual(1, shutWr, "SHUT_WR sends a FIN and leaves the read side open");
        Assert.AreEqual(0x0080, soLinger, "Darwin's SO_LINGER, unlike Linux's 13");
    }

    /// <summary>
    ///     <c>Remove</c> is what makes a handoff safe on Darwin: a registered filter survives the close, and a reused
    ///     descriptor number would then be reported to the shard that used to own it. Both filters must go, and neither
    ///     an absent filter nor an unusable queue may be reported as a failure.
    /// </summary>
    [TestMethod]
    public void Remove_DropsBothFiltersAndToleratesAbsentOnes()
    {
        if (!IsMac)
        {
            Assert.Inconclusive("The Darwin queue calls only run on macOS.");
            return;
        }

        var queue = MacKqueueInterop.Kqueue();
        Assert.IsTrue(queue >= 0, "a kqueue must be creatable");
        try
        {
            var listener = MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0);
            Assert.IsTrue(listener >= 0);
            try
            {
                Assert.AreEqual(0, MacKqueueInterop.AddRead(queue, listener), "the read filter registers");

                // A one-shot write filter may or may not exist; either way the remove has to succeed, because ENOENT is
                // the end state this call wants rather than a failure.
                MacKqueueInterop.AddWrite(queue, listener);
                Assert.IsTrue(MacKqueueInterop.Remove(queue, listener), "removing both filters succeeds");

                // Removing again exercises the ENOENT arm on both filters.
                Assert.IsTrue(MacKqueueInterop.Remove(queue, listener),
                    "removing filters the kernel already dropped is not a failure");
            }
            finally
            {
                MacKqueueInterop.Close(listener);
            }
        }
        finally
        {
            MacKqueueInterop.Close(queue);
        }

        Assert.IsFalse(MacKqueueInterop.Remove(-1, 3), "an unusable queue is refused rather than attempted");
        Assert.IsFalse(MacKqueueInterop.Remove(queue, -1), "a negative descriptor is refused rather than attempted");
    }

    /// <summary>
    ///     The refusal path's two new socket calls, asserted against a real descriptor: a linger the kernel accepts, and a
    ///     half-close after which the peer reads a FIN rather than an error.
    /// </summary>
    [TestMethod]
    public void SetLingerAndShutdown_HalfCloseARealLoopbackPair()
    {
        if (!IsMac)
        {
            Assert.Inconclusive("The Darwin socket calls only run on macOS.");
            return;
        }

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(IPAddress.Loopback, port);
            using var server = listener.AcceptTcpClient();
            Assert.IsTrue(connect.Wait(TimeSpan.FromSeconds(5)), "the loopback connect completes");

            var descriptor = (int)server.Client.Handle;
            Assert.IsTrue(MacKqueueInterop.SetLinger(descriptor, 1), "the kernel accepts SO_LINGER");

            Assert.AreEqual(0, MacKqueueInterop.Shutdown(descriptor, MacKqueueInterop.ShutWr),
                "the write side shuts so the peer sees a FIN");

            // The peer's read completes with zero bytes: a FIN, not a reset.
            var read = client.GetStream().Read(new byte[8], 0, 8);
            Assert.AreEqual(0, read, "a half-close surfaces as a zero-byte read");

            // Shutting an already-shut side is not fatal; it is the same half-closed state.
            _ = MacKqueueInterop.Shutdown(descriptor, MacKqueueInterop.ShutWr);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    ///     The socket-level values Darwin differs on. <c>SOL_SOCKET</c> being <c>0xFFFF</c> rather than 1 is the classic
    ///     porting error: passing 1 sets an unrelated option and silently leaves <c>SO_REUSEPORT</c> unset, which turns
    ///     eight shards into eight binds racing for one port.
    /// </summary>
    [TestMethod]
    public void SocketConstants_MatchTheDarwinHeader()
    {
        var solSocket = MacKqueueInterop.SolSocket;
        var soReuseAddr = MacKqueueInterop.SoReuseAddr;
        var soReusePort = MacKqueueInterop.SoReusePort;
        var soNoSigPipe = MacKqueueInterop.SoNoSigPipe;
        var fionBio = MacKqueueInterop.FionBio;
        var msgDontWait = MacKqueueInterop.MsgDontWait;
        var msgPeek = MacKqueueInterop.MsgPeek;
        var sockAddrInBytes = MacKqueueInterop.SockAddrInBytes;
        Assert.AreEqual(0xFFFF, solSocket);
        Assert.AreEqual(0x0004, soReuseAddr);
        Assert.AreEqual(0x0200, soReusePort);
        Assert.AreEqual(0x1022, soNoSigPipe);
        Assert.AreEqual(0x8004667eu, fionBio);
        Assert.AreEqual(0x0080, msgDontWait);
        Assert.AreEqual(0x0002, msgPeek);
        Assert.AreEqual(16, sockAddrInBytes);
    }

    /// <summary>
    ///     <c>SetNonBlocking</c> must actually apply the flag. This is a regression test for a silent Darwin failure:
    ///     <c>fcntl(fd, F_SETFL, O_NONBLOCK)</c> returns 0 through a fixed-arity import on Apple arm64 — because
    ///     <c>fcntl</c> is variadic and its arguments go on the stack — while leaving the descriptor blocking. Every
    ///     shard then froze inside its accept loop after the first client, which looked exactly like a slow reactor.
    ///     The assertion is behavioural: a non-blocking socket with nothing pending must report <c>EAGAIN</c> at once.
    /// </summary>
    [TestMethod]
    public void SetNonBlocking_ActuallyMakesTheDescriptorNonBlocking()
    {
        if (!IsMac)
        {
            Assert.Inconclusive("The Darwin socket calls only run on macOS.");
            return;
        }

        var listener = MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0);
        Assert.IsTrue(listener >= 0, "a socket must be creatable");

        try
        {
            var address = new byte[MacKqueueInterop.SockAddrInBytes];
            MacKqueueInterop.WriteAddress(address, IPAddress.Loopback, 0);
            Assert.AreEqual(0, MacKqueueInterop.Bind(listener, ref address[0], MacKqueueInterop.SockAddrInBytes));
            Assert.AreEqual(0, MacKqueueInterop.Listen(listener, 16));

            Assert.IsTrue(MacKqueueInterop.SetNonBlocking(listener),
                "the kernel must accept FIONBIO, otherwise the shard accept loop blocks");

            // With no pending connection, accept must fail immediately rather than block. On a host where the flag
            // silently did not apply, this call never returns and the test times out instead of reporting a number.
            // The error is read on the same thread that made the call, because errno is thread-local.
            var result = -2;
            var error = 0;
            var accept = Task.Run(() =>
            {
                result = MacKqueueInterop.Accept(listener, 0, 0);
                error = Marshal.GetLastPInvokeError();
            });
            Assert.IsTrue(accept.Wait(TimeSpan.FromSeconds(5)),
                "accept must return at once on a non-blocking listener; a timeout means the flag was not applied");
            Assert.AreEqual(-1, result, "a non-blocking accept with no pending client fails");
            Assert.AreEqual(MacKqueueInterop.EAgain, error, "the failure must be EAGAIN, not a blocking wait");
        }
        finally
        {
            MacKqueueInterop.Close(listener);
        }
    }

    /// <summary>
    ///     Darwin's <c>sockaddr_in</c> starts with an explicit length byte, so the family sits at offset one. Every bind
    ///     and connect the reactor makes goes through this encoder; a one-byte shift would make the kernel read the
    ///     family as the length and refuse the call.
    /// </summary>
    [TestMethod]
    public void WriteAddress_EncodesDarwinSockaddrIn()
    {
        Span<byte> address = stackalloc byte[MacKqueueInterop.SockAddrInBytes];
        MacKqueueInterop.WriteAddress(address, IPAddress.Parse("127.0.0.1"), 8080);

        Assert.AreEqual(16, address[0], "sin_len is the struct size");
        Assert.AreEqual(2, address[1], "sin_family is AF_INET");
        Assert.AreEqual(0x1F, address[2], "sin_port high byte is network order");
        Assert.AreEqual(0x90, address[3], "sin_port low byte is network order");
        CollectionAssert.AreEqual(new byte[] { 127, 0, 0, 1 }, address[4..8].ToArray());
        CollectionAssert.AreEqual(new byte[8], address[8..].ToArray(), "the tail is padding");
    }

    /// <summary>A non-loopback address keeps the same shape, because the reactor also dials a LAN origin.</summary>
    [TestMethod]
    public void WriteAddress_EncodesANonLoopbackOrigin()
    {
        Span<byte> address = stackalloc byte[MacKqueueInterop.SockAddrInBytes];
        MacKqueueInterop.WriteAddress(address, IPAddress.Parse("10.1.2.3"), 443);

        CollectionAssert.AreEqual(new byte[] { 10, 1, 2, 3 }, address[4..8].ToArray());
        Assert.AreEqual(0x01, address[2]);
        Assert.AreEqual(0xBB, address[3]);
    }

    /// <summary>
    ///     Reading the bound port back is how an ephemeral listener (port 0) becomes one port for every shard. The
    ///     offset is the same one <see cref="MacKqueueInterop.WriteAddress" /> writes, checked in both directions.
    /// </summary>
    [TestMethod]
    public void ParsePort_ReadsTheNetworkOrderField()
    {
        Assert.AreEqual(0, MacKqueueInterop.ParsePort(ReadOnlySpan<byte>.Empty), "a short address reports no port");
        Assert.AreEqual(0, MacKqueueInterop.ParsePort(new byte[3]));

        Span<byte> address = stackalloc byte[MacKqueueInterop.SockAddrInBytes];
        MacKqueueInterop.WriteAddress(address, IPAddress.Loopback, 65535);
        Assert.AreEqual(65535, MacKqueueInterop.ParsePort(address));

        MacKqueueInterop.WriteAddress(address, IPAddress.Loopback, 1);
        Assert.AreEqual(1, MacKqueueInterop.ParsePort(address));

        MacKqueueInterop.WriteAddress(address, IPAddress.Loopback, 0);
        Assert.AreEqual(0, MacKqueueInterop.ParsePort(address), "an unbound ephemeral listener reads as zero");
    }

    /// <summary>
    ///     Shard count follows the physical core count, because an SMT sibling pair shares one core's caches: a shard
    ///     per logical processor would put two shards on the same silicon and gain nothing.
    /// </summary>
    [TestMethod]
    public void ShardCountFor_PrefersPhysicalCoresAndFallsBackToLogical()
    {
        Assert.AreEqual(4, MacH1InlineReactor.ShardCountFor(8, 4), "an SMT host halves to its physical cores");
        Assert.AreEqual(4, MacH1InlineReactor.ShardCountFor(4, 4), "a host with no SMT keeps every processor");
        Assert.AreEqual(3, MacH1InlineReactor.ShardCountFor(3, 8),
            "a physical count above the logical count cannot add shards");
        Assert.AreEqual(8, MacH1InlineReactor.ShardCountFor(8, 0),
            "a host that will not report physical cores falls back to the logical count");
        Assert.AreEqual(1, MacH1InlineReactor.ShardCountFor(1, 0));
    }

    /// <summary>An impossible logical count yields one shard rather than zero, which would start nothing.</summary>
    [TestMethod]
    public void ShardCountFor_NeverReturnsZero()
    {
        Assert.AreEqual(1, MacH1InlineReactor.ShardCountFor(0, 0));
        Assert.AreEqual(1, MacH1InlineReactor.ShardCountFor(-4, 8));
        Assert.AreEqual(1, MacH1InlineReactor.ShardCountFor(0, 8));
    }

    /// <summary>
    ///     The recommended count is bounded by <see cref="MacH1InlineReactor.MaxShards" /> whatever the host reports, and
    ///     the override exists so the count can be measured on a real workload instead of assumed.
    /// </summary>
    [TestMethod]
    public void RecommendedShardCount_IsBoundedAndHonorsTheOverride()
    {
        var previous = Environment.GetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable, null);
            var natural = MacH1InlineReactor.RecommendedShardCount();
            Assert.IsTrue(natural >= 1 && natural <= MacH1InlineReactor.MaxShards,
                $"the default shard count stays between one and {MacH1InlineReactor.MaxShards}, saw {natural}");

            Environment.SetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable, "5");
            Assert.AreEqual(5, MacH1InlineReactor.RecommendedShardCount());

            Environment.SetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable, "0");
            Assert.IsTrue(MacH1InlineReactor.RecommendedShardCount() >= 1,
                "an invalid override falls back to the host policy, never to zero shards");

            Environment.SetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable, "many");
            Assert.IsTrue(MacH1InlineReactor.RecommendedShardCount() >= 1,
                "unparseable input falls back to the host policy");
        }
        finally
        {
            Environment.SetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable, previous);
        }
    }

    /// <summary>The reactor refuses to start anywhere but Darwin, so no other host can bind its listener by accident.</summary>
    [TestMethod]
    public void TryStart_RefusesAHostThatIsNotDarwin()
    {
        if (IsMac)
        {
            Assert.Inconclusive("This asserts the refusal, which only a non-Darwin host can reach.");
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        Assert.IsNull(MacH1InlineReactor.TryStart(server, endpoint, 4),
            "a non-Darwin host must not start kqueue shards");
        Assert.AreEqual(0, MacH1InlineReactor.RunningThreads, "a refused start leaves no thread behind");
    }

    /// <summary>A zero or negative shard count is refused rather than starting a reactor that serves nothing.</summary>
    [TestMethod]
    public void TryStart_RefusesAZeroShardCount()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        Assert.IsNull(MacH1InlineReactor.TryStart(server, endpoint, 0));
        Assert.IsNull(MacH1InlineReactor.TryStart(server, endpoint, -1));
    }

    /// <summary>
    ///     The endpoint adopts the port the first shard bound, so an ephemeral listener stays one port. Adopting the same
    ///     port again is a no-op rather than a second rewrite.
    /// </summary>
    [TestMethod]
    public void Endpoint_AdoptsTheBoundPortOnce()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        endpoint.AdoptPort(0);
        Assert.AreEqual(0, endPoint.Port, "a zero port is not an adopted port");

        endpoint.AdoptPort(43210);
        Assert.AreEqual(43210, endPoint.Port);
        Assert.AreEqual(43210, MacKqueueInterop.ParsePort(endpoint.ListenAddress),
            "the listen address follows the adopted port, so every shard binds the same one");

        endpoint.AdoptPort(43210);
        Assert.AreEqual(43210, MacKqueueInterop.ParsePort(endpoint.ListenAddress));
    }

    /// <summary>
    ///     The lane re-check is what stops a listener relaying verbatim after its configuration changed to require a
    ///     rewrite. A handler added after start takes the listener off the inline path.
    /// </summary>
    [TestMethod]
    public void Endpoint_LaneStopsApplyingAfterAHandlerIsAdded()
    {
        if (!IsMac && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Eligibility requires an inline host.");
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        Assert.IsTrue(H1FlatWireRelay.TryGetInlineRelayLane(server, endPoint, out var lane));
        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080, lane);
        Assert.IsTrue(endpoint.LaneStillApplies(), "an unchanged listener keeps its lane");

        server.BeforeRequest += static (_, _) => Task.CompletedTask;
        Assert.IsFalse(endpoint.LaneStillApplies(), "a handler must send this listener to the session path");
    }

    private const string PingRequest = "GET /ping HTTP/1.1\r\nHost: h\r\n\r\n";

    private const string PingResponse =
        "HTTP/1.1 200 OK\r\nContent-Length: 4\r\n\r\nping";

    /// <summary>
    ///     A keep-alive client over the <c>kqueue</c> shard. This is the steady-state path the whole change exists for:
    ///     four exchanges on one connection, no handoff, and the origin reached exactly once per exchange.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task KeepAlive_ServesSeveralExchangesOverKqueue()
    {
        if (!RequireMacHost())
        {
            return;
        }

        await using var origin = await TestOrigin.Start(PingResponse);
        using var proxy = StartInline(origin.Port);
        MacH1InlineReactor.ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        for (var i = 0; i < 4; i++)
        {
            await WriteAsync(stream, PingRequest);
            var response = await ReadHeadAndBodyAsync(stream, 4);

            // The helper returns the status line plus every header, so the assertion is on the status line rather
            // than on the whole head: a keep-alive response legitimately carries Content-Length.
            StringAssert.StartsWith(response.Head, "HTTP/1.1 200 OK", $"exchange {i}");
            Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body), $"exchange {i}");
        }

        Assert.IsTrue(await WaitFor(() => MacH1InlineReactor.Exchanges, 4),
            $"the kqueue shard should have relayed all four exchanges, saw {MacH1InlineReactor.Exchanges}");
        Assert.AreEqual(0, MacH1InlineReactor.Handoffs, "a plain keep-alive exchange must never hand off");
        Assert.AreEqual(4, origin.RequestCount, "every exchange reaches the origin exactly once");
    }

    /// <summary>A request with a body is relayed as one write, so a POST reaches the origin intact.</summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task PostBody_IsRelayedToTheOrigin()
    {
        if (!RequireMacHost())
        {
            return;
        }

        await using var origin = await TestOrigin.Start(PingResponse);
        using var proxy = StartInline(origin.Port);
        MacH1InlineReactor.ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "POST /echo HTTP/1.1\r\nHost: h\r\nContent-Length: 5\r\n\r\nhello");
        Assert.AreEqual(200, await ReadStatusAsync(stream));
        Assert.IsTrue(await WaitFor(() => MacH1InlineReactor.Exchanges, 1));
        Assert.AreEqual(1, origin.RequestCount);
        StringAssert.Contains(origin.LastRequest, "hello", "the request body reaches the origin");
    }

    /// <summary>
    ///     A chunked response streams through the shared framing machine, so the client sees the body and the connection
    ///     is reusable afterwards.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task ChunkedResponse_StreamsAndKeepsTheConnection()
    {
        if (!RequireMacHost())
        {
            return;
        }

        var chunkedHead = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"
                          + "5\r\nhello\r\n0\r\n\r\n";
        await using var origin = await TestOrigin.StartSequence(chunkedHead, PingResponse);
        using var proxy = StartInline(origin.Port);
        MacH1InlineReactor.ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /chunked HTTP/1.1\r\nHost: h\r\n\r\n");
        var raw = await ReadUntilAsync(stream, "hello"u8.ToArray());
        StringAssert.Contains(Encoding.ASCII.GetString(raw), "0\r\n\r\n",
            "the terminating zero-length chunk is forwarded");

        await WriteAsync(stream, PingRequest);
        var next = await ReadHeadAndBodyAsync(stream, 4);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(next.Body));
    }

    /// <summary>
    ///     An invalid chunk size cannot be framed, so the shard forwards what it has and closes rather than mis-framing
    ///     the rest of the connection. One client is lost, never the shard.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task InvalidChunkSize_ClosesThatClientOnly()
    {
        if (!RequireMacHost())
        {
            return;
        }

        var bad = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\nZZ\r\nhello\r\n";
        await using var origin = await TestOrigin.Start(bad);
        using var proxy = StartInline(origin.Port);
        MacH1InlineReactor.ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();
        await WriteAsync(stream, "GET /bad-chunk HTTP/1.1\r\nHost: h\r\n\r\n");

        var received = await ReadToCloseAsync(stream);
        StringAssert.Contains(Encoding.ASCII.GetString(received), "HTTP/1.1 200 OK",
            "the head already forwarded is not withheld");

        // The shard survives: a second client is still served.
        using var survivor = new TcpClient();
        await survivor.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var survivorStream = survivor.GetStream();
        await WriteAsync(survivorStream, PingRequest);
        Assert.IsTrue(await WaitFor(() => MacH1InlineReactor.Exchanges, 1),
            "a malformed response costs one client, not the shard");
    }

    /// <summary>
    ///     A response larger than the relay buffer, to a client that reads slowly, must arrive complete. This is the
    ///     backpressure path: the origin is throttled rather than the body being dropped.
    /// </summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task LargeResponseUnderBackpressure_ArrivesComplete()
    {
        if (!RequireMacHost())
        {
            return;
        }

        const int bodyBytes = 512 * 1024;
        var body = new byte[bodyBytes];
        for (var i = 0; i < body.Length; i++)
        {
            body[i] = (byte)('a' + i % 26);
        }

        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {bodyBytes}\r\n\r\n");
        var payload = new byte[head.Length + body.Length];
        head.CopyTo(payload, 0);
        body.CopyTo(payload, head.Length);

        await using var origin = await TestOrigin.Start(payload);
        using var proxy = StartInline(origin.Port);
        MacH1InlineReactor.ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, "GET /large HTTP/1.1\r\nHost: h\r\n\r\n");

        // Read deliberately slowly, and in small pieces, so the client's socket buffer fills and the relay has to stage
        // the remainder and resume on a writable signal.
        var received = new List<byte>(bodyBytes + 128);
        var scratch = new byte[1024];
        var deadline = Environment.TickCount64 + 90_000;
        while (received.Count < payload.Length && Environment.TickCount64 < deadline)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            received.AddRange(scratch.AsSpan(0, read).ToArray());
            if (received.Count % 64 < 1024)
            {
                await Task.Delay(1);
            }
        }

        Assert.AreEqual(payload.Length, received.Count, "every body byte is delivered under backpressure");
        CollectionAssert.AreEqual(payload, received.ToArray());
    }

    /// <summary>
    ///     When the origin closes without answering, an idempotent request is replayed on a fresh dial, so a keep-alive
    ///     client survives an origin idle-close exactly as it would through a pooled origin connection.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task OriginCloseOnIdempotentRequest_IsReplayedOnce()
    {
        if (!RequireMacHost())
        {
            return;
        }

        // First connection closes without a byte; the replayed request is answered.
        await using var origin = await TestOrigin.StartWithFirstConnectionClosing(PingResponse);
        using var proxy = StartInline(origin.Port);
        MacH1InlineReactor.ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();

        await WriteAsync(stream, PingRequest);
        var response = await ReadHeadAndBodyAsync(stream, 4);
        Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body),
            "the replayed request is answered on the same client connection");
        Assert.IsTrue(origin.RequestCount >= 2, "the origin saw the request on both dials");
    }

    /// <summary>
    ///     A stop joins every shard thread and releases the port while a client is still connected, so the next start
    ///     can bind the same port.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task Stop_JoinsEveryShardAndReleasesThePort()
    {
        if (!RequireMacHost())
        {
            return;
        }

        await using var origin = await TestOrigin.Start(PingResponse);

        var baselineThreads = MacH1InlineReactor.RunningThreads;

        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        proxy.AddEndPoint(new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = origin.Port,
            ForwardCleartext = true,
        });
        proxy.Start();
        var port = proxy.ProxyEndPoints[0].Port;

        Assert.IsTrue(MacH1InlineReactor.RunningThreads - baselineThreads > 0,
            "a plain reverse listener on macOS starts kqueue shards");

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = client.GetStream();
            await WriteAsync(stream, PingRequest);
            Assert.AreEqual(200, await ReadStatusAsync(stream));
        }

        proxy.Stop();

        var deadline = Environment.TickCount64 + 10_000;
        while (MacH1InlineReactor.RunningThreads > baselineThreads && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
        }

        Assert.AreEqual(baselineThreads, MacH1InlineReactor.RunningThreads,
            "every shard thread this listener started was joined");

        var rebind = new TcpListener(IPAddress.Loopback, port);
        rebind.Start();
        rebind.Stop();

        proxy.Dispose();
    }

    /// <summary>
    ///     A shard that cannot bind must not leave the earlier shards holding the port, so a failed start leaves no
    ///     thread and no listener behind.
    /// </summary>
    [TestMethod]
    public void TryStart_ReleasesEveryBindWhenOneShardFails()
    {
        if (!RequireMacHost())
        {
            return;
        }

        // Squat the port with a plain listener that does not set SO_REUSEPORT, so the shard binds cannot succeed.
        var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        var takenPort = ((IPEndPoint)squatter.LocalEndpoint).Port;

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, takenPort, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        server.AddEndPoint(endPoint);

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        var baselineThreads = MacH1InlineReactor.RunningThreads;
        var reactor = MacH1InlineReactor.TryStart(server, endpoint, 4);

        Assert.IsNull(reactor, "a port that cannot be bound must not produce a reactor");
        Assert.AreEqual(baselineThreads, MacH1InlineReactor.RunningThreads,
            "a failed start must not leave shard threads behind");

        squatter.Stop();
    }

    /// <summary>
    ///     A draining server closes the shard listeners, so a new connect is refused rather than accepted and dropped.
    ///     Connections already served keep working to completion.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task BeginDrain_RefusesNewConnectionsAndKeepsTheServedOne()
    {
        if (!RequireMacHost())
        {
            return;
        }

        await using var origin = await TestOrigin.Start(PingResponse);
        using var proxy = StartInline(origin.Port);
        MacH1InlineReactor.ResetCounters();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await using var stream = client.GetStream();
        await WriteAsync(stream, PingRequest);
        Assert.AreEqual(200, await ReadStatusAsync(stream));

        proxy.Proxy.StopAcceptingNewConnections();

        var refused = false;
        var deadline = Environment.TickCount64 + 10_000;
        while (!refused && Environment.TickCount64 < deadline)
        {
            try
            {
                using var late = new TcpClient();
                await late.ConnectAsync(IPAddress.Loopback, proxy.Port);

                // A connect that succeeds because the kernel accepted it into a closed listener's backlog is still a
                // refusal in effect: nothing reads it. Only a completed exchange would contradict the drain.
                late.Close();
            }
            catch (SocketException)
            {
                refused = true;
            }

            await Task.Delay(25);
        }

        Assert.IsTrue(refused, "a draining shard must stop taking new connections");

        // The connection accepted before the drain still completes an exchange.
        await WriteAsync(stream, PingRequest);
        Assert.AreEqual(200, await ReadStatusAsync(stream), "an in-flight client keeps being served");
    }

    /// <summary>The kernel seam treats both platforms' retry errors as retry, so one classifier serves both hosts.</summary>
    [TestMethod]
    public void RetryClassifier_AcceptsBothPlatformsErrorNumbers()
    {
        Assert.IsTrue(H1InlineErrors.IsRetry(H1InlineErrors.Intr), "EINTR is a retry");
        Assert.IsTrue(H1InlineErrors.IsRetry(H1InlineErrors.LinuxAgain), "Linux EAGAIN is a retry");
        Assert.IsTrue(H1InlineErrors.IsRetry(H1InlineErrors.DarwinAgain), "Darwin EAGAIN is a retry");
        Assert.IsFalse(H1InlineErrors.IsRetry(0), "no error is not a retry");
        Assert.IsFalse(H1InlineErrors.IsRetry(54), "ECONNRESET is fatal, not a retry");
    }

    /// <summary>The I/O result keeps the platform error alongside the count, so classification never reads stale state.</summary>
    [TestMethod]
    public void IoResult_CarriesTheCountAndTheError()
    {
        var moved = new H1InlineIoResult(12, 0);
        Assert.AreEqual(12, (int)moved.Count);
        Assert.AreEqual(0, moved.Error);

        var failed = new H1InlineIoResult(-1, MacKqueueInterop.EAgain);
        Assert.AreEqual(-1, (int)failed.Count);
        Assert.AreEqual(35, failed.Error);
    }

    /// <summary>
    ///     The dial refuses a lane that re-encrypts to the origin. This is defence in depth: eligibility already refuses
    ///     such a listener, and a future change that let one through must still not send plaintext to a TLS origin.
    /// </summary>
    [TestMethod]
    public void TryDialOrigin_RefusesAReencryptingLane()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var reencrypt = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null, OriginHttps: true));
        Assert.AreEqual(-1, reencrypt.TryDialOrigin(),
            "a re-encrypting lane is refused before any socket is created");
    }

    /// <summary>
    ///     The round-robin is what replaces the kernel's accept steering on Darwin. With a listener per shard the kernel
    ///     converged on one shard and the rest slept; a shared listener handing clients out in turn is what makes the
    ///     distribution a property of this code rather than of the kernel's hash.
    /// </summary>
    [TestMethod]
    public void CloseResources_ClosesIdleOriginsThroughTheDarwinCloser()
    {
        if (!OperatingSystem.IsLinux() && !IsMac)
        {
            Assert.Inconclusive("Closing a duplicate descriptor through libc requires a Unix host.");
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        Assert.IsTrue(MacH1InlineReactor.TryCreateForTest(server, endpoint, 1, out var reactor));
        var target = (H1InlineRelayTarget)typeof(MacH1InlineReactor)
            .GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(reactor!)!;

        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        int duplicate = MacKqueueInterop.Dup((int)socket.Handle);
        Assert.IsTrue(duplicate >= 0, $"dup returned {duplicate}");
        target.ReturnOrigin(duplicate);
        Assert.AreEqual(1, target.IdleOriginCount);

        typeof(MacH1InlineReactor)
            .GetMethod("CloseResources", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(reactor!, null);

        Assert.AreEqual(0, target.IdleOriginCount,
            "CloseResources drains idle origins through the reactor's Darwin closer");
    }

    [TestMethod]
    public void NextShardIndex_DistributesEvenlyAcrossEveryShard()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        Assert.IsTrue(MacH1InlineReactor.TryCreateForTest(server, endpoint, 4, out var reactor));
        Assert.IsNotNull(reactor);
        try
        {
            var counts = new int[4];
            for (var i = 0; i < 400; i++)
            {
                counts[reactor!.NextShardIndex()]++;
            }

            CollectionAssert.AreEqual(EvenShardCounts, counts,
                "400 clients over four shards is exactly 100 each, never a shard the kernel happened to favour");
        }
        finally
        {
            reactor?.Stop();
        }
    }

    /// <summary>
    ///     One shard gets every client, so the rotation is not what a single-shard reactor needs to reason about — and a
    ///     divisor of zero would be the alternative.
    /// </summary>
    [TestMethod]
    public void NextShardIndex_WithOneShardAlwaysReturnsZero()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        Assert.IsTrue(MacH1InlineReactor.TryCreateForTest(server, endpoint, 1, out var reactor));
        try
        {
            for (var i = 0; i < 16; i++)
            {
                Assert.AreEqual(0, reactor!.NextShardIndex());
            }
        }
        finally
        {
            reactor?.Stop();
        }
    }

    /// <summary>
    ///     A handoff has to reach the shard it names and only that shard. The intake queue is the whole mechanism: the
    ///     accepting shard enqueues and signals, and the owning shard drains on its own thread, so a client cannot be
    ///     served by the wrong shard's connection table.
    /// </summary>
    /// <summary>
    ///     A handoff has to reach the shard it names and only that shard. This asserts the queue's own state, which is
    ///     plain memory and needs no Darwin host: a shard that never created its queue refuses the handoff rather than
    ///     dropping the client on the floor.
    /// </summary>
    [TestMethod]
    public void Offer_QueuesTheClientOnTheShardItNames()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        Assert.IsTrue(MacH1InlineReactor.TryCreateForTest(server, endpoint, 3, out var reactor));
        try
        {
            // No queue exists until a shard created one, which is exactly the state a shard that failed to start is in.
            // Offering must say so rather than silently drop the client.
            Assert.IsFalse(reactor!.ShardAt(1).Offer(1234),
                "a shard without a queue cannot accept a handoff");
            Assert.AreEqual(0, reactor.ShardAt(1).IntakeDepth);
        }
        finally
        {
            reactor?.Stop();
        }
    }

    /// <summary>
    ///     The listener is shared, so exactly one shard accepts. A test asserts the shape rather than the field: only the
    ///     accept shard may own a listening registration, or the same connection could be accepted twice.
    /// </summary>
    [TestMethod]
    public void AcceptShardIndex_IsTheOnlyShardOwningTheListener()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        Assert.IsTrue(MacH1InlineReactor.TryCreateForTest(server, endpoint, 4, out var reactor));
        try
        {
            Assert.AreEqual(0, MacH1InlineReactor.AcceptShardIndex, "one shard accepts for the whole reactor");
            Assert.AreEqual(4, reactor!.ShardCount);
        }
        finally
        {
            reactor?.Stop();
        }
    }

    /// <summary>
    ///     One batching decision, driven without a socket: several interest changes collected before a submission must
    ///     reach the kernel in one call. This is the whole reason the shard collects changes instead of submitting each
    ///     one, so a regression that submits per transition has to fail here.
    /// </summary>
    [TestMethod]
    public void BatchedChanges_ReachTheKernelInOneSubmission()
    {
        if (!RequireMacHost())
        {
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        var reactor = MacH1InlineReactor.TryStart(server, endpoint, 2);
        Assert.IsNotNull(reactor, "the reactor must start so its shards have real queues");
        try
        {
            var shard = reactor!.ShardAt(0);
            var before = shard.ChangeSubmissions;
            var changesBefore = shard.InterestChanges;

            // Six toggles for six different descriptors, plus one writable arm for each of the two descriptors that also
            // need one, is eight changes in one call. A per-transition backend would submit eight.
            for (var descriptor = 10; descriptor < 16; descriptor++)
            {
                shard.ApplyInterest(descriptor, readEnabled: descriptor % 2 == 0, writeWanted: descriptor % 3 == 0);
            }

            Assert.AreEqual(0, shard.ChangeSubmissions - before,
                "nothing reaches the kernel until the shard submits its batch");
            Assert.AreEqual(8, shard.InterestChanges - changesBefore,
                "each descriptor's read toggle, and a writable arm where one was wanted, are all collected");

            shard.FlushPendingChanges();
            Assert.AreEqual(1, shard.ChangeSubmissions - before,
                "a whole iteration's interest changes cost one kevent call");
        }
        finally
        {
            reactor.Stop();
        }
    }

    /// <summary>
    ///     The distribution this change exists for, measured on real clients: many connections spread across every shard
    ///     instead of all landing on one. Asserted as a live property rather than only as the index calculation, because
    ///     the defect was that the kernel's accept steering overrode the intent — a pure round-robin test would have
    ///     passed against the broken build too.
    /// </summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task LiveConnections_SpreadAcrossEveryShard()
    {
        if (!RequireMacHost())
        {
            return;
        }

        await using var origin = await TestOrigin.Start(PingResponse);

        var previous = Environment.GetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable);
        Environment.SetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable, "4");
        MacH1InlineReactor.ResetCounters();
        using var proxy = StartInline(origin.Port);
        try
        {
            // Enough connections that an all-on-one-shard result cannot be explained by sampling luck: with four shards
            // and 32 clients, a shard that saw none of them is exactly the defect.
            const int clients = 32;
            for (var i = 0; i < clients; i++)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
                await using var stream = client.GetStream();
                await WriteAsync(stream, PingRequest);
                var response = await ReadHeadAndBodyAsync(stream, 4);
                Assert.AreEqual("ping", Encoding.ASCII.GetString(response.Body), $"client {i}");
            }

            Assert.IsTrue(await WaitFor(() => MacH1InlineReactor.Exchanges, clients),
                $"every client was relayed, saw {MacH1InlineReactor.Exchanges}");
            Assert.AreEqual(0, MacH1InlineReactor.Handoffs, "a plain keep-alive exchange must never hand off");
            Assert.AreEqual(clients, origin.RequestCount, "every exchange reaches the origin exactly once");

            var reactor = MacH1InlineReactor.LastStarted;
            Assert.IsNotNull(reactor, "the listener started a reactor");
            Assert.AreEqual(4, reactor!.ShardCount, "four shards were requested through the documented knob");

            var distribution = new int[reactor.ShardCount];
            for (var shard = 0; shard < distribution.Length; shard++)
            {
                distribution[shard] = reactor.ShardAt(shard).StartedConnections;
            }

            Assert.AreEqual(clients, distribution.Sum(),
                $"every client is accounted for across the shards, saw [{string.Join(", ", distribution)}]");
            foreach (var count in distribution)
            {
                Assert.AreEqual(clients / distribution.Length, count,
                    $"an even round-robin puts {clients / distribution.Length} clients on every shard, saw [{string.Join(", ", distribution)}]");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(MacH1InlineReactor.ShardCountEnvironmentVariable, previous);
        }
    }

    /// <summary>
    ///     The timed wait is the one path overload protection takes: it flips stop-accepting from a sampler thread without
    ///     a wake, so the shard has to come back and re-read that state on its own. Nothing pending must therefore
    ///     return promptly rather than block forever, which a null deadline would do.
    /// </summary>
    [TestMethod]
    public void TimedWait_ReturnsPromptlyWithNothingPending()
    {
        if (!RequireMacHost())
        {
            return;
        }

        var queue = MacKqueueInterop.Kqueue();
        Assert.IsTrue(queue >= 0, "a kqueue must be creatable");
        try
        {
            var events = new MacKevent[4];
            var started = Environment.TickCount64;
            var ready = MacKqueueInterop.WaitForEvents(queue, ref events[0], events.Length, 50);
            var elapsed = Environment.TickCount64 - started;

            Assert.AreEqual(0, ready, "nothing was registered, so nothing is ready");
            Assert.IsTrue(elapsed >= 20, $"the wait must actually wait, elapsed {elapsed}ms");
            Assert.IsTrue(elapsed < 5_000, $"the wait must honour its deadline, elapsed {elapsed}ms");
        }
        finally
        {
            MacKqueueInterop.Close(queue);
        }
    }

    /// <summary>
    ///     A batch of changes submitted in one call has to take effect exactly as the same changes submitted one at a
    ///     time would: this registers a read filter through <c>Submit</c> and proves the kernel answers for it, which is
    ///     the property that makes batching safe rather than merely faster.
    /// </summary>
    [TestMethod]
    public void Submit_BatchAppliesEveryChangeToTheKernel()
    {
        if (!RequireMacHost())
        {
            return;
        }

        var queue = MacKqueueInterop.Kqueue();
        Assert.IsTrue(queue >= 0, "a kqueue must be creatable");
        var listener = MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0);
        Assert.IsTrue(listener >= 0);
        var client = -1;
        try
        {
            var address = new byte[MacKqueueInterop.SockAddrInBytes];
            MacKqueueInterop.WriteAddress(address, IPAddress.Loopback, 0);
            Assert.AreEqual(0, MacKqueueInterop.Bind(listener, ref address[0], MacKqueueInterop.SockAddrInBytes));
            Assert.AreEqual(0, MacKqueueInterop.Listen(listener, 16));

            // Two valid registrations, one per live descriptor, in a single call. This is the shape the shard submits each
            // iteration - several changes for descriptors it already owns - and the kernel must accept them as one call
            // rather than one call each. Both are persistent read filters, which the kernel accepts on any descriptor.
            var second = MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0);
            Assert.IsTrue(second >= 0);
            try
            {
                var changes = new[]
                {
                    new MacKevent
                    {
                        Ident = (nuint)listener,
                        Filter = MacKqueueInterop.FilterRead,
                        Flags = MacKqueueInterop.FlagAdd,
                        UserData = listener,
                    },
                    new MacKevent
                    {
                        Ident = (nuint)second,
                        Filter = MacKqueueInterop.FilterRead,
                        Flags = MacKqueueInterop.FlagAdd,
                        UserData = second,
                    },
                };

                var submitted = MacKqueueInterop.Submit(queue, ref changes[0], changes.Length);
                Assert.AreEqual(0, submitted,
                    $"a batch of valid changes is accepted, errno {Marshal.GetLastPInvokeError()}");

                // Both filters from that one call really are registered. EV_ENABLE on a filter the kernel does not hold
                // answers ENOENT, so a successful enable is proof the registration landed; a batch that was silently
                // dropped would report ENOENT here instead.
                Assert.AreEqual(0, MacKqueueInterop.SetReadEnabled(queue, listener, enabled: true),
                    "the read filter the batch registered is held by the kernel");
                Assert.AreEqual(0, MacKqueueInterop.SetReadEnabled(queue, second, enabled: true),
                    "and so is the second filter from the same batch");
            }
            finally
            {
                MacKqueueInterop.Close(second);
            }
        }
        finally
        {
            if (client >= 0)
            {
                MacKqueueInterop.Close(client);
            }

            MacKqueueInterop.Close(listener);
            MacKqueueInterop.Close(queue);
        }
    }

    /// <summary>
    ///     A batch whose changes the kernel cannot all apply answers <c>ENOENT</c>, and the shard retries one at a time so
    ///     one spent one-shot filter cannot discard the rest. This drives that retry with a deliberately absent filter.
    /// </summary>
    [TestMethod]
    public void Submit_AnAbsentFilterReportsNoEntrySoTheShardCanRetryIndividually()
    {
        if (!RequireMacHost())
        {
            return;
        }

        var queue = MacKqueueInterop.Kqueue();
        Assert.IsTrue(queue >= 0, "a kqueue must be creatable");
        try
        {
            var descriptor = MacKqueueInterop.Socket(MacKqueueInterop.AfInet, MacKqueueInterop.SockStream, 0);
            Assert.IsTrue(descriptor >= 0);
            try
            {
                // Deleting a write filter that was never armed: the kernel's answer is the ENOENT the shard tolerates.
                var changes = new[] { MacKqueueInterop.Delete(descriptor, MacKqueueInterop.FilterWrite) };
                var result = MacKqueueInterop.Submit(queue, ref changes[0], changes.Length);
                Assert.AreEqual(-1, result, "the batch is refused as a whole");
                Assert.AreEqual(MacKqueueInterop.NoEntry, Marshal.GetLastPInvokeError(),
                    "and the reason is a filter that is not there, which the per-change retry treats as done");
            }
            finally
            {
                MacKqueueInterop.Close(descriptor);
            }
        }
        finally
        {
            MacKqueueInterop.Close(queue);
        }
    }

    /// <summary>
    ///     An impossible shard count reserves nothing, so a caller that computed zero from a host report gets a refusal
    ///     instead of a reactor with no shards that would accept through a listener nobody drains.
    /// </summary>
    [TestMethod]
    public void TryCreateForTest_RefusesANonPositiveShardCount()
    {
        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        Assert.IsFalse(MacH1InlineReactor.TryCreateForTest(server, endpoint, 0, out var none));
        Assert.IsNull(none, "no reactor is produced for an impossible count");
        Assert.IsFalse(MacH1InlineReactor.TryCreateForTest(server, endpoint, -3, out var negative));
        Assert.IsNull(negative);
    }

    /// <summary>
    ///     A shard that has closed its queue must degrade every descriptor operation to a refusal rather than throw. This
    ///     is a real race, not a synthetic one: a drain, a stop, and a handoff all arrive from another thread, so a shard
    ///     can be asked to arm interest on a queue that was already closed while it was shutting down. A throw there would
    ///     escape into the shard's dispatch and take the whole reactor's cleanup with it.
    /// </summary>
    [TestMethod]
    public void ClosedShard_RefusesEveryDescriptorOperationInsteadOfThrowing()
    {
        if (!RequireMacHost())
        {
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        var reactor = MacH1InlineReactor.TryStart(server, endpoint, 2);
        Assert.IsNotNull(reactor, "the reactor must start so its shards have real queues");
        reactor!.Stop();

        var shard = reactor.ShardAt(0);
        Assert.IsFalse(shard.RegisterRead(4321), "a closed shard cannot register a read interest");
        Assert.IsFalse(shard.ApplyInterest(4321, readEnabled: true, writeWanted: true),
            "a closed shard cannot change interest");
        Assert.IsFalse(shard.Offer(4321), "a stopped reactor's shard takes no new handoff");
        shard.Release(4321);
        shard.FlushPendingChanges();
        Assert.AreEqual(0, shard.IntakeDepth, "nothing is left queued on a shard that closed");
    }

    /// <summary>
    ///     The shared listener is bound once, so a port that is already taken must leave no thread behind and no
    ///     descriptor open. A partial start would leave a reactor whose shards wait on a queue nobody will ever fill.
    /// </summary>
    [TestMethod]
    public void TryStart_RefusesAPortThatIsAlreadyTaken()
    {
        if (!RequireMacHost())
        {
            return;
        }

        // A plain listener that does not set SO_REUSEADDR, so the reactor's bind cannot succeed on this port.
        var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        var takenPort = ((IPEndPoint)squatter.LocalEndpoint).Port;

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, takenPort, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };
        server.AddEndPoint(endPoint);

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        var baselineThreads = MacH1InlineReactor.RunningThreads;
        try
        {
            var reactor = MacH1InlineReactor.TryStart(server, endpoint, 4);
            Assert.IsNull(reactor, "a port that cannot be bound must not produce a reactor");
            Assert.AreEqual(baselineThreads, MacH1InlineReactor.RunningThreads,
                "a failed start must not leave shard threads behind");
        }
        finally
        {
            squatter.Stop();
        }
    }

    /// <summary>
    ///     A shard asked to own a listener that does not exist must refuse and close its own queue, rather than register a
    ///     garbage descriptor as the thing it accepts on. That state is real: a reactor is constructed before its
    ///     listening socket is bound, and a start that fails at the bind must not leave a shard half-armed.
    /// </summary>
    [TestMethod]
    public void TryCreateQueue_RefusesToOwnAListenerThatWasNeverBound()
    {
        if (!RequireMacHost())
        {
            return;
        }

        using var server = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            ForwardCleartext = true,
        };

        var endpoint = new MacH1InlineEndpoint(server, endPoint, IPAddress.Loopback, 8080,
            new H1FlatWireRelay.InlineRelayLane("127.0.0.1:8080"u8.ToArray(), null, null));

        // Constructed but never bound, which is exactly the state a reactor reaches between construction and a bind.
        Assert.IsTrue(MacH1InlineReactor.TryCreateForTest(server, endpoint, 2, out var reactor));
        Assert.IsNotNull(reactor);
        Assert.AreEqual(-1, reactor!.Listener, "no listening socket exists yet");

        Assert.IsFalse(reactor.ShardAt(0).TryCreateQueue(ownsListener: true),
            "a shard cannot own a listener that was never bound");

        // The shard that did not ask for the listener is unaffected: it owns only its own queue and events.
        Assert.IsTrue(reactor.ShardAt(1).TryCreateQueue(ownsListener: false),
            "a relay-only shard needs no listener");
        reactor.ShardAt(1).CloseResources();
        reactor.Stop();
    }

    private static bool RequireMacHost()
    {
        if (IsMac)
        {
            return true;
        }

        Assert.Inconclusive("The kqueue reactor only starts on macOS.");
        return false;
    }

    private static StartedInlineProxy StartInline(int originPort)
    {
        var proxy = new ProxyServer(false, false, false) { EnableHttp2 = false };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, false)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = originPort,
            ForwardCleartext = true,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start();
        return new StartedInlineProxy(proxy, endpoint.Port);
    }

    private static async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
        await stream.FlushAsync();
    }

    private static async Task<int> ReadStatusAsync(Stream stream)
    {
        var result = await ReadHeadAndBodyAsync(stream, 4);
        return ParseStatus(result.Head);
    }

    private static int ParseStatus(string head)
    {
        var parts = head.Split(' ');
        return parts.Length > 1 && int.TryParse(parts[1], out var status) ? status : 0;
    }

    /// <summary>Reads one response head plus exactly <paramref name="bodyLength" /> body bytes.</summary>
    private static async Task<(string Head, byte[] Body)> ReadHeadAndBodyAsync(Stream stream, int bodyLength)
    {
        var buffered = new List<byte>();
        var scratch = new byte[8192];
        var headEnd = -1;
        while (headEnd < 0)
        {
            var read = await stream.ReadAsync(scratch);
            Assert.AreNotEqual(0, read, "the connection closed before a response head arrived");
            buffered.AddRange(scratch.AsSpan(0, read).ToArray());
            headEnd = IndexOfHeadEnd(buffered);
        }

        var head = Encoding.ASCII.GetString(buffered.ToArray(), 0, headEnd);
        var bodyStart = headEnd + 4;
        while (buffered.Count - bodyStart < bodyLength)
        {
            var read = await stream.ReadAsync(scratch);
            Assert.AreNotEqual(0, read, "the connection closed before the body arrived");
            buffered.AddRange(scratch.AsSpan(0, read).ToArray());
        }

        return (head, buffered.GetRange(bodyStart, bodyLength).ToArray());
    }

    private static async Task<byte[]> ReadUntilAsync(Stream stream, byte[] marker)
    {
        var buffered = new List<byte>();
        var scratch = new byte[8192];
        var deadline = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < deadline)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffered.AddRange(scratch.AsSpan(0, read).ToArray());
            var all = buffered.ToArray();
            var index = all.AsSpan().IndexOf(marker);
            if (index >= 0)
            {
                return all.AsSpan(index).ToArray();
            }
        }

        return buffered.ToArray();
    }

    private static async Task<byte[]> ReadToCloseAsync(Stream stream)
    {
        var buffered = new List<byte>();
        var scratch = new byte[8192];
        var deadline = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < deadline)
        {
            var read = await stream.ReadAsync(scratch);
            if (read == 0)
            {
                break;
            }

            buffered.AddRange(scratch.AsSpan(0, read).ToArray());
        }

        return buffered.ToArray();
    }

    private static int IndexOfHeadEnd(List<byte> buffered)
    {
        var array = buffered.ToArray();
        for (var i = 0; i + 3 < array.Length; i++)
        {
            if (array[i] == '\r' && array[i + 1] == '\n' && array[i + 2] == '\r' && array[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static async Task<bool> WaitFor(Func<long> value, long expected, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (value() >= expected)
            {
                return true;
            }

            await Task.Delay(10);
        }

        return value() >= expected;
    }

    private sealed record StartedInlineProxy(ProxyServer Proxy, int Port) : IDisposable
    {
        public void Dispose() => Proxy.Dispose();
    }

    /// <summary>
    ///     A scripted origin: it reads request heads on each connection and answers each one from its script, so a
    ///     keep-alive relay reaches it once per exchange. It counts the requests it saw, which is what makes a replay
    ///     observable rather than inferred.
    /// </summary>
    private sealed class TestOrigin : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[][] _answers;
        private readonly bool _closeFirstConnection;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private TestOrigin(byte[][] answers, bool closeFirstConnection)
        {
            _answers = answers;
            _closeFirstConnection = closeFirstConnection;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptAsync);
        }

        internal int Port { get; }

        internal int RequestCount;

        internal string LastRequest { get; private set; } = string.Empty;

        /// <summary>An origin that answers every request with the same bytes.</summary>
        internal static Task<TestOrigin> Start(string answer) =>
            Task.FromResult(new TestOrigin([Encoding.ASCII.GetBytes(answer)], closeFirstConnection: false));

        internal static Task<TestOrigin> Start(byte[] answer) =>
            Task.FromResult(new TestOrigin([answer], closeFirstConnection: false));

        /// <summary>An origin that walks a script, one answer per request, repeating the last answer after that.</summary>
        internal static Task<TestOrigin> StartSequence(params string[] answers) =>
            Task.FromResult(new TestOrigin([.. answers.Select(Encoding.ASCII.GetBytes)], closeFirstConnection: false));

        /// <summary>
        ///     An origin that closes its first connection without answering, then serves every later request normally.
        ///     That is the origin idle-close the relay has to replay an idempotent request over.
        /// </summary>
        internal static Task<TestOrigin> StartWithFirstConnectionClosing(string answer) =>
            Task.FromResult(new TestOrigin([Encoding.ASCII.GetBytes(answer)], closeFirstConnection: true));

        private async Task AcceptAsync()
        {
            var first = true;
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                var closeWithoutAnswering = first && _closeFirstConnection;
                first = false;
                _ = Task.Run(() => ServeAsync(client, closeWithoutAnswering));
            }
        }

        /// <summary>Serves one connection: one read and one scripted answer per request, until the client goes away.</summary>
        private async Task ServeAsync(TcpClient client, bool closeWithoutAnswering)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    await using var stream = client.GetStream();
                    if (closeWithoutAnswering)
                    {
                        // Read the request, then close without answering. That is the origin idle-close the relay has
                        // to replay over: the request really did reach the origin, so it counts, but no response came.
                        var first = await ReadRequestAsync(stream);
                        if (first.Length > 0)
                        {
                            Interlocked.Increment(ref RequestCount);
                            LastRequest = Encoding.ASCII.GetString(first);
                        }

                        return;
                    }

                    var served = 0;
                    while (!_stop.IsCancellationRequested)
                    {
                        var request = await ReadRequestAsync(stream);
                        if (request.Length == 0)
                        {
                            return;
                        }

                        Interlocked.Increment(ref RequestCount);
                        LastRequest = Encoding.ASCII.GetString(request);
                        var answer = _answers[Math.Min(served, _answers.Length - 1)];
                        served++;
                        await stream.WriteAsync(answer);
                        await stream.FlushAsync();
                    }
                }
                catch (Exception)
                {
                    // A client that goes away is normal for a scripted origin.
                }
            }
        }

        /// <summary>Reads one request head plus any declared body, so a POST is counted once with its body attached.</summary>
        private static async Task<byte[]> ReadRequestAsync(Stream stream)
        {
            var buffered = new List<byte>();
            var scratch = new byte[4096];
            while (true)
            {
                var read = await stream.ReadAsync(scratch);
                if (read == 0)
                {
                    return buffered.ToArray();
                }

                buffered.AddRange(new ArraySegment<byte>(scratch, 0, read));
                var headEnd = IndexOfHeadEnd(buffered);
                if (headEnd >= 0)
                {
                    var head = Encoding.ASCII.GetString(buffered.ToArray(), 0, headEnd);
                    var length = DeclaredContentLength(head);
                    while (buffered.Count < headEnd + 4 + length)
                    {
                        var more = await stream.ReadAsync(scratch);
                        if (more == 0)
                        {
                            break;
                        }

                        buffered.AddRange(new ArraySegment<byte>(scratch, 0, more));
                    }

                    return buffered.ToArray();
                }
            }
        }

        private static int DeclaredContentLength(string head)
        {
            foreach (var line in head.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line[15..].Trim(), out var length))
                {
                    return length;
                }
            }

            return 0;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (Exception)
            {
                // The accept loop ends by cancellation; nothing to report.
            }

            _stop.Dispose();
        }
    }
}
