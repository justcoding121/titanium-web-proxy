using System;
using System.Collections.Generic;
using System.IO;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Web.Proxy.Upstream;

/// <summary>
///     Reads and normalizes the macOS proxy configuration with <c>scutil --proxy</c>.
///     <para>
///         macOS keeps its proxy configuration in the system configuration daemon, and
///         <c>scutil --proxy</c> is the documented way to read the merged per-service view without
///         touching it. The command is launched read-only and its output is parsed by
///         <see cref="MacOsProxyConfigurationParser" />, which is pure and unit-tested.
///     </para>
/// </summary>
internal static class MacOsProxyConfigurationReader
{
    /// <summary>Path to <c>scutil</c> on macOS.</summary>
    public const string ScutilPath = "/usr/sbin/scutil";

    /// <summary>Reads the effective configuration.</summary>
    /// <returns>The settings; empty when the command is unavailable or fails.</returns>
    public static SystemProxyConfiguration Read() => Read(new ProcessRunner());

    /// <summary>Reads the effective configuration with a supplied command runner (tests, embedders).</summary>
    /// <param name="runner">Runs the command.</param>
    /// <returns>The settings; empty when the command is unavailable or fails.</returns>
    internal static SystemProxyConfiguration Read(IProcessRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);
        try
        {
            var result = runner.Run(ScutilPath, "--proxy", timeout: TimeSpan.FromSeconds(5))
                         ?? runner.Run("scutil", "--proxy", timeout: TimeSpan.FromSeconds(5));

            if (result is null || !result.Succeeded) return new SystemProxyConfiguration { Source = SystemProxySource.MacOs };

            return MacOsProxyConfigurationParser.Parse(result.StandardOutput);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                       or UnauthorizedAccessException)
        {
            return new SystemProxyConfiguration { Source = SystemProxySource.MacOs };
        }
    }
}

/// <summary>
///     Reads and normalizes the Linux desktop proxy configuration, then the process environment.
///     </summary>
internal static class LinuxProxyConfigurationReader
{
    /// <summary>The GNOME proxy schema.</summary>
    public const string GnomeSchema = "org.gnome.system.proxy";

    /// <summary>Reads GNOME, then KDE, then environment.</summary>
    /// <param name="environment">
    ///     Reads one environment variable; defaults to <see cref="Environment.GetEnvironmentVariable(string)" />.
    /// </param>
    /// <returns>The settings; empty when nothing is configured.</returns>
    public static SystemProxyConfiguration Read(Func<string, string?>? environment = null) =>
        Read(new ProcessRunner(), environment);

    /// <summary>Reads GNOME, then KDE, then environment, with a supplied command runner.</summary>
    /// <param name="runner">Runs <c>gsettings</c>, or a fake in tests.</param>
    /// <param name="environment">Reads one environment variable.</param>
    /// <returns>The settings; empty when nothing is configured.</returns>
    internal static SystemProxyConfiguration Read(IProcessRunner runner, Func<string, string?>? environment = null)
    {
        var gnome = ReadGnome(runner);
        if (!gnome.IsEmpty) return gnome;

        var kde = ReadKde();
        if (!kde.IsEmpty) return kde;

        return EnvironmentProxyParser.Parse(environment ?? Environment.GetEnvironmentVariable);
    }

    /// <summary>Reads the GNOME schema through <c>gsettings get</c>.</summary>
    /// <param name="runner">Runs <c>gsettings</c>.</param>
    /// <returns>The settings; empty when <c>gsettings</c> is unavailable or the schema is absent.</returns>
    internal static SystemProxyConfiguration ReadGnome(IProcessRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);

        var available = runner.Run("gsettings", "list-schemas", timeout: TimeSpan.FromSeconds(5));
        if (available is null || !available.Succeeded ||
            !available.StandardOutput.Contains(GnomeSchema, StringComparison.Ordinal))
        {
            return new SystemProxyConfiguration { Source = SystemProxySource.Gnome };
        }

        return GnomeProxySettingsParser.Parse((suffix, key) =>
        {
            var result = runner.Run("gsettings", $"get {GnomeSchema}{suffix} {key}",
                timeout: TimeSpan.FromSeconds(5));
            return result is { Succeeded: true } ? result.StandardOutput.Trim() : null;
        });
    }

    /// <summary>Reads KDE's <c>kioslaverc</c> from the usual locations.</summary>
    /// <returns>The settings; empty when no file exists or it disables proxying.</returns>
    public static SystemProxyConfiguration ReadKde()
    {
        var empty = new SystemProxyConfiguration { Source = SystemProxySource.Kde };

        foreach (var path in KdeConfigPaths())
        {
            try
            {
                if (!File.Exists(path)) continue;
                var text = File.ReadAllText(path);
                var parsed = KdeProxyConfigurationParser.Parse(text);
                if (parsed.IsEmpty && parsed.AutoConfigUrl is null && !parsed.AutoDetect) continue;
                return parsed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An unreadable per-user config is the same as no config for discovery purposes.
            }
        }

        return empty;
    }

    /// <summary>The candidate <c>kioslaverc</c> paths, most authoritative first.</summary>
    /// <returns>The paths.</returns>
    public static IReadOnlyList<string> KdeConfigPaths()
    {
        var result = new List<string>();

        if (Environment.GetEnvironmentVariable("KDEHOME") is { Length: > 0 } kdeHome)
            result.Add(Path.Combine(kdeHome, "share", "config", "kioslaverc"));

        if (Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } configHome)
            result.Add(Path.Combine(configHome, "kioslaverc"));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 0) result.Add(Path.Combine(home, ".config", "kioslaverc"));

        return result;
    }
}
