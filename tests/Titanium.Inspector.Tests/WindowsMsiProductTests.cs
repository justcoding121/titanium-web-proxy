using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
///     Help → Uninstall on Windows must hand the program files to msiexec only when this process
///     is the per-machine install. A portable folder keeps the in-app result and must not start msiexec.
/// </summary>
[TestClass]
public sealed class WindowsMsiProductTests
{
    [TestCleanup]
    public void Cleanup()
    {
        WindowsMsiProduct.ProductCodeForTests = null;
        WindowsMsiProduct.StartRemovalForTests = null;
        WindowsMsiProduct.ChocolateyRegisteredForTests = null;
        WindowsMsiProduct.StartChocolateyForTests = null;
        WindowsMsiProduct.StartChocolateyCommandForTests = null;
    }

    [TestMethod]
    public void InstallLocation_MatchesTheInstalledExeAndNotASiblingFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "ti-msi-" + Guid.NewGuid().ToString("N"));
        var install = Path.Combine(root, "Titanium Inspector");
        var exe = Path.Combine(install, "TitaniumInspector.exe");
        var nested = Path.Combine(install, "bin", "TitaniumInspector.exe");
        var sibling = Path.Combine(root, "Titanium Inspector Backup", "TitaniumInspector.exe");
        var portable = Path.Combine(root, "portable", "TitaniumInspector.exe");

        Assert.IsTrue(WindowsMsiProduct.ProcessIsUnderInstallLocation(exe, install));
        Assert.IsTrue(WindowsMsiProduct.ProcessIsUnderInstallLocation(
            exe, install + Path.DirectorySeparatorChar));
        Assert.IsTrue(WindowsMsiProduct.ProcessIsUnderInstallLocation(nested, install));
        Assert.IsFalse(WindowsMsiProduct.ProcessIsUnderInstallLocation(sibling, install));
        Assert.IsFalse(WindowsMsiProduct.ProcessIsUnderInstallLocation(portable, install));
        Assert.IsFalse(WindowsMsiProduct.ProcessIsUnderInstallLocation(exe, "  "));
        Assert.IsFalse(WindowsMsiProduct.ProcessIsUnderInstallLocation(null, install));
    }

    [TestMethod]
    public void HandOff_StartsRemovalOnlyForTheInstalledProduct()
    {
        string? started = null;
        WindowsMsiProduct.ProductCodeForTests = path =>
            path is not null && path.Contains("Program Files", StringComparison.OrdinalIgnoreCase)
                ? "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}"
                : null;
        WindowsMsiProduct.StartRemovalForTests = code =>
        {
            started = code;
            return true;
        };

        var installed = WindowsMsiProduct.HandOff(
            Path.Combine("C", "Program Files", "Titanium Inspector", "TitaniumInspector.exe"));

        Assert.AreEqual(WindowsMsiProduct.Handoff.Started, installed.Outcome);
        Assert.AreEqual(WindowsMsiProduct.PackageOwner.WindowsInstaller, installed.Owner);
        Assert.AreEqual("{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}", started);

        started = null;
        var portable = WindowsMsiProduct.HandOff(Path.Combine("D", "portable", "TitaniumInspector.exe"));

        Assert.AreEqual(WindowsMsiProduct.Handoff.NotInstalledHere, portable.Outcome);
        Assert.IsNull(started, "a portable copy must not start msiexec");
    }

    [TestMethod]
    public void HandOff_UsesChocolateyWhenThatPackageIsRegistered()
    {
        var msiexecStarted = false;
        var chocoStarted = false;
        WindowsMsiProduct.ProductCodeForTests = _ => "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}";
        WindowsMsiProduct.ChocolateyRegisteredForTests = () => true;
        WindowsMsiProduct.StartRemovalForTests = _ =>
        {
            msiexecStarted = true;
            return true;
        };
        WindowsMsiProduct.StartChocolateyForTests = () =>
        {
            chocoStarted = true;
            return true;
        };

        var result = WindowsMsiProduct.HandOff(
            Path.Combine("C", "Program Files", "Titanium Inspector", "TitaniumInspector.exe"));

        Assert.AreEqual(WindowsMsiProduct.Handoff.Started, result.Outcome);
        Assert.AreEqual(WindowsMsiProduct.PackageOwner.Chocolatey, result.Owner);
        Assert.IsTrue(chocoStarted);
        Assert.IsFalse(msiexecStarted, "msiexec alone would leave the Chocolatey package registered");
    }

    [TestMethod]
    public void HandOff_DoesNotAskChocolateyForAPortableCopy()
    {
        var chocoStarted = false;
        WindowsMsiProduct.ProductCodeForTests = _ => null;
        WindowsMsiProduct.ChocolateyRegisteredForTests = () => true;
        WindowsMsiProduct.StartChocolateyForTests = () =>
        {
            chocoStarted = true;
            return true;
        };

        var result = WindowsMsiProduct.HandOff(Path.Combine("D", "portable", "TitaniumInspector.exe"));

        Assert.AreEqual(WindowsMsiProduct.Handoff.NotInstalledHere, result.Outcome);
        Assert.IsFalse(chocoStarted);
    }

    [TestMethod]
    public void ProductCodeLookup_UsesTheWindowsInstallerExports()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // The test host is not the MSI. Null is the expected answer. The failure this guards
        // is EntryPointNotFoundException from the unsuffixed msi.dll names.
        var code = WindowsMsiProduct.ProductCodeForProcess(Environment.ProcessPath);
        Assert.IsNull(code);

        var installed = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Titanium Inspector",
            "TitaniumInspector.exe");
        if (!File.Exists(installed))
            return;

        var product = WindowsMsiProduct.ProductCodeForProcess(installed);
        StringAssert.StartsWith(product, "{");
        Assert.AreEqual(38, product!.Length);
    }

    [TestMethod]
    public void HandOff_ReportsFailureWhenRemovalDoesNotStart()
    {
        WindowsMsiProduct.ProductCodeForTests = _ => "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}";
        WindowsMsiProduct.StartRemovalForTests = _ => false;

        Assert.AreEqual(
            WindowsMsiProduct.Handoff.FailedToStart,
            WindowsMsiProduct.HandOff("TitaniumInspector.exe").Outcome);
    }
}
