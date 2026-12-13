using System.Collections.Concurrent;
using Titanium.Web.Proxy.Models;

namespace Titanium.Inspector.Services;

/// <summary>
///     Holds the per-session authentication diagnostics <see cref="Titanium.Web.Proxy.ProxyServer.AuthDiagnostic" />
///     reports, so the Inspect <c>Auth</c> tab can show them next to the decoded headers. Diagnostics are keyed
///     by the session's HTTP client because a diagnostic can arrive before a snapshot exists (during CONNECT) and
///     must still appear once the row is created.
/// </summary>
public sealed class AuthDiagnosticCapture
{
    /// <summary>Cap per session: a hostile origin must not grow Inspector's memory without limit.</summary>
    public const int MaxPerSession = 16;

    private readonly ConcurrentDictionary<object, List<AuthDiagnosticEntry>> _bySession = new();

    /// <summary>Number of sessions with at least one recorded diagnostic.</summary>
    public int SessionCount => _bySession.Count;

    /// <summary>
    ///     Converts a proxy diagnostic into the Inspector model. <see cref="AuthDiagnosticEntry.IsFailure" /> is
    ///     true for the kinds that end the handshake, which is what the tab's banner keys on.
    /// </summary>
    public static AuthDiagnosticEntry Describe(
        AuthDiagnosticKind kind,
        string? host,
        string? scheme,
        int statusCode,
        string? detail)
    {
        var name = kind.ToString();
        return new AuthDiagnosticEntry
        {
            Kind = name,
            Host = host,
            Scheme = scheme,
            StatusCode = statusCode,
            Detail = detail ?? string.Empty,
            IsFailure = kind is AuthDiagnosticKind.ChannelBindingMismatch
                or AuthDiagnosticKind.DelegationDenied
                or AuthDiagnosticKind.ChannelBindingUnavailable,
        };
    }

    /// <summary>Records one diagnostic for <paramref name="sessionKey" />, dropping the oldest past the cap.</summary>
    public void Add(object sessionKey, AuthDiagnosticEntry entry)
    {
        ArgumentNullException.ThrowIfNull(sessionKey);
        ArgumentNullException.ThrowIfNull(entry);

        var list = _bySession.GetOrAdd(sessionKey, static _ => new List<AuthDiagnosticEntry>(2));
        lock (list)
        {
            if (list.Count >= MaxPerSession)
            {
                list.RemoveAt(0);
            }

            list.Add(entry);
        }
    }

    /// <summary>Copies the recorded diagnostics onto <paramref name="snapshot" />.</summary>
    public void Apply(SessionSnapshot snapshot, object sessionKey)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(sessionKey);

        if (!_bySession.TryGetValue(sessionKey, out var list))
        {
            return;
        }

        AuthDiagnosticEntry[] entries;
        lock (list)
        {
            entries = list.ToArray();
        }

        snapshot.AuthDiagnostics = entries;
        snapshot.SuspectedChannelBindingMismatch =
            snapshot.SuspectedChannelBindingMismatch ||
            entries.Any(e => e.Kind == AuthDiagnosticKinds.ChannelBindingMismatch);
    }

    /// <summary>Snapshots the entries for <paramref name="sessionKey" />; empty when none were recorded.</summary>
    public IReadOnlyList<AuthDiagnosticEntry> Get(object sessionKey)
    {
        if (!_bySession.TryGetValue(sessionKey, out var list))
        {
            return [];
        }

        lock (list)
        {
            return list.ToArray();
        }
    }

    /// <summary>Drops everything for a finished session.</summary>
    public void Remove(object sessionKey) => _bySession.TryRemove(sessionKey, out _);

    public void Clear() => _bySession.Clear();
}
