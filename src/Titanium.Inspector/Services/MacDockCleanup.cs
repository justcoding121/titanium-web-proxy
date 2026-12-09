using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Titanium.Inspector.Services;

/// <summary>
///     Removes the Dock shortcut and the Launch Services record a macOS install leaves behind.
/// </summary>
/// <remarks>
///     <para>
///         Moving the bundle to the Trash is not enough. The Dock keeps its own record of the tile
///         in the <c>com.apple.dock</c> preference domain (<c>persistent-apps</c>,
///         <c>recent-apps</c> and <c>persistent-others</c>), and Launch Services keeps a database
///         entry keyed by <c>CFBundleIdentifier</c>. Neither is owned by the bundle, so deleting
///         the <c>.app</c> leaves a tile whose target is now
///         <c>~/.Trash/Titanium Inspector.app</c>. Clicking it reports that the app is trashed.
///     </para>
///     <para>
///         The fix has to be applied through <c>defaults</c> rather than by editing the plist file:
///         <c>cfprefsd</c> owns that file and overwrites a direct edit. The Dock is restarted
///         afterwards because it renders the tile list from memory until then.
///     </para>
///     <para>
///         Every system call is a seam so the whole flow runs under test without touching the
///         developer's real Dock, Launch Services database or running Dock process.
///     </para>
/// </remarks>
internal static class MacDockCleanup
{
    /// <summary>Dock preference domain that holds the tile lists.</summary>
    internal static string DockDomain { get; set; } = "com.apple.dock";

    /// <summary>Tile lists that can hold an application shortcut.</summary>
    internal static IReadOnlyList<string> TileLists { get; } =
        ["persistent-apps", "recent-apps", "persistent-others"];

    /// <summary>
    ///     Bundle identifiers used by current and older builds. A tile carrying one of these is
    ///     ours no matter where on disk it points.
    /// </summary>
    internal static IReadOnlyList<string> BundleIdentifiers { get; } =
        ["io.github.justcoding121.TitaniumInspector", "com.justcoding121.titaniuminspector"];

    /// <summary>Bundle file names, for tiles written before the identifier was recorded.</summary>
    internal static IReadOnlyList<string> BundleFileNames { get; } = ["Titanium Inspector.app", "TitaniumInspector.app"];

    private const string Defaults = "/usr/bin/defaults";
    private const string Killall = "/usr/bin/killall";
    private const string LaunchServicesRegister =
        "/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework" +
        "/Support/lsregister";

    /// <summary>Test hook: captures stdout, the way <c>defaults export</c> is read.</summary>
    internal static Func<string, string[], (bool Ok, string StdOut)> RunCaptureForTests { get; set; } = RunCapture;

    /// <summary>Test hook: runs a command and reports whether it exited 0.</summary>
    internal static Func<string, string[], bool> RunForTests { get; set; } = RunQuiet;

    /// <summary>Home directory to build the Trash path from. Defaults to the real profile.</summary>
    internal static string? HomeForTests { get; set; }

    /// <summary>The production capture runner, restorable by a test cleanup.</summary>
    internal static Func<string, string[], (bool Ok, string StdOut)> DefaultRunCapture => RunCapture;

    /// <summary>The production run runner, restorable by a test cleanup.</summary>
    internal static Func<string, string[], bool> DefaultRunQuiet => RunQuiet;

    /// <summary>What an install left behind that the shortcut cleanup removed.</summary>
    /// <param name="Tiles">Dock tiles deleted from the preference domain.</param>
    /// <param name="LaunchServices">A Launch Services record was withdrawn.</param>
    internal sealed record Result(int Tiles, bool LaunchServices)
    {
        /// <summary>True when anything at all was cleaned.</summary>
        public bool Anything => Tiles > 0 || LaunchServices;
    }

    /// <summary>
    ///     <c>--remove-dock-shortcut</c>: the command form of the cleanup, so a shell uninstaller
    ///     and a user whose bundle is already gone can run the same code.
    /// </summary>
    /// <returns>0 when the shortcut is gone, 1 when it could not be confirmed.</returns>
    public static int Run(Action<string>? write = null)
    {
        var log = write ?? Console.WriteLine;
        if (!OperatingSystem.IsMacOS())
        {
            log("Dock shortcuts are a macOS concept; nothing to remove here.");
            return 0;
        }

#pragma warning disable CA1416 // guarded by the OperatingSystem.IsMacOS check above
        var result = RemoveAppShortcuts(TryFindInstalledBundlePath());
#pragma warning restore CA1416
        Report(result, log);
        return result.Anything ? 0 : 1;
    }

    /// <summary>
    ///     Removes every Dock tile and Launch Services record that points at Inspector, then
    ///     restarts the Dock so the tile disappears immediately. Never throws.
    /// </summary>
    /// <param name="bundlePath">The bundle being removed, when this process runs from one.</param>
    [SupportedOSPlatform("macos")]
    internal static Result RemoveAppShortcuts(string? bundlePath)
    {
        Result result;
        try
        {
            result = new Result(RemoveStaleTiles(), UnregisterFromLaunchServices(CandidateBundlePaths(bundlePath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            // An unreadable preference domain is not worth failing an uninstall over.
            return new Result(0, false);
        }

        if (result.Tiles > 0)
            RestartDock();

        return result;
    }

    /// <summary>Writes one line describing what happened, for the uninstall log.</summary>
    internal static void Report(Result result, Action<string> log)
    {
        if (result.Tiles > 0)
            log($"Removed {result.Tiles} Dock shortcut(s).");
        else
            log("No Dock shortcut was found.");

        if (result.LaunchServices)
            log("Withdrew the Launch Services registration.");
    }

    /// <summary>
    ///     Deletes the matching tiles from every tile list. Returns how many were removed.
    /// </summary>
    internal static int RemoveStaleTiles()
    {
        var (ok, xml) = RunCaptureForTests(Defaults, ["export", DockDomain, "-"]);
        if (!ok || string.IsNullOrWhiteSpace(xml))
            return 0;

        XDocument document;
        try
        {
            document = XDocument.Parse(xml);
        }
        catch (XmlException)
        {
            // A truncated or hand-edited plist is not worth failing an uninstall over.
            return 0;
        }
        var domain = document.Root?.Element("dict");
        if (domain is null)
            return 0;

        var removed = 0;
        foreach (var listName in TileLists)
        {
            var list = PlistValue(domain, listName);
            if (list is null || list.Name != "array")
                continue;

            var stale = list.Elements("dict").Where(IsInspectorTile).ToList();
            foreach (var tile in stale)
                tile.Remove();
            removed += stale.Count;
        }

        if (removed == 0)
            return 0;

        return ImportDomain(document) ? removed : 0;
    }

    /// <summary>True when a Dock tile belongs to Inspector, wherever on disk it points.</summary>
    internal static bool IsInspectorTile(XElement tile)
    {
        var data = PlistValue(tile, "tile-data");
        if (data is null)
            return false;

        var identifier = PlistValue(data, "bundle-identifier")?.Value.Trim();
        if (!string.IsNullOrEmpty(identifier)
            && BundleIdentifiers.Contains(identifier, StringComparer.OrdinalIgnoreCase))
            return true;

        // Older builds wrote the tile without an identifier, so fall back to the file it names.
        var url = PlistValue(PlistValue(data, "file-data"), "_CFURLString")?.Value.Trim();
        if (string.IsNullOrEmpty(url))
            return false;

        var path = UrlToPath(url);
        return path is not null
               && BundleFileNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     A <c>_CFURLString</c> is a <c>file://</c> URL in current tiles and a bare path in older
    ///     ones. Both give a native path here, without the trailing separator a directory URL keeps
    ///     so <see cref="Path.GetFileName"/> still yields the bundle name.
    /// </summary>
    internal static string? UrlToPath(string url)
    {
        string? path;
        if (url.StartsWith('/'))
        {
            path = url;
        }
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            path = uri.LocalPath;
        }
        else
        {
            return null;
        }

        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    ///     Withdraws the Launch Services record for each bundle location Inspector can be found at.
    ///     A record that survives a delete is what makes clicking the tile say the app is trashed.
    /// </summary>
    internal static bool UnregisterFromLaunchServices(IEnumerable<string> paths)
    {
        var cleared = false;
        foreach (var path in paths.Where(static p => !string.IsNullOrWhiteSpace(p))
                     .Distinct(StringComparer.Ordinal))
        {
            cleared |= RunForTests(LaunchServicesRegister, ["-u", path]);
        }

        return cleared;
    }

    /// <summary>Every path a Dock tile or Launch Services record could name for this app.</summary>
    internal static IEnumerable<string> CandidateBundlePaths(string? bundlePath)
    {
        var home = HomeForTests ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(bundlePath))
            yield return bundlePath;

        foreach (var name in BundleFileNames)
        {
            // Uninstall moved the bundle here; the record outlives the move.
            // These are macOS paths, so they must use '/' regardless of the host that runs the
            // logic: Path.Combine would emit a backslash on Windows and produce a path that macOS
            // Launch Services can never match. The unit tests run on every CI OS.
            yield return CombinePosix(home, ".Trash", name);
            yield return $"/Volumes/Titanium Inspector/{name}";
        }

        // Finder renames a Trash move that collides with an earlier one ("Titanium Inspector
        // 10.13.08 AM.app"), and each rename left its own Launch Services record. Those are stale
        // entries for bundles that no longer exist, so withdraw them too.
        var trash = Path.Combine(home, ".Trash");
        foreach (var dir in TrashBundlesNamedAfterInspector(trash))
            yield return dir;
    }

    /// <summary>
    /// Trashed bundles whose name starts with an Inspector bundle name, including Finder's
    /// timestamped renames. Missing or unreadable Trash yields nothing.
    /// </summary>
    internal static IEnumerable<string> TrashBundlesNamedAfterInspector(string trash)
    {
        string[] entries;
        try
        {
            if (!Directory.Exists(trash))
                return [];
            entries = Directory.GetDirectories(trash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A Trash we cannot read is not a reason to fail an uninstall.
            return [];
        }

        return entries.Where(static dir =>
        {
            var name = Path.GetFileName(dir);
            return name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                   && BundleFileNames.Any(bundle =>
                       name.StartsWith(Path.GetFileNameWithoutExtension(bundle), StringComparison.OrdinalIgnoreCase));
        });
    }

    /// <summary>Joins with '/' always; for paths that belong to a POSIX volume.</summary>
    private static string CombinePosix(string first, string second, string third) =>
        $"{first.TrimEnd('/')}/{second}/{third}";

    /// <summary>The bundle this process runs from, if any. Also what <c>--remove-dock-shortcut</c> uses.</summary>
    [SupportedOSPlatform("macos")]
    internal static string? TryFindInstalledBundlePath() => MacAppRelocation.TryFindAppBundlePath();

    /// <summary>Restarts the Dock so it re-reads the tile list it was rendering from memory.</summary>
    internal static bool RestartDock() => RunForTests(Killall, ["Dock"]);

    /// <summary>
    ///     Reads a value out of a plist <c>dict</c> element. Keys and values are siblings, so the
    ///     scan has to pair them rather than look up a child by name.
    /// </summary>
    internal static XElement? PlistValue(XElement? dict, string key)
    {
        if (dict is null || dict.Name != "dict")
            return null;

        string? pending = null;
        foreach (var child in dict.Elements())
        {
            if (child.Name == "key")
            {
                pending = child.Value;
                continue;
            }

            if (pending is not null && string.Equals(pending, key, StringComparison.Ordinal))
                return child;

            pending = null;
        }

        return null;
    }

    private static bool ImportDomain(XDocument document)
    {
        var temp = Path.Combine(
            Path.GetTempPath(), "titanium-dock-" + Guid.NewGuid().ToString("N") + ".plist");
        try
        {
            // Written by hand, not with XDocument.Save: the saved DOCTYPE carries an empty internal
            // subset ("<!DOCTYPE plist ... []>") that Apple's plist parser rejects, and `defaults`
            // reports that only on stderr while the import has already failed.
            using (var writer = XmlWriter.Create(temp, new XmlWriterSettings
                   {
                       Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                       Indent = true,
                   }))
            {
                document.Root!.WriteTo(writer);
            }

            return RunForTests(Defaults, ["import", DockDomain, temp]);
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temp file is harmless.
            }
        }
    }

    private static (bool Ok, string StdOut) RunCapture(string fileName, string[] args)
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
            foreach (var arg in args)
                info.ArgumentList.Add(arg);

            using var process = Process.Start(info);
            if (process is null)
                return (false, string.Empty);

            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit(20_000);
            return (process.ExitCode == 0, stdout);
        }
        catch
        {
            return (false, string.Empty);
        }
    }

    private static bool RunQuiet(string fileName, string[] args)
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
            foreach (var arg in args)
                info.ArgumentList.Add(arg);

            using var process = Process.Start(info);
            if (process is null)
                return false;

            process.WaitForExit(20_000);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
