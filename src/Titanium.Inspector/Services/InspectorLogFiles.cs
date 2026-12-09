namespace Titanium.Inspector.Services;

/// <summary>
/// Pure helpers for Inspector dated log files: default folder, names, prune, and path migration.
/// </summary>
public static class InspectorLogFiles
{
    public const string FilePrefix = "titanium-inspector-";
    public const string LegacyFileName = "titanium-inspector.log";

    public static string DefaultFolder() =>
        Path.Combine(InspectorPaths.ConfigDirectory(), "logs");

    /// <summary>Resolves the configured folder, falling back to <see cref="DefaultFolder"/>.</summary>
    public static string ResolveFolder(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            return DefaultFolder();
        }

        return Path.GetFullPath(configured.Trim());
    }

    public static string NewFileName(DateTime now) =>
        $"{FilePrefix}{now:yyyy-MM-dd_HH-mm-ss}.log";

    /// <summary>
    /// Returns a unique path in <paramref name="folder"/> for <paramref name="now"/>.
    /// If the base name already exists, appends <c>_2</c>, <c>_3</c>, …
    /// </summary>
    public static string UniquePath(string folder, DateTime now)
    {
        Directory.CreateDirectory(folder);
        var baseName = NewFileName(now);
        var candidate = Path.Combine(folder, baseName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(baseName);
        var i = 2;
        while (true)
        {
            candidate = Path.Combine(folder, $"{stem}_{i}.log");
            if (!File.Exists(candidate))
            {
                return candidate;
            }

            i++;
        }
    }

    /// <summary>
    /// Deletes older Inspector log files until at most <paramref name="keep"/> remain.
    /// Never deletes <paramref name="currentFile"/> or unrelated files.
    /// Matches both dated <c>titanium-inspector-*.log</c> and legacy <c>titanium-inspector.log*</c>.
    /// </summary>
    public static void Prune(string folder, int keep, string? currentFile)
    {
        if (keep < 1 || !Directory.Exists(folder))
        {
            return;
        }

        var currentFull = TryGetFullPath(currentFile);
        var files = CollectInspectorLogFiles(folder);
        files.Sort(NewestFirst);

        var survivors = ChooseSurvivors(files, keep, currentFull);
        foreach (var file in files)
        {
            if (TryGetFileFullName(file, out var full) && !survivors.Contains(full))
            {
                TryDelete(full);
            }
        }
    }

    /// <summary>
    /// Newest first. LastWriteTimeUtc alone is not enough: within one second every file compares
    /// equal, so the order fell back to whatever the directory enumeration returned and the wrong
    /// file could survive. Tie-break on the <c>_N</c> suffix, then on the name.
    /// </summary>
    private static int NewestFirst(FileInfo a, FileInfo b)
    {
        var byWrite = b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc);
        if (byWrite != 0)
        {
            return byWrite;
        }

        var bySuffix = FileOrderSuffix(b.Name).CompareTo(FileOrderSuffix(a.Name));
        return bySuffix != 0 ? bySuffix : string.CompareOrdinal(b.Name, a.Name);
    }

    /// <summary>
    /// The files that stay: the protected current file (when present) plus the newest others up to
    /// <paramref name="keep"/>. Deciding this first, rather than counting during the delete pass,
    /// is what stops "keep: 2" leaving three files when the current file sorts last.
    /// </summary>
    private static HashSet<string> ChooseSurvivors(
        List<FileInfo> files, int keep, string? currentFull)
    {
        var survivors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (currentFull is not null
            && files.Any(f => string.Equals(f.FullName, currentFull, StringComparison.OrdinalIgnoreCase)))
        {
            survivors.Add(currentFull);
        }

        foreach (var file in files)
        {
            if (survivors.Count >= keep)
            {
                break;
            }

            if (TryGetFileFullName(file, out var full))
            {
                survivors.Add(full);
            }
        }

        return survivors;
    }

    /// <summary>
    /// The <c>_N</c> generation in a dated log name (<c>_2</c>, <c>_4</c>, …), or 1 for the first
    /// file of that timestamp. Used only to break LastWriteTime ties within the same second.
    /// </summary>
    internal static int FileOrderSuffix(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var underscore = stem.LastIndexOf('_');
        if (underscore < 0)
        {
            return 1;
        }

        return int.TryParse(stem.AsSpan(underscore + 1), out var n) && n > 0 ? n : 1;
    }

    private static string? TryGetFullPath(string? path)
    {        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static List<FileInfo> CollectInspectorLogFiles(string folder)
    {
        var files = new List<FileInfo>();
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (!IsInspectorLogFileName(Path.GetFileName(path)))
            {
                continue;
            }

            try
            {
                files.Add(new FileInfo(path));
            }
            catch (IOException)
            {
                // skip unreadable
            }
            catch (UnauthorizedAccessException)
            {
                // skip unreadable
            }
        }

        return files;
    }

    private static bool TryGetFileFullName(FileInfo file, out string full)
    {
        try
        {
            full = file.FullName;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            full = "";
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // best effort
        }
        catch (UnauthorizedAccessException)
        {
            // best effort
        }
    }

    /// <summary>
    /// If <paramref name="path"/> ends with <c>.log</c>, returns its directory; otherwise returns
    /// the path as a folder (trimmed). Empty/null stays null/empty.
    /// </summary>
    public static string? MigrateFilePathToFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        var trimmed = path.Trim();
        if (trimmed.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(trimmed);
            return string.IsNullOrEmpty(dir) ? trimmed : dir;
        }

        return trimmed;
    }

    public static bool IsInspectorLogFileName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        if (fileName.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Legacy: titanium-inspector.log, titanium-inspector.log.1, …
        return fileName.Equals(LegacyFileName, StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith(LegacyFileName + ".", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Opens the log folder in the OS file manager. Creates it if missing.</summary>
    public static bool TryOpenLogsFolder(string? configuredFolder, out string? error) =>
        TryOpenLogsFolder(configuredFolder, onOpened: null, out error);

    /// <summary>
    /// Opens the log folder. <paramref name="onOpened"/> runs once the launcher accepts the request,
    /// so the caller can step its own window back and let the folder be seen. Creates the folder if
    /// missing.
    /// </summary>
    public static bool TryOpenLogsFolder(
        string? configuredFolder,
        Action? onOpened,
        out string? error)
    {
        var folder = ResolveFolder(configuredFolder);
        if (!TryEnsureFolder(folder, out error))
        {
            return false;
        }

        return DesktopShell.TryOpenDirectory(folder, DesktopShell.GetCurrentPlatform(), onOpened, out error);
    }

    /// <summary>
    /// Same as <see cref="TryOpenLogsFolder"/> but off the UI thread, so a slow desktop
    /// launcher cannot freeze the settings window.
    /// </summary>
    public static Task<(bool Ok, string? Error)> TryOpenLogsFolderAsync(
        string? configuredFolder,
        Action? onOpened = null) =>
        Task.Run(() =>
        {
            var ok = TryOpenLogsFolder(configuredFolder, onOpened, out var error);
            return (ok, error);
        });

    private static bool TryEnsureFolder(string folder, out string? error)
    {
        try
        {
            Directory.CreateDirectory(folder);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }
}
