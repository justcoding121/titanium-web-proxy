using System;
using Titanium.Web.Proxy.EventArguments;

namespace Titanium.Web.Proxy.Models;

/// <summary>
///     Classification of a structured authentication diagnostic reported through
///     <see cref="ProxyServer.AuthDiagnostic" />.
///     <para>
///         These describe conditions the proxy cannot fix on its own: an origin that rejects a token it
///         bound to a different TLS endpoint, a directory that refuses to delegate an identity, or a
///         protocol leg that cannot work on the connection it was attempted on. Reporting them as data
///         (instead of only logging) lets an operator react without scraping log text.
///     </para>
/// </summary>
public enum AuthDiagnosticKind
{
    /// <summary>
    ///     A pass-through NTLM/Negotiate token was rejected by an HTTPS origin with a fresh
    ///     <c>401</c> challenge while the proxy was relaying (not terminating) the handshake. The most
    ///     common cause is extended protection: the origin bound its challenge to its own TLS endpoint,
    ///     and the client's token carried a different (or no) channel binding.
    /// </summary>
    ChannelBindingMismatch = 0,

    /// <summary>
    ///     The directory refused to delegate the client identity to the origin service
    ///     (S4U2Self/S4U2Proxy denied, missing <c>AllowedToDelegateTo</c>/RBCD, or a Protected Users /
    ///     sensitive-account restriction). Retrying cannot succeed, so the proxy stops the handshake.
    /// </summary>
    DelegationDenied = 1,

    /// <summary>
    ///     Kerberos delegation was configured but this host cannot perform it — for example the built-in
    ///     Windows provider on Linux or macOS, where a custom
    ///     <see cref="IUpstreamImpersonationProvider" /> is required instead.
    /// </summary>
    DelegationUnavailable = 2,

    /// <summary>
    ///     A connection-bound challenge (<c>NTLM</c>/<c>Negotiate</c>) arrived on an HTTP/2 stream. HTTP/2
    ///     cannot carry such a handshake, so the stream was reset with
    ///     <c>HTTP_1_1_REQUIRED</c> and the client is expected to retry over HTTP/1.1.
    /// </summary>
    Http11Required = 3,

    /// <summary>
    ///     An origin TLS handshake completed without a usable endpoint channel binding, so a
    ///     re-authentication on that hop cannot be bound to the origin endpoint (extended protection
    ///     will fail against an origin that requires it).
    /// </summary>
    ChannelBindingUnavailable = 4
}

/// <summary>
///     Structured payload for <see cref="ProxyServer.AuthDiagnostic" />.
/// </summary>
public sealed class AuthDiagnosticEventArgs : EventArgs
{
    internal AuthDiagnosticEventArgs(AuthDiagnosticKind kind, string? host, string detail)
    {
        Kind = kind;
        Host = host;
        Detail = detail;
    }

    /// <summary>What happened.</summary>
    public AuthDiagnosticKind Kind { get; }

    /// <summary>Origin (or upstream proxy) host the condition applies to, when known.</summary>
    public string? Host { get; }

    /// <summary>Human-readable explanation, safe to show an operator.</summary>
    public string Detail { get; }

    /// <summary>Challenge scheme involved (<c>NTLM</c>, <c>Negotiate</c>, <c>Kerberos</c>), when known.</summary>
    public string? Scheme { get; init; }

    /// <summary>HTTP status that carried the condition (<c>401</c>/<c>407</c>), or <c>0</c> when not HTTP-driven.</summary>
    public int StatusCode { get; init; }

    /// <summary>
    ///     Native status behind the failure (an <c>HRESULT</c>/<c>SEC_E_*</c> value) when the platform
    ///     reported one; <see langword="null" /> otherwise.
    /// </summary>
    public int? NativeStatus { get; init; }

    /// <summary>Session the condition was observed on, when there is one.</summary>
    public SessionEventArgs? Session { get; internal set; }

    /// <summary>Formats the payload for logs and for the event's default <c>ToString</c>.</summary>
    public override string ToString()
    {
        var host = string.IsNullOrEmpty(Host) ? "origin" : Host;
        var scheme = string.IsNullOrEmpty(Scheme) ? string.Empty : $" ({Scheme})";
        var status = StatusCode > 0 ? $" [HTTP {StatusCode}]" : string.Empty;
        return $"{Kind}: {host}{scheme}{status} - {Detail}";
    }
}
