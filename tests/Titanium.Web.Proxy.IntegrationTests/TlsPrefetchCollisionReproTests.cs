#pragma warning disable CA1416
#pragma warning disable TWP001

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Helpers;
using Titanium.Web.Proxy.IntegrationTests.Setup;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

[TestClass]
public sealed class TlsPrefetchCollisionReproTests
{
    private static void Note(string message)
    {
        Console.WriteLine(message);
        var path = Environment.GetEnvironmentVariable("REPRO_LOG");
        if (!string.IsNullOrEmpty(path))
            File.AppendAllText(path, message + Environment.NewLine);
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task ForcedH3_PrefetchToReusedUdpPort_Hangs()
    {
        const int attempts = 5;
        var log = Environment.GetEnvironmentVariable("REPRO_LOG");
        if (!string.IsNullOrEmpty(log))
            File.WriteAllText(log, string.Empty);
        var hangs = 0;
        for (var i = 1; i <= attempts; i++)
        {
            await using var origin = new QuicHttp3OriginServer(TestCertificateAuthority.ServerCertificate);
            var port = origin.Port;
            var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            var held = new List<Socket>();
            using var stop = new CancellationTokenSource();
            int accepted = 0;
            long bytes = 0;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var socket = await listener.AcceptSocketAsync(stop.Token);
                        lock (held) held.Add(socket);
                        Interlocked.Increment(ref accepted);
                        var buffer = new byte[4096];
                        Interlocked.Add(ref bytes, await socket.ReceiveAsync(buffer, stop.Token));
                    }
                }
                catch { }
            });

            using var suite = new TestSuite();
            var proxy = suite.GetProxy();
            proxy.EnableHttp3 = true;
            proxy.EnableHttpsSvcbDnsDiscovery = false;
            proxy.BeforeRequest += (_, args) =>
            {
                args.UpstreamHttpProtocol = UpstreamHttpProtocol.Http3;
                return Task.CompletedTask;
            };
            using var client = suite.GetClient(proxy);
            client.Timeout = TimeSpan.FromSeconds(3);
            var watch = Stopwatch.StartNew();
            var hung = false;
            try
            {
                using var response = await client.GetAsync($"https://localhost:{port}/repro");
            }
            catch (TaskCanceledException)
            {
                hung = true;
            }

            watch.Stop();
            Note(
                $"REPRO i={i} port={port} accepted={accepted} helloBytes={bytes} " +
                $"elapsedMs={watch.ElapsedMilliseconds} result={(hung ? "HANG" : "NO_HANG")}");
            if (hung) hangs++;
            stop.Cancel();
            listener.Stop();
            lock (held) foreach (var socket in held) socket.Dispose();
        }

        Note($"REPRO RATE hangs={hangs}/{attempts}");
        Assert.AreEqual(attempts, hangs, $"expected every forced-H3 prefetch to hang: {hangs}/{attempts}");
    }
}
