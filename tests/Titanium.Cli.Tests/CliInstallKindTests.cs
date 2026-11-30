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

    /// <summary>Linux-only decision paths are skipped elsewhere; Unix paths do not exist on Windows.</summary>
    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux install kinds only.");
    }

    [TestCleanup]
    public void Cleanup()
    {
        CliInstallKindDetector.BaseDirectoryForTests = null;
        CliInstallKindDetector.AppImageEnvForTests = null;
        CliInstallKindDetector.AppImageExistsForTests = File.Exists;
        CliInstallKindDetector.PackageOwnedProbeForTests = DefaultPackageOwnedProbe;
    }

    [TestMethod]
    public void Detect_AppImage_WhenTheImageExists()
    {
        RequireLinux();

        CliInstallKindDetector.AppImageExistsForTests = _ => true;
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/Titanium.Cli-linux-x64.AppImage";
        CliInstallKindDetector.BaseDirectoryForTests = "/tmp/.mount_x/usr/bin";

        Assert.AreEqual(CliInstallKind.AppImage, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_IgnoresAppImageEnv_WhenTheFileIsGone()
    {
        CliInstallKindDetector.AppImageExistsForTests = _ => false;
        CliInstallKindDetector.AppImageEnvForTests = "/home/u/Apps/missing.AppImage";
        CliInstallKindDetector.BaseDirectoryForTests = "/home/u/.local/lib/titanium-cli";

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Deb_UnderThePackageRoot()
    {
        RequireLinux();

        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = kind => kind == "deb";

        Assert.AreEqual(CliInstallKind.Deb, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Rpm_UnderThePackageRoot()
    {
        RequireLinux();

        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = kind => kind == "rpm";

        Assert.AreEqual(CliInstallKind.Rpm, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Zip_ForAUserInstall()
    {
        RequireLinux();

        CliInstallKindDetector.BaseDirectoryForTests = "/home/u/.local/lib/titanium-cli";
        // Even with a package installed, a user-directory copy is a plain overlay.
        CliInstallKindDetector.PackageOwnedProbeForTests = _ => true;

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Zip_WhenOptCopyIsUnowned()
    {
        RequireLinux();

        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = _ => false;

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
        RequireLinux();

        Assert.IsTrue(CliInstallKindDetector.ServiceInstallIsUnsafe("/tmp/.mount_TitaniAbc/usr/bin/titanium"));
    }

    [TestMethod]
    public void ServiceInstall_IsSafeFromAPackagePath()
    {
        RequireLinux();

        Assert.IsFalse(CliInstallKindDetector.ServiceInstallIsUnsafe("/opt/titanium-cli/titanium"));
        Assert.IsFalse(CliInstallKindDetector.ServiceInstallIsUnsafe("/home/u/.local/lib/titanium-cli/titanium"));
        Assert.IsFalse(CliInstallKindDetector.ServiceInstallIsUnsafe(null));
    }

    [TestMethod]
    public void PackageInstall_Command_IsNeverABareOverwrite()
    {
        // Even when the tool is missing in this container, the returned command must be a
        // package manager invocation rather than a file copy into the install directory.
        var (debTool, debArgs) = UpdateCommand.PackageInstallCommand(CliInstallKind.Deb, "/tmp/a.deb");
        var debIsApt = debTool.EndsWith("apt-get", StringComparison.Ordinal);
        var debIsDpkg = debTool.EndsWith("dpkg", StringComparison.Ordinal);
        Assert.IsTrue(debIsApt || debIsDpkg, "unexpected deb tool: " + debTool);
        CollectionAssert.Contains(debArgs, debIsApt ? "install" : "-i");
        CollectionAssert.Contains(debArgs, "/tmp/a.deb");

        var (rpmTool, rpmArgs) = UpdateCommand.PackageInstallCommand(CliInstallKind.Rpm, "/tmp/a.rpm");
        Assert.IsTrue(
            rpmTool.EndsWith("dnf", StringComparison.Ordinal) || rpmTool.EndsWith("rpm", StringComparison.Ordinal),
            "unexpected rpm tool: " + rpmTool);
        Assert.IsTrue(rpmArgs.Length > 0);
        CollectionAssert.Contains(rpmArgs, "/tmp/a.rpm");
    }
}
