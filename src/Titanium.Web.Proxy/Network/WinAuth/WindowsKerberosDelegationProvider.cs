using System;
using System.Collections.Generic;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Logging;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Network.WinAuth;

/// <summary>
///     The built-in Active Directory delegation provider for origin re-authentication.
///     <para>
///         <see cref="KerberosDelegationMode.ConstrainedDelegation" /> impersonates the identity the client
///         proved at the proxy (<c>Proxy-Authorization: Negotiate</c>) and runs the outbound
///         <see cref="NegotiateAuthentication" /> exchange under that token, so SSPI performs S4U2Proxy /
///         RBCD and the origin sees the client.
///     </para>
///     <para>
///         <see cref="KerberosDelegationMode.ProtocolTransition" /> first resolves the client's user
///         principal name (mTLS SAN, Basic, Bearer, or an NTLM identity), asks the local LSA for a logon
///         token for it (<c>KERB_S4U_LOGON</c>, i.e. S4U2Self) and then performs the same outbound
///         exchange under that impersonated token (S4U2Proxy).
///     </para>
///     <para>
///         Windows only. On other hosts the provider reports unavailable, and the proxy raises a
///         <see cref="AuthDiagnosticKind.DelegationUnavailable" /> diagnostic instead of failing in an
///         unexplained way; supply a custom <see cref="IUpstreamImpersonationProvider" /> there.
///     </para>
/// </summary>
public sealed class WindowsKerberosDelegationProvider : IUpstreamImpersonationProvider, IDisposable
{
    private readonly Func<SessionEventArgsBase, string?>? clientUpnResolver;
    private readonly ILogger? logger;
    private int disposed;

    /// <summary>
    ///     Creates the provider.
    /// </summary>
    /// <param name="clientUpnResolver">
    ///     Resolves the client UPN for <see cref="KerberosDelegationMode.ProtocolTransition" /> when the
    ///     session itself carries no usable name. When omitted,
    ///     <see cref="ResolveDefaultClientUpn" /> is used.
    /// </param>
    /// <param name="logger">Optional logger for provider-level detail.</param>
    public WindowsKerberosDelegationProvider(Func<SessionEventArgsBase, string?>? clientUpnResolver = null,
        ILogger? logger = null)
    {
        this.clientUpnResolver = clientUpnResolver;
        this.logger = logger;
    }

    /// <summary>
    ///     True when the current host can perform SSPI delegation at all. False on Linux/macOS, and false on
    ///     a Windows host whose process identity cannot obtain a logon token.
    /// </summary>
    public bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;

            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                return identity.AccessToken is { IsInvalid: false };
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException
                                           or UnauthorizedAccessException
                                           or System.Security.SecurityException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    [SupportedOSPlatform("windows")]
    public ValueTask<string?> AcquireAuthorizationTokenAsync(UpstreamImpersonationContext context,
        byte[]? serverChallenge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);

        if (!OperatingSystem.IsWindows())
        {
            // Callers check IsAvailable first and turn this into a diagnostic; throwing here keeps a
            // mis-wired caller from silently authenticating as the proxy's own identity instead.
            throw new PlatformNotSupportedException(
                "Windows Kerberos delegation requires Windows. Configure a custom " +
                "IUpstreamImpersonationProvider for this host.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var identity = ResolveImpersonationIdentity(context);

        string? token = null;
        NativeImpersonation.RunAs(identity, () => token = Exchange(context, serverChallenge, cancellationToken));

        return ValueTask.FromResult(token);
    }

    /// <summary>
    ///     Resolves the identity to impersonate for this leg: the authenticated downstream Windows identity
    ///     for constrained delegation, or a fresh S4U2Self logon for protocol transition.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private WindowsIdentity ResolveImpersonationIdentity(UpstreamImpersonationContext context)
    {
        if (context.Mode == KerberosDelegationMode.ProtocolTransition)
        {
            var upn = context.ClientUpn;
            if (string.IsNullOrWhiteSpace(upn) && context.Session != null)
                upn = (clientUpnResolver ?? ResolveDefaultClientUpn)(context.Session);

            if (string.IsNullOrWhiteSpace(upn))
            {
                throw new InvalidOperationException(
                    "Protocol transition requires a client user principal name, but none could be resolved. " +
                    "Set ProxyServer.ClientUpnResolverFunc or supply UpstreamImpersonationContext.ClientUpn.");
            }

            // WindowsIdentity(upn) asks LSA for a KERB_S4U_LOGON token: this is S4U2Self, which is exactly
            // what protocol transition needs to obtain a ticket for a client that never proved a password.
            return new WindowsIdentity(upn);
        }

        var downstream = context.ClientIdentity as WindowsIdentity
                         ?? context.Session?.RemoteIdentity as WindowsIdentity;
        if (downstream == null)
        {
            throw new InvalidOperationException(
                "Constrained delegation requires an authenticated downstream Windows identity. " +
                "Negotiate must complete on the client-facing hop before the origin is re-authenticated.");
        }

        // A fresh copy keeps the caller from disposing a token this method does not own.
        return WindowsIdentity.RunImpersonated(downstream.AccessToken,
                   static () => WindowsIdentity.GetCurrent(true))
               ?? throw new InvalidOperationException(
                   "Impersonating the downstream identity did not produce a usable Windows identity.");
    }

    /// <summary>
    ///     Runs the outbound negotiation for one leg, binding the token to the origin TLS endpoint when a
    ///     channel binding is available (extended protection).
    /// </summary>
    private static string? Exchange(UpstreamImpersonationContext context, byte[]? serverChallenge,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var options = new NegotiateAuthenticationClientOptions
        {
            Package = NormalizePackage(context.Scheme),
            TargetName = context.TargetSpn,
            // Delegation forwards the client identity to the origin, which requires at least Impersonation;
            // SSPI performs the S4U2Proxy step when the service ticket is requested under the impersonated
            // token.
            AllowedImpersonationLevel = TokenImpersonationLevel.Delegation
        };

        if (context.ChannelBinding != null) options.Binding = context.ChannelBinding;

        var state = UpstreamDelegationState.Acquire(context.Session?.HttpClient.Data, context.TargetSpn, options);
        var authentication = state.Authentication;

        byte[]? outgoing;
        NegotiateAuthenticationStatusCode statusCode;
        try
        {
            outgoing = authentication.GetOutgoingBlob(serverChallenge ?? Array.Empty<byte>(), out statusCode);
        }
        catch
        {
            // A rejection is terminal for this socket: the platform context may already be unusable, and a
            // half-finished delegation cannot be resumed. Releasing it makes the next attempt start clean.
            UpstreamDelegationState.Reset(context.Session?.HttpClient.Data);
            throw;
        }

        if (statusCode is NegotiateAuthenticationStatusCode.Completed
                or NegotiateAuthenticationStatusCode.ContinueNeeded
            || authentication.IsAuthenticated)
        {
            state.LastStatus = statusCode;
            return outgoing is { Length: > 0 } ? Convert.ToBase64String(outgoing) : null;
        }

        UpstreamDelegationState.Reset(context.Session?.HttpClient.Data);
        return null;
    }

    /// <summary>
    ///     Maps a challenge scheme to a provider package name.
    /// </summary>
    internal static string NormalizePackage(string? scheme)
    {
        if (string.IsNullOrWhiteSpace(scheme)) return "Negotiate";

        var trimmed = scheme.Trim();
        if (trimmed.Equals("NTLM", StringComparison.OrdinalIgnoreCase)) return "NTLM";
        if (trimmed.Equals("Kerberos", StringComparison.OrdinalIgnoreCase)) return "Kerberos";
        return "Negotiate";
    }

    /// <summary>
    ///     The default client-name resolution used for protocol transition: an mTLS certificate SAN that
    ///     carries a UPN, then the identity the proxy authenticated (a UPN as-is, or
    ///     <c>DOMAIN\user</c> converted to <c>user@DOMAIN</c>).
    /// </summary>
    internal static string? ResolveDefaultClientUpn(SessionEventArgsBase session)
    {
        var fromCertificate = TryGetCertificateUpn(session.ClientConnection.ClientCertificate);
        if (!string.IsNullOrEmpty(fromCertificate)) return fromCertificate;

        return NormalizeIdentityName(session.RemoteIdentity?.Name);
    }

    /// <summary>
    ///     Extracts a UPN from the client certificate's subject alternative names, when the client
    ///     presented one (mTLS). Returns <see langword="null" /> when there is no certificate or no UPN
    ///     entry.
    /// </summary>
    internal static string? TryGetCertificateUpn(System.Security.Cryptography.X509Certificates.X509Certificate2? certificate)
    {
        if (certificate == null) return null;

        IEnumerable<System.Security.Cryptography.X509Certificates.X509Extension> extensions;
        try
        {
            extensions = certificate.Extensions;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException
                                       or PlatformNotSupportedException)
        {
            return null;
        }

        foreach (var extension in extensions)
        {
            // The UPN is carried as an "other name" (1.3.6.1.4.1.311.20.2.3), which the platform's
            // X509SubjectAlternativeNameExtension does not enumerate, so the raw extension value is walked
            // directly; DNS/IP entries in the same extension are irrelevant to protocol transition.
            var upn = TryReadUpnFromRawSubjectAltName(extension.RawData);
            if (!string.IsNullOrEmpty(upn)) return upn;
        }

        return null;
    }

    /// <summary>
    ///     DER content octets of the UPN otherName OID <c>1.3.6.1.4.1.311.20.2.3</c> (the leading
    ///     <c>0x06</c> tag and length are excluded so a match lands on the value that follows).
    /// </summary>
    private static readonly byte[] UpnOtherNameOidBytes = BuildUpnOtherNameOidBytes();

    private static byte[] BuildUpnOtherNameOidBytes()
    {
        // OID arcs 1.3.6.1.4.1.311.20.2.3 encode as 2B 06 01 04 01 82 37 14 02 03
        // (the first two arcs combine into 40 * 1 + 3, and 311 needs two base-128 octets).
        return
        [
            0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x14,
            0x02, 0x03
        ];
    }

    /// <summary>
    ///     Minimal DER walk of a subjectAlternativeName extension looking for the UPN otherName. The
    ///     platform's <c>X509SubjectAlternativeNameExtension</c> exposes DNS/IP entries only, so the raw
    ///     extension value is parsed here: <c>OtherName ::= SEQUENCE { type-id OID, value [0] EXPLICIT }</c>
    ///     where the UPN value is a <c>UTF8String</c>.
    /// </summary>
    private static string? TryReadUpnFromRawSubjectAltName(byte[]? raw)
    {
        if (raw == null || raw.Length == 0) return null;

        var index = IndexOf(raw, UpnOtherNameOidBytes, 0);
        if (index < 0) return null;

        var offset = index + UpnOtherNameOidBytes.Length;

        // Descend through the [0] EXPLICIT wrapper down to the UTF8String that carries the UPN.
        for (var depth = 0; depth < 4 && offset < raw.Length; depth++)
        {
            var tag = raw[offset++];
            if (!TryReadDerLength(raw, ref offset, out var length)) return null;
            if (offset + length > raw.Length) return null;

            if (tag == 0x0C) // UTF8String
                return System.Text.Encoding.UTF8.GetString(raw, offset, length);

            // Only the constructed [0] wrapper is descended; anything else means this is not a UPN entry.
            if (tag != 0xA0) return null;
        }

        return null;
    }

    /// <summary>Reads a DER length (short or long form) and advances <paramref name="offset" /> past it.</summary>
    private static bool TryReadDerLength(byte[] data, ref int offset, out int length)
    {
        length = 0;
        if (offset >= data.Length) return false;

        var first = data[offset++];
        if ((first & 0x80) == 0)
        {
            length = first;
            return true;
        }

        var count = first & 0x7F;
        if (count is 0 or > 3 || offset + count > data.Length) return false;

        for (var i = 0; i < count; i++) length = (length << 8) | data[offset++];
        return true;
    }

    private static int IndexOf(byte[] haystack, byte[] needle, int start)
    {
        for (var i = start; i <= haystack.Length - needle.Length; i++)
        {
            var matched = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] == needle[j]) continue;
                matched = false;
                break;
            }

            if (matched) return i;
        }

        return -1;
    }

    /// <summary>
    ///     Converts an authenticated identity name into a UPN: a value that already carries <c>@</c> is
    ///     returned unchanged, and <c>DOMAIN\user</c> becomes <c>user@DOMAIN</c>. A bare name is not a UPN
    ///     and yields <see langword="null" /> rather than guessing a realm.
    /// </summary>
    internal static string? NormalizeIdentityName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var trimmed = name.Trim();
        if (trimmed.Contains('@', StringComparison.Ordinal)) return trimmed;

        var separator = trimmed.IndexOf('\\', StringComparison.Ordinal);
        if (separator <= 0 || separator == trimmed.Length - 1) return null;

        var domain = trimmed[..separator];
        var user = trimmed[(separator + 1)..];
        return user + "@" + domain;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        logger?.LogDebug("Windows Kerberos delegation provider disposed.");
    }
}

/// <summary>
///     Impersonation wrapper kept separate so the platform call is easy to reason about and to test around.
/// </summary>
internal static class NativeImpersonation
{
    /// <summary>
    ///     Runs <paramref name="action" /> under <paramref name="identity" />'s token.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static void RunAs(WindowsIdentity identity, Action action)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(action);

        var token = identity.AccessToken;
        if (token.IsInvalid)
        {
            throw new InvalidOperationException(
                "The identity resolved for delegation has no usable access token (S4U2Self logon failed).");
        }

        WindowsIdentity.RunImpersonated(token, action);
    }
}

/// <summary>
///     Per-session store for the outbound delegation negotiation context, so a multi-leg
///     NTLM/Negotiate handshake keeps the same platform context and releases it with the session.
/// </summary>
internal static class UpstreamDelegationState
{
    private const string StateKey = "UpstreamDelegationState";

    private sealed class Holder
    {
        internal Dictionary<string, Entry> ByTarget { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class Entry
    {
        internal required NegotiateAuthentication Authentication { get; init; }

        internal NegotiateAuthenticationStatusCode LastStatus { get; set; }
    }

    /// <summary>
    ///     Returns the entry for <paramref name="targetSpn" />, creating a fresh platform context when none
    ///     exists yet.
    /// </summary>
    internal static Entry Acquire(InternalDataStore? data, string targetSpn,
        NegotiateAuthenticationClientOptions options)
    {
        if (data == null) return new Entry { Authentication = new NegotiateAuthentication(options) };

        if (!data.TryGetValueAs(StateKey, out Holder? holder))
        {
            holder = new Holder();
            data[StateKey] = holder;
        }

        if (holder!.ByTarget.TryGetValue(targetSpn, out var existing)) return existing;

        var created = new Entry { Authentication = new NegotiateAuthentication(options) };
        holder.ByTarget[targetSpn] = created;
        return created;
    }

    /// <summary>Releases every outbound delegation context held by the session.</summary>
    internal static void Reset(InternalDataStore? data)
    {
        if (data == null || !data.TryGetValueAs(StateKey, out Holder? holder)) return;

        foreach (var entry in holder!.ByTarget.Values) entry.Authentication.Dispose();

        holder.ByTarget.Clear();
        data.Remove(StateKey);
    }
}
