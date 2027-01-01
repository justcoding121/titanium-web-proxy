using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.IntegrationTests.Setup;

namespace Titanium.Web.Proxy.IntegrationTests;

[TestClass]
public class ClientCloseEndOfStreamTests
{
    [TestMethod]
    [Timeout(30_000)]
    public async Task ConnectionClose_ClientReadsCompleteResponseThenCleanEndOfStream()
    {
        using var suite = new TestSuite();
        var server = suite.GetServer();
        server.HandleTcpRequest(async context =>
        {
            await DrainRequestHeadersAsync(context);
            const string response =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Length: 5\r\n" +
                "Connection: close\r\n\r\n" +
                "hello";
            await context.Transport.Output.WriteAsync(Encoding.ASCII.GetBytes(response));
            context.Transport.Output.Complete();
        });

        var proxy = suite.GetReverseProxy();
        proxy.EnableHttp2 = false;
        proxy.BeforeRequest += (_, e) =>
        {
            e.HttpClient.Request.Url = server.ListeningTcpUrl;
            return Task.CompletedTask;
        };

        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.ProxyEndPoints[0].Port);
        await using var stream = tcp.GetStream();
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /eos HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(request);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var head = new MemoryStream();
        byte[] one = new byte[1];
        while (!EndsWithHeaderTerminator(head))
        {
            int read = await stream.ReadAsync(one, cts.Token);
            Assert.IsTrue(read > 0, "The client hit end of stream before the response head completed.");
            head.WriteByte(one[0]);
        }

        string headText = Encoding.ASCII.GetString(head.ToArray());
        StringAssert.StartsWith(headText, "HTTP/1.1 200");

        byte[] body = new byte[5];
        int offset = 0;
        while (offset < body.Length)
        {
            int read = await stream.ReadAsync(body.AsMemory(offset), cts.Token);
            Assert.IsTrue(read > 0, "The client hit end of stream before the response body completed.");
            offset += read;
        }

        Assert.AreEqual("hello", Encoding.ASCII.GetString(body));

        byte[] extra = new byte[16];
        int eof = await stream.ReadAsync(extra, cts.Token);
        Assert.AreEqual(0, eof, "the connection must end with a clean FIN after the complete response");
    }

    private static bool EndsWithHeaderTerminator(MemoryStream stream)
    {
        if (stream.Length < 4)
        {
            return false;
        }

        byte[] buffer = stream.GetBuffer();
        int length = (int)stream.Length;
        return buffer[length - 4] == '\r' && buffer[length - 3] == '\n'
            && buffer[length - 2] == '\r' && buffer[length - 1] == '\n';
    }

    private static async Task DrainRequestHeadersAsync(ConnectionContext context)
    {
        var requestText = string.Empty;
        while (!requestText.Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var result = await context.Transport.Input.ReadAsync();
            foreach (var segment in result.Buffer)
            {
                requestText += Encoding.ASCII.GetString(segment.Span);
            }

            context.Transport.Input.AdvanceTo(result.Buffer.End);
        }
    }
}
