#pragma warning disable TWP001
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Tls.Tests;

/// <summary>
///     The cost fixes behind the Windows <c>h1tls-h1c-nc-tiny</c> and <c>h1tls-h1c-nc-resume</c> gaps: a saturated signer
///     pool waits for a slot instead of importing a fresh CNG key, a per-slot ticket lock lets a protect and an unprotect
///     run at once, a resumed handshake re-issues a ticket so a single-use client keeps resuming, and a binder hash
///     never leaves the stack.
/// </summary>
[TestClass]
public sealed class HandshakeCostTests
{
    private const int TicketLifetime = 6 * 60 * 60;

    [TestMethod]
    public void OneLeafLeaseAnswersEverySignerFactInASingleTableProbe()
    {
        // Bug class: a handshake probed the conditional weak table once for the curve scheme, once for the ECDSA signer
        // and again for the RSA fallback. One lease now carries all of it, and the facts it reports must be the same ones
        // the individual accessors report.
        using var leaf = EcdsaCertificate();

        CertificateKeys.CertificateKeySet keys = CertificateKeys.Lease(leaf);

        Assert.IsTrue(keys.Ecdsa.HasKey);
        Assert.AreEqual((ushort)0x0403, keys.Ecdsa.Scheme);
        Assert.IsFalse(keys.Rsa.HasKey, "an ECDSA leaf has no RSA signer to offer");
        Assert.AreEqual(32, keys.LeafHash.Length);
        Assert.IsTrue(keys.LeafHash.AsSpan().SequenceEqual(CertificateKeys.LeafHash(leaf)),
            "the lease digest must be the one the ticket binder compares against");
        Assert.AreEqual(CertificateKeys.EcdsaScheme(leaf), keys.Ecdsa.Scheme);
        Assert.AreEqual(CertificateKeys.HasEcdsa(leaf), keys.Ecdsa.HasKey);

        Assert.IsTrue(ReferenceEquals(keys, CertificateKeys.Lease(leaf)),
            "a second lease of the same certificate must return the cached set, not build a new one");
    }

    [TestMethod]
    public void OneLeafLeaseIsIndependentPerCertificate()
    {
        using var first = EcdsaCertificate("first.example");
        using var second = EcdsaCertificate("second.example");

        CertificateKeys.CertificateKeySet a = CertificateKeys.Lease(first);
        CertificateKeys.CertificateKeySet b = CertificateKeys.Lease(second);

        Assert.IsFalse(ReferenceEquals(a, b));
        Assert.IsFalse(a.LeafHash.AsSpan().SequenceEqual(b.LeafHash), "each leaf has its own digest");
    }

    [TestMethod]
    public void AnRsaLeafLeaseReportsTheRsaSignerAndNoEcdsaSigner()
    {
        using var leaf = RsaCertificate();
        CertificateKeys.CertificateKeySet keys = CertificateKeys.Lease(leaf);

        Assert.IsFalse(keys.Ecdsa.HasKey);
        Assert.IsTrue(keys.Rsa.HasKey);
        Assert.IsTrue(CertificateKeys.HasUsableRsaKey(leaf, TlsAlgorithmPolicy.Default));
    }

    [TestMethod]
    public void ALearnedLeaseSignsUnderItsOwnScheme()
    {
        using var leaf = EcdsaCertificate();
        CertificateKeys.CertificateKeySet keys = CertificateKeys.Lease(leaf);
        ECDsa signer = keys.Ecdsa.Lease()!;
        try
        {
            byte[] content = [1, 2, 3];
            byte[] signature = signer.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            using ECDsa verify = leaf.GetECDsaPublicKey()!;
            Assert.IsTrue(verify.VerifyData(content, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        }
        finally
        {
            keys.Ecdsa.Return(signer);
        }

        // The lease hands the same slot out again, so a handshake never pays a second import.
        ECDsa again = keys.Ecdsa.Lease()!;
        Assert.IsTrue(ReferenceEquals(signer, again) || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(),
            "a pooled lease reuses its slot and a shared handle is the same object either way");
        keys.Ecdsa.Return(again);
    }

    [TestMethod]
    public void TheBinderHashMatchesARunningHashOfTheSameBytes()
    {
        // Bug class: HashWith rented a full transcript buffer, copied, hashed, then zeroed the whole rental. The joined
        // bytes are public handshake messages, so the join is now a stack copy with no clear, and a transcript that fits
        // never reaches the shared pool. The digest must be byte-identical either way.
        foreach (int prefix in new[] { 0, 1, 137, 4096, TranscriptStore.StackJoinBytes - 1, TranscriptStore.StackJoinBytes })
        {
            foreach (int extra in new[] { 0, 1, 64, 512 })
            {
                using var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
                byte[] head = Random(prefix);
                byte[] tail = Random(extra);
                if (prefix > 0)
                {
                    transcript.Append(head);
                }

                byte[] actual = new byte[32];
                transcript.HashWith(tail, actual);

                var joined = new byte[prefix + extra];
                head.CopyTo(joined, 0);
                tail.CopyTo(joined, prefix);
                Assert.IsTrue(actual.AsSpan().SequenceEqual(SHA256.HashData(joined)),
                    $"prefix {prefix} + extra {extra} did not hash to the joined digest");
            }
        }
    }

    [TestMethod]
    public void ATranscriptLargerThanTheStackJoinStillHashesCorrectly()
    {
        using var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        byte[] head = Random(TranscriptStore.StackJoinBytes + 1024);
        transcript.Append(head);
        byte[] tail = Random(2048);

        byte[] actual = new byte[32];
        transcript.HashWith(tail, actual);

        var joined = new byte[head.Length + tail.Length];
        head.CopyTo(joined, 0);
        tail.CopyTo(joined, head.Length);
        Assert.IsTrue(actual.AsSpan().SequenceEqual(SHA256.HashData(joined)),
            "a pool-rented join must hash the same bytes as the stack path");
    }

    [TestMethod]
    public void ATranscriptJoinedExactlyAtTheStackBoundaryIsNotOffByOne()
    {
        using var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        byte[] head = Random(TranscriptStore.StackJoinBytes - 1);
        transcript.Append(head);

        byte[] actual = new byte[32];
        transcript.HashWith([0xAB], actual);

        var joined = new byte[TranscriptStore.StackJoinBytes];
        head.CopyTo(joined, 0);
        joined[^1] = 0xAB;
        Assert.IsTrue(actual.AsSpan().SequenceEqual(SHA256.HashData(joined)));
    }

    [TestMethod]
    public void ATranscriptThatWouldOverflowIsStillRefused()
    {
        using var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        byte[] digest = new byte[32];
        Assert.ThrowsExactly<InvalidOperationException>(
            () => transcript.HashWith(new byte[TranscriptStore.MaxTranscriptBytes + 1], digest));
        Assert.ThrowsExactly<ArgumentException>(() => transcript.HashWith([1], new byte[8]));
    }

    [TestMethod]
    public void ASha384TranscriptHashesWithSha384()
    {
        using var transcript = new TranscriptStore(HashAlgorithmName.SHA384);
        byte[] head = Random(300);
        transcript.Append(head);

        byte[] actual = new byte[48];
        transcript.HashWith([9, 9], actual);

        var joined = new byte[head.Length + 2];
        head.CopyTo(joined, 0);
        joined[^2] = 9;
        joined[^1] = 9;
        Assert.IsTrue(actual.AsSpan().SequenceEqual(SHA384.HashData(joined)),
            "the stack join must hash under the transcript's own hash, not SHA-256");
    }

    [TestMethod]
    public void ADisposedTranscriptRefusesAJoin()
    {
        var transcript = new TranscriptStore(HashAlgorithmName.SHA256);
        transcript.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => transcript.HashWith([1], new byte[32]));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AnUnprotectOnOneKeyIsNotBlockedByAProtectOnTheOther()
    {
        // Bug class: one protector-wide lock serialized every ticket on every worker, so a resumed handshake's unprotect
        // queued behind a full handshake's protect even though the two touch different keys and different ciphers. Each
        // slot now owns its lock. This proves the independence decisively rather than by racing: a protect is parked
        // inside its slot, and an unprotect on the other key must finish while it is still parked. Under a single lock it
        // could not finish at all.
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        byte[] previous = tickets.Protect([1, 2, 3]);
        tickets.ForceRotate();
        byte[] current = tickets.Protect([4, 5, 6]);
        Assert.AreNotEqual(previous[0], current[0], "the two tickets must name different keys, or the test proves nothing");

        using var insideProtect = new ManualResetEventSlim(false);
        using var releaseProtect = new ManualResetEventSlim(false);
        int parked = 0;
        tickets.SlotHookForTest = entering =>
        {
            // Only the first caller into a slot parks; the unprotect on the other key must pass straight through.
            if (!entering || Interlocked.Increment(ref parked) != 1)
            {
                return;
            }

            insideProtect.Set();
            // The protect holds its slot until the test has finished the unprotect on the other key.
            releaseProtect.Wait(TimeSpan.FromSeconds(30));
        };

        Task protectTask = Task.Factory.StartNew(() => tickets.Protect([7, 8, 9]), TaskCreationOptions.LongRunning);
        try
        {
            Assert.IsTrue(insideProtect.Wait(TimeSpan.FromSeconds(10)), "the protect did not enter its slot");

            byte[] opened = new byte[3];
            Task<bool> unprotect = Task.Factory.StartNew(
                () => tickets.TryUnprotect(previous, opened, out _),
                TaskCreationOptions.LongRunning);

            Assert.IsTrue(unprotect.Wait(TimeSpan.FromSeconds(5)),
                "an unprotect on the other key must not wait for the protect's slot");
            Assert.IsTrue(unprotect.Result);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, opened);
        }
        finally
        {
            releaseProtect.Set();
            tickets.SlotHookForTest = null;
        }

        Assert.IsTrue(protectTask.Wait(TimeSpan.FromSeconds(30)), "the parked protect did not finish");

        // Both tickets still open, and the ciphers are the ones construction and the rotation built.
        Assert.IsTrue(tickets.TryUnprotect(previous, new byte[3], out int previousWritten));
        Assert.AreEqual(3, previousWritten);
        Assert.IsTrue(tickets.TryUnprotect(current, new byte[3], out _));
        Assert.AreEqual(3, tickets.CipherBuilds, "no protect or unprotect may rebuild a cipher");
    }

    [TestMethod]
    public void TwoProtectsOnTheSameKeyStillSerialize()
    {
        // The per-slot lock is what keeps one AesGcm from being entered by two threads, which it does not support.
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        int inside = 0;
        int overlapped = 0;
        tickets.SlotHookForTest = entering =>
        {
            if (entering)
            {
                if (Interlocked.Increment(ref inside) > 1)
                {
                    Interlocked.Exchange(ref overlapped, 1);
                }
            }
            else
            {
                Interlocked.Decrement(ref inside);
            }
        };

        try
        {
            Parallel.For(0, 256, _ => tickets.Protect([1, 2, 3]));
        }
        finally
        {
            tickets.SlotHookForTest = null;
        }

        Assert.AreEqual(0, Volatile.Read(ref overlapped),
            "two callers on the same key must not be inside one cipher at the same time");
    }

    [TestMethod]
    public void ATicketFromAKeyThatWasRotatedTwiceIsRefusedAfterPerSlotLocking()
    {
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        byte[] first = tickets.Protect([1, 2]);
        tickets.ForceRotate();
        tickets.ForceRotate();

        Assert.IsFalse(tickets.TryUnprotect(first, new byte[2], out int written), "a twice-replaced key must stay gone");
        Assert.AreEqual(0, written);
        Assert.AreEqual(4, tickets.CipherBuilds);
    }

    [TestMethod]
    public void DisposeWhileAWorkerIsInsideASlotIsStillOrdered()
    {
        // Bug class: the per-slot lock must not let a dispose retire a cipher under a live call. A caller that is inside
        // finishes, and one that arrives afterwards is refused.
        var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        byte[] ticket = tickets.Protect([1, 2, 3, 4]);
        var failures = new List<string>();
        using var start = new ManualResetEventSlim(false);

        Task worker = Task.Factory.StartNew(() =>
        {
            start.Wait();
            var opened = new byte[4];
            for (int i = 0; i < 4_000; i++)
            {
                try
                {
                    tickets.TryUnprotect(ticket, opened, out _);
                }
                catch (Exception ex)
                {
                    lock (failures)
                    {
                        failures.Add($"{ex.GetType().Name}: {ex.Message}");
                    }

                    return;
                }
            }
        }, TaskCreationOptions.LongRunning);

        start.Set();
        Thread.SpinWait(4_000);
        tickets.Dispose();

        Assert.IsTrue(worker.Wait(TimeSpan.FromMinutes(2)), "the reader did not finish");
        Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
        Assert.IsFalse(tickets.TryUnprotect(ticket, new byte[4], out _), "a disposed protector refuses every ticket");
        Assert.ThrowsExactly<ObjectDisposedException>(() => tickets.Protect([1]));
    }

    [TestMethod]
    [DataRow(0, "a ticket that was just issued")]
    [DataRow((TicketLifetime / 2) - 1, "one second before the half-life mark")]
    [DataRow(TicketLifetime / 2, "exactly at the half-life mark")]
    [DataRow((TicketLifetime / 2) + 1, "one second past the half-life mark")]
    public void AResumeAlwaysReissuesATicket(int elapsed, string why)
    {
        // Bug class: skipping the re-issue while the presented ticket still had more than half its lifetime left
        // left a single-use client holding a consumed ticket and no fresh one, so its next connection fell back
        // to a full handshake. Every resumed handshake now hands the client a new ticket.
        using var leaf = EcdsaCertificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new MemoryTlsSessionCache();

        using (Resumed primed = Run(leaf, tickets, cache, clientClock: 1_000, serverClock: 1_000))
        {
            Assert.IsFalse(primed.Server.IsResumption, "the first handshake must be a full one");
            Assert.AreEqual(1, primed.Server.IssuedTicketCount, "a full handshake must hand the client a ticket");
        }

        using Resumed resume = Run(leaf, tickets, cache, clientClock: 1_000, serverClock: 1_000 + elapsed);
        Assert.IsTrue(resume.Server.IsResumption, why + ": the handshake must resume");
        Assert.AreEqual(1, resume.Server.IssuedTicketCount, why + ": a resumed handshake must re-issue a ticket");
    }

    [TestMethod]
    public void AResumedHandshakeReissuesATicketSoAThirdConnectionResumesUnderSingleUse()
    {
        // Bug class: a client that consumes its ticket on use had nothing to present on the third connection
        // when the resumed second handshake skipped the re-issue. Re-issuing on every resume keeps the chain going.
        using var leaf = EcdsaCertificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new SingleUseSessionCache();

        using (Resumed primed = Run(leaf, tickets, cache, 1_000, 1_000))
        {
            Assert.IsFalse(primed.Server.IsResumption, "connection 1 must be a full handshake");
            Assert.AreEqual(1, primed.Server.IssuedTicketCount, "connection 1 must hand the client a ticket");
        }

        using (Resumed second = Run(leaf, tickets, cache, 1_000, 1_002))
        {
            Assert.IsTrue(second.Server.IsResumption, "connection 2 must resume");
            Assert.AreEqual(1, second.Server.IssuedTicketCount, "the resumed connection must re-issue a ticket");
        }

        using Resumed third = Run(leaf, tickets, cache, 1_000, 1_004);
        Assert.IsTrue(third.Server.IsResumption, "connection 3 must resume with the freshly issued ticket");
        Assert.AreEqual(1, third.Server.IssuedTicketCount, "connection 3 must also re-issue a ticket");
    }

    [TestMethod]
    public void AFullHandshakeAlwaysIssuesATicket()
    {
        using var leaf = EcdsaCertificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new MemoryTlsSessionCache();

        using Resumed first = Run(leaf, tickets, cache, 1_000, 1_000);
        Assert.IsFalse(first.Server.IsResumption);
        Assert.AreEqual(1, first.Server.IssuedTicketCount);
    }

    [TestMethod]
    public void AResumeWithoutATicketProtectorIssuesNothing()
    {
        using var leaf = EcdsaCertificate();
        var cache = new MemoryTlsSessionCache();
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost") { UnixTimeSeconds = 1_000 };
        using var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = 1_000 };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = leaf }, output);

        Assert.AreEqual(0, server.IssuedTicketCount, "a listener with resumption off must not issue a ticket");
        Assert.IsFalse(cache.TryGet("localhost", "tls", 1_000, out _));
    }

    [TestMethod]
    public void APooledLeaseCanBeForcedOnAHostThatSharesItsHandle()
    {
        // The pooled shape is what Windows and macOS use, and it cannot be reached from the platform check on a Linux
        // runner. Naming the shape proves the export-import path builds a working pool, that a lease signs, and that the
        // returned signer is the one handed out again.
        using var leaf = EcdsaCertificate();
        var keys = new CertificateKeys.CertificateKeySet(leaf, CertificateKeys.EcdsaLeaseKind.Pooled, poolRsa: true);
        Assert.IsTrue(keys.Ecdsa.HasKey);
        Assert.AreEqual((ushort)0x0403, keys.Ecdsa.Scheme);

        ECDsa pooled = keys.Ecdsa.Lease()!;
        byte[] content = [4, 5, 6];
        byte[] signature = pooled.SignData(content, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        using (ECDsa verify = leaf.GetECDsaPublicKey()!)
        {
            Assert.IsTrue(verify.VerifyData(content, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        }

        keys.Ecdsa.Return(pooled);
        Assert.IsTrue(ReferenceEquals(pooled, keys.Ecdsa.Lease()),
            "a pooled lease hands its one idle slot straight back");
        keys.Ecdsa.Return(pooled);
    }

    [TestMethod]
    public void AnRsaKeyCanBeForcedIntoAPoolToo()
    {
        using var leaf = RsaCertificate();
        var keys = new CertificateKeys.CertificateKeySet(leaf, CertificateKeys.EcdsaLeaseKind.Shared, poolRsa: true);
        Assert.IsFalse(keys.Ecdsa.HasKey);
        Assert.IsTrue(keys.Rsa.HasKey);

        RSA pooled = keys.Rsa.Lease()!;
        byte[] content = [7, 8, 9];
        byte[] signature = pooled.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        using (RSA verify = leaf.GetRSAPublicKey()!)
        {
            Assert.IsTrue(verify.VerifyData(content, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        }

        keys.Rsa.Return(pooled);
        Assert.IsTrue(ReferenceEquals(pooled, keys.Rsa.Lease()));
        keys.Rsa.Return(pooled);
    }

    [TestMethod]
    public void ASharedLeaseHandsOutTheSameSignerAndDisposesNothing()
    {
        using var leaf = EcdsaCertificate();
        var keys = new CertificateKeys.CertificateKeySet(leaf, CertificateKeys.EcdsaLeaseKind.Shared, poolRsa: false);
        ECDsa first = keys.Ecdsa.Lease()!;
        ECDsa second = keys.Ecdsa.Lease()!;
        Assert.IsTrue(ReferenceEquals(first, second), "a shared handle is the same signer for every caller");
        keys.Ecdsa.Return(first);
        keys.Ecdsa.Return(second);
        Assert.IsTrue(ReferenceEquals(first, keys.Ecdsa.Lease()));
        keys.Ecdsa.Return(first);
    }

    [TestMethod]
    public void AKeylessLeaseHandsOutNothing()
    {
        // A listener handed a public-only certificate answers a handshake with no signer rather than importing one.
        using var withKey = EcdsaCertificate();
        using var withoutKey = X509CertificateLoader.LoadCertificate(withKey.Export(X509ContentType.Cert));

        var keys = new CertificateKeys.CertificateKeySet(withoutKey, CertificateKeys.EcdsaLeaseKind.Pooled, poolRsa: true);
        Assert.IsFalse(keys.Ecdsa.HasKey);
        Assert.IsFalse(keys.Rsa.HasKey);
        Assert.IsNull(keys.Ecdsa.Lease());
        Assert.IsNull(keys.Rsa.Lease());
    }

    [TestMethod]
    public void AHandshakeWithAPublicOnlyLeafFailsAsAHandshake()
    {
        using var withKey = EcdsaCertificate();
        using var withoutKey = X509CertificateLoader.LoadCertificate(withKey.Export(X509ContentType.Cert));
        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = withoutKey }, output);

        Assert.AreEqual(TlsEngineState.Closed, server.State);
        Assert.AreEqual((byte)40, output.Bytes[6], "a leaf with no signer is a handshake_failure alert");
    }

    [TestMethod]
    public void AnRsaLeafHandshakeSignsWithPss()
    {
        // The RSA fallback is the other half of the single-lease path, and it is the branch a policy that forbids P-256
        // takes. A leaf that resumes under it must reach Connected with a ticket.
        using var leaf = RsaCertificate();
        using var tickets = new MemoryTicketProtector { UnixTimeSeconds = 1_000 };
        var cache = new MemoryTlsSessionCache();

        using Resumed handshake = Run(leaf, tickets, cache, 1_000, 1_000);
        Assert.AreEqual(TlsEngineState.Connected, handshake.Server.State, handshake.Server.State.ToString());
        Assert.AreEqual(1, handshake.Server.IssuedTicketCount);
    }

    [TestMethod]
    public void ACurveTheTlsSchemeSetCannotSignFailsTheHandshake()
    {
        // P-521 has no TLS 1.3 signature scheme in this library's set, so a leaf on it must fail the handshake rather than
        // sign under a scheme that was never offered.
        using var leaf = EcdsaCertificate(curve: ECCurve.NamedCurves.nistP521);
        Assert.AreEqual((ushort)0x0603, CertificateKeys.EcdsaScheme(leaf));

        using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var server = new TlsEngine(TlsRole.Server);
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = leaf }, output);

        Assert.AreEqual(TlsEngineState.Closed, server.State);
        Assert.AreEqual((byte)40, output.Bytes[6], "an unsupported curve is handshake_failure");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AnExhaustedLeaseReportsNoSignerInsteadOfImportingOne()
    {
        // Bug class: a saturated pool imported a private signer for the handshake that lost the race, which on Windows is
        // a CNG key import hidden inside what looked like ordinary handshake work. The pool now waits and then reports a
        // lost lease, which the sign path turns into a failed handshake rather than a silent import.
        using var leaf = EcdsaCertificate();
        var keys = new CertificateKeys.CertificateKeySet(leaf, CertificateKeys.EcdsaLeaseKind.Pooled, poolRsa: false);

        var pool = (SlotPool<ECDsa>)typeof(CertificateKeys.KeyLease<ECDsa>)
            .GetField("_pool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(keys.Ecdsa)!;
        pool.SaturationWait = TimeSpan.FromMilliseconds(50);

        var held = new List<ECDsa>();
        for (int i = 0; i < pool.Capacity; i++)
        {
            held.Add(keys.Ecdsa.Lease()!);
        }

        Assert.AreEqual(pool.Capacity, held.Count);
        Assert.IsNull(keys.Ecdsa.Lease(),
            "an exhausted lease reports no signer, so the handshake fails instead of paying a private key import");

        // Returning one slot makes the lease usable again.
        keys.Ecdsa.Return(held[0]);
        ECDsa recovered = keys.Ecdsa.Lease()!;
        Assert.IsTrue(ReferenceEquals(held[0], recovered));
        keys.Ecdsa.Return(recovered);
        foreach (ECDsa signer in held.Skip(1))
        {
            keys.Ecdsa.Return(signer);
        }
    }

    [TestMethod]
    [Timeout(60_000)]
    public void AHandshakeWithAnExhaustedPoolFailsInsteadOfImportingOrHanging()
    {
        // Bug class, end to end: the old saturated pool imported a private signer and the handshake silently succeeded,
        // so a lost lease was invisible and paid a CNG key import per queued handshake. Now the lease reports no signer
        // and the handshake answers handshake_failure, which is what a listener's own metrics see.
        using var leaf = EcdsaCertificate();

        // A pooled lease is what Windows and macOS build; naming the shape puts that lease in the table this handshake
        // reads, so the exhausted-pool path is reachable on any host.
        var keys = new CertificateKeys.CertificateKeySet(leaf, CertificateKeys.EcdsaLeaseKind.Pooled, poolRsa: false);
        SeedKeySet(leaf, keys);

        var pool = (SlotPool<ECDsa>)typeof(CertificateKeys.KeyLease<ECDsa>)
            .GetField("_pool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(keys.Ecdsa)!;
        pool.SaturationWait = TimeSpan.FromMilliseconds(50);

        var held = new List<ECDsa>();
        for (int i = 0; i < pool.Capacity; i++)
        {
            held.Add(keys.Ecdsa.Lease()!);
        }

        try
        {
            using var client = new TlsEngine(TlsRole.Client, serverName: "localhost");
            using var server = new TlsEngine(TlsRole.Server);
            var output = new TlsOutput();
            client.Advance([], out _, output);
            server.Advance(output.Bytes.ToArray(), out _, output);
            server.Resume(_ => new TlsServerSelection { Certificate = leaf }, output);

            Assert.AreEqual(TlsEngineState.Closed, server.State, "a handshake with no signer must not reach Connected");
            Assert.AreEqual((byte)40, output.Bytes[6], "handshake_failure");
        }
        finally
        {
            foreach (ECDsa signer in held)
            {
                keys.Ecdsa.Return(signer);
            }
        }

        // With the slots back, the same leaf signs a handshake again.
        using var retryClient = new TlsEngine(TlsRole.Client, serverName: "localhost");
        using var retryServer = new TlsEngine(TlsRole.Server);
        var retry = new TlsOutput();
        retryClient.Advance([], out _, retry);
        retryServer.Advance(retry.Bytes.ToArray(), out _, retry);
        retryServer.Resume(_ => new TlsServerSelection { Certificate = leaf }, retry);
        Assert.AreEqual(TlsEngineState.WaitFinished, retryServer.State);
    }

    /// <summary>Puts <paramref name="keys" /> in the table a handshake reads for <paramref name="leaf" />.</summary>
    private static void SeedKeySet(X509Certificate2 leaf, CertificateKeys.CertificateKeySet keys)
    {
        var table = typeof(CertificateKeys).GetField("KeySets", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        table.GetType().GetMethod("Add", [typeof(X509Certificate2), typeof(CertificateKeys.CertificateKeySet)])!
            .Invoke(table, [leaf, keys]);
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

    private static X509Certificate2 EcdsaCertificate(string commonName = "localhost", ECCurve? curve = null)
    {
        using ECDsa key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={commonName}", key, HashAlgorithmName.SHA256);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static X509Certificate2 RsaCertificate()
    {
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>Runs one handshake to completion, sharing the client's ticket cache across runs.</summary>
    private static Resumed Run(X509Certificate2 leaf, MemoryTicketProtector tickets, ITlsSessionCache cache, long clientClock, long serverClock)
    {
        var client = new TlsEngine(TlsRole.Client, serverName: "localhost", cache: cache) { UnixTimeSeconds = clientClock };
        var server = new TlsEngine(TlsRole.Server) { UnixTimeSeconds = serverClock };
        var output = new TlsOutput();
        client.Advance([], out _, output);
        server.Advance(output.Bytes.ToArray(), out _, output);
        server.Resume(_ => new TlsServerSelection { Certificate = leaf, Tickets = tickets }, output);
        client.Advance(output.Bytes.ToArray(), out _, output);
        if (client.State == TlsEngineState.WaitCertificateDecision)
        {
            client.Resume(true, output);
        }

        server.Advance(output.Bytes.ToArray(), out _, output);
        if (output.Bytes.Length > 0)
        {
            // The ticket the server just issued travels in this record, which is the client's only chance to store it.
            client.Advance(output.Bytes.ToArray(), out _, output);
        }

        return new Resumed(client, server);
    }

    /// <summary>A client cache that consumes its ticket on the read that builds the ClientHello.</summary>
    private sealed class SingleUseSessionCache : ITlsSessionCache
    {
        private readonly Dictionary<string, TlsResumptionTicket> _items = new(StringComparer.Ordinal);
        private readonly Lock _gate = new();

        public bool TryGet(string serverName, string profileName, long nowUnixSeconds, out TlsResumptionTicket ticket)
        {
            string key = Key(serverName, profileName);
            lock (_gate)
            {
                if (!_items.Remove(key, out TlsResumptionTicket? found)
                    || found.LifetimeSeconds == 0
                    || nowUnixSeconds > found.IssuedUnixSeconds + found.LifetimeSeconds)
                {
                    ticket = null!;
                    return false;
                }

                ticket = found;
                return true;
            }
        }

        public void Store(string serverName, string profileName, TlsResumptionTicket ticket)
        {
            lock (_gate)
            {
                _items[Key(serverName, profileName)] = ticket;
            }
        }

        public void Forget(string serverName, string profileName)
        {
            lock (_gate)
            {
                _items.Remove(Key(serverName, profileName));
            }
        }

        private static string Key(string serverName, string profileName) => serverName + "\n" + profileName;
    }

    private sealed class Resumed : IDisposable
    {
        internal Resumed(TlsEngine client, TlsEngine server)
        {
            Client = client;
            Server = server;
        }

        internal TlsEngine Client { get; }

        internal TlsEngine Server { get; }

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
        }
    }
}
