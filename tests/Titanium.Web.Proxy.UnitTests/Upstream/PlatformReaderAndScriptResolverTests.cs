using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Upstream;

namespace Titanium.Web.Proxy.UnitTests.UpstreamDiscovery;

/// <summary>
///     A fake <see cref="IProcessRunner" /> that answers from a table, so the platform readers can be
///     exercised on any OS without launching <c>scutil</c> or <c>gsettings</c>.
/// </summary>
internal sealed class ScriptedProcessRunner : IProcessRunner
{
    private readonly List<(string Command, string Output, int ExitCode)> responses = new();

    public List<string> Commands { get; } = new();

    public ScriptedProcessRunner When(string fileName, string argumentsContains, string output, int exitCode = 0)
    {
        responses.Add((fileName + " " + argumentsContains, output, exitCode));
        return this;
    }

    public ProcessRunResult? Run(string fileName, string arguments,
        IDictionary<string, string?>? environment = null, string? workingDirectory = null,
        TimeSpan? timeout = null)
    {
        _ = environment;
        _ = workingDirectory;
        _ = timeout;

        var command = fileName + " " + arguments;
        Commands.Add(command);

        foreach (var (match, output, exitCode) in responses)
        {
            var space = match.IndexOf(' ');
            var matchFile = space < 0 ? match : match[..space];
            var matchArguments = space < 0 ? string.Empty : match[(space + 1)..];
            if (command.Contains(matchFile, StringComparison.Ordinal) &&
                (matchArguments.Length == 0 || command.Contains(matchArguments, StringComparison.Ordinal)))
            {
                return new ProcessRunResult(exitCode, output, string.Empty);
            }
        }

        return new ProcessRunResult(1, string.Empty, "no scripted response");
    }
}

/// <summary>A runner that cannot start any process, standing in for a host without the tool.</summary>
internal sealed class MissingProcessRunner : IProcessRunner
{
    public ProcessRunResult? Run(string fileName, string arguments,
        IDictionary<string, string?>? environment = null, string? workingDirectory = null,
        TimeSpan? timeout = null) => null;
}

[TestClass]
public class PlatformProxyConfigurationReaderTests
{
    [TestMethod]
    public void MacOsReader_ParsesTheSuppliedScutilOutput()
    {
        var runner = new ScriptedProcessRunner()
            .When("scutil", "--proxy", """
                <dictionary> {
                  HTTPEnable : 1
                  HTTPPort : 8080
                  HTTPProxy : proxy.corp.example
                  HTTPSEnable : 1
                  HTTPSPort : 8443
                  HTTPSProxy : secure.corp.example
                  ExceptionsList : <array> {
                    0 : *.corp.example
                  }
                }
                """);

        var settings = MacOsProxyConfigurationReader.Read(runner);

        Assert.AreEqual(SystemProxySource.MacOs, settings.Source);
        Assert.AreEqual("proxy.corp.example", settings.FindStatic(isHttps: false)!.HostName);
        Assert.AreEqual(8443, settings.FindStatic(isHttps: true)!.Port);
        Assert.IsTrue(settings.Bypass.IsBypassed("host.corp.example", 80));
    }

    [TestMethod]
    public void MacOsReader_CommandFails_IsEmpty()
    {
        var runner = new ScriptedProcessRunner().When("scutil", "--proxy", string.Empty, exitCode: 1);
        Assert.IsTrue(MacOsProxyConfigurationReader.Read(runner).IsEmpty);
    }

    [TestMethod]
    public void MacOsReader_NoCommandAvailable_IsEmpty()
    {
        Assert.IsTrue(MacOsProxyConfigurationReader.Read(new MissingProcessRunner()).IsEmpty);
    }

    [TestMethod]
    public void MacOsReader_WithNoRunner_DoesNotThrow()
    {
        Assert.IsNotNull(MacOsProxyConfigurationReader.Read());
    }

    [TestMethod]
    public void MacOsReader_RejectsANullRunner()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => MacOsProxyConfigurationReader.Read(null!));
    }

    private static ScriptedProcessRunner GnomeRunner(SystemProxyConfiguration unused)
    {
        _ = unused;
        return new ScriptedProcessRunner()
            .When("gsettings", "list-schemas", "org.gnome.system.proxy\norg.gnome.system.proxy.http\n")
            .When("gsettings", "get org.gnome.system.proxy mode", "'manual'\n")
            .When("gsettings", "get org.gnome.system.proxy ignore-hosts", "['localhost']\n")
            .When("gsettings", "get org.gnome.system.proxy.http host", "'proxy.corp.example'\n")
            .When("gsettings", "get org.gnome.system.proxy.http port", "8080\n")
            .When("gsettings", "get org.gnome.system.proxy.http enabled", "true\n")
            .When("gsettings", "get org.gnome.system.proxy.https host", "'secure.corp.example'\n")
            .When("gsettings", "get org.gnome.system.proxy.https port", "8443\n");
    }

    [TestMethod]
    public void LinuxReader_GnomeWins_OverEnvironment()
    {
        var settings = LinuxProxyConfigurationReader.Read(GnomeRunner(new SystemProxyConfiguration()),
            name => name == "HTTP_PROXY" ? "http://env.example:3128" : null);

        Assert.AreEqual(SystemProxySource.Gnome, settings.Source);
        Assert.AreEqual("proxy.corp.example", settings.FindStatic(isHttps: false)!.HostName);
    }

    [TestMethod]
    public void LinuxReader_WithoutGnome_FallsBackToTheEnvironment()
    {
        var runner = new ScriptedProcessRunner().When("gsettings", "list-schemas", "some-other-schema\n");

        var settings = LinuxProxyConfigurationReader.Read(runner,
            name => name == "HTTPS_PROXY" ? "http://env.example:3128" : null);

        Assert.AreEqual(SystemProxySource.Environment, settings.Source);
        Assert.AreEqual("env.example", settings.FindStatic(isHttps: true)!.HostName);
    }

    [TestMethod]
    public void LinuxReader_WithoutGsettings_FallsBackToTheEnvironment()
    {
        var settings = LinuxProxyConfigurationReader.Read(new MissingProcessRunner(),
            name => name == "ALL_PROXY" ? "socks5://socks.example:1080" : null);

        Assert.AreEqual(SystemProxySource.Environment, settings.Source);
        Assert.AreEqual("socks.example", settings.FindStatic(isHttps: false)!.HostName);
    }

    [TestMethod]
    public void LinuxReader_RejectsANullRunner()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => LinuxProxyConfigurationReader.ReadGnome(null!));
    }

    [TestMethod]
    public void KdeConfigPaths_IncludeTheUsualLocations()
    {
        var paths = LinuxProxyConfigurationReader.KdeConfigPaths();

        Assert.IsTrue(paths.Count > 0);
        foreach (var path in paths)
            StringAssert.EndsWith(path, "kioslaverc");
    }

    [TestMethod]
    public void LinuxReader_WithNoRunner_DoesNotThrow()
    {
        Assert.IsNotNull(LinuxProxyConfigurationReader.Read());
    }
}

[TestClass]
public class ScriptUpstreamProxyResolverTests
{
    private const string Script =
        "function FindProxyForURL(url, host) { if (dnsDomainIs(host, \".internal\")) { return \"DIRECT\"; } " +
        "return \"PROXY proxy.corp:8080; DIRECT\"; }";

    [TestMethod]
    public async Task Resolve_ScriptText_EvaluatesToOrderedCandidates()
    {
        using var resolver = new ScriptUpstreamProxyResolver(Script, () => []);

        Assert.AreEqual(SystemProxySource.Wpad, resolver.Source);
        Assert.IsTrue(resolver.UsesScript);
        Assert.IsNull(resolver.ScriptUri);

        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);

        Assert.AreEqual(2, candidates.Count);
        Assert.AreEqual("proxy.corp", candidates[0].HostName);
        Assert.AreEqual(8080, candidates[0].Port);
        Assert.IsTrue(candidates[1].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_ScriptText_BypassAnswerIsDirect()
    {
        using var resolver = new ScriptUpstreamProxyResolver(Script, () => []);
        var candidates = await resolver.ResolveAsync(new Uri("https://host.internal/"), CancellationToken.None);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_SelfProxyFromScript_IsFiltered()
    {
        using var resolver = new ScriptUpstreamProxyResolver(
            "function FindProxyForURL(u, h) { return \"PROXY 127.0.0.1:8080; DIRECT\"; }", () => [8080]);
        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);

        Assert.AreEqual(1, candidates.Count, "The self-referential proxy is dropped.");
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_RemoteProxyOnTheSamePort_IsKept()
    {
        using var resolver = new ScriptUpstreamProxyResolver(Script, () => [8080]);
        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);

        Assert.AreEqual("proxy.corp", candidates[0].HostName,
            "A same-port proxy on a remote host is a real upstream, not a loop.");
    }

    [TestMethod]
    public async Task Resolve_ScriptTextWithoutPorts_UsesTheDefaults()
    {
        using var resolver = new ScriptUpstreamProxyResolver(
            "function FindProxyForURL(u, h) { return \"SOCKS5 socks.corp\"; }", () => []);

        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
        Assert.AreEqual(1080, candidates[0].Port);
        Assert.AreEqual(Models.ExternalProxyType.Socks5, candidates[0].ProxyType);
    }

    [TestMethod]
    public async Task Resolve_BrokenScriptText_IsDirect()
    {
        using var resolver = new ScriptUpstreamProxyResolver("this is not a script", () => []);
        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);

        Assert.AreEqual(1, candidates.Count);
        Assert.IsTrue(candidates[0].IsDirect, "A faulty script must degrade to DIRECT, never fail the request.");
    }

    [TestMethod]
    public async Task Resolve_ScriptWithoutTheEntryPoint_IsDirect()
    {
        using var resolver = new ScriptUpstreamProxyResolver(
            "function Other(u, h) { return \"PROXY a:1\"; }", () => []);

        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_FileUri_LoadsAndEvaluates()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-pac-" + Guid.NewGuid().ToString("N") + ".pac");
        File.WriteAllText(path, Script);
        try
        {
            using var resolver = new ScriptUpstreamProxyResolver(new Uri(path), () => []);
            Assert.AreEqual(SystemProxySource.PacScript, resolver.Source);
            Assert.AreEqual(new Uri(path), resolver.ScriptUri);

            var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
            Assert.AreEqual("proxy.corp", candidates[0].HostName);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Resolve_UnreadableFileUri_IsDirect()
    {
        var missing = new Uri(Path.Combine(Path.GetTempPath(),
            "twp-pac-" + Guid.NewGuid().ToString("N") + ".pac"));
        using var resolver = new ScriptUpstreamProxyResolver(missing, () => []);

        var candidates = await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None);
        Assert.IsTrue(candidates[0].IsDirect);
    }

    [TestMethod]
    public async Task Resolve_FileUri_LoadsTheScriptOnlyOnce()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-pac-" + Guid.NewGuid().ToString("N") + ".pac");
        File.WriteAllText(path, Script);
        try
        {
            using var resolver = new ScriptUpstreamProxyResolver(new Uri(path), () => []);
            Assert.AreEqual("proxy.corp",
                (await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None))[0].HostName);

            // Removing the script after the first resolution proves the cached evaluator is reused:
            // a second load would fail and degrade to DIRECT.
            File.Delete(path);

            Assert.AreEqual("proxy.corp",
                (await resolver.ResolveAsync(new Uri("https://other.example/"), CancellationToken.None))[0].HostName);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [TestMethod]
    public async Task Resolve_AfterDispose_DoesNotResurrectTheScript()
    {
        var path = Path.Combine(Path.GetTempPath(), "twp-pac-" + Guid.NewGuid().ToString("N") + ".pac");
        File.WriteAllText(path, Script);
        try
        {
            var resolver = new ScriptUpstreamProxyResolver(new Uri(path), () => []);
            Assert.AreEqual("proxy.corp",
                (await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None))[0].HostName);

            resolver.Dispose();

            // Dispose drops the cached evaluator and closes the resolver, so a later resolution answers
            // DIRECT instead of reloading a script the owner has already released.
            File.Delete(path);
            Assert.IsTrue(
                (await resolver.ResolveAsync(new Uri("https://example.com/"), CancellationToken.None))[0].IsDirect);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [TestMethod]
    public void FilterSelf_RemovesSelfReferencesAndKeepsOneDirect()
    {
        var filtered = ScriptUpstreamProxyResolver.FilterSelf(new List<SystemProxyCandidate>
        {
            SystemProxyCandidate.Create("127.0.0.1", 8080),
            SystemProxyCandidate.Create("proxy.corp", 8080),
            SystemProxyCandidate.Direct,
            SystemProxyCandidate.Direct,
        }, [8080]);

        Assert.AreEqual(2, filtered.Count);
        Assert.AreEqual("proxy.corp", filtered[0].HostName);
        Assert.IsTrue(filtered[1].IsDirect);
    }

    [TestMethod]
    public void FilterSelf_AllSelfReferences_LeavesDirect()
    {
        var filtered = ScriptUpstreamProxyResolver.FilterSelf(new List<SystemProxyCandidate>
        {
            SystemProxyCandidate.Create("127.0.0.1", 8080),
            SystemProxyCandidate.Create("localhost", 8080),
        }, [8080]);

        Assert.AreEqual(1, filtered.Count);
        Assert.IsTrue(filtered[0].IsDirect);
    }

    [TestMethod]
    public void FilterSelf_RejectsNulls()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            ScriptUpstreamProxyResolver.FilterSelf(null!, []));
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            ScriptUpstreamProxyResolver.FilterSelf([SystemProxyCandidate.Direct], null!));
    }

    [TestMethod]
    public void Constructor_RejectsNullScript()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new ScriptUpstreamProxyResolver((string)null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => new ScriptUpstreamProxyResolver((Uri)null!));
    }

    [TestMethod]
    public void Dispose_IsIdempotent()
    {
        var resolver = new ScriptUpstreamProxyResolver(Script, () => []);
        resolver.Dispose();
        resolver.Dispose();
        var disposed = (bool)typeof(ScriptUpstreamProxyResolver)
            .GetField("disposed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(resolver)!;
        Assert.IsTrue(disposed, "Dispose marks the resolver disposed");
    }
}
