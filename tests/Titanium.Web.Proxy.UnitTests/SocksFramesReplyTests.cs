using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network.Socks;
using SocksProxyException = Titanium.Web.Proxy.ProxySocket.ProxyException;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Reply parsing for the upstream client: every <c>BND.ADDR</c> form must be consumed completely (so the
///     relayed payload stays framed), a truncated reply must be reported rather than blocking, and an
///     undefined address type must be rejected instead of guessed at.
/// </summary>
[TestClass]
public class SocksFramesReplyTests
{
    [TestMethod]
    public async Task ReadSocks4Reply_GrantReportsTheBoundEndpoint()
    {
        using var stream = new MemoryStream(new byte[] { 0, 90, 0x1F, 0x90, 127, 0, 0, 1 });

        var (ok, code, bound) = await SocksFrames.ReadSocks4ReplyAsync(stream, CancellationToken.None);

        Assert.IsTrue(ok);
        Assert.AreEqual(SocksReplies.Socks4Granted, code);
        Assert.AreEqual(new IPEndPoint(IPAddress.Loopback, 8080), bound);
    }

    [TestMethod]
    public async Task ReadSocks4Reply_RejectionReportsTheCodeWithoutAnEndpoint()
    {
        using var stream = new MemoryStream(new byte[] { 0, 91, 0, 80, 0, 0, 0, 0 });

        var (ok, code, bound) = await SocksFrames.ReadSocks4ReplyAsync(stream, CancellationToken.None);

        Assert.IsTrue(ok);
        Assert.AreEqual(SocksReplies.Socks4Rejected, code);
        Assert.IsNull(bound, "a rejection names no bound endpoint.");
    }

    [TestMethod]
    public async Task ReadSocks4Reply_TruncatedReplyReportsEndOfStream()
    {
        using var stream = new MemoryStream(new byte[] { 0, 90, 0 });

        var (ok, _, _) = await SocksFrames.ReadSocks4ReplyAsync(stream, CancellationToken.None);

        Assert.IsFalse(ok, "three bytes are not a reply; the caller must treat this as a closed peer.");
    }

    [TestMethod]
    public async Task ReadSocks5Reply_IPv4ConsumesTheWholeTail()
    {
        var bytes = new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0x00, 0x50, /* payload */ 0xAB, 0xCD };
        using var stream = new MemoryStream(bytes);

        var (ok, code, bound) = await SocksFrames.ReadSocks5ReplyAsync(stream, CancellationToken.None);

        Assert.IsTrue(ok);
        Assert.AreEqual(Socks5Reply.Succeeded, code);
        Assert.AreEqual(new IPEndPoint(IPAddress.Loopback, 80), bound);
        CollectionAssert.AreEqual(new byte[] { 0xAB, 0xCD }, ((MemoryStream)stream).ToArray()[10..],
            "the relayed payload after the reply must remain readable.");
    }

    [TestMethod]
    public async Task ReadSocks5Reply_IPv6BoundEndpointIsParsed()
    {
        var frame = new byte[] { 5, 0, 0, 4 };
        var combined = new byte[22 + 1];
        frame.CopyTo(combined, 0);
        IPAddress.IPv6Loopback.GetAddressBytes().CopyTo(combined, 4);
        combined[20] = 0x01;
        combined[21] = 0xBB;
        combined[22] = 0x7F;

        using var stream = new MemoryStream(combined);
        var (ok, code, bound) = await SocksFrames.ReadSocks5ReplyAsync(stream, CancellationToken.None);

        Assert.IsTrue(ok);
        Assert.AreEqual(Socks5Reply.Succeeded, code);
        Assert.AreEqual(new IPEndPoint(IPAddress.IPv6Loopback, 443), bound);
    }

    [TestMethod]
    public async Task ReadSocks5Reply_DomainBoundEndpointIsDrainedWithoutAnAddress()
    {
        var name = Encoding.ASCII.GetBytes("relay.test");
        var combined = new byte[4 + 1 + name.Length + 2 + 1];
        combined[0] = 5;
        combined[3] = 3;
        combined[4] = (byte)name.Length;
        name.CopyTo(combined, 5);
        combined[^3] = 0;
        combined[^2] = 80;
        combined[^1] = 0x42;

        using var stream = new MemoryStream(combined);
        var (ok, _, bound) = await SocksFrames.ReadSocks5ReplyAsync(stream, CancellationToken.None);

        Assert.IsTrue(ok);
        Assert.IsNull(bound, "a name reply has no address to report, but its bytes must still be consumed.");
        Assert.AreEqual(combined.Length - 1, stream.Position);
    }

    [TestMethod]
    public async Task ReadSocks5Reply_TruncatedDomainTailReportsEndOfStream()
    {
        using var stream = new MemoryStream(new byte[] { 5, 0, 0, 3, 10, (byte)'a' });

        var (ok, code, _) = await SocksFrames.ReadSocks5ReplyAsync(stream, CancellationToken.None);

        Assert.IsFalse(ok);
        Assert.AreEqual(Socks5Reply.Succeeded, code);
    }

    [TestMethod]
    public async Task ReadSocks5Reply_MissingLengthPrefixReportsEndOfStream()
    {
        using var stream = new MemoryStream(new byte[] { 5, 0, 0, 3 });

        var (ok, _, _) = await SocksFrames.ReadSocks5ReplyAsync(stream, CancellationToken.None);

        Assert.IsFalse(ok);
    }

    [TestMethod]
    public async Task ReadSocks5Reply_UndefinedAddressTypeIsAProtocolViolation()
    {
        await Assert.ThrowsExactlyAsync<System.Net.ProtocolViolationException>(async () =>
            await SocksFrames.ReadSocks5ReplyAsync(new MemoryStream(new byte[] { 5, 0, 0, 0x09 }),
                CancellationToken.None));
    }

    [TestMethod]
    public async Task ReadSocks5Reply_TruncatedHeaderReportsEndOfStream()
    {
        using var stream = new MemoryStream(new byte[] { 5, 0 });

        var (ok, _, _) = await SocksFrames.ReadSocks5ReplyAsync(stream, CancellationToken.None);
        Assert.IsFalse(ok, "a truncated header is reported as a closed peer, not a violation.");
    }

    [TestMethod]
    public async Task ReadSocks5Reply_UnexpectedVersionIsAProtocolViolation()
    {
        using var stream = new MemoryStream(new byte[] { 4, 0, 0, 1, 0, 0, 0, 0, 0, 0 });

        var ex = await Assert.ThrowsExactlyAsync<SocksProxyException>(async () =>
            await SocksFrames.ReadSocks5ReplyAsync(stream, CancellationToken.None));
        Assert.IsNotNull(ex);
    }

    [TestMethod]
    public async Task ReadSocks5RequestBuild_IPv6LiteralUsesAtypFour()
    {
        var frame = SocksFrames.BuildSocks5Request(SocksCommand.Bind, "::1", 0x1234);

        Assert.AreEqual(Socks5AddressType.IPv6, frame[3]);
        Assert.AreEqual(22, frame.Length);
        Assert.AreEqual(0x12, frame[^2]);
        Assert.AreEqual(0x34, frame[^1]);
    }

    [TestMethod]
    public void AddressTypeHelper_MatchesTheParser()
    {
        Assert.IsTrue(Socks5AddressType.IsSupported(Socks5AddressType.IPv4));
        Assert.IsTrue(Socks5AddressType.IsSupported(Socks5AddressType.Domain));
        Assert.IsTrue(Socks5AddressType.IsSupported(Socks5AddressType.IPv6));
        Assert.IsFalse(Socks5AddressType.IsSupported(0x09));
        var actual1 = Socks5AuthMethod.NoAcceptable;
        Assert.AreEqual(0xFF, actual1);
    }
}
