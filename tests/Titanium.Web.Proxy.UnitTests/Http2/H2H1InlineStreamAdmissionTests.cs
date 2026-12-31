using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     Covers <see cref="H2H1InlineStreamAdmission" /> and <see cref="H2H1InlineResetFrame" />: the
///     concurrent-stream budget and the per-stream CONNECT refusal, both signalled as
///     RST_STREAM(REFUSED_STREAM) on the refused stream alone.
/// </summary>
[TestClass]
public class H2H1InlineStreamAdmissionTests
{
    [TestMethod]
    public void TryAdmit_WithinCap_AdmitsAndCountsTheStream()
    {
        var admission = new H2H1InlineStreamAdmission(8);

        var decision = admission.TryAdmit(1, "GET".AsSpan());

        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, decision);
        Assert.AreEqual(1, admission.ActiveStreams);
        Assert.AreEqual(8, admission.MaxConcurrentStreams);
    }

    [TestMethod]
    public void TryAdmit_OverCap_RefusesOnlyTheNewStreamUntilASlotIsReleased()
    {
        var admission = new H2H1InlineStreamAdmission(2);

        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, admission.TryAdmit(1, "GET".AsSpan()));
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, admission.TryAdmit(3, "POST".AsSpan()));
        Assert.AreEqual(H2H1InlineAdmissionDecision.RefusedStream, admission.TryAdmit(5, "GET".AsSpan()),
            "A HEADERS beyond SETTINGS_MAX_CONCURRENT_STREAMS must be refused with REFUSED_STREAM.");
        Assert.AreEqual(2, admission.ActiveStreams, "A refused stream must not consume a budget slot.");

        admission.Release(1);
        Assert.AreEqual(1, admission.ActiveStreams);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, admission.TryAdmit(5, "GET".AsSpan()),
            "Releasing a completed stream must make its slot available again.");
        Assert.AreEqual(2, admission.ActiveStreams);
    }

    [TestMethod]
    public void TryAdmit_Connect_IsRefusedWithoutBlockingASiblingStream()
    {
        var admission = new H2H1InlineStreamAdmission(1);

        Assert.AreEqual(H2H1InlineAdmissionDecision.RefusedStream, admission.TryAdmit(1, "CONNECT".AsSpan()),
            ":method=CONNECT must be refused with REFUSED_STREAM on that stream only.");
        Assert.AreEqual(0, admission.ActiveStreams, "A refused CONNECT must not consume a concurrent-stream slot.");

        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, admission.TryAdmit(3, "GET".AsSpan()),
            "A sibling request stream on the same connection must still be admitted.");
        Assert.AreEqual(1, admission.ActiveStreams);
    }

    [TestMethod]
    public void TryAdmit_DuplicateActiveStreamId_IsRefused()
    {
        var admission = new H2H1InlineStreamAdmission(4);

        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, admission.TryAdmit(1, "GET".AsSpan()));
        Assert.AreEqual(H2H1InlineAdmissionDecision.RefusedStream, admission.TryAdmit(1, "GET".AsSpan()));
        Assert.AreEqual(1, admission.ActiveStreams);
    }

    [TestMethod]
    public void UpdateMaxConcurrentStreams_RewritesTheEnforcedCap()
    {
        var admission = new H2H1InlineStreamAdmission(1);
        admission.UpdateMaxConcurrentStreams(2);

        Assert.AreEqual(2, admission.MaxConcurrentStreams);
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, admission.TryAdmit(1, "GET".AsSpan()));
        Assert.AreEqual(H2H1InlineAdmissionDecision.Admitted, admission.TryAdmit(3, "GET".AsSpan()));
        Assert.AreEqual(H2H1InlineAdmissionDecision.RefusedStream, admission.TryAdmit(5, "GET".AsSpan()));
    }

    [TestMethod]
    public void WriteRefusedStream_WritesRstStreamFrameWithRefusedStreamErrorCode()
    {
        var buffer = new byte[H2H1InlineResetFrame.RefusedStreamBytes];

        H2H1InlineResetFrame.WriteRefusedStream(buffer, 5);

        // 9-byte frame header: length 4, type RST_STREAM (0x03), flags 0, stream id 5.
        Assert.AreEqual(0, buffer[0]);
        Assert.AreEqual(0, buffer[1]);
        Assert.AreEqual(4, buffer[2]);
        Assert.AreEqual((byte)Http2FrameType.RstStream, buffer[3]);
        Assert.AreEqual(0, buffer[4]);
        Assert.AreEqual(0, buffer[5]);
        Assert.AreEqual(0, buffer[6]);
        Assert.AreEqual(0, buffer[7]);
        Assert.AreEqual(5, buffer[8]);

        // 4-byte error code: REFUSED_STREAM (0x7).
        Assert.AreEqual(0u, buffer[9]);
        Assert.AreEqual(0u, buffer[10]);
        Assert.AreEqual(0u, buffer[11]);
        Assert.AreEqual((byte)Http2ErrorCode.RefusedStream, buffer[12]);
        Assert.AreEqual(7, buffer[12]);
    }
}
