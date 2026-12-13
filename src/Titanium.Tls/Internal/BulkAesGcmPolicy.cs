using System.Security.Cryptography;
using X86Base = System.Runtime.Intrinsics.X86.X86Base;

namespace Titanium.Tls;

/// <summary>
/// Decides whether a full-size record is sealed by the platform <see cref="AesGcm"/> instead of the managed
/// <see cref="ManagedAesGcm"/>. The two trade different things: the managed cipher writes the record's inner content type and
/// padding straight into the destination, so a record costs it no copy, while a platform call has a fixed entry cost but its
/// library implementation selects the 512-bit AES and carry-less-multiply instructions when the CPU has them.
/// </summary>
/// <remarks>
/// The dispatch is taken only where the wide instructions exist. On one Linux host, taskset to four cores, the managed cipher
/// costs 0.26 us against the platform's 0.67 us at a 1 KiB record, where the platform call's entry cost dominates, and 2.93 us
/// against 1.61 us at 16 KiB, where the wide instructions do. Measured end to end in the record shape the TLS path runs, and
/// including the copy the platform cipher needs, the two cross over at 4 KiB (0.93 us managed against 0.90 us platform), and by
/// 16 KiB the platform cipher is 1.7x ahead. <see cref="Threshold"/> is that crossing point. On a CPU without VAES and
/// VPCLMULQDQ the platform library has only the 128-bit forms the managed cipher already uses, plus its call overhead, so the
/// dispatch stays off and the managed cipher serves every size exactly as before.
/// </remarks>
internal static class BulkAesGcmPolicy
{
    /// <summary>
    /// Inner plaintext length, in bytes, at or above which the platform cipher takes the record. Below it the managed cipher's
    /// no-copy trailer form is the cheaper of the two.
    /// </summary>
    internal const int Threshold = 4096;

    // The CPU reading is taken once. A test may force either answer with UseForTest.
    private static bool? _eligible;

    private static bool? _forced;

    /// <summary>
    /// True when the platform <see cref="AesGcm"/> beats the managed cipher on a full-size record on this machine. The switch
    /// follows the CPU, not the platform: a wide record is worth a platform call only where the library can use VAES and
    /// VPCLMULQDQ, and without them the managed cipher is at least as fast at every size.
    /// </summary>
    internal static bool PlatformIsFaster => _forced ?? (_eligible ??= Detect());

    /// <summary>Test hook. Forces the dispatch on or off, or back to the real CPU decision with null. Protectors made afterwards follow it.</summary>
    internal static void UseForTest(bool? enabled)
    {
        _forced = enabled;
        _eligible = null;
    }

    /// <summary>Clears the cached decisions so a test that forced the dispatch leaves the default behind.</summary>
    internal static void ResetForTest()
    {
        _forced = null;
        _eligible = null;
    }

    /// <summary>
    /// True when this CPU has both 512-bit AES instructions the platform library selects for a wide record. CPUID leaf 7
    /// sub-leaf 0 carries both feature bits, and the leaf is only defined when the maximum basic leaf reaches 7, so
    /// <see cref="HasWideAes"/> checks the leaf before the bits.
    /// </summary>
    private static bool Detect() =>
        X86Base.IsSupported && HasWideAes(X86Base.CpuId(0, 0).Eax, X86Base.CpuId(7, 0).Ecx);

    /// <summary>
    /// The CPUID reading, on its own, so a test can ask it about a leaf number and a feature register without changing the
    /// machine. <paramref name="maxBasicLeaf"/> is what leaf 0 replies in EAX; <paramref name="leaf7Ecx"/> is leaf 7 sub-leaf
    /// 0's ECX, where bit 9 is VAES and bit 10 is VPCLMULQDQ.
    /// </summary>
    internal static bool HasWideAes(int maxBasicLeaf, int leaf7Ecx)
    {
        const int Vaes = 1 << 9;
        const int Vpclmulqdq = 1 << 10;
        return maxBasicLeaf >= 7 && (leaf7Ecx & (Vaes | Vpclmulqdq)) == (Vaes | Vpclmulqdq);
    }
}
