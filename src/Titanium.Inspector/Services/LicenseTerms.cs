namespace Titanium.Inspector.Services;

/// <summary>
///     The license terms Inspector asks the user to accept once, on first launch.
/// </summary>
/// <remarks>
///     <para>
///         Inspector ships under PolyForm Noncommercial 1.0.0, whose Acceptance clause makes agreeing
///         to the terms a condition of the license. A Windows MSI has shown the license page for a
///         while, but the deb, rpm, AppImage and zip installs had no acceptance step at all, so the
///         same product asked for agreement on one platform and not the others. The first launch now
///         asks once on every platform.
///     </para>
///     <para>
///         The gate runs in the app rather than in each installer: a deb/rpm maintainer script cannot
///         show a window, AppImage and zip installs are user-local, and a first-launch dialog behaves
///         the same in all of them. The accepted version is stored in settings, so raising
///         <see cref="CurrentVersion" /> re-prompts and nothing else has to change.
///     </para>
///     <para>
///         The CLI and Plus need no separate gate. The CLI is MIT, and Plus is distributed inside the
///         CLI/Inspector the user already accepted.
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
    internal const string Url = "https://polyformproject.org/licenses/noncommercial/1.0.0";

    /// <summary>
    ///     True when the stored acceptance covers <see cref="CurrentVersion" />. A null or older value
    ///     means the user must be asked, which includes every existing install upgrading to a build
    ///     that introduces the gate.
    /// </summary>
    internal static bool IsAccepted(InspectorSettings settings) =>
        string.Equals(settings.AcceptedLicenseVersion, CurrentVersion, StringComparison.Ordinal);
}
