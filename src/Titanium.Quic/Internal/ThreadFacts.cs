using System;
using System.Threading;

namespace Titanium.Quic;

/// <summary>
///     Per-thread facts that never change for the life of a managed thread, cached in a thread-static slot so the hot
///     path does not pay a QCall for <see cref="Thread.CurrentThread" /> or <see cref="Environment.CurrentManagedThreadId" />
///     on every packet or flush.
/// </summary>
internal static class ThreadFacts
{
    [ThreadStatic]
    private static bool? t_isThreadPoolThread;

    [ThreadStatic]
    private static int t_managedThreadId;

    /// <summary>True when the calling thread is a thread-pool thread. Constant for the thread's lifetime.</summary>
    internal static bool IsThreadPoolThread => t_isThreadPoolThread ??= Thread.CurrentThread.IsThreadPoolThread;

    /// <summary>The calling thread's managed id. Constant for the thread's lifetime and always positive.</summary>
    internal static int ManagedThreadId
    {
        get
        {
            int id = t_managedThreadId;
            if (id == 0)
            {
                id = Environment.CurrentManagedThreadId;
                t_managedThreadId = id;
            }

            return id;
        }
    }
}
