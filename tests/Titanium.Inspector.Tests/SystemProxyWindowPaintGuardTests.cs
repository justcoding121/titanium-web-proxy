using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;
using Titanium.Inspector.ViewModels;

namespace Titanium.Inspector.Tests;

/// <summary>
///     The system proxy defaults to ON for a clean install on every OS, including a remote desktop.
///     That is only safe while the window can be seen, so the proxy is enabled and then rolled back
///     if no frame is ever presented. Before this, a remote-session check skipped the takeover
///     outright, which contradicted the documented default.
/// </summary>
[TestClass]
[DoNotParallelize] // mutates process-wide statics (HomeForTests / env vars)
public sealed class SystemProxyWindowPaintGuardTests
{
    private string _settingsPath = "";

    [TestInitialize]
    public void Setup() =>
        _settingsPath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "twp-paint-" + Guid.NewGuid().ToString("N") + ".json");

    [TestCleanup]
    public void Cleanup()
    {
        try { System.IO.File.Delete(_settingsPath); } catch { /* best-effort */ }
    }

    private (MainWindowViewModel Vm, InterceptionService Interception, RecordingSystemProxyController Recorder)
        Create(bool autoSystemProxy)
    {
        var settings = new SettingsService(_settingsPath);
        settings.Current.AutoStartCapture = false;
        settings.Current.AutoSystemProxyOnStart = autoSystemProxy;
        settings.Save();

        var recorder = new RecordingSystemProxyController();
        var interception = new InterceptionService(recorder) { UseInMemoryTrustState = true };
        var registry = new SessionRegistry();
        var vm = new MainWindowViewModel(
            new SessionStreamBuffer(registry),
            registry,
            new UpdateService(settings),
            settings,
            interception);
        vm.BindPort = 0;
        return (vm, interception, recorder);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition())
                return;
            await Task.Delay(20);
        }

        Assert.IsTrue(condition(), "Condition not met within timeout");
    }

    [TestMethod]
    public async Task ProxyStaysEnabled_WhenTheWindowPresentsAFrame()
    {
        var (vm, interception, recorder) = Create(autoSystemProxy: true);
        using (interception)
        {
            // Report a presented frame, as the compositor would.
            vm.WaitForFirstFrameForTests = _ => Task.FromResult(true);

            vm.StartCaptureCommand.Execute(null);

            await WaitUntil(() => interception.IsRunning && vm.SystemProxy);
            await vm.VerifyWindowPaintedAfterProxyEnableAsync();

            Assert.IsTrue(vm.SystemProxy, "a painted window must keep the documented default");
            Assert.AreEqual(1, recorder.SetCount, "the proxy must be enabled exactly once");
        }
    }

    [TestMethod]
    public async Task ProxyIsRolledBack_WhenNoFrameIsEverPresented()
    {
        var (vm, interception, recorder) = Create(autoSystemProxy: true);
        using (interception)
        {
            // No frame ever arrives: the compositor never presents the window. The enable path
            // fires the check itself, so this returns false shortly after the proxy goes on.
            vm.WaitForFirstFrameForTests = _ => Task.FromResult(false);

            vm.StartCaptureCommand.Execute(null);

            // The observable outcome: capture runs, but the proxy did not stay on. The enable path
            // fires the check itself, so wait for the rollback it performs.
            await WaitUntil(() => interception.IsRunning && recorder.RestoreCount >= 1);

            Assert.IsFalse(
                vm.SystemProxy,
                "an invisible Inspector must not hold a machine-wide proxy the user cannot undo");
            Assert.IsTrue(interception.IsRunning, "capture itself keeps running");
        }
    }

    [TestMethod]
    public async Task ProxyIsRolledBack_WhenTheCheckRunsDirectly()
    {
        var (vm, interception, recorder) = Create(autoSystemProxy: true);
        using (interception)
        {
            // Prove the check in isolation, without racing the enable path's own invocation.
            vm.WaitForFirstFrameForTests = _ => Task.FromResult(true);
            vm.StartCaptureCommand.Execute(null);
            await WaitUntil(() => interception.IsRunning && vm.SystemProxy);

            vm.WaitForFirstFrameForTests = _ => Task.FromResult(false);
            await vm.VerifyWindowPaintedAfterProxyEnableAsync();

            Assert.IsFalse(vm.SystemProxy, "no presented frame means the proxy is rolled back");
            // The status is written synchronously right after the flag flips. RestoreCount comes
            // from ApplySystemProxyAsync, which is dispatched off the caller and never runs in a
            // headless test host, so the flag and the explanation are what can be asserted here.
            await WaitUntil(() => vm.StatusText.Contains("could not be drawn", StringComparison.Ordinal));
        }
    }

    [TestMethod]
    public async Task AutoSystemProxyOff_DoesNothing()
    {
        var (vm, interception, recorder) = Create(autoSystemProxy: false);
        using (interception)
        {
            vm.WaitForFirstFrameForTests = _ => Task.FromResult(false);

            vm.StartCaptureCommand.Execute(null);
            await WaitUntil(() => interception.IsRunning);

            await vm.VerifyWindowPaintedAfterProxyEnableAsync();

            Assert.IsFalse(vm.SystemProxy);
            Assert.AreEqual(0, recorder.SetCount);
        }
    }

    [TestMethod]
    public async Task PaintCheckFailure_LeavesTheProxyAlone()
    {
        var (vm, interception, recorder) = Create(autoSystemProxy: true);
        using (interception)
        {
            vm.WaitForFirstFrameForTests = _ => throw new InvalidOperationException("probe exploded");

            vm.StartCaptureCommand.Execute(null);
            await WaitUntil(() => interception.IsRunning && vm.SystemProxy);

            // Must not throw, and must not undo the proxy on an unrelated failure.
            await vm.VerifyWindowPaintedAfterProxyEnableAsync();

            Assert.IsTrue(vm.SystemProxy, "a probe failure keeps the documented default");
        }
    }

    [TestMethod]
    public async Task StartReachesReady_WhenNothingInjectsTheFrameSeam()
    {
        // The tests above replace WaitForFirstFrameForTests, which skips the branch that runs in
        // production. With the seam left alone and no Avalonia Application, the start path must take
        // the no-Application arm and finish without faulting. This is also the arm that must never
        // touch Dispatcher.UIThread: a first read there creates a dispatcher owned by this thread and
        // breaks any headless session started later.
        //
        // Deliberately does not assert the final StatusText. In a headless host nothing drains the
        // dispatcher, so the start path can legitimately end without replacing the "Starting proxy"
        // line; asserting Ready here made this test depend on a pump that does not exist.
        var (vm, interception, recorder) = Create(autoSystemProxy: true);
        using (interception)
        {
            var appBefore = Avalonia.Application.Current;
            vm.WaitForFirstFrameForTests = null;

            vm.StartCaptureCommand.Execute(null);

            await WaitUntil(() => interception.IsRunning);
            Assert.IsFalse(
                vm.StatusText.Contains("could not be drawn", StringComparison.Ordinal),
                "with no window to paint the proxy must not be rolled back");
            Assert.IsTrue(vm.SystemProxy, "the documented default keeps the proxy on");
            Assert.IsTrue(vm.Capturing, "capture is reported as running");
            // The latch this guards against is creating an Application where there was none. A leaked
            // headless app from an earlier test is not this test's doing, so compare with the state
            // it started in rather than assuming the process has no Application at all.
            Assert.AreEqual(
                appBefore,
                Avalonia.Application.Current,
                "starting capture must not create or replace an Application");
        }
    }

    [TestMethod]
    public async Task StartDoesNotArmThePaintRollback_WhenSystemProxyWasNeverEnabled()
    {
        // AutoSystemProxy off means nothing was enabled, so the one-shot rollback must not be armed.
        // The seam returns false to prove it is never consulted on this path.
        var (vm, interception, recorder) = Create(autoSystemProxy: false);
        using (interception)
        {
            var seamCalled = false;
            vm.WaitForFirstFrameForTests = _ =>
            {
                seamCalled = true;
                return Task.FromResult(false);
            };

            vm.StartCaptureCommand.Execute(null);

            await WaitUntil(() => interception.IsRunning && !vm.IsStatusBusy);
            await Task.Delay(100);

            Assert.IsFalse(vm.SystemProxy, "the proxy was never enabled");
            Assert.IsFalse(seamCalled, "no frame check should be armed when the proxy was not enabled");
            Assert.AreEqual(0, recorder.SetCount, "the proxy controller must not be touched");
        }
    }
}
