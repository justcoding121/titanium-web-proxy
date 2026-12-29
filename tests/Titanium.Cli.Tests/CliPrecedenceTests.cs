using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;
using Titanium.Web.Proxy;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Cli.Tests;

[TestClass]
public class CliPrecedenceTests
{
    [TestMethod]
    public void Zone_CliFlagBeatsEnvironmentWhichBeatsConfig()
    {
        var previous = Environment.GetEnvironmentVariable("TITANIUM_ZONE");
        try
        {
            var server = new ServerConfig { LocalZone = "config-zone" };
            Environment.SetEnvironmentVariable("TITANIUM_ZONE", null);
            Assert.AreEqual("config-zone", RunCommand.ResolveLocalZone(server, null));

            Environment.SetEnvironmentVariable("TITANIUM_ZONE", "  env-zone  ");
            Assert.AreEqual("env-zone", RunCommand.ResolveLocalZone(server, null));
            Assert.AreEqual("cli-zone", RunCommand.ResolveLocalZone(server, "cli-zone"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_ZONE", previous);
        }
    }

    [TestMethod]
    public void ManagedStack_CliFlagBeatsEnvironmentWhichBeatsConfig()
    {
        var previous = Environment.GetEnvironmentVariable("TITANIUM_MANAGED_STACK");
        try
        {
            using var proxy = new ProxyServer(userTrustRootCertificate: false);
            ServerConfigApplier.Apply(proxy, new ServerConfig { ManagedStack = false });
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", "1");

            RunCommand.ApplyManagedStackOverride(proxy, RunCommand.ParseManagedStack(["run"]));
            Assert.IsTrue(proxy.UseManagedTlsStack, "environment beats the config file");
            Assert.IsTrue(proxy.UseManagedQuicStack);

            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", "true");
            RunCommand.ApplyManagedStackOverride(proxy, RunCommand.ParseManagedStack(["run", "--managed-stack=false"]));
            Assert.IsFalse(proxy.UseManagedTlsStack, "the CLI flag beats the environment");
            Assert.IsFalse(proxy.UseManagedQuicStack);

            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", null);
            RunCommand.ApplyManagedStackOverride(proxy, RunCommand.ParseManagedStack(["run"]));
            Assert.IsFalse(proxy.UseManagedTlsStack, "without flag or environment the config file value stays");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TITANIUM_MANAGED_STACK", previous);
        }
    }

    [TestMethod]
    public void LinuxTransport_CliFlagBeatsConfig()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        ServerConfigApplier.Apply(proxy, new ServerConfig { LinuxTransport = "Epoll" });
        Assert.AreEqual(LinuxTransportMode.Epoll, proxy.LinuxTransport);

        Environment.SetEnvironmentVariable("TITANIUM_LINUX_EPOLL", null);
        var cli = RunCommand.ParseLinuxTransport(["run", "--linux-transport=IoUring"]);
        RunCommand.ApplyLinuxTransportOverride(proxy, cli);
        Assert.AreEqual(LinuxTransportMode.IoUring, proxy.LinuxTransport);

        RunCommand.ApplyLinuxTransportOverride(proxy, RunCommand.ParseLinuxTransport(["run"]));
        Assert.AreEqual(LinuxTransportMode.IoUring, proxy.LinuxTransport, "no CLI flag leaves the applied value");
    }

    [TestMethod]
    public async Task OverloadProtectionHost_RescalesAutomaticallyOnHardwareLimitsChanged()
    {
        using var proxy = new ProxyServer(userTrustRootCertificate: false);
        var limits = new EffectiveHardwareLimits(4, 1024L);
        proxy.HardwareLimitsProbe = () => limits;
        Assert.IsFalse(proxy.RefreshHardwareLimits());

        await using var host = new OverloadProtectionHost(proxy, probeHardwareLimits: () => limits);
        host.Apply(new OverloadConfig { Enabled = true, IntervalMs = 10_000 });
        Assert.AreEqual(limits, host.CurrentLimits);

        limits = new EffectiveHardwareLimits(2, 512L);
        Assert.IsTrue(proxy.RefreshHardwareLimits());
        Assert.AreEqual(limits, host.CurrentLimits, "the host rescales without Apply being called again");
        Assert.IsTrue(host.IsRunning, "the sampling loop keeps running across the rescale");

        await host.DisposeAsync();
        limits = new EffectiveHardwareLimits(1, 256L);
        Assert.IsTrue(proxy.RefreshHardwareLimits());
        Assert.IsFalse(host.IsRunning);
    }
}
