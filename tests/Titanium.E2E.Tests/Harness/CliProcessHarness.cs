using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Titanium.Web.Proxy.Configuration;
using Titanium.Web.Proxy.Configuration.Models;

namespace Titanium.E2E.Tests.Harness;

/// <summary>Spawns the titanium CLI from build output and tears it down.</summary>
public sealed partial class CliProcessHarness : IDisposable
{
    private Process? _process;
    private readonly StringBuilder _stdout = new();
    private readonly StringBuilder _stderr = new();
    private readonly object _gate = new();
    private readonly bool _ownsIsolatedDirectory;
    private string? _isolatedDirectory;

    /// <summary>How the CLI process is launched.</summary>
    public enum SpawnMode
    {
        /// <summary><c>dotnet titanium.dll</c> — fine for run/test/help; not for service install binPath.</summary>
        DotnetDll,

        /// <summary>Apphost <c>titanium</c>/<c>titanium.exe</c> — required for OS service install.</summary>
        Apphost,
    }

    public string CliDirectory { get; private set; }
    public string CliDllPath { get; private set; }
    public string CliExePath { get; private set; }
    public SpawnMode Mode { get; }

    /// <summary>
    /// Per-harness <c>XDG_DATA_HOME</c>. The CLI keeps Plus in
    /// <c>$XDG_DATA_HOME/TitaniumCli/plus</c> on Linux, so without this every test would share
    /// (and pollute) the runner's real plugin directory. An isolated copy gets its own; two plain
    /// harnesses share one, because a second CLI process must resolve the same per-user state the
    /// first wrote (the <c>titanium reload</c> pid file lives there).
    /// </summary>
    public string DataHome { get; }

    /// <summary>Where <c>update --plus</c> installs Plus for this harness.</summary>
    public string PlusDirectory => OperatingSystem.IsLinux()
        ? Path.Combine(DataHome, "TitaniumCli", "plus")
        : CliDirectory;

    public string StdOut
    {
        get { lock (_gate) return _stdout.ToString(); }
    }

    public string StdErr
    {
        get { lock (_gate) return _stderr.ToString(); }
    }

    public int? ExitCode => _process is { HasExited: true } ? _process.ExitCode : null;

    /// <summary>PID of a long-running <c>run</c> process started via <see cref="StartRunAsync"/>.</summary>
    public int? ProcessId => _process is { HasExited: false } p ? p.Id : _process?.Id;

    public CliProcessHarness(SpawnMode mode = SpawnMode.DotnetDll)
    {
        Mode = mode;
        CliDirectory = LocateCliDirectory();
        CliDllPath = Path.Combine(CliDirectory, "titanium.dll");
        if (!File.Exists(CliDllPath))
        {
            throw new FileNotFoundException(
                "titanium.dll not found. Build Titanium.Cli (Release/Debug) before E2E tests.",
                CliDllPath);
        }

        CliExePath = Path.Combine(
            CliDirectory,
            OperatingSystem.IsWindows() ? "titanium.exe" : "titanium");
        if (mode == SpawnMode.Apphost && !File.Exists(CliExePath))
        {
            throw new FileNotFoundException(
                "CLI apphost not found. Build Titanium.Cli so service install records titanium (not dotnet).",
                CliExePath);
        }

        _ownsIsolatedDirectory = false;
        DataHome = ProcessDataHome.Value;
    }

    private CliProcessHarness(string isolatedDir, SpawnMode mode)
    {
        Mode = mode;
        _ownsIsolatedDirectory = true;
        _isolatedDirectory = isolatedDir;
        CliDirectory = isolatedDir;
        DataHome = CreateDataHome();
        CliDllPath = Path.Combine(isolatedDir, "titanium.dll");
        CliExePath = Path.Combine(
            isolatedDir,
            OperatingSystem.IsWindows() ? "titanium.exe" : "titanium");
        if (!File.Exists(CliDllPath))
        {
            throw new FileNotFoundException("Isolated CLI copy missing titanium.dll.", CliDllPath);
        }

        if (mode == SpawnMode.Apphost && !File.Exists(CliExePath))
        {
            throw new FileNotFoundException("Isolated CLI copy missing apphost.", CliExePath);
        }
    }

    private static string CreateDataHome()
    {
        var dir = Path.Combine(Path.GetTempPath(), "twp-cli-xdg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// Data home for a plain harness. Shared per test process, because a test may start a second
    /// CLI (for example <c>titanium reload</c>) that has to find the first one's pid file.
    /// </summary>
    private static readonly Lazy<string> ProcessDataHome = new(CreateDataHome);

    /// <summary>
    /// Copy the CLI build output into a temp directory so <c>update</c> apply scripts
    /// cannot overwrite the solution build tree.
    /// </summary>
    public static CliProcessHarness CreateIsolatedCopy(
        SpawnMode mode = SpawnMode.Apphost,
        bool copyPlus = false)
    {
        var source = LocateCliDirectory();
        var dest = Path.Combine(Path.GetTempPath(), "twp-cli-iso-" + Guid.NewGuid().ToString("N"));
        CopyDirectory(source, dest);
        if (!OperatingSystem.IsWindows())
        {
            TryChmodExecutable(Path.Combine(dest, "titanium"));
            TryChmodExecutable(Path.Combine(dest, "twp"));
        }

        var harness = new CliProcessHarness(dest, mode);
        if (copyPlus)
        {
            harness.EnsurePlusDllBesideCli(copy: true);
        }
        else
        {
            harness.EnsurePlusDllBesideCli(copy: false);
        }

        return harness;
    }

    public static string NewServiceName() =>
        "titanium-e2e-" + Guid.NewGuid().ToString("N")[..12];

    public static bool IsElevated()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }

        try
        {
            return NativeGetEuid() == 0;
        }
        catch
        {
            return false;
        }
    }

    public static int GetFreePort() => GetFreePorts(1)[0];

    /// <summary>
    /// Pick loopback ports the CLI can bind. Ports come from below the Linux ephemeral range
    /// so a just-released probe port is not reused as some other socket's source port before
    /// the child process binds it.
    /// </summary>
    public static int[] GetFreePorts(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var ports = new int[count];
        for (var i = 0; i < count; i++)
            ports[i] = ReserveLoopbackPort();

        return ports;
    }

    private const int ReservedPortFloor = 18000;
    private const int ReservedPortCeiling = 32000;
    private static int _nextReservedPort = ReservedPortFloor;
    private static readonly object ReservedPortGate = new();

    private static int ReserveLoopbackPort()
    {
        lock (ReservedPortGate)
        {
            for (var attempt = 0; attempt < 512; attempt++)
            {
                var port = _nextReservedPort;
                _nextReservedPort = port >= ReservedPortCeiling ? ReservedPortFloor : port + 1;
                TcpListener? probe = null;
                try
                {
                    probe = BindLoopback(port);
                    return port;
                }
                catch (SocketException)
                {
                    // Taken. The next candidate is still outside the ephemeral range.
                }
                finally
                {
                    try
                    {
                        probe?.Stop();
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }
        }

        throw new InvalidOperationException("Could not reserve a free loopback port.");
    }

    private static TcpListener BindLoopback(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try
        {
            listener.ExclusiveAddressUse = true;
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException or PlatformNotSupportedException)
        {
            // Some platforms reject exclusive bind. A successful Start is still a free port.
        }

        listener.Start();
        return listener;
    }

    /// <summary>
    /// Bind an <see cref="HttpListener"/> with retries against Windows TOCTOU / excluded-port races
    /// after <see cref="GetFreePort"/>.
    /// </summary>
    public static (HttpListener Listener, int Port) BindHttpListenerOrRetry(
        Func<int, string> prefixFactory,
        int maxAttempts = 8)
    {
        Exception? last = null;
        for (var i = 0; i < maxAttempts; i++)
        {
            var port = GetFreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add(prefixFactory(port));
            try
            {
                listener.Start();
                return (listener, port);
            }
            catch (Exception ex) when (ex is HttpListenerException or SocketException)
            {
                last = ex;
                try
                {
                    listener.Close();
                }
                catch
                {
                    // ignore
                }
            }
        }

        throw new InvalidOperationException(
            $"Failed to bind HttpListener after {maxAttempts} attempts.", last);
    }

    public void EnsurePlusDllBesideCli(bool copy)
    {
        if (!copy)
        {
            RemoveHarnessPlusFiles(CliDirectory);
            return;
        }

        var plusDir = Path.GetDirectoryName(LocatePlusDll())!;
        var listed = new List<string>();
        foreach (var file in Directory.EnumerateFiles(plusDir, "*.dll"))
        {
            var name = Path.GetFileName(file);
            if (IsCliOwnedAssembly(name))
            {
                continue;
            }

            var dest = Path.Combine(CliDirectory, name);
            var existed = File.Exists(dest);
            if (existed && !IsPlusSatellite(name))
            {
                // Leave assemblies the CLI already ships. Overwriting them and listing them would
                // make --remove-plus delete a CLI file.
                continue;
            }

            CopyWhenFree(file, dest);
            if (!existed || IsPlusSatellite(name))
            {
                listed.Add(name);
            }
        }

        listed.Add("Titanium.Plus.files");
        listed.Sort(StringComparer.Ordinal);
        File.WriteAllLines(Path.Combine(CliDirectory, "Titanium.Plus.files"), listed);
    }

    private static bool IsCliOwnedAssembly(string name) =>
        name.StartsWith("Titanium.Web.Proxy", StringComparison.OrdinalIgnoreCase)
        && !name.Equals("Titanium.Plus.dll", StringComparison.OrdinalIgnoreCase);

    private static bool IsPlusSatellite(string name) =>
        name.Equals("Titanium.Plus.dll", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Titanium.Xds.dll", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Titanium.Cli.GeoIp.dll", StringComparison.OrdinalIgnoreCase)
        || name.Equals("MaxMind.Db.dll", StringComparison.OrdinalIgnoreCase);

    private static void RemoveHarnessPlusFiles(string directory)
    {
        var listPath = Path.Combine(directory, "Titanium.Plus.files");
        if (File.Exists(listPath))
        {
            foreach (var raw in File.ReadAllLines(listPath))
            {
                var name = raw.Trim();
                if (name.Length == 0 || name.IndexOfAny(['/', '\\', ':']) >= 0 || name.Contains("..", StringComparison.Ordinal))
                {
                    continue;
                }

                DeleteWhenFree(Path.Combine(directory, name));
            }

            DeleteWhenFree(listPath);
            return;
        }

        DeleteWhenFree(Path.Combine(directory, "Titanium.Plus.dll"));
    }

    private static void DeleteWhenFree(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(250);
            }
        }
    }

    /// <summary>
    /// A CLI started by the previous test can still be releasing its assemblies. Retry briefly, and accept a
    /// locked destination that already holds the same bytes length (it was copied by an earlier test).
    /// </summary>
    private static void CopyWhenFree(string source, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Copy(source, destination, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(250);
            }
            catch (IOException) when (File.Exists(destination) &&
                                      new FileInfo(destination).Length == new FileInfo(source).Length)
            {
                return;
            }
        }
    }

    public async Task<(int ExitCode, string StdOut, string StdErr)> RunOnceAsync(
        string[] args,
        TimeSpan? timeout = null,
        IDictionary<string, string?>? env = null)
    {
        using var process = StartProcess(ResolveFileName(), BuildArgList(args), env);
        return await WaitProcessAsync(process, timeout).ConfigureAwait(false);
    }

    /// <summary>
    /// Machine service commands: run via <c>sudo -n</c> when the process is not already root (Unix).
    /// On Windows, runs as the current user (CI runners are typically already admin).
    /// </summary>
    public async Task<(int ExitCode, string StdOut, string StdErr)> RunOnceSystemAsync(
        string[] args,
        TimeSpan? timeout = null,
        IDictionary<string, string?>? env = null)
    {
        if (OperatingSystem.IsWindows() || IsElevated())
        {
            return await RunOnceAsync(args, timeout, env).ConfigureAwait(false);
        }

        if (!File.Exists("/usr/bin/sudo"))
        {
            return (1, "", "sudo not found");
        }

        EnsureApphost();
        // sudo resets the environment by default; the framework-dependent apphost needs DOTNET_ROOT
        // (GHA installs SDK under ~/.dotnet). Pass env via `sudo env` like the login-user path.
        var sudoArgs = new List<string> { "-n", "--", "env" };
        var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (env is not null)
        {
            foreach (var (k, v) in env)
                merged[k] = v;
        }

        EnsureDotnetRootForApphost(merged);
        foreach (var (k, v) in merged)
        {
            if (v is not null)
                sudoArgs.Add($"{k}={v}");
        }

        sudoArgs.Add(CliExePath);
        sudoArgs.AddRange(args);
        using var process = StartProcess("/usr/bin/sudo", sudoArgs.ToArray(), env: null);
        return await WaitProcessAsync(process, timeout).ConfigureAwait(false);
    }

    /// <summary>
    /// Ensure <c>DOTNET_ROOT</c> is set so a framework-dependent apphost can start under sudo.
    /// </summary>
    private static void EnsureDotnetRootForApphost(Dictionary<string, string?> env)
    {
        if (env.TryGetValue("DOTNET_ROOT", out var existing) && !string.IsNullOrWhiteSpace(existing))
            return;

        var fromProcess = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(fromProcess))
        {
            env["DOTNET_ROOT"] = fromProcess;
            return;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
            return;

        var candidate = Path.Combine(home, ".dotnet");
        if (Directory.Exists(candidate))
            env["DOTNET_ROOT"] = candidate;
    }

    /// <summary>
    /// <c>systemd --user</c> / LaunchAgent commands as the login user.
    /// </summary>
    public async Task<(int ExitCode, string StdOut, string StdErr)> RunOnceLoginUserAsync(
        string[] args,
        TimeSpan? timeout = null)
    {
        var userEnv = TryBuildLoginUserEnv();
        if (userEnv is null)
        {
            return (1, "",
                "No login user for --user services (run as a normal user, or sudo so SUDO_USER is set).");
        }

        var user = userEnv["USER"];
        if (!IsElevated())
        {
            return await RunOnceAsync(args, timeout, userEnv).ConfigureAwait(false);
        }

        if (!File.Exists("/usr/bin/sudo") || string.IsNullOrEmpty(user))
        {
            return (1, "", "sudo not found or no login user");
        }

        EnsureApphost();
        var sudoArgs = new List<string> { "-n", "-u", user!, "--", "env" };
        foreach (var (k, v) in userEnv)
        {
            if (v is not null)
            {
                sudoArgs.Add($"{k}={v}");
            }
        }

        sudoArgs.Add(CliExePath);
        sudoArgs.AddRange(args);
        using var process = StartProcess("/usr/bin/sudo", sudoArgs.ToArray(), env: null);
        return await WaitProcessAsync(process, timeout).ConfigureAwait(false);
    }

    /// <summary>
    ///     A config passed to <c>titanium run</c> must bind loopback unless the machine opted into wildcard binds.
    ///     A missing listener host loads as <c>0.0.0.0</c> and can raise the firewall prompt.
    /// </summary>
    public static void AssertLoopbackConfig(string configPath)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("TITANIUM_ALLOW_WILDCARD_BIND_TESTS"), "1", StringComparison.Ordinal))
        {
            return;
        }

        var text = File.ReadAllText(configPath);
        if (text.Contains("hygiene-allow-non-loopback", StringComparison.Ordinal))
        {
            return;
        }

        TwpConfig config;
        try
        {
            config = TwpConfigLoader.LoadFile(configPath);
        }
        catch (Exception)
        {
            // The CLI reports a config it cannot load. It does not bind.
            return;
        }

        foreach (var listener in config.Listeners)
        {
            if (!IsLoopbackHost(listener.Host))
            {
                throw new InvalidOperationException(
                    $"Listener {listener.Host}:{listener.Port} in {configPath} is not loopback. " +
                    "Set host to 127.0.0.1 or ::1.");
            }
        }

        if (config.Server?.Admin is { Enabled: true } admin && !IsLoopbackOrUnset(admin.Host))
        {
            throw new InvalidOperationException($"server.admin.host {admin.Host} in {configPath} is not loopback.");
        }

        if (config.Server?.Metrics is { Enabled: true } metrics && !IsLoopbackOrUnset(metrics.Host))
        {
            throw new InvalidOperationException($"server.metrics.host {metrics.Host} in {configPath} is not loopback.");
        }

        if (config.Plus?.ControlPlane is { } control && !IsLoopbackHost(control.Host))
        {
            throw new InvalidOperationException($"plus.controlPlane.host {control.Host} in {configPath} is not loopback.");
        }
    }

    private static bool IsLoopbackOrUnset(string? host) =>
        string.IsNullOrWhiteSpace(host) || IsLoopbackHost(host);

    private static bool IsLoopbackHost(string? host) =>
        host is "127.0.0.1" or "::1" or "localhost";

    public async Task StartRunAsync(
        string configPath,
        IDictionary<string, string?>? env = null,
        bool verbose = false,
        bool serviceMode = false,
        string? serviceName = null,
        bool watch = false,
        bool ignoreInheritedSighup = false)
    {
        if (_process is not null)
        {
            throw new InvalidOperationException("Already started.");
        }

        AssertLoopbackConfig(configPath);

        var args = new List<string> { "run", "-c", configPath };
        if (verbose)
        {
            args.Add("-v");
        }

        if (watch)
        {
            args.Add("--watch");
        }

        if (serviceMode)
        {
            args.Add("--service");
            if (!string.IsNullOrEmpty(serviceName))
            {
                args.Add("--name");
                args.Add(serviceName);
            }
        }

        if (ignoreInheritedSighup && !OperatingSystem.IsWindows())
        {
            // Same disposition nohup creates: sh ignores SIGHUP and exec keeps the ignore across the CLI.
            var shellArgs = new List<string>
            {
                "-c",
                "trap '' HUP; exec \"$@\"",
                "titanium-run",
                ResolveFileName(),
            };
            shellArgs.AddRange(BuildArgList(args.ToArray()));
            _process = StartProcess("/bin/sh", shellArgs.ToArray(), env);
        }
        else
        {
            _process = StartProcess(ResolveFileName(), BuildArgList(args.ToArray()), env);
        }

        await WaitForOutputAsync("Titanium proxy running", TimeSpan.FromSeconds(45));
        if (!OperatingSystem.IsWindows())
        {
            // "Titanium proxy running" is printed before PosixSignalRegistration.Create(SIGTERM).
            // sighup-handler-registered is printed only after that handler exists. A SIGTERM
            // in the gap uses the default terminate action, so /readyz never returns 503.
            await WaitForOutputAsync("sighup-handler-registered", TimeSpan.FromSeconds(15));
        }
    }

    public async Task WaitForOutputAsync(string substring, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (StdOut.Contains(substring, StringComparison.OrdinalIgnoreCase) ||
                StdErr.Contains(substring, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (_process is { HasExited: true })
            {
                throw new InvalidOperationException(
                    $"CLI exited early ({_process.ExitCode}). stdout={StdOut} stderr={StdErr}");
            }

            await Task.Delay(100);
        }

        throw new TimeoutException(
            $"Timed out waiting for '{substring}'. stdout={StdOut} stderr={StdErr}");
    }

    /// <summary>Sends SIGHUP to the running CLI (Unix). Throws on Windows.</summary>
    public void SendSighup()
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("SIGHUP is not available on Windows.");
        }

        if (_process is null || _process.HasExited)
        {
            throw new InvalidOperationException("CLI process is not running.");
        }

        // SIGHUP = 1 on Linux/macOS
        if (NativeKill(_process.Id, 1) != 0)
        {
            throw new InvalidOperationException($"kill(SIGHUP) failed for pid {_process.Id} (errno may be set).");
        }
    }

    /// <summary>
    /// Signals config reload: Windows named event via <c>titanium reload</c> gate;
    /// Unix SIGHUP.
    /// </summary>
    public void SendReload(string configPath)
    {
        if (_process is null || _process.HasExited)
        {
            throw new InvalidOperationException("CLI process is not running.");
        }

        if (OperatingSystem.IsWindows())
        {
            if (!Titanium.Cli.Config.ConfigReloadGate.TrySignalWindowsReload(configPath))
            {
                throw new InvalidOperationException(
                    "Windows reload event not open — is the CLI awaiting reload?");
            }

            return;
        }

        SendSighup();
    }

    /// <summary>Sends SIGTERM to the running CLI (Unix) or kills the tree (Windows).</summary>
    public void SendSigterm()
    {
        if (_process is null || _process.HasExited)
        {
            throw new InvalidOperationException("CLI process is not running.");
        }

        if (OperatingSystem.IsWindows())
        {
            TryKill(_process);
            return;
        }

        // SIGTERM = 15. A hard kill skips BeginDrain, so /readyz never returns 503.
        // Retry a busy pid; do not fall back to Process.Kill.
        var errno = 0;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            if (_process.HasExited)
            {
                throw new InvalidOperationException(
                    "CLI exited before SIGTERM was delivered. " + StdOut + StdErr);
            }

            if (NativeKill(_process.Id, 15) == 0)
            {
                return;
            }

            errno = Marshal.GetLastPInvokeError();
            Thread.Sleep(50);
        }

        throw new InvalidOperationException(
            $"kill(SIGTERM) failed for pid {_process.Id} (errno {errno}).");
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int NativeKill(int pid, int sig);

    [LibraryImport("libc", EntryPoint = "geteuid", SetLastError = true)]
    private static partial uint NativeGetEuid();

    public void Dispose()
    {
        if (_process is not null)
        {
            TryKill(_process);
            _process.Dispose();
            _process = null;
        }

        // The CLI child can leave CurrentUser\CA copies from SslStreamCertificateContext.Create.
        Titanium.TestKit.Shared.TwpStoreLeakGuard.ScrubLeakedCertificates();

        if (_ownsIsolatedDirectory && _isolatedDirectory is not null)
        {
            try
            {
                if (Directory.Exists(_isolatedDirectory))
                {
                    Directory.Delete(_isolatedDirectory, recursive: true);
                }
            }
            catch
            {
                // ignore locked files after update apply
            }

            _isolatedDirectory = null;
        }

        TryDeleteDataHome(DataHome);
    }

    /// <summary>Deletes a data home, skipping the shared one that other harnesses still use.</summary>
    private static void TryDeleteDataHome(string directory)
    {
        if (ProcessDataHome.IsValueCreated &&
            string.Equals(directory, ProcessDataHome.Value, StringComparison.Ordinal))
        {
            // Shared for the whole test process: a later harness still needs it.
            return;
        }

        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private void EnsureApphost()
    {
        if (Mode != SpawnMode.Apphost)
        {
            throw new InvalidOperationException(
                "Apphost spawn mode is required for system/service elevation helpers.");
        }

        if (!File.Exists(CliExePath))
        {
            throw new FileNotFoundException("CLI apphost missing.", CliExePath);
        }
    }

    private string ResolveFileName() =>
        Mode == SpawnMode.Apphost ? CliExePath : "dotnet";

    private string[] BuildArgList(string[] args)
    {
        if (Mode == SpawnMode.Apphost)
        {
            return args;
        }

        var list = new string[args.Length + 1];
        list[0] = CliDllPath;
        Array.Copy(args, 0, list, 1, args.Length);
        return list;
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> WaitProcessAsync(
        Process process,
        TimeSpan? timeout)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw new TimeoutException($"CLI timed out. stdout={StdOut} stderr={StdErr}");
        }

        return (process.ExitCode, StdOut, StdErr);
    }

    private Process StartProcess(string fileName, string[] args, IDictionary<string, string?>? env)
    {
        lock (_gate)
        {
            _stdout.Clear();
            _stderr.Clear();
        }

        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = CliDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        var callerSetsDataHome = false;
        if (env is not null)
        {
            foreach (var (k, v) in env)
            {
                if (string.Equals(k, "XDG_DATA_HOME", StringComparison.OrdinalIgnoreCase))
                {
                    callerSetsDataHome = true;
                }

                if (v is null)
                {
                    psi.Environment.Remove(k);
                }
                else
                {
                    psi.Environment[k] = v;
                }
            }
        }

        // Child processes must not open a certificate dialog or a UAC relaunch, even if a test scrubs the environment.
        psi.Environment["TITANIUM_SKIP_ROOT_STORE_UI"] = "1";
        psi.Environment["TITANIUM_NO_ELEVATE"] = "1";

        // Keep the Linux plugin directory per harness. The CLI keeps Plus in
        // $XDG_DATA_HOME/TitaniumCli/plus, so a shared home leaks a stale bundle into later tests.
        if (!callerSetsDataHome)
        {
            psi.Environment["XDG_DATA_HOME"] = DataHome;
        }

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CLI.");
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_gate) _stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (_gate) _stderr.AppendLine(e.Data);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static void TryKill(Process process)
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
            // ignore
        }
    }

    private static void CopyDirectory(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(dir);
            // Skip huge/irrelevant folders if present
            if (name is "ref" or "refs")
            {
                continue;
            }

            CopyDirectory(dir, Path.Combine(dest, name));
        }
    }

    private static void TryChmodExecutable(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "chmod",
                ArgumentList = { "+x", path },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            p?.WaitForExit(5000);
        }
        catch
        {
            // ignore
        }
    }

    private static Dictionary<string, string?>? TryBuildLoginUserEnv()
    {
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        var user = TryResolveLoginUser();
        if (user is null)
        {
            return null;
        }

        var uid = TryResolveLoginUid(user);
        var home = TryResolveLoginHome(user);
        if (uid is null || home is null)
        {
            return null;
        }

        var runtime = $"/run/user/{uid.Value}";
        return new Dictionary<string, string?>
        {
            ["HOME"] = home,
            ["USER"] = user,
            ["LOGNAME"] = user,
            ["XDG_RUNTIME_DIR"] = runtime,
            ["DBUS_SESSION_BUS_ADDRESS"] = $"unix:path={runtime}/bus",
            ["TITANIUM_NO_ELEVATE"] = "1",
        };
    }

    private static string? TryResolveLoginUser()
    {
        var sudoUser = Environment.GetEnvironmentVariable("SUDO_USER");
        if (!string.IsNullOrWhiteSpace(sudoUser) &&
            !sudoUser.Equals("root", StringComparison.Ordinal))
        {
            return sudoUser;
        }

        if (!IsElevated())
        {
            var name = Environment.UserName;
            return string.IsNullOrWhiteSpace(name) || name.Equals("root", StringComparison.Ordinal)
                ? null
                : name;
        }

        return null;
    }

    private static uint? TryResolveLoginUid(string user)
    {
        var sudoUid = Environment.GetEnvironmentVariable("SUDO_UID");
        if (!string.IsNullOrEmpty(sudoUid) &&
            string.Equals(Environment.GetEnvironmentVariable("SUDO_USER"), user, StringComparison.Ordinal) &&
            uint.TryParse(sudoUid, out var parsed))
        {
            return parsed;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "id",
                Arguments = "-u " + user,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi);
            if (p is null)
            {
                return null;
            }

            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(5000);
            return uint.TryParse(text, out var uid) ? uid : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryResolveLoginHome(string user)
    {
        var sudoHome = Environment.GetEnvironmentVariable("SUDO_HOME");
        if (!string.IsNullOrEmpty(sudoHome) &&
            string.Equals(Environment.GetEnvironmentVariable("SUDO_USER"), user, StringComparison.Ordinal) &&
            Directory.Exists(sudoHome))
        {
            return sudoHome;
        }

        foreach (var candidate in new[]
                 {
                     Path.Combine("/home", user),
                     Path.Combine("/Users", user),
                 })
        {
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string LocateCliDirectory()
    {
        var tfm = "net10.0";
        var repo = FindRepoRoot();
        string? best = null;
        var bestWrite = DateTime.MinValue;
        foreach (var cfg in new[] { "Release", "Debug" })
        {
            var dir = Path.Combine(repo, "src", "Titanium.Cli", "bin", cfg, tfm);
            var dll = Path.Combine(dir, "titanium.dll");
            if (!File.Exists(dll))
                continue;
            var write = File.GetLastWriteTimeUtc(dll);
            if (write >= bestWrite)
            {
                bestWrite = write;
                best = dir;
            }
        }

        if (best is not null)
            return best;

        // Fallback: adjacent to test assembly (project reference copies deps, not the exe layout)
        var testDir = AppContext.BaseDirectory;
        var candidate = Path.GetFullPath(Path.Combine(testDir, "..", "..", "..", "..", "..", "src", "Titanium.Cli", "bin", "Release", tfm));
        if (File.Exists(Path.Combine(candidate, "titanium.dll")))
        {
            return candidate;
        }

        throw new DirectoryNotFoundException("Could not locate Titanium.Cli output directory.");
    }

    internal static string LocatePlusDll()
    {
        var repo = FindRepoRoot();
        string? best = null;
        var bestWrite = DateTime.MinValue;
        foreach (var cfg in new[] { "Release", "Debug" })
        {
            var path = Path.Combine(repo, "src", "Titanium.Plus", "bin", cfg, "net10.0", "Titanium.Plus.dll");
            if (!File.Exists(path))
                continue;
            var write = File.GetLastWriteTimeUtc(path);
            if (write >= bestWrite)
            {
                bestWrite = write;
                best = path;
            }
        }

        if (best is not null)
            return best;

        throw new FileNotFoundException("Titanium.Plus.dll not found. Build Titanium.Plus first.");
    }

    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Titanium.Web.Proxy.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Repo root not found from " + AppContext.BaseDirectory);
    }
}
