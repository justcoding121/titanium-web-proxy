using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Web.Proxy.Configuration.Models;

namespace Titanium.Cli.Tests;

/// <summary>
///     Origin scheme for a classic <c>forwardHost</c> reverse listener.
///     <para>
///         Bug class: a TLS-terminating <c>forwardHost</c> listener always spoke cleartext to its origin,
///         so pointing one at an HTTPS origin sent it HTTP/1. The client ALPN and the origin leg could
///         then disagree, which is what made <c>titanium run</c> advertise <c>h2</c> and serve HTTP/1
///         bytes (or refuse to offer <c>h2</c> at all against an H1-only origin).
///     </para>
///     <para>
///         The mapping is asserted directly, and the live-listener cases drive the whole run loop so the
///         endpoint construction and the start-up banner are covered as operators actually see them.
///     </para>
/// </summary>
[TestClass]
[DoNotParallelize]
public class ForwardOriginSchemeTests
{
    [TestMethod]
    public void PlainListener_IsCleartextOrigin_RegardlessOfForwardHttps()
    {
        // A plain listener has no TLS on the client leg, so there is nothing to re-encrypt to.
        Assert.IsTrue(RunCommand.ResolveForwardCleartext(new ListenerConfig { DecryptSsl = false }));
        Assert.IsTrue(RunCommand.ResolveForwardCleartext(new ListenerConfig { DecryptSsl = false, ForwardHttps = false }));
        Assert.IsTrue(RunCommand.ResolveForwardCleartext(new ListenerConfig { DecryptSsl = false, ForwardHttps = true }));
    }

    [TestMethod]
    public void TlsListener_DefaultsToCleartextOrigin()
    {
        // The documented classic shape must not silently change meaning for existing config files.
        Assert.IsTrue(RunCommand.ResolveForwardCleartext(new ListenerConfig { DecryptSsl = true }));
        Assert.IsTrue(RunCommand.ResolveForwardCleartext(new ListenerConfig { DecryptSsl = true, ForwardHttps = false }));
    }

    [TestMethod]
    public void TlsListener_WithForwardHttps_ReEncryptsToTheOrigin()
    {
        // The fix: this is the shape that lets an HTTPS origin keep its own ALPN, and therefore h2.
        Assert.IsFalse(RunCommand.ResolveForwardCleartext(new ListenerConfig { DecryptSsl = true, ForwardHttps = true }));
    }

    // Bug class: the banner could not tell an operator whether the origin leg was re-encrypting, so a
    // listener that answered an advertised h2 with HTTP/1 bytes looked identical to a healthy one.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ForwardHttpsListener_ThroughExecuteCore_AnnouncesReencryptAndTheHttpsOriginPort()
    {
        var banner = await RunForwardHostListenerAsync("""
              - host: "127.0.0.1"
                port: PORT_PLACEHOLDER
                decryptSsl: true
                forwardHost: "127.0.0.1"
                forwardPort: 8443
                forwardHttps: true
            """);

        StringAssert.Contains(banner, "TLS-reencrypt");
        StringAssert.Contains(banner, "ForwardHost=127.0.0.1:8443");
    }

    // Bug class: a cleartext forwardHost listener reported "TLS-terminate", which reads as if the origin
    // leg were also TLS. It is not, and that mislabel is how the ALPN mismatch stayed invisible.
    [TestMethod]
    [Timeout(60_000)]
    public async Task TlsTerminateForwardHostListener_ThroughExecuteCore_AnnouncesCleartextOrigin()
    {
        var banner = await RunForwardHostListenerAsync("""
              - host: "127.0.0.1"
                port: PORT_PLACEHOLDER
                decryptSsl: true
                forwardHost: "127.0.0.1"
                forwardPort: 8080
            """);

        StringAssert.Contains(banner, "TLS-terminate");
        StringAssert.Contains(banner, "ForwardHost=127.0.0.1:8080");
    }

    // Bug class: a re-encrypting listener that did not name a forwardPort defaulted to 80 - the cleartext
    // default - and dialled the wrong port on an HTTPS origin.
    [TestMethod]
    [Timeout(60_000)]
    public async Task ReencryptListener_WithoutForwardPort_DefaultsToHttpsPort()
    {
        var banner = await RunForwardHostListenerAsync("""
              - host: "127.0.0.1"
                port: PORT_PLACEHOLDER
                decryptSsl: true
                forwardHost: "127.0.0.1"
                forwardHttps: true
            """);

        StringAssert.Contains(banner, "TLS-reencrypt");
        StringAssert.Contains(banner, "ForwardHost=127.0.0.1:443");
    }

    /// <summary>
    ///     Runs the real start-up loop for one listener stanza and returns its banner output.
    ///     Binds loopback only (no firewall prompt) and tears the run loop down in <c>finally</c>.
    /// </summary>
    private static async Task<string> RunForwardHostListenerAsync(string listenerTemplate)
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-run-fwd-origin-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var port = FreePort();
        var path = Path.Combine(dir, "twp.yaml");
        var stanza = listenerTemplate.Replace("PORT_PLACEHOLDER", port.ToString(), StringComparison.Ordinal)
            .TrimEnd();
        await File.WriteAllTextAsync(path, $"""
            schemaVersion: "7.1"
            listeners:
            {stanza}
            server:
              drainTimeoutSeconds: 0
            """);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var previousOut = Console.Out;
        var previousErr = Console.Error;
        using var cts = new CancellationTokenSource();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var run = RunCommand.ExecuteCoreAsync(path, verbose: true, serviceMode: false, cts.Token);

            await WaitForAsync(
                () => stdout.ToString().Contains("ForwardHost=", StringComparison.Ordinal)
                      || stdout.ToString().Contains("awaiting-shutdown-or-reload", StringComparison.Ordinal),
                TimeSpan.FromSeconds(30),
                () => stdout + Environment.NewLine + stderr);

            var banner = stdout.ToString();
            await cts.CancelAsync();
            Assert.AreEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(45)), stderr + banner);
            return banner;
        }
        finally
        {
            if (!cts.IsCancellationRequested)
                await cts.CancelAsync();

            Console.SetOut(previousOut);
            Console.SetError(previousErr);
            TryDelete(dir);
        }
    }

    private static int FreePort()
    {
        // The listener opens both a TCP socket and a QUIC (UDP) endpoint on the same port.
        // Windows TCP and UDP excluded-port ranges are separate: a port that is UDP-legal can
        // still be TCP-excluded and fail with WSAEACCES (10013). Allocate the port from a TCP
        // bind(0) first so it is guaranteed TCP-legal, then confirm UDP is bindable on that
        // exact port while the TCP socket is still held. A fresh TCP bind(0) each attempt also
        // advances past any contiguous excluded block instead of walking +1 sequential ports.
        SocketException? last = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;

            try
            {
                using var udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                udp.Bind(new IPEndPoint(IPAddress.Loopback, port));
                return port;
            }
            catch (SocketException ex)
            {
                last = ex;
            }
        }

        Assert.Fail(
            "Could not find a loopback port that is bindable for both TCP and UDP."
            + (last is null ? string.Empty : " Last error: " + last.Message));
        return 0;
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout, Func<string> describe)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(50);
        }

        Assert.Fail("Timed out waiting for the listener banner. Output was:" + Environment.NewLine + describe());
    }

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
