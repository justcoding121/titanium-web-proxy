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
    internal static string IdentityPath => IdentityPathForTests ?? DefaultIdentityPath;

    /// <summary>Test hook so a run does not read or write the real per-user identity file.</summary>
    internal static string? IdentityPathForTests { get; set; }

    private static string DefaultIdentityPath
    {
        get
        {
            var xdg = OperatingSystem.IsWindows()
                ? null
                : Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            var dataHome = !string.IsNullOrWhiteSpace(xdg) && Path.IsPathRooted(xdg)
                ? xdg
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(dataHome, "TitaniumCli", "installed-release.json");
        }
    }

    private static readonly JsonSerializerOptions IdentityJson = new() { WriteIndented = true };

    /// <summary>Set when recording failed with an I/O error, so this process does not print the notice again.</summary>
    private static int _recordFailure;

    /// <summary>Short form of the MIT warranty disclaimer. The LICENSE file remains the full text.</summary>
    internal const string Notice =
        "Titanium CLI is licensed under the MIT License. The software is provided \"AS IS\", without warranty of any kind. " +
        "In no event shall the authors or copyright holders be liable for any claim, damages, or other liability arising from the software or the use of the software. " +
        "This notice is shown once and again only if these terms change. The full text is the LICENSE file shipped with the CLI.";

    /// <summary>Clears the in-process "already failed to record" flag. Tests only.</summary>
    internal static void ResetRecordFailureForTests() => Interlocked.Exchange(ref _recordFailure, 0);

    /// <summary>Prints <see cref="Notice"/> the first time this terms version has not been recorded.</summary>
    internal static void ShowOnce(Action<string> write, string? path = null)
    {
        path ??= IdentityPath;
        if (IsRecorded(path) || Volatile.Read(ref _recordFailure) != 0)
            return;

        write(Notice);
        try
        {
            Record(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Remember the failure for this process. The next command in the same process
            // must not print the notice again, and a new process still tries once.
            Interlocked.Exchange(ref _recordFailure, 1);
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
        var root = ReadIdentityObject(path);
        // Present but unreadable as an identity object: leave every byte in place.
        if (root is null && File.Exists(path))
            return;

        root ??= new JsonObject();
        root["cliLicenseVersion"] = CurrentVersion;
        WriteAtomic(path, root);
    }

    /// <summary>
    ///     The identity object, or null when the file is missing or is not a JSON object.
    ///     I/O failures propagate so the caller can avoid retrying them.
    /// </summary>
    internal static JsonObject? ReadIdentityObject(string path)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes <paramref name="root"/> via a temp file in the same directory, then replaces the target.</summary>
    internal static void WriteAtomic(string path, JsonObject root)
    {
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory))
            directory = ".";

        Directory.CreateDirectory(directory);
        var temp = Path.Combine(
            directory,
            "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, root.ToJsonString(IdentityJson));
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The original exception is the one the caller handles.
            }

            throw;
        }
    }
}
