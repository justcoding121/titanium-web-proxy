#pragma warning disable TWP001
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.Models;

namespace Titanium.Cli.Tests;

/// <summary>
///     Auto-enabled inbound HTTP/3 must degrade to TCP with a warning when the listener's UDP port is
///     already occupied, while an explicit <c>enableHttp3: true</c> must still fail startup.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RunCommandAutoHttp3FallbackBehaviorTests
{
    [TestMethod]
    [Timeout(60_000)]
    public async Task AutoEnabledHttp3_UdpPortBusy_DegradesToTcpWithWarning()
    {
        var (occupier, port) = OccupyLoopbackUdpWithFreeTcp();
        using var _ = occupier;
        using var dir = new TempDir();
        using var scope = new ConsoleScope();
        var path = dir.Write("twp.yaml", Config(port, explicitHttp3: false));
        using var cts = new CancellationTokenSource();
        var run = RunCommand.ExecuteCoreAsync(
            path, verbose: false, serviceMode: false, cts.Token, managedStackOverride: true);
        try
        {
            await WaitForOutputAsync(scope, "Titanium proxy running", TimeSpan.FromSeconds(30));
            await AsyncConsole.FlushAsync();
            var output = scope.Output;
            StringAssert.Contains(scope.Errors, "warning:", output);
            StringAssert.Contains(scope.Errors, "HTTP/3", output);
            StringAssert.Contains(scope.Errors, $"UDP 127.0.0.1:{port}", output);
            Assert.IsTrue(await CanConnectAsync(port), "the TCP listener must keep serving: " + output);

            await cts.CancelAsync();
            Assert.AreEqual(0, await run.WaitAsync(TimeSpan.FromSeconds(30)), output);
        }
        finally
        {
            if (!cts.IsCancellationRequested)
            {
                await cts.CancelAsync();
            }

            try
            {
                await run.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch
            {
                // The assertion above already reported a failed shutdown.
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task ExplicitHttp3_UdpPortBusy_StillFailsStartup()
    {
        var (occupier, port) = OccupyLoopbackUdpWithFreeTcp();
        using var _ = occupier;
        using var dir = new TempDir();
        using var scope = new ConsoleScope();
        var path = dir.Write("twp.yaml", Config(port, explicitHttp3: true));

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(async () =>
            await RunCommand.ExecuteCoreAsync(
                    path, verbose: false, serviceMode: false, CancellationToken.None, managedStackOverride: true)
                .WaitAsync(TimeSpan.FromSeconds(30)));

        StringAssert.Contains(ex.Message, $"QUIC endpoint 127.0.0.1:{port}");
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task RunningProxyAutoHttp3AddListener_UdpPortBusy_KeepsTcpAndWarns()
    {
        var (occupier, port) = OccupyLoopbackUdpWithFreeTcp();
        using var _ = occupier;
        using var scope = new ConsoleScope();
        using var proxy = new ProxyServer(userTrustRootCertificate: false)
        {
            UseManagedQuicStack = true,
            EnableHttp3 = true,
        };
        proxy.AddEndPoint(new ExplicitProxyEndPoint(IPAddress.Loopback, 0, decryptSsl: false));
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            var endpoint = AddListener(proxy, new ListenerConfig
            {
                Host = "127.0.0.1",
                Port = port,
                DecryptSsl = true,
                ForwardHost = "127.0.0.1",
                ForwardPort = 8080,
            });

            await AsyncConsole.FlushAsync();
            Assert.IsFalse(endpoint.EnableHttp3, "degraded HTTP/3 must stay off on the endpoint");
            Assert.IsTrue(await CanConnectAsync(port), "the TCP listener must keep serving: " + scope.Output);
            StringAssert.Contains(scope.Errors, "warning:", scope.Output);
            StringAssert.Contains(scope.Errors, $"UDP 127.0.0.1:{port}", scope.Output);
        }
        finally
        {
            if (proxy.ProxyRunning)
            {
                proxy.Stop();
            }
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AutoHttp3Listener_ProxyHttp3StartsOff_EnablesProxyBeforeStartingH3()
    {
        var port = GetFreeLoopbackPort();
        using var scope = new ConsoleScope();
        using var proxy = new ProxyServer(userTrustRootCertificate: false)
        {
            UseManagedQuicStack = true,
            EnableHttp3 = false,
        };
        var endpoint = new TransparentProxyEndPoint(IPAddress.Loopback, port, decryptSsl: true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 8080,
            EnableHttp3 = false,
        };
        proxy.AddEndPoint(endpoint);
        proxy.Start(changeSystemProxySettings: false);
        try
        {
            var listener = new ListenerConfig
            {
                Host = "127.0.0.1",
                Port = port,
                DecryptSsl = true,
                ForwardHost = "127.0.0.1",
                ForwardPort = 8080,
            };
            var method = typeof(RunCommand).GetMethod("StartOptionalHttp3", BindingFlags.NonPublic | BindingFlags.Static)
                         ?? throw new MissingMethodException(typeof(RunCommand).FullName, "StartOptionalHttp3");
            method.Invoke(null, [proxy, endpoint, listener]);

            Assert.IsTrue(proxy.EnableHttp3, "auto HTTP/3 must enable ProxyServer.EnableHttp3 before starting the listener");
            Assert.IsTrue(endpoint.EnableHttp3, "the endpoint must serve HTTP/3 once StartOptionalHttp3 succeeds");
        }
        finally
        {
            if (proxy.ProxyRunning)
            {
                proxy.Stop();
            }
        }
    }

    [TestMethod]
    public void IsHttp3UdpBindFailure_ClassifiesSocketErrors()
    {
        Assert.IsTrue(RunCommand.IsHttp3UdpBindFailure(
            new InvalidOperationException("wrap", new SocketException((int)SocketError.AddressAlreadyInUse))));
        Assert.IsTrue(RunCommand.IsHttp3UdpBindFailure(new SocketException((int)SocketError.AddressNotAvailable)));
        Assert.IsTrue(RunCommand.IsHttp3UdpBindFailure(new SocketException((int)SocketError.AccessDenied)));
        Assert.IsFalse(RunCommand.IsHttp3UdpBindFailure(new InvalidOperationException("not a bind failure")));
    }

    private static TransparentProxyEndPoint AddListener(ProxyServer proxy, ListenerConfig listener)
    {
        var method = typeof(RunCommand).GetMethod("AddListener", BindingFlags.NonPublic | BindingFlags.Static)
                     ?? throw new MissingMethodException(typeof(RunCommand).FullName, "AddListener");
        try
        {
            return (TransparentProxyEndPoint)method.Invoke(null, [proxy, listener, null, false, null])!;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static string Config(int port, bool explicitHttp3)
    {
        var http3 = explicitHttp3 ? "\n    enableHttp3: true" : string.Empty;
        return $"""
            schemaVersion: "7.1"
            listeners:
              - host: "127.0.0.1"
                port: {port}
                decryptSsl: true
                forwardHost: "127.0.0.1"
                forwardPort: 8080{http3}
            server:
              drainTimeoutSeconds: 0
            """;
    }

    private static int GetFreeLoopbackPort()
    {
        var tried = new HashSet<int>();
        for (var attempt = 0; attempt < 128; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                if (!tried.Add(port))
                {
                    continue;
                }

                UdpClient? udp = null;
                try
                {
                    udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
                    return port;
                }
                catch (SocketException)
                {
                    // The UDP port is busy; try another TCP-assigned port.
                }
                finally
                {
                    udp?.Dispose();
                }
            }
            finally
            {
                probe.Stop();
            }
        }

        throw new InvalidOperationException("Could not find a loopback port free for both TCP and UDP.");
    }

    private static (UdpClient Occupier, int Port) OccupyLoopbackUdpWithFreeTcp()
    {
        var held = new List<UdpClient>();
        try
        {
            for (var attempt = 0; attempt < 128; attempt++)
            {
                var occupier = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                held.Add(occupier);
                var port = ((IPEndPoint)occupier.Client.LocalEndPoint!).Port;
                if (IsTcpPortFree(port))
                {
                    held.Remove(occupier);
                    return (occupier, port);
                }
            }

            throw new InvalidOperationException("Could not find a loopback port that is UDP-busy and TCP-free.");
        }
        finally
        {
            foreach (var socket in held)
            {
                socket.Dispose();
            }
        }
    }

    private static bool IsTcpPortFree(int port)
    {
        var probe = new TcpListener(IPAddress.Loopback, port);
        try
        {
            probe.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        finally
        {
            probe.Stop();
        }
    }

    private static async Task WaitForOutputAsync(ConsoleScope scope, string needle, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await AsyncConsole.FlushAsync();
            if (scope.Output.Contains(needle, StringComparison.Ordinal))
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"'{needle}' never appeared. Output: {scope.Output}");
    }

    private static async Task<bool> CanConnectAsync(int port)
    {
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port).WaitAsync(TimeSpan.FromSeconds(3));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "twp-cli-h3-fallback-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Write(string name, string content)
        {
            var full = System.IO.Path.Combine(Path, name);
            File.WriteAllText(full, content);
            return full;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // The run may still hold a handle briefly.
            }
        }
    }

    private sealed class ConsoleScope : IDisposable
    {
        private readonly string _previousCwd = Directory.GetCurrentDirectory();
        private readonly TextWriter _previousOut = Console.Out;
        private readonly TextWriter _previousErr = Console.Error;
        private readonly LockedStringWriter _stdout = new();
        private readonly LockedStringWriter _stderr = new();

        public ConsoleScope()
        {
            Console.SetOut(TextWriter.Synchronized(_stdout));
            Console.SetError(TextWriter.Synchronized(_stderr));
        }

        public string Output => _stdout + _stderr.ToString();

        public string Errors => _stderr.ToString();

        public void Dispose()
        {
            Console.SetOut(_previousOut);
            Console.SetError(_previousErr);
            Directory.SetCurrentDirectory(_previousCwd);
        }
    }
}
