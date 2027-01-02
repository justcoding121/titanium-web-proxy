using System.Globalization;
using System.Text;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// One mapping from a <c>/proc/&lt;pid&gt;/smaps</c> block: the bytes private to one process and the
/// bytes shared with other processes, plus the mapping identity used to count shared pages once.
/// </summary>
internal readonly record struct SmapsMapping(string Key, long PrivateBytes, long SharedBytes);

/// <summary>
/// Linux tree unique set size (USS + shared-once), computed from full <c>/proc/&lt;pid&gt;/smaps</c>
/// per mapping rather than <c>smaps_rollup</c>.
/// </summary>
/// <remarks>
/// <para>
/// For a process tree: sum <c>Private_Clean + Private_Dirty</c> over every process, then for each
/// distinct mapping take the maximum shared portion across processes and count it once. Within one
/// process every VMA contributes its own shared portion in full, because two VMAs that happen to
/// share <c>dev:inode:offset</c> (for example one file range mapped at two addresses) both count
/// toward that process's RSS. A single process therefore sums to USS + shared = RSS
/// (<c>Shared_Clean + Shared_Dirty</c> plus the private buckets).
/// </para>
/// <para>
/// Unlike PSS and private-only accounting, this total is invariant when unrelated processes start or
/// stop and split or drop shared pages: inside-tree sharing (for example worker processes cleared by
/// fork) is counted once, while sharing with processes outside the tree is counted in full.
/// </para>
/// </remarks>
internal static class LinuxTreeUniqueRss
{
    /// <summary>
    /// Compute the tree unique set size from one <c>smaps</c> text per process in the tree. Returns
    /// null when the texts contain no mapping blocks.
    /// </summary>
    public static long? Compute(IEnumerable<string> smapsTexts)
    {
        long privateSum = 0;
        var sharedByMapping = new Dictionary<string, long>(StringComparer.Ordinal);
        var anyMapping = false;

        foreach (var text in smapsTexts)
        {
            var processSharedByMapping = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var mapping in Parse(text))
            {
                anyMapping = true;
                privateSum += mapping.PrivateBytes;
                if (!processSharedByMapping.TryGetValue(mapping.Key, out var processShared))
                    processShared = 0;
                processSharedByMapping[mapping.Key] = processShared + mapping.SharedBytes;
            }

            foreach (var (key, processShared) in processSharedByMapping)
            {
                if (!sharedByMapping.TryGetValue(key, out var treeShared)
                    || processShared > treeShared)
                {
                    sharedByMapping[key] = processShared;
                }
            }
        }

        if (!anyMapping)
            return null;

        long sharedSum = 0;
        foreach (var shared in sharedByMapping.Values)
            sharedSum += shared;

        return privateSum + sharedSum;
    }

    /// <summary>
    /// Parse the per-mapping blocks of one <c>smaps</c> file. The shared portion is
    /// <c>Shared_Clean + Shared_Dirty</c> so that private + shared reproduces RSS.
    /// </summary>
    public static IEnumerable<SmapsMapping> Parse(string smapsText)
    {
        var result = new List<SmapsMapping>();
        if (string.IsNullOrEmpty(smapsText))
            return result;

        string? header = null;
        long privateBytes = 0;
        long sharedBytes = 0;
        var sawCounter = false;

        void Flush()
        {
            if (header is null || !sawCounter)
                return;
            result.Add(new SmapsMapping(MappingKey(header), privateBytes, sharedBytes));
        }

        using var reader = new StringReader(smapsText);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
                continue;

            if (line[0] != ' ' && line[0] != '\t' && IsMappingHeader(line))
            {
                Flush();
                header = line.Trim();
                privateBytes = 0;
                sharedBytes = 0;
                sawCounter = false;
                continue;
            }

            if (header is null)
                continue;

            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var field = line.AsSpan(0, colon).Trim();
            var valueText = line.AsSpan(colon + 1).Trim();
            var value = ParseKilobytes(valueText);
            if (value is null)
                continue;

            if (field.SequenceEqual("Private_Clean") || field.SequenceEqual("Private_Dirty"))
            {
                privateBytes += value.Value;
                sawCounter = true;
            }
            else if (field.SequenceEqual("Shared_Clean") || field.SequenceEqual("Shared_Dirty"))
            {
                sharedBytes += value.Value;
                sawCounter = true;
            }
        }

        Flush();
        return result;
    }

    private static bool IsMappingHeader(string line)
    {
        var space = line.IndexOf(' ');
        if (space <= 0)
            return false;
        var range = line.AsSpan(0, space);
        var dash = range.IndexOf('-');
        if (dash <= 0 || dash >= range.Length - 1)
            return false;
        if (!IsHex(range[..dash]) || !IsHex(range[(dash + 1)..]))
            return false;
        // A header carries at least the permission token after the address range.
        return line.IndexOf(' ', space + 1) > 0;
    }

    private static bool IsHex(ReadOnlySpan<char> text)
    {
        if (text.Length == 0)
            return false;
        foreach (var c in text)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }

        return true;
    }

    private static long? ParseKilobytes(ReadOnlySpan<char> text)
    {
        var space = text.IndexOf(' ');
        var number = space < 0 ? text : text[..space];
        if (!long.TryParse(number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
            return null;
        return kb * 1024;
    }

    /// <summary>
    /// Mapping identity for shared-page accounting. File-backed mappings are identified by
    /// <c>dev:inode:offset</c> so the same file mapping is counted once even if processes mapped it at
    /// different addresses; anonymous mappings have no file identity and use the full header
    /// (address range, permissions, offset, device and inode), which is identical across forked
    /// workers sharing an inherited anonymous region.
    /// </summary>
    private static string MappingKey(string header)
    {
        var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5)
            return header;

        var offset = parts[2];
        var dev = parts[3];
        var inode = parts[4];
        var path = parts.Length >= 6 ? string.Join(' ', parts, 5, parts.Length - 5) : "";

        var fileBacked = path.Length > 0
                         && path[0] != '['
                         && !string.Equals(path, "/dev/zero (deleted)", StringComparison.Ordinal)
                         && !string.Equals(dev, "00:00", StringComparison.Ordinal)
                         && inode != "0";
        if (fileBacked)
        {
            var sb = new StringBuilder(header.Length);
            sb.Append("file:").Append(dev).Append(':').Append(inode).Append(':').Append(offset);
            return sb.ToString();
        }

        var anon = new StringBuilder(header.Length + 5);
        anon.Append("anon:").Append(parts[0]).Append(':').Append(parts[1]).Append(':')
            .Append(offset).Append(':').Append(dev).Append(':').Append(inode);
        return anon.ToString();
    }
}
