using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Cli.Tests;

[TestClass]
public sealed class MacSocketDefaultsTests
{
    [TestMethod]
    public void ApplyMacSocketDefaults_NonApple_LeavesTheEnvironmentAlone()
    {
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        Program.ApplyMacSocketDefaults(macOS: false, _ => null, (name, value) => writes[name] = value);
        Assert.AreEqual(0, writes.Count);
    }

    [TestMethod]
    public void ApplyMacSocketDefaults_Apple_FillsOnlyUnsetSocketKnobs()
    {
        var existing = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT"] = "4",
        };
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        Program.ApplyMacSocketDefaults(
            macOS: true,
            name => existing.TryGetValue(name, out var value) ? value : null,
            (name, value) => writes[name] = value);

        Assert.AreEqual("1", writes["DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS"]);
        Assert.AreEqual("0", writes["DOTNET_ThreadPool_UnfairSemaphoreSpinLimit"]);
        Assert.IsFalse(writes.ContainsKey("DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT"));
    }

    [TestMethod]
    public void ApplyMacSocketDefaults_Apple_SetsEveryKnobWhenAbsent()
    {
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        Program.ApplyMacSocketDefaults(macOS: true, _ => null, (name, value) => writes[name] = value);

        Assert.AreEqual("1", writes["DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS"]);
        Assert.AreEqual("1", writes["DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT"]);
        Assert.AreEqual("0", writes["DOTNET_ThreadPool_UnfairSemaphoreSpinLimit"]);
        Assert.AreEqual(3, writes.Count);
    }

    [TestMethod]
    public void ApplyMacSocketDefaults_Apple_PreservesExplicitValues()
    {
        var existing = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_SYSTEM_NET_SOCKETS_INLINE_COMPLETIONS"] = "0",
            ["DOTNET_SYSTEM_NET_SOCKETS_THREAD_COUNT"] = "8",
            ["DOTNET_ThreadPool_UnfairSemaphoreSpinLimit"] = "4",
        };
        var writes = new Dictionary<string, string>(StringComparer.Ordinal);
        Program.ApplyMacSocketDefaults(
            macOS: true,
            name => existing.TryGetValue(name, out var value) ? value : null,
            (name, value) => writes[name] = value);

        Assert.AreEqual(0, writes.Count);
    }
}
