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
        // The Inspector sets this header and InterceptionService matches it; both read these
        // constants, so a rename in one place cannot silently stop the filtering.
        Assert.AreEqual("x-titanium-inspector-probe", DecryptHttpsProbe.ProbeHeaderName);
        Assert.AreEqual("decrypt-verify", DecryptHttpsProbe.ProbeHeaderValue);
    }
}
