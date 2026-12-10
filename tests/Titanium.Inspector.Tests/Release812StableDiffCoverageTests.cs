using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using Avalonia.Controls;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Localization;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;
using Titanium.Inspector.Views;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Covers changed lines the stable promotion still reports as uncovered.
/// Homes, CA directories, and process stand-ins are temp folders or injected delegates.
/// The system proxy, certificate stores, and installers are not touched.
/// </summary>
[TestClass]
[DoNotParallelize]
public class Release812StableDiffCoverageTests
{
    private const string InvalidPath = "bad\0path";
    private const string StableChannel = "Stable";
    private const string BetaChannel = "Beta";
    private const string FriendlyName = "Titanium Test";
    private const string ExitArg = "exit";

    [TestMethod]
    public void SessionCacheMigration_SamePathCopyAndLockedCleanup()
    {
        var root = NewTemp("ti-cache");
        var previousHome = SessionBodyDiskCache.HomeForTests;
        var previousLinux = SessionBodyDiskCache.IsLinuxForTests;
        var previousForce = SessionBodyDiskCache.ForceCopyMigrationForTests;
        var previousCopy = SessionBodyDiskCache.CopyTreeForTests;
        SessionBodyDiskCache.HomeForTests = root;
        SessionBodyDiskCache.IsLinuxForTests = true;
        try
        {
            var same = Path.Combine(root, "same");
            Directory.CreateDirectory(same);
            Assert.IsFalse(SessionBodyDiskCache.MigrateLegacyLinuxDirectory(same, same));

            var legacy = Path.Combine(root, "legacy");
            var nested = Path.Combine(legacy, "run");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "1.har"), "captured");
            var target = Path.Combine(root, "moved", "session-cache");
            SessionBodyDiskCache.ForceCopyMigrationForTests = true;
            Assert.IsTrue(SessionBodyDiskCache.MigrateLegacyLinuxDirectory(legacy, target));
            Assert.IsTrue(File.Exists(Path.Combine(target, "run", "1.har")));

            var lockedLegacy = Path.Combine(root, "locked-legacy");
            Directory.CreateDirectory(lockedLegacy);
            File.WriteAllText(Path.Combine(lockedLegacy, "keep.har"), "keep");
            var lockedTarget = Path.Combine(root, "locked-target");
            FileStream? held = null;
            SessionBodyDiskCache.CopyTreeForTests = (_, dest) =>
            {
                Directory.CreateDirectory(dest);
                held = new FileStream(
                    Path.Combine(dest, "partial.har"),
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None);
                throw new IOException("copy stopped");
            };
            Assert.IsFalse(SessionBodyDiskCache.MigrateLegacyLinuxDirectory(lockedLegacy, lockedTarget));
            held?.Dispose();
            Assert.IsFalse(Directory.Exists(lockedTarget));
        }
        finally
        {
            SessionBodyDiskCache.CopyTreeForTests = previousCopy;
            SessionBodyDiskCache.ForceCopyMigrationForTests = previousForce;
            SessionBodyDiskCache.IsLinuxForTests = previousLinux;
            SessionBodyDiskCache.HomeForTests = previousHome;
            TryDelete(root);
        }
    }

    [TestMethod]
    public void LinuxUninstall_SandboxedHomeRemovesOnlyThatTree()
    {
        var home = NewTemp("ti-linux");
        var ca = NewTemp("ti-ca");
        var previousRoot = LinuxUninstall.IsRootForTests;
        var previousDir = LinuxUninstall.SystemCaDirectory;
        var previousRefresh = LinuxUninstall.RefreshSystemCaStore;
        var previousRun = LinuxUninstall.CertutilRunForTests;
        var previousCapture = LinuxUninstall.CertutilCaptureForTests;
        var previousPem = LinuxUninstall.UntrustRootCertificatePem;
        var previousCertutil = LinuxUninstall.CertutilPath;
        var previousIcon = LinuxUninstall.IconRootOverrideForTests;
        try
        {
            var options = new LinuxUninstallOptions
            {
                HomeOverride = home,
                System = true,
                PurgeData = true,
                FriendlyName = FriendlyName,
            };
            Assert.IsTrue(options.IsSandboxed);
            Assert.IsTrue(LinuxUninstall.SystemCaFileName(FriendlyName).EndsWith(".crt", StringComparison.Ordinal));

            LinuxUninstall.IsRootForTests = true;
            LinuxUninstall.SystemCaDirectory = ca;
            LinuxUninstall.RefreshSystemCaStore = static () => false;
            LinuxUninstall.CertutilPath = "certutil";
            LinuxUninstall.UntrustRootCertificatePem = "PEM";
            LinuxUninstall.CertutilCaptureForTests = static (_, _) => (true, "PEM");
            LinuxUninstall.CertutilRunForTests = static (_, _) => 0;

            Directory.CreateDirectory(Path.Combine(home, ".pki", "nssdb"));
            var iconRoot = Path.Combine(home, "icons");
            var iconDir = Path.Combine(iconRoot, "48x48", "apps");
            Directory.CreateDirectory(iconDir);
            File.WriteAllText(Path.Combine(iconDir, LinuxUninstall.IconIdForTests + ".png"), "icon");
            LinuxUninstall.IconRootOverrideForTests = iconRoot;

            var launcherDir = Path.Combine(home, ".local", "bin");
            Directory.CreateDirectory(launcherDir);
            var launcher = Path.Combine(launcherDir, "titanium-inspector");
            File.WriteAllText(launcher, "bin");

            var crt = Path.Combine(ca, LinuxUninstall.SystemCaFileName(FriendlyName));
            File.WriteAllText(crt, "cert");
            Directory.CreateDirectory(Path.Combine(home, ".config", "TitaniumInspector"));

            var logs = new List<string>();
#pragma warning disable CA1416 // LinuxUninstall is linux-only; this test supplies a scratch home
            var code = LinuxUninstall.Run(options, logs.Add);
#pragma warning restore CA1416
            Assert.AreEqual(0, code);
            Assert.IsFalse(File.Exists(crt));
            Assert.IsFalse(File.Exists(launcher));
            Assert.IsTrue(logs.Exists(static line => line.Contains("Skipped the system proxy", StringComparison.Ordinal)));

            var missing = Invoke<bool>(typeof(LinuxUninstall), "RemoveSystemTrust", FriendlyName, new Action<string>(_ => { }));
            Assert.IsFalse(missing);

            File.WriteAllText(crt, "cert");
            var blockedLogs = new List<string>();
            using (var held = new FileStream(crt, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                held.WriteByte(1);
                var blocked = Invoke<bool>(typeof(LinuxUninstall), "RemoveSystemTrust", FriendlyName, new Action<string>(blockedLogs.Add));
                if (OperatingSystem.IsWindows())
                    Assert.IsFalse(blocked);
                else
                    Assert.IsTrue(blocked);
            }

            if (OperatingSystem.IsWindows())
                Assert.IsTrue(blockedLogs.Count > 0);
            else
                Assert.IsFalse(File.Exists(crt));

            var policyLogs = new List<string>();
            var policy = Invoke<bool>(typeof(LinuxUninstall), "RemoveBrowserCaPolicy", "bad\0home", new Action<string>(policyLogs.Add));
            Assert.IsFalse(policy);
            Assert.AreEqual(0, policyLogs.Count);

            LinuxUninstall.CertutilCaptureForTests = static (_, _) => (false, "");
            Assert.IsFalse(LinuxUninstall.NicknameHoldsOurCertificate("certutil", home, "nick", "PEM"));

            LinuxUninstall.CertutilCaptureForTests = null;
            Assert.IsFalse(LinuxUninstall.NicknameHoldsOurCertificate(MissingTool, home, "nick", "PEM"));

            var locked = Path.Combine(home, "locked.txt");
            var deleteLogs = new List<string>();
            using (var held = new FileStream(locked, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                held.WriteByte(2);
                Invoke(typeof(LinuxUninstall), "TryDelete", locked, new Action<string>(deleteLogs.Add));
            }

            Assert.IsTrue(deleteLogs.Count > 0);
        }
        finally
        {
            LinuxUninstall.IconRootOverrideForTests = previousIcon;
            LinuxUninstall.CertutilPath = previousCertutil;
            LinuxUninstall.UntrustRootCertificatePem = previousPem;
            LinuxUninstall.CertutilCaptureForTests = previousCapture;
            LinuxUninstall.CertutilRunForTests = previousRun;
            LinuxUninstall.RefreshSystemCaStore = previousRefresh;
            LinuxUninstall.SystemCaDirectory = previousDir;
            LinuxUninstall.IsRootForTests = previousRoot;
            TryDelete(home);
            TryDelete(ca);
        }
    }

    [TestMethod]
    public void DesktopUninstall_PurgesOnlyTheScratchHome()
    {
        var home = NewTemp("ti-purge");
        var options = new DesktopUninstallOptions
        {
            HomeOverride = home,
            PurgeData = true,
            FriendlyName = FriendlyName,
        };
        Assert.IsTrue(options.IsSandboxed);
        var config = Path.Combine(home, ".config", "TitaniumInspector");
        Directory.CreateDirectory(config);
        var settings = Path.Combine(config, "settings.json");
        File.WriteAllText(settings, "{}");
        var logs = new List<string>();
        var previousFamily = DesktopUninstall.FamilyForTests;
        var previousSteps = DesktopUninstall.StepsForTests;
        DesktopUninstall.FamilyForTests = DesktopUninstall.Family.Windows;
        DesktopUninstall.StepsForTests = new DesktopUninstall.Steps(
            static () => { },
            static () => false,
            static () => false,
            "done");
        try
        {
            using (var held = new FileStream(settings, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                held.WriteByte(1);
                var code = DesktopUninstall.Run(options, logs.Add);
                Assert.AreEqual(0, code);
            }

            Assert.IsTrue(logs.Exists(static line => line.Contains("Skipped the root CA", StringComparison.Ordinal)));
            if (OperatingSystem.IsWindows())
                Assert.IsTrue(logs.Exists(static line => line.Contains("Could not remove", StringComparison.Ordinal)));

            var (shell, args) = HostShell("exit 0");
            var quiet = Invoke<bool>(typeof(DesktopUninstall), "RunQuiet", shell, args);
            Assert.IsTrue(quiet);
            var missing = Invoke<bool>(typeof(DesktopUninstall), "RunQuiet", MissingTool, SingleArg);
            Assert.IsFalse(missing);
        }
        finally
        {
            DesktopUninstall.StepsForTests = previousSteps;
            DesktopUninstall.FamilyForTests = previousFamily;
            TryDelete(home);
        }
    }

    [TestMethod]
    public void UpdatePaths_ExerciseLinuxAndAppImageBranches()
    {
        var root = NewTemp("ti-update");
        var previousLinux = UpdateService.IsLinuxForTests;
        var previousMac = UpdateService.IsMacOsForTests;
        var previousImage = UpdateService.AppImagePathForTests;
        var previousDir = UpdateService.AppDirForTests;
        var previousProbe = UpdateService.LinuxDefaultInstallDirProbe;
        var previousApp = Environment.GetEnvironmentVariable("APPIMAGE");
        var previousAppDir = Environment.GetEnvironmentVariable("APPDIR");
        try
        {
            Assert.IsFalse(UpdateService.IsRunningFromDmgProbe());
            Assert.IsFalse(Invoke<bool>(typeof(UpdateService), "IsRunningFromDmg"));
            Assert.AreEqual(string.Empty, UpdateService.LinuxDefaultInstallDirProbe());
            var work = UpdateService.CreateUpdateWorkDirForTests();
            Assert.IsTrue(Directory.Exists(work));
            Directory.Delete(work, recursive: true);

            UpdateService.AppImagePathForTests = null;
            UpdateService.AppDirForTests = null;
            Environment.SetEnvironmentVariable("APPIMAGE", Path.Combine(root, "app.AppImage"));
            Environment.SetEnvironmentVariable("APPDIR", "");
            Assert.IsNull(UpdateService.RunningAppImagePath());
            Assert.IsFalse(UpdateService.AppImageFolderIsWritable(InvalidPath));
            Assert.IsFalse(UpdateService.FolderIsWritable(InvalidPath));

            UpdateService.IsLinuxForTests = true;
            var share = Path.Combine(root, "share");
            Directory.CreateDirectory(share);
            UpdateService.LinuxDefaultInstallDirProbe = () => share;
            var install = Path.Combine(share, "app");
            Directory.CreateDirectory(install);
            UpdateService.LinuxDefaultInstallDirProbe = () => share;
            var shareArgs = new object?[] { install, "", "" };
            var used = (bool)Find(typeof(UpdateService), "TryUseLinuxLocalShare", shareArgs).Invoke(null, shareArgs)!;
            Assert.IsTrue(used);

            var image = Path.Combine(root, "running.AppImage");
            File.WriteAllText(image, "image");
            UpdateService.AppImagePathForTests = image;
            var relaunchArgs = new object?[] { root, Path.Combine(root, "TitaniumInspector") };
            var relaunch = Find(typeof(UpdateService), "PreferAppImageRelaunch", relaunchArgs).Invoke(null, relaunchArgs);
            Assert.IsNotNull(relaunch);
            Assert.IsTrue(UpdateService.IsRunningAppImage());

            var manifest = new InspectorReleaseManifest
            {
                Products = new InspectorProductsBlock
                {
                    Inspector = new InspectorProductAssets
                    {
                        Assets = new Dictionary<string, ManifestAsset>
                        {
                            ["win-x64.AppImage"] = new() { Url = "http://127.0.0.1/app" },
                        },
                    },
                },
            };
            var resolved = UpdateService.ResolveAsset(manifest);
            Assert.AreEqual(UpdateApplyKind.AppImage, resolved.Kind);
            Assert.IsNotNull(resolved.Asset);

            var deb = ResolveLinux(UpdateApplyKind.Deb, "win-x64.deb");
            var rpm = ResolveLinux(UpdateApplyKind.Rpm, "win-x64.rpm");
            var plain = ResolveLinux(UpdateApplyKind.Zip, "win-x64");
            Assert.IsNotNull(deb);
            Assert.IsNotNull(rpm);
            Assert.AreEqual(UpdateApplyKind.Deb, deb.Value.Kind);
            Assert.AreEqual(UpdateApplyKind.Rpm, rpm.Value.Kind);
            Assert.IsNull(plain);
        }
        finally
        {
            UpdateService.IsLinuxForTests = previousLinux;
            UpdateService.IsMacOsForTests = previousMac;
            UpdateService.AppImagePathForTests = previousImage;
            UpdateService.AppDirForTests = previousDir;
            UpdateService.LinuxDefaultInstallDirProbe = previousProbe;
            Environment.SetEnvironmentVariable("APPIMAGE", previousApp);
            Environment.SetEnvironmentVariable("APPDIR", previousAppDir);
            TryDelete(root);
        }
    }

    [TestMethod]
    public void MacBundlePaths_FollowTheTestBaseDirectory()
    {
        var root = NewTemp("ti-bundle");
        var macOs = Path.Combine(root, "parent", "Titanium.app", "Contents", "MacOS");
        Directory.CreateDirectory(macOs);
        var previousBase = AppContext.BaseDirectory;
        var previousMac = UpdateService.IsMacOsForTests;
        var previousLinux = UpdateService.IsLinuxForTests;
        try
        {
            AppDomain.CurrentDomain.SetData("APP_CONTEXT_BASE_DIRECTORY", macOs);
            Assert.IsTrue(AppContext.BaseDirectory.Contains(".app", StringComparison.OrdinalIgnoreCase));
            UpdateService.IsMacOsForTests = true;
            UpdateService.IsLinuxForTests = false;

            var reason = UpdateService.RefuseApplyReason();
            Assert.IsTrue(reason is null || reason.Contains("not writable", StringComparison.Ordinal));

            var zipPaths = Find(typeof(UpdateService), "ResolveApplyInstallPaths", [UpdateApplyKind.Zip]).Invoke(null, [UpdateApplyKind.Zip]);
            var dmgPaths = Find(typeof(UpdateService), "ResolveApplyInstallPaths", [UpdateApplyKind.MacDmg]).Invoke(null, [UpdateApplyKind.MacDmg]);
            Assert.IsNotNull(zipPaths);
            Assert.IsNotNull(dmgPaths);

            var manifest = new InspectorReleaseManifest
            {
                Products = new InspectorProductsBlock
                {
                    Inspector = new InspectorProductAssets
                    {
                        Assets = new Dictionary<string, ManifestAsset>
                        {
                            ["win-x64.dmg"] = new() { Url = "http://127.0.0.1/app.dmg" },
                        },
                    },
                },
            };
            var resolved = UpdateService.ResolveAsset(manifest);
            Assert.AreEqual(UpdateApplyKind.MacDmg, resolved.Kind);
            Assert.IsNotNull(resolved.Asset);
        }
        finally
        {
            AppDomain.CurrentDomain.SetData("APP_CONTEXT_BASE_DIRECTORY", previousBase);
            UpdateService.IsLinuxForTests = previousLinux;
            UpdateService.IsMacOsForTests = previousMac;
            TryDelete(root);
        }
    }

    [TestMethod]
    public async Task CheckAsync_OffersAChocolateyDowngradeWithoutStartingChocolatey()
    {
        var root = NewTemp("ti-feed");
        var body = """{"version":"1.0.0","channel":"stable"}"""u8.ToArray();
        using var server = LoopbackOnce.Start(body);
        var previousFeed = Environment.GetEnvironmentVariable("TITANIUM_UPDATE_FEED");
        var previousRegistered = WindowsMsiProduct.ChocolateyRegisteredForTests;
        var previousOwns = WindowsMsiProduct.ChocolateyOwnsExeForTests;
        Environment.SetEnvironmentVariable("TITANIUM_UPDATE_FEED", server.Url);
        WindowsMsiProduct.ChocolateyRegisteredForTests = static () => true;
        WindowsMsiProduct.ChocolateyOwnsExeForTests = static _ => true;
        try
        {
            var settings = new SettingsService(Path.Combine(root, "settings.json"));
            settings.Current.InstalledReleaseChannel = BetaChannel;
            settings.Current.InstalledReleaseTag = "9.9.9";
            settings.Current.UpdateChannel = StableChannel;
            var service = new UpdateService(settings, static () => new HttpClient());
            var result = await service.CheckAsync();
            Assert.AreEqual(UpdateOfferKind.Downgrade, result.OfferKind);
            Assert.AreEqual(UpdateApplyKind.Chocolatey, result.ApplyKind);
            Assert.IsTrue(result.Message.Contains("Install older", StringComparison.Ordinal));
            Assert.IsTrue(server.Served);
        }
        finally
        {
            WindowsMsiProduct.ChocolateyOwnsExeForTests = previousOwns;
            WindowsMsiProduct.ChocolateyRegisteredForTests = previousRegistered;
            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_FEED", previousFeed);
            TryDelete(root);
        }
    }




    [TestMethod]
    public void ApplyScripts_IncludeDebRpmAndDiskImageBranches()
    {
        var deb = UpdateApplyHelper.BuildUnixScript(
            4,
            "/tmp/pkg.deb",
            "/opt/app",
            "/opt/app/TitaniumInspector",
            "1.2.3",
            StableChannel,
            new UpdateScriptOptions(Kind: UpdateApplyKind.Deb, ExpectedSha256: "abc"));
        Assert.IsTrue(deb.Contains("apt-get", StringComparison.Ordinal));
        Assert.IsTrue(deb.Contains("expected_sha", StringComparison.Ordinal));

        var rpm = UpdateApplyHelper.BuildUnixScript(
            4,
            "/tmp/pkg.rpm",
            "/opt/app",
            "/opt/app/TitaniumInspector",
            "1.2.3",
            StableChannel,
            new UpdateScriptOptions(Kind: UpdateApplyKind.Rpm, Downgrade: true));
        Assert.IsTrue(rpm.Contains("downgrade", StringComparison.Ordinal));
        Assert.IsTrue(rpm.Contains("zypper", StringComparison.Ordinal));

        var image = UpdateApplyHelper.BuildUnixScript(
            4,
            "/tmp/app.dmg",
            "/Applications",
            "/Applications/Titanium.app",
            "1.2.3-beta",
            StableChannel,
            new UpdateScriptOptions(Kind: UpdateApplyKind.MacDmg));
        Assert.IsTrue(image.Contains("hdiutil", StringComparison.Ordinal));
        Assert.IsTrue(image.Contains("codesign", StringComparison.Ordinal));
    }


    [TestMethod]
    public void SnapshotAndWritableProbes_ReportBadPaths()
    {
        Assert.IsFalse(WindowsMsiProduct.FilesSnapshotNamesExe("foo:bar", "C:\\app\\TitaniumInspector.exe"));
        Assert.IsFalse(WindowsMsiProduct.FilesSnapshotNamesExe("C:\\other\\TitaniumInspector.exe", "foo:bar"));
        Assert.IsFalse(WindowsMsiProduct.FilesSnapshotNamesExe("C:\\other\\app.exe", "C:\\app\\TitaniumInspector.exe"));
        Assert.IsFalse(UpdateService.FolderIsWritable(new string('a', 300)));
    }

    [TestMethod]
    public void DockCleanup_RemovesAScriptedTileWithoutLaunchingTools()
    {
        var root = NewTemp("ti-dock");
        var previousCapture = MacDockCleanup.RunCaptureForTests;
        var previousRun = MacDockCleanup.RunForTests;
        var previousHome = MacDockCleanup.HomeForTests;
        MacDockCleanup.HomeForTests = root;
        MacDockCleanup.RunForTests = static (_, _) => true;
        MacDockCleanup.RunCaptureForTests = static (_, _) => (true, DockPlist);
        try
        {
            var removed = MacDockCleanup.RemoveStaleTiles();
            Assert.AreEqual(1, removed);
            MacDockCleanup.RunCaptureForTests = static (_, _) => (true, "<plist>");
            Assert.AreEqual(0, MacDockCleanup.RemoveStaleTiles());
            Assert.IsTrue(MacDockCleanup.UnregisterFromLaunchServices([Path.Combine(root, "Titanium Inspector.app")]));
            Assert.IsTrue(MacDockCleanup.RestartDock());
            Assert.IsFalse(MacDockCleanup.IsInspectorTile(new System.Xml.Linq.XElement("dict")));
            Assert.AreEqual("/Applications/Titanium Inspector.app", MacDockCleanup.UrlToPath("file:///Applications/Titanium%20Inspector.app"));
        }
        finally
        {
            MacDockCleanup.HomeForTests = previousHome;
            MacDockCleanup.RunForTests = previousRun;
            MacDockCleanup.RunCaptureForTests = previousCapture;
            TryDelete(root);
        }
    }

    [TestMethod]
    public async Task DesktopShell_LaunchesALocalCommandWithoutAFileManager()
    {
        var empty = await DesktopShell.TryRevealFileOrOpenDirectoryAsync("");
        Assert.IsFalse(empty.Ok);
        Assert.IsFalse(string.IsNullOrEmpty(empty.Error));

        var directory = NewTemp("ti-open");
        try
        {
            var opened = DesktopShell.TryOpenDirectory(directory, OSPlatform.Linux, out var error);
            Assert.IsFalse(opened);
            Assert.IsFalse(string.IsNullOrEmpty(error));

            var (shell, exitArgs) = HostShell("exit 0");
            var launched = Launch(
                new DesktopShell.ShellCommand(shell, exitArgs),
                trustExitCode: false,
                onOpened: static () => throw new InvalidOperationException("foreground yield failed"),
                out var launchError);
            Assert.IsTrue(launched, launchError);

            int? pid = null;
            var previous = DesktopShell.LaunchedForTests;
            DesktopShell.LaunchedForTests = id => pid = id;
            try
            {
                var (_, lingerArgs) = HostShell(OperatingSystem.IsWindows() ? "ping 127.0.0.1 -n 8" : "sleep 2");
                var handedOff = Launch(
                    new DesktopShell.ShellCommand(shell, lingerArgs),
                    trustExitCode: true,
                    onOpened: null,
                    out var handoffError);
                Assert.IsTrue(handedOff, handoffError);
                Assert.IsNotNull(pid);
            }
            finally
            {
                DesktopShell.LaunchedForTests = previous;
                StopProcess(pid);
            }

            var (_, failArgs) = HostShell("exit 4");
            var failed = Launch(
                new DesktopShell.ShellCommand(shell, failArgs),
                trustExitCode: true,
                onOpened: null,
                out var failError);
            Assert.IsFalse(failed);
            Assert.IsFalse(string.IsNullOrEmpty(failError));

            var resolvedSlash = Invoke<string>(typeof(DesktopShell), "ResolveExecutable", shell!);
            Assert.AreEqual(shell, resolvedSlash);
            var resolvedName = Invoke<string>(typeof(DesktopShell), "ResolveExecutable", "xdg-open");
            Assert.IsFalse(string.IsNullOrEmpty(resolvedName));
            var missingOpener = Invoke<string>(typeof(DesktopShell), "ResolveExecutable", "titanium-missing-opener");
            Assert.AreEqual("titanium-missing-opener", missingOpener);

            int? killed = null;
            DesktopShell.LaunchedForTests = id =>
            {
                killed = id;
                try
                {
                    using var child = Process.GetProcessById(id);
                    child.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    Assert.AreEqual(id, killed);
                }
            };
            try
            {
                var interrupted = Launch(
                    new DesktopShell.ShellCommand(shell!, ["/c", "ping", "127.0.0.1", "-n", "6"]),
                    trustExitCode: true,
                    onOpened: null,
                    out var interruptedError);
                Assert.IsFalse(interrupted);
                Assert.IsFalse(string.IsNullOrEmpty(interruptedError));
                Assert.IsNotNull(killed);
            }
            finally
            {
                DesktopShell.LaunchedForTests = null;
                StopProcess(killed);
            }
        }
        finally
        {
            TryDelete(directory);
        }
    }

    [TestMethod]
    public async Task ViewModel_LinuxHostAndTrustRecheckStayIdle()
    {
        var root = NewTemp("ti-vm");
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        try
        {
            var settings = new SettingsService(Path.Combine(root, "settings.json"));
            settings.Current.AutoStartCapture = false;
            settings.Current.AutoSystemProxyOnStart = false;
            settings.Save();
            var registry = new SessionRegistry();
            var interception = new InterceptionService(new RecordingSystemProxyController())
            {
                UseInMemoryTrustState = true,
            };
            var vm = new MainWindowViewModel(new InspectorViewModelServices(
                new SessionStreamBuffer(registry),
                registry,
                new UpdateService(settings),
                settings,
                interception,
                new ScriptedInspectorDialogs(),
                new ScriptedInspectorPathPicker()));
            Assert.IsFalse(vm.IsLinuxHost);
            Assert.IsFalse(interception.IsRunning);

            var recheck = typeof(MainWindowViewModel).GetMethod(
                "ReverifyDecryptTrustInBackgroundAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(recheck);
            var pending = (Task)recheck.Invoke(vm, null)!;
            await pending.ConfigureAwait(false);
            Assert.IsTrue(pending.IsCompletedSuccessfully);

            var wait = typeof(MainWindowViewModel).GetMethod(
                "WaitForFirstFrameAsync",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(wait);
            await session.Dispatch(async () =>
            {
                var onUi = (Task<bool>)wait.Invoke(vm, [TimeSpan.FromMilliseconds(20)])!;
                Assert.IsTrue(await onUi.ConfigureAwait(true));
            }, CancellationToken.None);
            var offUi = (Task<bool>)wait.Invoke(vm, [TimeSpan.FromMilliseconds(20)])!;
            Assert.IsTrue(await offUi.ConfigureAwait(false));

            await session.Dispatch(() =>
            {
                var window = new Window();
                window.Close();
                var apply = typeof(TopmostActivationGuard).GetMethod(
                    "ApplyDirect",
                    BindingFlags.Static | BindingFlags.NonPublic);
                Assert.IsNotNull(apply);
                apply.Invoke(null, [window, false]);
                Assert.IsFalse(window.IsVisible);
            }, CancellationToken.None);
        }
        finally
        {
            TryDelete(root);
        }
    }

    [TestMethod]
    public void UnwritableFolder_RefusesTheMacBundleAndTheProbe()
    {
        var root = NewTemp("ti-lock");
        var parent = Path.Combine(root, "parent");
        var macOs = Path.Combine(parent, "Titanium.app", "Contents", "MacOS");
        Directory.CreateDirectory(macOs);
        var previousBase = AppContext.BaseDirectory;
        var previousMac = UpdateService.IsMacOsForTests;
        var previousLinux = UpdateService.IsLinuxForTests;
        try
        {
            DenyCreate(parent);
            Assert.IsFalse(UpdateService.FolderIsWritable(parent));

            AppDomain.CurrentDomain.SetData("APP_CONTEXT_BASE_DIRECTORY", macOs);
            UpdateService.IsMacOsForTests = true;
            UpdateService.IsLinuxForTests = false;
            var reason = UpdateService.RefuseApplyReason();
            Assert.IsNotNull(reason);
            Assert.IsTrue(reason.Contains("not writable", StringComparison.Ordinal));
        }
        finally
        {
            UpdateService.IsMacOsForTests = previousMac;
            UpdateService.IsLinuxForTests = previousLinux;
            AppDomain.CurrentDomain.SetData("APP_CONTEXT_BASE_DIRECTORY", previousBase);
            AllowCreate(parent);
            TryDelete(root);
        }
    }

    [TestMethod]
    public void OptionRecords_DistinguishScratchCopies()
    {
        var desktop = new DesktopUninstallOptions { PurgeData = true, HomeOverride = "scratch" };
        var desktopOther = desktop with { PurgeData = false };
        Assert.IsFalse(desktop.Equals(desktopOther));

        var linux = new LinuxUninstallOptions
        {
            System = true,
            PurgeData = true,
            HomeOverride = "scratch",
            FriendlyName = FriendlyName,
        };
        var linuxOther = linux with { System = false };
        Assert.IsFalse(linux.Equals(linuxOther));
    }

    [TestMethod]
    public void CachedProcessName_StampsAndABrokenLookupStops()
    {
        var interception = new InterceptionService(new RecordingSystemProxyController())
        {
            UseInMemoryTrustState = true,
        };
        var snap = new SessionSnapshot { Url = "https://example.test/a", Host = "example.test" };
        var known = new Lazy<int>(() => 42);
        Assert.AreEqual(42, known.Value);

        var remember = typeof(InterceptionService).GetMethod(
            "RememberProcessName",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var stamp = typeof(InterceptionService).GetMethod(
            "TryStampCachedClientProcess",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(remember);
        Assert.IsNotNull(stamp);
        remember.Invoke(interception, new object?[] { 42, "titanium" });
        var stamped = (bool)stamp.Invoke(interception, new object[] { snap, known })!;
        Assert.IsTrue(stamped);
        Assert.AreEqual("titanium", snap.ProcessName);

        var brokenSnap = new SessionSnapshot();
        var broken = new Lazy<int>(() => throw new InvalidOperationException("pid"));
        var workType = typeof(InterceptionService).GetNestedType("ProcessResolveWork", BindingFlags.NonPublic);
        Assert.IsNotNull(workType);
        var work = Activator.CreateInstance(
            workType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: new object[] { brokenSnap, broken },
            culture: null);
        Assert.IsNotNull(work);
        var apply = typeof(InterceptionService).GetMethod(
            "ApplyResolvedProcess",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.IsNotNull(apply);
        apply.Invoke(interception, new[] { work });
        Assert.AreEqual("titanium", snap.ProcessName);
    }

    [TestMethod]
    public async Task ClosedWindow_DropsALateFlowDirectionUpdate()
    {
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        Window? window = null;
        try
        {
            await session.Dispatch(() =>
            {
                window = new Window();
                LanguageService.AttachWindow(window);
                Assert.IsNotNull(window);
            }, CancellationToken.None);

            Assert.IsNotNull(window);
            await Task.Run(() => LanguageService.PinForTests(LanguageService.English)).ConfigureAwait(true);
            Avalonia.Threading.Dispatcher.UIThread.Post(() => window.Close(), Avalonia.Threading.DispatcherPriority.Send);
            await session.Dispatch(
                () => Assert.AreEqual(LanguageService.English, LanguageService.Instance.ActiveCulture),
                CancellationToken.None);
            Assert.IsFalse(window.IsVisible);
        }
        finally
        {
            LanguageService.PinForTests(LanguageService.English);
        }
    }

    [TestMethod]
    public async Task ClipboardCopy_UsesTheHeadlessWindowWhenItHasOne()
    {
        var root = NewTemp("ti-clip");
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        var previousWindow = MainWindowViewModel.MainWindowForTests;
        try
        {
            var settings = new SettingsService(Path.Combine(root, "settings.json"));
            var registry = new SessionRegistry();
            var vm = new MainWindowViewModel(new InspectorViewModelServices(
                new SessionStreamBuffer(registry),
                registry,
                new UpdateService(settings),
                settings,
                new InterceptionService(new RecordingSystemProxyController()) { UseInMemoryTrustState = true },
                new ScriptedInspectorDialogs(),
                new ScriptedInspectorPathPicker()));
            var snap = new SessionSnapshot { Url = "https://example.test/a", Host = "example.test" };
            vm.SelectedSession = snap;

            await session.Dispatch(async () =>
            {
                var window = new Window();
                MainWindowViewModel.MainWindowForTests = () => window;
                try
                {
                    var copy = typeof(MainWindowViewModel).GetMethod(
                        "CopyUrlAsync",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    var write = typeof(MainWindowViewModel).GetMethod(
                        "CopyTextToClipboardAsync",
                        BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.IsNotNull(copy);
                    Assert.IsNotNull(write);
                    await ((Task)copy.Invoke(vm, null)!).ConfigureAwait(true);
                    await ((Task)write.Invoke(null, new object[] { "curl" })!).ConfigureAwait(true);
                    Assert.IsTrue(vm.StatusText.Contains("Copied", StringComparison.Ordinal));

                    var main = new MainWindow { DataContext = vm };
                    var hold = typeof(MainWindow).GetMethod(
                        "UpdateStatusCopyHold",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.IsNotNull(hold);
                    hold.Invoke(main, null);
                    Assert.IsFalse(vm.IsLinuxHost);
                }
                finally
                {
                    window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            MainWindowViewModel.MainWindowForTests = previousWindow;
            TryDelete(root);
        }
    }

    [TestMethod]
    public async Task DeclinedLicense_StopsAutostartBeforeCapture()
    {
        var root = NewTemp("ti-license");
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        var previousWindow = MainWindowViewModel.MainWindowForTests;
        try
        {
            var settings = new SettingsService(Path.Combine(root, "settings.json"));
            var dialogs = new ScriptedInspectorDialogs { LicenseTermsResult = false };
            var registry = new SessionRegistry();
            var vm = new MainWindowViewModel(new InspectorViewModelServices(
                new SessionStreamBuffer(registry),
                registry,
                new UpdateService(settings),
                settings,
                new InterceptionService(new RecordingSystemProxyController()) { UseInMemoryTrustState = true },
                dialogs,
                new ScriptedInspectorPathPicker()));
            await session.Dispatch(async () =>
            {
                var window = new Window();
                MainWindowViewModel.MainWindowForTests = () => window;
                try
                {
                    await vm.TryAutoStartAsync().ConfigureAwait(true);
                    Assert.IsFalse(window.IsVisible);
                    Assert.AreEqual(1, dialogs.LicenseTermsCalls);
                }
                finally
                {
                    if (window.IsVisible)
                        window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            MainWindowViewModel.MainWindowForTests = previousWindow;
            TryDelete(root);
        }
    }

    [TestMethod]
    public void RelatedProductRead_ReturnsAnInstallerStatus()
    {
        var method = typeof(WindowsMsiProduct).GetMethod(
            "ReadRelatedProduct",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.IsNotNull(method);
        object? row = null;
        for (uint index = 0; index < 4; index++)
        {
            row = method.Invoke(null, new object[] { index });
            Assert.IsNotNull(row);
        }
    }

    [TestMethod]
    public void DetachedApply_WritesTheHelperBesideTheScratchPackage()
    {
        var dir = NewTemp("ti-apply");
        var package = Path.Combine(dir, "payload.bin");
        File.WriteAllBytes(package, [1, 2, 3, 4]);
        var script = Path.Combine(dir, "apply-update.ps1");
        var before = ProcessIds("powershell");
        try
        {
            // The helper waits for this process, and the payload is not a zip, so a missed
            // stop cannot copy files or start an installer before the test host exits.
            UpdateApplyHelper.StartDetached(
                Environment.ProcessId,
                package,
                dir,
                Path.Combine(dir, "TitaniumInspector.exe"),
                "1.2.3",
                StableChannel,
                new UpdateScriptOptions(Kind: UpdateApplyKind.Zip));
            var text = File.ReadAllText(script);
            Assert.IsTrue(text.Contains("$installDir", StringComparison.Ordinal));
            Assert.IsTrue(text.Contains(dir, StringComparison.Ordinal));
            Assert.IsFalse(text.Contains("msiexec", StringComparison.OrdinalIgnoreCase));
            Assert.IsFalse(File.Exists(Path.Combine(dir, "TitaniumInspector.exe")));
        }
        finally
        {
            StopNewProcesses("powershell", before);
            TryDelete(dir);
        }
    }

    [TestMethod]
    public async Task PortableUninstall_ClosesTheWindowAfterACleanChild()
    {
        var root = NewTemp("ti-uninstall");
        using var session = HeadlessSession.Start(typeof(StatusThemeSwitchTests));
        var previousWindow = MainWindowViewModel.MainWindowForTests;
        var previousCode = WindowsMsiProduct.ProductCodeForTests;
        var previousCulture = LanguageService.Instance.ActiveCulture;
        try
        {
            LanguageService.PinForTests(LanguageService.English);
            WindowsMsiProduct.ProductCodeForTests = static _ => null;
            var settings = new SettingsService(Path.Combine(root, "settings.json"));
            var registry = new SessionRegistry();
            var vm = new MainWindowViewModel(new InspectorViewModelServices(
                new SessionStreamBuffer(registry),
                registry,
                new UpdateService(settings),
                settings,
                new InterceptionService(new RecordingSystemProxyController()) { UseInMemoryTrustState = true },
                new ScriptedInspectorDialogs(),
                new ScriptedInspectorPathPicker()));
            await session.Dispatch(async () =>
            {
                var window = new Window();
                MainWindowViewModel.MainWindowForTests = () => window;
                try
                {
                    await vm.FinishLaunchedUninstallAsync(0, null, purgeData: false).ConfigureAwait(true);
                    Assert.IsFalse(window.IsVisible);
                    Assert.IsTrue(vm.StatusText.Contains("Uninstalled", StringComparison.Ordinal));
                }
                finally
                {
                    if (window.IsVisible)
                        window.Close();
                }
            }, CancellationToken.None);
        }
        finally
        {
            WindowsMsiProduct.ProductCodeForTests = previousCode;
            MainWindowViewModel.MainWindowForTests = previousWindow;
            LanguageService.PinForTests(previousCulture);
            TryDelete(root);
        }
    }

#pragma warning disable CA1416 // Windows ACL edit is only invoked from the Windows coverage host
    private static void DenyCreate(string directory)
    {
        var account = WindowsIdentity.GetCurrent().Name;
        var code = RunIcacls(directory, "/deny", account + ":(WD,AD,DC)");
        Assert.AreEqual(0, code);
    }

    private static void AllowCreate(string directory)
    {
        if (!Directory.Exists(directory))
            return;

        var account = WindowsIdentity.GetCurrent().Name;
        var code = RunIcacls(directory, "/remove:d", account);
        Assert.IsTrue(code == 0 || !Directory.Exists(directory));
    }
#pragma warning restore CA1416

    private static int RunIcacls(string directory, string verb, string account)
    {
        var icacls = Path.Combine(Environment.SystemDirectory, "icacls.exe");
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = icacls,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { directory, verb, account },
        });
        Assert.IsNotNull(process);
        process.WaitForExit(10_000);
        return process.ExitCode;
    }


    [TestMethod]
    public void LinuxUninstall_ReadsTheKeyFileAndKeepsANonEmptyCacheParent()
    {
        var home = NewTemp("ti-key");
        var previousPem = LinuxUninstall.UntrustRootCertificatePem;
        var previousCertutil = LinuxUninstall.CertutilPath;
        var previousRun = LinuxUninstall.CertutilRunForTests;
        var previousCapture = LinuxUninstall.CertutilCaptureForTests;
        try
        {
            var config = Path.Combine(home, ".config", "TitaniumInspector");
            Directory.CreateDirectory(config);
            var pfx = Path.Combine(config, "rootCert.pfx");
            File.WriteAllText(pfx, "not-a-certificate");
            LinuxUninstall.UntrustRootCertificatePem = null;
            LinuxUninstall.CertutilPath = "certutil";
            LinuxUninstall.CertutilRunForTests = static (_, _) => 0;
            LinuxUninstall.CertutilCaptureForTests = static (_, _) => (false, "");
            var invalidLogs = new List<string>();
            var options = new LinuxUninstallOptions { HomeOverride = home, FriendlyName = FriendlyName };
#pragma warning disable CA1416
            Assert.AreEqual(0, LinuxUninstall.Run(options, invalidLogs.Add));
#pragma warning restore CA1416
            Assert.IsTrue(invalidLogs.Exists(static line => line.Contains("Could not read the root key file", StringComparison.Ordinal)));

            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=Titanium Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
                File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pkcs12, string.Empty));
            }

            var validLogs = new List<string>();
#pragma warning disable CA1416
            Assert.AreEqual(0, LinuxUninstall.Run(options, validLogs.Add));
#pragma warning restore CA1416
            Assert.IsTrue(validLogs.Exists(static line => line.Contains("Found the root key file", StringComparison.Ordinal)));

            var settingsPath = Path.Combine(config, "settings.json");
            var settings = new SettingsService(settingsPath);
            settings.Current.LinuxAppImageInstallPromptDismissed = true;
            settings.Save();
            var kept = new LinuxUninstallOptions { HomeOverride = home, FriendlyName = FriendlyName, PurgeData = false };
            var rearmLogs = new List<string>();
#pragma warning disable CA1416
            Assert.AreEqual(0, LinuxUninstall.Run(kept, rearmLogs.Add));
#pragma warning restore CA1416
            Assert.IsTrue(rearmLogs.Exists(static line => line.Contains("install prompt", StringComparison.Ordinal)));

            var cacheParent = Path.Combine(home, ".cache", "TitaniumInspector");
            Directory.CreateDirectory(cacheParent);
            File.WriteAllText(Path.Combine(cacheParent, "keep.txt"), "keep");
            var install = Path.Combine(home, ".local", "share", LinuxAppRelocation.AppDirName, "payload");
            Directory.CreateDirectory(install);
            File.WriteAllText(Path.Combine(install, "file.txt"), "file");
            var locked = Path.Combine(config, "locked.bin");
            var purgeLogs = new List<string>();
            using (var held = new FileStream(locked, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                held.WriteByte(1);
                var purge = new LinuxUninstallOptions { HomeOverride = home, FriendlyName = FriendlyName, PurgeData = true };
#pragma warning disable CA1416
                Assert.AreEqual(0, LinuxUninstall.Run(purge, purgeLogs.Add));
#pragma warning restore CA1416
            }

            if (OperatingSystem.IsWindows())
            {
                Assert.IsTrue(File.Exists(Path.Combine(cacheParent, "keep.txt")));
                Assert.IsTrue(purgeLogs.Exists(static line => line.Contains("Could not remove", StringComparison.Ordinal)));
            }
            else
            {
                Assert.IsFalse(File.Exists(locked));
            }
        }
        finally
        {
            LinuxUninstall.CertutilCaptureForTests = previousCapture;
            LinuxUninstall.CertutilRunForTests = previousRun;
            LinuxUninstall.CertutilPath = previousCertutil;
            LinuxUninstall.UntrustRootCertificatePem = previousPem;
            TryDelete(home);
        }
    }

    [TestMethod]
    public void MsiPaths_RejectAPathTheRuntimeWillNotNormalize()
    {
        var dir = NewTemp("ti-msi");
        var exe = Path.Combine(dir, "app.exe");
        File.WriteAllText(exe, "exe");
        var previousRoot = Environment.GetEnvironmentVariable("ChocolateyInstall");
        var previousStart = WindowsMsiProduct.StartChocolateyCommandForTests;
        Environment.SetEnvironmentVariable("ChocolateyInstall", dir);
        WindowsMsiProduct.StartChocolateyCommandForTests = null;
        try
        {
            Assert.IsFalse(WindowsMsiProduct.ProcessIsUnderInstallLocation(InvalidPath, exe));
            Assert.IsFalse(WindowsMsiProduct.FilesSnapshotNamesExe("line", InvalidPath));
            Assert.IsFalse(WindowsMsiProduct.FilesSnapshotNamesExe(InvalidPath, exe));
            var started = Invoke<bool>(typeof(WindowsMsiProduct), "StartChocolateyCommand", "list");
            Assert.IsFalse(started);
            Assert.IsFalse(File.Exists(Path.Combine(dir, "bin", "choco.exe")));
        }
        finally
        {
            WindowsMsiProduct.StartChocolateyCommandForTests = previousStart;
            Environment.SetEnvironmentVariable("ChocolateyInstall", previousRoot);
            TryDelete(dir);
        }
    }



    private const string DockPlist =
        """
        <plist version="1.0"><dict><key>persistent-apps</key><array><dict><key>tile-data</key><dict><key>bundle-identifier</key><string>io.github.justcoding121.TitaniumInspector</string></dict></dict></array></dict></plist>
        """;

    private const string MissingTool = "titanium-missing-quiet";

    // CA1861: a constant array argument allocated per call. Shared so the array is not rebuilt.
    private static readonly string[] SingleArg = { "x" };

    private static (UpdateApplyKind Kind, ManifestAsset? Asset)? ResolveLinux(UpdateApplyKind kind, string key)
    {
        var assets = new Dictionary<string, ManifestAsset>
        {
            [key] = new() { Url = "http://127.0.0.1/" + key },
        };
        var args = new object?[] { assets, "win-x64", kind };
        return ((UpdateApplyKind, ManifestAsset?)?)Find(typeof(UpdateService), "ResolveLinuxAsset", args).Invoke(null, args);
    }

    private static bool Launch(DesktopShell.ShellCommand command, bool trustExitCode, Action? onOpened, out string? error)
    {
        var args = new object?[] { command, trustExitCode, onOpened, null };
        var ok = (bool)Find(typeof(DesktopShell), "Launch", args).Invoke(null, args)!;
        error = args[3] as string;
        return ok;
    }

    private static void Invoke(Type type, string name, params object?[] args) =>
        Find(type, name, args).Invoke(null, args);

    private static T Invoke<T>(Type type, string name, params object?[] args) =>
        (T)Find(type, name, args).Invoke(null, args)!;

    private static MethodInfo Find(Type type, string name, object?[] args)
    {
        foreach (var method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (!string.Equals(method.Name, name, StringComparison.Ordinal))
                continue;
            if (method.GetParameters().Length == args.Length)
                return method;
        }

        throw new InvalidOperationException("Missing " + type.Name + "." + name);
    }

    private static void StopProcess(int? pid)
    {
        if (pid is not int child)
            return;

        try
        {
            using var process = Process.GetProcessById(child);
            process.Kill(entireProcessTree: true);
            Assert.IsTrue(process.HasExited || process.Id == child);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            Assert.AreEqual(child, pid);
        }
    }


    private static HashSet<int> ProcessIds(string name)
    {
        var ids = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                ids.Add(process.Id);
            }
            finally
            {
                process.Dispose();
            }
        }

        return ids;
    }

    private static void StopNewProcesses(string name, HashSet<int> before)
    {
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (!before.Contains(process.Id) && !process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                Assert.IsFalse(before.Contains(process.Id));
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static (string File, string[] Args) HostShell(string script)
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Environment.GetEnvironmentVariable("ComSpec");
            Assert.IsFalse(string.IsNullOrEmpty(cmd));
            return (cmd!, ["/c", script]);
        }

        return ("/bin/sh", ["-c", script]);
    }

    private static string NewTemp(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDelete(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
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
            var header = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " + body.Length.ToString() + "\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(header), _cancel.Token).ConfigureAwait(false);
            await stream.WriteAsync(body, _cancel.Token).ConfigureAwait(false);
            Served = true;
        }
    }
}
