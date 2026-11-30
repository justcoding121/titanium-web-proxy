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
    [TestCleanup]
    public void Cleanup()
    {
        CliInstallKindDetector.BaseDirectoryForTests = null;
        CliInstallKindDetector.AppImageEnvForTests = null;
        CliInstallKindDetector.AppImageExistsForTests = File.Exists;
        CliInstallKindDetector.PackageOwnedProbeForTests = _ => false;
    }

    [TestMethod]
    public void Detect_AppImage_WhenTheImageExists()
    {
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
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = kind => kind == "deb";

        Assert.AreEqual(CliInstallKind.Deb, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Rpm_UnderThePackageRoot()
    {
        CliInstallKindDetector.BaseDirectoryForTests = "/opt/titanium-cli";
        CliInstallKindDetector.PackageOwnedProbeForTests = kind => kind == "rpm";

        Assert.AreEqual(CliInstallKind.Rpm, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Zip_ForAUserInstall()
    {
        CliInstallKindDetector.BaseDirectoryForTests = "/home/u/.local/lib/titanium-cli";
        // Even with a package installed, a user-directory copy is a plain overlay.
        CliInstallKindDetector.PackageOwnedProbeForTests = _ => true;

        Assert.AreEqual(CliInstallKind.Zip, CliInstallKindDetector.Detect());
    }

    [TestMethod]
    public void Detect_Zip_WhenOptCopyIsUnowned()
    {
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
        Assert.IsTrue(CliInstallKindDetector.ServiceInstallIsUnsafe("/tmp/.mount_TitaniAbc/usr/bin/titanium"));
    }

    [TestMethod]
    public void ServiceInstall_IsSafeFromAPackagePath()
    {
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
        StringAssert.Contains(debTool, "apt-get");
        CollectionAssert.Contains(debArgs, "install");

        var (rpmTool, rpmArgs) = UpdateCommand.PackageInstallCommand(CliInstallKind.Rpm, "/tmp/a.rpm");
        Assert.IsTrue(
            rpmTool.EndsWith("dnf", StringComparison.Ordinal) || rpmTool.EndsWith("rpm", StringComparison.Ordinal),
            "unexpected rpm tool: " + rpmTool);
        Assert.IsTrue(rpmArgs.Length > 0);
    }
}
