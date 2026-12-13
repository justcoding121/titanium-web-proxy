using System;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls;
using Titanium.Web.Proxy.Models;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     A local non-certificate TLS alert is this stack reporting its own protocol or engine state. Learning
///     it as a decrypt bypass would mask a local TLS bug as a permanent per-host opaque tunnel, so only
///     remote alerts, certificate verdicts, and HTTP blocks may be learned.
/// </summary>
[TestClass]
public class DecryptFailureLearningLocalAlertTests
{
    private const byte AlertIllegalParameter = 47;
    private const byte AlertUnexpectedMessage = 10;
    private const byte AlertDecodeError = 50;
    private const byte AlertInternalError = 80;
    private const byte AlertBadCertificate = 42;
    private const byte AlertUnknownCa = 48;
    private const byte AlertHandshakeFailure = 40;
    private const byte AlertProtocolVersion = 70;

    [TestMethod]
    public void LocalNonCertificateAlerts_AreNotLearnable()
    {
        foreach (var alert in new[]
                 {
                     AlertIllegalParameter, AlertUnexpectedMessage, AlertDecodeError, AlertInternalError
                 })
        {
            var local = new TlsAlertException(alert, sent: true);
            Assert.IsFalse(DecryptFailureLearning.IsLearnableOriginTlsFailure(local),
                "local alert " + alert + " must not be learned");
            Assert.IsNull(DecryptFailureLearning.ClassifyOriginTlsFailure(local),
                "local alert " + alert + " has no learnable reason");
        }
    }

    [TestMethod]
    public void LocalNonCertificateAlert_WrappedInIOException_IsNotLearnable()
    {
        // TlsStream surfaces a locally generated alert as an IOException carrying the alert as inner.
        var wrapped = new System.IO.IOException("The handshake failed.",
            new TlsAlertException(AlertIllegalParameter, sent: true));
        Assert.IsFalse(DecryptFailureLearning.IsLearnableOriginTlsFailure(wrapped));
    }

    [TestMethod]
    public void RemoteTlsAlerts_AreLearnedAsOriginTlsFailure()
    {
        foreach (var alert in new byte[] { AlertHandshakeFailure, AlertProtocolVersion, 112 /* unrecognized_name */ })
        {
            var remote = new TlsAlertException(alert, sent: false);
            Assert.IsTrue(DecryptFailureLearning.IsLearnableOriginTlsFailure(remote),
                "remote alert " + alert + " must be learned");
            Assert.AreEqual(DecryptFailureBypassReason.OriginTlsFailure,
                DecryptFailureLearning.ClassifyOriginTlsFailure(remote));
        }
    }

    [TestMethod]
    public void CertificateAlerts_AreLearnedAsCertificateRejected()
    {
        foreach (var alert in new byte[] { AlertBadCertificate, 43, 44, 45, 46, AlertUnknownCa })
        {
            var local = new TlsAlertException(alert, sent: true);
            Assert.AreEqual(DecryptFailureBypassReason.CertificateRejected,
                DecryptFailureLearning.ClassifyOriginTlsFailure(local),
                "certificate alert " + alert + " is a certificate verdict even when sent locally");

            var remote = new TlsAlertException(alert, sent: false);
            Assert.AreEqual(DecryptFailureBypassReason.CertificateRejected,
                DecryptFailureLearning.ClassifyOriginTlsFailure(remote));
        }
    }

    [TestMethod]
    public void CertificateValidationFailure_IsLearnedAsCertificateRejected()
    {
        var rejected = new AuthenticationException(
            "The remote certificate was rejected by the provided RemoteCertificateValidationCallback.");
        Assert.AreEqual(DecryptFailureBypassReason.CertificateRejected,
            DecryptFailureLearning.ClassifyOriginTlsFailure(rejected));

        var invalidChain = new AuthenticationException(
            "The remote certificate is invalid because of errors in the certificate chain: NotTimeValid");
        Assert.AreEqual(DecryptFailureBypassReason.CertificateRejected,
            DecryptFailureLearning.ClassifyOriginTlsFailure(invalidChain));
    }

    [TestMethod]
    public void PlainAuthenticationException_IsOriginTlsFailure()
    {
        var auth = new AuthenticationException("The message received was unexpected or badly formatted.");
        Assert.AreEqual(DecryptFailureBypassReason.OriginTlsFailure,
            DecryptFailureLearning.ClassifyOriginTlsFailure(auth));
    }

    [TestMethod]
    public void SocketAndAlpnFailures_AreNotLearnable()
    {
        Assert.IsNull(DecryptFailureLearning.ClassifyOriginTlsFailure(new SocketException()));
        Assert.IsNull(DecryptFailureLearning.ClassifyOriginTlsFailure(null));

        var alpn = new TlsAlertException(120 /* no_application_protocol */, sent: false);
        Assert.IsNull(DecryptFailureLearning.ClassifyOriginTlsFailure(alpn));
    }

    [TestMethod]
    public void NonAuthenticationExceptions_AreNotLearnable()
    {
        Assert.IsNull(DecryptFailureLearning.ClassifyOriginTlsFailure(new InvalidOperationException("boom")));
    }
}
