using System.Text.Json.Nodes;

namespace Titanium.Cli.Updates;

/// <summary>
///     Records which license terms the user accepted before Plus was installed.
/// </summary>
/// <remarks>
///     <para>
///         Titanium Inspector asks for agreement on first launch because PolyForm Noncommercial makes
///         acceptance a condition of the license. Plus is a separate PolyForm work with a separate
///         grant, and it is acquired through the CLI, so the Inspector dialog does not cover it. A
///         user can run the MIT CLI and install Plus without ever launching Inspector.
///     </para>
///     <para>
///         The CLI is a terminal program, so agreement is an explicit flag rather than a dialog:
///         <c>--accept-license</c> for scripts and CI, and an interactive <c>y/N</c> when a terminal is
///         present and the flag was omitted. There is deliberately no silent default: without either,
///         the install is refused, because "you did not say no" is not agreement.
///     </para>
///     <para>
///         Stored in the CLI identity file so a later run can tell that the current terms were
///         already accepted. Bumping <see cref="CurrentVersion" /> re-prompts.
///     </para>
/// </remarks>
internal static class PlusLicense
{
    /// <summary>Version of the terms Plus is licensed under.</summary>
    internal const string CurrentVersion = "PolyForm-Noncommercial-1.0.0";

    private const string HttpsScheme = "https://";

    /// <summary>Where the canonical text lives, printed when the user must decide.</summary>
    internal static Uri TermsUri { get; } = CreateTermsUri(
        HttpsScheme,
        "polyformproject.org",
        "/licenses/noncommercial/1.0.0");

    /// <summary>Absolute form of <see cref="TermsUri"/>, kept stable for notices and tests.</summary>
    internal static string Url => TermsUri.AbsoluteUri;

    private static Uri CreateTermsUri(string scheme, string host, string path) =>
        new(string.Concat(scheme, host, path));

    /// <summary>Shipped beside the CLI and installed with Plus, so the text travels with the software.</summary>
    internal const string LocalFileName = "PolyForm-Noncommercial-1.0.0.txt";

    /// <summary>Flag that records agreement without a prompt.</summary>
    internal const string AcceptFlag = "--accept-license";

    /// <summary>
    ///     Short form of PolyForm's No Liability clause. The shipped license file remains the full text.
    ///     Shown when the user is asked, and when <c>--accept-license</c> records agreement.
    /// </summary>
    internal const string AsIsSentence =
        "The software is provided as is. As far as the law allows, the licensor is not liable for damages arising out of these terms or the use of the software.";

    /// <summary>
    ///     Outcome of the gate. <see cref="Proceed"/> is false when the user declined or could not be
    ///     asked, in which case nothing was installed.
    /// </summary>
    internal readonly record struct Decision(bool Proceed, bool Recorded);

    /// <summary>
    ///     Decides whether this run may install Plus, applying the flag/terminal rule.
    /// </summary>
    /// <param name="acceptFlag">True when <c>--accept-license</c> was passed.</param>
    /// <param name="alreadyAccepted">True when the identity file records the current terms version.</param>
    /// <param name="interactive">
    ///     True when a terminal is attached. Injected so the rule is testable without a real console.
    /// </param>
    /// <param name="confirm">
    ///     Asks the user on a terminal; returns true for yes. Null when not interactive.
    /// </param>
    /// <param name="write">Receives the notice the user reads before deciding (stdout).</param>
    /// <param name="writeError">
    ///     Receives refusals (stderr): a script piping stdout still has to see why nothing installed.
    /// </param>
    /// <param name="flush">
    ///     Called after the notice is queued and before <paramref name="confirm"/> writes a prompt,
    ///     so buffered stdout cannot appear after the question.
    /// </param>
    internal static Decision Evaluate(
        bool acceptFlag,
        bool alreadyAccepted,
        bool interactive,
        Action<string> write,
        Action<string> writeError,
        Func<bool>? confirm,
        Action? flush = null)
    {
        if (alreadyAccepted)
            return new Decision(Proceed: true, Recorded: false);

        if (acceptFlag)
        {
            // The flag is the agreement. Say what was accepted so a script log still has the notice.
            WriteNotice(write);
            return new Decision(Proceed: true, Recorded: true);
        }

        if (!interactive || confirm is null)
        {
            // No terminal and no flag: refuse instead of assuming agreement. The message names the
            // exact command so a CI failure is actionable rather than mysterious.
            writeError("Plus is licensed under PolyForm Noncommercial 1.0.0, which requires agreement.");
            writeError(AsIsSentence);
            writeError("Re-run with " + AcceptFlag + " to accept the terms, or read them at " + Url + ".");
            writeError("Nothing was installed.");
            return new Decision(Proceed: false, Recorded: false);
        }

        WriteNotice(write);
        flush?.Invoke();
        if (!confirm())
        {
            writeError("Plus was not installed because the terms were not accepted.");
            return new Decision(Proceed: false, Recorded: false);
        }

        return new Decision(Proceed: true, Recorded: true);
    }

    /// <summary>The terms the user is agreeing to: noncommercial grant, the existing no-liability sentence, and where the full text is.</summary>
    private static void WriteNotice(Action<string> write)
    {
        write("Plus is licensed under PolyForm Noncommercial 1.0.0: free for noncommercial use,");
        write("commercial use needs a separate license.");
        write(AsIsSentence);
        write("You will be asked again only if these terms change. Full terms: " + Url);
    }

    /// <summary>
    ///     True when a terminal is attached. Mirrors the elevation prompt's check so "interactive"
    ///     means the same thing across the CLI, and is false in CI or when output is piped.
    /// </summary>
    internal static bool IsInteractive()
    {
        try
        {
            return !Console.IsInputRedirected && !Console.IsOutputRedirected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Asks the user to confirm on a terminal. Anything but an explicit yes declines.</summary>
    internal static bool Confirm()
    {
        try
        {
            // The notice is queued on AsyncConsole. Drain it before the prompt hits Console.Out.
            AsyncConsole.Flush();
            Console.Out.Write("Accept the terms and install Plus? [y/N] ");
            Console.Out.Flush();
            var answer = Console.ReadLine();
            return answer is not null &&
                   answer.Trim().Equals("y", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            // A console that cannot be read cannot be consented with.
            return false;
        }
    }

    /// <summary>True when the identity file at <paramref name="path" /> records the current terms.</summary>
    internal static bool IsAccepted(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;

            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            var stored = root?["plusLicenseVersion"]?.GetValue<string>();
            return string.Equals(stored, CurrentVersion, StringComparison.Ordinal);
        }
        catch
        {
            // An unreadable identity file is not proof of agreement.
            return false;
        }
    }

    /// <summary>Records acceptance in the identity file, creating it when missing and keeping its keys.</summary>
    internal static void Record(string path)
    {
        var root = CliLicenseNotice.ReadIdentityObject(path);
        // A file that is present but not valid JSON must stay as it is. Replacing it would drop tag,
        // channel, and any license field a later parse could still have recovered.
        if (root is null && File.Exists(path))
            return;

        root ??= new JsonObject();
        root["plusLicenseVersion"] = CurrentVersion;
        CliLicenseNotice.WriteAtomic(path, root);
    }
}
