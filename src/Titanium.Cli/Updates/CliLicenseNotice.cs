using System.Text.Json;
using System.Text.Json.Nodes;

namespace Titanium.Cli.Updates;

/// <summary>
///     The MIT warranty notice the CLI shows once per terms version, on every OS.
/// </summary>
/// <remarks>
///     The CLI is MIT. That license already disclaims warranties and liability; this notice repeats
///     that sentence where a person will see it, then records the version so an ordinary update does
///     not print it again. It does not ask for a separate agreement and it does not replace the
///     LICENSE file shipped with the CLI.
/// </remarks>
internal static class CliLicenseNotice
{
    /// <summary>Bump only when the MIT notice text changes, not when the product version changes.</summary>
    internal const string CurrentVersion = "MIT";

    /// <summary>
    ///     The identity file shared with update and Plus acceptance. An update must keep
    ///     <c>cliLicenseVersion</c> or this notice would return after every upgrade.
    /// </summary>
    internal static string IdentityPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TitaniumCli",
        "installed-release.json");

    /// <summary>Short form of the MIT warranty disclaimer. The LICENSE file remains the full text.</summary>
    internal const string Notice =
        "Titanium CLI is licensed under the MIT License. The software is provided \"AS IS\", without warranty of any kind. " +
        "In no event shall the authors or copyright holders be liable for any claim, damages, or other liability arising from the software or the use of the software. " +
        "This notice is shown once and again only if these terms change. The full text is the LICENSE file shipped with the CLI.";

    /// <summary>Prints <see cref="Notice"/> the first time this terms version has not been recorded.</summary>
    internal static void ShowOnce(Action<string> write, string? path = null)
    {
        path ??= IdentityPath;
        if (IsRecorded(path))
            return;

        write(Notice);
        try
        {
            Record(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The notice was shown. A later launch tries to record it again.
        }
    }

    internal static bool IsRecorded(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;

            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var stored = root?["cliLicenseVersion"]?.GetValue<string>();
            return string.Equals(stored, CurrentVersion, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    internal static void Record(string path)
    {
        JsonObject root;
        try
        {
            root = (File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null)
                   ?? new JsonObject();
        }
        catch
        {
            root = new JsonObject();
        }

        root["cliLicenseVersion"] = CurrentVersion;
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }
}
