using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Localization;
using Titanium.Inspector.Services;
using Titanium.Inspector.Views;
using Titanium.Web.Proxy.Models;

namespace Titanium.Inspector.Tests;

/// <summary>
///     The learned list must say why a host was learned instead of always showing "Decrypt failure", and the
///     reason text must exist in every shipped catalog so no locale falls back to English keys.
/// </summary>
[TestClass]
public class ExcludedHostsReasonLabelTests
{
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("UTC-6", TimeSpan.FromHours(-6), "UTC-6", "UTC-6");

    private static DecryptFailureBypassEntry NewEntry(DecryptFailureBypassReason reason) => new(
        "www.expedia.com",
        strikes: 2,
        learnedAtUtc: new DateTime(2026, 12, 13, 1, 31, 5, DateTimeKind.Utc),
        expiresAtUtc: DateTime.UtcNow.AddMinutes(30),
        bypassActive: true,
        reason: reason);

    [TestMethod]
    public void Http403Block_UsesItsOwnLabel()
    {
        var row = ExcludedHostsWindow.FormatLearnedRow(NewEntry(DecryptFailureBypassReason.Http403Block),
            InspectorClock.Local, Zone, process: null);
        Assert.AreEqual("HTTP 403 block", row.Reason);
        Assert.AreEqual("HTTP 403 block  ·  2026-12-12 19:31:05 -06:00", row.Details);
        StringAssert.Contains(row.Summary, "www.expedia.com  ·  HTTP 403 block  ·  ");
        Assert.IsFalse(row.Details.Contains("Decrypt failure", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Http429Block_UsesItsOwnLabel()
    {
        var row = ExcludedHostsWindow.FormatLearnedRow(NewEntry(DecryptFailureBypassReason.Http429Block),
            InspectorClock.Local, Zone, process: null);
        Assert.AreEqual("HTTP 429 block", row.Reason);
    }

    [TestMethod]
    public void CertificateRejected_UsesItsOwnLabel()
    {
        var row = ExcludedHostsWindow.FormatLearnedRow(NewEntry(DecryptFailureBypassReason.CertificateRejected),
            InspectorClock.Local, Zone, new LearnedBypassProcessInfo("msedge", isBrowser: true));
        Assert.AreEqual("Certificate rejected", row.Reason);
        Assert.AreEqual("msedge (browser)  ·  Certificate rejected  ·  2026-12-12 19:31:05 -06:00", row.Details);
    }

    [TestMethod]
    public void OriginTlsFailure_UsesItsOwnLabel()
    {
        var row = ExcludedHostsWindow.FormatLearnedRow(NewEntry(DecryptFailureBypassReason.OriginTlsFailure),
            InspectorClock.Local, Zone, process: null);
        Assert.AreEqual("Origin TLS failure", row.Reason);
    }

    [TestMethod]
    public void UnknownReason_FallsBackToTheGenericLabel()
    {
        var row = ExcludedHostsWindow.FormatLearnedRow(NewEntry(DecryptFailureBypassReason.Unknown),
            InspectorClock.Local, Zone, process: null);
        Assert.AreEqual("Decrypt failure", row.Reason);
        Assert.AreEqual("Decrypt failure", ExcludedHostsWindow.FormatReasonLabel((DecryptFailureBypassReason)999));
    }

    [TestMethod]
    public void Row_ExposesEachPartSeparatelyForTheTwoLineTemplate()
    {
        var row = ExcludedHostsWindow.FormatLearnedRow(NewEntry(DecryptFailureBypassReason.Http403Block),
            InspectorClock.Local, Zone, new LearnedBypassProcessInfo("msedge", isBrowser: true));

        // The template binds Host and Details to separate TextBlocks so neither line clips.
        Assert.AreEqual("www.expedia.com", row.Host);
        Assert.AreEqual("msedge (browser)", row.Process);
        Assert.AreEqual("HTTP 403 block", row.Reason);
        Assert.AreEqual("2026-12-12 19:31:05 -06:00", row.When);
        Assert.AreEqual(row.Host + "  ·  " + row.Details, row.Summary);
    }

    [TestMethod]
    public void EveryDistinctReason_HasADistinctLabel()
    {
        var labels = Enum.GetValues<DecryptFailureBypassReason>()
            .Where(r => r != DecryptFailureBypassReason.Unknown)
            .Select(ExcludedHostsWindow.FormatReasonLabel)
            .ToList();

        Assert.AreEqual(4, labels.Count);
        Assert.AreEqual(labels.Count, labels.Distinct(StringComparer.Ordinal).Count(),
            "each reason must render a distinct label: " + string.Join(", ", labels));
        Assert.IsFalse(labels.Contains("Decrypt failure", StringComparer.Ordinal),
            "a classified reason must not render the generic label");
    }

    [TestMethod]
    public void ReasonKeys_ExistInEveryCatalogAndAreTranslated()
    {
        string[] keys =
        [
            "excluded.reason.http403",
            "excluded.reason.http429",
            "excluded.reason.certificate",
            "excluded.reason.originTls",
            "excluded.reason.generic"
        ];

        var english = LanguageService.ReadCatalog(LanguageService.English);
        var missing = new List<string>();
        var untranslated = new List<string>();

        foreach (var culture in LanguageService.ShippedCultures)
        {
            var catalog = LanguageService.ReadCatalog(culture);
            foreach (var key in keys)
            {
                if (!catalog.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
                {
                    missing.Add(culture + " " + key);
                    continue;
                }

                if (!string.Equals(culture, LanguageService.English, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(value, english[key], StringComparison.Ordinal))
                {
                    untranslated.Add(culture + " " + key);
                }
            }
        }

        Assert.AreEqual(0, missing.Count, "missing: " + string.Join(", ", missing));
        Assert.AreEqual(0, untranslated.Count, "still English: " + string.Join(", ", untranslated));
    }
}
