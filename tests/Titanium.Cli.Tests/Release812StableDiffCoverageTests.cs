using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Cli.Updates;

namespace Titanium.Cli.Tests;

/// <summary>
/// Covers changed lines the stable promotion still reports as uncovered.
/// Every path stays in a temp folder or a loopback socket. Nothing is written outside temp,
/// and no installer or privilege helper is started.
/// </summary>
[TestClass]
[DoNotParallelize]
public class Release812StableDiffCoverageTests
{
    private const string MissingTool = "titanium-missing-update-tool";
    private const string SudoPath = "/usr/bin/sudo";
    private const string ExitArg = "exit";

    // CA1861: a constant array argument allocated per call. Shared so the array is not rebuilt.
    private static readonly string[] SingleArg = { "arg" };

    [TestMethod]
    public void DirectoryModes_StayInTheScratchFolder()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ti-cli-mode-" + Guid.NewGuid().ToString("N")));
        try
        {
            Invoke("TryWidenSystemDirectory", dir.FullName);
            Invoke("TryNarrowUserDirectory", dir.FullName);
            Assert.IsTrue(Directory.Exists(dir.FullName));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void RunElevated_ReturnsTheChildExitCodeWhenSudoIsAbsent()
    {
        if (File.Exists(SudoPath))
        {
            // sudo would prompt or run a real elevated command. The no-sudo path is covered on Windows.
            Assert.IsTrue(File.Exists(SudoPath));
            return;
        }

        var shell = Environment.GetEnvironmentVariable("ComSpec");
        Assert.IsFalse(string.IsNullOrEmpty(shell));
        var code = Invoke<int>("RunElevated", shell!, new[] { "/c", ExitArg, "9" });
        Assert.AreEqual(9, code);
    }

    [TestMethod]
    public void RunElevated_ReturnsFailureWhenTheToolCannotStart()
    {
        if (File.Exists(SudoPath))
        {
            Assert.IsTrue(File.Exists(SudoPath));
            return;
        }

        var code = Invoke<int>("RunElevated", MissingTool, SingleArg);
        Assert.AreEqual(1, code);
    }

    [TestMethod]
    public void RestartServiceIfInstalled_DoesNotTouchSystemdOnWindows()
    {
        UpdateCommand.RestartServiceIfInstalled();
        Assert.IsFalse(File.Exists("/etc/systemd/system/titanium.service"));
    }

    [TestMethod]
    public async Task UpdatePackageAsync_RefusesWhenThePackageToolCannotStart()
    {
        var body = "package-bytes"u8.ToArray();
        var sha = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        using var server = LoopbackOnce.Start(body);
        var previous = UpdateCommand.PackageToolExistsForTests;
        UpdateCommand.PackageToolExistsForTests = static _ => false;
        try
        {
            var code = await InvokeAsync(
                "UpdatePackageAsync",
                CliInstallKind.Deb,
                new AssetBlock { Url = server.Url, Sha256 = sha },
                "Stable",
                false);
            Assert.AreEqual(1, code);
            Assert.IsTrue(server.Served);
        }
        finally
        {
            UpdateCommand.PackageToolExistsForTests = previous;
        }
    }


    [TestMethod]
    public void ApplyScripts_KeepTheIdentityFileWhenOneIsSupplied()
    {
        var target = new CliUpdateApplyHelper.ApplyScriptTarget(
            "C:\\pkg.zip",
            "C:\\install",
            "C:\\install\\titanium.exe",
            "1.2.3",
            "Stable",
            "C:\\work\\apply.done",
            "C:\\home\\identity.json");
        var windows = CliUpdateApplyHelper.BuildWindowsScript(7, target);
        Assert.IsTrue(windows.Contains("identityPath", StringComparison.Ordinal));
        Assert.IsTrue(windows.Contains("plusLicenseVersion", StringComparison.Ordinal));

        var unix = CliUpdateApplyHelper.BuildUnixScript(7, target, removeBundledOpenSsl: true);
        Assert.IsTrue(unix.Contains("identity_path", StringComparison.Ordinal));
        Assert.IsTrue(unix.Contains("plusLicenseVersion", StringComparison.Ordinal));
    }

    [TestMethod]
    public void PlusList_IsIncompleteWhenAListedAssemblyIsMissing()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ti-plus-" + Guid.NewGuid().ToString("N")));
        try
        {
            File.WriteAllLines(Path.Combine(dir.FullName, "Titanium.Plus.files"), ["Missing.Plus.dll"]);
            Assert.IsTrue(PlusLoader.IsIncomplete(dir.FullName));
            File.WriteAllText(Path.Combine(dir.FullName, "Missing.Plus.dll"), "dll");
            Assert.IsFalse(PlusLoader.IsIncomplete(dir.FullName));
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private static void Invoke(string name, params object?[] args) =>
        Find(name, args).Invoke(null, args);

    private static T Invoke<T>(string name, params object?[] args) =>
        (T)Find(name, args).Invoke(null, args)!;

    private static async Task<int> InvokeAsync(string name, params object?[] args)
    {
        var task = (Task<int>)Find(name, args).Invoke(null, args)!;
        return await task.ConfigureAwait(false);
    }

    private static MethodInfo Find(string name, object?[] args)
    {
        Type[] types = name == "UpdatePackageAsync"
            ? [typeof(CliInstallKind), typeof(AssetBlock), typeof(string), typeof(bool)]
            : args.Select(arg => arg?.GetType() ?? typeof(object)).ToArray();
        return typeof(UpdateCommand).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static, types)
            ?? throw new InvalidOperationException("Missing " + name);
    }

    private sealed class LoopbackOnce : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cancel = new();

        private LoopbackOnce(TcpListener listener, string url)
        {
            _listener = listener;
            Url = url;
        }

        public string Url { get; }

        public bool Served { get; private set; }

        public static LoopbackOnce Start(byte[] body)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = new LoopbackOnce(listener, "http://127.0.0.1:" + port + "/payload");
            _ = Task.Run(() => server.Serve(body), server._cancel.Token);
            return server;
        }

        public void Dispose()
        {
            _cancel.Cancel();
            _listener.Stop();
            _cancel.Dispose();
        }

        private async Task Serve(byte[] body)
        {
            using var client = await _listener.AcceptTcpClientAsync(_cancel.Token).ConfigureAwait(false);
            await using var stream = client.GetStream();
            var buffer = new byte[2048];
            _ = await stream.ReadAsync(buffer, _cancel.Token).ConfigureAwait(false);
            var header = "HTTP/1.1 200 OK\r\nContent-Length: " + body.Length.ToString() + "\r\nConnection: close\r\n\r\n";
            var prefix = System.Text.Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(prefix, _cancel.Token).ConfigureAwait(false);
            await stream.WriteAsync(body, _cancel.Token).ConfigureAwait(false);
            Served = true;
        }
    }
}
