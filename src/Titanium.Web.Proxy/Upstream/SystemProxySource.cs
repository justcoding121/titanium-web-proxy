namespace Titanium.Web.Proxy.Upstream;

/// <summary>Where a <see cref="SystemProxyResolution" /> came from.</summary>
public enum SystemProxySource
{
    /// <summary>Nothing was configured, or the platform has no readable configuration.</summary>
    Unknown = 0,

    /// <summary>WinINet (Internet Options) current-user configuration.</summary>
    WindowsWinInet = 1,

    /// <summary>Machine-wide WinHTTP proxy configuration (<c>netsh winhttp</c>).</summary>
    WindowsWinHttp = 2,

    /// <summary>macOS system configuration (<c>scutil --proxy</c>).</summary>
    MacOs = 3,

    /// <summary>GNOME <c>org.gnome.system.proxy</c> settings.</summary>
    Gnome = 4,

    /// <summary>KDE <c>kioslaverc</c> settings.</summary>
    Kde = 5,

    /// <summary><c>HTTP_PROXY</c> / <c>HTTPS_PROXY</c> / <c>ALL_PROXY</c> / <c>NO_PROXY</c> environment.</summary>
    Environment = 6,

    /// <summary>A proxy auto-configuration script resolved to directives.</summary>
    PacScript = 7,

    /// <summary>The auto-configuration script was discovered through WPAD.</summary>
    Wpad = 8,
}
