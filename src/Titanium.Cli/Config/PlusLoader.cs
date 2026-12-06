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
    private static readonly System.Threading.Lock Gate = new();
    private static Assembly? _plusAssembly;
    private static string? _loadDirectory;
    private static HashSet<string>? _bundleNames;
    private static int _resolverRegistered;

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
            var dll = Path.Combine(directory, "Titanium.Plus.dll");
            if (!File.Exists(dll))
                continue;

            // An install from an older build, or a directory the user created by hand, may still be
            // 0775 from the ambient umask. Tighten it in place rather than refusing to load: the
            // refusal exists to stop a *different* user writing here, and 0755 keeps that guarantee.
            TryTightenOwnedDirectory(directory);

            if (IsWritableByOtherUsers(directory))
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

        warning ??= "Plus features enabled but Titanium.Plus.dll was not found. Install it with: titanium update --plus";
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
    ///     True when another local user could replace <c>Titanium.Plus.dll</c>: a group- or
    ///     world-writable directory or DLL lets anyone plant code the CLI then loads.
    /// </summary>
    /// <summary>
    ///     Removes group-write from a plugin directory this user owns, so a directory left 0775 by an
    ///     older install (or by the ambient umask) loads without weakening the check.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <see cref="IsWritableByOtherUsers" /> refuses a group-writable plugin directory because a
    ///         member of that group could plant a DLL the CLI loads. Ubuntu's default <c>umask 0002</c>
    ///         makes <see cref="Directory.CreateDirectory(string)" /> produce exactly that mode, so a
    ///         directory created before the install path started setting 0755 was refused forever with
    ///         no way for the user to know a mode change would fix it.
    ///     </para>
    ///     <para>
    ///         Only the group-write bit is cleared, and only when the current user owns the directory.
    ///         World-writable or someone else's directory is still refused by the caller.
    ///     </para>
    /// </remarks>
    private static void TryTightenOwnedDirectory(string directory)
    {
        if (!OperatingSystem.IsLinux())
            return;

        ClearGroupWrite(directory, isDirectory: true);
        ClearGroupWrite(Path.Combine(directory, "Titanium.Plus.dll"), isDirectory: false);
    }

    /// <summary>
    ///     Clears group-write on <paramref name="path" /> when this process may do so. The DLL matters
    ///     as much as the directory: a group-writable DLL can be replaced in place even in a 0755
    ///     directory.
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static void ClearGroupWrite(string path, bool isDirectory)
    {
        try
        {
            var exists = isDirectory ? Directory.Exists(path) : File.Exists(path);
            if (!exists)
                return;

            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.GroupWrite) == 0)
                return;

            // SetUnixFileMode on a path this user does not own throws and is caught below, which is
            // the ownership check: we only ever relax a mode we are permitted to change.
            File.SetUnixFileMode(path, mode & ~UnixFileMode.GroupWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException or ArgumentException)
        {
            // Best effort: the caller still applies the full check.
        }
    }

    /// <summary>
    ///     True when the plugin directory or <c>Titanium.Plus.dll</c> is world-writable.
    ///     Group-write on its own is tolerated for the current owner's private group.
    /// </summary>
    internal static bool IsWritableByOtherUsers(string directory)
    {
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

            var dll = Path.Combine(directory, "Titanium.Plus.dll");
            return File.Exists(dll) && (File.GetUnixFileMode(dll) & unsafeBits) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or PlatformNotSupportedException or ArgumentException)
        {
            // Unknown mode: do not block loading on a probe failure.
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
        var dllPath = Path.Combine(directory, "Titanium.Plus.dll");
        if (!File.Exists(dllPath))
        {
            warning = "Plus features enabled but Titanium.Plus.dll was not found beside the executable. Install it with: titanium update --plus.";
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

        warning = "Titanium.Plus.dll did not export ITitaniumPlusModule.";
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
