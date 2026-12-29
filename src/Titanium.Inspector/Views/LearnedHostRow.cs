using Titanium.Web.Proxy.Models;

namespace Titanium.Inspector.Views;

/// <summary>
///     One row of the Excluded hosts learned list. The host and the detail line are separate so the row can
///     wrap instead of clipping the timestamp or the reason at the right edge of a narrow window.
/// </summary>
public sealed class LearnedHostRow
{
    internal LearnedHostRow(string host, string? process, string reason, string when)
    {
        Host = host;
        Process = process;
        Reason = reason;
        When = when;
        Details = process is null
            ? reason + Separator + When
            : process + Separator + reason + Separator + When;
        Summary = Host + Separator + Details;
    }

    private const string Separator = "  ·  ";

    /// <summary>Learned hostname (no port).</summary>
    public string Host { get; }

    /// <summary>Client process label such as <c>msedge (browser)</c>, or null when unknown.</summary>
    public string? Process { get; }

    /// <summary>Localized reason the host was learned, e.g. <c>HTTP 403 block</c>.</summary>
    public string Reason { get; }

    /// <summary>Localized absolute time the host was learned.</summary>
    public string When { get; }

    /// <summary>Process, reason, and timestamp on one line (wraps in the row).</summary>
    public string Details { get; }

    /// <summary>Whole row as one line. Used for accessibility text and plain-text assertions.</summary>
    public string Summary { get; }
}
