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
    /// <summary>Test seam that runs after the connect poll and before the epoll wait, with the pre-poll write epoch.</summary>
    internal static Action<LinuxEpollEngine.Registration, int>? AfterPollBeforeWaitForTest;

    /// <summary>Test seam that makes registration fail after a connect is already in progress.</summary>
    internal static bool FailRegisterForTest;

    internal static bool ShouldUse(bool socks, LinuxTransportMode mode) =>
        !socks && OperatingSystem.IsLinux()
        && mode != LinuxTransportMode.NetworkStream
        && !LinuxEpollEngine.IsEnvDisabled()
        && LinuxEpollEngine.CanStart();

    internal static async Task ConnectAsync(Socket socket, EndPoint remote, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(remote);
        cancellationToken.ThrowIfCancellationRequested();

        if (!ShouldUse(false, LinuxTransportMode.Auto))
        {
            await socket.ConnectAsync(remote, cancellationToken).ConfigureAwait(false);
            return;
        }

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
                // Non-blocking in-progress: fall through to the poll loop below.
            }

            if (FailRegisterForTest
                || !LinuxEpollEngine.TryRegister(socket, out LinuxEpollEngine.Registration? registration)
                || registration == null)
            {
                // The connect is already in progress. A second ConnectAsync on this socket is not valid.
                await WaitWithoutEngineAsync(socket, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                try
                {
                    // Capture the epoch before the poll. An edge that arrives after the poll then
                    // advances this value, and the wait parks on the captured epoch rather than the new one.
                    int epoch = registration.WriteEpoch;
                    bool ready = socket.Poll(0, SelectMode.SelectWrite) || socket.Poll(0, SelectMode.SelectError);
                    AfterPollBeforeWaitForTest?.Invoke(registration, epoch);
                    if (!ready || AfterPollBeforeWaitForTest != null)
                    {
                        await registration.WaitConnectAsync(epoch, cancellationToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    registration.Dispose();
                }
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
        catch (OperationCanceledException)
        {
            try
            {
                socket.Dispose();
            }
            catch (Exception)
            {
                // Best-effort dispose on the failure path; the original failure is rethrown below.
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
                // The socket was disposed while unwinding; no blocking mode left to restore.
            }
        }
    }

    private static async Task WaitWithoutEngineAsync(Socket socket, CancellationToken cancellationToken)
    {
        int delayMs = 1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (socket.Poll(0, SelectMode.SelectWrite) || socket.Poll(0, SelectMode.SelectError))
            {
                return;
            }

            await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);
            delayMs = Math.Min(delayMs * 2, 10);
        }
    }

    private static bool IsInProgress(SocketError error) =>
        error is SocketError.WouldBlock or SocketError.InProgress or SocketError.IOPending or SocketError.AlreadyInProgress;
}
