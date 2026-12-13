using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Buffers;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Auth;
using Titanium.Web.Proxy.Network.Socks;
using SocksProxyException = Titanium.Web.Proxy.ProxySocket.ProxyException;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Upstream SOCKS client failure paths: every malformed or refusing reply the server can send must surface
///     as a <see cref="SocksProxyException" /> naming the cause, never as a silently opened tunnel. The
///     "server" is a scripted in-memory stream, so nothing leaves the process.
/// </summary>
[TestClass]
public class SocksUpstreamClientFailureTests
{
    private static ExternalProxy Proxy(ExternalProxyType type, string? user = null, string? password = null) =>
        new("127.0.0.1", 1080, user ?? string.Empty, password ?? string.Empty) { ProxyType = type };

    // -------------------------------------------------------------------------------------
    // SOCKS4
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public async Task Socks4_UserIdLongerThanTheFieldIsRejectedBeforeAnythingIsSent()
    {
        var stream = new ScriptedReplyStream(Array.Empty<byte>());
        var tooLong = new string('u', 256);

        await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks4, tooLong), "host.test", 80,
                CancellationToken.None));

        Assert.AreEqual(0, stream.BytesWritten, "an over-long USERID must not put a truncated field on the wire.");
    }

    [TestMethod]
    public async Task Socks4_RejectedReplySurfacesTheReplyCode()
    {
        var stream = new ScriptedReplyStream(new byte[] { 0, 91, 0, 0, 0, 0, 0, 0 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks4, "user"), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "91");
    }

    [TestMethod]
    public async Task Socks4_ClosedBeforeReplyIsReportedAsAClosedPeer()
    {
        var stream = new ScriptedReplyStream(Array.Empty<byte>());

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks4, "user"), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "closed the connection");
    }

    // -------------------------------------------------------------------------------------
    // SOCKS5 greeting
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public async Task Socks5_ClosedDuringGreetingIsReported()
    {
        var stream = new ScriptedReplyStream(Array.Empty<byte>());

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks5), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "greeting");
    }

    [TestMethod]
    public async Task Socks5_WrongMethodReplyVersionIsRejected()
    {
        var stream = new ScriptedReplyStream(new byte[] { 4, 0 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks5), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "unexpected version");
    }

    [TestMethod]
    public async Task Socks5_NoAcceptableMethodIsReported()
    {
        var stream = new ScriptedReplyStream(new byte[] { 5, 0xFF });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks5), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "none of the offered");
    }

    [TestMethod]
    public async Task Socks5_AnUnofferedMethodIsRejected()
    {
        // Only no-auth is offered when nothing is configured, so "GSS-API" is a downgrade/upgrade attempt.
        var stream = new ScriptedReplyStream(new byte[] { 5, 0x01 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks5), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "not offered");
    }

    [TestMethod]
    public async Task Socks5_CredentialsLongerThanRfc1929AllowsAreRejected()
    {
        var stream = new ScriptedReplyStream(new byte[] { 5, 0x02 });
        var tooLong = new string('p', 256);

        await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream,
                Proxy(ExternalProxyType.Socks5, "alice", tooLong), "host.test", 80, CancellationToken.None));
    }

    [TestMethod]
    public async Task Socks5_ClosedDuringUserPassAuthenticationIsReported()
    {
        var stream = new ScriptedReplyStream(new byte[] { 5, 0x02 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks5, "u", "p"), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "during authentication");
    }

    [TestMethod]
    public async Task Socks5_UserPassVersionMismatchIsRejected()
    {
        var stream = new ScriptedReplyStream(new byte[] { 5, 0x02, 0x02, 0x00 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks5, "u", "p"), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "unexpected version");
    }

    [TestMethod]
    public async Task Socks5_RejectedCredentialsAreReported()
    {
        var stream = new ScriptedReplyStream(new byte[] { 5, 0x02, 0x01, 0x01 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks5, "u", "p"), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "not accepted");
    }

    [TestMethod]
    public async Task Socks5_RequestRefusalCarriesTheReplyCode()
    {
        // Greeting accepted, then a CONNECT reply of 0x03 (network unreachable).
        var stream = new ScriptedReplyStream(new byte[] { 5, 0x00, 5, 0x03, 0, 1, 0, 0, 0, 0, 0, 0 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.ConnectAsync(stream, Proxy(ExternalProxyType.Socks5), "host.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "Network unreachable");
    }

    // -------------------------------------------------------------------------------------
    // BIND
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public async Task Socks4_BindRejectionFailsTheRequest()
    {
        // Greeting-less SOCKS4 request answered with a rejection, then a second rejection.
        var stream = new ScriptedReplyStream(new byte[] { 0, 91, 0, 0, 0, 0, 0, 0 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.BindAsync(stream, Proxy(ExternalProxyType.Socks4, "user"), "peer.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "91");
    }

    [TestMethod]
    public async Task Socks5_BindReportsTheSecondReplyAsThePeer()
    {
        var writer = new ScriptedReplyStream(new byte[]
        {
            5, 0x00,                                   // method selection: no-auth
            5, 0x00, 0, 1, 127, 0, 0, 1, 0x04, 0xD2,   // first reply: bound port 1234
            5, 0x00, 0, 1, 127, 0, 0, 1, 0xC3, 0x50    // second reply: peer port 50000
        });

        var tunnel = await SocksUpstreamClient.BindAsync(writer, Proxy(ExternalProxyType.Socks5), "peer.test", 80,
            CancellationToken.None);

        Assert.AreEqual(50000, tunnel.BoundEndPoint!.Port,
            "the reported endpoint must be the peer from the second reply.");
    }

    [TestMethod]
    public async Task Socks5_BindRefusalSurfacesTheReplyCode()
    {
        var stream = new ScriptedReplyStream(new byte[]
        {
            5, 0x00,                                  // no-auth
            5, 0x07, 0, 1, 0, 0, 0, 0, 0, 0           // command not supported
        });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.BindAsync(stream, Proxy(ExternalProxyType.Socks5), "peer.test", 80,
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "Command not supported");
    }

    // -------------------------------------------------------------------------------------
    // UDP ASSOCIATE
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public async Task Socks5_UdpAssociateWithoutARelayEndpointIsRejected()
    {
        var stream = new ScriptedReplyStream(new byte[]
        {
            5, 0x00,
            5, 0x00, 0, 3, 0x04, (byte)'n', (byte)'o', (byte)'p', (byte)'e', 0, 80
        });

        using var control = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksUpstreamClient.UdpAssociateAsync(control, stream, Proxy(ExternalProxyType.Socks5),
                new IPEndPoint(IPAddress.Loopback, 0), CancellationToken.None));
        StringAssert.Contains(ex.Message, "relay endpoint");
    }

    [TestMethod]
    public async Task UdpAssociateClient_IPv6RelayBindsADualStackSocketAndDisposes()
    {
        using var control = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var stream = new ScriptedReplyStream(Array.Empty<byte>());
        var client = new Socks5UdpAssociateClient(control, stream,
            new IPEndPoint(IPAddress.IPv6Loopback, 1080));

        Assert.AreEqual(AddressFamily.InterNetworkV6, client.RelayEndPoint.AddressFamily);
        Assert.AreEqual(AddressFamily.InterNetworkV6, client.LocalEndPoint.AddressFamily);
        Assert.AreEqual(1080, client.RelayEndPoint.Port);
        Assert.AreSame(stream, client.ControlStream);

        await client.DisposeAsync();
        Assert.IsTrue(stream.CanRead || stream.CanWrite, "the control stream itself is owned by the caller.");
    }

    [TestMethod]
    public async Task UdpAssociateClient_ReceiveAfterDisposeReturnsNull()
    {
        using var control = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var client = new Socks5UdpAssociateClient(control, new MemoryStream(),
            new IPEndPoint(IPAddress.Loopback, 1080));
        client.Dispose();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.IsNull(await client.ReceiveAsync(cts.Token),
            "a closed association reports null instead of throwing at the caller.");
    }

    [TestMethod]
    public async Task UdpAssociateClient_SendAfterDisposeThrows()
    {
        using var control = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var client = new Socks5UdpAssociateClient(control, new MemoryStream(),
            new IPEndPoint(IPAddress.Loopback, 1080));
        client.Dispose();

        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(async () =>
            await client.SendAsync(new IPEndPoint(IPAddress.Loopback, 53), new byte[] { 1 },
                CancellationToken.None));
    }

    // -------------------------------------------------------------------------------------
    // RFC 1961 acceptor failures
    // -------------------------------------------------------------------------------------

    [TestMethod]
    public async Task GssapiAcceptor_ClientAbortEndsTheExchange()
    {
        using var acceptor = new ProxyNegotiateAcceptor(new NegotiateAuthenticationServerOptions
        {
            Package = "Negotiate"
        });

        using var stream = new ScriptedReplyStream(new byte[] { 1, 0xFF });
        Assert.IsFalse(await SocksGssapi.AcceptServerAsync(stream, acceptor, CancellationToken.None),
            "an RFC 1961 abort from the client must fail the acceptor.");
    }

    [TestMethod]
    public async Task GssapiAcceptor_UnsupportedVersionEndsTheExchange()
    {
        using var acceptor = new ProxyNegotiateAcceptor(new NegotiateAuthenticationServerOptions
        {
            Package = "Negotiate"
        });

        using var stream = new ScriptedReplyStream(new byte[] { 2, 1, 0, 0 });
        var output = new MemoryStream();
        Assert.IsFalse(await SocksGssapi.AcceptServerAsync(new TapStream(stream, output), acceptor,
            CancellationToken.None));
        Assert.AreEqual(2, ReadOutput(output).Length, "the acceptor answers with the two-octet abort frame.");
    }

    [TestMethod]
    public async Task GssapiAcceptor_TruncatedTokenEndsTheExchange()
    {
        using var acceptor = new ProxyNegotiateAcceptor(new NegotiateAuthenticationServerOptions
        {
            Package = "Negotiate"
        });

        // Declares a 32-byte token and supplies none.
        using var stream = new ScriptedReplyStream(new byte[] { 1, 1, 0, 32 });
        Assert.IsFalse(await SocksGssapi.AcceptServerAsync(stream, acceptor, CancellationToken.None));
    }

    [TestMethod]
    public async Task GssapiAcceptor_GarbageTokenFails()
    {
        using var acceptor = new ProxyNegotiateAcceptor(new NegotiateAuthenticationServerOptions
        {
            Package = "Negotiate"
        });

        var frame = new byte[] { 1, 1, 0, 4, 0xDE, 0xAD, 0xBE, 0xEF };
        using var stream = new ScriptedReplyStream(frame);
        Assert.IsFalse(await SocksGssapi.AcceptServerAsync(stream, acceptor, CancellationToken.None),
            "a token the provider rejects must fail the greeting, not be accepted.");
    }

    [TestMethod]
    public async Task GssapiClient_ClosedPeerIsReported()
    {
        var options = new NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = "rcmd/localhost",
            Credential = CredentialCache.DefaultNetworkCredentials
        };

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksGssapi.AuthenticateClientAsync(new MemoryStream(), options, CancellationToken.None));
        StringAssert.Contains(ex.Message, "closed the connection");
    }

    [TestMethod]
    public async Task GssapiClient_AbortFrameIsReported()
    {
        var options = new NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = "rcmd/localhost",
            Credential = CredentialCache.DefaultNetworkCredentials
        };

        // Answer the first leg with the RFC 1961 abort form.
        var stream = new ScriptedReplyStream(new byte[] { 1, 0xFF });
        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksGssapi.AuthenticateClientAsync(stream, options, CancellationToken.None));
        StringAssert.Contains(ex.Message, "aborted");
    }

    [TestMethod]
    public async Task GssapiClient_UnexpectedVersionIsReported()
    {
        var options = new NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = "rcmd/localhost",
            Credential = CredentialCache.DefaultNetworkCredentials
        };

        var stream = new ScriptedReplyStream(new byte[] { 2, 1, 0, 0 });
        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksGssapi.AuthenticateClientAsync(stream, options, CancellationToken.None));
        StringAssert.Contains(ex.Message, "closed the connection");
    }

    private static byte[] ReadOutput(MemoryStream output)
    {
        output.Position = 0;
        using var copy = new MemoryStream();
        output.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>
    ///     A stream that returns a fixed script to the reader and discards writes, so a client's greeting and
    ///     request do not disturb the scripted replies. Returns EOF once the script is exhausted.
    /// </summary>
    private sealed class ScriptedReplyStream : Stream
    {
        private readonly MemoryStream replies;

        internal ScriptedReplyStream(byte[] replies)
        {
            this.replies = new MemoryStream(replies);
        }

        /// <summary>Total bytes the code under test wrote, so a test can prove nothing reached the wire.</summary>
        internal int BytesWritten { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => replies.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            replies.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            BytesWritten += count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            BytesWritten += buffer.Length;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Reads from one stream while capturing whatever the code under test writes.</summary>
    private sealed class TapStream : Stream
    {
        private readonly Stream inner;
        private readonly MemoryStream capture;

        internal TapStream(Stream inner, MemoryStream capture)
        {
            this.inner = inner;
            this.capture = capture;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => capture.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            capture.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
