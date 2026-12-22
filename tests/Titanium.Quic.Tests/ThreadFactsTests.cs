using System;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class ThreadFactsTests
{
    [TestMethod]
    public void TheCachedThreadFactsMatchTheLiveValuesOnTheCallingThread()
    {
        Assert.AreEqual(Thread.CurrentThread.IsThreadPoolThread, ThreadFacts.IsThreadPoolThread);
        Assert.AreEqual(Environment.CurrentManagedThreadId, ThreadFacts.ManagedThreadId);

        // A second read comes from the thread-static cache and still matches the live value.
        Assert.AreEqual(Thread.CurrentThread.IsThreadPoolThread, ThreadFacts.IsThreadPoolThread);
        Assert.AreEqual(Environment.CurrentManagedThreadId, ThreadFacts.ManagedThreadId);
    }

    [TestMethod]
    public void TheCachedThreadFactsArePerThread()
    {
        int mainId = ThreadFacts.ManagedThreadId;
        bool mainPool = ThreadFacts.IsThreadPoolThread;
        int otherId = 0;
        bool otherPool = mainPool;
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try
            {
                otherId = ThreadFacts.ManagedThreadId;
                otherPool = ThreadFacts.IsThreadPoolThread;
                Assert.AreEqual(Environment.CurrentManagedThreadId, otherId);
                Assert.AreEqual(Thread.CurrentThread.IsThreadPoolThread, otherPool);
                Assert.AreNotEqual(mainId, otherId, "a new thread has its own managed id");
                Assert.IsFalse(otherPool, "a dedicated thread is not a thread-pool thread");
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.Start();
        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.IsNull(failure, failure?.ToString());

        // The main thread's cached values are unchanged by the other thread's reads.
        Assert.AreEqual(mainId, ThreadFacts.ManagedThreadId);
        Assert.AreEqual(mainPool, ThreadFacts.IsThreadPoolThread);
    }

    [TestMethod]
    public void AThreadPoolThreadReportsItselfAsPooled()
    {
        bool? pooled = null;
        int? id = null;
        using var done = new ManualResetEventSlim();
        ThreadPool.QueueUserWorkItem(_ =>
        {
            pooled = ThreadFacts.IsThreadPoolThread;
            id = ThreadFacts.ManagedThreadId;
            done.Set();
        });
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(10)));
        Assert.AreEqual(true, pooled);
        Assert.IsTrue(id > 0);
    }
}
