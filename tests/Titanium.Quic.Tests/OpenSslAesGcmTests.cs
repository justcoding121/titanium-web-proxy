using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using QuicManagedAesGcm = Titanium.Tls.ManagedAesGcm;

namespace Titanium.Quic.Tests;

/// <summary>
/// System libcrypto AES-128-GCM sealing must match the managed cipher, keep the ClientHello unchanged, and fall
/// back silently when the library is missing, too old, or fails its self-test.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed unsafe class OpenSslAesGcmTests
{
    private static readonly byte[] DestinationId = Convert.FromHexString("8394c8f03e515708");

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly PathInfo Path = new([127, 0, 0, 1], 443, [127, 0, 0, 1], 50000);

    private static readonly byte[] ClientId = [0xC1, 0xC1, 0xC1, 0xC1];

    private static readonly byte[] ServerId = [0x51, 0x51, 0x51, 0x51];

    [TestCleanup]
    public void Restore()
    {
        OpenSslAesGcmLibrary.ResetForTest();
        FipsEnvironment.Reset();
        QuicManagedAesGcm.ResetForTest();
    }

    [TestMethod]
    public void NistAes128GcmVectorsMatchWhenTheLibraryIsUsed()
    {
        SkipUnlessOpenSsl();
        (string Key, string Iv, string Plain, string Aad, string Cipher, string Tag)[] cases =
        [
            ("00000000000000000000000000000000", "000000000000000000000000", string.Empty, string.Empty, string.Empty, "58e2fccefa7e3061367f1d57a4e7455a"),
            ("00000000000000000000000000000000", "000000000000000000000000", "00000000000000000000000000000000", string.Empty, "0388dace60b6a392f328c2b971b2fe78", "ab6e47d42cec13bdf53a67b21257bddf"),
            (
                "feffe9928665731c6d6a8f9467308308",
                "cafebabefacedbaddecaf888",
                "d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b391aafd255",
                string.Empty,
                "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091473f5985",
                "4d5c2af327cd64a62cf35abd2ba6fab4"),
            (
                "feffe9928665731c6d6a8f9467308308",
                "cafebabefacedbaddecaf888",
                "d9313225f88406e5a55909c5aff5269a86a7a9531534f7da2e4c303d8a318a721c3c0c95956809532fcf0e2449a6b525b16aedf5aa0de657ba637b39",
                "feedfacedeadbeeffeedfacedeadbeefabaddad2",
                "42831ec2217774244b7221b784d0d49ce3aa212f2c02a4e035c17e2329aca12e21d514b25466931c7d8f6a5aac84aa051ba30b396a0aac973d58e091",
                "5bc94fbc3221a5db94fae95ae7121a47"),
        ];

        foreach ((string key, string iv, string plain, string aad, string cipher, string tag) in cases)
        {
            using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(Convert.FromHexString(key))!;
            Assert.IsNotNull(gcm);
            byte[] plaintext = Convert.FromHexString(plain);
            byte[] ciphertext = new byte[plaintext.Length];
            byte[] actualTag = new byte[16];
            var span = new QuicPlaintextSpan(plaintext.Length == 0 ? [0] : plaintext, 0, plaintext.Length, null, 0, null);
            Assert.IsTrue(gcm.TryEncryptSpans(Convert.FromHexString(iv), MemoryMarshal.CreateReadOnlySpan(ref span, 1), ciphertext, actualTag, Convert.FromHexString(aad)));
            Assert.AreEqual(cipher, Convert.ToHexString(ciphertext).ToLowerInvariant());
            Assert.AreEqual(tag, Convert.ToHexString(actualTag).ToLowerInvariant());
        }
    }

    [TestMethod]
    public void Rfc9001AppendixAInitialKeysSealTheSameBytesAsTheManagedCipher()
    {
        SkipUnlessOpenSsl();
        byte[] payload = Convert.FromHexString("c300000001088394c8f03e5157080000449e00000002");
        AssertPacketMatch(payload, split: false);
        AssertPacketMatch(payload, split: true);
    }

    [TestMethod]
    public void RandomPacketsMatchTheManagedCipherAcrossLengthsSpansAndInPlaceUse()
    {
        SkipUnlessOpenSsl();
        QuicManagedAesGcm.UseForTest(true);
        byte[] key = RandomNumberGenerator.GetBytes(16);
        using var managed = QuicManagedAesGcm.Create(key);
        using var openssl = OpenSslAesGcm.TryCreate(key);
        Assert.IsNotNull(openssl);
        int[] lengths = new int[1502];
        for (int i = 0; i <= 1500; i++)
        {
            lengths[i] = i;
        }

        lengths[1501] = 65536;
        var random = new Random(9001);
        foreach (int length in lengths)
        {
            int spans = 1 + random.Next(4);
            AssertDifferential(managed, openssl, length, spans, inPlace: false);
            AssertDifferential(managed, openssl, length, spans, inPlace: true);
        }
    }

    [TestMethod]
    public void ATamperedTagIsRejectedByTheReceiver()
    {
        SkipUnlessOpenSsl();
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsTrue(protector.UsesOpenSslAead);
        byte[] payload = RandomNumberGenerator.GetBytes(64);
        byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
        Assert.AreEqual(packet.Length, QuicPackets.SealShort(packet, DestinationId, 7, payload, protector));
        packet[^1] ^= 0x01;
        byte[] plain = new byte[payload.Length];
        Assert.IsFalse(protector.Open(packet, 1 + DestinationId.Length, largest: 0, out _, plain, out _));
    }

    [TestMethod]
    public void KeyUpdateSealsUnderTheNewKeyAndTheOldProtectorIsGone()
    {
        SkipUnlessOpenSsl();
        int baseline = OpenSslAesGcm.LiveContexts;
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"] });
        server.StartServer(ServerId, certificate, Parameters(false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close {0}", client.CloseError);
        Assert.IsTrue(server.HandshakeComplete, "server handshake close {0}", server.CloseError);
        int liveAtStart = OpenSslAesGcm.LiveContexts;
        Assert.IsTrue(liveAtStart >= baseline + 2, "client and server send keys each hold an EVP context");
        client.SendStreamByte(0x01);
        client.SendStreamByte(0x02);
        Pump(client, server);
        PumpAt(client, server, Now.AddMilliseconds(50));
        Assert.IsTrue(client.TryInitiateKeyUpdate());
        Assert.AreEqual(liveAtStart + 1, OpenSslAesGcm.LiveContexts, "the old send protector is disposed and only the next receive protector is new");
        client.SendStreamByte(0x11);
        Pump(client, server);
        Assert.IsFalse(server.IsClosed, "server close {0}", server.CloseError);
        Assert.IsTrue(server.ReceivedStreamLength >= 3);
        Assert.AreEqual(0x11, server.ReceivedStream[2]);
        client.Dispose();
        server.Dispose();
        Assert.AreEqual(baseline, OpenSslAesGcm.LiveContexts);
    }

    [TestMethod]
    public void DisposeDuringASealDoesNotUseAFreedContext()
    {
        SkipUnlessOpenSsl();
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        byte[] payload = RandomNumberGenerator.GetBytes(1200);
        byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
        Exception? fault = null;
        var started = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                started.Set();
                for (int i = 0; i < 200; i++)
                {
                    try
                    {
                        QuicPackets.SealShort(packet, DestinationId, (ulong)i, payload, protector);
                    }
                    catch (ObjectDisposedException)
                    {
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                fault = ex;
            }
        });
        thread.Start();
        started.Wait();
        protector.Dispose();
        thread.Join();
        Assert.IsNull(fault);
        Assert.ThrowsExactly<ObjectDisposedException>(() => QuicPackets.SealShort(packet, DestinationId, 1, payload, protector));
    }

    [TestMethod]
    public void TheFinalizerFreesAContextThatWasNotDisposed()
    {
        SkipUnlessOpenSsl();
        int before = OpenSslAesGcm.LiveContexts;
        AllocateAndDrop();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.AreEqual(before, OpenSslAesGcm.LiveContexts);
    }

    [TestMethod]
    public void AMissingLibraryFallsBackToTheManagedCipher()
    {
        OpenSslAesGcmLibrary.UseLoaderForTest(new FakeLoader { Load = false });
        QuicManagedAesGcm.UseForTest(true);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        Assert.IsTrue(protector.UsesManagedAead);
        AssertRoundTrip(protector);
    }

    [TestMethod]
    public void AMissingSymbolFallsBackToTheManagedCipher()
    {
        OpenSslAesGcmLibrary.UseLoaderForTest(new FakeLoader { Load = true, Missing = "EVP_EncryptUpdate" });
        QuicManagedAesGcm.UseForTest(true);
        Assert.IsFalse(OpenSslAesGcmLibrary.Available);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        AssertRoundTrip(protector);
    }

    [TestMethod]
    public void AWrongVersionFallsBackToTheManagedCipher()
    {
        OpenSslAesGcmLibrary.UseLoaderForTest(new FakeLoader { Load = true, Version = 0x1010103f });
        QuicManagedAesGcm.UseForTest(true);
        Assert.IsFalse(OpenSslAesGcmLibrary.Available);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        AssertRoundTrip(protector);
    }

    [TestMethod]
    public void AFailedSelfTestFallsBackToTheManagedCipher()
    {
        if (OperatingSystem.IsLinux())
        {
            OpenSslAesGcmLibrary.ResetForTest();
            OpenSslAesGcmLibrary.FailSelfTestForTest(true);
        }
        else
        {
            OpenSslAesGcmLibrary.UseLoaderForTest(new FakeLoader { Load = true, Version = 0x30000000 });
            OpenSslAesGcmLibrary.FailSelfTestForTest(true);
        }

        QuicManagedAesGcm.UseForTest(true);
        Assert.IsFalse(OpenSslAesGcmLibrary.Available);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        AssertRoundTrip(protector);
    }

    [TestMethod]
    public void TheSwitchOffKeepsTheManagedCipher()
    {
        OpenSslAesGcmLibrary.ForceOffForTest(true);
        QuicManagedAesGcm.UseForTest(true);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        Assert.IsTrue(protector.UsesManagedAead);
        AssertRoundTrip(protector);
    }

    [TestMethod]
    public void WindowsAndMacOsKeepTheManagedCipherByDefault()
    {
        if (OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Linux may use the system library.");
        }

        QuicManagedAesGcm.UseForTest(true);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        Assert.IsTrue(protector.UsesManagedAead);
    }

    [TestMethod]
    public void FipsModeKeepsThePlatformCipher()
    {
        FipsEnvironment.Use(new FixedFipsProbe());
        QuicManagedAesGcm.ResetForTest();
        Assert.IsFalse(OpenSslAesGcmLibrary.Available);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        Assert.IsFalse(protector.UsesManagedAead);
    }

    [TestMethod]
    public void ANativeSealFailureZerosThePacketPoisonsTheKeyAndDoesNotSealAgain()
    {
        SkipUnlessOpenSsl();
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
        FailPacketSealsThroughFake();
        Assert.AreEqual(0, QuicPackets.SealShort(packet, DestinationId, 3, payload, protector));
        Assert.IsTrue(s_fakeNonceFails > 0);
        CollectionAssert.AreEqual(new byte[packet.Length], packet);
        Assert.IsTrue(protector.SealFailed);
        byte[] again = new byte[packet.Length];
        Assert.AreEqual(0, QuicPackets.SealShort(again, DestinationId, 3, payload, protector));
        CollectionAssert.AreEqual(new byte[again.Length], again);
    }

    [TestMethod]
    public void TwoThreadsCannotShareOneContext()
    {
        SkipUnlessOpenSsl();
        byte[] key = RandomNumberGenerator.GetBytes(16);
        using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(key)!;
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = RandomNumberGenerator.GetBytes(64);
        byte[] header = RandomNumberGenerator.GetBytes(8);
        var hold = new ManualResetEventSlim(false);
        var entered = new ManualResetEventSlim(false);
        Exception? fault = null;
        var thread = new Thread(() =>
        {
            try
            {
                entered.Set();
                hold.Wait();
                byte[] ciphertext = new byte[plain.Length];
                byte[] tag = new byte[16];
                var span = new QuicPlaintextSpan(plain, 0, plain.Length, null, 0, null);
                gcm.TryEncryptSpans(nonce, MemoryMarshal.CreateReadOnlySpan(ref span, 1), ciphertext, tag, header);
            }
            catch (Exception ex)
            {
                fault = ex;
            }
        });
        thread.Start();
        entered.Wait();
        hold.Set();
        thread.Join();
        Assert.IsNull(fault);

        using OpenSslAesGcm raced = OpenSslAesGcm.TryCreate(key)!;
        int failures = 0;
        int done = 0;
        using var barrier = new Barrier(2, _ =>
        {
            if (Volatile.Read(ref failures) > 0)
            {
                Volatile.Write(ref done, 1);
            }
        });
        ThreadStart race = () =>
        {
            byte[] ciphertext = new byte[plain.Length];
            byte[] tag = new byte[16];
            var span = new QuicPlaintextSpan(plain, 0, plain.Length, null, 0, null);
            for (int round = 0; round < 200; round++)
            {
                barrier.SignalAndWait();
                if (Volatile.Read(ref done) != 0)
                {
                    break;
                }

                for (int i = 0; i < 200; i++)
                {
                    if (!raced.TryEncryptSpans(nonce, MemoryMarshal.CreateReadOnlySpan(ref span, 1), ciphertext, tag, header))
                    {
                        Interlocked.Increment(ref failures);
                    }
                }
            }
        };
        var first = new Thread(race);
        var second = new Thread(race);
        first.Start();
        second.Start();
        first.Join();
        second.Join();
        Assert.IsTrue(failures > 0, "two threads in one context must fail a seal");
        Assert.IsTrue(raced.Failed);
    }

    [TestMethod]
    public void TheEnvironmentSwitchTurnsTheLibraryOff()
    {
        string? previous = Environment.GetEnvironmentVariable("TITANIUM_OPENSSL_AESGCM");
        try
        {
            Environment.SetEnvironmentVariable("TITANIUM_OPENSSL_AESGCM", "off");
            OpenSslAesGcmLibrary.ResetForTest();
            QuicManagedAesGcm.UseForTest(true);
            Assert.IsFalse(OpenSslAesGcmLibrary.Available);
            using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
            Assert.IsFalse(protector.UsesOpenSslAead);
            AssertRoundTrip(protector);

            Environment.SetEnvironmentVariable("TITANIUM_OPENSSL_AESGCM", "maybe");
            OpenSslAesGcmLibrary.ResetForTest();
            _ = OpenSslAesGcmLibrary.Available;
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_OPENSSL_AESGCM", previous);
            OpenSslAesGcmLibrary.ResetForTest();
        }
    }

    [TestMethod]
    public void AThrowingLoaderFallsBackWithoutThrowing()
    {
        OpenSslAesGcmLibrary.UseLoaderForTest(new ThrowingLoader());
        QuicManagedAesGcm.UseForTest(true);
        Assert.IsFalse(OpenSslAesGcmLibrary.Available);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        AssertRoundTrip(protector);
    }

    [TestMethod]
    public void TryCreateRejectsAKeyThatIsNotSixteenBytes()
    {
        Assert.IsNull(OpenSslAesGcm.TryCreate(new byte[15]));
        Assert.IsNull(OpenSslAesGcm.TryCreate(new byte[32]));
    }

    [TestMethod]
    public void InvalidNonceTagOrShortCiphertextFailsTheSeal()
    {
        SkipUnlessOpenSsl();
        using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16))!;
        byte[] plain = [1, 2, 3, 4];
        var span = new QuicPlaintextSpan(plain, 0, plain.Length, null, 0, null);
        byte[] ciphertext = new byte[plain.Length];
        byte[] tag = new byte[16];
        Assert.IsFalse(gcm.TryEncryptSpans(new byte[11], MemoryMarshal.CreateReadOnlySpan(ref span, 1), ciphertext, tag, []));
        Assert.IsTrue(gcm.Failed);

        using OpenSslAesGcm second = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16))!;
        Assert.IsFalse(second.TryEncryptSpans(new byte[12], MemoryMarshal.CreateReadOnlySpan(ref span, 1), new byte[2], tag, []));
        Assert.IsTrue(second.Failed);

        using OpenSslAesGcm third = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16))!;
        Assert.IsFalse(third.TryEncryptSpans(new byte[12], MemoryMarshal.CreateReadOnlySpan(ref span, 1), ciphertext, new byte[8], []));
    }

    [TestMethod]
    public void EmptySpansAreSkippedAndDisposeIsIdempotent()
    {
        SkipUnlessOpenSsl();
        using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16))!;
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = [9, 8, 7];
        var spans = new QuicPlaintextSpan[2];
        spans[0] = new QuicPlaintextSpan([0], 0, 0, null, 0, null);
        spans[1] = new QuicPlaintextSpan(plain, 0, plain.Length, null, 0, null);
        byte[] ciphertext = new byte[plain.Length];
        byte[] tag = new byte[16];
        Assert.IsTrue(gcm.TryEncryptSpans(nonce, spans, ciphertext, tag, [1, 2, 3]));
        byte[] secondNonce = RandomNumberGenerator.GetBytes(12);
        byte[] secondCipher = new byte[plain.Length];
        byte[] secondTag = new byte[16];
        Assert.IsTrue(gcm.TryEncryptSpans(secondNonce, spans, secondCipher, secondTag, [1, 2, 3]), "a second seal keeps the 12-byte IV length from context creation");
        CollectionAssert.AreNotEqual(tag, secondTag);
        gcm.Dispose();
        gcm.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => gcm.TryEncryptSpans(nonce, spans, ciphertext, tag, []));
    }

    [TestMethod]
    public void ASealFailureDuringTheFirstFlightClosesTheConnection()
    {
        SkipUnlessOpenSsl();
        FailPacketSealsThroughFake();
        using var client = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"] });
        byte[] buffer = new byte[16384];
        client.PollTransmit(Now, buffer, out _);
        Assert.IsTrue(s_fakeNonceFails > 0);
        Assert.IsTrue(client.IsClosed);
        Assert.AreEqual(0x01UL, client.CloseError);
    }

    [TestMethod]
    public void ASuccessfulSealIncrementsTheSealCount()
    {
        SkipUnlessOpenSsl();
        using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16))!;
        Assert.IsNotNull(gcm);
        int before = gcm.Seals;
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = [1, 2, 3, 4];
        var span = new QuicPlaintextSpan(plain, 0, plain.Length, null, 0, null);
        byte[] ciphertext = new byte[plain.Length];
        byte[] tag = new byte[16];
        Assert.IsTrue(gcm.TryEncryptSpans(nonce, MemoryMarshal.CreateReadOnlySpan(ref span, 1), ciphertext, tag, [9]));
        Assert.AreEqual(before + 1, gcm.Seals);
    }

    [TestMethod]
    public void PacketsSealAndDecryptWhileAnotherThreadForcesGarbageCollections()
    {
        SkipUnlessOpenSsl();
        const int ThreadCount = 4;
        var ready = new CountdownEvent(ThreadCount);
        var start = new ManualResetEventSlim(false);
        using var stop = new CancellationTokenSource();
        int sealedCount = 0;
        int failures = 0;
        Exception? fault = null;
        var threads = new Thread[ThreadCount];
        for (int i = 0; i < ThreadCount; i++)
        {
            int threadId = i;
            threads[i] = new Thread(() =>
            {
                try
                {
                    using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
                    byte[] payload = new byte[64 + threadId];
                    byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
                    byte[] plain = new byte[payload.Length];
                    ready.Signal();
                    start.Wait();
                    int count = 0;
                    while (!stop.IsCancellationRequested)
                    {
                        payload[0] = (byte)count;
                        payload[1] = (byte)(count >> 8);
                        ulong packetNumber = (ulong)(count + 1);
                        int written = QuicPackets.SealShort(packet, DestinationId, packetNumber, payload, protector);
                        if (written != packet.Length
                            || !protector.Open(packet, 1 + DestinationId.Length, largest: packetNumber - 1, out ulong opened, plain, out int plainLength)
                            || opened != packetNumber
                            || plainLength != payload.Length
                            || !plain.AsSpan().SequenceEqual(payload))
                        {
                            Interlocked.Increment(ref failures);
                            break;
                        }

                        count++;
                    }

                    Interlocked.Add(ref sealedCount, count);
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref fault, ex);
                    Interlocked.Increment(ref failures);
                }
            });
            threads[i].Start();
        }

        ready.Wait();
        var gc = new Thread(() =>
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < TimeSpan.FromSeconds(5))
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }

            stop.Cancel();
        });
        gc.Start();
        start.Set();
        gc.Join();
        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.IsNull(fault);
        Assert.AreEqual(0, failures);
        Assert.IsTrue(sealedCount > 0, "sealed=" + sealedCount);
    }

    [TestMethod]
    public void NativeCreateAndSealFailuresStayClosed()
    {
        SkipUnlessOpenSsl();
        Assert.IsTrue(OpenSslAesGcmLibrary.Available);
        nint live = OpenSslAesGcmLibrary.CtxNew();
        Assert.AreNotEqual(0, live);
        OpenSslAesGcmLibrary.CtxFree(live);

        OpenSslAesGcmLibrary.CtxNew = &ZeroCtx;
        Assert.IsNull(OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16)));
        OpenSslAesGcmLibrary.ResetForTest();
        Assert.IsTrue(OpenSslAesGcmLibrary.Available);

        int liveBefore = OpenSslAesGcm.LiveContexts;
        OpenSslAesGcmLibrary.EncryptInit = &FailEncryptInit;
        Assert.IsNull(OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16)));
        Assert.AreEqual(liveBefore, OpenSslAesGcm.LiveContexts);
        OpenSslAesGcmLibrary.ResetForTest();
        Assert.IsTrue(OpenSslAesGcmLibrary.Available);

        AssertSealFailsAfter(gcm => OpenSslAesGcmLibrary.EncryptInit = &FailEncryptInit);
        AssertSealFailsAfter(gcm => OpenSslAesGcmLibrary.EncryptUpdate = &FailEncryptUpdate);
        AssertSealFailsAfter(gcm => OpenSslAesGcmLibrary.EncryptFinal = &FailEncryptFinal);
        AssertSealFailsAfter(gcm => OpenSslAesGcmLibrary.Ctrl = &FailCtrl);
    }

    [TestMethod]
    public void SelfTestNativeFailuresFallBackToTheManagedCipher()
    {
        SkipUnlessOpenSsl();
        AssertSelfTestFallsBack(new ExportOverrideLoader { ZeroCtx = true });
        AssertSelfTestFallsBack(new ExportOverrideLoader { FailInit = true });
        AssertSelfTestFallsBack(new ExportOverrideLoader { FailFinal = true });
        AssertSelfTestFallsBack(new ExportOverrideLoader { FailGetTag = true });
    }

    [TestMethod]
    public void AResealFailureAfterARetiredConnectionIdClosesTheConnection()
    {
        SkipUnlessOpenSsl();
        using X509Certificate2 certificate = Certificate();
        using var client = new QuicConnectionCore();
        using var server = new QuicConnectionCore();
        client.StartClient(Path, ClientId, ServerId, Parameters(true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"] });
        server.StartServer(ServerId, certificate, Parameters(false));
        Pump(client, server);
        Assert.IsTrue(client.HandshakeComplete, "client handshake close {0}", client.CloseError);
        Assert.IsTrue(server.HandshakeComplete, "server handshake close {0}", server.CloseError);
        Drain(client);
        Drain(server);
        client.SendStreamByte(0x2A);
        Assert.IsTrue(client.StagedLiveForTest >= 1, "a staged packet");
        server.IssueConnectionId(retirePriorTo: 1);
        byte[] buffer = new byte[16384];
        int count = server.PollTransmit(Now, buffer, out PathInfo path);
        Assert.IsTrue(count > 0, "server NEW_CONNECTION_ID datagram");
        FailPacketSealsThroughFake();
        client.HandleDatagram(Now, buffer.AsSpan(0, count), path);
        Assert.IsTrue(s_fakeNonceFails > 0);
        Assert.IsTrue(client.IsClosed);
        Assert.AreEqual(0x01UL, client.CloseError);
    }

    [TestMethod]
    public void ConcurrentLoadsShareOneDecision()
    {
        OpenSslAesGcmLibrary.ResetForTest();
        var go = new ManualResetEventSlim(false);
        int ready = 0;
        bool[] results = new bool[4];
        Thread[] threads = new Thread[4];
        for (int i = 0; i < threads.Length; i++)
        {
            int at = i;
            threads[i] = new Thread(() =>
            {
                Interlocked.Increment(ref ready);
                go.Wait();
                results[at] = OpenSslAesGcmLibrary.TryLoad();
            });
            threads[i].Start();
        }

        while (Volatile.Read(ref ready) < threads.Length)
        {
            Thread.SpinWait(20);
        }

        go.Set();
        for (int i = 0; i < threads.Length; i++)
        {
            threads[i].Join();
            Assert.AreEqual(results[0], results[i]);
        }
    }

    [TestMethod]
    public void ClientHelloTransportParametersAndTheFirstFlightStayByteIdentical()
    {
        OpenSslAesGcmLibrary.ResetForTest();
        FailWhereOpenSslIsRequired();
        QuicManagedAesGcm.UseForTest(true);
        FirstFlight used = CaptureFlight(FlightMode.Default);
        FirstFlight off = CaptureFlight(FlightMode.SwitchedOff);
        FirstFlight missing = CaptureFlight(FlightMode.Missing);
        CollectionAssert.AreEqual(used.Datagrams, off.Datagrams, "first flight with the library switched off");
        CollectionAssert.AreEqual(used.Datagrams, missing.Datagrams, "first flight with the library missing");
        CollectionAssert.AreEqual(used.ClientHello, off.ClientHello);
        CollectionAssert.AreEqual(used.ClientHello, missing.ClientHello);
        CollectionAssert.AreEqual(used.TransportParameters, off.TransportParameters);
        CollectionAssert.AreEqual(used.TransportParameters, missing.TransportParameters);
        CollectionAssert.AreEqual(used.CipherSuites, off.CipherSuites);
        CollectionAssert.AreEqual(used.CipherSuites, missing.CipherSuites);
        CollectionAssert.AreEqual(used.CipherSuites, ParseCipherSuites(used.ClientHello));
    }

    [TestMethod]
    public void AChromeProfileHelloKeepsItsCipherOrderWhenTheLibraryChanges()
    {
        OpenSslAesGcmLibrary.ResetForTest();
        FailWhereOpenSslIsRequired();
        QuicManagedAesGcm.UseForTest(true);
        FirstFlight used = CaptureFlight(FlightMode.Default, chrome: true);
        FirstFlight off = CaptureFlight(FlightMode.SwitchedOff, chrome: true);
        FirstFlight missing = CaptureFlight(FlightMode.Missing, chrome: true);
        // The profile hello draws the ML-KEM share from the OS generator, so the sealed datagrams are not
        // compared here. Cipher order and transport parameters are not drawn from that generator.
        CollectionAssert.AreEqual(used.CipherSuites, off.CipherSuites);
        CollectionAssert.AreEqual(used.CipherSuites, missing.CipherSuites);
        CollectionAssert.AreEqual(used.TransportParameters, off.TransportParameters);
        CollectionAssert.AreEqual(used.TransportParameters, missing.TransportParameters);
        Assert.IsTrue(used.CipherSuites.Length >= 6);
        Assert.IsTrue(used.TransportParameters.Length > 0);
    }

    [TestMethod]
    public void ABatchLeaseRejectsConcurrentSealsAndBegin()
    {
        SkipUnlessOpenSsl();
        byte[] key = RandomNumberGenerator.GetBytes(16);
        using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(key)!;
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = RandomNumberGenerator.GetBytes(64);
        byte[] header = RandomNumberGenerator.GetBytes(8);
        var span = new QuicPlaintextSpan(plain, 0, plain.Length, null, 0, null);
        byte[] ciphertext = new byte[plain.Length];
        byte[] tag = new byte[16];
        OpenSslAesGcm.EncryptBatch batch = gcm.BeginEncryptBatch();
        try
        {
            Assert.ThrowsExactly<InvalidOperationException>(() =>
            {
                gcm.BeginEncryptBatch();
            });
            Exception? fault = null;
            bool raced = true;
            var thread = new Thread(() =>
            {
                try
                {
                    byte[] racedCiphertext = new byte[plain.Length];
                    byte[] racedTag = new byte[16];
                    raced = gcm.TryEncryptSpans(nonce, MemoryMarshal.CreateReadOnlySpan(ref span, 1), racedCiphertext, racedTag, header);
                }
                catch (Exception ex)
                {
                    fault = ex;
                }
            });
            thread.Start();
            thread.Join();
            Assert.IsNull(fault);
            Assert.IsFalse(raced, "a conflicting seal must be rejected while the batch owns the context");
            Assert.IsTrue(gcm.Failed);
            Assert.IsFalse(batch.TryEncryptSpans(nonce, MemoryMarshal.CreateReadOnlySpan(ref span, 1), plain.Length, ciphertext, tag, header));
        }
        finally
        {
            batch.Dispose();
        }
    }

    [TestMethod]
    public void LeaseDisposalRestoresNormalSealingAndMatchesStandalone()
    {
        SkipUnlessOpenSsl();
        byte[] key = RandomNumberGenerator.GetBytes(16);
        using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(key)!;
        using OpenSslAesGcm standalone = OpenSslAesGcm.TryCreate(key)!;
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] header = RandomNumberGenerator.GetBytes(8);
        byte[] plain = RandomNumberGenerator.GetBytes(3000);
        var spans = new QuicPlaintextSpan[2];
        spans[0] = new QuicPlaintextSpan(plain, 0, 1000, null, 0, null);
        spans[1] = new QuicPlaintextSpan(plain, 1000, 2000, null, 0, null);
        byte[] expected = new byte[plain.Length];
        byte[] expectedTag = new byte[16];
        Assert.IsTrue(standalone.TryEncryptSpans(nonce, spans, expected, expectedTag, header));
        var batch = gcm.BeginEncryptBatch();
        byte[] actual = new byte[plain.Length];
        byte[] actualTag = new byte[16];
        Assert.IsTrue(batch.TryEncryptSpans(nonce, spans, plain.Length, actual, actualTag, header));
        CollectionAssert.AreEqual(expected, actual);
        CollectionAssert.AreEqual(expectedTag, actualTag);
        batch.Dispose();
        batch.Dispose();
        Assert.IsTrue(gcm.TryEncryptSpans(nonce, spans, actual, actualTag, header));
        CollectionAssert.AreEqual(expected, actual);
        CollectionAssert.AreEqual(expectedTag, actualTag);
        var again = gcm.BeginEncryptBatch();
        again.Dispose();
    }

    [TestMethod]
    public void MultiPacketBatchSealMatchesStandaloneAndRoundTrips()
    {
        SkipUnlessOpenSsl();
        using var batched = QuicPacketProtector.FromInitial(DestinationId, client: true);
        using var standalone = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsTrue(batched.UsesOpenSslAead);
        var batch = batched.BeginEncryptBatch();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                ulong packetNumber = (ulong)(i + 1);
                byte[] payload = RandomNumberGenerator.GetBytes(200 + (i * 350));
                byte[] batchedPacket = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
                byte[] standalonePacket = new byte[batchedPacket.Length];
                var payloadSpan = new QuicPlaintextSpan(payload, 0, payload.Length, null, 0, null);
                Assert.AreEqual(batchedPacket.Length, QuicPackets.SealShort(batchedPacket, DestinationId, packetNumber, MemoryMarshal.CreateReadOnlySpan(ref payloadSpan, 1), batched, false, batch));
                Assert.AreEqual(standalonePacket.Length, QuicPackets.SealShort(standalonePacket, DestinationId, packetNumber, payload, standalone));
                CollectionAssert.AreEqual(standalonePacket, batchedPacket);
                byte[] plain = new byte[payload.Length];
                Assert.IsTrue(batched.Open(batchedPacket, 1 + DestinationId.Length, largest: packetNumber - 1, out ulong opened, plain, out int plainLength));
                Assert.AreEqual(packetNumber, opened);
                Assert.AreEqual(payload.Length, plainLength);
                CollectionAssert.AreEqual(payload, plain);
            }
        }
        finally
        {
            batch.Dispose();
        }

        byte[] after = new byte[1 + DestinationId.Length + 2 + 8 + 16];
        Assert.AreEqual(after.Length, QuicPackets.SealShort(after, DestinationId, 9, new byte[8], batched));
    }

    [TestMethod]
    public void AProtectorWithoutOpenSslReturnsAnInactiveBatchAndStillSeals()
    {
        OpenSslAesGcmLibrary.ForceOffForTest(true);
        QuicManagedAesGcm.UseForTest(true);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        var batch = protector.BeginEncryptBatch();
        try
        {
            byte[] payload = [1, 2, 3, 4];
            byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
            var payloadSpan = new QuicPlaintextSpan(payload, 0, payload.Length, null, 0, null);
            Assert.AreEqual(packet.Length, QuicPackets.SealShort(packet, DestinationId, 1, MemoryMarshal.CreateReadOnlySpan(ref payloadSpan, 1), protector, false, batch));
            byte[] plain = new byte[payload.Length];
            Assert.IsTrue(protector.Open(packet, 1 + DestinationId.Length, largest: 0, out _, plain, out int plainLength));
            Assert.AreEqual(payload.Length, plainLength);
            CollectionAssert.AreEqual(payload, plain);
        }
        finally
        {
            batch.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateAndDrop()
    {
        OpenSslAesGcm? gcm = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16));
        Assert.IsNotNull(gcm);
        Assert.IsTrue(OpenSslAesGcm.LiveContexts > 0);
        gcm = null;
        GC.KeepAlive(gcm);
    }

    private static void AssertDifferential(QuicManagedAesGcm managed, OpenSslAesGcm openssl, int length, int spanCount, bool inPlace)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] header = RandomNumberGenerator.GetBytes(18);
        byte[] plain = length == 0 ? [] : RandomNumberGenerator.GetBytes(length);
        byte[] managedCt = new byte[length];
        byte[] managedTag = new byte[16];
        byte[] opensslCt = inPlace ? (byte[])plain.Clone() : new byte[length];
        if (inPlace && length == 0)
        {
            opensslCt = [];
        }

        byte[] opensslTag = new byte[16];
        QuicPlaintextSpan[] managedSpans = Split(plain, spanCount);
        SealManaged(managed, nonce, header, managedSpans, managedCt, managedTag);
        QuicPlaintextSpan[] opensslSpans = inPlace ? Split(opensslCt, spanCount) : Split(plain, spanCount);
        Assert.IsTrue(openssl.TryEncryptSpans(nonce, opensslSpans, opensslCt, opensslTag, header), "length " + length);
        CollectionAssert.AreEqual(managedCt, opensslCt, "ciphertext length=" + length + " spans=" + spanCount + " inPlace=" + inPlace);
        CollectionAssert.AreEqual(managedTag, opensslTag, "tag length=" + length);
    }

    private static void SealManaged(QuicManagedAesGcm managed, byte[] nonce, byte[] header, QuicPlaintextSpan[] spans, byte[] ciphertext, byte[] tag)
    {
        QuicManagedAesGcm.Stream stream = managed.CreateStream();
        stream.Init(nonce, header);
        int at = 0;
        for (int i = 0; i < spans.Length; i++)
        {
            ReadOnlySpan<byte> span = spans[i].AsSpan();
            stream.Process(span, ciphertext.AsSpan(at, span.Length));
            at += span.Length;
        }

        stream.Finish(tag);
    }

    private static QuicPlaintextSpan[] Split(byte[] payload, int spanCount)
    {
        if (payload.Length == 0 || spanCount <= 1)
        {
            return [new QuicPlaintextSpan(payload.Length == 0 ? [0] : payload, 0, payload.Length, null, 0, null)];
        }

        int count = Math.Min(spanCount, payload.Length);
        var spans = new QuicPlaintextSpan[count];
        int offset = 0;
        for (int i = 0; i < count; i++)
        {
            int remaining = payload.Length - offset;
            int take = i == count - 1 ? remaining : Math.Max(1, remaining / (count - i));
            spans[i] = new QuicPlaintextSpan(payload, offset, take, null, 0, null);
            offset += take;
        }

        return spans;
    }

    private static void AssertPacketMatch(byte[] payload, bool split)
    {
        byte[] managedPacket;
        OpenSslAesGcmLibrary.ForceOffForTest(true);
        using (var managed = QuicPacketProtector.FromInitial(DestinationId, client: true))
        {
            Assert.IsFalse(managed.UsesOpenSslAead);
            managedPacket = Seal(managed, payload, split);
        }

        OpenSslAesGcmLibrary.ResetForTest();
        using var openssl = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsTrue(openssl.UsesOpenSslAead);
        CollectionAssert.AreEqual(managedPacket, Seal(openssl, payload, split));
    }

    private static byte[] Seal(QuicPacketProtector protector, byte[] payload, bool split)
    {
        int headerLength = 1 + DestinationId.Length + 2;
        byte[] packet = new byte[headerLength + payload.Length + 16];
        packet[0] = 0x41;
        DestinationId.CopyTo(packet, 1);
        packet[headerLength - 1] = 9;
        if (!split || payload.Length < 2)
        {
            Assert.AreEqual(packet.Length, protector.Seal(packet, headerLength, 9, payload));
            return packet;
        }

        int mid = payload.Length / 2;
        var spans = new QuicPlaintextSpan[2];
        spans[0] = new QuicPlaintextSpan(payload, 0, mid, null, 0, null);
        spans[1] = new QuicPlaintextSpan(payload, mid, payload.Length - mid, null, 0, null);
        Assert.AreEqual(packet.Length, protector.Seal(packet, headerLength, 9, spans));
        return packet;
    }

    private static void AssertRoundTrip(QuicPacketProtector protector)
    {
        byte[] payload = [0x01, 0x02, 0x03, 0x04];
        byte[] packet = new byte[1 + DestinationId.Length + 2 + payload.Length + 16];
        Assert.AreEqual(packet.Length, QuicPackets.SealShort(packet, DestinationId, 1, payload, protector));
        byte[] plain = new byte[payload.Length];
        Assert.IsTrue(protector.Open(packet, 1 + DestinationId.Length, largest: 0, out _, plain, out int plainLength));
        Assert.AreEqual(payload.Length, plainLength);
        CollectionAssert.AreEqual(payload, plain);
    }

    private static FirstFlight CaptureFlight(FlightMode mode, bool chrome = false)
    {
        OpenSslAesGcmLibrary.ResetForTest();
        if (mode == FlightMode.SwitchedOff)
        {
            OpenSslAesGcmLibrary.ForceOffForTest(true);
        }
        else if (mode == FlightMode.Missing)
        {
            OpenSslAesGcmLibrary.UseLoaderForTest(new FakeLoader { Load = false });
        }

        using var client = new QuicConnectionCore();
        if (chrome)
        {
            client.StartClient(Path, ClientId, ServerId, Parameters(true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"], FingerprintProfile = new ChromeFingerprintProfile(new CounterEntropy(), null), Entropy = new CounterEntropy() });
        }
        else
        {
            client.StartClient(Path, ClientId, ServerId, Parameters(true), new QuicConnectionCore.ClientStartOptions { ServerName = "localhost", ApplicationProtocols = ["h3"], Entropy = new CounterEntropy() });
        }

        var datagrams = new List<byte>();
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 8; i++)
        {
            int count = client.PollTransmit(Now, buffer, out _);
            if (count == 0)
            {
                break;
            }

            datagrams.Add((byte)count);
            datagrams.Add((byte)(count >> 8));
            datagrams.AddRange(buffer.AsSpan(0, count).ToArray());
        }

        byte[] hello = ReadClientHello(datagrams);
        return new FirstFlight(datagrams.ToArray(), hello, ParseCipherSuites(hello), ParseTransportParameters(hello));
    }

    private static byte[] ReadClientHello(List<byte> flight)
    {
        var crypto = new List<byte>();
        int at = 0;
        byte[] all = flight.ToArray();
        using var protector = QuicPacketProtector.FromInitial(ServerId, client: true);
        while (at + 2 <= all.Length)
        {
            int count = all[at] | (all[at + 1] << 8);
            at += 2;
            if (count <= 0 || at + count > all.Length)
            {
                break;
            }

            byte[] datagram = all.AsSpan(at, count).ToArray();
            at += count;
            if (!TryPacketNumberOffset(datagram, out int packetNumberOffset))
            {
                continue;
            }

            byte[] plain = new byte[datagram.Length];
            if (!protector.Open(datagram, packetNumberOffset, largest: null, out _, plain, out int plainLength))
            {
                continue;
            }

            var reader = new QuicFrameReader(plain.AsSpan(0, plainLength), QuicPacketKind.Initial);
            var ranges = new QuicAckRange[QuicFrameReader.MaxAckRanges];
            while (reader.TryNext(ranges, out QuicFrame frame))
            {
                if (frame.Kind != QuicFrameKind.Crypto)
                {
                    continue;
                }

                int offset = (int)frame.Offset;
                byte[] chunk = frame.Data.ToArray();
                while (crypto.Count < offset + chunk.Length)
                {
                    crypto.Add(0);
                }

                chunk.CopyTo(CollectionsMarshal.AsSpan(crypto).Slice(offset, chunk.Length));
            }
        }

        return crypto.ToArray();
    }

    private static bool TryPacketNumberOffset(ReadOnlySpan<byte> datagram, out int packetNumberOffset)
    {
        packetNumberOffset = 0;
        if (datagram.Length < 7)
        {
            return false;
        }

        int destinationLength = datagram[5];
        int sourceIndex = 6 + destinationLength;
        if (datagram.Length <= sourceIndex)
        {
            return false;
        }

        int sourceLength = datagram[sourceIndex];
        int at = sourceIndex + 1 + sourceLength;
        if (!QuicVarInt.TryDecode(datagram[at..], out ulong token, out int tokenUsed)
            || token > (ulong)(datagram.Length - at - tokenUsed))
        {
            return false;
        }

        at += tokenUsed + (int)token;
        if (!QuicVarInt.TryDecode(datagram[at..], out _, out int lengthUsed))
        {
            return false;
        }

        packetNumberOffset = at + lengthUsed;
        return packetNumberOffset + 4 + 16 <= datagram.Length;
    }

    private static byte[] ParseCipherSuites(byte[] hello)
    {
        int at = ClientHelloBody(hello);
        at += 2 + 32;
        int session = hello[at++];
        at += session;
        int suites = (hello[at] << 8) | hello[at + 1];
        at += 2;
        return hello.AsSpan(at, suites).ToArray();
    }

    private static byte[] ParseTransportParameters(byte[] hello)
    {
        int at = ClientHelloBody(hello);
        at += 2 + 32;
        int session = hello[at++];
        at += session;
        int suites = (hello[at] << 8) | hello[at + 1];
        at += 2 + suites;
        int compression = hello[at++];
        at += compression;
        int extensions = (hello[at] << 8) | hello[at + 1];
        at += 2;
        int end = at + extensions;
        while (at + 4 <= end)
        {
            int type = (hello[at] << 8) | hello[at + 1];
            int length = (hello[at + 2] << 8) | hello[at + 3];
            at += 4;
            if (type == 0x0039)
            {
                return hello.AsSpan(at, length).ToArray();
            }

            at += length;
        }

        return [];
    }

    private static int ClientHelloBody(byte[] hello)
    {
        Assert.IsTrue(hello.Length > 4);
        Assert.AreEqual(0x01, hello[0]);
        return 4;
    }

    private static void SkipUnlessOpenSsl()
    {
        if (!QuicManagedAesGcm.IsSupported)
        {
            Assert.Inconclusive("This CPU does not have the managed AES-GCM instructions.");
        }

        OpenSslAesGcmLibrary.ResetForTest();
        if (!OpenSslAesGcmLibrary.Available)
        {
            FailWhereOpenSslIsRequired();
            Assert.Inconclusive("The system libcrypto seal path is not available.");
        }
    }

    // The managed-stack workflow installs OpenSSL. A skip there would leave the seal path unproven.
    private static void FailWhereOpenSslIsRequired()
    {
        if (OperatingSystem.IsLinux()
            && !OpenSslAesGcmLibrary.Available
            && string.Equals(Environment.GetEnvironmentVariable("TITANIUM_REQUIRE_ORACLE"), "1", StringComparison.Ordinal))
        {
            Assert.Fail("The system libcrypto seal path is required here, but it did not load.");
        }
    }

    private static void AssertSealFailsAfter(Action<OpenSslAesGcm> breakNative)
    {
        OpenSslAesGcmLibrary.ResetForTest();
        Assert.IsTrue(OpenSslAesGcmLibrary.Available);
        OpenSslAesGcmLibrary.UseNormalPointersForTest = true;
        using OpenSslAesGcm gcm = OpenSslAesGcm.TryCreate(RandomNumberGenerator.GetBytes(16))!;
        breakNative(gcm);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = [4, 5, 6, 7];
        var span = new QuicPlaintextSpan(plain, 0, plain.Length, null, 0, null);
        byte[] ciphertext = new byte[plain.Length];
        byte[] tag = new byte[16];
        Assert.IsFalse(gcm.TryEncryptSpans(nonce, MemoryMarshal.CreateReadOnlySpan(ref span, 1), ciphertext, tag, [1, 2, 3]));
        Assert.IsTrue(gcm.Failed);
        CollectionAssert.AreEqual(new byte[ciphertext.Length], ciphertext);
        CollectionAssert.AreEqual(new byte[tag.Length], tag);
        OpenSslAesGcmLibrary.ResetForTest();
    }

    private static void AssertSelfTestFallsBack(ExportOverrideLoader loader)
    {
        OpenSslAesGcmLibrary.UseLoaderForTest(loader);
        QuicManagedAesGcm.UseForTest(true);
        Assert.IsFalse(OpenSslAesGcmLibrary.Available);
        using var protector = QuicPacketProtector.FromInitial(DestinationId, client: true);
        Assert.IsFalse(protector.UsesOpenSslAead);
        AssertRoundTrip(protector);
        OpenSslAesGcmLibrary.ResetForTest();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nint ZeroCtx() => 0;

    private static nint s_realEncryptInit;

    private static int s_fakeNonceFails;

    private static void FailPacketSealsThroughFake()
    {
        s_realEncryptInit = (nint)OpenSslAesGcmLibrary.EncryptInit;
        s_fakeNonceFails = 0;
        OpenSslAesGcmLibrary.UseNormalPointersForTest = true;
        OpenSslAesGcmLibrary.EncryptInit = &FailNonceInit;
        Assert.AreEqual((nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte*, int>)&FailNonceInit, (nint)OpenSslAesGcmLibrary.EncryptInit);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FailEncryptInit(nint ctx, nint cipher, nint engine, byte* key, byte* iv) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FailNonceInit(nint ctx, nint cipher, nint engine, byte* key, byte* iv)
    {
        if (cipher == 0 && key == null && iv != null)
        {
            s_fakeNonceFails++;
            return 0;
        }

        var real = (delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte*, int>)s_realEncryptInit;
        return real(ctx, cipher, engine, key, iv);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FailEncryptUpdate(nint ctx, byte* output, int* outLength, byte* input, int length) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FailEncryptFinal(nint ctx, byte* output, int* outLength) => 0;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FailCtrl(nint ctx, int type, int arg, byte* ptr) => 0;

    private static void Drain(QuicConnectionCore core)
    {
        byte[] buffer = new byte[16384];
        while (core.PollTransmit(Now, buffer, out _) > 0)
        {
        }
    }

    private static void Pump(QuicConnectionCore left, QuicConnectionCore right) => PumpAt(left, right, Now);

    private static void PumpAt(QuicConnectionCore left, QuicConnectionCore right, DateTimeOffset now)
    {
        byte[] buffer = new byte[16384];
        for (int i = 0; i < 24; i++)
        {
            int count = left.PollTransmit(now, buffer, out PathInfo path);
            if (count > 0)
            {
                right.HandleDatagram(now, buffer.AsSpan(0, count), path);
            }

            count = right.PollTransmit(now, buffer, out path);
            if (count > 0)
            {
                left.HandleDatagram(now, buffer.AsSpan(0, count), path);
            }
        }
    }

    private static byte[] Parameters(bool client)
    {
        var parameters = new QuicTransportParameters
        {
            InitialSourceConnectionId = client ? ClientId : ServerId,
            InitialMaxData = 1 << 20,
            InitialMaxStreamDataBidiLocal = 1 << 20,
            InitialMaxStreamDataBidiRemote = 1 << 20,
            InitialMaxStreamDataUni = 1 << 20,
            InitialMaxStreamsBidi = 16,
            InitialMaxStreamsUni = 16,
        };
        if (!client)
        {
            parameters.OriginalDestinationConnectionId = ServerId;
        }

        byte[] buffer = new byte[512];
        int written = QuicTransportParametersCodec.Write(parameters, buffer);
        Assert.IsTrue(written > 0);
        return buffer[..written];
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private enum FlightMode
    {
        Default,
        SwitchedOff,
        Missing,
    }

    private sealed record FirstFlight(byte[] Datagrams, byte[] ClientHello, byte[] CipherSuites, byte[] TransportParameters);

    private sealed class CounterEntropy : IEntropySource
    {
        private byte _next = 1;

        public void Fill(Span<byte> destination)
        {
            for (int i = 0; i < destination.Length; i++)
            {
                destination[i] = _next++;
            }
        }
    }

    private sealed class FixedFipsProbe : IFipsProbe
    {
        public bool IsWindows => OperatingSystem.IsWindows();

        public bool IsLinux => !OperatingSystem.IsWindows();

        public bool IsMacOs => false;

        public int? WindowsEnabled => 1;

        public string? LinuxFile => "1\n";
    }

    private sealed unsafe class FakeLoader : IOpenSslLibraryLoader
    {
        public bool Load { get; init; }

        public string? Missing { get; init; }

        public uint Version { get; init; } = 0x30000000;

        private static uint s_version = 0x30000000;

        public bool TryLoad(string name, out nint handle)
        {
            s_version = Version;
            handle = Load ? 1 : 0;
            return Load;
        }

        public bool TryGetExport(nint handle, string name, out nint export)
        {
            export = 0;
            if (Missing is not null && string.Equals(Missing, name, StringComparison.Ordinal))
            {
                return false;
            }

            if (string.Equals(name, "OpenSSL_version_num", StringComparison.Ordinal))
            {
                export = (nint)(delegate* unmanaged[Cdecl]<uint>)&VersionNum;
                return true;
            }

            export = 1;
            return true;
        }

        public void Free(nint handle)
        {
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static uint VersionNum() => s_version;
    }

    private sealed unsafe class ExportOverrideLoader : IOpenSslLibraryLoader
    {
        private readonly NativeOpenSslLibraryLoader _inner = new();

        public bool ZeroCtx { get; init; }

        public bool FailInit { get; init; }

        public bool FailFinal { get; init; }

        public bool FailGetTag { get; init; }

        public bool TryLoad(string name, out nint handle) => _inner.TryLoad(name, out handle);

        public unsafe bool TryGetExport(nint handle, string name, out nint export)
        {
            if (ZeroCtx && string.Equals(name, "EVP_CIPHER_CTX_new", StringComparison.Ordinal))
            {
                export = (nint)(delegate* unmanaged[Cdecl]<nint>)&ZeroCtxExport;
                return true;
            }

            if (FailInit && string.Equals(name, "EVP_EncryptInit_ex", StringComparison.Ordinal))
            {
                export = (nint)(delegate* unmanaged[Cdecl]<nint, nint, nint, byte*, byte*, int>)&FailInitExport;
                return true;
            }

            if (FailFinal && string.Equals(name, "EVP_EncryptFinal_ex", StringComparison.Ordinal))
            {
                export = (nint)(delegate* unmanaged[Cdecl]<nint, byte*, int*, int>)&FailFinalExport;
                return true;
            }

            if (FailGetTag && string.Equals(name, "EVP_CIPHER_CTX_ctrl", StringComparison.Ordinal))
            {
                if (!_inner.TryGetExport(handle, name, out nint real) || real == 0)
                {
                    export = 0;
                    return false;
                }

                s_realCtrl = real;
                export = (nint)(delegate* unmanaged[Cdecl]<nint, int, int, byte*, int>)&CtrlExport;
                return true;
            }

            return _inner.TryGetExport(handle, name, out export);
        }

        public void Free(nint handle) => _inner.Free(handle);

        private static nint s_realCtrl;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static nint ZeroCtxExport() => 0;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int FailInitExport(nint ctx, nint cipher, nint engine, byte* key, byte* iv) => 0;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int FailFinalExport(nint ctx, byte* output, int* outLength) => 0;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int CtrlExport(nint ctx, int type, int arg, byte* ptr)
        {
            if (type == OpenSslAesGcmLibrary.CtrlAeadGetTag)
            {
                return 0;
            }

            var real = (delegate* unmanaged[Cdecl]<nint, int, int, byte*, int>)s_realCtrl;
            return real(ctx, type, arg, ptr);
        }
    }

    private sealed class ThrowingLoader : IOpenSslLibraryLoader
    {
        public bool TryLoad(string name, out nint handle) => throw new InvalidOperationException("loader");

        public bool TryGetExport(nint handle, string name, out nint export)
        {
            export = 0;
            throw new InvalidOperationException("export");
        }

        public void Free(nint handle)
        {
        }
    }
}
