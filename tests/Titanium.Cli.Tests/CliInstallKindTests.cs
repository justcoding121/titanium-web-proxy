using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Updates;

namespace Titanium.Cli.Tests;

/// <summary>
/// The CLI must update according to how it was installed: replace the AppImage, or install
/// the matching package through the distribution tool. Both never write into the install
/// directory, because the package manager owns it.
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
        CliInstallKindDetector.AppImageEnvForTests = null;
        CliInstallKindDetector.AppDirForTests = null;
        CliInstallKindDetector.AppImageExistsForTests = File.Exists;
        CliInstallKindDetector.PackageOwnedProbeForTests = DefaultPackageOwnedProbe;
        CliInstallKindDetector.IsLinuxForTests = null;
    }

    [TestMethod]
    public void Detect_AppImage_WhenTheImageExists()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.AppImageExistsForTests = _ => true;
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/Titanium.Cli-linux-x64.AppImage";
        CliInstallKindDetector.BaseDirectoryForTests = "/tmp/.mount_x/usr/bin";
        CliInstallKindDetector.AppDirForTests = "/tmp/.mount_x";

        Assert.AreEqual(CliInstallKind.AppImage, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_IgnoresAnInheritedAppImage_WhenNotRunningFromItsMount()
    {
        CliInstallKindDetector.IsLinuxForTests = true;

        // A shell started from an AppImage IDE exports APPIMAGE to every child. A deb CLI started
        // there must not think it is that image, or `titanium update` would replace another app.
        CliInstallKindDetector.AppImageExistsForTests = _ => true;
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/OtherApp.AppImage";
        CliInstallKindDetector.AppDirForTests = "/tmp/.mount_other";
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = kind => kind == "deb";

        Assert.AreEqual(CliInstallKind.Deb, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_IgnoresAnInheritedAppImage_WhenNoAppDirIsSet()
    {
        CliInstallKindDetector.IsLinuxForTests = true;

        CliInstallKindDetector.AppImageExistsForTests = _ => true;
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/OtherApp.AppImage";
        CliInstallKindDetector.AppDirForTests = null;
        CliInstallKindDetector.BaseDirectoryForTests = "/home/u/.local/lib/titanium-cli";

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_IgnoresAppImageEnv_WhenTheFileIsGone()
    {
        CliInstallKindDetector.IsLinuxForTests = true;

        CliInstallKindDetector.AppImageExistsForTests = _ => false;
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/missing.AppImage";
        CliInstallKindDetector.AppDirForTests = "/tmp/.mount_missing";
        CliInstallKindDetector.BaseDirectoryForTests = "/tmp/.mount_missing/usr/bin";

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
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
        Assert.AreEqual("linux-x64.AppImage", UpdateCommand.AssetKeyFor(CliInstallKind.AppImage, "linux-x64"));
        Assert.AreEqual("linux-x64.deb", UpdateCommand.AssetKeyFor(CliInstallKind.Deb, "linux-x64"));
        Assert.AreEqual("linux-x64.rpm", UpdateCommand.AssetKeyFor(CliInstallKind.Rpm, "linux-x64"));
        Assert.AreEqual("linux-arm64.deb", UpdateCommand.AssetKeyFor(CliInstallKind.Deb, "linux-arm64"));
    }

    [TestMethod]
    public void ServiceInstall_IsUnsafeFromAnAppImageMount()
    {
        CliInstallKindDetector.IsLinuxForTests = true;

        Assert.IsTrue(CliInstallKindDetector.ServiceInstallIsUnsafe("/tmp/.mount_TitaniAbc/usr/bin/titanium"));
    }

    [TestMethod]
    public void ServiceInstall_IsSafeFromAPackagePath()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.AppImageEnvForTests = null;
        CliInstallKindDetector.AppDirForTests = null;
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";

        Assert.IsFalse(CliInstallKindDetector.ServiceInstallIsUnsafe("/opt/titanium-cli/titanium"));
        Assert.IsFalse(CliInstallKindDetector.ServiceInstallIsUnsafe("/home/u/.local/lib/titanium-cli/titanium"));
        Assert.IsFalse(CliInstallKindDetector.ServiceInstallIsUnsafe(null));
    }

    [TestMethod]
    public void RunningAppImage_IsNullWithoutAppImageOrAppDir()
    {
        CliInstallKindDetector.IsLinuxForTests = true;

        // No APPIMAGE at all.
        CliInstallKindDetector.AppImageEnvForTests = null;
        CliInstallKindDetector.AppDirForTests = null;
        Assert.IsNull(CliInstallKindDetector.RunningAppImage());

        // APPIMAGE but blank/whitespace.
        CliInstallKindDetector.AppImageEnvForTests = "   ";
        Assert.IsNull(CliInstallKindDetector.RunningAppImage());

        // APPIMAGE set but no APPDIR: an inherited value alone is not enough.
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/Other.AppImage";
        CliInstallKindDetector.AppDirForTests = "  ";
        Assert.IsNull(CliInstallKindDetector.RunningAppImage());
    }

    [TestMethod]
    public void RunningAppImage_TrimsTrailingSeparatorsOnTheMount()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.AppImageExistsForTests = _ => true;
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/Titanium.Cli.AppImage";
        CliInstallKindDetector.BaseDirectoryForTests = "/tmp/.mount_x/usr/bin";
        // A mount with a trailing slash must still match the base directory.
        CliInstallKindDetector.AppDirForTests = "/tmp/.mount_x/";

        Assert.AreEqual("/home/u/Apps/Titanium.Cli.AppImage", CliInstallKindDetector.RunningAppImage());
    }

    [TestMethod]
    public void RunningAppImage_RejectsABaseDirectoryNotUnderTheMount()
    {
        CliInstallKindDetector.IsLinuxForTests = true;
        CliInstallKindDetector.AppImageExistsForTests = _ => true;
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/Titanium.Cli.AppImage";
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.AppDirForTests = "/tmp/.mount_x";

        Assert.IsNull(CliInstallKindDetector.RunningAppImage());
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
            rpmTool.EndsWith("dnf", StringComparison.Ordinal) || rpmTool.EndsWith("rpm", StringComparison.Ordinal),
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
        Assert.AreEqual("", CliInstallKindDetector.PackageManagerFor(CliInstallKind.AppImage));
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
}
