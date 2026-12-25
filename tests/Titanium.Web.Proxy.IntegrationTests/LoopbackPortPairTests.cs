using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.TestKit.Shared;

namespace Titanium.Web.Proxy.IntegrationTests;

[TestClass]
[DoNotParallelize]
public class LoopbackPortPairTests
{
    [TestMethod]
    public void Bind_FindsPairPastSixtyFourConsecutiveHeldUdpPorts()
    {
        const int blockLength = 64;
        var held = new List<Socket>();
        try
        {
            int basePort = 0;
            for (var attempt = 0; attempt < 256 && held.Count == 0; attempt++)
            {
                using var seed = new TcpListener(IPAddress.Loopback, 0);
                seed.Start();
                var port = ((IPEndPoint)seed.LocalEndpoint).Port;
                if (port > IPEndPoint.MaxPort - blockLength)
                    continue;

                var sockets = new List<Socket>(blockLength);
                for (var offset = 1; offset <= blockLength; offset++)
                {
                    var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    try
                    {
                        udp.Bind(new IPEndPoint(IPAddress.Loopback, port + offset));
                        sockets.Add(udp);
                    }
                    catch (SocketException)
                    {
                        udp.Dispose();
                        break;
                    }
                }

                if (sockets.Count == blockLength)
                {
                    held = sockets;
                    basePort = port;
                }
                else
                {
                    foreach (var socket in sockets)
                        socket.Dispose();
                }
            }

            Assert.AreEqual(blockLength, held.Count,
                "precondition: could not hold 64 consecutive UDP ports after a free loopback port.");

            using var pair = LoopbackPortPair.Bind();

            Assert.AreEqual(pair.Port, ((IPEndPoint)pair.Tcp.LocalEndpoint).Port);
            Assert.AreEqual(pair.Port, ((IPEndPoint)pair.Udp.LocalEndPoint!).Port);
            Assert.IsFalse(pair.Port > basePort && pair.Port <= basePort + blockLength,
                $"helper reused a UDP port held by the test (base {basePort}, pair {pair.Port}).");
        }
        finally
        {
            foreach (var socket in held)
                socket.Dispose();
        }
    }
}
