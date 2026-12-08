using System.Reflection;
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
    private const string ChocolateyInstallVariable = "ChocolateyInstall";

    [TestCleanup]
    public void Cleanup()
    {
        WindowsMsiProduct.ProductCodeForTests = null;
        WindowsMsiProduct.StartRemovalForTests = null;
        WindowsMsiProduct.ChocolateyRegisteredForTests = null;
        WindowsMsiProduct.StartChocolateyForTests = null;
        WindowsMsiProduct.StartChocolateyCommandForTests = null;
        WindowsMsiProduct.RunChocolateyUpgradeForTests = null;
        WindowsMsiProduct.StartProcessForTests = null;
        WindowsMsiProduct.RelatedProductsForTests = null;
        WindowsMsiProduct.IsPortableInstallFolderForTests = null;
        WindowsMsiProduct.ChocolateyOwnsExeForTests = null;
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

    [TestMethod]
    public void SelectProductCode_UsesTheSingleProductWhenInstallLocationWasNotRecorded()
    {
        var installed = Path.Combine("C", "Program Files", "Titanium Inspector", "TitaniumInspector.exe");
        var products = new[]
        {
            new WindowsMsiProduct.RelatedProduct("{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}", "  "),
        };

        Assert.AreEqual(
            "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}",
            WindowsMsiProduct.SelectProductCode(installed, products, portableFolder: false));
        Assert.IsNull(
            WindowsMsiProduct.SelectProductCode(installed, products, portableFolder: true),
            "a portable folder keeps path matching");
    }

    [TestMethod]
    public void SelectProductCode_PathMatchesWhenSeveralProductsExist()
    {
        var installed = Path.Combine("C", "Program Files", "Titanium Inspector", "TitaniumInspector.exe");
        var portable = Path.Combine("D", "portable", "TitaniumInspector.exe");
        var products = new[]
        {
            new WindowsMsiProduct.RelatedProduct("{11111111-1111-1111-1111-111111111111}", ""),
            new WindowsMsiProduct.RelatedProduct(
                "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}",
                Path.Combine("C", "Program Files", "Titanium Inspector")),
        };

        Assert.AreEqual(
            "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}",
            WindowsMsiProduct.SelectProductCode(installed, products, portableFolder: false));
        Assert.IsNull(WindowsMsiProduct.SelectProductCode(portable, products, portableFolder: true));
        Assert.IsNull(WindowsMsiProduct.SelectProductCode(installed, [], portableFolder: false));
    }

    [TestMethod]
    public void ProductCodeLookup_HonorsInjectedRelatedProducts()
    {
        WindowsMsiProduct.RelatedProductsForTests = () =>
        [
            new WindowsMsiProduct.RelatedProduct("{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}", null),
        ];
        WindowsMsiProduct.IsPortableInstallFolderForTests = _ => false;

        var code = WindowsMsiProduct.ProductCodeForProcess(
            Path.Combine("C", "Program Files", "Titanium Inspector", "TitaniumInspector.exe"));

        Assert.AreEqual("{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}", code);
    }

    [TestMethod]
    public void CollectRelatedProducts_StopsAtTheEndAndSkipsEmptyCodes()
    {
        var rows = new (uint Status, string Code, string? Location)?[]
        {
            (0, "", null),
            (0, "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}", ""),
            (259, "", null),
        };

        var products = WindowsMsiProduct.CollectRelatedProducts(index =>
            index < rows.Length ? rows[index] : (1, "", null));

        Assert.AreEqual(1, products.Count);
        Assert.AreEqual("{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}", products[0].Code);
    }

    [TestMethod]
    public void CollectRelatedProducts_StopsOnAnInstallerError()
    {
        var products = WindowsMsiProduct.CollectRelatedProducts(index =>
            index == 0 ? (1603u, "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}", null) : null);

        Assert.AreEqual(0, products.Count);
    }

    [TestMethod]
    public void FilesSnapshot_MatchesOnlyTheListedExecutable()
    {
        var exe = Path.Combine(Path.GetTempPath(), "TitaniumInspector.exe");
        var snapshot = "other.exe|abc\r\n\"" + exe + "\"|def\n";

        Assert.IsTrue(WindowsMsiProduct.FilesSnapshotNamesExe(snapshot, exe));
        Assert.IsFalse(WindowsMsiProduct.FilesSnapshotNamesExe(snapshot, exe + ".bak"));
        Assert.IsFalse(WindowsMsiProduct.FilesSnapshotNamesExe("   ", exe));
        Assert.IsFalse(WindowsMsiProduct.FilesSnapshotNamesExe(snapshot, " "));
    }

    [TestMethod]
    public void ChocolateyUpgrade_PassesVersionAndWaitsForExitCode()
    {
        string? seen = null;
        WindowsMsiProduct.StartProcessForTests = info =>
        {
            seen = info.Arguments;
            Assert.AreEqual("runas", info.Verb);
            return StartExit(0);
        };

        var code = WindowsMsiProduct.RunChocolateyUpgrade("9.1.0-beta", prerelease: true);

        Assert.AreEqual(0, code);
        Assert.AreEqual("upgrade titanium-inspector -y --version 9.1.0-beta --pre", seen);

        WindowsMsiProduct.StartProcessForTests = _ => StartExit(3);
        Assert.AreEqual(3, WindowsMsiProduct.RunChocolateyUpgrade("9.1.0", prerelease: false));

        WindowsMsiProduct.StartProcessForTests = _ => null;
        Assert.IsNull(WindowsMsiProduct.RunChocolateyUpgrade("9.1.0", prerelease: false));

        WindowsMsiProduct.StartProcessForTests = _ => throw new System.ComponentModel.Win32Exception(1223);
        Assert.IsNull(WindowsMsiProduct.RunChocolateyUpgrade("9.1.0", prerelease: false));

        var dead = StartExit(0);
        dead.WaitForExit();
        dead.Dispose();
        Assert.IsNull(WindowsMsiProduct.ReadExitCode(dead));
    }

    [TestMethod]
    public void ProgramFiles_RecognizesTheMachineInstallRoot()
    {
        Assert.IsFalse(WindowsMsiProduct.IsUnderProgramFiles(null));
        Assert.IsFalse(WindowsMsiProduct.IsUnderProgramFiles("  "));
        if (!OperatingSystem.IsWindows())
            return;

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.IsTrue(WindowsMsiProduct.IsUnderProgramFiles(Path.Combine(pf, "Titanium Inspector", "TitaniumInspector.exe")));
        Assert.IsFalse(WindowsMsiProduct.IsUnderProgramFiles(Path.Combine(Path.GetTempPath(), "TitaniumInspector.exe")));
        Assert.IsFalse(WindowsMsiProduct.IsUnderProgramFiles("bad\0name"));
    }

    [TestMethod]
    public void ChocolateyUpgrade_MissingExecutableDoesNotStart()
    {
        var root = Path.Combine(Path.GetTempPath(), "ti-choco-missing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previous = Environment.GetEnvironmentVariable(ChocolateyInstallVariable);
        Environment.SetEnvironmentVariable(ChocolateyInstallVariable, root);
        try
        {
            Assert.IsNull(WindowsMsiProduct.RunChocolateyUpgrade("9.1.0", prerelease: false));
            Assert.AreEqual(
                "upgrade titanium-inspector -y --version 9.1.0",
                WindowsMsiProduct.ChocolateyUpgradeArguments("9.1.0", prerelease: false));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ChocolateyInstallVariable, previous);
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    [TestMethod]
    public void StartChocolatey_UsesTheCommandHookAndSkipsAMissingExecutable()
    {
        string? seen = null;
        WindowsMsiProduct.StartChocolateyCommandForTests = arguments =>
        {
            seen = arguments;
            return false;
        };

        Assert.IsFalse(WindowsMsiProduct.StartChocolatey());
        Assert.AreEqual("uninstall titanium-inspector -y", seen);

        WindowsMsiProduct.StartChocolateyCommandForTests = null;
        var root = Path.Combine(Path.GetTempPath(), "ti-choco-absent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previous = Environment.GetEnvironmentVariable(ChocolateyInstallVariable);
        Environment.SetEnvironmentVariable(ChocolateyInstallVariable, root);
        try
        {
            Assert.IsFalse(
                WindowsMsiProduct.StartChocolatey(),
                "a folder without choco.exe must not launch an elevated install");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ChocolateyInstallVariable, previous);
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    [TestMethod]
    public void ChocolateyInstallRoot_FallsBackWhenTheVariableIsBlank()
    {
        var previous = Environment.GetEnvironmentVariable(ChocolateyInstallVariable);
        Environment.SetEnvironmentVariable(ChocolateyInstallVariable, "  ");
        try
        {
            Assert.IsFalse(WindowsMsiProduct.ChocolateyPackageIsRegistered());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ChocolateyInstallVariable, previous);
        }
    }

    [TestMethod]
    public void ChocolateyOwnsProcess_TreatsAnUnreadableSnapshotAsNotThisInstall()
    {
        var root = Path.Combine(Path.GetTempPath(), "ti-choco-lock-" + Guid.NewGuid().ToString("N"));
        var lib = Path.Combine(root, "lib", "titanium-inspector");
        Directory.CreateDirectory(lib);
        var snapshot = Path.Combine(lib, "locked.files");
        var previous = Environment.GetEnvironmentVariable(ChocolateyInstallVariable);
        Environment.SetEnvironmentVariable(ChocolateyInstallVariable, root);
        WindowsMsiProduct.ChocolateyRegisteredForTests = () => true;
        WindowsMsiProduct.ProductCodeForTests = _ => null;
        using var locked = new FileStream(snapshot, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        try
        {
            Assert.IsFalse(
                WindowsMsiProduct.ChocolateyOwnsProcess(Path.Combine(root, "TitaniumInspector.exe")),
                "a snapshot that cannot be read is not proof this executable is the install");
        }
        finally
        {
            WindowsMsiProduct.ChocolateyRegisteredForTests = null;
            WindowsMsiProduct.ProductCodeForTests = null;
            Environment.SetEnvironmentVariable(ChocolateyInstallVariable, previous);
            locked.Dispose();
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    [TestMethod]
    public void InstallLocation_UnknownProductCode_IsAbsent()
    {
        var read = typeof(WindowsMsiProduct).GetMethod(
            "ReadInstallLocation", BindingFlags.NonPublic | BindingFlags.Static);

        var location = (string?)read!.Invoke(null, ["{00000000-0000-0000-0000-000000000000}"]);

        Assert.IsNull(location);
    }

    [TestMethod]
    public void ChocolateyOwnsProcess_RequiresProductCodeOrASnapshotOfThisExe()
    {
        var root = Path.Combine(Path.GetTempPath(), "ti-choco-own-" + Guid.NewGuid().ToString("N"));
        var lib = Path.Combine(root, "lib", "titanium-inspector");
        var exe = Path.Combine(root, "TitaniumInspector.exe");
        Directory.CreateDirectory(lib);
        File.WriteAllText(Path.Combine(lib, "installed.files"), exe + "|abc\n");
        var previous = Environment.GetEnvironmentVariable(ChocolateyInstallVariable);
        Environment.SetEnvironmentVariable(ChocolateyInstallVariable, root);
        WindowsMsiProduct.ChocolateyRegisteredForTests = () => true;
        WindowsMsiProduct.ProductCodeForTests = _ => null;
        try
        {
            Assert.IsTrue(WindowsMsiProduct.ChocolateyOwnsProcess(exe));
            File.Delete(Path.Combine(lib, "installed.files"));
            Assert.IsFalse(
                WindowsMsiProduct.ChocolateyOwnsProcess(exe),
                "a leftover lib folder without this executable is not the install");
            Assert.IsFalse(WindowsMsiProduct.ChocolateyOwnsProcess(null));
        }
        finally
        {
            WindowsMsiProduct.ChocolateyRegisteredForTests = null;
            WindowsMsiProduct.ProductCodeForTests = null;
            Environment.SetEnvironmentVariable(ChocolateyInstallVariable, previous);
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static System.Diagnostics.Process StartExit(int code)
    {
        var info = new System.Diagnostics.ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var text = code.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (OperatingSystem.IsWindows())
        {
            info.FileName = "cmd.exe";
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add("exit " + text);
        }
        else
        {
            info.FileName = "/bin/sh";
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("exit " + text);
        }

        return System.Diagnostics.Process.Start(info)
            ?? throw new InvalidOperationException("exit process did not start");
    }
}
