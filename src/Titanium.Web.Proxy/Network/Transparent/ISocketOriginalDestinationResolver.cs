using System.Net.Sockets;
using Titanium.Web.Proxy.Network.Quic;

namespace Titanium.Web.Proxy.Network.Transparent;

/// <summary>
///     An <see cref="IOriginalDestinationResolver" /> that needs the accepted socket, not just its
///     endpoints, because the pre-NAT destination lives in the socket's own NAT state or in a control
///     message the kernel attached to the datagram.
///     <para>
///         <see cref="IOriginalDestinationResolver.ResolveAsync" /> only receives endpoints, which is the
///         right shape for a resolver that keeps its own mapping (a test double, or a control-plane cache),
///         but it cannot express "ask the kernel about this exact socket". A resolver that implements this
///         interface is asked first, and only falls back to <see cref="IOriginalDestinationResolver" /> when
///         it declines.
///     </para>
/// </summary>
public interface ISocketOriginalDestinationResolver
{
    /// <summary>
    ///     Resolves the pre-NAT destination of an accepted client socket.
    /// </summary>
    /// <param name="socket">The accepted socket. Must not be disposed by the callee.</param>
    /// <returns>
    ///     The original destination, or <see langword="null" /> when the connection was not redirected (a
    ///     direct connection to the listener) so the caller falls back to its configured forward target.
    /// </returns>
    (string hostName, int port)? ResolveFromSocket(Socket socket);
}
