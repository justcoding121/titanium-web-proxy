using System.Net.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
///     The license gate must ask once per terms version on every platform, and the decrypt probe must
///     never look like user traffic in the grid.
/// </summary>
[TestClass]
public class LicenseTermsAndProbeBehaviorTests
{
    [TestMethod]
    public void IsAccepted_FalseWhenNeverAccepted()
    {
        // A fresh install has no stored version, so the first launch must ask.
        var settings = new InspectorSettings();
        Assert.IsFalse(LicenseTerms.IsAccepted(settings));
    }

    [TestMethod]
    public void IsAccepted_TrueOnlyForTheCurrentVersion()
    {
        var settings = new InspectorSettings { AcceptedLicenseVersion = LicenseTerms.CurrentVersion };
        Assert.IsTrue(LicenseTerms.IsAccepted(settings));

        // Bumping the terms version has to re-prompt, not silently inherit the old agreement.
        settings.AcceptedLicenseVersion = "PolyForm-Noncommercial-0.9.0";
        Assert.IsFalse(LicenseTerms.IsAccepted(settings));
    }

    [TestMethod]
    public void LicenseUrl_IsThePolyFormNoncommercialPage()
    {
        var uri = new Uri(LicenseTerms.Url);
        Assert.AreEqual(Uri.UriSchemeHttps, uri.Scheme);
        Assert.AreEqual("polyformproject.org", uri.Host);
        Assert.AreEqual("/licenses/noncommercial/1.0.0", uri.AbsolutePath);
        Assert.AreEqual("https://polyformproject.org/licenses/noncommercial/1.0.0", LicenseTerms.Url);
        Assert.IsFalse(uri.AbsoluteUri.EndsWith('/'));
    }

    [TestMethod]
    public void ProbeTraffic_IsMarkedAndKeptOutOfTheGrid()
    {
        // The verify request carries a marker header; the resulting session is flagged so the store
        // can drop it while the probe still observes it through SessionCaptured.
        var probe = new SessionSnapshot
        {
            Id = 1,
            Url = "https://example.com/",
            IsInternalProbe = true,
        };
        var store = new SessionStore();
        store.Add(probe);

        Assert.AreEqual(0, store.Sessions.Count,
            "Inspector's own verify traffic must not appear in the session grid");

        var user = new SessionSnapshot { Id = 2, Url = "https://app.example.test/" };
        store.Add(user);
        Assert.AreEqual(1, store.Sessions.Count);
        Assert.AreEqual(user.Url, store.Sessions[0].Url);
    }

    [TestMethod]
    public void ProbeHeader_IsStableAndUnique()
    {
        // The Inspector sets this header on the verify request. Reading it back from the
        // message proves the name is a legal header and the value actually travels with it.
        using var request = new HttpRequestMessage(HttpMethod.Get, DecryptHttpsProbe.DefaultUri);
        var added = request.Headers.TryAddWithoutValidation(
            DecryptHttpsProbe.ProbeHeaderName,
            DecryptHttpsProbe.ProbeHeaderValue);
        Assert.IsTrue(added, "the probe header must be accepted on an HTTP request");
        Assert.IsTrue(request.Headers.TryGetValues(DecryptHttpsProbe.ProbeHeaderName, out var values));
        var sent = string.Join(",", values!);
        Assert.AreEqual(1, values!.Count());
        Assert.AreEqual(DecryptHttpsProbe.ProbeHeaderValue, sent);
        Assert.AreNotEqual(DecryptHttpsProbe.ProbeHeaderName, sent);
        Assert.AreEqual(DecryptHttpsProbe.DefaultHost, request.RequestUri!.Host);
    }
}
