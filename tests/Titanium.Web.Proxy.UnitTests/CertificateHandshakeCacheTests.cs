#pragma warning disable TWP001
using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network;
using Titanium.Web.Proxy.Network.Certificate;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     The handshake-path caches a resume burst leans on: the per-leaf thumbprint (read twice per handshake, and each read
///     re-hashed the whole DER encoding), and the signer lease a leaf resolves once instead of once per fact.
/// </summary>
[TestClass]
public sealed class CertificateHandshakeCacheTests
{
    private static CertificateManager NewMgr() =>
        new(IsolatedTestCa.NewRootName(), IsolatedTestCa.Issuer, false, false, false, NullLogger.Instance)
        {
            CertificateEngine = CertificateEngine.BouncyCastle,
        };

    [TestMethod]
    [Timeout(90_000)]
    public async Task TheLeafThumbprintIsReadOnceAndReusedForEveryHandshake()
    {
        // Bug class: ConfigureServerCertificate and CreateSslCertificateContext each read X509Certificate2.Thumbprint, and
        // that property re-hashes the DER encoding on every read. Two SHA-1 passes per handshake bought the same string.
        using var mgr = NewMgr();
        mgr.CreateRootCertificate(false);
        using var leaf = await mgr.CreateServerCertificate("thumb-cache.example");

        Assert.IsNotNull(leaf);
        string? first = mgr.LeafThumbprint(leaf);
        Assert.AreEqual(leaf!.Thumbprint, first);
        Assert.IsTrue(ReferenceEquals(first, mgr.LeafThumbprint(leaf)),
            "a second read must return the cached string, not re-hash the DER encoding");

        // Disposing the leaf makes the live read throw, so a cache miss would surface as null rather than as the old value.
        string cached = first!;
        leaf.Dispose();
        Assert.AreEqual(cached, mgr.LeafThumbprint(leaf), "the cached thumbprint survives a disposed handle");
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task ConfigureServerCertificateKeysBothCachesOffTheSameCachedThumbprint()
    {
        using var mgr = NewMgr();
        mgr.CreateRootCertificate(false);
        using var leaf = await mgr.CreateServerCertificate("thumb-both.example");
        Assert.IsNotNull(leaf);

        var options = new System.Net.Security.SslServerAuthenticationOptions();
        mgr.ConfigureServerCertificate(options, leaf!);
        Assert.IsNotNull(options.ServerCertificateContext,
            "a leaf with a healthy chain must be presented through a cached context");

        var second = new System.Net.Security.SslServerAuthenticationOptions();
        mgr.ConfigureServerCertificate(second, leaf!);
        Assert.IsTrue(ReferenceEquals(options.ServerCertificateContext, second.ServerCertificateContext),
            "the second handshake must reuse the context the first one built");
        Assert.AreEqual(leaf!.Thumbprint, mgr.LeafThumbprint(leaf));
    }

    [TestMethod]
    [Timeout(90_000)]
    public void ARepeatedThumbprintReadReturnsTheSameInstanceWithoutTouchingTheHandle()
    {
        // The cache is only worth having because the miss is expensive. Proving the hit never touches the certificate is
        // what keeps a later change from silently reintroducing the per-handshake hash.
        using var mgr = NewMgr();
        mgr.CreateRootCertificate(false);
        using var leaf = mgr.CreateCertificate("thumb-cost.example", false);
        Assert.IsNotNull(leaf);

        string? warm = mgr.LeafThumbprint(leaf);
        Assert.IsNotNull(warm);

        // Every later read must be the cached string: the live property allocates a new one on each call.
        for (int i = 0; i < 8; i++)
        {
            Assert.IsTrue(ReferenceEquals(warm, mgr.LeafThumbprint(leaf)));
        }

        Assert.AreNotSame(leaf!.Thumbprint, leaf.Thumbprint, "the live property hands out a fresh string per read");
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task TheFastColdStartPresetDoesNotExportALeafToDiskUnlessAsked()
    {
        // Bug class: the preset forced SaveFakeCertificates on, so every mint exported a PKCS#12 and wrote it. The
        // long-running CLI paid that per hostname and reloaded it on the next run for a host it would never revisit.
        using var mgr = NewMgr();
        mgr.ApplyFastColdStartLeafSettings();
        Assert.IsFalse(mgr.SaveFakeCertificates, "the default keeps leaves in memory");

        mgr.CreateRootCertificate(false);
        using var leaf = await mgr.CreateServerCertificate("no-persist.example");
        Assert.IsNotNull(leaf);
        Assert.IsTrue(leaf!.HasPrivateKey, "an in-memory leaf must still carry its private key for MITM");

        // A leaf minted without persistence must still be served from the in-memory cache on the next request.
        using var again = await mgr.CreateServerCertificate("no-persist.example");
        Assert.IsNotNull(again);
        Assert.AreEqual(leaf.Thumbprint, again!.Thumbprint, "the in-memory cache must answer the second request");
    }

    [TestMethod]
    [Timeout(90_000)]
    public void TheThumbprintOfADisposedLeafIsRememberedAsAbsent()
    {
        // A handshake can still be holding a leaf another thread evicted and disposed. That read throws, and paying the
        // throwing hash on every later handshake would be worse than the cache it replaced, so the absence is cached.
        using var mgr = NewMgr();
        mgr.CreateRootCertificate(false);
        using var leaf = mgr.CreateCertificate("thumb-dead.example", false);
        Assert.IsNotNull(leaf);

        // Never read while alive, so the first read is the one that meets the dead handle.
        leaf!.Dispose();
        Assert.IsNull(mgr.LeafThumbprint(leaf), "a leaf whose handle is gone has no thumbprint");
        Assert.IsNull(mgr.LeafThumbprint(leaf), "the absence is cached, not re-attempted");
    }

    [TestMethod]
    [Timeout(90_000)]
    public void PresentingADisposedLeafFallsBackToTheLeafWithoutAContext()
    {
        // The failure path a handshake takes when the leaf's handle went away: no cached context can be built, so the leaf
        // itself is presented rather than throwing out of the handshake.
        using var mgr = NewMgr();
        mgr.CreateRootCertificate(false);
        using var leaf = mgr.CreateCertificate("thumb-dead-present.example", false);
        Assert.IsNotNull(leaf);
        leaf!.Dispose();

        var options = new System.Net.Security.SslServerAuthenticationOptions();
        mgr.ConfigureServerCertificate(options, leaf);

        Assert.IsNull(options.ServerCertificateContext);
        Assert.AreSame(leaf, options.ServerCertificate, "the disposed leaf is presented as-is");
    }

    [TestMethod]
    [Timeout(90_000)]
    public async Task TheFastColdStartPresetPersistsWhenTheHostAsksForIt()
    {
        using var mgr = NewMgr();
        mgr.ApplyFastColdStartLeafSettings(persistLeaves: true);
        Assert.IsTrue(mgr.SaveFakeCertificates);

        mgr.CreateRootCertificate(false);
        using var leaf = await mgr.CreateServerCertificate("persist.example");
        Assert.IsNotNull(leaf);
        Assert.IsTrue(leaf!.HasPrivateKey);
    }
}
