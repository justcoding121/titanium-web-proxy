using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// Pins the parts of the capture-pacing path that do not need a live Avalonia application. These are
/// the branches that decide whether a capture publishes inline or defers to the UI thread, and they
/// are the reason a heavy capture cannot starve the grid. They also guard the no-Application path:
/// reading Dispatcher.UIThread there used to create a dispatcher owned by the calling thread and
/// cache it process-wide, which broke any headless session created later in the same process.
/// </summary>
[TestClass]
public sealed class CapturePacingTests
{
    [TestMethod]
    public void NoApplication_IsNotPacing()
    {
        // CaptureUiGovernor.IsPacingActive keys off a desktop lifetime. With no Application there is
        // no UI turn to pace against, so nothing may defer and nothing may touch the dispatcher.
        Assert.IsNull(Avalonia.Application.Current, "this test must run before any headless app is started");
        Assert.IsFalse(CaptureUiGovernor.IsPacingActive);
        Assert.IsFalse(SessionSnapshotNotifier.ShouldDefer);
    }

    [TestMethod]
    public void IntervalIsClampedToTheConfiguredMinimum()
    {
        // A zero or negative interval would let a capture re-layout the grid on every packet.
        Assert.IsTrue(CaptureUiGovernor.IntervalMs >= CaptureUiGovernor.MinIntervalMs,
            $"IntervalMs={CaptureUiGovernor.IntervalMs} fell below MinIntervalMs={CaptureUiGovernor.MinIntervalMs}");
    }

    [TestMethod]
    public void InputQuietWindowIsBounded()
    {
        // NoteUserInput opens the deferral window; the governor must close it again on its own, so
        // the window has to be finite and no longer than the starve cap.
        Assert.IsTrue(CaptureUiGovernor.InputQuietMs > 0, "a zero quiet window would defeat input deferral");
        Assert.IsTrue(CaptureUiGovernor.InputQuietMs <= CaptureUiGovernor.MaxDeferralMs,
            "the quiet window must not outlast the starvation cap");

        CaptureUiGovernor.NoteUserInput();
        Assert.IsTrue(CaptureUiGovernor.ShouldDeferForInput(),
            "a flush immediately after input should be deferred");
    }

    [TestMethod]
    public void Enqueue_WithoutApplication_DrainsInlineAndDoesNotCreateAnApplication()
    {
        // Enqueue -> Schedule -> Post. With no Application, Post must take the inline branch instead
        // of reading Dispatcher.UIThread (which would create a dispatcher owned by this test thread
        // and cache it process-wide, breaking every later headless test in the process).
        Assert.IsNull(Avalonia.Application.Current, "this test must run before any headless app is started");

        SessionSnapshotNotifier.Enqueue(new SessionSnapshot { Method = "GET", Url = "http://example.test/enqueue" });

        Assert.IsNull(Avalonia.Application.Current, "enqueue must not create an Application");
    }

    [TestMethod]
    public void MeasureAfterFlush_WithoutApplication_DoesNotThrowOrLatchTheDispatcher()
    {
        // This calls the no-Application branch. If it touched Dispatcher.UIThread it would latch a
        // dispatcher onto this test thread and every later headless test in the process would fail
        // VerifyAccess - the macOS CI crash. Running it twice proves the call is idempotent.
        CaptureUiGovernor.MeasureAfterFlush(Environment.TickCount64);
        CaptureUiGovernor.MeasureAfterFlush(Environment.TickCount64);
    }

    [TestMethod]
    public void DeferredCapture_WithoutApplication_RaisesInline()
    {
        // With no Application there is no UI turn to post to, so the notifier must drain the queue
        // itself instead of latching a dispatcher onto this thread. This is the branch that replaced
        // `Dispatcher.UIThread.Post(Flush)` and it is what keeps the unit suite from poisoning a
        // later headless session in the same process.
        Assert.IsNull(Avalonia.Application.Current, "this test must run before any headless app is started");

        var snapshot = new SessionSnapshot { Method = "GET", Url = "http://example.test/inline" };
        var raised = new List<string>();
        snapshot.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);

        // StatusCode goes through SetField, so it is the property the deferral path queues.
        snapshot.StatusCode = 204;

        Assert.IsTrue(
            raised.Contains(nameof(SessionSnapshot.StatusCode)),
            $"expected an inline StatusCode notification, saw [{string.Join(",", raised)}]");
    }
}
