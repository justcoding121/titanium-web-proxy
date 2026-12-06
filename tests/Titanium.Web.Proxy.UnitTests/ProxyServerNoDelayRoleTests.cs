#pragma warning disable TWP001
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Web.Proxy.UnitTests;

/// <summary>
///     TCP_NODELAY is decided per socket role (client-facing, origin-facing). Unset roles inherit the global
///     <see cref="ProxyServer.NoDelay" />, which keeps its default of true.
/// </summary>
[TestClass]
public class ProxyServerNoDelayRoleTests
{
    [TestMethod]
    public void Defaults_KeepNagleOffOnBothRoles()
    {
        using var proxy = new ProxyServer();

        Assert.IsTrue(proxy.NoDelay);
        Assert.IsNull(proxy.ClientNoDelay);
        Assert.IsNull(proxy.OriginNoDelay);
        Assert.IsTrue(proxy.EffectiveClientNoDelay);
        Assert.IsTrue(proxy.EffectiveOriginNoDelay);
    }

    [TestMethod]
    public void UnsetRoles_InheritTheGlobalValue()
    {
        using var proxy = new ProxyServer { NoDelay = false };

        Assert.IsFalse(proxy.EffectiveClientNoDelay);
        Assert.IsFalse(proxy.EffectiveOriginNoDelay);
    }

    [TestMethod]
    public void RoleOverride_WinsOverTheGlobalValueForThatRoleOnly()
    {
        using var proxy = new ProxyServer { NoDelay = true, ClientNoDelay = false };

        Assert.IsFalse(proxy.EffectiveClientNoDelay);
        Assert.IsTrue(proxy.EffectiveOriginNoDelay);

        proxy.NoDelay = false;
        proxy.OriginNoDelay = true;

        Assert.IsFalse(proxy.EffectiveClientNoDelay);
        Assert.IsTrue(proxy.EffectiveOriginNoDelay);
    }
}
