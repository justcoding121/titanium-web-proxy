using System;
using System.Linq;
using System.Security.Authentication;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     The learned-bypass entry must record why the host was learned so the Inspector list can show a
///     distinct reason instead of one generic label. A local non-certificate alert must never be recorded.
/// </summary>
[TestClass]
public class DecryptBypassReasonRecordTests
{
    private static ProxyServer NewProxy(int threshold = 1) => new(false, false, false)
    {
        EnableDecryptFailureBypass = true,
        DecryptFailureBypassThreshold = threshold
    };

    private static DecryptFailureBypassReason ReasonFor(ProxyServer proxy, string host) =>
        proxy.GetDecryptFailureBypassEntries()
            .Single(e => string.Equals(e.Host, host, StringComparison.OrdinalIgnoreCase))
            .Reason;

    [TestMethod]
    public void LocalNonCertificateAlert_IsNotRecorded()
    {
        using var proxy = NewProxy();
        var local = new TlsAlertException(47 /* illegal_parameter */, sent: true);

        Assert.IsFalse(proxy.TryRecordDecryptFailure("local.example.com", local));
        Assert.IsFalse(proxy.ShouldBypassDecryptForLearnedHost("local.example.com"));
        Assert.AreEqual(0, proxy.GetDecryptFailureBypassEntries().Count);
    }

    [TestMethod]
    public void LocalNonCertificateAlert_IsNotRecordedEvenWhenForced()
    {
        using var proxy = NewProxy();
        var local = new TlsAlertException(50 /* decode_error */, sent: true);

        Assert.IsFalse(proxy.TryRecordDecryptFailure("local.example.com", local, forceBypass: true));
        Assert.IsFalse(proxy.ShouldBypassDecryptForLearnedHost("local.example.com"));
    }

    [TestMethod]
    public void RemoteTlsAlert_RecordsOriginTlsFailure()
    {
        using var proxy = NewProxy();
        var remote = new TlsAlertException(40 /* handshake_failure */, sent: false);

        Assert.IsTrue(proxy.TryRecordDecryptFailure("remote.example.com", remote));
        Assert.AreEqual(DecryptFailureBypassReason.OriginTlsFailure, ReasonFor(proxy, "remote.example.com"));
        Assert.IsTrue(proxy.ShouldBypassDecryptForLearnedHost("remote.example.com"));
    }

    [TestMethod]
    public void CertificateRejection_RecordsCertificateRejected()
    {
        using var proxy = NewProxy();
        var rejected = new AuthenticationException(
            "The remote certificate was rejected by the provided RemoteCertificateValidationCallback.");

        Assert.IsTrue(proxy.TryRecordDecryptFailure("pinned.example.com", rejected));
        Assert.AreEqual(DecryptFailureBypassReason.CertificateRejected, ReasonFor(proxy, "pinned.example.com"));
    }

    [TestMethod]
    public void ClientHandshakeRejection_RecordsCertificateRejected()
    {
        using var proxy = NewProxy();
        proxy.ClientHandshakeRejectThreshold = 1;

        Assert.IsTrue(proxy.TryRecordClientHandshakeReject("client-pin.example.com",
            new System.IO.IOException("eof")));
        Assert.AreEqual(DecryptFailureBypassReason.CertificateRejected,
            ReasonFor(proxy, "client-pin.example.com"));
    }

    [TestMethod]
    public void HttpBlock_RecordsDistinct403And429Reasons()
    {
        using var proxy = NewProxy();

        Assert.IsTrue(proxy.TryRecordDecryptFailureFromHttpStatus("block403.example.com", 403));
        Assert.AreEqual(DecryptFailureBypassReason.Http403Block, ReasonFor(proxy, "block403.example.com"));

        Assert.IsTrue(proxy.TryRecordDecryptFailureFromHttpStatus("block429.example.com", 429));
        Assert.AreEqual(DecryptFailureBypassReason.Http429Block, ReasonFor(proxy, "block429.example.com"));
    }

    [TestMethod]
    public void ForcedLearn_WithReason_KeepsTheSpecificReason()
    {
        using var proxy = NewProxy();

        Assert.IsTrue(proxy.TryRecordDecryptFailure("probe.example.com", error: null, forceBypass: true,
            reason: DecryptFailureBypassReason.OriginTlsFailure));
        Assert.AreEqual(DecryptFailureBypassReason.OriginTlsFailure, ReasonFor(proxy, "probe.example.com"));
    }

    [TestMethod]
    public void ForcedLearn_WithoutReason_RecordsUnknown()
    {
        using var proxy = NewProxy();

        // ForceDecryptFailureBypass is the public same-CONNECT path with no classified failure.
        Assert.IsTrue(proxy.ForceDecryptFailureBypass("forced.example.com"));
        Assert.AreEqual(DecryptFailureBypassReason.Unknown, ReasonFor(proxy, "forced.example.com"));
    }

    [TestMethod]
    public void ForcedLearn_WithError_ClassifiesFromTheError()
    {
        using var proxy = NewProxy();

        // A forced learn that still carries the failure keeps the classified reason.
        Assert.IsTrue(proxy.TryRecordDecryptFailure("forced-tls.example.com",
            new AuthenticationException("The message received was unexpected or badly formatted."),
            forceBypass: true));
        Assert.AreEqual(DecryptFailureBypassReason.OriginTlsFailure, ReasonFor(proxy, "forced-tls.example.com"));
    }

    [TestMethod]
    public void SpecificReason_IsNotOverwrittenByAnUnknownStrike()
    {
        using var proxy = NewProxy(threshold: 2);

        Assert.IsFalse(proxy.TryRecordDecryptFailureFromHttpStatus("mixed.example.com", 429));
        Assert.AreEqual(DecryptFailureBypassReason.Http429Block, ReasonFor(proxy, "mixed.example.com"));

        // A later strike with no classified reason (a bare failure record) must keep the specific reason.
        Assert.IsTrue(proxy.TryRecordDecryptFailure("mixed.example.com", error: null, forceBypass: false,
            reason: DecryptFailureBypassReason.Unknown));
        Assert.AreEqual(DecryptFailureBypassReason.Http429Block, ReasonFor(proxy, "mixed.example.com"));
    }

    [TestMethod]
    public void FlagOff_RecordsNothing()
    {
        using var proxy = new ProxyServer(false, false, false);
        Assert.IsFalse(proxy.TryRecordDecryptFailure("off.example.com",
            new TlsAlertException(40, sent: false)));
        Assert.AreEqual(0, proxy.GetDecryptFailureBypassEntries().Count);
    }

    [TestMethod]
    public void LearnedProbeFailure_RecordsTheProbeReason()
    {
        using var proxy = NewProxy();
        var negotiation = new Titanium.Web.Proxy.Http2.Http2NegotiationResult(
            originSupportsHttp2: false,
            retainedConnectionTask: null,
            learnableOriginTlsFailureReason: DecryptFailureBypassReason.OriginTlsFailure);

        Assert.IsTrue(proxy.TryRecordLearnedProbeFailure("probe.example.com", negotiation));
        Assert.AreEqual(DecryptFailureBypassReason.OriginTlsFailure, ReasonFor(proxy, "probe.example.com"));
        Assert.IsTrue(proxy.ShouldBypassDecryptForLearnedHost("probe.example.com"));
    }

    [TestMethod]
    public void LearnedProbeFailure_NonLearnableProbeOrFlagOff_RecordsNothing()
    {
        using var proxy = NewProxy();
        var clean = new Titanium.Web.Proxy.Http2.Http2NegotiationResult(true, null);

        Assert.IsFalse(proxy.TryRecordLearnedProbeFailure("clean.example.com", clean));
        Assert.AreEqual(0, proxy.GetDecryptFailureBypassEntries().Count);

        proxy.EnableDecryptFailureBypass = false;
        var learnable = new Titanium.Web.Proxy.Http2.Http2NegotiationResult(
            originSupportsHttp2: false, retainedConnectionTask: null, learnableOriginTlsFailure: true);
        Assert.IsFalse(proxy.TryRecordLearnedProbeFailure("off-probe.example.com", learnable));
        Assert.AreEqual(0, proxy.GetDecryptFailureBypassEntries().Count);
    }

    [TestMethod]
    public void Cache_MarkBypassedWithReason_StoresIt()
    {
        var cache = new Titanium.Web.Proxy.Network.DecryptBypassCache { StrikeThreshold = 5 };

        Assert.IsTrue(cache.MarkBypassed("cdn.example.com", DecryptFailureBypassReason.Http429Block));
        Assert.AreEqual(DecryptFailureBypassReason.Http429Block,
            cache.Snapshot().Single(e => e.Host == "cdn.example.com").Reason);

        // The parameterless overload keeps the historic behaviour and records an unknown reason.
        Assert.IsTrue(cache.MarkBypassed("other.example.com"));
        Assert.AreEqual(DecryptFailureBypassReason.Unknown,
            cache.Snapshot().Single(e => e.Host == "other.example.com").Reason);
    }
}
