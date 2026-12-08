using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using Titanium.Cli.Updates;
using Titanium.Web.Proxy.Abstractions.Plugins;
using Titanium.Web.Proxy.Abstractions.Updates;

namespace Titanium.Cli.Config;

/// <summary>
/// Loads <c>Titanium.Plus.dll</c> into the default assembly context when it sits beside the executable.
    /// Plus stays in that context for the process (the same way the xDS and GeoIP satellites load) so cache
    /// middleware does not cross into a collectible context on every request. Dependencies are taken from
    /// <c>Titanium.Plus.files</c> or from a dll already beside the executable. Third-party script plugins keep
    /// their own collectible load. <c>titanium update --plus</c> runs in a separate process and does not load
    /// Plus before it swaps files.
/// </summary>
internal static class PlusLoader
{
    private const string PlusAssemblyFileName = "Titanium.Plus.dll";

    private static readonly System.Threading.Lock Gate = new();
    private static Assembly? _plusAssembly;
    private static string? _loadDirectory;
    private static HashSet<string>? _bundleNames;
    private static int _resolverRegistered;

    /// <summary>Ownership of a plugin directory for the group-write decision.</summary>
    internal readonly record struct DirectoryGroupTrust(bool OwnedByCurrentUser, bool PrivateOrSoleGroup, bool ProbeFailed);

    /// <summary>Test hook. Null uses the Linux ownership probe.</summary>
    internal static Func<string, DirectoryGroupTrust>? DirectoryGroupTrustForTests { get; set; }

    /// <summary>Test hook. Null clears group-write with the real mode bits.</summary>
    internal static Func<string, bool>? ClearGroupWriteForTests { get; set; }

    /// <summary>Test hook. Null uses the real mode check.</summary>
    internal static Func<string, bool>? WritableByOtherUsersForTests { get; set; }

    internal static void ResetDirectoryTrustForTests()
    {
        DirectoryGroupTrustForTests = null;
        ClearGroupWriteForTests = null;
        WritableByOtherUsersForTests = null;
    }

    public static ITitaniumPlusModule? TryLoad(out string? warning)
    {
        if (!PlusPaths.IsLinux)
            return TryLoadFrom(AppContext.BaseDirectory, out warning);

        // Linux: the plugin directory first, then a legacy copy beside the binary.
        // A folder that cannot serve this CLI (a different version, or a half-written bundle) must not
        // hide a good copy in the next folder, so remember the reason and keep looking.
        warning = null;
        foreach (var directory in PlusPaths.SearchDirectories())
        {
            var dll = Path.Combine(directory, PlusAssemblyFileName);
            if (!File.Exists(dll))
                continue;

            // An older install can leave the directory group-writable. Clear that bit only when the
            // group is this user's private group. A shared group, or a chmod that does not stick,
            // refuses the load.
            if (!TryTightenOwnedDirectory(directory) || IsWritableByOtherUsers(directory))
            {
                warning ??= $"Refusing to load Plus from {directory}: it is writable by other users.";
                continue;
            }

            if (IsIncomplete(directory))
            {
                warning ??= $"Plus in {directory} is incomplete. Run: titanium update --plus";
                continue;
            }
            if (!PlusPaths.VersionMatches(dll, out var plusVersion, out var cliVersion))
            {
                warning ??= DescribeVersionMismatch(plusVersion, cliVersion);
                continue;
            }

            var module = TryLoadFrom(directory, out var loadWarning);
            if (module is not null)
            {
                warning = loadWarning;
                return module;
            }

            warning ??= loadWarning;
        }

        warning ??= "Plus features enabled but " + PlusAssemblyFileName + " was not found. Install it with: titanium update --plus";
        return null;
    }

    /// <summary>
    ///     Say which side is behind. "Does not match" left users guessing whether to update the
    ///     CLI or Plus.
    /// </summary>
    internal static string DescribeVersionMismatch(string? plusVersion, string? cliVersion)
    {
        var prefix = PlusPaths.IsRootForTests == true ? "sudo " : "";
        if (plusVersion is not null && cliVersion is not null
            && Version.TryParse(plusVersion, out var plus)
            && Version.TryParse(cliVersion, out var cli))
        {
            if (ReleaseVersion.ToComparable(plus) < ReleaseVersion.ToComparable(cli))
            {
                return $"Plus {plusVersion} is older than CLI {cliVersion}. Run: {prefix}titanium update --plus";
            }

            if (ReleaseVersion.ToComparable(plus) > ReleaseVersion.ToComparable(cli))
            {
                return $"Plus {plusVersion} is newer than CLI {cliVersion}. Update the CLI first: {prefix}titanium update";
            }
        }

        return $"Plus {plusVersion} does not match CLI {cliVersion}. Run: {prefix}titanium update --plus";
    }

    /// <summary>
    ///     Clears group-write when this user owns the directory and its group is private.
    ///     Returns false when the load must be refused: chmod failed, ownership could not be
    ///     proven, or a shared group can still write.
    /// </summary>
    /// <remarks>
    ///     Ubuntu's default umask can leave the plugin directory group-writable. That bit is removed
    ///     only for the owner's private group. A shared group is left alone and then refused when it
    ///     can write. Every DLL in the directory is included, not only the Plus assembly.
    /// </remarks>
    private static bool TryTightenOwnedDirectory(string directory)
    {
        if (!OperatingSystem.IsLinux()
            && DirectoryGroupTrustForTests is null
            && ClearGroupWriteForTests is null)
        {
            return true;
        }

        var trust = DirectoryGroupTrustForTests?.Invoke(directory)
            ?? (OperatingSystem.IsLinux()
                ? ProbeLinuxDirectory(directory)
                : new DirectoryGroupTrust(false, false, ProbeFailed: true));
        if (trust.ProbeFailed)
            return false;

        // A shared group is not tightened. If it can write, refuse the load.
        if (!trust.OwnedByCurrentUser || !trust.PrivateOrSoleGroup)
            return !IsWritableByOtherUsers(directory);

        if (ClearGroupWriteForTests is { } forced)
            return forced(directory);

        if (!OperatingSystem.IsLinux())
            return true;

        return ClearGroupWriteOnDirectoryAndDlls(directory);
    }

    /// <summary>
    ///     Clears group-write on <paramref name="path" />. False when the bit is still set or chmod failed.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static bool ClearGroupWrite(string path, bool isDirectory)
    {
        try
        {
            var exists = isDirectory ? Directory.Exists(path) : File.Exists(path);
            if (!exists)
                return true;

            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.GroupWrite) == 0)
                return true;

            File.SetUnixFileMode(path, mode & ~UnixFileMode.GroupWrite);
            return (File.GetUnixFileMode(path) & UnixFileMode.GroupWrite) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException or ArgumentException)
        {
            // Fail closed: a mode we could not change is not safe to load.
            return false;
        }
    }

    [SupportedOSPlatform("linux")]
    private static bool ClearGroupWriteOnDirectoryAndDlls(string directory)
    {
        if (!ClearGroupWrite(directory, isDirectory: true))
            return false;

        try
        {
            foreach (var dll in Directory.EnumerateFiles(directory, "*.dll"))
            {
                if (!ClearGroupWrite(dll, isDirectory: false))
                    return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    ///     True when the plugin directory or any DLL in it is writable by someone other than the owner.
    ///     Group-write counts: a shared group must not be able to replace a DLL the CLI loads.
    /// </summary>
    internal static bool IsWritableByOtherUsers(string directory)
    {
        if (WritableByOtherUsersForTests is { } hook)
            return hook(directory);

        if (!OperatingSystem.IsLinux())
            return false;

        const UnixFileMode unsafeBits = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        try
        {
            if (Directory.Exists(directory)
                && (File.GetUnixFileMode(directory) & unsafeBits) != 0)
            {
                return true;
            }

            if (!Directory.Exists(directory))
                return false;

            foreach (var dll in Directory.EnumerateFiles(directory, "*.dll"))
            {
                if ((File.GetUnixFileMode(dll) & unsafeBits) != 0)
                    return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException or ArgumentException)
        {
            // Unknown mode: refuse rather than load code we could not check.
            return true;
        }
    }

    /// <summary>Pure ownership decision used by the Linux probe and by tests.</summary>
    internal static DirectoryGroupTrust ClassifyOwnership(
        bool exists,
        uint fileUid,
        uint fileGid,
        uint euid,
        uint egid,
        string? groupLine,
        string userName)
    {
        if (!exists)
            return new DirectoryGroupTrust(false, false, ProbeFailed: true);

        var owned = fileUid == euid;
        // Only the user's primary group can be treated as private. Another GID may be some other
        // account's primary group without that account appearing in the member list.
        var privateGroup = fileGid == egid && !GroupListsOtherMembers(groupLine, userName);
        return new DirectoryGroupTrust(owned, privateGroup, ProbeFailed: false);
    }

    /// <summary>True when <paramref name="groupLine"/> names a member other than <paramref name="userName"/>.</summary>
    internal static bool GroupListsOtherMembers(string? groupLine, string userName)
    {
        if (string.IsNullOrEmpty(groupLine))
            return true;

        var parts = groupLine.Split(':');
        if (parts.Length < 4)
            return true;

        foreach (var member in parts[3].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!member.Equals(userName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static DirectoryGroupTrust ProbeLinuxDirectory(string directory)
    {
        if (!Directory.Exists(directory))
            return new DirectoryGroupTrust(false, false, ProbeFailed: true);

        if (!TryReadProcIds(out var euid, out var egid) || !TryStatOwner(directory, out var uid, out var gid))
            return new DirectoryGroupTrust(false, false, ProbeFailed: true);

        return ClassifyOwnership(true, uid, gid, euid, egid, ReadGroupLine(gid), Environment.UserName);
    }

    private static bool TryReadProcIds(out uint euid, out uint egid)
    {
        euid = 0;
        egid = 0;
        try
        {
            if (!File.Exists("/proc/self/status"))
                return false;

            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("Uid:", StringComparison.Ordinal))
                    euid = ParseProcId(line);
                else if (line.StartsWith("Gid:", StringComparison.Ordinal))
                    egid = ParseProcId(line);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static uint ParseProcId(string line)
    {
        var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 && uint.TryParse(parts[2], out var id) ? id : 0;
    }

    private static string? ReadGroupLine(uint gid)
    {
        try
        {
            if (!File.Exists("/etc/group"))
                return null;

            foreach (var line in File.ReadLines("/etc/group"))
            {
                var parts = line.Split(':');
                if (parts.Length >= 3 && uint.TryParse(parts[2], out var id) && id == gid)
                    return line;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return null;
    }

    private static bool TryStatOwner(string path, out uint uid, out uint gid)
    {
        uid = 0;
        gid = 0;
        var stat = File.Exists("/usr/bin/stat") ? "/usr/bin/stat" : File.Exists("/bin/stat") ? "/bin/stat" : null;
        if (stat is null)
            return false;

        var info = new ProcessStartInfo
        {
            FileName = stat,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("%u %g");
        info.ArgumentList.Add(path);

        try
        {
            using var process = Process.Start(info);
            if (process is null)
                return false;

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(2_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Already gone.
                }

                return false;
            }

            var text = stdout.GetAwaiter().GetResult().Trim();
            _ = stderr.GetAwaiter().GetResult();
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 2
                && uint.TryParse(parts[0], out uid)
                && uint.TryParse(parts[1], out gid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// True when <c>Titanium.Plus.files</c> lists an assembly that is not in the folder: an update
    /// was interrupted between writing the list and the files, so loading it would fail partway.
    /// </summary>
    internal static bool IsIncomplete(string directory)
    {
        var listPath = Path.Combine(directory, UpdateCommand.PlusFileListName);
        if (!File.Exists(listPath))
            return false;

        try
        {
            foreach (var raw in File.ReadAllLines(listPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.Contains("..", StringComparison.Ordinal) ||
                    line.IndexOfAny(['/', '\\']) >= 0)
                {
                    continue;
                }

                if (!line.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!File.Exists(Path.Combine(directory, line)))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable list: let the load attempt surface the real error.
            return false;
        }

        return false;
    }

    /// <summary>Load Plus from <paramref name="directory"/>. Tests stage a directory that is not the test host base.</summary>
    internal static ITitaniumPlusModule? TryLoadFrom(string directory, out string? warning)
    {
        warning = null;
        directory = Path.GetFullPath(directory);
        var dllPath = Path.Combine(directory, PlusAssemblyFileName);
        if (!File.Exists(dllPath))
        {
            warning = "Plus features enabled but " + PlusAssemblyFileName + " was not found beside the executable. Install it with: titanium update --plus.";
            return null;
        }

        try
        {
            lock (Gate)
            {
                if (_plusAssembly is not null)
                {
                    return FindModule(_plusAssembly, ref warning);
                }

                var already = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(loaded =>
                    string.Equals(loaded.GetName().Name, "Titanium.Plus", StringComparison.OrdinalIgnoreCase));
                PublishBundleList(directory);
                EnsureResolver();
                if (already is not null)
                {
                    _plusAssembly = already;
                    return FindModule(already, ref warning);
                }

                PreloadSharedHostDependencies(directory);
                var asm = AssemblyLoadContext.Default.LoadFromAssemblyPath(dllPath);
                _plusAssembly = asm;
                return FindModule(asm, ref warning);
            }
        }
        catch (Exception ex)
        {
            warning = $"Failed to load Plus: {ex.Message}";
            return null;
        }
    }

    /// <summary>
    /// Resolves a Plus bundle dependency, or null when the simple name is not listed in
    /// <c>Titanium.Plus.files</c>. Used by the default-context resolver and by tests.
    /// </summary>
    internal static Assembly? TryResolveListedDependency(AssemblyName name) =>
        ResolveBundleDependency(AssemblyLoadContext.Default, name);

    private static void PublishBundleList(string directory)
    {
        _loadDirectory = directory;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var listPath = Path.Combine(directory, UpdateCommand.PlusFileListName);
        if (File.Exists(listPath))
        {
            foreach (var raw in File.ReadAllLines(listPath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.Contains("..", StringComparison.Ordinal) ||
                    line.IndexOfAny(['/', '\\']) >= 0)
                {
                    continue;
                }

                if (!line.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                names.Add(line[..^4]);
            }
        }

        _bundleNames = names;
    }

    private static void EnsureResolver()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) == 0)
        {
            AssemblyLoadContext.Default.Resolving += ResolveBundleDependency;
        }
    }

    private static Assembly? ResolveBundleDependency(AssemblyLoadContext context, AssemblyName name)
    {
        _ = context;
        var simple = name.Name;
        var directory = _loadDirectory;
        if (simple is null || directory is null)
        {
            return null;
        }

        var candidate = Path.Combine(directory, simple + ".dll");
        var listed = _bundleNames?.Contains(simple) == true;
        // The file list is the bundle contract. A dll that is already beside the CLI (a previous
        // install, or a harness that left a dependency in place without re-listing it) still has to load.
        // Names with no file here stay unresolved so the rest of the process is unchanged.
        if (!listed && !File.Exists(candidate))
        {
            return null;
        }

        if (!File.Exists(candidate))
        {
            return null;
        }

        var alreadyLoaded = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(loaded =>
            string.Equals(loaded.GetName().Name, simple, StringComparison.OrdinalIgnoreCase));
        if (alreadyLoaded is not null)
        {
            return alreadyLoaded;
        }

        return LoadFromPath(candidate);
    }

    private static void PreloadSharedHostDependencies(string directory)
    {
        foreach (var name in new[]
                 {
                     "Google.Protobuf", "Google.Api.CommonProtos", "Grpc.Core.Api", "Grpc.Net.Common",
                     "Grpc.Net.Client", "DnsClient",
                 })
        {
            if (AssemblyLoadContext.Default.Assemblies.Any(a =>
                    string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var candidate = Path.Combine(directory, name + ".dll");
            if (!File.Exists(candidate))
            {
                continue;
            }

            try
            {
                LoadFromPath(candidate);
            }
            catch (Exception ex) when (IsTransientAssemblyLoad(ex) || ex is BadImageFormatException or FileLoadException)
            {
                // Best-effort; Resolving still loads the dependency when Plus asks for it.
            }
        }
    }

    private static Assembly LoadFromPath(string candidate)
    {
        const int attempts = 5;
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            try
            {
                return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
            }
            catch (Exception ex) when (IsTransientAssemblyLoad(ex) && attempt < attempts)
            {
                Thread.Sleep(50 * attempt);
            }
        }

        return AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate);
    }

    private static ITitaniumPlusModule? FindModule(Assembly asm, ref string? warning)
    {
        foreach (var type in asm.GetExportedTypes())
        {
            if (!typeof(ITitaniumPlusModule).IsAssignableFrom(type) || type.IsAbstract)
            {
                continue;
            }

            // Only modules with a public parameterless ctor (skip accidental assignable types).
            if (type.GetConstructor(Type.EmptyTypes) is null)
            {
                continue;
            }

            if (Activator.CreateInstance(type) is not ITitaniumPlusModule module)
            {
                continue;
            }

            var abstractionsVersion = typeof(ITitaniumPlusModule).Assembly.GetName().Version ?? new Version(0, 0);
            if (abstractionsVersion < module.RequiredAbstractionsVersion)
            {
                warning =
                    $"Plus requires Abstractions {module.RequiredAbstractionsVersion} but host has {abstractionsVersion}; skipping Plus.";
                return null;
            }

            return module;
        }

        warning = PlusAssemblyFileName + " did not export ITitaniumPlusModule.";
        return null;
    }

    private static bool IsTransientAssemblyLoad(Exception ex)
    {
        for (var inner = ex; inner is not null; inner = inner.InnerException)
        {
            if (inner.Message.Contains("not legal in the current state", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
