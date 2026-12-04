using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Titanium.Inspector.Services;
using Titanium.Web.Proxy.Helpers;
using Titanium.Web.Proxy.Http3;

namespace Titanium.Inspector;

// Bundle id: com.justcoding121.titaniuminspector
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Any(static a => string.Equals(a, "--clear-system-proxy", StringComparison.Ordinal)))
        {
            InstalledProxyCleanup.ForceClear();
            return;
        }

        if (args.Any(static a => string.Equals(a, "--uninstall", StringComparison.Ordinal)))
        {
            RunLinuxUninstall(args);
            return;
        }

        // Removing the Dock tile is separate from --uninstall because the tile outlives the
        // bundle: a user who already trashed the app has no --uninstall left to run.
        if (args.Any(static a => string.Equals(a, "--remove-dock-shortcut", StringComparison.Ordinal)))
        {
            Environment.ExitCode = MacDockCleanup.Run();
            return;
        }
        // Framework-dependent macOS Debug: System.Net.Quic does not search BaseDirectory for
        // libmsquic; relaunch with DYLD_FALLBACK when natives were copied beside the apphost.
        // On Linux, leftover root-owned OpenSSL beside MsQuic must stop before MsQuic loads.
        var blockedOpenSsl = Http3NativeBootstrap.EnsureAppLocalMsQuicVisible(args);
        if (blockedOpenSsl.Count > 0)
        {
            ShowBlockedOpenSslAndExit(args, blockedOpenSsl);
            return;
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex) when (IsXOpenDisplayFailure(ex))
        {
            // Avalonia 11.2 always initializes X11 on Linux. XOpenDisplay throws when DISPLAY
            // is missing or this process has no X authority (package scripts, SSH). Leaving the
            // exception unhandled aborts the process, which Ubuntu records as a crash report.
            Console.Error.WriteLine(
                "Titanium Inspector could not open the X display ({0}).",
                ex.Message);
            Console.Error.WriteLine(
                "Start it from the desktop session so it can use the existing display.");
            Environment.ExitCode = 1;
        }
    }

    /// <summary>
    ///     <c>--uninstall</c>: remove the proxy, root CA trust and launchers. The deb/rpm pre-remove
    ///     scripts and the shell uninstaller call this on Linux; Windows and macOS use
    ///     <see cref="DesktopUninstall"/> so Help -&gt; Uninstall works everywhere.
    /// </summary>
    private static void RunLinuxUninstall(string[] args)
    {
        var purgeData = args.Any(static a => string.Equals(a, "--purge-data", StringComparison.Ordinal));

        if (!OperatingSystem.IsLinux())
        {
            Environment.ExitCode = DesktopUninstall.Run(new DesktopUninstallOptions { PurgeData = purgeData });
            return;
        }

        var options = new LinuxUninstallOptions
        {
            PurgeData = purgeData,
            System = args.Any(static a => string.Equals(a, "--system", StringComparison.Ordinal)),
        };
#pragma warning disable CA1416 // guarded by the OperatingSystem.IsLinux check above
        Environment.ExitCode = LinuxUninstall.Run(options);
#pragma warning restore CA1416
    }

    private static void ShowBlockedOpenSslAndExit(string[] args, IReadOnlyList<string> blockedPaths)
    {
        var message = Http3NativeBootstrap.FormatBlockedOpenSslMessage(blockedPaths);
        Environment.SetEnvironmentVariable("TITANIUM_INSPECTOR_SKIP_AUTO_MAINWINDOW", "1");
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, desktop =>
            {
                var text = new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(16),
                };
                var ok = new Button
                {
                    Content = "OK",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(16),
                    MinWidth = 88,
                };
                var root = new DockPanel();
                DockPanel.SetDock(ok, Dock.Bottom);
                root.Children.Add(ok);
                root.Children.Add(text);
                var window = new Window
                {
                    Title = "Titanium Inspector",
                    Width = 560,
                    Height = 320,
                    CanResize = false,
                    Content = root,
                };
                ok.Click += (_, _) => window.Close();
                window.Closed += (_, _) => desktop.Shutdown(1);
                desktop.MainWindow = window;
            });
            Environment.ExitCode = 1;
        }
        catch (Exception ex) when (IsXOpenDisplayFailure(ex))
        {
            Console.Error.WriteLine(message);
            Environment.ExitCode = 1;
        }
    }

    internal static bool IsXOpenDisplayFailure(Exception ex)
    {
        for (var current = ex; current != null; current = current.InnerException)
        {
            if (current.Message.Contains("XOpenDisplay failed", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        // UsePlatformDetect registers X11; Wayland is opted into explicitly below.
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect();

        // Linux: use native Wayland when a compositor is actually reachable, X11 otherwise.
        //
        // Why Wayland at all: on a headless host reached over GNOME Remote Desktop, mutter exposes
        // only a virtual output and Xwayland runs rootless. X11 clients started there are added to
        // the compositor's client list but stay iconified, so Inspector creates its window and never
        // paints. The same build as a native Wayland client draws normally.
        //
        // Why NOT UseWaylandWithFallback: measured here, it does not fall back. With no compositor
        // reachable it leaves the process running with no window and never opens an X11 connection,
        // so a plain X11 session or a direct monitor showed nothing at all. Probing for the socket
        // first keeps the Wayland win without that failure mode.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (WaylandDisplayIsReachable())
            {
                builder = builder
                    .UseWayland()
                    .With(new WaylandPlatformOptions
                    {
                        // GNOME matches a Wayland window to its .desktop entry by app_id. Without this
                        // the window has a title but no app_id, so the dock shows a generic gear.
                        // StartupWMClass only covers X11.
                        AppId = "titanium-inspector",
                    });
            }
        }

        builder = builder.WithInterFont();

        // macOS: host menus/context menus as overlay popups instead of child NSWindows.
        // Without this, Menu and ContextMenu often fail to open when Inspector is launched from
        // a fullscreen host (Cursor/Rider/iTerm) — AvaloniaUI/Avalonia#15178 / #17264.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            builder = builder.With(new AvaloniaNativePlatformOptions
            {
                OverlayPopups = true,
            });
        }

#if DEBUG
        // Avalonia Trace is typically sync; keep it Debug-only so published builds never
        // push framework noise through a blocking Trace listener.
        builder = builder.LogToTrace();
#endif
        return builder;
    }

    /// <summary>
    ///     True when <c>WAYLAND_DISPLAY</c> names a socket this process can actually connect to.
    /// </summary>
    /// <remarks>
    ///     A stale <c>WAYLAND_DISPLAY</c> is common (a leftover variable, or a session that dropped
    ///     its compositor). Selecting the Wayland platform on the variable alone would then leave
    ///     the process with no window at all, so the socket is checked first and X11 stays the
    ///     fallback.
    /// </remarks>
    internal static bool WaylandDisplayIsReachable()
    {
        try
        {
            var display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
            if (string.IsNullOrEmpty(display))
                return false;

            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            var path = Path.IsPathRooted(display)
                ? display
                : Path.Combine(runtimeDir ?? "", display);

            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
