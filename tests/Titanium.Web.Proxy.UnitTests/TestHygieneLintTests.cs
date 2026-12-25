using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public partial class TestHygieneLintTests
{
    [GeneratedRegex(@"BindAddress\s*=\s*IPAddress\.(Any|IPv6Any)\b")]
    private static partial Regex BindAddressAny();

    [GeneratedRegex(@"\.Bind\(\s*new IPEndPoint\(\s*IPAddress\.(Any|IPv6Any)\b")]
    private static partial Regex BindEndpointAny();

    [GeneratedRegex(@"TcpListener\(\s*IPAddress\.(Any|IPv6Any)\b")]
    private static partial Regex TcpListenerAny();

    [GeneratedRegex(@"TcpListener\.Create\s*\(")]
    private static partial Regex TcpListenerCreate();

    [GeneratedRegex(@"host:\s*""?(0\.0\.0\.0|::|\*)""?")]
    private static partial Regex WildcardHost();

    [GeneratedRegex(@"new\s+UdpClient\s*\(\s*new\s+IPEndPoint\s*\(\s*IPAddress\.(Any|IPv6Any)\b")]
    private static partial Regex UdpClientEndpointAny();

    [GeneratedRegex(@"(?<name>[A-Za-z_]\w*)\s*=\s*new\s+(?:System\.Net\.Sockets\.)?(?<kind>Socket|UdpClient)\s*\((?<args>[^)]*)\)|(?<kind>Socket|UdpClient)\s+(?<name>[A-Za-z_]\w*)\s*=\s*new\s*\((?<args>[^)]*)\)")]
    private static partial Regex UdpCreationMatch();

    private static readonly string[] SharedSuppressRootStoreUiPath =
    [
        "tests/Titanium.TestKit/Shared/SuppressRootStoreUiModuleInit.cs",
    ];

    [TestMethod]
    public void WildcardBindSample_IsReported()
    {
        var hits = FindHits("sample.cs", "options.BindAddress = IPAddress." + "IPv6Any;");
        Assert.AreEqual(1, hits.Count);
    }

    [TestMethod]
    public void UnboundUdpConnectAndSendSample_IsReported()
    {
        var source = "using (var udp = new " +
            "Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))\n" +
            "{\n" +
            "    udp.Connect(listener.LocalEndPoint);\n" +
            "    udp.Send(new byte[] { 0x40, 0x01 });\n" +
            "}";
        var hits = FindHits("sample.cs", source);
        Assert.AreEqual(1, hits.Count);
        StringAssert.Contains(hits[0], "sample.cs:3:");
    }

    [TestMethod]
    public void LoopbackBoundUdpConnectAndSendSample_IsNotReported()
    {
        var source = "using (var udp = new " +
            "Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))\n" +
            "{\n" +
            "    udp.Bind(new IPEndPoint(IPAddress.Loopback, 0));\n" +
            "    udp.Connect(listener.LocalEndPoint);\n" +
            "    udp.Send(new byte[] { 0x40, 0x01 });\n" +
            "}";
        var hits = FindHits("sample.cs", source);
        Assert.AreEqual(0, hits.Count);
    }

    [TestMethod]
    public void UdpSocketOnLastLineSample_DoesNotThrow()
    {
        var source = "// unbound socket on the last line\n" +
            "using var udp = new " +
            "Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);";
        var hits = FindHits("sample.cs", source);
        Assert.AreEqual(0, hits.Count);
    }

    [TestMethod]
    public void Tests_DoNotBindAWildcardWithoutAnAllowlistReason()
    {
        var root = FindRepoRoot();
        var allow = LoadAllowlist(Path.Combine(root, "tests", "test-hygiene-allowlist.json"));
        var hits = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (var hit in FindHits(relative, File.ReadAllText(file)))
            {
                if (!allow.Any(entry =>
                        string.Equals(entry.File, relative, StringComparison.OrdinalIgnoreCase) &&
                        hit.Contains(entry.Contains, StringComparison.Ordinal)))
                {
                    hits.Add(hit);
                }
            }
        }

        Assert.AreEqual(0, hits.Count, string.Join(Environment.NewLine, hits));
    }

    [TestMethod]
    public void EveryTestProject_LinksTheSharedInitializerAndRunsettings()
    {
        var root = FindRepoRoot();
        var props = File.ReadAllText(Path.Combine(root, "tests", "Directory.Build.props"));
        StringAssert.Contains(props, "test.runsettings");
        StringAssert.Contains(props, "SuppressRootStoreUiModuleInit.cs");
        StringAssert.Contains(props, "TwpStoreLeakGuard.cs");

        var copies = Directory.EnumerateFiles(Path.Combine(root, "tests"), "SuppressRootStoreUiModuleInit.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .ToList();
        CollectionAssert.AreEqual(SharedSuppressRootStoreUiPath, copies);

        foreach (var project in Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories))
        {
            var name = Path.GetFileNameWithoutExtension(project);
            if (name is "Titanium.TestKit" or "Titanium.Web.Proxy.TestPlugins")
            {
                continue;
            }

            var xml = File.ReadAllText(project);
            StringAssert.Contains(xml, "Microsoft.NET.Test.Sdk", $"{name} is not a test project");
        }
    }

    private static List<string> FindHits(string relativePath, string text)
    {
        var hits = new List<string>();
        var lineNumber = 0;
        foreach (var line in text.Split('\n'))
        {
            lineNumber++;
            if (BindAddressAny().IsMatch(line) ||
                BindEndpointAny().IsMatch(line) ||
                TcpListenerAny().IsMatch(line) ||
                TcpListenerCreate().IsMatch(line) ||
                UdpClientEndpointAny().IsMatch(line) ||
                line.Contains("Listen" + "AnyIP", StringComparison.Ordinal) ||
                line.Contains("http://" + "+", StringComparison.Ordinal) ||
                WildcardHost().IsMatch(line))
            {
                hits.Add($"{relativePath}:{lineNumber}: {line.Trim()}");
            }
        }

        hits.AddRange(FindUnboundUdpHits(relativePath, text));
        return hits;
    }

    private static List<string> FindUnboundUdpHits(string relativePath, string text)
    {
        var hits = new List<string>();
        var lines = text.Split('\n');
        var creations = UdpCreationMatch().Matches(text);
        foreach (Match creation in creations)
        {
            var kind = creation.Groups["kind"].Value;
            var args = creation.Groups["args"].Value;
            if ((kind == "Socket" && !args.Contains("SocketType.Dgram", StringComparison.Ordinal)) ||
                (kind == "UdpClient" && args.Contains("IPEndPoint", StringComparison.Ordinal)))
            {
                continue;
            }
            var name = creation.Groups["name"].Value;
            var escaped = Regex.Escape(name);
            var next = creations.Cast<Match>()
                .Where(other => other.Index > creation.Index && other.Groups["name"].Value == name)
                .Select(other => other.Index)
                .DefaultIfEmpty(text.Length)
                .First();
            var segment = text.Substring(creation.Index, next - creation.Index);
            var usage = Regex.Match(segment, @"\b" + escaped + @"\s*\.\s*(?:Client\s*\.\s*)?(?:Connect|ConnectAsync|Send|SendTo|SendToAsync|SendAsync)\s*\(");
            if (!usage.Success)
            {
                continue;
            }
            var beforeUsage = segment.Substring(0, usage.Index);
            if (Regex.IsMatch(beforeUsage, @"\b" + escaped + @"\s*\.\s*(?:Client\s*\.\s*)?Bind\s*\(|\b[A-Za-z0-9_]*Bind[A-Za-z0-9_]*\s*\([^;]*\b" + escaped + @"\b"))
            {
                continue;
            }
            var hitLine = LineNumberAt(text, creation.Index + usage.Index);
            hits.Add($"{relativePath}:{hitLine}: {lines[hitLine - 1].Trim()}");
        }
        return hits;
    }

    private static int LineNumberAt(string text, int offset)
    {
        var line = 1;
        for (var i = 0; i < offset && i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    private static List<AllowEntry> LoadAllowlist(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(entry => new AllowEntry(
                entry.GetProperty("file").GetString() ?? "",
                entry.GetProperty("contains").GetString() ?? ""))
            .ToList();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "Titanium.Web.Proxy.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        Assert.Fail("Could not find the repository root from the test output directory.");
        return "";
    }

    private sealed record AllowEntry(string File, string Contains);
}
