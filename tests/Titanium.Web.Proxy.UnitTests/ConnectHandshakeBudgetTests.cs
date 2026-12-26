using System;
using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Exceptions;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class ConnectHandshakeBudgetTests
{
    // Closing a socket waits for its pending read, and that read may be ended by a later callback of the same cancellation.
    // A close inside the Cancel call therefore never returns, and neither does the server stop that made the call.
    [TestMethod]
    [Timeout(30000)]
    public async Task CancellationReturnsBeforeTheTransportIsClosed()
    {
        using var client = new CancellationTokenSource();
        using var budget = new ConnectHandshakeBudget(client.Token, null);
        using var cancelReturned = new ManualResetEventSlim();
        var closedAfterCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ConnectHandshakeBudget.AwaitHandshakeAsync(handshake.Task, budget,
            () => closedAfterCancel.TrySetResult(cancelReturned.Wait(TimeSpan.FromSeconds(3))),
            "origin.test", 443, null, "no limit");

        client.Cancel();
        cancelReturned.Set();

        Assert.IsTrue(await closedAfterCancel.Task, "The transport was closed inside the Cancel call.");
        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
    }

    [TestMethod]
    [Timeout(30000)]
    public async Task ExpiryReturnsBeforeTheTransportIsClosed()
    {
        using var budget = new ConnectHandshakeBudget(CancellationToken.None, TimeSpan.FromMinutes(5));
        using var expiryReturned = new ManualResetEventSlim();
        var closedAfterExpiry = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ConnectHandshakeBudget.AwaitHandshakeAsync(handshake.Task, budget,
            () => closedAfterExpiry.TrySetResult(expiryReturned.Wait(TimeSpan.FromSeconds(3))),
            "origin.test", 443, TimeSpan.FromMinutes(5), "300s");

        budget.Expire();
        expiryReturned.Set();

        Assert.IsTrue(await closedAfterExpiry.Task, "The transport was closed inside the Cancel call.");
        await Assert.ThrowsAsync<ProxyTimeoutException>(() => wait);
    }

    [TestMethod]
    public void ResolveTimeout_NormalizesZeroNegativeAndLongValues()
    {
        using var proxy = new ProxyServer(false, false, false);
        using var session = MakeSession(proxy);

        proxy.ConnectTimeOutSeconds = 7;
        var server = ConnectHandshakeBudget.ResolveTimeout(proxy, null);
        Assert.AreEqual(TimeSpan.FromSeconds(7), server.Configured);
        Assert.AreEqual("7s", server.Display);

        proxy.ConnectTimeOutSeconds = 0;
        Assert.IsNull(ConnectHandshakeBudget.ResolveTimeout(proxy, null).Configured);
        proxy.ConnectTimeOutSeconds = -5;
        Assert.IsNull(ConnectHandshakeBudget.ResolveTimeout(proxy, null).Configured);
        proxy.ConnectTimeOutSeconds = 60 * 24 * 60 * 60;
        var longServer = ConnectHandshakeBudget.ResolveTimeout(proxy, null);
        Assert.AreEqual(TimeSpan.FromDays(60), longServer.Configured);
        Assert.AreEqual("5184000s", longServer.Display);

        session.ConnectTimeout = TimeSpan.Zero;
        Assert.IsNull(ConnectHandshakeBudget.ResolveTimeout(proxy, session).Configured);
        session.ConnectTimeout = TimeSpan.FromMilliseconds(-1);
        Assert.IsNull(ConnectHandshakeBudget.ResolveTimeout(proxy, session).Configured);
        session.ConnectTimeout = TimeSpan.FromSeconds(-5);
        Assert.IsNull(ConnectHandshakeBudget.ResolveTimeout(proxy, session).Configured);
        session.ConnectTimeout = TimeSpan.FromMilliseconds(250);
        var millis = ConnectHandshakeBudget.ResolveTimeout(proxy, session);
        Assert.AreEqual(TimeSpan.FromMilliseconds(250), millis.Configured);
        Assert.AreEqual("250ms", millis.Display);
        session.ConnectTimeout = TimeSpan.FromDays(60);
        var longSession = ConnectHandshakeBudget.ResolveTimeout(proxy, session);
        Assert.AreEqual(TimeSpan.FromDays(60), longSession.Configured);
        Assert.AreEqual("5184000s", longSession.Display);
    }

    [TestMethod]
    public void FormatTimeout_CoversDisabledAndFractionalValues()
    {
        Assert.AreEqual("no limit", ConnectHandshakeBudget.FormatTimeout(null));
        Assert.AreEqual("no limit", ConnectHandshakeBudget.FormatTimeout(TimeSpan.Zero));
        Assert.AreEqual("no limit", ConnectHandshakeBudget.FormatTimeout(TimeSpan.FromSeconds(-1)));
        Assert.AreEqual("250ms", ConnectHandshakeBudget.FormatTimeout(TimeSpan.FromMilliseconds(250)));
        Assert.AreEqual("1.5s", ConnectHandshakeBudget.FormatTimeout(TimeSpan.FromMilliseconds(1500)));
    }

    [TestMethod]
    public void ConnectHandshakeBudget_NonPositiveAndLongTimeouts_NeverExpireImmediately()
    {
        TimeSpan?[] timeouts =
        {
            null,
            TimeSpan.Zero,
            TimeSpan.FromMilliseconds(-1),
            TimeSpan.FromSeconds(-5),
            TimeSpan.FromDays(60)
        };

        foreach (var timeout in timeouts)
        {
            using var budget = new ConnectHandshakeBudget(CancellationToken.None, timeout);
            budget.BeginCallback();
            budget.EndCallback();
            Assert.IsFalse(budget.Expired, $"expired immediately for {timeout}");
            Assert.IsFalse(budget.Token.IsCancellationRequested, $"cancelled immediately for {timeout}");
        }
    }

    [TestMethod]
    public async Task AwaitHandshake_ClientCancellation_ClosesTransportAndThrowsOce()
    {
        using var clientCts = new CancellationTokenSource();
        using var budget = new ConnectHandshakeBudget(clientCts.Token, TimeSpan.FromSeconds(30));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handshake = Task.Run(async () =>
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, budget.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }
        });

        await started.Task;
        var closed = 0;
        var awaiting = ConnectHandshakeBudget.AwaitHandshakeAsync(handshake, budget,
            () => Interlocked.Increment(ref closed), "host", 443, TimeSpan.FromSeconds(30), "30s");

        clientCts.Cancel();
        var exception = await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => awaiting);
        Assert.AreEqual(1, closed, exception.ToString());
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(budget.Expired);
    }

    [TestMethod]
    public async Task AwaitHandshake_ClientCancellation_CloseFailureStillObservesHandshakeFailure()
    {
        using var clientCts = new CancellationTokenSource();
        using var budget = new ConnectHandshakeBudget(clientCts.Token, TimeSpan.FromSeconds(30));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handshake = Task.Run(async () =>
        {
            await gate.Task;
            throw new IOException("handshake failed after cancel");
        });

        var awaiting = ConnectHandshakeBudget.AwaitHandshakeAsync(handshake, budget,
            () => throw new InvalidOperationException("close failed"), "host", 443,
            TimeSpan.FromSeconds(30), "30s");
        clientCts.Cancel();
        await Assert.ThrowsExceptionAsync<TaskCanceledException>(() => awaiting);

        gate.SetResult();
        try
        {
            await handshake;
        }
        catch (IOException)
        {
        }

        await Task.Delay(50);
    }

    // Unique object name so UnobservedTaskException from other tests cannot satisfy or fail this assertion.
    private const string HandshakeFaultMarker = "twp-handshake-fault-observe";

    [TestMethod]
    [Timeout(10_000)]
    [DoNotParallelize]
    public void AwaitHandshake_ClientCancellation_ObservesHandshakeFaultedByClose()
    {
        var unobserved = 0;
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, e) =>
        {
            if (!ExceptionContainsMarker(e.Exception, HandshakeFaultMarker))
                return;
            Interlocked.Increment(ref unobserved);
            e.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            var probe = RunCanceledHandshakeFaultProbe();
            Assert.IsTrue(probe.Canceled, "AwaitHandshakeAsync must surface the client cancellation.");
            Assert.IsTrue(probe.Faulted, "closeTransport must fault the handshake task.");

            for (var i = 0; i < 40 && probe.HandshakeTask.IsAlive; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
            }

            Assert.IsFalse(probe.HandshakeTask.IsAlive,
                "The faulted handshake task must be collectible so its finalizer can raise UnobservedTaskException.");
            GC.WaitForPendingFinalizers();
            Assert.AreEqual(0, unobserved,
                "ConnectHandshakeBudget.Observe must observe the handshake fault before the task is finalized.");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    // Keep awaiting / handshakeTask off the test method so their completed state machines cannot root the
    // faulted task. A live root would skip the Task finalizer and make unobserved == 0 pass even if Observe
    // never ran.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static HandshakeFaultProbe RunCanceledHandshakeFaultProbe()
    {
        using var clientCts = new CancellationTokenSource();
        using var budget = new ConnectHandshakeBudget(clientCts.Token, TimeSpan.FromSeconds(30));
        var handshake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handshakeTask = handshake.Task;
        var awaiting = ConnectHandshakeBudget.AwaitHandshakeAsync(handshakeTask, budget,
            () => handshake.TrySetException(new ObjectDisposedException(HandshakeFaultMarker)),
            "host", 443, TimeSpan.FromSeconds(30), "30s");

        clientCts.Cancel();

        var canceled = false;
        try
        {
            awaiting.GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }

        return new HandshakeFaultProbe(new WeakReference(handshakeTask), canceled, handshakeTask.IsFaulted);
    }

    private static bool ExceptionContainsMarker(Exception exception, string marker)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current.Message.Contains(marker, StringComparison.Ordinal))
                return true;
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (!ReferenceEquals(inner, current.InnerException) &&
                        ExceptionContainsMarker(inner, marker))
                        return true;
                }
            }
        }

        return false;
    }

    private readonly record struct HandshakeFaultProbe(WeakReference HandshakeTask, bool Canceled, bool Faulted);

    [TestMethod]
    public async Task ConnectHandshakeBudget_ExpiresAndClosesTransport()
    {
        var timeout = TimeSpan.FromMilliseconds(50);
        using var budget = new ConnectHandshakeBudget(CancellationToken.None, timeout);
        var handshake = Task.Delay(Timeout.InfiniteTimeSpan, budget.Token);
        var closed = 0;

        var exception = await Assert.ThrowsExceptionAsync<Titanium.Web.Proxy.Exceptions.ProxyTimeoutException>(() =>
            ConnectHandshakeBudget.AwaitHandshakeAsync(handshake, budget,
                () => Interlocked.Increment(ref closed),
                "127.0.0.1", 443, timeout, "50ms"));

        Assert.AreEqual(1, closed);
        Assert.AreEqual(Titanium.Web.Proxy.Exceptions.ProxyTimeoutKind.Connect, exception.Kind);
        Assert.AreEqual(timeout, exception.ConfiguredTimeout);
    }

    [TestMethod]
    [Timeout(10_000)]
    public async Task AwaitHandshake_ExpiryAfterTaskSucceeded_ReturnsResultWithoutClosing()
    {
        using var budget = new ConnectHandshakeBudget(CancellationToken.None, null);
        budget.WaitOverride = static (_, _) => Task.FromCanceled(new CancellationToken(true));
        budget.Expire();
        var closed = 0;

        var result = await ConnectHandshakeBudget.AwaitHandshakeAsync(Task.FromResult(42), budget,
            () => Interlocked.Increment(ref closed), "host", 443, null, "no limit");

        Assert.AreEqual(42, result);
        Assert.AreEqual(0, closed, "a successful handshake must not close its transport");

        using var plainBudget = new ConnectHandshakeBudget(CancellationToken.None, null);
        plainBudget.WaitOverride = static (_, _) => Task.FromCanceled(new CancellationToken(true));
        plainBudget.Expire();
        var plainClosed = 0;

        await ConnectHandshakeBudget.AwaitHandshakeAsync(Task.CompletedTask, plainBudget,
            () => Interlocked.Increment(ref plainClosed), "host", 443, null, "no limit");

        Assert.AreEqual(0, plainClosed, "a successful handshake must not close its transport");
    }

    private static SessionEventArgs MakeSession(ProxyServer proxy)
    {
        var endPoint = new ExplicitProxyEndPoint(IPAddress.Loopback, 0, false);
        var connection = new QuicClientConnection(
            proxy, new IPEndPoint(IPAddress.Loopback, 4433), new IPEndPoint(IPAddress.Loopback, 12345));
        var cts = new CancellationTokenSource();
        var clientStream = new HttpClientStream(proxy, connection, Stream.Null, proxy.BufferPool, cts.Token);
        return new SessionEventArgs(proxy, endPoint, clientStream, null, cts);
    }
}
