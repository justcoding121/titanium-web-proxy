using System;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
/// Internal switch for the HTTP/3 one-thread loop. Not public API.
/// </summary>
internal static class H3OneThreadGate
{
    /// <summary>
    /// The single place the default is later turned on. Leave false until the one-request and load
    /// measurements in the product plan pass. Nothing else decides the shipping default.
    /// </summary>
    internal const bool DefaultEnabled = false;

    internal const string EnableVariable = "TITANIUM_H3_ONE_THREAD_LOOP";

    // 0 = follow DefaultEnabled and the environment, 1 = on, -1 = off. Tests set this; production does not.
    private static int _testOverride;

    [ThreadStatic]
    internal static bool OnLoop;

    [ThreadStatic]
    internal static object? CurrentLoop;

    /// <summary>How many one-thread loops the listener started. Zero when the switch is off.</summary>
    internal static int LoopCount;

    /// <summary>True when this process should start the Linux one-thread loops.</summary>
    internal static bool IsEnabled
    {
        get
        {
            if (!OperatingSystem.IsLinux())
            {
                return false;
            }

            int forced = Volatile.Read(ref _testOverride);
            if (forced != 0)
            {
                return forced > 0;
            }

            return DefaultEnabled
                || string.Equals(Environment.GetEnvironmentVariable(EnableVariable), "1", StringComparison.Ordinal);
        }
    }

    /// <summary>Test seam. Turns the loop on for this process without editing a workflow.</summary>
    internal static void EnableForTest() => Volatile.Write(ref _testOverride, 1);

    /// <summary>Test seam. Restores the shipping default.</summary>
    internal static void ResetForTest() => Volatile.Write(ref _testOverride, 0);

    /// <summary>Test seam. Forces the next loop start to fail so the listener falls back.</summary>
    internal static bool FailStartForTest;

    /// <summary>Test seam. Makes epoll, eventfd, or the socket watch fail during start.</summary>
    internal static bool FailDescriptorsForTest;
}
