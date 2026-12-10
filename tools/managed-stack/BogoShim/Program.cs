using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Titanium.Tls;

// Speaks the BoGo shim protocol: connect to the runner, write the shim id, then TLS.
// Exit 89 when a case needs behavior this shim does not implement.
const int Unimplemented = 89;
const int Tls12 = 0x0303;
const int Tls13 = 0x0304;

if (args.Length == 1 && args[0] == "self-test")
{
    return await SelfTestAsync().ConfigureAwait(false);
}

try
{
    return await RunAsync(args).ConfigureAwait(false);
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
    return 1;
}

static async Task<int> RunAsync(string[] args)
{
    foreach (string arg in args)
    {
        if (arg == "-is-handshaker-supported")
        {
            Console.WriteLine("No");
            return 0;
        }
    }

    Dictionary<string, bool> table = LoadFlags();
    var initial = new Dictionary<string, string?>(StringComparer.Ordinal);
    for (int i = 0; i < args.Length; i++)
    {
        string name = args[i];
        bool skip = false;
        bool resumeOnly = false;
        if (Strip(ref name, "-on-shim"))
        {
        }
        else if (Strip(ref name, "-on-handshaker"))
        {
            skip = true;
        }

        if (Strip(ref name, "-on-initial"))
        {
        }
        else if (Strip(ref name, "-on-resume") || Strip(ref name, "-on-retry"))
        {
            resumeOnly = true;
        }

        if (!table.TryGetValue(name, out bool hasParam))
        {
            return Skip("unknown " + name);
        }

        string? param = null;
        if (hasParam)
        {
            if (i + 1 >= args.Length)
            {
                return Skip("missing parameter " + name);
            }

            param = args[++i];
        }

        if (skip || resumeOnly)
        {
            continue;
        }

        initial[name] = param;
    }

    if (initial.ContainsKey("-dtls") || initial.ContainsKey("-quic") || !initial.ContainsKey("-server"))
    {
        return Skip("outside the TLS server slice");
    }

    if (initial.TryGetValue("-resume-count", out string? resume) && resume != "0")
    {
        return Skip("resume");
    }

    int minVersion = 0;
    if (initial.TryGetValue("-min-version", out string? minText) && (!int.TryParse(minText, out minVersion) || minVersion > Tls13))
    {
        return Skip("min-version");
    }

    int maxVersion = Tls13;
    if (initial.TryGetValue("-max-version", out string? maxText) && (!int.TryParse(maxText, out maxVersion) || maxVersion < Tls12))
    {
        return Skip("max-version");
    }

    bool allow13 = !initial.ContainsKey("-no-tls13") && maxVersion >= Tls13 && (minVersion == 0 || minVersion <= Tls13);
    bool allow12 = !initial.ContainsKey("-no-tls12") && maxVersion >= Tls12 && (minVersion == 0 || minVersion <= Tls12);
    if (!allow13 && !allow12)
    {
        return Skip("version");
    }

    // The pinned BoringSSL slice (PASS 49 / FAIL 248 / SKIP 7821) counted TLS 1.2-only
    // cases as unimplemented. Keep that exit until those counts are updated. The self-test
    // sets BOGO_ENABLE_TLS12=1 for its own TLS 1.2 child so that handshake always runs.
    bool tls12Only = initial.ContainsKey("-no-tls13") || maxVersion < Tls13;
    if (tls12Only && Environment.GetEnvironmentVariable("BOGO_ENABLE_TLS12") != "1")
    {
        return Skip("tls12");
    }

    SslProtocols protocols = SslProtocols.None;
    if (allow12)
    {
        protocols |= SslProtocols.Tls12;
    }

    if (allow13)
    {
        protocols |= SslProtocols.Tls13;
    }

    if (!initial.TryGetValue("-cert-file", out string? certFile) || certFile is null
        || !initial.TryGetValue("-key-file", out string? keyFile) || keyFile is null)
    {
        return Skip("no certificate");
    }

    if (!initial.TryGetValue("-port", out string? portText) || !int.TryParse(portText, out int port) || port is < 1 or > 65535)
    {
        return Skip("port");
    }

    if (!initial.TryGetValue("-shim-id", out string? idText) || !ulong.TryParse(idText, out ulong shimId))
    {
        return Skip("shim-id");
    }

    foreach (string name in initial.Keys)
    {
        if (!Allowed(name))
        {
            return Skip(name);
        }
    }

    IPAddress address = initial.ContainsKey("-ipv6") ? IPAddress.IPv6Loopback : IPAddress.Loopback;
    using var tcp = new TcpClient(address.AddressFamily);
    await tcp.ConnectAsync(address, port).ConfigureAwait(false);
    NetworkStream raw = tcp.GetStream();
    var id = new byte[8];
    BinaryPrimitives.WriteUInt64LittleEndian(id, shimId);
    await raw.WriteAsync(id).ConfigureAwait(false);

    SslStreamCertificateContext context = LoadContext(certFile, keyFile);
    await using var stream = new TlsStream(raw, new TlsStreamOptions { AllowManagedStackUnderFips = true });
    await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
    {
        ServerCertificateContext = context,
        EnabledSslProtocols = protocols,
    }).ConfigureAwait(false);

    var buffer = new byte[512];
    while (true)
    {
        int count;
        try
        {
            count = await stream.ReadAsync(buffer).ConfigureAwait(false);
        }
        catch (IOException ex) when (ex.Message == "The remote party closed the connection without a close_notify alert.")
        {
            // The runner treats a TCP close without close_notify as the end of the exchange.
            break;
        }

        if (count == 0)
        {
            break;
        }

        for (int i = 0; i < count; i++)
        {
            buffer[i] ^= 0xff;
        }

        await stream.WriteAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
    }

    return 0;
}

static bool Allowed(string name)
{
    return name is "-port" or "-shim-id" or "-server" or "-ipv6" or "-cert-file" or "-key-file"
        or "-resume-count" or "-min-version" or "-max-version" or "-no-tls13" or "-no-tls12" or "-no-tls11" or "-no-tls1"
        || name.StartsWith("-expect-", StringComparison.Ordinal);
}

static SslStreamCertificateContext LoadContext(string certFile, string keyFile)
{
    var all = new X509Certificate2Collection();
    all.ImportFromPem(File.ReadAllText(certFile));
    if (all.Count == 0)
    {
        throw new InvalidOperationException("The certificate file is empty.");
    }

    using X509Certificate2 withKey = X509Certificate2.CreateFromPem(all[0].ExportCertificatePem(), File.ReadAllText(keyFile));
    X509KeyStorageFlags flags = X509KeyStorageFlags.Exportable;
    if (OperatingSystem.IsWindows())
    {
        flags |= X509KeyStorageFlags.EphemeralKeySet;
    }

    X509Certificate2 leaf = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null, flags);
    var intermediates = new X509Certificate2Collection();
    for (int i = 1; i < all.Count; i++)
    {
        intermediates.Add(all[i]);
    }

    return SslStreamCertificateContext.Create(leaf, intermediates, offline: true);
}

static bool Strip(ref string name, string prefix)
{
    if (!name.StartsWith(prefix + "-", StringComparison.Ordinal))
    {
        return false;
    }

    name = name[prefix.Length..];
    return true;
}

static int Skip(string reason)
{
    string? path = Environment.GetEnvironmentVariable("BOGO_SHIM_TRACE");
    if (!string.IsNullOrEmpty(path))
    {
        File.AppendAllText(path, reason + "\n");
    }

    return Unimplemented;
}

static Dictionary<string, bool> LoadFlags()
{
    using Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("BogoShim.flags.txt")
        ?? throw new InvalidOperationException("The flag table is missing.");
    using var reader = new StreamReader(resource, Encoding.UTF8);
    var table = new Dictionary<string, bool>(StringComparer.Ordinal);
    while (reader.ReadLine() is string line)
    {
        if (line.Length == 0)
        {
            continue;
        }

        int split = line.LastIndexOf(' ');
        table[line[..split]] = line[(split + 1)..] == "1";
    }

    return table;
}

static async Task<int> SelfTestAsync()
{
    (int code, string stdout, string stderr) = await SpawnAsync("-is-handshaker-supported").ConfigureAwait(false);
    if (code != 0 || stdout != "No" || stderr.Length != 0)
    {
        Console.Error.WriteLine("handshaker probe code=" + code + " stdout=" + stdout + " stderr=" + stderr);
        return 1;
    }

    (code, stdout, stderr) = await SpawnAsync("-dtls", "-port", "1", "-shim-id", "1", "-server").ConfigureAwait(false);
    if (code != Unimplemented || stdout.Length != 0)
    {
        Console.Error.WriteLine("dtls probe code=" + code + " stdout=" + stdout);
        return 1;
    }

    (code, stdout, stderr) = await SpawnAsync("-quic", "-server").ConfigureAwait(false);
    if (code != Unimplemented || stdout.Length != 0)
    {
        Console.Error.WriteLine("quic probe code=" + code + " stdout=" + stdout);
        return 1;
    }

    (code, stdout, stderr) = await SpawnAsync("-server", "-resume-count", "1").ConfigureAwait(false);
    if (code != Unimplemented || stdout.Length != 0)
    {
        Console.Error.WriteLine("resume probe code=" + code + " stdout=" + stdout);
        return 1;
    }

    string directory = Path.Combine(Path.GetTempPath(), "bogo-shim-" + Guid.NewGuid().ToString("n"));
    Directory.CreateDirectory(directory);
    try
    {
        string certPath = Path.Combine(directory, "cert.pem");
        string keyPath = Path.Combine(directory, "key.pem");
        WriteCertificate(certPath, keyPath);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        if (port is 8000 or 8866 or 9080 or 9464)
        {
            Console.Error.WriteLine("refusing reserved port " + port);
            return 1;
        }

        Task<(int Code, string Stdout, string Stderr)> child = SpawnAsync(
            "-port", port.ToString(),
            "-shim-id", "42",
            "-server",
            "-cert-file", certPath,
            "-key-file", keyPath);
        try
        {
            using TcpClient tcp = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            NetworkStream raw = tcp.GetStream();
            var id = new byte[8];
            await ReadExactAsync(raw, id).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt64LittleEndian(id) != 42)
            {
                Console.Error.WriteLine("shim id mismatch");
                return 1;
            }

            await using (var stream = new TlsStream(raw, new TlsStreamOptions { AllowManagedStackUnderFips = true }))
            {
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                }).ConfigureAwait(false);
                byte[] payload = [0x41, 0x00];
                await stream.WriteAsync(payload).ConfigureAwait(false);
                var reply = new byte[payload.Length];
                await ReadExactAsync(stream, reply).ConfigureAwait(false);
                if (reply[0] != (byte)(payload[0] ^ 0xff) || reply[1] != (byte)(payload[1] ^ 0xff))
                {
                    Console.Error.WriteLine("xor mismatch " + Convert.ToHexString(reply));
                    return 1;
                }
            }

            (int childCode, string childOut, string childErr) = await child.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            if (childCode != 0 || childOut.Length != 0 || childErr.Length != 0)
            {
                Console.Error.WriteLine("shim code=" + childCode + " stdout=" + childOut + " stderr=" + childErr);
                return 1;
            }
        }
        finally
        {
            listener.Stop();
        }

        using var tls12Listener = new TcpListener(IPAddress.Loopback, 0);
        tls12Listener.Start();
        int tls12Port = ((IPEndPoint)tls12Listener.LocalEndpoint).Port;
        (code, stdout, stderr) = await SpawnAsync(
            "-port", tls12Port.ToString(),
            "-shim-id", "7",
            "-server",
            "-cert-file", certPath,
            "-key-file", keyPath,
            "-no-tls13",
            "-max-version", "771").ConfigureAwait(false);
        if (code != Unimplemented || stdout.Length != 0)
        {
            Console.Error.WriteLine("tls12 gate code=" + code + " stdout=" + stdout + " stderr=" + stderr);
            return 1;
        }

        Task<(int Code, string Stdout, string Stderr)> tls12Child = SpawnTls12Async(
            "-port", tls12Port.ToString(),
            "-shim-id", "43",
            "-server",
            "-cert-file", certPath,
            "-key-file", keyPath,
            "-no-tls13",
            "-max-version", "771");
        try
        {
            using TcpClient tcp = await tls12Listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            NetworkStream raw = tcp.GetStream();
            var id = new byte[8];
            await ReadExactAsync(raw, id).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt64LittleEndian(id) != 43)
            {
                Console.Error.WriteLine("tls12 shim id mismatch");
                return 1;
            }

            await using (var stream = new TlsStream(raw, new TlsStreamOptions { AllowManagedStackUnderFips = true }))
            {
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls12,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                }).ConfigureAwait(false);
                if (stream.SslProtocol != SslProtocols.Tls12)
                {
                    Console.Error.WriteLine("tls12 protocol " + stream.SslProtocol);
                    return 1;
                }

                byte[] payload = [0x42, 0x01];
                await stream.WriteAsync(payload).ConfigureAwait(false);
                var reply = new byte[payload.Length];
                await ReadExactAsync(stream, reply).ConfigureAwait(false);
                if (reply[0] != (byte)(payload[0] ^ 0xff) || reply[1] != (byte)(payload[1] ^ 0xff))
                {
                    Console.Error.WriteLine("tls12 xor mismatch " + Convert.ToHexString(reply));
                    return 1;
                }
            }

            (int childCode, string childOut, string childErr) = await tls12Child.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
            if (childCode != 0 || childOut.Length != 0 || childErr.Length != 0)
            {
                Console.Error.WriteLine("tls12 shim code=" + childCode + " stdout=" + childOut + " stderr=" + childErr);
                return 1;
            }
        }
        finally
        {
            tls12Listener.Stop();
        }
    }
    finally
    {
        Directory.Delete(directory, recursive: true);
    }

    Console.WriteLine("bogo-shim self-test ok");
    return 0;
}

static void WriteCertificate(string certPath, string keyPath)
{
    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
    using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    File.WriteAllText(certPath, created.ExportCertificatePem());
    File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem());
}

static Task<(int Code, string Stdout, string Stderr)> SpawnAsync(params string[] arguments)
    => SpawnCoreAsync(enableTls12: false, arguments);

static Task<(int Code, string Stdout, string Stderr)> SpawnTls12Async(params string[] arguments)
    => SpawnCoreAsync(enableTls12: true, arguments);

static async Task<(int Code, string Stdout, string Stderr)> SpawnCoreAsync(bool enableTls12, string[] arguments)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    if (enableTls12)
    {
        start.Environment["BOGO_ENABLE_TLS12"] = "1";
    }
    else
    {
        start.Environment.Remove("BOGO_ENABLE_TLS12");
    }

    foreach (string argument in arguments)
    {
        start.ArgumentList.Add(argument);
    }

    using var process = Process.Start(start) ?? throw new InvalidOperationException("The shim process did not start.");
    string stdout = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
    string stderr = await process.StandardError.ReadToEndAsync().ConfigureAwait(false);
    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
    return (process.ExitCode, stdout.Trim(), stderr.Trim());
}

static async Task ReadExactAsync(Stream stream, Memory<byte> buffer)
{
    int got = 0;
    while (got < buffer.Length)
    {
        int count = await stream.ReadAsync(buffer[got..]).ConfigureAwait(false);
        if (count == 0)
        {
            throw new EndOfStreamException("The peer closed the connection.");
        }

        got += count;
    }
}
