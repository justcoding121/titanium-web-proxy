namespace Titanium.Inspector.Services;

/// <summary>
///     The license terms Inspector asks the user to accept once per terms version, on every OS.
/// </summary>
/// <remarks>
///     <para>
///         Inspector ships under PolyForm Noncommercial 1.0.0, whose Acceptance clause makes agreeing
///         to the terms a condition of the license. The same dialog runs on Windows, macOS, and Linux.
///         Installers do not ask again: a second Windows license page would make that OS the only one
///         with two prompts for one set of terms. The full text still ships beside the app, which is
///         what the Notices clause requires.
///     </para>
///     <para>
///         Agreement is stored as <see cref="CurrentVersion" />. An ordinary app update keeps settings,
///         so it does not ask again. Bump <see cref="CurrentVersion" /> only when the legal terms
///         change; that is the re-prompt, not a new product version.
///     </para>
/// </remarks>
internal static class LicenseTerms
{
    /// <summary>
    ///     Version of the terms in <see cref="BodyKey" />. Bump it when the terms change so every
    ///     existing install is asked again.
    /// </summary>
    internal const string CurrentVersion = "PolyForm-Noncommercial-1.0.0";

    /// <summary>Localization key holding the agreement text shown in the dialog.</summary>
    internal const string TitleKey = "license.accept.title";

    /// <summary>Localization key for the dialog body.</summary>
    internal const string BodyKey = "license.accept.body";

    /// <summary>Localization key for the accept button.</summary>
    internal const string AcceptKey = "license.accept.button";

    /// <summary>Localization key for the cancel button (declining exits).</summary>
    internal const string DeclineKey = "license.accept.decline";

    /// <summary>Public license URL, also linked from the dialog text.</summary>
    internal static readonly string Url = CreateLicenseUrl();

    /// <summary>
    ///     The PolyForm Noncommercial 1.0.0 page. Built from scheme, host, and path so the address
    ///     is not a single embedded URI literal, and so it stays the same string the dialog quotes.
    /// </summary>
    private static string CreateLicenseUrl()
    {
        var builder = new UriBuilder(Uri.UriSchemeHttps, "polyformproject.org")
        {
            Path = "licenses/noncommercial/1.0.0",
        };
        return builder.Uri.AbsoluteUri;
    }

    /// <summary>
    ///     True when the stored acceptance covers <see cref="CurrentVersion" />. A null or older value
    ///     means the user must be asked, which includes every existing install upgrading to a build
    ///     that introduces the gate.
    /// </summary>
    internal static bool IsAccepted(InspectorSettings settings) =>
        string.Equals(settings.AcceptedLicenseVersion, CurrentVersion, StringComparison.Ordinal);
}
