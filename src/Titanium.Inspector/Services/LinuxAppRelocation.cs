using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using Titanium.Web.Proxy.Abstractions.Updates;

namespace Titanium.Inspector.Services;

/// <summary>
///     Outcome when an AppImage-hosted Inspector meets a local user install.
/// </summary>
internal enum LinuxRelocateAction
{
    Install,
    Replace,
    OpenExisting,
}

/// <summary>
///     Detects Inspector launched from an AppImage and installs into
///     ~/.local/share/TitaniumInspector (same layout as packaging install.sh).
/// </summary>
internal static class LinuxAppRelocation
{
    internal const string AppDirName = "TitaniumInspector";
    internal const string ExeName = "TitaniumInspector";

    /// <summary>Captured sessions kept inside the install directory by older builds.</summary>
    internal const string SessionCacheFolderName = "session-cache";

    /// <summary>Freedesktop icon name shared by the desktop entry and the deb/rpm packages.</summary>
    internal const string IconId = "titanium-inspector";

    /// <summary>
    ///     Command line of a package install, if one is present. Tests override it; production
    ///     reads it to decide whether a package already owns the launcher.
    /// </summary>
    internal static string PackageExecutablePath { get; set; } = "/opt/titanium-inspector/TitaniumInspector";
    private const string UserLocalDirName = ".local";
    private const string ShareDirName = "share";

    /// <summary>Unit tests set this so the AppImage decision runs on the Windows coverage host.</summary>
    internal static bool TreatAsLinuxForTests { get; set; }

    /// <summary>When set, install paths stay under this directory instead of the user profile.</summary>
    internal static string? HomeForTests { get; set; }

    /// <summary>
    ///     Overrides the deb/rpm executable path. Packaging smoke tests use it to exercise the
    ///     AppImage install path on a machine that also has the package installed.
    /// </summary>
    internal const string PackageExecutableOverrideEnv = "TITANIUM_PACKAGE_EXE";

    private static string Home =>
        string.IsNullOrWhiteSpace(HomeForTests)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : HomeForTests;

    /// <summary>True when APPIMAGE is set or BaseDirectory looks like a squashfs mount.</summary>
    [SupportedOSPlatform("linux")]
    public static bool IsRunningFromAppImage()
    {
        if (!OperatingSystem.IsLinux() && !TreatAsLinuxForTests)
            return false;

        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        if (!string.IsNullOrWhiteSpace(appImage) && File.Exists(appImage))
            return true;

        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        // appimagetool mounts under /tmp/.mount_* or /tmp/appimage_*
        return baseDir.Contains("/.mount_", StringComparison.Ordinal)
               || baseDir.Contains("/appimage_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     True when a deb/rpm install owns the system launcher. A local install would write
    ///     <c>~/.local</c> files that take precedence over the package and point at a copy the
    ///     package manager does not know about.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool IsPackageInstallPresent()
    {
        // An explicit empty value means "pretend no package is installed", which lets the
        // smoke test reach the launcher path on a host that also has the deb/rpm.
        var overridePath = Environment.GetEnvironmentVariable(PackageExecutableOverrideEnv);
        if (overridePath is not null)
            return overridePath.Length > 0 && File.Exists(overridePath);

        return File.Exists(PackageExecutablePath);
    }

    /// <summary>
    ///     Offer Install locally when running from AppImage (or re-offer when newer than install).
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static bool ShouldOfferInstall(InspectorSettings settings)
    {
        if ((!OperatingSystem.IsLinux() && !TreatAsLinuxForTests) || !IsRunningFromAppImage())
            return false;

        // A package already owns the launcher: offering a local install would write ~/.local
        // files that shadow the package and point at a copy dpkg/rpm does not track.
        if (IsPackageInstallPresent())
            return false;

        if (!settings.LinuxAppImageInstallPromptDismissed)
            return true;

        var decision = DecideRelocateAction();
        return decision is LinuxRelocateAction.Install or LinuxRelocateAction.Replace;
    }

    [SupportedOSPlatform("linux")]
    public static LinuxRelocateAction DecideRelocateAction(
        Version? runningVersion = null,
        Version? installedVersion = null,
        string? installDir = null)
    {
        runningVersion ??= ReadRunningVersion();

        if (installedVersion is not null)
        {
            return ReleaseVersion.Compare(runningVersion, installedVersion) > 0
                ? LinuxRelocateAction.Replace
                : LinuxRelocateAction.OpenExisting;
        }

        installDir ??= DefaultInstallDir();
        var exe = Path.Combine(installDir, ExeName);
        if (!File.Exists(exe))
            return LinuxRelocateAction.Install;

        var fromExe = ReadInstalledVersion(exe);
        if (fromExe is null)
            return LinuxRelocateAction.OpenExisting;

        return ReleaseVersion.Compare(runningVersion, fromExe) > 0
            ? LinuxRelocateAction.Replace
            : LinuxRelocateAction.OpenExisting;
    }

    [SupportedOSPlatform("linux")]
    public static string DefaultInstallDir()
    {
        var home = Home;
        return Path.Combine(home, UserLocalDirName, ShareDirName, AppDirName);
    }

    [SupportedOSPlatform("linux")]
    public static string DefaultWrapperPath()
    {
        var home = Home;
        return Path.Combine(home, UserLocalDirName, "bin", "titanium-inspector");
    }

    /// <summary>
    ///     Copy current AppImage payload into ~/.local/share/TitaniumInspector and register a wrapper.
    /// </summary>
    [SupportedOSPlatform("linux")]
    public static string InstallToLocalShare()
    {
        var sourceDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        return InstallToLocalShare(sourceDir, DefaultInstallDir());
    }

    /// <summary>
    ///     Atomic install: copy into a sibling temp directory, swap into place, restore the
    ///     previous install if the swap fails. Test hook takes explicit paths.
    /// </summary>
    /// <param name="sourceDir">Payload to copy (the AppImage mount root).</param>
    /// <param name="dest">Directory to become the install.</param>
    /// <param name="registrationRoot">
    ///     Home used for the <c>.local/bin</c> wrapper and desktop entry. Defaults to the real home.
    ///     Tests pass their scratch root so an install into a temp directory never rewrites the
    ///     developer's real launcher to point at a path that cleanup then deletes.
    /// </param>
    [SupportedOSPlatform("linux")]
    internal static string InstallToLocalShare(string sourceDir, string dest, string? registrationRoot = null)
    {
        sourceDir = sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        dest = dest.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(dest)
            ?? throw new InvalidOperationException("Install destination has no parent directory");
        Directory.CreateDirectory(parent);

        var staging = Path.Combine(parent, AppDirName + ".tmp-" + Guid.NewGuid().ToString("N"));
        try
        {
            DirectoryAtomicReplace.TryDelete(staging);
            Directory.CreateDirectory(staging);
            CopyDirectory(sourceDir, staging);
            AdoptExistingSessionCache(dest, staging);

            var stagedExe = Path.Combine(staging, ExeName);
            if (File.Exists(stagedExe))
                TryChmodExecutable(stagedExe);

            DirectoryAtomicReplace.Commit(staging, dest);
        }
        catch
        {
            DirectoryAtomicReplace.TryDelete(staging);
            throw;
        }

        TryWriteWrapper(dest, registrationRoot);
        TryWriteDesktopEntry(dest, registrationRoot);
        TryInstallIcons(ResolveAppImageRootFrom(sourceDir), registrationRoot);
        return dest;
    }

    /// <summary>
    ///     Moves a captured-session folder from the current install into the staged copy so the
    ///     atomic swap does not delete the user's data. Older builds kept the cache inside the
    ///     install directory.
    /// </summary>
    private static void AdoptExistingSessionCache(string dest, string staging)
    {
        var existing = Path.Combine(dest, SessionCacheFolderName);
        if (!Directory.Exists(existing))
            return;

        try
        {
            var target = Path.Combine(staging, SessionCacheFolderName);
            DirectoryAtomicReplace.TryDelete(target);
            Directory.Move(existing, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep going: a failed data move must not block installing the app.
        }
    }

    private static void TryChmodExecutable(string exe)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/chmod",
                ArgumentList = { "+x", exe },
                UseShellExecute = false,
                CreateNoWindow = true,
            })?.WaitForExit(5_000);
        }
        catch
        {
            // best-effort
        }
    }

    private static void TryChmodFile(string path, string mode)
    {
        RunQuiet("", "/bin/chmod", mode, path);
    }

    /// <summary>Runs a helper and waits briefly. Never throws; a missing helper is ignored.</summary>
    private static void RunQuiet(string workingDirectory, string fileName, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (!string.IsNullOrEmpty(workingDirectory))
                info.WorkingDirectory = workingDirectory;
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            Process.Start(info)?.WaitForExit(5_000);
        }
        catch
        {
            // best-effort
        }
    }

    [SupportedOSPlatform("linux")]
    public static void RelaunchInstalled(string installDir)
    {
        var exe = Path.Combine(installDir, ExeName);
        if (!File.Exists(exe))
            throw new FileNotFoundException("Installed TitaniumInspector not found", exe);

        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = installDir,
            UseShellExecute = false,
        });
    }

    internal static Version ReadRunningVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();
        return ReleaseVersion.ToComparable(asm.GetName().Version);
    }

    /// <summary>
    ///     Best-effort: read FileVersionInfo from the installed binary.
    ///     The Linux apphost often has no version resource; the sibling dll does.
    /// </summary>
    internal static Version? ReadInstalledVersion(string exePath)
    {
        var fromFile = TryReadFileVersion(exePath);
        if (fromFile is not null)
            return fromFile;

        var dll = Path.ChangeExtension(exePath, ".dll");
        if (!string.Equals(dll, exePath, StringComparison.OrdinalIgnoreCase)
            && File.Exists(dll))
            return TryReadFileVersion(dll);

        return null;
    }

    private static Version? TryReadFileVersion(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (!string.IsNullOrWhiteSpace(info.ProductVersion)
                && Version.TryParse(ReleaseVersion.StripPrerelease(info.ProductVersion.Split('+')[0]), out var product))
                return ReleaseVersion.ToComparable(product);

            if (!string.IsNullOrWhiteSpace(info.FileVersion)
                && Version.TryParse(ReleaseVersion.StripPrerelease(info.FileVersion), out var file))
                return ReleaseVersion.ToComparable(file);
        }
        catch
        {
            // ignore
        }

        return null;
    }

    private static void CopyDirectory(string source, string dest)
    {
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, dir);
            Directory.CreateDirectory(Path.Combine(dest, rel));
        }

        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(source, file);
            var target = Path.Combine(dest, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    [SupportedOSPlatform("linux")]
    private static void TryWriteWrapper(string installDir, string? registrationRoot = null)
    {
        try
        {
            var home = registrationRoot ?? Home;
            var wrapper = Path.Combine(home, UserLocalDirName, "bin", "titanium-inspector");
            Directory.CreateDirectory(Path.GetDirectoryName(wrapper)!);
            var exe = Path.Combine(installDir, ExeName);
            File.WriteAllText(wrapper, "#!/usr/bin/env bash\nexec \"" + exe.Replace("\"", "\\\"", StringComparison.Ordinal) + "\" \"$@\"\n");
            Process.Start(new ProcessStartInfo
            {
                FileName = "/bin/chmod",
                ArgumentList = { "+x", wrapper },
                UseShellExecute = false,
                CreateNoWindow = true,
            })?.WaitForExit(5_000);
        }
        catch
        {
            // best-effort
        }
    }

    private static void TryWriteDesktopEntry(string installDir, string? registrationRoot = null)
    {
        try
        {
            var home = registrationRoot ?? Home;
            var apps = Path.Combine(home, UserLocalDirName, ShareDirName, "applications");
            Directory.CreateDirectory(apps);
            var exe = Path.Combine(installDir, ExeName);
            var desktop = Path.Combine(apps, "titanium-inspector.desktop");
            File.WriteAllText(desktop,
                "[Desktop Entry]\n" +
                "Type=Application\n" +
                "Name=Titanium Inspector\n" +
                "Comment=Desktop MITM traffic debugger\n" +
                "Exec=" + EscapeDesktopExec(exe) + "\n" +
                "TryExec=" + exe + "\n" +
                "Icon=" + IconId + "\n" +
                "Terminal=false\n" +
                "Categories=Development;\n" +
                "StartupNotify=true\n");
            TryChmodFile(desktop, "644");
            RunQuiet("", "update-desktop-database", apps);
        }
        catch
        {
            // best-effort
        }
    }

    /// <summary>
    ///     Quote and escape a path for a desktop entry <c>Exec=</c> value, per the Desktop Entry
    ///     spec: inside quotes escape <c>\</c>, <c>"</c>, <c>`</c> and <c>$</c>, then escape
    ///     <c>%</c> because it starts a field code. A path containing either otherwise produces
    ///     an entry that will not launch.
    /// </summary>
    internal static string EscapeDesktopExec(string path)
    {
        var escaped = path
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("$", "\\$", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal);
        return "\"" + escaped + "\"";
    }

    /// <summary>
    ///     Copies the hicolor icon set from the AppImage mount into the user's icon theme so the
    ///     desktop entry shows the app icon instead of a generic placeholder.
    /// </summary>
    [SupportedOSPlatform("linux")]
    internal static void TryInstallIcons(string appImageRoot, string? registrationRoot = null)
    {
        try
        {
            var home = registrationRoot ?? Home;
            var source = Path.Combine(appImageRoot, "usr", ShareDirName, "icons", "hicolor");
            if (!Directory.Exists(source))
                return;

            var target = Path.Combine(home, UserLocalDirName, ShareDirName, "icons", "hicolor");
            var copied = false;
            foreach (var sizeDir in Directory.GetDirectories(source))
            {
                var appsSource = Path.Combine(sizeDir, "apps");
                if (!Directory.Exists(appsSource))
                    continue;

                var appsTarget = Path.Combine(target, Path.GetFileName(sizeDir), "apps");
                Directory.CreateDirectory(appsTarget);
                foreach (var icon in Directory.GetFiles(appsSource, IconId + ".*"))
                {
                    File.Copy(icon, Path.Combine(appsTarget, Path.GetFileName(icon)), overwrite: true);
                    copied = true;
                }
            }

            if (copied)
                RunQuiet("", "gtk-update-icon-cache", "-f", "-t", target);
        }
        catch
        {
            // best-effort
        }
    }

    /// <summary>Path of the AppImage mount root, derived from <c>APPIMAGE</c>'s payload layout.</summary>
    [SupportedOSPlatform("linux")]
    internal static string ResolveAppImageRoot() =>
        ResolveAppImageRootFrom(AppContext.BaseDirectory);

    /// <summary>Mount root for a payload directory that is either <c>&lt;root&gt;/usr/bin</c> or the root itself.</summary>
    [SupportedOSPlatform("linux")]
    internal static string ResolveAppImageRootFrom(string payloadDir)
    {
        var baseDir = payloadDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // AppRun layout: <root>/usr/bin
        if (baseDir.EndsWith(Path.Combine("usr", "bin"), StringComparison.Ordinal))
            return Path.GetDirectoryName(Path.GetDirectoryName(baseDir)) ?? baseDir;
        return baseDir;
    }
}
