using System.Net.Sockets;

namespace Titanium.Tls;

/// <summary>
/// Marks a byte stream whose reads and writes go straight to the socket.
/// <see cref="TlsStream"/> batches records into one transport write for these streams,
/// the same way it does for <see cref="NetworkStream"/>.
/// </summary>
public interface ISyscallTransport
{
}
