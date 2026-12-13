using System;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;
using Titanium.Quic;
using ArmAdvSimd = System.Runtime.Intrinsics.Arm.AdvSimd;
using ArmAes = System.Runtime.Intrinsics.Arm.Aes;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;
using X86Pclmulqdq = System.Runtime.Intrinsics.X86.Pclmulqdq;
using X86Sse2 = System.Runtime.Intrinsics.X86.Sse2;

namespace Titanium.Managed.Benchmarks;

/// <summary>
/// <c>probe gcm-micro</c>: the AEAD alone, in a plain Release console host (no test runner, no coverage collector). It builds the managed cipher and the
/// platform <see cref="AesGcm"/> directly and times Decrypt and Encrypt of a 1440-byte payload with 21 bytes of associated data, alternating the two
/// implementations on every pass. <c>Titanium.Quic</c> exposes its internals to this project, so nothing is made public for it.
/// </summary>
internal static class GcmMicroProbe
{
    private const int Iterations = 200_000;

    private const int Passes = 3;

    private const int PayloadBytes = 1440;

    private const int AadBytes = 21;

    private const int WarmupMilliseconds = 400;

    public static void Run()
    {
        Console.WriteLine($"gcm-micro intrinsics X86Aes.IsSupported={X86Aes.IsSupported} X86Pclmulqdq.IsSupported={X86Pclmulqdq.IsSupported} X86Sse2.IsSupported={X86Sse2.IsSupported} ArmAes.IsSupported={ArmAes.IsSupported} ArmAdvSimd.IsSupported={ArmAdvSimd.IsSupported} QuicManagedAesGcm.IsSupported={QuicManagedAesGcm.IsSupported}");
        Console.WriteLine($"gcm-micro host os={Environment.OSVersion} arch={System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} runtime={Environment.Version} processors={Environment.ProcessorCount} TITANIUM_MANAGED_AESGCM={(Environment.GetEnvironmentVariable("TITANIUM_MANAGED_AESGCM") ?? "(unset)")}");
        Console.WriteLine($"gcm-micro env DOTNET_TieredCompilation={(Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "(unset)")} DOTNET_ReadyToRun={(Environment.GetEnvironmentVariable("DOTNET_ReadyToRun") ?? "(unset)")} DOTNET_TieredPGO={(Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ?? "(unset)")} coverage-profiler={(Environment.GetEnvironmentVariable("COR_ENABLE_PROFILING") ?? Environment.GetEnvironmentVariable("CORECLR_ENABLE_PROFILING") ?? "(none)")}");

        byte[] secret = new byte[32];
        new Random(5).NextBytes(secret);
        using (QuicPacketProtector fresh = QuicPacketProtector.FromSecret(secret, QuicProtection.Initial))
        {
            Console.WriteLine($"gcm-micro policy fresh-protector-cipher={(fresh.UsesManagedAead ? "QuicManagedAesGcm" : "System.Security.Cryptography.AesGcm")} policy-enabled={QuicManagedAesGcm.Enabled}");
        }

        if (!QuicManagedAesGcm.IsSupported)
        {
            Console.WriteLine("gcm-micro skipped: QuicManagedAesGcm.IsSupported is False on this CPU.");
            return;
        }

        byte[] key = new byte[16];
        byte[] nonce = new byte[12];
        byte[] aad = new byte[AadBytes];
        byte[] plain = new byte[PayloadBytes];
        var random = new Random(11);
        random.NextBytes(key);
        random.NextBytes(nonce);
        random.NextBytes(aad);
        random.NextBytes(plain);

        using var platform = new AesGcm(key, 16);
        using QuicManagedAesGcm managed = QuicManagedAesGcm.Create(key);

        // Both implementations must agree before a time means anything.
        byte[] cipherP = new byte[PayloadBytes];
        byte[] tagP = new byte[16];
        platform.Encrypt(nonce, plain, cipherP, tagP, aad);
        byte[] cipherM = new byte[PayloadBytes];
        byte[] tagM = new byte[16];
        managed.Encrypt(nonce, plain, cipherM, tagM, aad);
        if (!cipherP.AsSpan().SequenceEqual(cipherM) || !tagP.AsSpan().SequenceEqual(tagM))
        {
            Console.WriteLine("gcm-micro FAILED: the two ciphers disagree on the sealed bytes.");
            return;
        }

        byte[] outP = new byte[PayloadBytes];
        byte[] outM = new byte[PayloadBytes];
        platform.Decrypt(nonce, cipherP, tagP, outP, aad);
        if (!managed.Decrypt(nonce, cipherP, tagP, outM, aad) || !outP.AsSpan().SequenceEqual(plain) || !outM.AsSpan().SequenceEqual(plain))
        {
            Console.WriteLine("gcm-micro FAILED: the two ciphers disagree on the opened bytes.");
            return;
        }

        Console.WriteLine($"gcm-micro payload={PayloadBytes} aad={AadBytes} iterations={Iterations} passes={Passes} (the two ciphers agree on sealed and opened bytes)");

        byte[] sink = new byte[PayloadBytes];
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

    // Microseconds per operation over Iterations calls.
    private static double TimeDecrypt(QuicManagedAesGcm cipher, byte[] nonce, byte[] ciphertext, byte[] tag, byte[] output, byte[] aad)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < Iterations; i++)
        {
            if (!cipher.Decrypt(nonce, ciphertext, tag, output, aad))
            {
                throw new CryptographicException("managed decrypt failed");
            }
        }

        watch.Stop();
        return watch.Elapsed.TotalMicroseconds / Iterations;
    }

    private static double TimeDecrypt(AesGcm cipher, byte[] nonce, byte[] ciphertext, byte[] tag, byte[] output, byte[] aad)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < Iterations; i++)
        {
            cipher.Decrypt(nonce, ciphertext, tag, output, aad);
        }

        watch.Stop();
        return watch.Elapsed.TotalMicroseconds / Iterations;
    }

    private static double TimeEncrypt(QuicManagedAesGcm cipher, byte[] nonce, byte[] plaintext, byte[] output, byte[] tag, byte[] aad)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < Iterations; i++)
        {
            cipher.Encrypt(nonce, plaintext, output, tag, aad);
        }

        watch.Stop();
        return watch.Elapsed.TotalMicroseconds / Iterations;
    }

    private static double TimeEncrypt(AesGcm cipher, byte[] nonce, byte[] plaintext, byte[] output, byte[] tag, byte[] aad)
    {
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < Iterations; i++)
        {
            cipher.Encrypt(nonce, plaintext, output, tag, aad);
        }

        watch.Stop();
        return watch.Elapsed.TotalMicroseconds / Iterations;
    }

    private static double Median(double[] values)
    {
        double[] copy = (double[])values.Clone();
        Array.Sort(copy);
        return copy[copy.Length / 2];
    }
}
