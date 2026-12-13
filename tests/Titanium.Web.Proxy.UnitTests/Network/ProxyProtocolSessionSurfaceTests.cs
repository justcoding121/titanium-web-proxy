using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.UnitTests.PreambleParsing;

/// <summary>
///     The accept-loop half of the inbound preamble: the full header (with its TLVs) reaches the session,
///     and the v1 writer round-trips through the same reader. Loopback only.
/// </summary>
[TestClass]
public class ProxyProtocolSessionSurfaceTests
{
    private static async Task<(System.Net.Sockets.Socket Server, System.Net.Sockets.Socket Client,
        System.Net.Sockets.TcpListener Listener)> PairAsync()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var accepted = listener.AcceptSocketAsync();
        var client = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream,
            System.Net.Sockets.ProtocolType.Tcp);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        return (await accepted, client, listener);
    }

    private static byte[] V2WithAlpnAndAuthority()
    {
        ReadOnlySpan<byte> alpn = "h2"u8;
        ReadOnlySpan<byte> authority = "api.example.com"u8;

        var payload = new byte[12 + 3 + alpn.Length + 3 + authority.Length];
        IPAddress.Parse("198.51.100.7").GetAddressBytes().CopyTo(payload, 0);
        IPAddress.Parse("10.0.0.2").GetAddressBytes().CopyTo(payload, 4);
        payload[8] = 0x9c;
        payload[9] = 0x40;
        payload[10] = 0x01;
        payload[11] = 0xbb;

        var offset = 12;
        payload[offset++] = ProxyProtocolTlv.AlpnType;
        payload[offset++] = 0;
        payload[offset++] = (byte)alpn.Length;
        alpn.CopyTo(payload.AsSpan(offset));
        offset += alpn.Length;

        payload[offset++] = ProxyProtocolTlv.AuthorityType;
        payload[offset++] = 0;
        payload[offset++] = (byte)authority.Length;
        authority.CopyTo(payload.AsSpan(offset));

        var header = new byte[16 + payload.Length];
        ReadOnlySpan<byte> signature = [0x0d, 0x0a, 0x0d, 0x0a, 0x00, 0x0d, 0x0a, 0x51, 0x55, 0x49, 0x54, 0x0a];
        signature.CopyTo(header);
        header[12] = 0x21;
        header[13] = 0x11;
        header[14] = (byte)(payload.Length >> 8);
        header[15] = (byte)payload.Length;
        payload.CopyTo(header, 16);
        return header;
    }

    [TestMethod]
    public async Task TryReadAsync_V2WithTlvs_RemembersTheHeaderForTheConnection()
    {
        var (server, client, listener) = await PairAsync();
        using (server)
        using (client)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.SendAsync(V2WithAlpnAndAuthority(), System.Net.Sockets.SocketFlags.None, cts.Token);

            Assert.IsTrue(await ProxyProtocolReader.TryReadAsync(server, cts.Token));

            Assert.IsTrue(ProxyProtocolForwarded.TryTakeHeader(server, out var header));
            Assert.IsNotNull(header);
            Assert.AreEqual("h2", header!.Alpn);
            Assert.AreEqual("api.example.com", header.Authority);
            Assert.AreEqual(40000, header.Source!.Port);

            Assert.IsFalse(ProxyProtocolForwarded.TryTakeHeader(server, out _),
                "The header is handed over once, so a session cannot read a stale preamble.");
        }

        listener.Stop();
    }

    [TestMethod]
    public async Task TryReadAsync_AddressesOnly_RemembersNoHeader()
    {
        var (server, client, listener) = await PairAsync();
        using (server)
        using (client)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var wire = ProxyProtocolWriter.BuildV2(
                new IPEndPoint(IPAddress.Parse("198.51.100.7"), 40000),
                new IPEndPoint(IPAddress.Parse("10.0.0.2"), 443));
            await client.SendAsync(wire, System.Net.Sockets.SocketFlags.None, cts.Token);

            Assert.IsTrue(await ProxyProtocolReader.TryReadAsync(server, cts.Token));

            Assert.IsTrue(ProxyProtocolForwarded.TryTake(server, out var client1));
            Assert.AreEqual(40000, client1!.Port);
            Assert.IsFalse(ProxyProtocolForwarded.TryTakeHeader(server, out _),
                "A preamble with no TLVs needs no header record; the address is all the session needs.");
        }

        listener.Stop();
    }

    [TestMethod]
    public async Task TryReadAsync_V1RoundTrip_RemembersTheAddress()
    {
        var (server, client, listener) = await PairAsync();
        using (server)
        using (client)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var wire = ProxyProtocolWriter.BuildV1(
                new IPEndPoint(IPAddress.Parse("203.0.113.9"), 5555),
                new IPEndPoint(IPAddress.Parse("10.0.0.2"), 443));
            await client.SendAsync(wire, System.Net.Sockets.SocketFlags.None, cts.Token);

            Assert.IsTrue(await ProxyProtocolReader.TryReadAsync(server, cts.Token));
            Assert.IsTrue(ProxyProtocolForwarded.TryTake(server, out var forwarded));
            Assert.AreEqual(IPAddress.Parse("203.0.113.9"), forwarded!.Address);
            Assert.AreEqual(5555, forwarded.Port);
        }

        listener.Stop();
    }

    [TestMethod]
    public void TakeHeader_WithoutAConnection_IsRejected()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => ProxyProtocolForwarded.TakeHeader(null!));
    }

    [TestMethod]
    public async Task Connection_WithoutAPreamble_HasNoHeaderSurface()
    {
        using var proxy = new ProxyServer(false, false, false);
        var (server, client, listener) = await PairAsync();
        using (server)
        using (client)
        using (var connection = new Network.Tcp.TcpClientConnection(proxy, server))
        {
            Assert.IsNull(connection.ClientProxyProtocolHeader);
            Assert.IsNull(connection.OriginalDestination);
        }

        listener.Stop();
    }

    [TestMethod]
    public async Task Connection_WithATlvPreamble_CarriesTheHeaderForTheSession()
    {
        using var proxy = new ProxyServer(false, false, false);
        var (server, client, listener) = await PairAsync();
        using (server)
        using (client)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.SendAsync(V2WithAlpnAndAuthority(), System.Net.Sockets.SocketFlags.None, cts.Token);
            Assert.IsTrue(await ProxyProtocolReader.TryReadAsync(server, cts.Token));

            // The accept loop creates the connection after reading the preamble; this mirrors that order.
            using var connection = new Network.Tcp.TcpClientConnection(proxy, server);
            Assert.IsNotNull(connection.ClientProxyProtocolHeader);
            Assert.AreEqual("h2", connection.ClientProxyProtocolHeader!.Alpn);
            Assert.AreEqual("api.example.com", connection.ClientProxyProtocolHeader.Authority);
            Assert.IsTrue(connection.ClientProxyProtocolHeader.ClientUsedTls is false);
        }

        listener.Stop();
    }
}
