using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

/// <summary>
///     The hybrid group splits its ML-KEM work across two implementations: key generation stays in
///     managed code, while encapsulation and decapsulation run on the platform when it exists. These
///     cases pin the property that split relies on — key material is interchangeable between the two
///     implementations in both directions — plus the refusal parity a fast path must not lose.
/// </summary>
[TestClass]
public sealed class HybridPlatformOperationsTests
{
    /// <summary>Both halves of a hybrid share must interoperate across implementations in either role.</summary>
    [TestMethod]
    public void PlatformOperationsAgreeWithManagedKeyGeneration()
    {
        if (!MLKem.IsSupported)
        {
            Assert.Inconclusive("ML-KEM is not available on this runtime.");
            return;
        }

        var group = new HybridKeyExchange(forceManaged: true, platformOperations: true);
        using IPrivateKeyShare client = group.GenerateKeyShare(new SystemEntropy());
        byte[] clientShare = new byte[group.PublicKeyLength];
        client.WritePublicKey(clientShare);

        byte[] serverShare = new byte[HybridKeyExchange.ServerShareLength];
        byte[] serverSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(group.TryEncapsulate(clientShare, new SystemEntropy(), serverShare, serverSecret,
            out int serverWritten, out int secretWritten));
        Assert.AreEqual(HybridKeyExchange.ServerShareLength, serverWritten);
        Assert.AreEqual(group.SharedSecretLength, secretWritten);

        byte[] clientSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(client.TryComputeSharedSecret(serverShare, clientSecret, out int clientWritten));
        Assert.AreEqual(clientSecret.Length, clientWritten);
        Assert.IsTrue(clientSecret.AsSpan().SequenceEqual(serverSecret),
            "the hybrid secret must not depend on which implementation ran encapsulate or decapsulate");
        Assert.IsTrue(serverSecret.AsSpan().IndexOfAnyExcept((byte)0) >= 0,
            "the derived secret must not be all zeroes");
    }

    /// <summary>The fast path must accept a share the all-managed group accepts, byte for byte.</summary>
    [TestMethod]
    public void PlatformOperationsMatchTheAllManagedGroup()
    {
        if (!MLKem.IsSupported)
        {
            Assert.Inconclusive("ML-KEM is not available on this runtime.");
            return;
        }

        var managed = new HybridKeyExchange(forceManaged: true);
        var split = new HybridKeyExchange(forceManaged: true, platformOperations: true);
        Assert.AreEqual(managed.PublicKeyLength, split.PublicKeyLength);
        Assert.AreEqual(managed.SharedSecretLength, split.SharedSecretLength);

        using IPrivateKeyShare client = managed.GenerateKeyShare(new SystemEntropy());
        byte[] clientShare = new byte[managed.PublicKeyLength];
        client.WritePublicKey(clientShare);

        byte[] splitShare = new byte[HybridKeyExchange.ServerShareLength];
        byte[] splitSecret = new byte[split.SharedSecretLength];
        Assert.IsTrue(split.TryEncapsulate(clientShare, new SystemEntropy(), splitShare, splitSecret,
            out _, out _));

        byte[] managedSecret = new byte[managed.SharedSecretLength];
        Assert.IsTrue(client.TryComputeSharedSecret(splitShare, managedSecret, out _));
        Assert.IsTrue(managedSecret.AsSpan().SequenceEqual(splitSecret));
    }

    /// <summary>A share of the wrong length is refused before either implementation is reached.</summary>
    [TestMethod]
    public void PlatformOperationsRefuseAMissizedShare()
    {
        var split = new HybridKeyExchange(forceManaged: true, platformOperations: true);
        byte[] shortShare = new byte[HybridKeyExchange.ClientShareLength - 1];
        Assert.IsFalse(split.TryEncapsulate(shortShare, new SystemEntropy(),
            new byte[HybridKeyExchange.ServerShareLength], new byte[HybridKeyExchange.SharedLength],
            out int serverWritten, out int secretWritten));
        Assert.AreEqual(0, serverWritten);
        Assert.AreEqual(0, secretWritten);

        byte[] longShare = new byte[HybridKeyExchange.ClientShareLength + 1];
        Assert.IsFalse(split.TryEncapsulate(longShare, new SystemEntropy(),
            new byte[HybridKeyExchange.ServerShareLength], new byte[HybridKeyExchange.SharedLength],
            out _, out _));

        byte[] exactShare = new byte[HybridKeyExchange.ClientShareLength];
        Assert.IsFalse(split.TryEncapsulate(exactShare, new SystemEntropy(),
            new byte[HybridKeyExchange.ServerShareLength - 1], new byte[HybridKeyExchange.SharedLength],
            out _, out _), "a short server share must be refused");
        Assert.IsFalse(split.TryEncapsulate(exactShare, new SystemEntropy(),
            new byte[HybridKeyExchange.ServerShareLength], new byte[HybridKeyExchange.SharedLength - 1],
            out _, out _), "a short secret buffer must be refused");
    }

    /// <summary>
    ///     FIPS 203 requires the encapsulation key's coefficients to be reduced modulo q. The platform
    ///     importer refuses the same non-canonical key the managed encoder does, which is what makes
    ///     routing encapsulation to it safe.
    /// </summary>
    [TestMethod]
    public void PlatformOperationsRefuseANonCanonicalEncapsulationKey()
    {
        if (!MLKem.IsSupported)
        {
            Assert.Inconclusive("ML-KEM is not available on this runtime.");
            return;
        }

        var split = new HybridKeyExchange(forceManaged: true, platformOperations: true);
        byte[] share = new byte[HybridKeyExchange.ClientShareLength];
        for (int offset = 0; offset + 1 < HybridKeyExchange.EncapsulationKeyLength; offset += 6)
        {
            share[offset] = 0xFF;
            share[offset + 1] = 0xFF;
        }

        Assert.IsFalse(split.TryEncapsulate(share, new SystemEntropy(),
            new byte[HybridKeyExchange.ServerShareLength], new byte[HybridKeyExchange.SharedLength],
            out int serverWritten, out int secretWritten),
            "coefficients at or above q must be refused");
        Assert.AreEqual(0, serverWritten);
        Assert.AreEqual(0, secretWritten);
    }

    /// <summary>The all-managed group stays available where the platform has no ML-KEM.</summary>
    [TestMethod]
    public void TheManagedOnlyGroupStillWorksWithoutPlatformOperations()
    {
        var group = new HybridKeyExchange(forceManaged: true);
        using IPrivateKeyShare client = group.GenerateKeyShare(new SystemEntropy());
        byte[] clientShare = new byte[group.PublicKeyLength];
        client.WritePublicKey(clientShare);
        byte[] serverShare = new byte[HybridKeyExchange.ServerShareLength];
        byte[] serverSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(group.TryEncapsulate(clientShare, new SystemEntropy(), serverShare, serverSecret,
            out _, out _));
        byte[] clientSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(client.TryComputeSharedSecret(serverShare, clientSecret, out _));
        Assert.IsTrue(clientSecret.AsSpan().SequenceEqual(serverSecret));
    }

    /// <summary>
    ///     The shipped factory takes the split path for the hybrid group, so the server-side
    ///     encapsulation cost is the platform one rather than the managed one.
    /// </summary>
    [TestMethod]
    public void TheFactoryHybridGroupNegotiatesTheHybridShare()
    {
        IKeyExchangeGroup group = KeyExchangeGroups.Create(NamedGroup.X25519MlKem768);
        Assert.AreEqual(NamedGroup.X25519MlKem768, group.Group);
        Assert.AreEqual(HybridKeyExchange.ClientShareLength, group.PublicKeyLength);
        Assert.AreEqual(HybridKeyExchange.SharedLength, group.SharedSecretLength);

        using IPrivateKeyShare client = group.GenerateKeyShare(new SystemEntropy());
        byte[] clientShare = new byte[group.PublicKeyLength];
        client.WritePublicKey(clientShare);
        Assert.IsTrue(clientShare.AsSpan(0, HybridKeyExchange.EncapsulationKeyLength)
            .IndexOfAnyExcept((byte)0) >= 0, "the ML-KEM half of the share must carry an encapsulation key");

        byte[] serverShare = new byte[HybridKeyExchange.ServerShareLength];
        byte[] serverSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(group.TryEncapsulate(clientShare, new SystemEntropy(), serverShare, serverSecret,
            out _, out _));
        byte[] clientSecret = new byte[group.SharedSecretLength];
        Assert.IsTrue(client.TryComputeSharedSecret(serverShare, clientSecret, out _));
        Assert.IsTrue(clientSecret.AsSpan().SequenceEqual(serverSecret));
    }

    /// <summary>
    ///     The platform path imports a native key handle per operation. Every one has to be released:
    ///     a leaked handle holds a file descriptor and native memory for the life of the process,
    ///     which is exactly the creep that made managed key generation the default. Repeated round
    ///     trips must therefore leave the descriptor set unchanged. The set is process-wide, so this
    ///     test does not run beside another test that opens a descriptor of its own.
    /// </summary>
    [TestMethod]
    [Timeout(180000)]
    [DoNotParallelize]
    public void RepeatedPlatformOperationsReleaseEveryNativeHandle()
    {
        if (!MLKem.IsSupported || !DescriptorLedger.IsSupported)
        {
            Assert.Inconclusive("Descriptor accounting needs Linux and a platform ML-KEM.");
            return;
        }

        var group = new HybridKeyExchange(forceManaged: true, platformOperations: true);
        byte[] clientShare = new byte[group.PublicKeyLength];
        byte[] serverShare = new byte[HybridKeyExchange.ServerShareLength];
        byte[] serverSecret = new byte[group.SharedSecretLength];

        using IPrivateKeyShare client = group.GenerateKeyShare(new SystemEntropy());
        client.WritePublicKey(clientShare);

        void RoundTrip()
        {
            Assert.IsTrue(group.TryEncapsulate(clientShare, new SystemEntropy(), serverShare, serverSecret,
                out _, out _));
            Assert.IsTrue(client.TryComputeSharedSecret(serverShare, serverSecret, out _));
        }

        // /proc/self/fd is process-wide, so one-time runtime costs can land inside the measured window.
        // The console self-pipe pair is created lazily on the first console interaction, and the
        // provider has its own setup, so warm the console and take the baseline after both.
        WarmConsole();
        for (int i = 0; i < 25; i++)
        {
            RoundTrip();
        }

        string[] descriptorsBefore = DescriptorLedger.Capture();
        const int iterations = 400;
        for (int i = 0; i < iterations; i++)
        {
            RoundTrip();
        }

        // A raw count would fail on an assembly the runtime maps here for the first time: that adds
        // two descriptors that stay for the life of the process and belong to the runtime, not to
        // these round trips. The ledger ignores only those and reports every other addition with the
        // target it resolves to, so a real leak names itself.
        IReadOnlyList<string> added = DescriptorLedger.Added(descriptorsBefore, DescriptorLedger.Capture());
        Assert.AreEqual(0, added.Count,
            $"{iterations} platform round trips must not hold a single extra descriptor; added: {Describe(added)}");
    }

    /// <summary>Renders added descriptors for an assertion message, naming the descriptor kind.</summary>
    private static string Describe(IReadOnlyList<string> added)
    {
        if (added.Count == 0)
        {
            return "none";
        }

        var text = new System.Text.StringBuilder();
        for (int i = 0; i < added.Count; i++)
        {
            if (i > 0)
            {
                text.Append("; ");
            }

            string entry = added[i];
            int at = entry.IndexOf("=>", StringComparison.Ordinal);
            string target = at < 0 ? entry : entry.Substring(at + 2);
            text.Append(entry).Append(" (").Append(DescribeKind(target)).Append(')');
        }

        return text.ToString();
    }

    /// <summary>Classifies a descriptor target so an assertion failure states what leaked.</summary>
    private static string DescribeKind(string target)
    {
        if (target.StartsWith("pipe:[", StringComparison.Ordinal))
        {
            return "pipe";
        }

        if (target.StartsWith("socket:[", StringComparison.Ordinal))
        {
            return "socket";
        }

        if (target.StartsWith("anon_inode:", StringComparison.Ordinal))
        {
            return "anon inode";
        }

        if (target.StartsWith("memfd:", StringComparison.Ordinal))
        {
            return "memfd";
        }

        return "file";
    }

    /// <summary>Creates the runtime console self-pipe pair before a descriptor count is taken as a baseline.</summary>
    private static void WarmConsole()
    {
        Console.Out.Flush();
        Console.Error.Flush();
        _ = Console.Out;
        _ = Console.Error;
        _ = Console.IsOutputRedirected;
    }
}
