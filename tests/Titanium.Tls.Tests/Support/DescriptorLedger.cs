using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Titanium.Tls.Tests.Support;

/// <summary>
///     Descriptor accounting for Linux tests that must prove a native handle is released.
/// </summary>
/// <remarks>
///     <para>
///         /proc/self/fd is process-wide, so a raw count is not a leak signal on its own: the
///         runtime also opens file descriptors for things that are not native handles. The one
///         that matters in practice is a lazily loaded assembly from the shared framework, which
///         appears as a pair of descriptors resolving to the same <c>.dll</c> path. Those stay
///         loaded for the life of the process, so counting them reads as a two-descriptor leak
///         from whichever code path happened to trigger the load first.
///     </para>
///     <para>
///         This type therefore compares the descriptor <em>targets</em> rather than the count, and
///         ignores only additions that resolve to a shared-framework assembly file. Every other
///         addition is reported, with its target, so a future leak is self-diagnosing.
///     </para>
/// </remarks>
internal static class DescriptorLedger
{
    private const string DescriptorDirectory = "/proc/self/fd";

    /// <summary>Whether this process exposes descriptor targets through /proc.</summary>
    internal static bool IsSupported => Directory.Exists(DescriptorDirectory);

    /// <summary>
    ///     The descriptors open right now, as <c>fd=&gt;target</c> entries sorted ordinally. The
    ///     directory handle the enumeration itself holds is excluded, because it is not process state
    ///     and its number changes between enumerations.
    /// </summary>
    internal static string[] Capture()
    {
        var entries = new List<string>();
        foreach (string path in Directory.GetFiles(DescriptorDirectory))
        {
            string target = ReadTarget(path);
            if (IsEnumerationHandle(target))
            {
                continue;
            }

            entries.Add(Path.GetFileName(path) + "=>" + target);
        }

        entries.Sort(StringComparer.Ordinal);
        return entries.ToArray();
    }

    /// <summary>
    ///     Descriptors present after the window but not before it, as <c>fd=&gt;target</c> entries,
    ///     excluding additions that resolve to a shared-framework assembly file. An empty result is
    ///     the only clean outcome.
    /// </summary>
    internal static IReadOnlyList<string> Added(string[] before, string[] after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        // Compare by target, not by descriptor number: the kernel recycles numbers, so a number that
        // reappears with a different target is a different descriptor and must not mask a leak.
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string entry in before)
        {
            string target = TargetOf(entry);
            remaining[target] = remaining.TryGetValue(target, out int seen) ? seen + 1 : 1;
        }

        var added = new List<string>();
        foreach (string entry in after)
        {
            string target = TargetOf(entry);
            if (remaining.TryGetValue(target, out int seen) && seen > 0)
            {
                remaining[target] = seen - 1;
                continue;
            }

            if (IsSharedFrameworkAssembly(target))
            {
                continue;
            }

            added.Add(entry);
        }

        return added;
    }

    /// <summary>
    ///     Whether a descriptor target is an assembly file shipped in the .NET shared framework, which
    ///     the runtime maps lazily and keeps mapped. Such a descriptor is not a handle the measured code
    ///     holds, so it is the only addition the ledger ignores.
    /// </summary>
    internal static bool IsSharedFrameworkAssembly(string target)
    {
        if (string.IsNullOrEmpty(target) || !target.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string runtimeDirectory = RuntimeDirectory();
        return runtimeDirectory.Length > 0
            && target.StartsWith(runtimeDirectory, StringComparison.Ordinal);
    }

    /// <summary>The runtime directory as a rooted path with a trailing separator, or an empty string.</summary>
    internal static string RuntimeDirectory()
    {
        string directory;
        try
        {
            directory = RuntimeEnvironment.GetRuntimeDirectory();
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }

        if (string.IsNullOrEmpty(directory))
        {
            return string.Empty;
        }

        string rooted = Path.GetFullPath(directory);
        return rooted.EndsWith(Path.DirectorySeparatorChar)
            ? rooted
            : rooted + Path.DirectorySeparatorChar;
    }

    /// <summary>The target half of an <c>fd=&gt;target</c> entry.</summary>
    private static string TargetOf(string entry)
    {
        int at = entry.IndexOf("=>", StringComparison.Ordinal);
        return at < 0 ? entry : entry.Substring(at + 2);
    }

    /// <summary>
    ///     Whether a target is the directory handle held by the enumeration that produced it: on Linux
    ///     that resolves under /proc, which no product handle does.
    /// </summary>
    private static bool IsEnumerationHandle(string target) =>
        target.StartsWith("/proc/", StringComparison.Ordinal);

    /// <summary>The link target of a descriptor, or a marker when the kernel refuses or drops it.</summary>
    private static string ReadTarget(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget ?? "unresolved";
        }
        catch (IOException)
        {
            return "closed-during-read";
        }
        catch (UnauthorizedAccessException)
        {
            return "unreadable";
        }
    }
}
