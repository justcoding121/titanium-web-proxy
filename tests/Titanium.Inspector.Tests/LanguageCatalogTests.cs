using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Localization;

namespace Titanium.Inspector.Tests;

[TestClass]
[DoNotParallelize]
public partial class LanguageCatalogTests
{
    [GeneratedRegex(@"\{(\d+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    [TestMethod]
    public void Resolve_MapsOsCulturesOntoTheCatalog()
    {
        Assert.AreEqual("zh-Hans", LanguageService.ResolveCultureName("zh-CN"));
        Assert.AreEqual("zh-Hant", LanguageService.ResolveCultureName("zh-TW"));
        Assert.AreEqual("zh-Hans", LanguageService.ResolveCultureName("zh"));
        Assert.AreEqual("pt-BR", LanguageService.ResolveCultureName("pt"));
        Assert.AreEqual("pt-PT", LanguageService.ResolveCultureName("pt-PT"));
        Assert.AreEqual("nb", LanguageService.ResolveCultureName("nn"));
        Assert.AreEqual("nb", LanguageService.ResolveCultureName("no"));
        Assert.AreEqual("fr", LanguageService.ResolveCultureName("fr-FR"));
        Assert.AreEqual("en", LanguageService.ResolveCultureName("en-GB"));
        Assert.AreEqual("he", LanguageService.ResolveCultureName("iw"));
        Assert.AreEqual("en", LanguageService.ResolveCultureName("not-a-culture"));
    }

    [TestMethod]
    public void Load_DoesNotChangeThreadCulture_AndSetsFlowDirection()
    {
        var culture = CultureInfo.CurrentCulture;
        var ui = CultureInfo.CurrentUICulture;
        try
        {
            LanguageService.Instance.Load("ar");
            Assert.AreEqual("ar", LanguageService.Instance.ActiveCulture);
            Assert.AreEqual(FlowDirection.RightToLeft, LanguageService.Instance.FlowDirection);
            Assert.AreEqual(culture, CultureInfo.CurrentCulture);
            Assert.AreEqual(ui, CultureInfo.CurrentUICulture);
            Assert.AreNotEqual("_File", LanguageService.Get("menu.file"));

            LanguageService.Instance.Load("en");
            Assert.AreEqual(FlowDirection.LeftToRight, LanguageService.Instance.FlowDirection);
            Assert.AreEqual("_File", LanguageService.Get("menu.file"));
        }
        finally
        {
            LanguageService.Instance.Load(LanguageService.English);
        }
    }

    /// <summary>
    /// Keys whose value is deliberately the same in every language: product and protocol names, bare
    /// formats, units, and the copyright line. Everything else must differ from English.
    /// </summary>
    private static readonly HashSet<string> SameInEveryLanguage = new(StringComparer.Ordinal)
    {
        "about.copyright", "about.product", "about.website",
        "ar.contentType", "menu.col.contentType",
        "bp.match",
        "chip.host", "chip.process", "filters.hosts", "menu.col.host", "network.host",
        "common.ok",
        "composer.send",
        "composer.url", "ctx.copyUrl", "menu.col.url",
        "ctx.copyAs", "ctx.export", "ctx.saveAs",
        "ctx.copyCurl", "ctx.copyFetch", "ctx.copyPowerShell", "ctx.copyPython",
        "ctx.filterMenu", "runLog.filter",
        "ctx.markOrange",
        "filter.statusFree",
        "inspect.hex", "inspect.protobuf", "inspect.sse",
        "menu.autoResponder", "pane.autoResponder",
        "menu.channelBeta", "menu.channelStable",
        "menu.col.id", "menu.col.protocol", "menu.col.process", "menu.col.status",
        "menu.composer", "pane.composer",
        "menu.scripts", "pane.scripts",
        "menu.timeUtc",
        "network.http2", "network.port", "network.proxy",
        "shortcuts.capture", "shortcuts.sessions",
        "stats.eventAt", "stats.status", "stats.total", "stats.phase.dns",
        "toolbar.method", "toolbar.status",
        "uninstall.accept",
        // Words that are the same noun in the locale as in English. Verified per language rather than
        // assumed: these are the native spellings, so keeping them is correct, not a missed string.
        "timeline.tunnel",      // Tunnel in de/fr/it/nl/sv/da/nb; others use Túnel/トンネル/隧道/…
        "menu.documentation",   // Documentation in fr only; every other locale has its own word
        "toolbar.filtersGroup", // Filters in nl/da/sv
    };

    /// <summary>
    /// Guards the whole catalogue, not one key: a new string that lands in English only shows up here
    /// instead of shipping untranslated. This is what caught the logging, Run log and uninstall sets
    /// being copied verbatim into all 29 locales.
    /// </summary>
    [TestMethod]
    public void Catalogs_AreTranslated_NotEnglishCopies()
    {
        var english = LanguageService.ReadCatalog(LanguageService.English);
        var offenders = new List<string>();

        foreach (var culture in LanguageService.ShippedCultures)
        {
            if (string.Equals(culture, LanguageService.English, StringComparison.OrdinalIgnoreCase))
                continue;

            var catalog = LanguageService.ReadCatalog(culture);
            foreach (var (key, englishValue) in english)
            {
                if (SameInEveryLanguage.Contains(key))
                    continue;
                if (!catalog.TryGetValue(key, out var value))
                    continue;
                // A value with no letters (a bare format such as "+{0} ms") has nothing to translate.
                if (!englishValue.Any(char.IsLetter))
                    continue;
                if (string.Equals(value, englishValue, StringComparison.Ordinal))
                    offenders.Add(culture + " " + key);
            }
        }

        Assert.AreEqual(
            0,
            offenders.Count,
            "These values are still the English text: " + string.Join(", ", offenders.Take(40)) +
            (offenders.Count > 40 ? $" (+{offenders.Count - 40} more)" : ""));
    }

    [TestMethod]
    public void Catalogs_MatchEnglishKeys_Placeholders_AndAreNonEmpty()
    {
        var english = LanguageService.ReadCatalog(LanguageService.English);
        Assert.IsTrue(english.Count > 0, "English catalog is empty.");

        var problems = new List<string>();
        foreach (var culture in LanguageService.ShippedCultures)
        {
            var catalog = LanguageService.ReadCatalog(culture);
            if (catalog.Count == 0)
            {
                problems.Add(culture + " catalog is missing");
                continue;
            }

            var englishKeys = english.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            var keys = catalog.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            if (!englishKeys.SequenceEqual(keys, StringComparer.Ordinal))
            {
                problems.AddRange(englishKeys.Except(keys, StringComparer.Ordinal).Select(k => culture + " missing " + k));
                problems.AddRange(keys.Except(englishKeys, StringComparer.Ordinal).Select(k => culture + " extra " + k));
            }

            foreach (var key in englishKeys)
            {
                if (!catalog.TryGetValue(key, out var value))
                    continue;
                if (string.IsNullOrWhiteSpace(value))
                    problems.Add(culture + " " + key + " is empty");

                var expected = Placeholder().Matches(english[key]).Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToArray();
                var actual = Placeholder().Matches(value).Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToArray();
                if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
                {
                    problems.Add(
                        culture + " " + key + " placeholders differ: ["
                        + string.Join(", ", expected) + "] vs [" + string.Join(", ", actual) + "]");
                }
            }
        }

        Assert.AreEqual(
            0,
            problems.Count,
            "Catalog mismatch: " + string.Join(", ", problems));
    }
}
