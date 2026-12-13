using System;
using System.Collections.Generic;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Reads and rewrites the WinINet <c>Connections\DefaultConnectionSettings</c> flag blob.
///     <para>
///         That value is a <c>REG_BINARY</c> whose layout is: a 4-byte signature/version, a 4-byte
///         counter, then a flags byte at offset 8, then the bypass list and other settings. Two flag
///         bits matter to a proxy:
///     </para>
///     <list type="bullet">
///         <item><description><c>0x01</c> - a manual proxy is configured.</description></item>
///         <item><description><c>0x08</c> - "Automatically detect settings" (WPAD) is enabled.</description></item>
///     </list>
///     <para>
///         While another product's proxy is active, a leftover WPAD bit makes WinINet run web-proxy
///         auto-discovery before consulting the manual proxy, which adds a DNS/HTTP round trip per
///         connection and can silently route traffic around this proxy. Snapshotting the bit and
///         clearing it while this proxy is the system proxy - then restoring exactly the original value
///         on disable - is the only way to be both predictable and non-destructive.
///     </para>
///     Pure: this type takes and returns byte arrays and never touches the registry.
/// </summary>
internal static class DefaultConnectionSettings
{
    /// <summary>Byte offset of the flags field.</summary>
    public const int FlagsOffset = 8;

    /// <summary>Flag bit: a manual proxy is configured.</summary>
    public const byte ManualProxyFlag = 0x01;

    /// <summary>Flag bit: "Automatically detect settings" (WPAD).</summary>
    public const byte AutoDetectFlag = 0x08;

    /// <summary>Flag bit: an auto-configuration script (PAC URL) is configured.</summary>
    public const byte AutoConfigFlag = 0x04;

    /// <summary>Minimum length of a well-formed blob.</summary>
    public const int MinimumLength = FlagsOffset + 1;

    /// <summary>
    ///     True when <paramref name="blob" /> is long enough to carry a flags byte.
    /// </summary>
    /// <param name="blob">The registry value.</param>
    /// <returns><see langword="true" /> when the blob is readable.</returns>
    public static bool IsWellFormed(byte[]? blob) => blob is { Length: >= MinimumLength };

    /// <summary>
    ///     Reads the flags byte, or zero when the blob is absent or too short.
    /// </summary>
    /// <param name="blob">The registry value.</param>
    /// <returns>The flags byte.</returns>
    public static byte GetFlags(byte[]? blob) => IsWellFormed(blob) ? blob![FlagsOffset] : (byte)0;

    /// <summary>
    ///     True when the WPAD auto-detect bit is set.
    /// </summary>
    /// <param name="blob">The registry value.</param>
    /// <returns><see langword="true" /> when "Automatically detect settings" is on.</returns>
    public static bool IsAutoDetectEnabled(byte[]? blob) => (GetFlags(blob) & AutoDetectFlag) != 0;

    /// <summary>
    ///     True when a manual proxy is configured.
    /// </summary>
    /// <param name="blob">The registry value.</param>
    /// <returns><see langword="true" /> when the manual-proxy bit is set.</returns>
    public static bool IsManualProxyEnabled(byte[]? blob) => (GetFlags(blob) & ManualProxyFlag) != 0;

    /// <summary>
    ///     True when an auto-configuration script is configured.
    /// </summary>
    /// <param name="blob">The registry value.</param>
    /// <returns><see langword="true" /> when the PAC bit is set.</returns>
    public static bool IsAutoConfigEnabled(byte[]? blob) => (GetFlags(blob) & AutoConfigFlag) != 0;

    /// <summary>
    ///     True when the configuration is WPAD-only: auto-detect is on and no manual proxy and no PAC
    ///     script is configured. Such a client follows whatever the network advertises, so a manual
    ///     proxy written underneath it would not be the effective route.
    /// </summary>
    /// <param name="blob">The registry value.</param>
    /// <returns><see langword="true" /> for a WPAD-only configuration.</returns>
    public static bool IsAutoDetectOnly(byte[]? blob) =>
        IsAutoDetectEnabled(blob) && !IsManualProxyEnabled(blob) && !IsAutoConfigEnabled(blob);

    /// <summary>
    ///     Returns a copy of <paramref name="blob" /> with the given flag bits applied, plus the
    ///     4-byte change counter WinINet expects to see advance so it notices the edit.
    /// </summary>
    /// <param name="blob">The original value; a null or short value yields a fresh template.</param>
    /// <param name="set">Flag bits to set.</param>
    /// <param name="clear">Flag bits to clear.</param>
    /// <returns>A new array; the input is never modified.</returns>
    public static byte[] WithFlags(byte[]? blob, byte set = 0, byte clear = 0)
    {
        var copy = IsWellFormed(blob) ? (byte[])blob!.Clone() : CreateTemplate();
        copy[FlagsOffset] = (byte)((copy[FlagsOffset] | set) & ~clear);
        IncrementCounter(copy);
        return copy;
    }

    /// <summary>
    ///     Returns a copy of <paramref name="blob" /> with the WPAD auto-detect bit cleared.
    /// </summary>
    /// <param name="blob">The original value.</param>
    /// <returns>A new array with the bit cleared.</returns>
    public static byte[] WithoutAutoDetect(byte[]? blob) => WithFlags(blob, clear: AutoDetectFlag);

    /// <summary>
    ///     Returns a copy of <paramref name="blob" /> with the WPAD auto-detect bit set.
    /// </summary>
    /// <param name="blob">The original value.</param>
    /// <returns>A new array with the bit set.</returns>
    public static byte[] WithAutoDetect(byte[]? blob) => WithFlags(blob, AutoDetectFlag);

    /// <summary>
    ///     Restores the flags of <paramref name="current" /> to <paramref name="original" />, leaving
    ///     every other byte of <paramref name="current" /> untouched so a concurrent change to the
    ///     bypass list is not reverted.
    /// </summary>
    /// <param name="current">The live value.</param>
    /// <param name="original">The snapshot taken before this proxy changed anything.</param>
    /// <returns>A new array with the original flags restored, or a copy of <paramref name="current" />.</returns>
    public static byte[] RestoreFlags(byte[]? current, byte[]? original)
    {
        if (!IsWellFormed(current)) return CreateTemplate();
        if (!IsWellFormed(original)) return (byte[])current!.Clone();

        var copy = (byte[])current!.Clone();
        copy[FlagsOffset] = original![FlagsOffset];
        IncrementCounter(copy);
        return copy;
    }

    /// <summary>A minimal, well-formed blob with no flags set.</summary>
    /// <returns>A new array.</returns>
    public static byte[] CreateTemplate()
    {
        var blob = new byte[MinimumLength];
        blob[0] = 0x46; // 'F'
        blob[1] = 0x00; // version 0x46
        blob[2] = 0x00;
        blob[3] = 0x00;
        return blob;
    }

    /// <summary>
    ///     The flags this proxy would leave in place, for logging.
    /// </summary>
    /// <param name="blob">The value about to be written.</param>
    /// <returns>The flag names that are set.</returns>
    public static IReadOnlyList<string> DescribeFlags(byte[]? blob)
    {
        var flags = GetFlags(blob);
        var result = new List<string>(3);
        if ((flags & ManualProxyFlag) != 0) result.Add("ManualProxy");
        if ((flags & AutoConfigFlag) != 0) result.Add("AutoConfigScript");
        if ((flags & AutoDetectFlag) != 0) result.Add("AutoDetect(WPAD)");
        return result;
    }

    private static void IncrementCounter(byte[] blob)
    {
        // Bytes 4-7 are a big-endian change counter. WinINet bumps it on every write; a reader that
        // caches the blob compares it, so leaving it unchanged can hide the new flags from a running
        // browser.
        if (blob.Length < 8) return;

        for (var i = 7; i >= 4; i--)
        {
            if (++blob[i] != 0) return;
        }
    }
}
