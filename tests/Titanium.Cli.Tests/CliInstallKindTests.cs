using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Updates;

namespace Titanium.Cli.Tests;

/// <summary>
/// The CLI must update according to how it was installed: install the matching package
/// through the distribution tool, which never writes into the install directory, because
/// the package manager owns it.
/// </summary>
[TestClass]
public class CliInstallKindTests
{
    /// <summary>
    /// The production ownership probe, captured before any test replaces it. Cleanup must
    /// restore this rather than a constant, or a later test sees a fake package query.
    /// </summary>
    private static readonly Func<string, bool> DefaultPackageOwnedProbe =
        CliInstallKindDetector.PackageOwnedProbeForTests;

    [TestCleanup]
    public void Cleanup()
    {
        CliInstallKindDetector.BaseDirectoryForTests = null;
        CliInstallKindDetector.PackageOwnedProbeForTests = DefaultPackageOwnedProbe;
        CliInstallKindDetector.IsLinuxForTests = null;
        UpdateCommand.PackageToolExistsForTests = null;
    }

    [TestMethod]
    public void ExternalManager_IsSeparateFromADirectInstall()
    {
        Assert.AreEqual(
            CliInstallKind.Chocolatey,
            CliInstallKindDetector.DetectExternalManager(
                @"C:\ProgramData\chocolatey\lib\titanium-cli\tools"));
        Assert.AreEqual(
            CliInstallKind.Winget,
            CliInstallKindDetector.DetectExternalManager(
                @"C:\Users\u\AppData\Local\Microsoft\WinGet\Packages\justcoding121.TitaniumCli_x"));
        Assert.AreEqual(
            CliInstallKind.Winget,
            CliInstallKindDetector.DetectExternalManager(
                @"C:\Users\u\AppData\Local\Microsoft\WinGet\Links"));
        Assert.AreEqual(
            CliInstallKind.Homebrew,
            CliInstallKindDetector.DetectExternalManager(
                "/opt/homebrew/Cellar/titanium/8.0.11/libexec"));
        Assert.AreEqual(
            CliInstallKind.Homebrew,
            CliInstallKindDetector.DetectExternalManager(
                "/home/linuxbrew/.linuxbrew/Cellar/titanium/8.0.11/libexec"));
        Assert.IsNull(CliInstallKindDetector.DetectExternalManager("/opt/titanium-cli"));
        Assert.IsNull(CliInstallKindDetector.DetectExternalManager(@"D:\Tools\titanium"));

        Assert.AreEqual("choco upgrade titanium-cli", CliInstallKindDetector.ExternalUpdateCommand(CliInstallKind.Chocolatey));
        Assert.AreEqual(
            "winget upgrade --id justcoding121.TitaniumCli",
            CliInstallKindDetector.ExternalUpdateCommand(CliInstallKind.Winget));
        Assert.AreEqual("brew upgrade titanium", CliInstallKindDetector.ExternalUpdateCommand(CliInstallKind.Homebrew));
        Assert.IsNull(CliInstallKindDetector.ExternalUpdateCommand(CliInstallKind.Zip));
        Assert.IsNull(CliInstallKindDetector.ExternalUpdateCommand(CliInstallKind.Deb));
        Assert.IsNull(CliInstallKindDetector.ExternalUpdateCommand(CliInstallKind.Rpm));

        CliInstallKindDetector.IsLinuxForTests = false;
        CliInstallKindDetector.BaseDirectoryForTests = @"C:\ProgramData\chocolatey\lib\titanium-cli\tools";
        Assert.AreEqual(CliInstallKind.Chocolatey, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Deb_UnderThePackageRoot()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = kind => kind == "deb";

        Assert.AreEqual(CliInstallKind.Deb, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Rpm_UnderThePackageRoot()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = kind => kind == "rpm";

        Assert.AreEqual(CliInstallKind.Rpm, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Zip_ForAUserInstall()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.BaseDirectoryForTests = "/home/u/.local/lib/titanium-cli";
        // Even with a package installed, a user-directory copy is a plain overlay.
        CliInstallKindDetector.PackageOwnedProbeForTests = _ => true;

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Zip_WhenOptCopyIsUnowned()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = _ => false;

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Zip_OffLinux()
    {
        // The decision is Linux only; elsewhere the CLI is always a plain directory and
        // 'titanium update' overlays the zip in place.
        CliInstallKindDetector.IsLinuxForTests = false;
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = _ => true;

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void AssetKey_MatchesManifestLayout()
    {
        Assert.AreEqual("linux-x64", UpdateCommand.AssetKeyFor(CliInstallKind.Zip, "linux-x64"));
        Assert.AreEqual("linux-x64.deb", UpdateCommand.AssetKeyFor(CliInstallKind.Deb, "linux-x64"));
        Assert.AreEqual("linux-x64.rpm", UpdateCommand.AssetKeyFor(CliInstallKind.Rpm, "linux-x64"));
        Assert.AreEqual("linux-arm64.deb", UpdateCommand.AssetKeyFor(CliInstallKind.Deb, "linux-arm64"));
    }

    [TestMethod]
    public void Detect_Zip_JustBelowThePackageRoot_ButNotInsideIt()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        // A sibling directory that merely shares a prefix must not be treated as the package root.
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli-old";
        CliInstallKindDetector.PackageOwnedProbeForTests = _ => true;

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void PackageInstall_Command_IsNeverABareOverwrite()
    {
        // Even when the tool is missing in this container, the returned command must be a
        // package manager invocation rather than a file copy into the install directory.
        var (debTool, debArgs) = UpdateCommand.PackageInstallCommand(CliInstallKind.Deb, "/tmp/a.deb", downgrade: false);
        var debIsApt = debTool.EndsWith("apt-get", StringComparison.Ordinal);
        var debIsDpkg = debTool.EndsWith("dpkg", StringComparison.Ordinal);
        Assert.IsTrue(debIsApt || debIsDpkg, "unexpected deb tool: " + debTool);
        CollectionAssert.Contains(debArgs, debIsApt ? "install" : "-i");
        CollectionAssert.Contains(debArgs, "/tmp/a.deb");

        var (rpmTool, rpmArgs) = UpdateCommand.PackageInstallCommand(CliInstallKind.Rpm, "/tmp/a.rpm", downgrade: false);
        Assert.IsTrue(
            rpmTool.EndsWith("dnf", StringComparison.Ordinal)
            || rpmTool.EndsWith("yum", StringComparison.Ordinal)
            || rpmTool.EndsWith("zypper", StringComparison.Ordinal)
            || rpmTool.EndsWith("rpm", StringComparison.Ordinal),
            "unexpected rpm tool: " + rpmTool);
        Assert.IsTrue(rpmArgs.Length > 0);
        CollectionAssert.Contains(rpmArgs, "/tmp/a.rpm");
    }

    [TestMethod]
    public void PackageManagerFor_NamesTheDistributionTool()
    {
        Assert.AreEqual("apt", CliInstallKindDetector.PackageManagerFor(CliInstallKind.Deb));
        Assert.AreEqual("dnf", CliInstallKindDetector.PackageManagerFor(CliInstallKind.Rpm));
        Assert.AreEqual("", CliInstallKindDetector.PackageManagerFor(CliInstallKind.Zip));
    }

    [TestMethod]
    public void DefaultPackageOwned_AsksWhetherThePackageOwnsTheBinary()
    {
        // 'dpkg-query -W <pkg>' also succeeds for a removed package that left config files
        // behind, so ownership is asked of the binary path instead.
        var calls = new List<(string File, string Args)>();

        Assert.IsTrue(CliInstallKindDetector.QueryOwnershipForTests("deb", (file, args) =>
        {
            calls.Add((file, string.Join(' ', args)));
            return true;
        }));

        Assert.IsFalse(CliInstallKindDetector.QueryOwnershipForTests("rpm", (file, args) =>
        {
            calls.Add((file, string.Join(' ', args)));
            return false;
        }));

        Assert.IsFalse(CliInstallKindDetector.QueryOwnershipForTests("anything-else", (_, _) =>
        {
            Assert.Fail("an unknown kind must not run a package query");
            return false;
        }));

        Assert.AreEqual("/usr/bin/dpkg-query", calls[0].File);
        CollectionAssert.Contains(calls[0].Args.Split(' '), "-S");
        CollectionAssert.Contains(calls[0].Args.Split(' '), "/opt/titanium-cli/titanium");

        Assert.AreEqual("/usr/bin/rpm", calls[1].File);
        CollectionAssert.Contains(calls[1].Args.Split(' '), "-qf");
    }

    [TestMethod]
    public void PackageInstall_Downgrade_UsesOldPackageFlags()
    {
        // A channel switch to an older build is a legit downgrade; without these flags
        // apt, dnf and rpm refuse the package and the update silently never applies.
        var (debTool, debArgs) = UpdateCommand.PackageInstallCommand(
            CliInstallKind.Deb, "/tmp/a.deb", downgrade: true);
        if (debTool.EndsWith("apt-get", StringComparison.Ordinal))
        {
            CollectionAssert.Contains(debArgs, "--allow-downgrades");
        }

        var (rpmTool, rpmArgs) = UpdateCommand.PackageInstallCommand(
            CliInstallKind.Rpm, "/tmp/a.rpm", downgrade: true);
        if (rpmTool.EndsWith("dnf", StringComparison.Ordinal))
        {
            CollectionAssert.Contains(rpmArgs, "downgrade");
        }
        else if (rpmTool.EndsWith("yum", StringComparison.Ordinal))
        {
            CollectionAssert.Contains(rpmArgs, "downgrade");
        }
        else if (rpmTool.EndsWith("zypper", StringComparison.Ordinal))
        {
            CollectionAssert.Contains(rpmArgs, "--oldpackage");
        }
        else
        {
            Assert.IsTrue(rpmTool.EndsWith("rpm", StringComparison.Ordinal), "unexpected rpm tool: " + rpmTool);
            CollectionAssert.Contains(rpmArgs, "--oldpackage");
        }
    }

    [TestMethod]
    public void PackageInstall_Upgrade_HasNoDowngradeFlag()
    {
        var (debTool, debArgs) = UpdateCommand.PackageInstallCommand(
            CliInstallKind.Deb, "/tmp/a.deb", downgrade: false);
        if (debTool.EndsWith("dpkg", StringComparison.Ordinal))
        {
            CollectionAssert.DoesNotContain(debArgs, "downgrade");
        }
        // apt always passes --allow-downgrades: it is a no-op on an upgrade.
        Assert.IsFalse(debArgs.Any(a => a.Contains("downgrade", StringComparison.Ordinal)
                                        && debTool.EndsWith("dpkg", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void PackageInstall_YumDowngrade_UsesTheDowngradeSubcommand()
    {
        UpdateCommand.PackageToolExistsForTests = path => path.EndsWith("/yum", StringComparison.Ordinal);

        var (downTool, downArgs) = UpdateCommand.PackageInstallCommand(
            CliInstallKind.Rpm, "/tmp/a.rpm", downgrade: true);
        Assert.AreEqual("/usr/bin/yum", downTool);
        CollectionAssert.Contains(downArgs, "downgrade");
        CollectionAssert.DoesNotContain(downArgs, "install");

        var (upTool, upArgs) = UpdateCommand.PackageInstallCommand(
            CliInstallKind.Rpm, "/tmp/a.rpm", downgrade: false);
        Assert.AreEqual("/usr/bin/yum", upTool);
        CollectionAssert.Contains(upArgs, "install");
        CollectionAssert.DoesNotContain(upArgs, "downgrade");
    }

    [TestMethod]
    public void PackageInstall_SelectsDnfZypperAndAptWhenThoseToolsExist()
    {
        const string package = "/tmp/a.pkg";
        UpdateCommand.PackageToolExistsForTests = path => path.EndsWith("/dnf", StringComparison.Ordinal);
        var (dnf, dnfArgs) = UpdateCommand.PackageInstallCommand(CliInstallKind.Rpm, package, downgrade: false);
        Assert.AreEqual("/usr/bin/dnf", dnf);
        CollectionAssert.Contains(dnfArgs, "install");
        CollectionAssert.DoesNotContain(dnfArgs, "downgrade");
        CollectionAssert.Contains(dnfArgs, package);

        UpdateCommand.PackageToolExistsForTests = path => path.EndsWith("/zypper", StringComparison.Ordinal);
        var (zypper, zypperArgs) = UpdateCommand.PackageInstallCommand(CliInstallKind.Rpm, package, downgrade: false);
        Assert.AreEqual("/usr/bin/zypper", zypper);
        CollectionAssert.Contains(zypperArgs, "--non-interactive");
        CollectionAssert.Contains(zypperArgs, "--oldpackage");
        CollectionAssert.Contains(zypperArgs, package);

        UpdateCommand.PackageToolExistsForTests = path => path.EndsWith("/apt-get", StringComparison.Ordinal);
        var (apt, aptArgs) = UpdateCommand.PackageInstallCommand(CliInstallKind.Deb, package, downgrade: false);
        Assert.AreEqual("/usr/bin/apt-get", apt);
        CollectionAssert.Contains(aptArgs, "install");
        CollectionAssert.Contains(aptArgs, "--allow-downgrades");
        CollectionAssert.Contains(aptArgs, package);
    }

    [TestMethod]
    public void DetectExternalManager_UsesChocolateyInstallWhenThePathHasNoChocolateySegment()
    {
        var previous = Environment.GetEnvironmentVariable("ChocolateyInstall");
        try
        {
            Environment.SetEnvironmentVariable("ChocolateyInstall", @"D:\tools\custom-choco");
            Assert.AreEqual(
                CliInstallKind.Chocolatey,
                CliInstallKindDetector.DetectExternalManager(@"D:\tools\custom-choco\lib\titanium-cli\tools"));
            Assert.IsNull(
                CliInstallKindDetector.DetectExternalManager(@"D:\tools\custom-choco\bin"));

            Environment.SetEnvironmentVariable("ChocolateyInstall", null);
            Assert.IsNull(
                CliInstallKindDetector.DetectExternalManager(@"D:\tools\custom-choco\lib\titanium-cli\tools"));
            Assert.AreEqual(
                CliInstallKind.Chocolatey,
                CliInstallKindDetector.DetectExternalManager(@"C:\ProgramData\chocolatey\lib\titanium-cli\tools"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ChocolateyInstall", previous);
        }
    }

    [TestMethod]
    public void OwnershipProbe_MissingTool_IsNotOwned()
    {
        var missing = Path.Combine(Path.GetTempPath(), "twp-no-dpkg-" + Guid.NewGuid().ToString("N"));
        Assert.IsFalse(CliInstallKindDetector.RunOwnershipProbe(missing, [], 1_000));
    }

    [TestMethod]
    public void OwnershipProbe_ExitCode_IsTheOwnershipAnswer()
    {
        var (tool, okArgs, failArgs) = OwnershipShell();
        Assert.IsTrue(CliInstallKindDetector.RunOwnershipProbe(tool, okArgs, 5_000));
        Assert.IsFalse(CliInstallKindDetector.RunOwnershipProbe(tool, failArgs, 5_000));
    }

    [TestMethod]
    public void OwnershipProbe_HungQuery_IsKilledAndReportedUndecided()
    {
        var (tool, args) = HungOwnershipShell();
        var started = DateTime.UtcNow;
        var ex = Assert.ThrowsExactly<PackageOwnershipUndecidedException>(() =>
            CliInstallKindDetector.RunOwnershipProbe(tool, args, 400));
        Assert.IsTrue(DateTime.UtcNow - started < TimeSpan.FromSeconds(8), "a hung probe must be killed");
        StringAssert.Contains(ex.Message, "did not finish");
        StringAssert.Contains(ex.Message, "Refusing to replace");
    }

    [TestMethod]
    public void Detect_WhenThePackageQueryDoesNotFinish_DoesNotFallThroughToZip()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = _ =>
            throw new PackageOwnershipUndecidedException("dpkg-query");

        var ex = Assert.ThrowsExactly<PackageOwnershipUndecidedException>(() => CliInstallKindDetector.Detect());
        StringAssert.Contains(ex.Message, "did not finish");
    }

    private static (string Tool, string[] Ok, string[] Fail) OwnershipShell()
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            return (cmd, ["/c", "exit 0"], ["/c", "exit 1"]);
        }

        return ("/bin/sh", ["-c", "exit 0"], ["-c", "exit 1"]);
    }

    private static (string Tool, string[] Args) HungOwnershipShell()
    {
        if (OperatingSystem.IsWindows())
        {
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            return (cmd, ["/c", "ping", "-n", "30", "127.0.0.1"]);
        }

        var sleep = File.Exists("/bin/sleep") ? "/bin/sleep" : "/usr/bin/sleep";
        return (sleep, ["30"]);
    }
}
