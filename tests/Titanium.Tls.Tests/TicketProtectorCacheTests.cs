using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
/// The cached AES-GCM cipher behind <see cref="MemoryTicketProtector"/>: one cipher per live key, built at construction
/// and on rotation rather than per ticket, still disposable on rotation and on <see cref="MemoryTicketProtector.Dispose"/>,
/// and correct from several threads at once.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class TicketProtectorCacheTests
{
    [TestCleanup]
    public void Restore() => ManagedAesGcm.ResetForTest();

    [TestMethod]
    public void EachKeyBuildsItsCipherOnceAndTicketsRoundTrip()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };

        // Two keys live, so two ciphers exist before the first ticket: one per key, not one per protect.
        Assert.AreEqual(2, tickets.CipherBuilds, "construction should build one cipher per live key");

        byte[] plain = [1, 2, 3, 4, 5];
        for (int i = 0; i < 8; i++)
        {
            byte[] ticket = tickets.Protect(plain);
            Assert.AreEqual(1 + 12 + plain.Length + 16, ticket.Length, "the ticket is one key id, a nonce, the text and the tag");
            Assert.IsTrue(tickets.TryUnprotect(ticket, new byte[plain.Length], out int written));
            Assert.AreEqual(plain.Length, written);
        }

        // Eight protects and eight unprotects on the same key must not have created a single extra cipher.
        Assert.AreEqual(2, tickets.CipherBuilds, "a ticket must reuse the key's cipher, not build one");
    }

    [TestMethod]
    public void RoundTripReturnsThePlaintextAndSurvivesEveryLength()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };

        // Zero, one, a short odd body, a block boundary and a multi-block body: AES-GCM's tail handling is where a
        // cached cipher could drift from the one-shot it replaced.
        foreach (int length in new[] { 0, 1, 7, 16, 17, 300 })
        {
            byte[] plain = Random(length);
            byte[] ticket = tickets.Protect(plain);
            var opened = new byte[length];
            Assert.IsTrue(tickets.TryUnprotect(ticket, opened, out int written), $"length {length} did not unprotect");
            Assert.AreEqual(length, written);
            CollectionAssert.AreEqual(plain, opened, $"length {length} did not round-trip");
        }
    }

    [TestMethod]
    public void TwoTicketsOfOnePlaintextDifferAndBothOpen()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        byte[] plain = Random(32);

        byte[] first = tickets.Protect(plain);
        byte[] second = tickets.Protect(plain);

        CollectionAssert.AreNotEqual(first, second, "a fresh nonce must make every ticket distinct");
        foreach (byte[] ticket in new[] { first, second })
        {
            var opened = new byte[plain.Length];
            Assert.IsTrue(tickets.TryUnprotect(ticket, opened, out _));
            CollectionAssert.AreEqual(plain, opened);
        }
    }

    [TestMethod]
    public void ConcurrentProtectAndUnprotectRoundTripOnEveryThread()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        const int Workers = 8;
        const int PerWorker = 200;
        var failures = new List<string>();
        var start = new ManualResetEventSlim(false);

        Task[] tasks = new Task[Workers];
        for (int worker = 0; worker < Workers; worker++)
        {
            int id = worker;
            tasks[worker] = Task.Factory.StartNew(
                () =>
                {
                    start.Wait();
                    var plain = new byte[] { (byte)id, (byte)id, (byte)id, (byte)id };
                    var opened = new byte[plain.Length];
                    for (int i = 0; i < PerWorker; i++)
                    {
                        byte[] ticket = tickets.Protect(plain);
                        if (!tickets.TryUnprotect(ticket, opened, out int written))
                        {
                            lock (failures) failures.Add($"worker {id} ticket {i} did not unprotect");
                            return;
                        }

                        if (written != plain.Length || opened[0] != id || opened[3] != id)
                        {
                            lock (failures) failures.Add($"worker {id} ticket {i} unopened wrong");
                            return;
                        }
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        start.Set();
        Assert.IsTrue(Task.WaitAll(tasks, TimeSpan.FromMinutes(2)), "the workers did not finish");
        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));

        // The whole run stayed on the two ciphers each key was built with.
        Assert.AreEqual(2, tickets.CipherBuilds, "a concurrent run must not rebuild a cipher");
    }

    [TestMethod]
    public void ConcurrentTicketsStayIntactWhileKeysRotateUnderneath()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        const int Workers = 4;
        const int PerWorker = 400;
        var failures = new List<string>();
        var start = new ManualResetEventSlim(false);
        int openedCount = 0;

        Task[] writers = new Task[Workers];
        for (int worker = 0; worker < Workers; worker++)
        {
            int id = worker;
            writers[worker] = Task.Factory.StartNew(
                () =>
                {
                    start.Wait();
                    var plain = new byte[] { (byte)id, 9, 9, 9 };
                    var opened = new byte[plain.Length];
                    for (int i = 0; i < PerWorker; i++)
                    {
                        byte[] ticket = tickets.Protect(plain);
                        // A rotation between the protect and the unprotect may retire this ticket's key, which is a
                        // legitimate refusal. What must never happen is an exception from a cipher another thread is
                        // retiring, or a "success" that returns the wrong plaintext.
                        try
                        {
                            if (tickets.TryUnprotect(ticket, opened, out int written))
                            {
                                if (written != plain.Length || opened[0] != id || opened[3] != 9)
                                {
                                    lock (failures) failures.Add($"worker {id} opened ticket {i} with wrong content");
                                    return;
                                }

                                Interlocked.Increment(ref openedCount);
                            }
                        }
                        catch (Exception ex)
                        {
                            lock (failures) failures.Add($"worker {id} ticket {i}: {ex.GetType().Name}: {ex.Message}");
                            return;
                        }
                    }
                },
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        start.Set();

        // At least one rotation always runs, so the writers are guaranteed to have a rotation land somewhere in their run;
        // more follow for as long as they are still working.
        int rotations = 0;
        do
        {
            tickets.ForceRotate();
            rotations++;
        }
        while (rotations < 200 && writers.Any(w => !w.IsCompleted));

        Assert.IsTrue(Task.WaitAll(writers, TimeSpan.FromMinutes(2)), "the writers did not finish");
        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
        Assert.IsTrue(rotations > 0, "no rotation ran alongside the writers");
        Assert.IsTrue(Volatile.Read(ref openedCount) > Workers, "almost every ticket was refused, so the rotation test proved nothing");
    }

    [TestMethod]
    public void ForceRotateKeepsThePreviousKeysTicketsAndRetiresTheOneBeforeIt()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 10 };
        byte[] fromFirstKey = tickets.Protect([1, 2, 3, 4]);
        int firstKeyId = fromFirstKey[0];

        tickets.ForceRotate();
        byte[] fromSecondKey = tickets.Protect([5, 6]);
        Assert.AreNotEqual(firstKeyId, fromSecondKey[0], "a rotation must move to the other key id");

        // The previous key is still live, so a ticket it made still opens.
        var opened = new byte[4];
        Assert.IsTrue(tickets.TryUnprotect(fromFirstKey, opened, out int written), "the previous key's ticket must still open");
        Assert.AreEqual(4, written);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, opened);

        // A second rotation retires the first key for good.
        tickets.ForceRotate();
        Assert.IsFalse(tickets.TryUnprotect(fromFirstKey, opened, out _), "a twice-replaced key must be gone");
        Assert.IsTrue(tickets.TryUnprotect(fromSecondKey, new byte[2], out written), "the surviving key must still open");
        Assert.AreEqual(2, written);
    }

    [TestMethod]
    public void ForceRotateRebuildsOnlyTheRotatedKeysCipherAndDisposesTheRetiredOne()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };

        // Construction built both ciphers and disposed none.
        Assert.AreEqual(2, tickets.CipherBuilds);
        Assert.AreEqual(0, tickets.CipherDisposals);

        byte[] first = tickets.Protect([7]);
        tickets.ForceRotate();

        // The slot the rotation moved into rebuilt its cipher, and only the stale cipher was disposed.
        Assert.AreEqual(3, tickets.CipherBuilds, "a rotation rebuilds exactly one cipher");
        Assert.AreEqual(1, tickets.CipherDisposals, "a rotation disposes exactly the retired cipher");

        // A rotation keeps the key it replaced, so a ticket from it still opens.
        Assert.IsTrue(tickets.TryUnprotect(first, new byte[1], out _), "the previous key must survive one rotation");

        // The next rotation walks back onto the key that ticket used, which is now gone for good.
        byte[] second = tickets.Protect([8]);
        tickets.ForceRotate();
        Assert.AreEqual(4, tickets.CipherBuilds);
        Assert.AreEqual(2, tickets.CipherDisposals);
        Assert.IsFalse(tickets.TryUnprotect(first, new byte[1], out _), "a twice-replaced key's cipher must be gone");
        Assert.IsTrue(tickets.TryUnprotect(second, new byte[1], out int written), "the surviving key must still open");
        Assert.AreEqual(1, written);
    }

    [TestMethod]
    public void TimedRotationUnderProtectRebuildsTheCipher()
    {
        var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        using (tickets)
        {
            byte[] before = tickets.Protect([1]);
            Assert.AreEqual(2, tickets.CipherBuilds);
            Assert.AreEqual(0, tickets.CipherDisposals);

            // Past the 24-hour mark the next protect rotates by itself, so the old key's ticket dies.
            tickets.UnixTimeSeconds = 1_000 + (24 * 60 * 60);
            byte[] after = tickets.Protect([2]);
            Assert.AreNotEqual(before[0], after[0], "the timed rotation must switch key ids");
            Assert.AreEqual(3, tickets.CipherBuilds, "the timed rotation rebuilds exactly one cipher");
            Assert.AreEqual(1, tickets.CipherDisposals, "the timed rotation disposes the retired cipher");

            // Inside the window the key stays put, so no further cipher is built.
            tickets.UnixTimeSeconds += 60;
            tickets.Protect([3]);
            Assert.AreEqual(3, tickets.CipherBuilds, "a protect inside the window must reuse the cipher");
        }
    }

    [TestMethod]
    public void ProtectAndUnprotectRejectATamperedOrTruncatedTicket()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        byte[] ticket = tickets.Protect([1, 2, 3, 4]);

        byte[] flipped = (byte[])ticket.Clone();
        flipped[^1] ^= 0xFF;
        Assert.IsFalse(tickets.TryUnprotect(flipped, new byte[4], out _), "a wrong tag must be refused");

        Assert.IsFalse(tickets.TryUnprotect(ticket.AsSpan(0, 1 + 12 + 16 - 1), new byte[4], out _),
            "a ticket shorter than the overhead must be refused");
        Assert.IsFalse(tickets.TryUnprotect(ticket, new byte[3], out _), "a short destination must be refused");
    }

    [TestMethod]
    public void UnknownKeyIdIsRefused()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        byte[] ticket = tickets.Protect([1, 2]);
        ticket[0] = 2;
        Assert.IsFalse(tickets.TryUnprotect(ticket, new byte[2], out _), "an id past the live keys must be refused");
    }

    [TestMethod]
    public void DisposeCleansUpBothCiphersAndRejectsLaterCalls()
    {
        var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        byte[] ticket = tickets.Protect([1, 2, 3]);
        Assert.AreEqual(0, tickets.CipherDisposals, "no live cipher is disposed before Dispose");

        tickets.Dispose();

        Assert.AreEqual(2, tickets.CipherDisposals, "Dispose must dispose both live ciphers");

        // A disposed protector refuses to make a ticket, and refuses to answer one, rather than touching a dead cipher.
        Assert.ThrowsExactly<ObjectDisposedException>(() => tickets.Protect([1]));
        Assert.IsFalse(tickets.TryUnprotect(ticket, new byte[3], out int written));
        Assert.AreEqual(0, written, "a refused unprotect writes nothing");
        Assert.ThrowsExactly<ObjectDisposedException>(() => tickets.ForceRotate());

        // Dispose is idempotent: a second call must not dispose anything twice.
        tickets.Dispose();
        Assert.AreEqual(2, tickets.CipherDisposals);
    }

    [TestMethod]
    public void DisposedUnprotectIsRefusedEvenWhenAnotherThreadIsReading()
    {
        var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        byte[] ticket = tickets.Protect([1, 2, 3, 4]);
        var failures = new List<string>();
        var start = new ManualResetEventSlim(false);

        Task worker = Task.Factory.StartNew(
            () =>
            {
                start.Wait();
                var opened = new byte[4];
                for (int i = 0; i < 2_000; i++)
                {
                    // Either the ticket still opens, or the protector is disposed and says no. A torn read of a
                    // disposed cipher would surface as an unexpected exception instead.
                    try
                    {
                        tickets.TryUnprotect(ticket, opened, out _);
                    }
                    catch (Exception ex)
                    {
                        lock (failures) failures.Add($"{ex.GetType().Name}: {ex.Message}");
                        return;
                    }
                }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        start.Set();
        Thread.SpinWait(2_000);
        tickets.Dispose();

        Assert.IsTrue(worker.Wait(TimeSpan.FromMinutes(2)), "the reader did not finish");
        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
        Assert.IsFalse(tickets.TryUnprotect(ticket, new byte[4], out _));
    }

    [TestMethod]
    public void ManagedCipherIsPreferredWhenThePolicyAllowsIt()
    {
        if (!ManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("This CPU does not have the AES and carry-less-multiply instructions.");
        }

        ManagedAesGcm.UseForTest(true);
        using (var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 })
        {
            Assert.IsTrue(tickets.CurrentCipherIsManaged, "the current key should prefer the managed cipher");
            Assert.IsTrue(tickets.PreviousCipherIsManaged, "the previous key should prefer the managed cipher");

            byte[] ticket = tickets.Protect([4, 5, 6]);
            var opened = new byte[3];
            Assert.IsTrue(tickets.TryUnprotect(ticket, opened, out _));
            CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, opened);

            // The managed cipher reports a bad tag as a refusal, not an exception, so the caller still sees a fallback.
            byte[] flipped = (byte[])ticket.Clone();
            flipped[^1] ^= 0xFF;
            Assert.IsFalse(tickets.TryUnprotect(flipped, new byte[3], out int refused), "a wrong tag must be refused");
            Assert.AreEqual(0, refused, "a refused managed decrypt writes nothing");

            tickets.ForceRotate();
            Assert.IsTrue(tickets.CurrentCipherIsManaged, "a rotation must rebuild with the managed cipher too");
            byte[] after = tickets.Protect([7]);
            Assert.IsTrue(tickets.TryUnprotect(after, new byte[1], out int written));
            Assert.AreEqual(1, written);
        }
    }

    [TestMethod]
    public void PlatformCipherTakesOverWhenTheManagedOneIsOff()
    {
        ManagedAesGcm.UseForTest(false);
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };

        Assert.IsFalse(tickets.CurrentCipherIsManaged, "the platform cipher should be cached instead");
        Assert.IsFalse(tickets.PreviousCipherIsManaged);

        byte[] plain = Random(70);
        byte[] ticket = tickets.Protect(plain);
        var opened = new byte[plain.Length];
        Assert.IsTrue(tickets.TryUnprotect(ticket, opened, out _));
        CollectionAssert.AreEqual(plain, opened);

        int builds = tickets.CipherBuilds;
        byte[] flipped = (byte[])ticket.Clone();
        flipped[^1] ^= 0xFF;
        Assert.IsFalse(tickets.TryUnprotect(flipped, new byte[plain.Length], out _),
            "the cached platform cipher must still report a bad tag as a refusal, not throw");
        Assert.AreEqual(builds, tickets.CipherBuilds, "a refused ticket must not rebuild a cipher");
    }

    [TestMethod]
    public void ATicketOpensOnlyUnderTheKeyItsIdNames()
    {
        ManagedAesGcm.UseForTest(false);
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };

        // Both keys are live after construction, and each has its own cached cipher over its own key. Re-pointing a
        // ticket at the other live key must fail the tag check, which is what proves the id selects a cipher rather than
        // a single shared one.
        byte[] ticket = tickets.Protect([1, 2, 3]);
        int ownKey = ticket[0];

        byte[] underOtherKey = (byte[])ticket.Clone();
        underOtherKey[0] = (byte)(1 - ownKey);
        Assert.IsFalse(tickets.TryUnprotect(underOtherKey, new byte[3], out _),
            "the other live key must not open this ticket");

        Assert.IsTrue(tickets.TryUnprotect(ticket, new byte[3], out _), "the ticket's own key must still open it");
    }

    [TestMethod]
    public void DefaultClockProtectsAndDoesNotRotateImmediately()
    {
        // No injected clock: Now() reads the wall clock, and the first ticket anchors the rotation window to it, so a
        // brand-new protector must not treat itself as 24 hours old.
        using var tickets = new MemoryTicketProtector();

        byte[] first = tickets.Protect([1, 2]);
        Assert.AreEqual(2, tickets.CipherBuilds, "the first ticket must not rotate");

        byte[] second = tickets.Protect([3, 4]);
        Assert.AreEqual(first[0], second[0], "both tickets must come from the same key");

        var opened = new byte[2];
        Assert.IsTrue(tickets.TryUnprotect(first, opened, out int written));
        Assert.AreEqual(2, written);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, opened);
    }

    private static byte[] Random(int count)
    {
        byte[] buffer = new byte[count];
        if (count > 0)
        {
            RandomNumberGenerator.Fill(buffer);
        }

        return buffer;
    }
}
