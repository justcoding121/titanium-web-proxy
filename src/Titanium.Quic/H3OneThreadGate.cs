using System;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
/// Internal switch for the HTTP/3 one-thread loop. Not public API.
/// </summary>
internal static class H3OneThreadGate
{
    /// <summary>
    /// The shipping default on Linux. Set <c>TITANIUM_H3_ONE_THREAD_LOOP=0</c> to opt out.
    /// </summary>
    internal const bool DefaultEnabled = true;

    internal const string EnableVariable = "TITANIUM_H3_ONE_THREAD_LOOP";

    // 0 = follow DefaultEnabled and the environment, 1 = on, -1 = off. Tests set this; production does not.
    private static int _testOverride;

    // Cached parse of EnableVariable: -1 = not read yet, 0 = off, 1 = on. Initialized once; ResetForTest invalidates.
    private static int _cachedEnvironment = -1;

    [ThreadStatic]
    internal static bool OnLoop;

    [ThreadStatic]
    internal static object? CurrentLoop;

    /// <summary>The clock sample of the current one-thread turn, or default when the caller is off the loop.</summary>
    internal static DateTimeOffset TurnNow
    {
        get
        {
            if (OnLoop && CurrentLoop is ManagedQuicListener.OneThreadLoop loop)
            {
                return loop.TurnNow;
            }

            return default;
        }
    }

    /// <summary>How many one-thread loops the listener started. Zero when the switch is off.</summary>
    internal static int LoopCount { get; private set; }

    internal static void SetLoopCount(int count) => LoopCount = count;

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

            int cached = Volatile.Read(ref _cachedEnvironment);
            if (cached < 0)
            {
                cached = ParseEnvironment();
                Volatile.Write(ref _cachedEnvironment, cached);
            }

            return cached != 0;
        }
    }

    private static int ParseEnvironment()
    {
        string? setting = Environment.GetEnvironmentVariable(EnableVariable);
        if (string.Equals(setting, "0", StringComparison.Ordinal))
        {
            return 0;
        }

        return DefaultEnabled || string.Equals(setting, "1", StringComparison.Ordinal) ? 1 : 0;
    }

    /// <summary>Test seam. Turns the loop on for this process without editing a workflow.</summary>
    internal static void EnableForTest() => Volatile.Write(ref _testOverride, 1);

    /// <summary>Test seam. Turns the loop off for this process so legacy-path tests run the receive loops. Returns the previous override.</summary>
    internal static int DisableForTest() => Interlocked.Exchange(ref _testOverride, -1);

    /// <summary>Test seam. Restores a previously saved override value.</summary>
    internal static void RestoreForTest(int previous) => Volatile.Write(ref _testOverride, previous);

    /// <summary>Test seam. Restores the shipping default and invalidates the cached environment read.</summary>
    internal static void ResetForTest()
    {
        Volatile.Write(ref _testOverride, 0);
        Volatile.Write(ref _cachedEnvironment, -1);
    }

    /// <summary>Test seam. Forces the next loop start to fail so the listener falls back.</summary>
    internal static bool FailStartForTest { get; set; }

    /// <summary>Test seam. Makes epoll, eventfd, or the socket watch fail during start.</summary>
    internal static bool FailDescriptorsForTest { get; set; }
}
