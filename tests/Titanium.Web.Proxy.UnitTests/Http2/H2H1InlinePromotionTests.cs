using System;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class H2H1InlinePromotionTests
{
    private static H2H1InlinePromotion CreateH1(long clock = 0, long cooldown = 2_000_000) =>
        new(originIsHttp1: true, repromotionCooldownMicroseconds: cooldown, nowMicroseconds: () => clock);

    [TestMethod]
    public void NewH2ToH1Connection_StartsOnCurrentPath()
    {
        var promotion = CreateH1();

        Assert.IsTrue(promotion.Eligible);
        Assert.AreEqual(H2H1InlinePromotionPath.Current, promotion.Path);
        Assert.IsFalse(promotion.IsPromoted);
    }

    [TestMethod]
    public void ClientFlowControlWindowStall_PromotesConnection()
    {
        var promotion = CreateH1();

        promotion.ObserveClientWindowStall();

        Assert.AreEqual(H2H1InlinePromotionPath.Inline, promotion.Path);
        Assert.IsTrue(promotion.IsPromoted);
    }

    [TestMethod]
    public void ClientWriteLatency_PromotesOnlyOverThreshold()
    {
        var promotion = CreateH1();

        promotion.ObserveClientWriteLatency(H2H1InlinePromotion.DefaultClientWriteLatencyThresholdMicroseconds - 1);
        Assert.IsFalse(promotion.IsPromoted, "write latency below the threshold is not a promotion signal");

        promotion.ObserveClientWriteLatency(H2H1InlinePromotion.DefaultClientWriteLatencyThresholdMicroseconds);
        Assert.IsTrue(promotion.IsPromoted, "write latency at or over the threshold promotes the connection");
    }

    [TestMethod]
    public void SlowStreamCompletions_PromoteOnlyAfterConsecutiveSlowStreams()
    {
        var promotion = CreateH1();
        var slow = H2H1InlinePromotion.DefaultSlowStreamThresholdMicroseconds;

        promotion.ObserveStreamCompletion(slow);
        Assert.IsFalse(promotion.IsPromoted, "one slow stream is not enough");

        promotion.ObserveStreamCompletion(0);
        promotion.ObserveStreamCompletion(slow);
        Assert.IsFalse(promotion.IsPromoted, "a healthy stream breaks the consecutive slow streak");

        promotion.ObserveStreamCompletion(slow);
        Assert.IsTrue(promotion.IsPromoted, "two consecutive slow streams promote the connection");
    }

    [TestMethod]
    public void H2ToH2Connection_IsNeverPromoted()
    {
        var promotion = new H2H1InlinePromotion(originIsHttp1: false);
        var slow = H2H1InlinePromotion.DefaultSlowStreamThresholdMicroseconds;

        promotion.ObserveClientWindowStall();
        promotion.ObserveClientWriteLatency(1_000_000);
        promotion.ObserveStreamCompletion(slow);
        promotion.ObserveStreamCompletion(slow);

        Assert.IsFalse(promotion.Eligible);
        Assert.IsFalse(promotion.IsPromoted);
        Assert.AreEqual(H2H1InlinePromotionPath.Current, promotion.Path);
    }

    [TestMethod]
    public void OriginIsHttp1Lane_ExcludesH2Upstream()
    {
        Assert.IsTrue(H2H1InlinePromotion.OriginIsHttp1Lane(true, UpstreamHttpProtocol.Auto, false),
            "a cleartext origin is an H1 lane");
        Assert.IsTrue(H2H1InlinePromotion.OriginIsHttp1Lane(false, UpstreamHttpProtocol.Http11, true),
            "an explicit HTTP/1.1 origin with translation allowed is an H1 lane");
        Assert.IsFalse(H2H1InlinePromotion.OriginIsHttp1Lane(false, UpstreamHttpProtocol.Http2, true),
            "an HTTP/2 origin is never promoted");
        Assert.IsFalse(H2H1InlinePromotion.OriginIsHttp1Lane(false, UpstreamHttpProtocol.Auto, false),
            "auto with no HTTP/1.1 translation keeps the coupled path");
        Assert.IsFalse(H2H1InlinePromotion.OriginIsHttp1Lane(false, UpstreamHttpProtocol.Http11, false),
            "HTTP/1.1 without translation is not the promoted lane");
    }

    [TestMethod]
    public void Hysteresis_DemotesOnlyAfterAHealthyStreak()
    {
        var promotion = CreateH1();
        promotion.ObserveClientWindowStall();
        Assert.IsTrue(promotion.IsPromoted);

        promotion.ObserveStreamCompletion(0);
        Assert.IsTrue(promotion.IsPromoted, "one healthy stream must not demote");
        promotion.ObserveStreamCompletion(0);
        promotion.ObserveStreamCompletion(0);
        Assert.IsTrue(promotion.IsPromoted, "a short healthy streak must not demote");

        promotion.ObserveStreamCompletion(H2H1InlinePromotion.DefaultSlowStreamThresholdMicroseconds);
        promotion.ObserveStreamCompletion(0);
        promotion.ObserveStreamCompletion(0);
        promotion.ObserveStreamCompletion(0);
        Assert.IsTrue(promotion.IsPromoted, "a slow stream resets the healthy streak");

        promotion.ObserveStreamCompletion(0);
        Assert.AreEqual(H2H1InlinePromotionPath.Current, promotion.Path,
            "a full healthy streak demotes the connection");
    }

    [TestMethod]
    public void Hysteresis_BlocksImmediateRepromotionDuringCooldown()
    {
        long clock = 0;
        var promotion = new H2H1InlinePromotion(
            originIsHttp1: true,
            healthyStreamsToDemote: 1,
            repromotionCooldownMicroseconds: 1_000,
            nowMicroseconds: () => clock);

        promotion.ObserveClientWindowStall();
        Assert.IsTrue(promotion.IsPromoted);

        promotion.ObserveStreamCompletion(0);
        Assert.IsFalse(promotion.IsPromoted, "the healthy streak demotes the connection");

        promotion.ObserveClientWindowStall();
        Assert.IsFalse(promotion.IsPromoted, "the cooldown blocks immediate re-promotion");

        clock = 999;
        promotion.ObserveClientWindowStall();
        Assert.IsFalse(promotion.IsPromoted, "re-promotion is still blocked inside the cooldown");

        clock = 1_000;
        promotion.ObserveClientWindowStall();
        Assert.IsTrue(promotion.IsPromoted, "re-promotion works once the cooldown has elapsed");
    }

    [TestMethod]
    public void Constructor_RejectsInvalidThresholds()
    {
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotion(true, clientWriteLatencyThresholdMicroseconds: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotion(true, slowStreamThresholdMicroseconds: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotion(true, consecutiveSlowStreamsToPromote: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotion(true, healthyStreamsToDemote: 0));
        Assert.ThrowsException<ArgumentOutOfRangeException>(() =>
            new H2H1InlinePromotion(true, repromotionCooldownMicroseconds: -1));
    }

    [TestMethod]
    public void DisabledSharedState_IsNeverPromoted()
    {
        H2H1InlinePromotion.Disabled.ObserveClientWindowStall();
        H2H1InlinePromotion.Disabled.ObserveStreamCompletion(1_000_000);

        Assert.IsFalse(H2H1InlinePromotion.Disabled.Eligible);
        Assert.IsFalse(H2H1InlinePromotion.Disabled.IsPromoted);
    }

    [TestMethod]
    public void Context_SelectsInlinePathOnlyAfterPromotion()
    {
        var context = new H2H1BridgeContext
        {
            Server = null!,
            EndPoint = null!,
            ClientStream = null!,
            RemoteHostName = "127.0.0.1",
            RemotePort = 80,
            Promotion = CreateH1(),
        };

        Assert.AreEqual(H2H1InlinePromotionPath.Current, context.SelectStreamPath(),
            "an unpromoted connection stays on the current path");

        context.Promotion.ObserveClientWindowStall();

        Assert.AreEqual(H2H1InlinePromotionPath.Inline, context.SelectStreamPath(),
            "a promoted connection selects the inline path for subsequent streams");
    }

    [TestMethod]
    public void LiveOriginLane_ResolvesHttp1AndExcludesH2Upstream()
    {
        var h1c = new Titanium.Web.Proxy.Models.TransparentProxyEndPoint(
            System.Net.IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 80,
            ForwardCleartext = true,
        };
        Assert.IsTrue(H2H1SessionlessFastPath.ResolveOriginIsHttp1Lane(h1c),
            "a cleartext origin is an H1 lane");

        var h1tls = new Titanium.Web.Proxy.Models.TransparentProxyEndPoint(
            System.Net.IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
            UpstreamHttpProtocol = UpstreamHttpProtocol.Http11,
            AllowHttpProtocolTranslation = true,
        };
        Assert.IsTrue(H2H1SessionlessFastPath.ResolveOriginIsHttp1Lane(h1tls),
            "HTTP/1.1 with translation is an H1 lane");

        var h2 = new Titanium.Web.Proxy.Models.TransparentProxyEndPoint(
            System.Net.IPAddress.Loopback, 0, true)
        {
            ForwardHost = "127.0.0.1",
            ForwardPort = 443,
            ForwardCleartext = false,
            UpstreamHttpProtocol = UpstreamHttpProtocol.Http2,
            AllowHttpProtocolTranslation = true,
        };
        Assert.IsFalse(H2H1SessionlessFastPath.ResolveOriginIsHttp1Lane(h2),
            "an H2 upstream must never be a promotion target");
    }

}
