using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Titanium.Web.Proxy.RpsLoadProbe.Support;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Starts the managed Pingora-peer wrapper as a native reverse proxy against the shared managed origin.
/// The binary is resolved from <c>TWP_PINGORA_PATH</c> or a <c>pingora-peer</c> binary on PATH.
/// HTTP/3 wires are not supported.
/// </summary>
internal sealed class PingoraHost : IDisposable, IProxyChildProcess
{
    private readonly Process process;
    private readonly string prefixDir;

    public int Port { get; }
    public string ListenUrl { get; }
    public string Version { get; }
    public int? ChildProxyProcessId => process.HasExited ? null : process.Id;

    public const string WrapperVersion = "pingora-peer 0.1.0 (pingora 0.9.1)";
    public const string WorkStealingEnvironmentVariable = "TWP_PINGORA_WORK_STEALING";
    public const string Tls13CipherSuite = "TLS_AES_128_GCM_SHA256";
    public const string Tls12CipherSuite = "ECDHE-RSA-AES128-GCM-SHA256";
    public const string MinimumTlsVersion = "TLS1_3";

    internal static string? ResolveWorkStealingOption(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var value = raw.Trim();
        if (string.Equals(value, "on", StringComparison.OrdinalIgnoreCase))
            return "on";
        if (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase))
            return "off";
        throw new InvalidOperationException(
            $"{WorkStealingEnvironmentVariable} must be 'on' or 'off' (got '{value}').");
    }

    internal static string? ReadWorkStealingOption() =>
        ResolveWorkStealingOption(Environment.GetEnvironmentVariable(WorkStealingEnvironmentVariable));

    internal static string BuildArguments(int port, int originPort, PeerInboundProto inbound, PeerOriginProto origin,
        string? certPath, string? workStealing)
    {
        var args = new StringBuilder();
        args.Append(CultureInfo.InvariantCulture, $"--listen 127.0.0.1:{port}");
        args.Append(CultureInfo.InvariantCulture, $" --upstream 127.0.0.1:{originPort}");
        var listenTls = inbound is PeerInboundProto.H1Tls or PeerInboundProto.H2Tls;
        if (listenTls)
            args.Append(" --listen-tls");
        if (inbound is PeerInboundProto.H2c or PeerInboundProto.H2Tls)
            args.Append(" --listen-h2");
        if (origin is PeerOriginProto.H1Tls or PeerOriginProto.H2Tls)
            args.Append(" --origin-tls");
        if (origin is PeerOriginProto.H2c or PeerOriginProto.H2Tls)
            args.Append(" --origin-h2");
        if (certPath != null)
            args.Append($" --cert \"{certPath}\"");
        args.Append(" --sni localhost");
        if (ResolveWorkStealingOption(workStealing) is { } resolvedWorkStealing)
            args.Append(CultureInfo.InvariantCulture, $" --work-stealing {resolvedWorkStealing}");
        return args.ToString();
    }

    private PingoraHost(Process process, string prefixDir, int port, string listenUrl, string version)
    {
        this.process = process;
        this.prefixDir = prefixDir;
        Port = port;
        ListenUrl = listenUrl;
        Version = version;
    }

    public static Task<PingoraHost?> TryStartHttp1Async(int originHttpPort) =>
        TryStartAsync(PeerInboundProto.H1c, PeerOriginProto.H1c, originHttpPort);

    public static Task<PingoraHost?> TryStartHttp1TlsAsync(int originHttpPort) =>
        TryStartAsync(PeerInboundProto.H1Tls, PeerOriginProto.H1c, originHttpPort);

    public static Task<PingoraHost?> TryStartHttp1ToHttpsAsync(int originHttpsPort) =>
        TryStartAsync(PeerInboundProto.H1c, PeerOriginProto.H1Tls, originHttpsPort);

    public static Task<PingoraHost?> TryStartHttp1TlsToHttpsAsync(int originHttpsPort) =>
        TryStartAsync(PeerInboundProto.H1Tls, PeerOriginProto.H1Tls, originHttpsPort);

    public static Task<PingoraHost?> TryStartHttp2Async(int originHttpPort) =>
        TryStartAsync(PeerInboundProto.H2Tls, PeerOriginProto.H1c, originHttpPort);

    public static Task<PingoraHost?> TryStartHttp2ToHttpsHttp1Async(int originHttpsPort) =>
        TryStartAsync(PeerInboundProto.H2Tls, PeerOriginProto.H1Tls, originHttpsPort);

    public static Task<PingoraHost?> TryStartWireAsync(PeerInboundProto inbound, PeerOriginProto origin,
        int originPort)
    {
        if (inbound == PeerInboundProto.H3 || origin == PeerOriginProto.H3)
            return Task.FromResult<PingoraHost?>(null);
        return TryStartAsync(inbound, origin, originPort);
    }

    private static async Task<PingoraHost?> TryStartAsync(PeerInboundProto inbound, PeerOriginProto origin,
        int originPort)
    {
        var exe = ResolvePingoraExecutable();
        if (exe == null)
            return null;

        var version = ReadVersion(exe);
        var port = GetFreeTcpPort();
        var prefixDir = Path.Combine(Path.GetTempPath(), "twp-rps-pingora-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(prefixDir);

        var listenTls = inbound is PeerInboundProto.H1Tls or PeerInboundProto.H2Tls;
        string? certPath = null;
        if (listenTls)
        {
            certPath = Path.Combine(prefixDir, "server.pem");
            await ExportLoopbackCombinedPemAsync(certPath);
        }

        var args = BuildArguments(port, originPort, inbound, origin, certPath, ReadWorkStealingOption());

        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            WorkingDirectory = prefixDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException("Failed to start pingora-peer.");

        var listenScheme = inbound is PeerInboundProto.H1c or PeerInboundProto.H2c ? "http" : "https";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (IsPortOpen(port))
                return new PingoraHost(process, prefixDir, port, $"{listenScheme}://127.0.0.1:{port}/", version);
            if (process.HasExited)
            {
                await Task.Delay(100);
                var err = await process.StandardError.ReadToEndAsync();
                var stdout = await process.StandardOutput.ReadToEndAsync();
                TryDeleteDir(prefixDir);
                throw new InvalidOperationException(
                    $"pingora-peer exited early (code {process.ExitCode}). stderr: {err} stdout: {stdout}");
            }

            Thread.Sleep(50);
        }

        TryStop(process);
        TryDeleteDir(prefixDir);
        throw new TimeoutException($"pingora-peer did not open port {port} in time.");
    }

    private static async Task ExportLoopbackCombinedPemAsync(string pemPath)
    {
        using var cert = LoopbackCertificateAuthority.ServerCertificate;
        var certPem = PemEncoding.Write("CERTIFICATE", cert.RawData);
        using var rsa = cert.GetRSAPrivateKey();
        using var ecdsa = cert.GetECDsaPrivateKey();
        string keyPem;
        if (rsa != null)
            keyPem = new string(PemEncoding.Write("PRIVATE KEY", rsa.ExportPkcs8PrivateKey()));
        else if (ecdsa != null)
            keyPem = new string(PemEncoding.Write("PRIVATE KEY", ecdsa.ExportPkcs8PrivateKey()));
        else
            throw new InvalidOperationException("Loopback server certificate has no exportable private key.");

        await File.WriteAllTextAsync(pemPath, new string(certPem) + "\n" + keyPem);
    }

    public static string? ResolvePingoraExecutable()
    {
        var env = Environment.GetEnvironmentVariable("TWP_PINGORA_PATH");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return Path.GetFullPath(env);

        var fileName = OperatingSystem.IsWindows() ? "pingora-peer.exe" : "pingora-peer";
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim('"'), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // ignore bad PATH entries
            }
        }

        return null;
    }

    public static string PingoraMissingMessage() =>
        "pingora-peer was not found (set TWP_PINGORA_PATH or put pingora-peer on PATH). " +
        "Build it from tools/RpsLoadProbe/peers/pingora with: cargo build --release --locked";

    public static string ProbeVersion(string exe) => ReadVersion(exe);

    private static string ReadVersion(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--version",
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            });
            if (p == null)
                return WrapperVersion;
            var stdout = p.StandardOutput.ReadToEnd();
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            var text = string.IsNullOrWhiteSpace(stdout) ? err : stdout;
            return string.IsNullOrWhiteSpace(text) ? WrapperVersion : text.Trim();
        }
        catch
        {
            return WrapperVersion;
        }
    }

    public void Dispose()
    {
        TryStop(process);
        TryDeleteDir(prefixDir);
    }

    private static void TryStop(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch
        {
            // best effort
        }

        process.Dispose();
    }

    private static bool IsPortOpen(int port)
    {
        try
        {
            using var client = new TcpClient();
            var result = client.BeginConnect(IPAddress.Loopback, port, null, null);
            var ok = result.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(100));
            if (!ok) return false;
            client.EndConnect(result);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // temp leftovers are fine
        }
    }
}
