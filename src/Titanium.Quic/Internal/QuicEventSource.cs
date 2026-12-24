using System.Diagnostics.Tracing;

namespace Titanium.Quic;

/// <summary>
/// Diagnostic events for the managed QUIC stack. Listeners enable the source named <c>Titanium-Quic</c>.
/// A connection fault records only the exception type name: never packet bytes and never a peer address.
/// </summary>
[EventSource(Name = "Titanium-Quic")]
internal sealed class QuicEventSource : EventSource
{
    internal static readonly QuicEventSource Log = new();

    [Event(1, Level = EventLevel.Error, Message = "QUIC connection fault {0}")]
    internal void ConnectionFault(string exceptionType)
    {
        if (IsEnabled())
        {
            WriteEvent(1, exceptionType);
        }
    }
}
