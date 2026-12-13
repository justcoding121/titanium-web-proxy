using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.IntegrationTests;

/// <summary>
///     The PROXY protocol v1 writer on a real passthrough hop, over loopback: the upstream sees the text
///     header ahead of the client's bytes. Only loopback sockets are used.
/// </summary>
[TestClass]
public class ProxyProtocolV1PassthroughTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task PassthroughListener_WithV1Mode_WritesATcp4Header()
    {
        using var sink = new RecordingSink();
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            GenericCertificateName = "localhost",
            Passthrough = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = sink.Port,
            PassthroughProxyProtocol = PassthroughProxyProtocolMode.V1,
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start(changeSystemProxySettings: false);

        try
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endPoint.Port), cts.Token);
            await client.SendAsync("hello"u8.ToArray(), SocketFlags.None, cts.Token);

            var text = await sink.WaitForTextAsync("hello", cts.Token);

            StringAssert.StartsWith(text, "PROXY TCP4 127.0.0.1 127.0.0.1 ",
                "The upstream must see a v1 header naming the client and the listener.");
            StringAssert.Contains(text, "\r\nhello");
        }
        finally
        {
            proxy.Stop();
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public async Task PassthroughListener_WithNone_WritesNoHeader()
    {
        using var sink = new RecordingSink();
        using var proxy = new ProxyServer(false, false, false);
        var endPoint = new TransparentProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false)
        {
            GenericCertificateName = "localhost",
            Passthrough = true,
            ForwardHost = "127.0.0.1",
            ForwardPort = sink.Port,
            PassthroughProxyProtocol = PassthroughProxyProtocolMode.None,
        };
        proxy.AddEndPoint(endPoint);
        proxy.Start(changeSystemProxySettings: false);

        try
        {
            using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await client.ConnectAsync(new IPEndPoint(IPAddress.Loopback, endPoint.Port), cts.Token);
            await client.SendAsync("plain"u8.ToArray(), SocketFlags.None, cts.Token);

            var received = await sink.WaitForBytesAsync(cts.Token);
            Assert.AreEqual("plain", System.Text.Encoding.ASCII.GetString(received),
                "With the mode set to None the upstream sees only the client's bytes.");
        }
        finally
        {
            proxy.Stop();
        }
    }

    /// <summary>A loopback TCP sink that records everything it receives.</summary>
    private sealed class RecordingSink : IDisposable
    {
        private readonly TcpListener listener;
        private readonly TaskCompletionSource<byte[]> firstBytes =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task loop;
        private readonly System.Text.StringBuilder everything = new();

        public RecordingSink()
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            loop = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public Task<byte[]> WaitForBytesAsync(CancellationToken cancellationToken) =>
            firstBytes.Task.WaitAsync(cancellationToken);

        /// <summary>Waits until the accumulated bytes contain <paramref name="marker" />, then returns them all.</summary>
        public async Task<string> WaitForTextAsync(string marker, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var current = AllBytesText();
                if (current.Contains(marker, StringComparison.Ordinal)) return current;
                try
                {
                    await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            return AllBytesText();
        }

        /// <summary>Everything received so far, which may span several reads.</summary>
        public string AllBytesText()
        {
            lock (everything) return everything.ToString();
        }

        private async Task AcceptAsync()
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                var stream = client.GetStream();
                var buffer = new byte[512];
                var reported = false;
                using var idle = new CancellationTokenSource(TimeSpan.FromSeconds(2));

                while (!idle.IsCancellationRequested)
                {
                    int read;
                    try
                    {
                        read = await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (read == 0) break;

                    lock (everything) everything.Append(System.Text.Encoding.ASCII.GetString(buffer, 0, read));

                    if (reported) continue;
                    reported = true;
                    firstBytes.TrySetResult(buffer.AsSpan(0, read).ToArray());
                }

                firstBytes.TrySetResult([]);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException
                                           or System.IO.IOException or InvalidOperationException)
            {
                firstBytes.TrySetResult([]);
            }
        }

        public void Dispose()
        {
            try
            {
                listener.Stop();
            }
            catch (ObjectDisposedException)
            {
                // Already stopped.
            }

            try
            {
                loop.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // Expected on shutdown.
            }

            firstBytes.TrySetResult([]);
        }
    }
}
