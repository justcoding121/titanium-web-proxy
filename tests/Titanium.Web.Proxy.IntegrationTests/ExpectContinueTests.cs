using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.IntegrationTests.Helpers;

using Titanium.Web.Proxy.IntegrationTests.Setup;
namespace Titanium.Web.Proxy.IntegrationTests;

[DoNotParallelize]
[TestClass]
public class ExpectContinueTests
{
    private static TestServer sharedServer = null!;

    [ClassInitialize]
    public static void ClassSetup(TestContext _)
    {
        sharedServer = new TestServer(TestCertificateAuthority.ServerCertificate, requireMutualTls: false);
    }

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup()
    {
        sharedServer?.Dispose();
    }

    [TestMethod]
    public async Task ReverseProxy_GotContinueAndOkResponse()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        var continueServer = new HttpContinueServer
        {
            ExpectationResponse = HttpStatusCode.Continue, ResponseBody = "I am server. I received your greetings."
        };
        server.HandleTcpRequest(continueServer.HandleRequest);

        var proxy = testSuite.GetReverseProxy();
        proxy.Enable100ContinueBehaviour = true;
        proxy.BeforeRequest += (sender, e) =>
        {
            e.HttpClient.Request.Url = server.ListeningTcpUrl;
            return Task.CompletedTask;
        };

        var client = new HttpContinueClient();
        var response = await HttpContinueClient.Post("localhost", proxy.ProxyEndPoints[0].Port, "Hello server. I am a client.");

        Assert.IsNotNull(response, "No response to 'expect: 100-continue' request");
        Assert.AreEqual((int)HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(continueServer.ResponseBody, response.BodyString);
    }

    [TestMethod]
    public async Task ReverseProxy_GotExpectationFailedResponse()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        var continueServer = new HttpContinueServer { ExpectationResponse = HttpStatusCode.ExpectationFailed };
        server.HandleTcpRequest(continueServer.HandleRequest);

        var proxy = testSuite.GetReverseProxy();
        proxy.Enable100ContinueBehaviour = true;
        proxy.BeforeRequest += (sender, e) =>
        {
            e.HttpClient.Request.Url = server.ListeningTcpUrl;
            return Task.CompletedTask;
        };

        var client = new HttpContinueClient();
        var response = await HttpContinueClient.Post("localhost", proxy.ProxyEndPoints[0].Port, "Hello server. I am a client.");

        Assert.IsNotNull(response, "No response to 'expect: 100-continue' request");
        Assert.AreEqual((int)HttpStatusCode.ExpectationFailed, response.StatusCode);
    }

    [TestMethod]
    public async Task ReverseProxy_GotNotFoundResponse()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        var continueServer = new HttpContinueServer { ExpectationResponse = HttpStatusCode.NotFound };
        server.HandleTcpRequest(continueServer.HandleRequest);

        var proxy = testSuite.GetReverseProxy();
        proxy.Enable100ContinueBehaviour = true;
        proxy.BeforeRequest += (sender, e) =>
        {
            e.HttpClient.Request.Url = server.ListeningTcpUrl;
            return Task.CompletedTask;
        };

        var client = new HttpContinueClient();
        var response = await HttpContinueClient.Post("localhost", proxy.ProxyEndPoints[0].Port, "Hello server. I am a client.");

        Assert.IsNotNull(response, "No response to 'expect: 100-continue' request");
        Assert.AreEqual((int)HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ReverseProxy_BeforeRequestThrows()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        var continueServer = new HttpContinueServer { ExpectationResponse = HttpStatusCode.Continue };
        server.HandleTcpRequest(continueServer.HandleRequest);

        var dbzEx = new DivideByZeroException("Undefined");
        var dbzString = $"{dbzEx.GetType()}: {dbzEx.Message}";

        var proxy = testSuite.GetReverseProxy();
        proxy.Enable100ContinueBehaviour = true;
        proxy.BeforeRequest += (sender, e) =>
        {
            try
            {
                e.HttpClient.Request.Url = server.ListeningTcpUrl;
                throw dbzEx;
            }
            catch
            {
                var serverError = new Response(Encoding.ASCII.GetBytes(dbzString))
                {
                    HttpVersion = new Version(1, 1),
                    StatusCode = (int)HttpStatusCode.InternalServerError,
                    StatusDescription = HttpStatusCode.InternalServerError.ToString()
                };

                e.Respond(serverError);
            }

            return Task.CompletedTask;
        };

        var client = new HttpContinueClient();
        var response = await HttpContinueClient.Post("localhost", proxy.ProxyEndPoints[0].Port, "Hello server. I am a client.");

        Assert.IsNotNull(response, "No response to 'expect: 100-continue' request");
        Assert.AreEqual((int)HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.AreEqual(dbzString, response.BodyString);
    }

    [TestMethod]
    public async Task HttpContinueServer_ClientDisconnectsMidBody_HandlerCompletes()
    {
        using var testSuite = new TestSuite(sharedServer);
        var server = testSuite.GetServer();
        var continueServer = new HttpContinueServer { ExpectationResponse = HttpStatusCode.Continue };

        var handlerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.HandleTcpRequest(async context =>
        {
            handlerStarted.TrySetResult(true);
            try
            {
                await continueServer.HandleRequest(context);
            }
            finally
            {
                handlerCompleted.TrySetResult(true);
            }
        });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.TcpListeningPort);
        var stream = client.GetStream();
        var headers = "POST / HTTP/1.1\r\nHost: localhost\r\nContent-Length: 100\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers + "partial"));
        await stream.FlushAsync();

        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Let the handler consume the headers and enter ReadBody before disconnecting.
        await Task.Delay(200);
        client.Close();

        var completed = await Task.WhenAny(handlerCompleted.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.AreSame(handlerCompleted.Task, completed,
            "HttpContinueServer handler did not complete after client disconnect (busy-spin in ReadBody).");
    }
}
