using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// In-app updates must work for every Linux install kind: an AppImage replaces itself in
/// place, and deb/rpm go through the distribution tool so new dependencies resolve.
/// </summary>
[TestClass]
public class UpdateApplyScriptTests
{
    private static string Script(UpdateApplyKind kind) =>
        UpdateApplyHelper.BuildUnixScript(
            pid: 4321,
            packagePath: "/tmp/TitaniumInspector-7.1.0.pkg",
            installDir: "/home/u/.local/share/TitaniumInspector",
            relaunchPath: "/home/u/Applications/TitaniumInspector-7.0.0.AppImage",
            version: "7.1.0",
            channel: "Stable",
            kind: kind);
    [TestCleanup]
    public void Cleanup()
    {
        UpdateService.AppImagePathForTests = null;
    }

    [TestMethod]
    public void AppImage_ReplacesAtomically_WithBackupAndAliveCheck()
    {
        var script = Script(UpdateApplyKind.AppImage);

        // Never write straight over the running image.
        Assert.IsFalse(script.Contains("cp -f \"$package\" \"$relaunch\"", StringComparison.Ordinal),
            "The image must be staged to a temp file and renamed into place.");
        StringAssert.Contains(script, "tmp=\"$relaunch.new.$$\"");
        StringAssert.Contains(script, "mv -f \"$tmp\" \"$relaunch\"");
        StringAssert.Contains(script, "\"$relaunch.bak\"");
        StringAssert.Contains(script, "kill -0 \"$new_pid\"");
        // A failure must restore the previous image instead of leaving a broken one.
        StringAssert.Contains(script, "restored the previous version");
    }

    [TestMethod]
    public void AppImage_RefusesAReadOnlyFolder()
    {
        var script = Script(UpdateApplyKind.AppImage);
        StringAssert.Contains(script, "folder is not writable");
    }

    [TestMethod]
    public void Deb_UsesAptGet_AndNeverBareDpkgOnly()
    {
        var script = Script(UpdateApplyKind.Deb);

        StringAssert.Contains(script, "/usr/bin/apt-get");
        StringAssert.Contains(script, "install -y");
        // dpkg remains the fallback when apt is absent, but must not be the primary path.
        StringAssert.Contains(script, "/usr/bin/dpkg");
        Assert.IsFalse(script.Contains("sudo -n dpkg -i", StringComparison.Ordinal));
        // A detached helper cannot prompt, so a non-interactive sudo is the only sudo allowed.
        Assert.IsFalse(script.Contains("elif [[ -x /usr/bin/sudo ]]", StringComparison.Ordinal),
            "A detached helper has no terminal for an interactive sudo prompt.");
    }

    [TestMethod]
    public void Rpm_PrefersDnf_ThenZypper()
    {
        var script = Script(UpdateApplyKind.Rpm);

        StringAssert.Contains(script, "/usr/bin/dnf");
        StringAssert.Contains(script, "install -y");
        StringAssert.Contains(script, "/usr/bin/zypper");
        StringAssert.Contains(script, "--allow-unsigned-rpm");
        Assert.IsFalse(script.Contains("sudo -n rpm -Uvh", StringComparison.Ordinal));
    }

    [TestMethod]
    public void DebAndRpm_HandOffToTheSystemInstaller_WhenElevationIsUnavailable()
    {
        foreach (var kind in new[] { UpdateApplyKind.Deb, UpdateApplyKind.Rpm })
        {
            var script = Script(kind);
            StringAssert.Contains(script, "xdg-open \"$package\"");
            StringAssert.Contains(script, "Opened the package in your software installer");
        }
    }

    [TestMethod]
    public void EveryKind_PrefixesARelativePackagePathForApt()
    {
        var script = Script(UpdateApplyKind.Deb);
        // apt-get resolves a bare filename as a package name, not a file.
        StringAssert.Contains(script, "package=\"./$package\"");
    }

    [TestMethod]
    public void RefuseApplyReason_IsNull_WhenTheAppImageFolderIsWritable()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux AppImage only.");

        var dir = Path.Combine(Path.GetTempPath(), "ti-appimage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var image = Path.Combine(dir, "TitaniumInspector.AppImage");
        File.WriteAllText(image, "image");

        try
        {
            UpdateService.AppImagePathForTests = image;
            Assert.IsNull(UpdateService.RefuseApplyReason(), "A writable folder must allow an in-app update.");
            Assert.IsTrue(UpdateService.AppImageFolderIsWritable(image));
        }
        finally
        {
            UpdateService.AppImagePathForTests = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [TestMethod]
    public void RefuseApplyReason_Explains_WhenTheFolderIsNotWritable()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux AppImage only.");

        var missing = Path.Combine(Path.GetTempPath(), "ti-absent-" + Guid.NewGuid().ToString("N"), "x.AppImage");
        UpdateService.AppImagePathForTests = missing;

        var reason = UpdateService.RefuseApplyReason();
        Assert.IsNotNull(reason);
        StringAssert.Contains(reason, "not writable");
        Assert.IsFalse(UpdateService.AppImageFolderIsWritable(missing));
    }

    [TestMethod]
    public void RefuseApplyReason_IsNull_ForANormalLinuxInstall()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Inconclusive("Linux only.");

        UpdateService.AppImagePathForTests = null;
        Assert.IsNull(UpdateService.RefuseApplyReason());
    }

    [TestMethod]
    public void EveryGeneratedScript_IsValidBashSyntax()
    {
        if (!File.Exists("/bin/bash"))
            Assert.Inconclusive("bash only.");

        var dir = Path.Combine(Path.GetTempPath(), "ti-apply-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var kind in new[]
                     {
                         UpdateApplyKind.AppImage, UpdateApplyKind.Deb, UpdateApplyKind.Rpm, UpdateApplyKind.Zip,
                     })
            {
                var path = Path.Combine(dir, kind + ".sh");
                File.WriteAllText(path, Script(kind));

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "/bin/bash",
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                };
                psi.ArgumentList.Add("-n");
                psi.ArgumentList.Add(path);

                using var process = System.Diagnostics.Process.Start(psi)!;
                var stderr = process.StandardError.ReadToEnd();
                process.WaitForExit(20_000);

                Assert.AreEqual(0, process.ExitCode, kind + " script is not valid bash: " + stderr);
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }
}
