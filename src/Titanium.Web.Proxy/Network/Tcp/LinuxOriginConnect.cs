using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;

namespace Titanium.Web.Proxy.Network.Tcp;

/// <summary>
/// Connects a Linux origin socket without registering it with the runtime socket engine.
/// The later epoll (or io_uring) stream owns reads and writes on the same descriptor.
/// </summary>
internal static class LinuxOriginConnect
{
    internal static bool ShouldUse(bool socks) =>
        !socks && OperatingSystem.IsLinux();

    internal static async Task ConnectAsync(Socket socket, EndPoint remote, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(remote);
        cancellationToken.ThrowIfCancellationRequested();

        bool restoreBlocking = socket.Blocking;
        socket.Blocking = false;
        try
        {
            try
            {
                socket.Connect(remote);
                return;
            }
            catch (SocketException ex) when (IsInProgress(ex.SocketErrorCode))
            {
            }

            if (!LinuxEpollEngine.TryRegister(socket, out LinuxEpollEngine.Registration? registration) || registration == null)
            {
                socket.Blocking = true;
                await socket.ConnectAsync(remote, cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                // A finished handshake is already writable. An edge that arrived before the poll
                // is visible here; otherwise park on our epoll until the write edge.
                if (!socket.Poll(0, SelectMode.SelectWrite) && !socket.Poll(0, SelectMode.SelectError))
                {
                    await registration.WaitConnectAsync(cancellationToken).ConfigureAwait(false);
                }

                int error = (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
                if (error != 0)
                {
                    throw new SocketException(error);
                }

                if (!socket.Connected)
                {
                    throw new SocketException((int)SocketError.NotConnected);
                }
            }
            finally
            {
                registration.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                socket.Dispose();
            }
            catch (Exception)
            {
            }

            throw;
        }
        finally
        {
            try
            {
                if (socket.Connected)
                {
                    socket.Blocking = restoreBlocking;
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static bool IsInProgress(SocketError error) =>
        error is SocketError.WouldBlock or SocketError.InProgress or SocketError.IOPending or SocketError.AlreadyInProgress;
}
