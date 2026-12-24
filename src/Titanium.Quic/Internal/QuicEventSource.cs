using System.Diagnostics.Tracing;

namespace Titanium.Quic;

/// <summary>
/// Diagnostic events for the managed QUIC stack. Listeners enable the source named <c>Titanium-Quic</c>.
/// A connection fault records the exception type name and the first stack method names: never packet bytes,
/// never a peer address, and never file paths.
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
