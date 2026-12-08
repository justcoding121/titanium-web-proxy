using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

[TestClass]
public class UpdateServiceTests
{
    [TestMethod]
    public void SuggestRid_ReturnsNonEmpty()
    {
        var rid = UpdateService.SuggestRid();
        Assert.IsFalse(string.IsNullOrWhiteSpace(rid));
        StringAssert.Contains(rid, "-");
    }

    [TestMethod]
    public void ResolveAsset_UsesRidZip_WhenMsiAssetAbsent()
    {
        var rid = UpdateService.SuggestRid();
        var manifest = new InspectorReleaseManifest
        {
            Version = "9.9.9",
            Products = new InspectorProductsBlock
            {
                Inspector = new InspectorProductAssets
                {
                    Assets = new Dictionary<string, ManifestAsset>
                    {
                        [rid] = new ManifestAsset
                        {
                            Url = "https://example.test/rid.zip",
                            Sha256 = "cc",
                        },
                    },
                },
            },
        };

        var (kind, asset) = UpdateService.ResolveAsset(manifest);
        Assert.IsNotNull(asset);
        Assert.AreEqual(UpdateApplyKind.Zip, kind);
        Assert.AreEqual("https://example.test/rid.zip", asset!.Url);
    }

    [TestMethod]
    public void ResolveAsset_UsesZip_OutsideAMacAppBundle()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        var rid = UpdateService.SuggestRid();
        var manifest = new InspectorReleaseManifest
        {
            Version = "8.0.10-beta",
            Products = new InspectorProductsBlock
            {
                Inspector = new InspectorProductAssets
                {
                    Assets = new Dictionary<string, ManifestAsset>
                    {
                        [rid] = new ManifestAsset { Url = "https://example.test/rid.zip", Sha256 = "aa" },
                        [rid + ".dmg"] = new ManifestAsset { Url = "https://example.test/rid.dmg", Sha256 = "bb" },
                    },
                },
            },
        };

        var (kind, asset) = UpdateService.ResolveAsset(manifest);
        // The test host is not inside a .app bundle, so the zip stays the right answer here.
        // The DMG preference is asserted by ResolveMacBundleAsset below.
        Assert.AreEqual(UpdateApplyKind.Zip, kind);
        Assert.AreEqual("https://example.test/rid.zip", asset!.Url);
    }

    [TestMethod]
    public void ResolveMacBundleAsset_PrefersDmg_WhenBundleAndDmgPresent()
    {
        var manifest = new InspectorReleaseManifest
        {
            Version = "8.0.10-beta",
            Products = new InspectorProductsBlock
            {
                Inspector = new InspectorProductAssets
                {
                    Assets = new Dictionary<string, ManifestAsset>
                    {
                        ["osx-arm64"] = new ManifestAsset { Url = "https://example.test/zip", Sha256 = "aa" },
                        ["osx-arm64.dmg"] = new ManifestAsset { Url = "https://example.test/dmg", Sha256 = "bb" },
                    },
                },
            },
        };

        var (kind, asset) = UpdateService.ResolveMacBundleAsset(manifest, "osx-arm64", isMacAppBundle: true);
        Assert.AreEqual(UpdateApplyKind.MacDmg, kind);
        Assert.AreEqual("https://example.test/dmg", asset!.Url);
    }

    [TestMethod]
    public void ResolveMacBundleAsset_OffersNoPackage_ForABundleWithoutADmg()
    {
        var manifest = new InspectorReleaseManifest
        {
            Version = "8.0.10-beta",
            Products = new InspectorProductsBlock
            {
                Inspector = new InspectorProductAssets
                {
                    Assets = new Dictionary<string, ManifestAsset>
                    {
                        ["osx-arm64"] = new ManifestAsset { Url = "https://example.test/zip", Sha256 = "aa" },
                    },
                },
            },
        };

        // A bundle must never be updated by overlaying publish output; without a DMG the only
        // correct answer is "no package", offered before the app quits.
        var (kind, asset) = UpdateService.ResolveMacBundleAsset(manifest, "osx-arm64", isMacAppBundle: true);
        Assert.AreEqual(UpdateApplyKind.MacDmg, kind);
        Assert.IsNull(asset);
    }

    [TestMethod]
    public void ResolveMacBundleAsset_IgnoresDmg_OutsideBundle()
    {
        var manifest = new InspectorReleaseManifest
        {
            Version = "8.0.10-beta",
            Products = new InspectorProductsBlock
            {
                Inspector = new InspectorProductAssets
                {
                    Assets = new Dictionary<string, ManifestAsset>
                    {
                        ["osx-arm64"] = new ManifestAsset { Url = "https://example.test/zip", Sha256 = "aa" },
                        ["osx-arm64.dmg"] = new ManifestAsset { Url = "https://example.test/dmg", Sha256 = "bb" },
                    },
                },
            },
        };

        // A portable unpacked install cannot consume a DMG; keep the folder overlay.
        var (kind, asset) = UpdateService.ResolveMacBundleAsset(manifest, "osx-arm64", isMacAppBundle: false);
        Assert.AreEqual(UpdateApplyKind.Zip, kind);
        Assert.AreEqual("https://example.test/zip", asset!.Url);
    }

    [TestMethod]
    public void IsMsiInstall_DetectsProgramFilesPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.IsTrue(UpdateService.IsMsiInstall(Path.Combine(pf, "Titanium Inspector")));
    }

    [TestMethod]
    public void ChocolateyManaged_RequiresThisProductNotAStaleLibFolder()
    {
        var pf = Path.Combine(Path.GetTempPath(), "Program Files", "Titanium Inspector");
        var portable = Path.Combine(Path.GetTempPath(), "TitaniumInspector-portable");
        WindowsMsiProduct.ChocolateyRegisteredForTests = () => true;
        WindowsMsiProduct.ProductCodeForTests = path =>
            path is not null && path.Contains("Program Files", StringComparison.OrdinalIgnoreCase)
                ? "{E83BC5BA-CB95-4C1C-A162-4C485E81BBAD}"
                : null;
        try
        {
            Assert.IsTrue(UpdateService.IsChocolateyManagedInstall(pf));
            Assert.IsFalse(UpdateService.IsChocolateyManagedInstall(portable));
            Assert.AreEqual(
                "upgrade titanium-inspector -y --version 9.1.0-beta --pre",
                WindowsMsiProduct.ChocolateyUpgradeArguments("9.1.0-beta", prerelease: true));
            Assert.AreEqual(
                "upgrade titanium-inspector -y --version 9.1.0",
                WindowsMsiProduct.ChocolateyUpgradeArguments("9.1.0", prerelease: false));
        }
        finally
        {
            WindowsMsiProduct.ChocolateyRegisteredForTests = null;
            WindowsMsiProduct.ProductCodeForTests = null;
        }

        WindowsMsiProduct.ChocolateyRegisteredForTests = () => true;
        WindowsMsiProduct.ProductCodeForTests = _ => null;
        WindowsMsiProduct.ChocolateyOwnsExeForTests = _ => false;
        try
        {
            Assert.IsFalse(
                UpdateService.IsChocolateyManagedInstall(pf),
                "a stale lib folder must not make a Program Files copy Chocolatey-managed");
        }
        finally
        {
            WindowsMsiProduct.ChocolateyRegisteredForTests = null;
            WindowsMsiProduct.ProductCodeForTests = null;
            WindowsMsiProduct.ChocolateyOwnsExeForTests = null;
        }

        if (!OperatingSystem.IsWindows())
            return;

        WindowsMsiProduct.ChocolateyRegisteredForTests = () => false;
        try
        {
            Assert.IsFalse(
                UpdateService.IsChocolateyManagedInspector(pf),
                "a direct MSI install keeps the Windows Installer update");
        }
        finally
        {
            WindowsMsiProduct.ChocolateyRegisteredForTests = null;
        }
    }

    [TestMethod]
    public async Task ChocolateyUpgrade_WaitsForExitZeroBeforeReportingSuccess()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-choco-up-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var settings = new SettingsService(Path.Combine(dir, "settings.json"));
        var service = new UpdateService(settings);
        string? seen = null;
        WindowsMsiProduct.RunChocolateyUpgradeForTests = args =>
        {
            seen = args;
            return 0;
        };
        try
        {
            var (ok, message) = await service.DownloadAndStartApplyAsync(new UpdateCheckResult
            {
                UpdateAvailable = true,
                AssetUrl = "https://community.chocolatey.org/packages/titanium-inspector",
                RemoteVersion = "9.2.0-beta",
                ChannelDisplay = "Stable",
                ApplyKind = UpdateApplyKind.Chocolatey,
            });

            Assert.IsTrue(ok);
            StringAssert.Contains(message, "updated");
            Assert.AreEqual("upgrade titanium-inspector -y --version 9.2.0-beta --pre", seen);

            WindowsMsiProduct.RunChocolateyUpgradeForTests = args =>
            {
                seen = args;
                return 1;
            };
            (ok, message) = await service.DownloadAndStartApplyAsync(new UpdateCheckResult
            {
                UpdateAvailable = true,
                AssetUrl = "https://community.chocolatey.org/packages/titanium-inspector",
                RemoteVersion = "9.2.0",
                ChannelDisplay = "Beta",
                ApplyKind = UpdateApplyKind.Chocolatey,
            });
            Assert.IsFalse(ok, "a non-zero Chocolatey exit must keep the app running");
            StringAssert.Contains(message, "exit code 1");
            Assert.AreEqual("upgrade titanium-inspector -y --version 9.2.0", seen);
            Assert.IsFalse(seen!.Contains("--pre", StringComparison.Ordinal));

            WindowsMsiProduct.RunChocolateyUpgradeForTests = _ => null;
            (ok, message) = await service.DownloadAndStartApplyAsync(new UpdateCheckResult
            {
                UpdateAvailable = true,
                AssetUrl = "https://community.chocolatey.org/packages/titanium-inspector",
                RemoteVersion = "9.2.0",
                ApplyKind = UpdateApplyKind.Chocolatey,
            });
            Assert.IsFalse(ok);
            StringAssert.Contains(message, "could not start");

            (ok, _) = await service.DownloadAndStartApplyAsync(new UpdateCheckResult
            {
                UpdateAvailable = true,
                AssetUrl = "https://community.chocolatey.org/packages/titanium-inspector",
                RemoteVersion = "  ",
                ApplyKind = UpdateApplyKind.Chocolatey,
            });
            Assert.IsFalse(ok);
        }
        finally
        {
            WindowsMsiProduct.RunChocolateyUpgradeForTests = null;
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [TestMethod]
    public void BuildWindowsScript_RefusesAppBundleTarget()
    {
        // Same class of bug as the macOS zip overlay: never write publish output into a bundle.
        var script = UpdateApplyHelper.BuildWindowsScript(
            42,
            UpdateApplyKind.Zip,
            @"C:\temp\a.zip",
            @"C:\Apps\Titanium Inspector.app",
            @"C:\Apps\Titanium Inspector.app",
            "8.0.10",
            "Stable");
        StringAssert.Contains(script, "Refusing to overlay a zip into an app bundle.");
    }

    [TestMethod]
    public void BuildWindowsScript_ContainsMsiexec_ForMsi()
    {
        var script = UpdateApplyHelper.BuildWindowsScript(
            42,
            UpdateApplyKind.Msi,
            @"C:\temp\a.msi",
            @"C:\Program Files\Titanium Inspector",
            @"C:\Program Files\Titanium Inspector\TitaniumInspector.exe",
            "7.0.4",
            "Stable");
        StringAssert.Contains(script, "msiexec");
        StringAssert.Contains(script, "42");
        StringAssert.Contains(script, "7.0.4");
        StringAssert.Contains(script, "Stable");
    }

    [TestMethod]
    public void BuildUnixScript_UnzipsAndRelaunches()
    {
        var script = UpdateApplyHelper.BuildUnixScript(
            99,
            "/tmp/a.zip",
            "/opt/ti",
            "/opt/ti/TitaniumInspector",
            "7.0.4-beta",
            "Beta");
        StringAssert.Contains(script, "unzip");
        StringAssert.Contains(script, "99");
        StringAssert.Contains(script, "Beta");
        StringAssert.Contains(script, "cp -Pp \"$f\" \"$target\"");
        Assert.IsFalse(script.Contains("cp -a", StringComparison.Ordinal));
        // Non-.app relaunch uses nohup; .app path is the other branch in the same script.
        StringAssert.Contains(script, "nohup");
        var remove = script.IndexOf("rm -f \"$install_dir\"/libssl.so* \"$install_dir\"/libcrypto.so*", StringComparison.Ordinal);
        var copy = script.LastIndexOf("cp -Pp \"$f\" \"$target\"", StringComparison.Ordinal);
        var guard = script.IndexOf("compgen -G \"$install_dir\"/libmsquic.so*", StringComparison.Ordinal);
        Assert.IsTrue(guard >= 0 && remove > guard, "OpenSSL removal must be limited to a directory that contains libmsquic.");
        Assert.IsTrue(remove >= 0 && copy > remove, "Linux zip apply must drop bundled OpenSSL before the overlay.");
    }

    [TestMethod]
    public void BuildUnixScript_MacAppZip_RefusesToOverlayIntoBundle()
    {
        // Regression: overlaying publish-output zip into a Developer ID .app leaves the old
        // seal describing replaced files, and macOS kills the app at launch
        // (CODESIGNING / Invalid Page). The zip branch must refuse a .app target.
        var script = UpdateApplyHelper.BuildUnixScript(
            42,
            "/tmp/a.zip",
            "/Applications/Titanium Inspector.app/Contents/MacOS",
            "/Applications/Titanium Inspector.app",
            "7.1.0-beta",
            "Stable");
        StringAssert.Contains(script, "refusing to overlay the zip into the app bundle");
        Assert.IsFalse(script.Contains("ditto \"$tmp\" \"$macos_dir\"", StringComparison.Ordinal),
            "zip apply must not write publish output into a signed .app");
        Assert.IsFalse(script.Contains("PlistBuddy", StringComparison.Ordinal),
            "zip apply no longer edits the bundle Info.plist; the DMG path replaces it intact");
        Assert.AreEqual("7.1.0", UpdateApplyHelper.StripPrereleaseSuffix("7.1.0-beta"));
    }

    [TestMethod]
    public void BuildUnixScript_MacDmg_ReplacesBundleAndVerifiesSeal()
    {
        var script = UpdateApplyHelper.BuildUnixScript(
            42,
            "/tmp/TitaniumInspector-8.0.10.dmg",
            "/Applications",
            "/Applications/Titanium Inspector.app",
            "8.0.10-beta",
            "Beta",
            UpdateScriptOptions.ForKind(UpdateApplyKind.MacDmg));

        // Mount, copy the sealed bundle out, verify, swap, relaunch.
        StringAssert.Contains(script, "hdiutil attach");
        StringAssert.Contains(script, "hdiutil detach");
        StringAssert.Contains(script, "codesign --verify --deep --strict");
        StringAssert.Contains(script, "ditto");
        StringAssert.Contains(script, "open \"$relaunch\"");
        // Must fail closed instead of leaving a half-swapped bundle.
        StringAssert.Contains(script, "keeping the installed copy");
        StringAssert.Contains(script, "mv \"$backup\" \"$relaunch\"");
        // The DMG path must never overlay into Contents/MacOS (the crash cause).
        Assert.IsFalse(script.Contains("macos_dir", StringComparison.Ordinal));
        Assert.IsFalse(script.Contains("PlistBuddy", StringComparison.Ordinal));
    }

    [TestMethod]
    public void BuildUnixScript_MacNonBundle_StillUsesZipOverlay()
    {
        // A macOS install outside a .app (portable unpacked directory) keeps the zip overlay.
        var script = UpdateApplyHelper.BuildUnixScript(
            7,
            "/tmp/a.zip",
            "/opt/ti",
            "/opt/ti/TitaniumInspector",
            "8.0.10",
            "Stable");
        StringAssert.Contains(script, "cp -Pp \"$f\" \"$target\"");
        Assert.IsFalse(script.Contains("hdiutil", StringComparison.Ordinal));
        // The .app refusal is present as a guarded branch, not an unconditional abort, so a
        // plain directory install still overlays.
        StringAssert.Contains(script, "if [[ \"$relaunch\" == *.app ]]; then");
        var refuse = script.IndexOf("refusing to overlay the zip into the app bundle", StringComparison.Ordinal);
        var overlay = script.IndexOf("cp -Pp \"$f\" \"$target\"", StringComparison.Ordinal);
        Assert.IsTrue(refuse >= 0 && overlay > refuse, "non-bundle overlay must run after the .app guard");
    }

    [TestMethod]
    public void RefuseApplyReason_WhenNotOnDmgOrAppImage_IsNull()
    {
        // Unit-test host is not a DMG/AppImage mount.
        Assert.IsNull(UpdateService.RefuseApplyReason());
    }

    [TestMethod]
    public void BuildUnixScript_DebUsesPackageManager()
    {
        var script = UpdateApplyHelper.BuildUnixScript(
            7,
            "/tmp/TitaniumInspector.deb",
            "/opt/titanium-inspector",
            "/opt/titanium-inspector/TitaniumInspector",
            "8.0.4",
            "Stable",
            UpdateScriptOptions.ForKind(UpdateApplyKind.Deb));
        StringAssert.Contains(script, "/usr/bin/apt-get");
        StringAssert.Contains(script, "install -y");
        StringAssert.Contains(script, "pkexec");
        StringAssert.Contains(script, "nohup \"$relaunch\"");
        Assert.IsFalse(script.Contains("settings.json", StringComparison.Ordinal));
        Assert.IsFalse(script.Contains("unzip", StringComparison.Ordinal));
        // dpkg remains only as the fallback when apt-get is absent.
        Assert.IsFalse(script.Contains("sudo -n dpkg -i", StringComparison.Ordinal));
    }

    [TestMethod]
    public void DetectLinuxPackageKind_NonOptDirectory_IsZip()
    {
        var previous = Environment.GetEnvironmentVariable("APPIMAGE");
        Environment.SetEnvironmentVariable("APPIMAGE", null);
        try
        {
            Assert.AreEqual(UpdateApplyKind.Zip, UpdateService.DetectLinuxPackageKind(Path.GetTempPath()));
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", previous);
        }
    }

    [TestMethod]
    public void DetectLinuxPackageKind_AppImageEnv_IsAppImage()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var previous = Environment.GetEnvironmentVariable("APPIMAGE");
        Environment.SetEnvironmentVariable("APPIMAGE", "/tmp/TitaniumInspector.AppImage");
        UpdateService.AppDirForTests = AppContext.BaseDirectory;
        try
        {
            Assert.AreEqual(UpdateApplyKind.AppImage, UpdateService.DetectLinuxPackageKind(Path.GetTempPath()));
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", previous);
            UpdateService.AppDirForTests = null;
        }
    }

    [TestMethod]
    public void DetectLinuxPackageKind_InheritedAppImageWithoutOurMount_IsNotAppImage()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var previous = Environment.GetEnvironmentVariable("APPIMAGE");
        Environment.SetEnvironmentVariable("APPIMAGE", "/tmp/OtherApp.AppImage");
        UpdateService.AppDirForTests = "/tmp/.mount_other";
        try
        {
            // A deb or zip Inspector launched from an AppImage app's terminal inherits APPIMAGE.
            // Treating that as ours would make an update replace the other app's image.
            Assert.AreNotEqual(UpdateApplyKind.AppImage,
                UpdateService.DetectLinuxPackageKind(Path.Combine(Path.GetTempPath(), "titanium-inspector")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", previous);
            UpdateService.AppDirForTests = null;
        }
    }

    [TestMethod]
    public void BuildUnixScript_AppImageReplacesFile()
    {
        var script = UpdateApplyHelper.BuildUnixScript(
            9,
            "/tmp/TitaniumInspector-9.0.0.AppImage",
            "/home/user/Downloads",
            "/home/user/Downloads/TitaniumInspector.AppImage",
            "9.0.0",
            "Stable",
            UpdateScriptOptions.ForKind(UpdateApplyKind.AppImage));
        StringAssert.Contains(script, "mv -f \"$tmp\" \"$relaunch\"");
        StringAssert.Contains(script, "chmod +x \"$tmp\"");
        Assert.IsFalse(script.Contains("unzip", StringComparison.Ordinal));
        // The image is replaced atomically, never written over while it is running.
        Assert.IsFalse(script.Contains("cp -f \"$package\" \"$relaunch\"", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ResolveAsset_AppImage_PrefersAppImageKey()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var previous = Environment.GetEnvironmentVariable("APPIMAGE");
        Environment.SetEnvironmentVariable("APPIMAGE", "/tmp/TitaniumInspector.AppImage");
        // Detection now also requires APPDIR to be the mount this process runs from; point it at
        // the test host so the process looks AppImage-hosted.
        UpdateService.AppDirForTests = AppContext.BaseDirectory;
        try
        {
            var rid = UpdateService.SuggestRid();
            var manifest = new InspectorReleaseManifest
            {
                Version = "9.9.9",
                Products = new InspectorProductsBlock
                {
                    Inspector = new InspectorProductAssets
                    {
                        Assets = new Dictionary<string, ManifestAsset>
                        {
                            [rid] = new ManifestAsset { Url = "https://example.test/rid.zip", Sha256 = "aa" },
                            [rid + ".AppImage"] = new ManifestAsset { Url = "https://example.test/app.AppImage", Sha256 = "bb" },
                        },
                    },
                },
            };

            var (kind, asset) = UpdateService.ResolveAsset(manifest);
            Assert.AreEqual(UpdateApplyKind.AppImage, kind);
            Assert.AreEqual("https://example.test/app.AppImage", asset!.Url);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", previous);
            UpdateService.AppDirForTests = null;
        }
    }

    [TestMethod]
    public void ResolveAsset_AppImageWithoutAppImageAsset_OffersNoPackage()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var previous = Environment.GetEnvironmentVariable("APPIMAGE");
        Environment.SetEnvironmentVariable("APPIMAGE", "/tmp/TitaniumInspector.AppImage");
        UpdateService.AppDirForTests = AppContext.BaseDirectory;
        try
        {
            var rid = UpdateService.SuggestRid();
            var manifest = new InspectorReleaseManifest
            {
                Version = "9.9.9",
                Products = new InspectorProductsBlock
                {
                    Inspector = new InspectorProductAssets
                    {
                        Assets = new Dictionary<string, ManifestAsset>
                        {
                            // No AppImage asset: the RID zip would be written into the read-only
                            // squashfs mount, so no package is the only safe answer.
                            [rid] = new ManifestAsset { Url = "https://example.test/rid.zip", Sha256 = "aa" },
                        },
                    },
                },
            };

            var (kind, asset) = UpdateService.ResolveAsset(manifest);
            Assert.AreEqual(UpdateApplyKind.AppImage, kind);
            Assert.IsNull(asset);
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", previous);
            UpdateService.AppDirForTests = null;
        }
    }

    [TestMethod]
    public void ResolveAsset_IgnoresAnInheritedAppImage_FromAnotherAppsTerminal()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var previous = Environment.GetEnvironmentVariable("APPIMAGE");
        Environment.SetEnvironmentVariable("APPIMAGE", "/tmp/OtherApp.AppImage");
        // The mount belongs to a different app: this process does not run from it.
        UpdateService.AppDirForTests = "/tmp/.mount_other";
        try
        {
            Assert.IsNull(UpdateService.RunningAppImagePath());
            Assert.IsFalse(UpdateService.IsRunningAppImage());
            Assert.IsNull(UpdateService.RefuseApplyReason());
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", previous);
            UpdateService.AppDirForTests = null;
        }
    }

    [TestMethod]
    public void RunningAppImagePath_AcceptsOnlyTheMountThisProcessRunsFrom()
    {
        var previousImage = Environment.GetEnvironmentVariable("APPIMAGE");
        var previousDir = Environment.GetEnvironmentVariable("APPDIR");
        var previousInjected = UpdateService.AppImagePathForTests;
        var previousAppDir = UpdateService.AppDirForTests;
        var image = Path.Combine(Path.GetTempPath(), "TitaniumInspector.AppImage");
        try
        {
            UpdateService.AppImagePathForTests = null;
            UpdateService.AppDirForTests = null;
            Environment.SetEnvironmentVariable("APPIMAGE", image);
            Environment.SetEnvironmentVariable("APPDIR", AppContext.BaseDirectory);
            Assert.AreEqual(image, UpdateService.RunningAppImagePath());

            var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            var parent = Path.GetDirectoryName(baseDir);
            Assert.IsFalse(string.IsNullOrEmpty(parent));
            UpdateService.AppDirForTests = parent;
            Assert.AreEqual(image, UpdateService.RunningAppImagePath());

            UpdateService.AppDirForTests = "x\0y";
            Assert.IsNull(UpdateService.RunningAppImagePath());
        }
        finally
        {
            Environment.SetEnvironmentVariable("APPIMAGE", previousImage);
            Environment.SetEnvironmentVariable("APPDIR", previousDir);
            UpdateService.AppImagePathForTests = previousInjected;
            UpdateService.AppDirForTests = previousAppDir;
        }
    }

    [TestMethod]
    public void PackageFileName_UsesTheKindExtension()
    {
        Assert.AreEqual("TitaniumInspector-7.1.0.deb", UpdateService.PackageFileName(UpdateApplyKind.Deb, "7.1.0"));
        Assert.AreEqual("TitaniumInspector-7.1.0.rpm", UpdateService.PackageFileName(UpdateApplyKind.Rpm, "7.1.0"));
        Assert.AreEqual("TitaniumInspector-7.1.0.AppImage", UpdateService.PackageFileName(UpdateApplyKind.AppImage, "7.1.0"));
        Assert.AreEqual("TitaniumInspector-7.1.0.dmg", UpdateService.PackageFileName(UpdateApplyKind.MacDmg, "7.1.0"));
        Assert.AreEqual("TitaniumInspector-7.1.0.msi", UpdateService.PackageFileName(UpdateApplyKind.Msi, "7.1.0"));
        // No version in the manifest must not produce a path with a hole in it.
        Assert.AreEqual("TitaniumInspector-update.zip", UpdateService.PackageFileName(UpdateApplyKind.Zip, null));
        Assert.AreEqual("TitaniumInspector-update.zip", UpdateService.PackageFileName(UpdateApplyKind.Zip, "  "));
    }

    [TestMethod]
    public void FolderIsWritable_TrueForATempFolder_FalseForAMissingOne()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-writable-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.IsTrue(UpdateService.FolderIsWritable(dir));

            // A missing folder is not writable: creating it is the caller's job, and the
            // macOS refusal depends on this returning false rather than throwing.
            Assert.IsFalse(UpdateService.FolderIsWritable(Path.Combine(dir, "absent")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [TestMethod]
    public void ResolveMacBundleAsset_NoAssets_OffersNoPackage()
    {
        var manifest = new InspectorReleaseManifest
        {
            Version = "9.9.9",
            Products = new InspectorProductsBlock { Inspector = new InspectorProductAssets { Assets = null } },
        };

        var (kind, asset) = UpdateService.ResolveMacBundleAsset(manifest, "osx-arm64", isMacAppBundle: true);
        Assert.AreEqual(UpdateApplyKind.Zip, kind);
        Assert.IsNull(asset);
    }

    [TestMethod]
    public void ResolveMacBundleAsset_BlankDmgUrl_OffersNoPackage()
    {
        var manifest = new InspectorReleaseManifest
        {
            Version = "9.9.9",
            Products = new InspectorProductsBlock
            {
                Inspector = new InspectorProductAssets
                {
                    Assets = new Dictionary<string, ManifestAsset>
                    {
                        // Present but unusable: still no package for a bundle.
                        ["osx-arm64.dmg"] = new ManifestAsset { Url = "", Sha256 = "bb" },
                        ["osx-arm64"] = new ManifestAsset { Url = "https://example.test/zip", Sha256 = "aa" },
                    },
                },
            },
        };

        var (kind, asset) = UpdateService.ResolveMacBundleAsset(manifest, "osx-arm64", isMacAppBundle: true);
        Assert.AreEqual(UpdateApplyKind.MacDmg, kind);
        Assert.IsNull(asset);
    }

    [TestMethod]
    public void Sha256_MismatchDetection_MatchesHex()
    {
        var bytes = Encoding.UTF8.GetBytes("hello");
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Assert.AreEqual(64, hash.Length);
        Assert.AreNotEqual(hash, Convert.ToHexString(SHA256.HashData("other"u8.ToArray())).ToLowerInvariant());
    }

    [TestMethod]
    public async Task ScriptedDialog_ConfirmInstallUpdate_RecordsChannel()
    {
        var dialogs = new ScriptedInspectorDialogs { InstallUpdateResult = true };
        var ok = await dialogs.ConfirmInstallUpdateAsync(null, "7.1.0", "Beta", UpdateOfferKind.Upgrade);
        Assert.IsTrue(ok);
        Assert.AreEqual(1, dialogs.InstallUpdateCalls);
        Assert.AreEqual("7.1.0", dialogs.LastInstallUpdateVersion);
        Assert.AreEqual("Beta", dialogs.LastInstallUpdateChannel);
        Assert.AreEqual(UpdateOfferKind.Upgrade, dialogs.LastInstallUpdateOfferKind);
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_UpgradeWhenRemoteNewer()
    {
        Assert.IsTrue(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 3), "7.0.4", "Stable", null, null));
        Assert.IsTrue(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 3, 0), "7.0.4", "Stable", null, null));
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_DowngradeWhenSwitchingToStable()
    {
        Assert.IsTrue(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 4), "7.0.3", "Stable", "7.0.4-beta", "Beta"));
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_SameSemverBetaOverStable_DoesNotOffer()
    {
        // Stable-looking local (no prerelease identity) must not be offered same-core beta.
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5), "7.0.5-beta", "Beta", null, null));
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.5-beta", "Beta", null, null));
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.5-beta", "Beta", "7.0.5", "Stable"));
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_NewerBetaOverStable_OffersUpgrade()
    {
        Assert.IsTrue(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.6-beta", "Beta", null, null));
        Assert.IsTrue(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.6-beta", "Beta", "7.0.5", "Stable"));
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_UpToDateWhenTagAndChannelMatch()
    {
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 4), "7.0.4-beta", "Beta", "7.0.4-beta", "Beta"));
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 4), "7.0.4", "Stable", "7.0.4", "Stable"));
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 4, 0), "7.0.4", "Stable", "7.0.4", "Stable"));
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_UpToDateStableWhenUnknownInstallAndSameSemver()
    {
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 4), "7.0.4", "Stable", null, null));
        // Assembly versions are 4-part; feed tags are 3-part — must not false-offer.
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.5", "Stable", null, null));
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_UnknownOriginOlderRemote_DoesNotOffer()
    {
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.4", "Stable", null, null));
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_ChannelSwitchAtSameSemverWhenTagKnown()
    {
        Assert.IsTrue(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 4), "7.0.4", "Stable", "7.0.4-beta", "Beta"));
        Assert.IsTrue(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 4, 0), "7.0.4", "Stable", "7.0.4-beta", "Beta"));
    }

    [TestMethod]
    public void ShouldOfferChannelInstall_UpToDateWhenInformationalMatchesRemote()
    {
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.5-beta", "Beta", null, null, "7.0.5-beta"));
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.5-beta", "Beta", null, null, "v7.0.5-beta"));
        // Without informational identity, assembly-only Stable-looking installs are not offered same-core beta.
        Assert.IsFalse(UpdateService.ShouldOfferChannelInstall(
            new Version(7, 0, 5, 0), "7.0.5-beta", "Beta", null, null));
    }

    [TestMethod]
    public void FormatNoOfferMessage_DistinguishesNoNewerBeta()
    {
        StringAssert.Contains(
            UpdateService.FormatNoOfferMessage("7.0.5", "7.0.5-beta", "Beta"),
            "No newer Beta");
        Assert.AreEqual(
            "Titanium Inspector is up to date (Stable).",
            UpdateService.FormatNoOfferMessage("7.0.5", "7.0.5", "Stable"));
    }

    [TestMethod]
    public void ShouldSeedInstalledIdentity_OnlyWhenRemoteIsLocalBuild()
    {
        Assert.IsTrue(UpdateService.ShouldSeedInstalledIdentity("7.0.5-beta", null, "7.0.5-beta"));
        Assert.IsTrue(UpdateService.ShouldSeedInstalledIdentity(null, "7.0.5-beta", "7.0.5-beta"));
        Assert.IsFalse(UpdateService.ShouldSeedInstalledIdentity(null, null, "7.0.5-beta"));
        Assert.IsFalse(UpdateService.ShouldSeedInstalledIdentity(null, "7.0.5", "7.0.5-beta"));
    }

    [TestMethod]
    public void Save_KeepsDecryptHttpsWhenTheInstalledReleaseChanges()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ti-settings-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            var settings = new SettingsService(path);
            settings.Current.DecryptHttps = true;
            settings.Current.InstalledReleaseTag = "8.0.4";
            settings.Save();

            settings.Current.InstalledReleaseTag = "8.0.6";
            settings.Current.InstalledReleaseChannel = "Stable";
            settings.Save();

            var reloaded = new SettingsService(path);
            Assert.IsTrue(reloaded.Current.DecryptHttps);
            Assert.AreEqual("8.0.6", reloaded.Current.InstalledReleaseTag);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void MsiOfferIsDowngrade_OnlyLowerProductVersion()
    {
        var v704 = new Version(7, 0, 4);
        var v705 = new Version(7, 0, 5);
        Assert.IsFalse(UpdateService.MsiOfferIsDowngrade(v705, v705));
        Assert.IsFalse(UpdateService.MsiOfferIsDowngrade(v704, v705));
        Assert.IsTrue(UpdateService.MsiOfferIsDowngrade(v705, v704));
    }

    [TestMethod]
    public void FormatInformationalVersion_StripsSourceLinkAndEmpty()
    {
        Assert.AreEqual("7.0.5-beta", UpdateService.FormatInformationalVersion("7.0.5-beta+abcdef"));
        Assert.AreEqual("7.0.5", UpdateService.FormatInformationalVersion("7.0.5"));
        Assert.IsNull(UpdateService.FormatInformationalVersion(null));
        Assert.IsNull(UpdateService.FormatInformationalVersion(""));
        Assert.IsNull(UpdateService.FormatInformationalVersion("   "));
        Assert.IsNull(UpdateService.FormatInformationalVersion("+onlymeta"));
    }

    [TestMethod]
    public void ClassifyOfferKind_DistinguishesUpgradeChannelAndDowngrade()
    {
        Assert.AreEqual(
            UpdateOfferKind.Upgrade,
            UpdateService.ClassifyOfferKind(new Version(7, 0, 4, 0), "7.0.5", "Stable", null, null));
        Assert.AreEqual(
            UpdateOfferKind.ChannelSwitch,
            UpdateService.ClassifyOfferKind(
                new Version(7, 0, 4, 0), "7.0.4", "Stable", "7.0.4-beta", "Beta"));
        Assert.AreEqual(
            UpdateOfferKind.Downgrade,
            UpdateService.ClassifyOfferKind(
                new Version(7, 0, 5, 0), "7.0.4", "Stable", "7.0.5-beta", "Beta"));
        Assert.AreEqual(
            UpdateOfferKind.None,
            UpdateService.ClassifyOfferKind(new Version(7, 0, 5, 0), "7.0.5", "Stable", null, null));
        Assert.AreEqual(
            UpdateOfferKind.None,
            UpdateService.ClassifyOfferKind(new Version(7, 0, 5, 0), "7.0.5-beta", "Beta", null, null));
        Assert.AreEqual(
            UpdateOfferKind.Upgrade,
            UpdateService.ClassifyOfferKind(new Version(7, 0, 5, 0), "7.0.6-beta", "Beta", null, null));
    }

    [TestMethod]
    public void ClassifyOfferKind_SmokeInAppApply_RemoteAboveAssemblyOffersUpgrade()
    {
        // Linux/macOS FileVersionInfo often returns 0.0.0; the harness then serves a high
        // sentinel so InformationalVersion 8.0.9 still sees an Upgrade (not a downgrade).
        Assert.AreEqual(
            UpdateOfferKind.None,
            UpdateService.ClassifyOfferKind(
                new Version(8, 0, 9, 0),
                "0.0.1-smoke-in-app",
                "Stable",
                "0.0.0",
                "Stable",
                localInformationalVersion: "8.0.9"));
        Assert.AreEqual(
            UpdateOfferKind.Upgrade,
            UpdateService.ClassifyOfferKind(
                new Version(8, 0, 9, 0),
                "99.0.0-smoke-in-app",
                "Stable",
                "0.0.0",
                "Stable",
                localInformationalVersion: "8.0.9"));
        Assert.AreEqual(
            UpdateOfferKind.Upgrade,
            UpdateService.ClassifyOfferKind(
                new Version(8, 0, 9, 0),
                "8.0.10-smoke-in-app",
                "Stable",
                "8.0.9",
                "Stable",
                localInformationalVersion: "8.0.9"));
    }

    [TestMethod]
    public void ShouldAutoApplyUpdate_RequiresLoopbackHttpFeed()
    {
        var prevApply = Environment.GetEnvironmentVariable("TITANIUM_UPDATE_AUTO_APPLY");
        var prevFeed = Environment.GetEnvironmentVariable("TITANIUM_UPDATE_FEED");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_AUTO_APPLY", "1");
            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_FEED", "http://127.0.0.1:18700/release-manifest.json");
            Assert.IsTrue(UpdateService.ShouldAutoApplyUpdate());

            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_FEED", "https://example.com/release-manifest.json");
            Assert.IsFalse(UpdateService.ShouldAutoApplyUpdate());

            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_FEED", "http://updates.example.com/release-manifest.json");
            Assert.IsFalse(UpdateService.ShouldAutoApplyUpdate());

            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_AUTO_APPLY", null);
            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_FEED", "http://127.0.0.1:18700/release-manifest.json");
            Assert.IsFalse(UpdateService.ShouldAutoApplyUpdate());
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_AUTO_APPLY", prevApply);
            Environment.SetEnvironmentVariable("TITANIUM_UPDATE_FEED", prevFeed);
        }
    }
}
