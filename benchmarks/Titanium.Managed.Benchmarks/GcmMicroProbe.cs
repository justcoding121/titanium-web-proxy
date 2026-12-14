using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Titanium.Quic;
using Titanium.Tls;
using ArmAdvSimd = System.Runtime.Intrinsics.Arm.AdvSimd;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;
using X86Pclmulqdq = System.Runtime.Intrinsics.X86.Pclmulqdq;
using X86Sse2 = System.Runtime.Intrinsics.X86.Sse2;

namespace Titanium.Managed.Benchmarks;

/// <summary>
/// <c>probe gcm-micro [payload-bytes ...]</c>: the AEAD alone, in a plain Release console host (no test runner, no coverage collector). It builds the
/// managed cipher and the platform <see cref="AesGcm"/> directly and times Decrypt and Encrypt of each payload size with 21 bytes of associated data,
/// alternating the two implementations on every pass. It then reports the bytes the managed path allocates per call and the resident set, so a change
/// that trades time for allocations shows up in the same run. <c>Titanium.Quic</c> exposes its internals to this project, so nothing is made public for it.
/// </summary>
internal static class GcmMicroProbe
{
    private const int Passes = 3;

    private const int DefaultPayloadBytes = 1440;

    private const int AadBytes = 21;

    private const int WarmupMilliseconds = 400;

    // Per-size iteration count, set before each size is measured: a 64 KiB record costs far more per call than a 1.4 KiB datagram, and the same
    // count would either take minutes or measure the timer.
    private static int _iterations = 200_000;

    public static void Run(string[] args)
    {
        int[] sizes = ParseSizes(args);
        for (int i = 0; i < sizes.Length; i++)
        {
            if (i > 0)
            {
                Console.WriteLine();
            }

            RunPayload(sizes[i]);
        }
    }

    private static int[] ParseSizes(string[] args)
    {
        if (args.Length == 0)
        {
            return [DefaultPayloadBytes];
        }

        var sizes = new int[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            if (!int.TryParse(args[i], out int size) || size < 0)
            {
                Console.WriteLine($"gcm-micro: '{args[i]}' is not a payload size in bytes.");
                return [DefaultPayloadBytes];
            }

            sizes[i] = size;
        }

        return sizes;
    }

    private static void RunPayload(int payloadLength)
    {
        _iterations = payloadLength >= (32 * 1024) ? 20_000 : payloadLength >= 4096 ? 100_000 : 200_000;

        Console.WriteLine($"gcm-micro intrinsics X86Aes.IsSupported={X86Aes.IsSupported} X86Pclmulqdq.IsSupported={X86Pclmulqdq.IsSupported} X86Sse2.IsSupported={X86Sse2.IsSupported} ArmAes.IsSupported={ArmAes.IsSupported} ArmAdvSimd.IsSupported={ArmAdvSimd.IsSupported} ManagedAesGcm.IsSupported={ManagedAesGcm.IsSupported}");
        Console.WriteLine($"gcm-micro host os={Environment.OSVersion} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} runtime={Environment.Version} processors={Environment.ProcessorCount} TITANIUM_MANAGED_AESGCM={(Environment.GetEnvironmentVariable("TITANIUM_MANAGED_AESGCM") ?? "(unset)")}");
        Console.WriteLine($"gcm-micro env DOTNET_TieredCompilation={(Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "(unset)")} DOTNET_ReadyToRun={(Environment.GetEnvironmentVariable("DOTNET_ReadyToRun") ?? "(unset)")} DOTNET_TieredPGO={(Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ?? "(unset)")} coverage-profiler={(Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") ?? Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") ?? "(none)")}");

        byte[] secret = new byte[32];
        new Random(5).NextBytes(secret);
        using (QuicPacketProtector fresh = QuicPacketProtector.FromSecret(secret, QuicProtection.Initial))
        {
            Console.WriteLine($"gcm-micro policy fresh-protector-cipher={(fresh.UsesManagedAead ? "ManagedAesGcm" : "System.Security.Cryptography.AesGcm")} policy-enabled={ManagedAesGcm.Enabled}");
        }

        if (!ManagedAesGcm.IsSupported)
        {
            Console.WriteLine("gcm-micro skipped: ManagedAesGcm.IsSupported is False on this CPU.");
            return;
        }

        byte[] key = new byte[16];
        byte[] nonce = new byte[12];
        byte[] aad = new byte[AadBytes];
        byte[] plain = new byte[payloadLength];
        var random = new Random(11);
        random.NextBytes(key);
        random.NextBytes(nonce);
        random.NextBytes(aad);
        random.NextBytes(plain);

        using var platform = new AesGcm(key, 16);
        using ManagedAesGcm managed = ManagedAesGcm.Create(key);

        // Both implementations must agree before a time means anything.
        byte[] cipherP = new byte[payloadLength];
        byte[] tagP = new byte[16];
        platform.Encrypt(nonce, plain, cipherP, tagP, aad);
        byte[] cipherM = new byte[payloadLength];
        byte[] tagM = new byte[16];
        managed.Encrypt(nonce, plain, cipherM, tagM, aad);
        if (!cipherP.AsSpan().SequenceEqual(cipherM) || !tagP.AsSpan().SequenceEqual(tagM))
        {
            Console.WriteLine("gcm-micro FAILED: the two ciphers disagree on the sealed bytes.");
            return;
        }

        byte[] outP = new byte[payloadLength];
        byte[] outM = new byte[payloadLength];
        platform.Decrypt(nonce, cipherP, tagP, outP, aad);
        if (!managed.Decrypt(nonce, cipherP, tagP, outM, aad) || !outP.AsSpan().SequenceEqual(plain) || !outM.AsSpan().SequenceEqual(plain))
        {
            Console.WriteLine("gcm-micro FAILED: the two ciphers disagree on the opened bytes.");
            return;
        }

        Console.WriteLine($"gcm-micro payload={payloadLength} aad={AadBytes} iterations={_iterations} passes={Passes} (the two ciphers agree on sealed and opened bytes)");

        byte[] sink = new byte[payloadLength];
        byte[] tagSink = new byte[16];

        // Warm both until the tier-1 code is in, so a pass measures the steady state, not the first calls.
        Warm(() => platform.Decrypt(nonce, cipherP, tagP, sink, aad));
        Warm(() => managed.Decrypt(nonce, cipherP, tagP, sink, aad));
        Warm(() => platform.Encrypt(nonce, plain, sink, tagSink, aad));
        Warm(() => managed.Encrypt(nonce, plain, sink, tagSink, aad));

        var decryptManaged = new double[Passes];
        var decryptPlatform = new double[Passes];
        var encryptManaged = new double[Passes];
        var encryptPlatform = new double[Passes];
        for (int pass = 0; pass < Passes; pass++)
        {
            // Alternate which implementation goes first so neither always gets the cooler or the warmer CPU.
            bool managedFirst = pass % 2 == 0;
            for (int turn = 0; turn < 2; turn++)
            {
                bool runManaged = managedFirst == (turn == 0);
                if (runManaged)
                {
                    decryptManaged[pass] = TimeDecrypt(managed, nonce, cipherP, tagP, sink, aad);
                    encryptManaged[pass] = TimeEncrypt(managed, nonce, plain, sink, tagSink, aad);
                }
                else
                {
                    decryptPlatform[pass] = TimeDecrypt(platform, nonce, cipherP, tagP, sink, aad);
                    encryptPlatform[pass] = TimeEncrypt(platform, nonce, plain, sink, tagSink, aad);
                }
            }
        }

        for (int pass = 0; pass < Passes; pass++)
        {
            Console.WriteLine(
                $"gcm-micro pass={pass + 1} first={(pass % 2 == 0 ? "managed" : "platform")} "
                + $"decrypt-managed-us={decryptManaged[pass]:F3} decrypt-platform-us={decryptPlatform[pass]:F3} decrypt-ratio-managed/platform={decryptManaged[pass] / decryptPlatform[pass]:F2} "
                + $"encrypt-managed-us={encryptManaged[pass]:F3} encrypt-platform-us={encryptPlatform[pass]:F3} encrypt-ratio-managed/platform={encryptManaged[pass] / encryptPlatform[pass]:F2}");
        }

        double dm = Median(decryptManaged);
        double dp = Median(decryptPlatform);
        double em = Median(encryptManaged);
        double ep = Median(encryptPlatform);
        Console.WriteLine($"gcm-micro median decrypt managed-us={dm:F3} platform-us={dp:F3} ratio-managed/platform={dm / dp:F2}");
        Console.WriteLine($"gcm-micro median encrypt managed-us={em:F3} platform-us={ep:F3} ratio-managed/platform={em / ep:F2}");
        Console.WriteLine($"gcm-micro managed-MBps decrypt={payloadLength / dm:F1} encrypt={payloadLength / em:F1} platform-MBps decrypt={payloadLength / dp:F1} encrypt={payloadLength / ep:F1}");

        // A pooled-allocation reading of the managed path alone. Both ciphers write into the caller's buffers, so anything above zero here is a
        // per-call allocation that a bulk transfer would pay for on every record.
        ReportAllocations(managed, platform, nonce, cipherP, tagP, sink, plain, tagSink, aad);

        // The shape the TLS record path actually runs: the managed cipher encrypts the caller's span plus a trailer straight into the
        // destination, so it never copies. The platform cipher has no trailer form, so it needs the plaintext and trailer moved into the
        // destination first. Comparing the two end to end is what decides a size-based dispatch, not the bare cipher times above.
        ReportTrailerShape(managed, platform, nonce, plain, aad);
    }

    private static void ReportTrailerShape(ManagedAesGcm managed, AesGcm platform, byte[] nonce, byte[] plain, byte[] aad)
    {
        const byte trailer = 0x17;
        int inner = plain.Length + 1;
        byte[] managedOut = new byte[inner];
        byte[] managedTag = new byte[16];
        byte[] platformOut = new byte[inner];
        byte[] platformTag = new byte[16];

        managed.EncryptWithTrailer(nonce, plain, trailer, 0, managedOut, managedTag, aad);
        plain.CopyTo(platformOut, 0);
        platformOut[plain.Length] = trailer;
        platform.Encrypt(nonce, platformOut, platformOut, platformTag, aad);
        if (!managedOut.AsSpan().SequenceEqual(platformOut) || !managedTag.AsSpan().SequenceEqual(platformTag))
        {
            Console.WriteLine("gcm-micro FAILED: the trailer shape disagrees between the two ciphers.");
            return;
        }

        int iterations = Math.Min(_iterations, 50_000);
        for (int warm = 0; warm < 2000; warm++)
        {
            managed.EncryptWithTrailer(nonce, plain, trailer, 0, managedOut, managedTag, aad);
            plain.CopyTo(platformOut, 0);
            platformOut[plain.Length] = trailer;
            platform.Encrypt(nonce, platformOut, platformOut, platformTag, aad);
        }

        var watch = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            managed.EncryptWithTrailer(nonce, plain, trailer, 0, managedOut, managedTag, aad);
        }

        watch.Stop();
        double managedUs = watch.Elapsed.TotalMicroseconds / iterations;

        watch.Restart();
        for (int i = 0; i < iterations; i++)
        {
            plain.CopyTo(platformOut, 0);
            platformOut[plain.Length] = trailer;
            platform.Encrypt(nonce, platformOut, platformOut, platformTag, aad);
        }

        watch.Stop();
        double platformUs = watch.Elapsed.TotalMicroseconds / iterations;
        Console.WriteLine(
            $"gcm-micro record-shape managed-trailer-us={managedUs:F3} platform-copy-then-encrypt-us={platformUs:F3} "
            + $"ratio-managed/platform={managedUs / platformUs:F2} faster={(managedUs <= platformUs ? "managed" : "platform")}");
    }

    private static void ReportAllocations(
        ManagedAesGcm managed,
        AesGcm platform,
        byte[] nonce,
        byte[] ciphertext,
        byte[] tag,
        byte[] output,
        byte[] plaintext,
        byte[] tagSink,
        byte[] aad)
    {
        int iterations = Math.Min(_iterations, 50_000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            _ = managed.Decrypt(nonce, ciphertext, tag, output, aad);
        }

        long decryptBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            managed.Encrypt(nonce, plaintext, output, tagSink, aad);
        }

        long encryptBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        // The same reading for the platform cipher. A platform call that allocates cannot be dropped into a bulk relay just because it is faster.
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            platform.Decrypt(nonce, ciphertext, tag, output, aad);
        }

        long platformDecryptBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            platform.Encrypt(nonce, plaintext, output, tagSink, aad);
        }

        long platformEncryptBytes = GC.GetAllocatedBytesForCurrentThread() - before;

        double rss = CurrentResidentBytes();
        Console.WriteLine(
            $"gcm-micro managed-alloc decrypt-bytes-per-op={(double)decryptBytes / iterations:F3} encrypt-bytes-per-op={(double)encryptBytes / iterations:F3} "
            + $"platform-alloc decrypt-bytes-per-op={(double)platformDecryptBytes / iterations:F3} encrypt-bytes-per-op={(double)platformEncryptBytes / iterations:F3} "
            + $"rss-mb={(rss > 0 ? rss.ToString("F1") : "n/a")} gen0={GC.CollectionCount(0)} gen1={GC.CollectionCount(1)} gen2={GC.CollectionCount(2)}");
    }

    // Resident set from /proc/self/statm, which reports pages, in MiB. Zero when the file is not there, so the line prints n/a off Linux rather than a guess.
    private static double CurrentResidentBytes()
    {
        try
        {
            if (!File.Exists("/proc/self/statm"))
            {
                return 0;
            }

            string[] fields = File.ReadAllText("/proc/self/statm").Split(' ');
            return long.Parse(fields[1]) * Environment.SystemPageSize / 1048576.0;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (FormatException)
        {
            return 0;
        }
    }

    private static void Warm(Action action)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < WarmupMilliseconds)
        {
            for (int i = 0; i < 1000; i++)
            {
                action();
            }
        }

        // Give the background tier-up a moment, then run again so the promoted code is what the pass sees.
        Thread.Sleep(150);
        for (int i = 0; i < 5000; i++)
        {
            action();
        }
    }

    // Microseconds per operation over the iteration count.
    private static double TimeDecrypt(ManagedAesGcm cipher, byte[] nonce, byte[] ciphertext, byte[] tag, byte[] output, byte[] aad)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < _iterations; i++)
        {
            if (!cipher.Decrypt(nonce, ciphertext, tag, output, aad))
            {
                throw new CryptographicException("managed decrypt failed");
            }
        }

        watch.Stop();
        return watch.Elapsed.TotalMicroseconds / _iterations;
    }

    private static double TimeDecrypt(AesGcm cipher, byte[] nonce, byte[] ciphertext, byte[] tag, byte[] output, byte[] aad)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < _iterations; i++)
        {
            cipher.Decrypt(nonce, ciphertext, tag, output, aad);
        }

        watch.Stop();
        return watch.Elapsed.TotalMicroseconds / _iterations;
    }

    private static double TimeEncrypt(ManagedAesGcm cipher, byte[] nonce, byte[] plaintext, byte[] output, byte[] tag, byte[] aad)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < _iterations; i++)
        {
            cipher.Encrypt(nonce, plaintext, output, tag, aad);
        }

        watch.Stop();
        return watch.Elapsed.TotalMicroseconds / _iterations;
    }

    private static double TimeEncrypt(AesGcm cipher, byte[] nonce, byte[] plaintext, byte[] output, byte[] tag, byte[] aad)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < _iterations; i++)
        {
            cipher.Encrypt(nonce, plaintext, output, tag, aad);
        }

        watch.Stop();
        return watch.Elapsed.TotalMicroseconds / _iterations;
    }

    private static double Median(double[] values)
    {
        double[] copy = (double[])values.Clone();
        Array.Sort(copy);
        return copy[copy.Length / 2];
    }
}
