using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Inspector.Services;

/// <summary>What kind of Linux desktop this process was started from.</summary>
internal enum LinuxSessionKind
{
    /// <summary>Not Linux, or the session cannot be classified.</summary>
    Unknown,

    /// <summary>A local console session: a real seat with an attached monitor.</summary>
    Local,

    /// <summary>A session reached over RDP/VNC. The "monitor" is a compositor virtual output.</summary>
    Remote,
}

/// <summary>
///     Detects whether Inspector is running in a locally-seated session or inside a remote
///     (RDP/VNC) desktop, so the window and the system proxy can be handled safely.
/// </summary>
/// <remarks>
///     <para>
///         Why this exists: on a headless host reached over GNOME Remote Desktop, mutter exposes a
///         single <em>virtual</em> output and no physical connector is connected. X11 clients that
///         run through the rootless XWayland there are added to mutter's client list but stay
///         iconified, so they never paint — while a native Wayland client draws normally. An X11
///         client cannot detect that about itself, so Inspector cannot simply ask "am I visible?".
///         Instead it decides up front whether this launch context is one where presenting a window
///         is expected, and refuses to take over the system proxy when it is not.
///     </para>
///     <para>
///         Every seam is injectable so the decision is unit-testable without a desktop.
///     </para>
/// </remarks>
internal static class LinuxSessionProbe
{
    /// <summary>Test seam: replaces the raw environment/DRM reads.</summary>
    internal static Func<LinuxSessionSnapshot>? SnapshotForTests { get; set; }

    /// <summary>Test seam: replaces <see cref="HasConnectedPhysicalOutput"/>.</summary>
    internal static Func<bool>? HasPhysicalOutputForTests { get; set; }

    /// <summary>True when the session looks like a remote desktop rather than a seated console.</summary>
    internal static bool IsRemoteDesktop() => Classify() == LinuxSessionKind.Remote;

    /// <summary>
    ///     True when this process has a desktop to draw on at all. A headless test host (and CI) has
    ///     neither <c>DISPLAY</c> nor <c>WAYLAND_DISPLAY</c>, so there is no user who could be left
    ///     without a window to click. The proxy guard must not fire there: it would only disable a
    ///     feature that nothing could turn back on.
    /// </summary>
    internal static bool HasGraphicalSession()
    {
        if (!OperatingSystem.IsLinux() && !TreatAsLinuxForTests)
            return true;

        var snapshot = SnapshotForTests?.Invoke() ?? ReadSnapshot();
        return snapshot.HasDisplay == true;
    }

    /// <summary>
    ///     True when auto-enabling the system proxy must be skipped: a remote desktop that also has a
    ///     display, i.e. a user who can see the app but may not get a window for it.
    /// </summary>
    internal static bool ShouldSuppressSystemProxyTakeover() =>
        HasGraphicalSession() && IsRemoteDesktop();

    /// <summary>
    ///     Lets tests that assert local-desktop proxy behavior opt out of the remote-session guard.
    ///     Production never sets this; a UI test running on a headless-over-RDP build agent is not a
    ///     user who could be locked out.
    /// </summary>
    internal static bool SuppressionDisabled { get; set; }

    /// <summary>
    ///     Lets a test drive the classification on any host. The probe is Linux-only, but the
    ///     decision logic is pure and worth covering on every CI OS; without this the injected
    ///     snapshot is ignored off Linux and the tests assert Unknown.
    /// </summary>
    internal static bool TreatAsLinuxForTests { get; set; }

    /// <summary>Classifies the current process' session.</summary>
    internal static LinuxSessionKind Classify()
    {
        if (!OperatingSystem.IsLinux() && !TreatAsLinuxForTests)
            return LinuxSessionKind.Unknown;

        var snapshot = SnapshotForTests?.Invoke() ?? ReadSnapshot();

        // An explicit RDP/VNC marker from the compositor or the remote-desktop daemon.
        if ((snapshot.RemoteMarkers?.Count ?? 0) > 0)
            return LinuxSessionKind.Remote;

        // No physical connector is connected: the only output is the compositor's virtual one.
        // That is the headless-over-RDP shape, and it is also how a VM with no display looks.
        var hasPhysical = HasPhysicalOutputForTests?.Invoke() ?? HasConnectedPhysicalOutput();
        if (!hasPhysical)
            return LinuxSessionKind.Remote;

        return LinuxSessionKind.Local;
    }

    /// <summary>The raw inputs the classification uses. Split out so tests can supply them.</summary>
    internal sealed record LinuxSessionSnapshot(
        IReadOnlyList<string>? RemoteMarkers,
        string? SessionType,
        string? Desktop,
        bool? HasDisplay = null);

    /// <summary>Reads the environment for remote-desktop markers.</summary>
    internal static LinuxSessionSnapshot ReadSnapshot()
    {
        var markers = new List<string>();

        // GNOME Remote Desktop exports these into the session it hands over.
        if (!string.IsNullOrEmpty(Env("GNOME_REMOTE_DESKTOP_SESSION")))
            markers.Add("GNOME_REMOTE_DESKTOP_SESSION");
        if (!string.IsNullOrEmpty(Env("RDP_SESSION")) || !string.IsNullOrEmpty(Env("XRDP_SESSION")))
            markers.Add("RDP_SESSION");

        // Wayland compositor name: "Meta-0" style virtual outputs are described in the DRM probe,
        // but a remote-capable compositor also reports itself here.
        if (string.Equals(Env("XDG_SESSION_DESKTOP"), "gnome-remote-desktop", StringComparison.OrdinalIgnoreCase))
            markers.Add("XDG_SESSION_DESKTOP");

        return new LinuxSessionSnapshot(
            markers,
            Env("XDG_SESSION_TYPE"),
            Env("XDG_CURRENT_DESKTOP"),
            HasDisplay: !string.IsNullOrEmpty(Env("WAYLAND_DISPLAY")) || !string.IsNullOrEmpty(Env("DISPLAY")));
    }

    /// <summary>
    ///     True when at least one DRM connector reports "connected". A headless host or a
    ///     VM reached over RDP has every connector disconnected.
    /// </summary>
    internal static bool HasConnectedPhysicalOutput()
    {
        try
        {
            const string drm = "/sys/class/drm";
            if (!Directory.Exists(drm))
                return true; // Not a DRM system we understand; assume a real display.

            var statuses = Directory.GetDirectories(drm)
                .Where(d => Path.GetFileName(d).Contains('-')) // card0-DP-1, card0-HDMI-A-1
                .Select(d => Path.Combine(d, "status"))
                .Where(File.Exists)
                .Select(TryReadStatus)
                .Where(s => s is not null)
                .ToList();

            // No connector files at all: cannot tell, so do not claim the session is remote.
            if (statuses.Count == 0)
                return true;

            return statuses.Any(s => string.Equals(s, "connected", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // Fail open: never block startup on a permissions problem.
        }
    }

    private static string? TryReadStatus(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name);
}
