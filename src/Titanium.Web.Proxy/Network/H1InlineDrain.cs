using System;
using System.Threading;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     The four socket calls a graceful refusal needs, so one refusal implementation runs on both inline hosts.
///     <para>
///         Linux and Darwin differ in how a descriptor is accepted, how it is shut, and how the linger option is
///         expressed, but not in what an orderly refusal <em>is</em>: read what the client already sent, shut the write
///         side so it reads a FIN, then close. Keeping that decision in one place is what stops the two shards drifting
///         into one host that refuses with a FIN and another that resets.
///     </para>
/// </summary>
internal readonly struct H1InlineDrainAbi
{
    internal H1InlineDrainAbi(Func<int> accept, Func<int, int> receive, Action<int> shutdownWrite, Action<int> close,
        Func<int, int, bool> setLinger)
    {
        Accept = accept;
        Receive = receive;
        ShutdownWrite = shutdownWrite;
        Close = close;
        SetLinger = setLinger;
    }

    /// <summary>Accepts one queued client, or returns a negative value when the backlog is empty.</summary>
    internal Func<int> Accept { get; }

    /// <summary>Reads up to the given count into the sink, returning the byte count, zero on EOF, or a negative errno.</summary>
    internal Func<int, int> Receive { get; }

    /// <summary>Shuts the write side so the peer reads an empty response and a FIN.</summary>
    internal Action<int> ShutdownWrite { get; }

    internal Action<int> Close { get; }

    /// <summary>Sets <c>SO_LINGER</c>; only the refuse-and-exit path uses it.</summary>
    internal Func<int, int, bool> SetLinger { get; }
}

/// <summary>
///     Refuses the connections a kernel already queued on a listening socket that is being closed for a drain.
///     <para>
///         A socket closed with unread data still queued is <em>aborted</em> rather than finished, so the kernel answers
///         each queued client with a reset. The session path drains an accepted socket before closing it for exactly
///         that reason, and a shard that skips it turns "the server stopped accepting" into "the server reset me" —
///         which is the failure a client sees as a broken connection instead of an orderly refusal.
///     </para>
///     <para>
///         The quiet window matters as much as the drain itself. A client that connects while the listener is closing
///         can have its request still in flight when the first read returns <c>EAGAIN</c>; closing then would reset it
///         anyway. Waiting for one quiet interval with nothing left to read is what makes the refusal dependable for a
///         client whose bytes land a few hundred microseconds late.
///     </para>
/// </summary>
internal static class H1InlineDrain
{
    /// <summary>How long one refusal waits for a late-arriving request before it gives up on that client.</summary>
    internal static readonly TimeSpan QuietWindow = TimeSpan.FromMilliseconds(20);

    /// <summary>Sink size for the discarded request bytes. One stack-sized read per wake-up, reused across clients.</summary>
    internal const int SinkBytes = 512;

    /// <summary>
    ///     The refusal calls for whatever host this is running on, over one listening descriptor.
    ///     <para>
    ///         This is the only place the two hosts are chosen between for a refusal, so a test can drive the real
    ///         <c>accept</c>/<c>recv</c>/<c>shutdown</c>/<c>SO_LINGER</c> sequence for the host it runs on rather than a
    ///         hand-built approximation — which is how a Darwin run once asked <c>libc</c> for <c>accept4</c> and threw
    ///         <c>EntryPointNotFoundException</c>.
    ///     </para>
    /// </summary>
    internal static H1InlineDrainAbi PlatformAbi(int listener) =>
        OperatingSystem.IsMacOS()
            ? MacH1InlineReactor.Shard.CreateDrainAbi(listener)
            : H1InlineReactor.Shard.CreateDrainAbi(listener);

    /// <summary>The longest a single drain spends refusing an already-queued backlog, across all its clients.</summary>
    internal static readonly TimeSpan TotalBudget = TimeSpan.FromMilliseconds(250);

    /// <summary>
    ///     Accepts and refuses everything already queued on <c>listener</c>. Best effort: a failure here only costs the
    ///     one client that was about to be refused anyway, and it must never propagate into a shard thread.
    /// </summary>
    /// <param name="abi">The platform's accept/receive/shutdown/close/linger calls.</param>
    /// <param name="quietWindow">How long one refusal waits for a late-arriving request before it gives up on that client.</param>
    internal static void RefuseBacklog(in H1InlineDrainAbi abi, TimeSpan quietWindow)
    {
        var window = Math.Max((long)quietWindow.TotalMilliseconds, 0);

        // Bounded so a client that keeps streaming cannot hold the drain open indefinitely: a listener close has to
        // finish, and the server's own drain deadline is the budget that must not be spent here.
        var budget = Math.Max((long)TotalBudget.TotalMilliseconds, window);
        var overallDeadline = Environment.TickCount64 + budget;
        while (true)
        {
            var client = abi.Accept();
            if (client < 0)
            {
                return;
            }

            // Each client gets its own quiet window. Sharing one deadline across the backlog meant every client after the
            // first was refused with its window already spent — its request went unread and the close aborted it, which
            // the client observes as a reset rather than the orderly FIN the drain promises.
            DiscardOne(in abi, client, window);

            if (Environment.TickCount64 >= overallDeadline)
            {
                // The remaining clients keep whatever the kernel does with an unread backlog on close. Refusing them
                // without a window would be worse than leaving them, because it would reset them.
                return;
            }
        }
    }

    /// <summary>
    ///     Reads one refused client's bytes until it goes quiet, shuts the write side, and closes. A client whose request
    ///     arrives after the drain flip therefore sees an empty response and a FIN rather than a reset.
    /// </summary>
    private static void DiscardOne(in H1InlineDrainAbi abi, int client, long window)
    {
        try
        {
            // Reading first is what keeps the close from aborting: an unread receive queue is the condition the kernel
            // treats as "reset this peer".
            DrainUntilQuiet(in abi, client, window);

            // A linger of one second makes the close below wait for the FIN to leave rather than discarding it, which is
            // the difference between "refused" and "reset" for a client whose read is racing the close.
            abi.SetLinger(client, 1);

            // Then the FIN, so the peer's read completes with zero bytes instead of an error.
            abi.ShutdownWrite(client);
        }
        catch (Exception ex) when (ex is System.IO.IOException or ObjectDisposedException)
        {
            // The descriptor is already gone. Closing it below is still the right end state.
        }
        finally
        {
            abi.Close(client);
        }
    }

    /// <summary>
    ///     Reads until one full quiet window passes with nothing new arriving, or the descriptor reaches EOF. A
    ///     non-blocking descriptor reports <c>EAGAIN</c> for "nothing yet", which is the signal to wait rather than to
    ///     close.
    /// </summary>
    private static void DrainUntilQuiet(in H1InlineDrainAbi abi, int client, long window)
    {
        // Measured from the last byte that arrived, not from the start of the drain: a client that is still sending has
        // not gone quiet, and a client that has sent everything goes quiet immediately rather than burning the window.
        var lastProgress = Environment.TickCount64;
        while (Environment.TickCount64 - lastProgress < window)
        {
            var read = abi.Receive(client);
            if (read > 0)
            {
                lastProgress = Environment.TickCount64;
                continue;
            }

            if (read == 0)
            {
                // A clean EOF from the peer: there is nothing left that a reset could lose.
                return;
            }

            // Nothing readable yet. Yield so a request still in flight can land, then look again.
            Thread.Sleep(1);
        }
    }
}
