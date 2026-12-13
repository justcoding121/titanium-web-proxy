/*
    Copyright © 2002, The KPD-Team
    All rights reserved.
    http://www.mentalis.org/

  Redistribution and use in source and binary forms, with or without
  modification, are permitted provided that the following conditions
  are met:

    - Redistributions of source code must retain the above copyright
       notice, this list of conditions and the following disclaimer. 

    - Neither the name of the KPD-Team, nor the names of its contributors
       may be used to endorse or promote products derived from this
       software without specific prior written permission. 

  THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS
  "AS IS" AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT
  LIMITED TO, THE IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS
  FOR A PARTICULAR PURPOSE ARE DISCLAIMED. IN NO EVENT SHALL
  THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR ANY DIRECT,
  INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
  (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
  SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION)
  HOWEVER CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT,
  STRICT LIABILITY, OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE)
  ARISING IN ANY WAY OUT OF THE USE OF THIS SOFTWARE, EVEN IF ADVISED
  OF THE POSSIBILITY OF SUCH DAMAGE.
*/

using System;
using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Titanium.Web.Proxy.ProxySocket.Authentication;

namespace Titanium.Web.Proxy.ProxySocket;

/// <summary>
///     Implements the SOCKS5 protocol.
/// </summary>
internal sealed class Socks5Handler : SocksHandler
{
    private const int ConnectOffset = 4;

    private const byte Version5 = 5;

    private const byte MethodNoAuthentication = 0x00;

    private const byte MethodGssapi = 0x01;

    private const byte MethodUsernamePassword = 0x02;

    /// <summary>RFC 1928 §4 encodes a domain-name target length in a single octet.</summary>
    private const int MaxDomainLength = 255;

    /// <summary>
    ///     Provider package for RFC 1961 GSS-API authentication, or null when that method is not offered.
    ///     The caller sets it (through <see cref="ProxySocket.GssapiPackage" />) only when the upstream
    ///     proxy is configured for default credentials on SOCKS5.
    /// </summary>
    private readonly string? gssapiPackage;

    /// <summary>Service principal name for RFC 1961, or null to derive <c>rcmd/&lt;proxy host&gt;</c>.</summary>
    private readonly string? gssapiTargetName;

    /// <summary>Address of the SOCKS server, used to derive the RFC 1961 service principal name.</summary>
    private string proxyHost = "localhost";

    /// <summary>
    ///     The length of the connect request.
    /// </summary>
    private int handShakeLength;

    /// <summary>
    ///     Number of CONNECT request bytes confirmed written by the socket so far.
    /// </summary>
    private int connectBytesSent;

    /// <summary>
    ///     Method byte this handler offered in the RFC 1928 §3 greeting. The server's selection is
    ///     only honored when it equals this value: a reply naming a method that was never offered is
    ///     a downgrade attempt (for example a server answering 0x00 to skip the RFC 1929
    ///     subnegotiation Titanium demanded because credentials are configured).
    /// </summary>
    private byte offeredMethod = MethodNoAuthentication;

    /// <summary>
    ///     True when the caller configured SOCKS5 username/password credentials. RFC 1928 method
    ///     selection then advertises only the username/password method (0x02).
    /// </summary>
    private bool HasCredentials => Username.Length > 0 || Password.Length > 0;

    /// <summary>
    ///     True when the caller asked for RFC 1961 GSS-API authentication (method 0x01). Credentials win
    ///     when both are configured, because the RFC 1929 subnegotiation is the caller's explicit choice.
    /// </summary>
    private bool HasGssapi => !HasCredentials && gssapiPackage is not null;

    // private variables
    /// <summary>Holds the value of the Password property.</summary>
    private string password = string.Empty;

    /// <summary>
    ///     Initializes a new Socks5Handler instance.
    /// </summary>
    /// <param name="server">The socket connection with the proxy server.</param>
    /// <exception cref="ArgumentNullException"><c>server</c>  is null.</exception>
    public Socks5Handler(Socket server) : this(server, "")
    {
    }

    /// <summary>
    ///     Initializes a new Socks5Handler instance.
    /// </summary>
    /// <param name="server">The socket connection with the proxy server.</param>
    /// <param name="user">The username to use.</param>
    /// <exception cref="ArgumentNullException"><c>server</c> -or- <c>user</c> is null.</exception>
    public Socks5Handler(Socket server, string user) : this(server, user, "")
    {
    }

    /// <summary>
    ///     Initializes a new Socks5Handler instance.
    /// </summary>
    /// <param name="server">The socket connection with the proxy server.</param>
    /// <param name="user">The username to use.</param>
    /// <param name="pass">The password to use.</param>
    /// <exception cref="ArgumentNullException"><c>server</c> -or- <c>user</c> -or- <c>pass</c> is null.</exception>
    public Socks5Handler(Socket server, string user, string pass) : base(server, user)
    {
        Password = pass;
    }

    /// <summary>
    ///     Initializes a new Socks5Handler that offers RFC 1961 GSS-API authentication.
    /// </summary>
    /// <param name="server">The socket connection with the proxy server.</param>
    /// <param name="user">The username to use.</param>
    /// <param name="pass">The password to use.</param>
    /// <param name="gssapiPackage">Provider package for RFC 1961, or null to keep that method off.</param>
    /// <param name="gssapiTargetName">Service principal name, or null to derive <c>rcmd/&lt;host&gt;</c>.</param>
    public Socks5Handler(Socket server, string user, string pass, string? gssapiPackage, string? gssapiTargetName)
        : base(server, user)
    {
        Password = pass;
        this.gssapiPackage = string.IsNullOrWhiteSpace(gssapiPackage) ? null : gssapiPackage;
        this.gssapiTargetName = gssapiTargetName;
    }

    /// <summary>
    ///     Gets or sets the password to use when authenticating with the SOCKS5 server.
    /// </summary>
    /// <value>The password to use when authenticating with the SOCKS5 server.</value>
    private string Password
    {
        get => password;
        set => password = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>
    ///     Creates an array of bytes that has to be sent when the user wants to connect to a specific host/port combination.
    /// </summary>
    /// <param name="host">The host to connect to.</param>
    /// <param name="port">The port to connect to.</param>
    /// <param name="buffer">The buffer which contains the result data.</param>
    /// <returns>An array of bytes that has to be sent when the user wants to connect to a specific host/port combination.</returns>
    /// <exception cref="ArgumentNullException"><c>host</c> is null.</exception>
    /// <exception cref="ArgumentException"><c>port</c> or <c>host</c> is invalid.</exception>
    private static int GetHostPortBytes(string host, int port, Memory<byte> buffer)
    {
        ArgumentNullException.ThrowIfNull(host);

        if (port <= 0 || port > 65535 || host.Length > 255)
            throw new ArgumentException("Port must be between 1 and 65535 and host length must not exceed 255.", nameof(host));

        var length = 7 + host.Length;
        if (buffer.Length < length)
            throw new ArgumentException("Buffer is too small.", nameof(buffer));

        var connect = buffer.Span;
        connect[0] = 5;
        connect[1] = 1;
        connect[2] = 0; // reserved
        connect[3] = 3;
        connect[4] = (byte)host.Length;
        Encoding.ASCII.GetBytes(host).CopyTo(connect.Slice(5));
        PortToBytes(port, connect.Slice(host.Length + 5));
        return length;
    }

    /// <summary>
    ///     Creates an array of bytes that has to be sent when the user wants to connect to a specific IPEndPoint.
    /// </summary>
    /// <param name="remoteEp">The IPEndPoint to connect to.</param>
    /// <param name="buffer">The buffer which contains the result data.</param>
    /// <returns>An array of bytes that has to be sent when the user wants to connect to a specific IPEndPoint.</returns>
    /// <exception cref="ArgumentNullException"><c>remoteEP</c> is null.</exception>
    private static int GetEndPointBytes(IPEndPoint remoteEp, Memory<byte> buffer)
    {
        ArgumentNullException.ThrowIfNull(remoteEp);

        var connect = buffer.Span;
        connect[0] = 5;
        connect[1] = 1;
        connect[2] = 0; // reserved

        var addressBytes = remoteEp.Address.GetAddressBytes();
        if (addressBytes.Length == 4)
        {
            // ATYP = IPv4
            if (buffer.Length < 10)
                throw new ArgumentException("Buffer is too small.", nameof(buffer));

            connect[3] = 1;
            addressBytes.CopyTo(connect.Slice(4));
            PortToBytes(remoteEp.Port, connect.Slice(8));
            return 10;
        }

        if (addressBytes.Length == 16)
        {
            // ATYP = IPv6 — previously this path incorrectly used ATYP=IPv4 with a 10-byte
            // request, which truncated ::1 to 0.0.0.0 and broke HTTPS-via-SOCKS to localhost.
            if (buffer.Length < 22)
                throw new ArgumentException("Buffer is too small.", nameof(buffer));

            connect[3] = 4;
            addressBytes.CopyTo(connect.Slice(4));
            PortToBytes(remoteEp.Port, connect.Slice(20));
            return 22;
        }

        throw new ArgumentException("SOCKS5 CONNECT requires an IPv4 or IPv6 address.", nameof(remoteEp));
    }

    /// <summary>
    ///     Starts negotiating asynchronously with the SOCKS server.
    /// </summary>
    /// <param name="host">The host to connect to.</param>
    /// <param name="port">The port to connect to.</param>
    /// <param name="callback">The method to call when the negotiation is complete.</param>
    /// <param name="proxyEndPoint">The IPEndPoint of the SOCKS proxy server.</param>
    /// <returns>An IAsyncProxyResult that references the asynchronous connection.</returns>
    public override AsyncProxyResult BeginNegotiate(string host, int port, HandShakeComplete callback,
        IPEndPoint proxyEndPoint, AsyncProxyResult asyncResult)
    {
        ProtocolComplete = callback;

        // The RFC 1961 service principal name defaults to rcmd/<proxy host>, so remember which server this
        // negotiation is aimed at before the socket connects.
        proxyHost = proxyEndPoint.Address.ToString();

        // The CONNECT request is written at ConnectOffset and is 7 + host.Length bytes long (VER CMD
        // RSV ATYP LEN host port), so the buffer must hold ConnectOffset + that, plus the largest
        // reply this handler reads back (ATYP=domain, 1-byte length + 255-byte name + port).
        Buffer = ArrayPool<byte>.Shared.Rent(Math.Max(
            ConnectOffset + 7 + host.Length,
            ConnectOffset + 5 + 1 + MaxDomainLength + 2));

        // first {ConnectOffset} bytes are reserved for authentication 
        handShakeLength = GetHostPortBytes(host, port, Buffer.AsMemory(ConnectOffset));
        // Assign all callback-visible state before BeginConnect can complete.
        var result = asyncResult ?? throw new ArgumentNullException(nameof(asyncResult));
        Server.BeginConnect(proxyEndPoint, OnConnect, Server);
        return result;
    }

    /// <summary>
    ///     Starts negotiating asynchronously with the SOCKS server.
    /// </summary>
    /// <param name="remoteEp">An IPEndPoint that represents the remote device.</param>
    /// <param name="callback">The method to call when the negotiation is complete.</param>
    /// <param name="proxyEndPoint">The IPEndPoint of the SOCKS proxy server.</param>
    /// <returns>An IAsyncProxyResult that references the asynchronous connection.</returns>
    public override AsyncProxyResult BeginNegotiate(IPEndPoint remoteEp, HandShakeComplete callback,
        IPEndPoint proxyEndPoint, AsyncProxyResult asyncResult)
    {
        ProtocolComplete = callback;

        // The RFC 1961 service principal name defaults to rcmd/<proxy host>, so remember which server this
        // negotiation is aimed at before the socket connects.
        proxyHost = proxyEndPoint.Address.ToString();

        // Longest CONNECT request is the IPv6 form (VER CMD RSV ATYP + 16-byte address + port = 22
        // bytes) at ConnectOffset; the reply read needs room for a 255-byte domain name.
        Buffer = ArrayPool<byte>.Shared.Rent(Math.Max(
            ConnectOffset + 22,
            ConnectOffset + 5 + 1 + MaxDomainLength + 2));

        // first {ConnectOffset} bytes are reserved for authentication 
        handShakeLength = GetEndPointBytes(remoteEp, Buffer.AsMemory(ConnectOffset));
        // Assign all callback-visible state before BeginConnect can complete.
        var result = asyncResult ?? throw new ArgumentNullException(nameof(asyncResult));
        Server.BeginConnect(proxyEndPoint, OnConnect, Server);
        return result;
    }

    /// <summary>
    ///     Called when the socket is connected to the remote server.
    /// </summary>
    /// <param name="ar">Stores state information for this asynchronous operation as well as any user-defined data.</param>
    private void OnConnect(IAsyncResult ar)
    {
        try
        {
            Server.EndConnect(ar);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
            return;
        }

        try
        {
            // RFC 1928 §3: offer exactly the method(s) we can complete. Advertising "no
            // authentication" first when the caller configured credentials lets a server pick
            // 0x00 and skip authentication entirely; advertising only the username/password
            // method forces the RFC 1929 subnegotiation (and fails cleanly when unconfigured
            // credentials are what the server demands).
            offeredMethod = HasCredentials ? MethodUsernamePassword
                : HasGssapi ? MethodGssapi
                : MethodNoAuthentication;
            Buffer[0] = Version5;
            Buffer[1] = 1;
            Buffer[2] = offeredMethod;
            Server.BeginSend(Buffer, 0, 3, SocketFlags.None, OnAuthSent,
                Server);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
        }
    }

    /// <summary>
    ///     Called when the authentication bytes have been sent.
    /// </summary>
    /// <param name="ar">Stores state information for this asynchronous operation as well as any user-defined data.</param>
    private void OnAuthSent(IAsyncResult ar)
    {
        try
        {
            HandleEndSend(ar, 3);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
            return;
        }

        try
        {
            BufferCount = 2;
            Received = 0;
            Server.BeginReceive(Buffer, 0, BufferCount, SocketFlags.None, OnAuthReceive,
                Server);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
        }
    }

    /// <summary>
    ///     Called when an authentication reply has been received.
    /// </summary>
    /// <param name="ar">Stores state information for this asynchronous operation as well as any user-defined data.</param>
    private void OnAuthReceive(IAsyncResult ar)
    {
        try
        {
            HandleEndReceive(ar);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
            return;
        }

        try
        {
            if (Received < BufferCount)
            {
                Server.BeginReceive(Buffer, Received, BufferCount - Received, SocketFlags.None,
                    OnAuthReceive, Server);
            }
            else
            {
                if (Buffer[0] != Version5)
                    throw new ProtocolViolationException("SOCKS5 method selection reply has an unexpected version.");

                var selected = Buffer[1];
                if (selected == 0xFF)
                    // RFC 1928 §3: the server's "no acceptable methods" answer.
                    throw new ProxyException("No acceptable SOCKS5 authentication method was selected.");

                // Only the method this handler actually offered may be selected. Accepting anything
                // else would let a server "choose" no-auth on a connection whose caller demanded
                // username/password, silently dropping the credentials the caller configured.
                if (selected != offeredMethod)
                    throw new ProxyException(
                        $"SOCKS5 server selected authentication method 0x{selected:X2}, " +
                        $"which was not offered (only 0x{offeredMethod:X2} was).");

                AuthMethod authenticate = selected == MethodUsernamePassword
                    ? new AuthUserPass(Server, Username, Password)
                    : selected == MethodGssapi
                        ? new AuthGssapi(Server, gssapiPackage ?? "Negotiate",
                            string.IsNullOrWhiteSpace(gssapiTargetName)
                                ? AuthGssapi.DefaultTargetName(proxyHost)
                                : gssapiTargetName!)
                        : new AuthNone(Server);

                authenticate.BeginAuthenticate(OnAuthenticated);
            }
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
        }
    }

    /// <summary>
    ///     Called when the socket has been successfully authenticated with the server.
    /// </summary>
    /// <param name="e">The exception that has occurred while authenticating, or <em>null</em> if no error occurred.</param>
    private void OnAuthenticated(Exception? e)
    {
        if (e != null)
        {
            OnProtocolComplete(e);
            return;
        }

        try
        {
            // BufferCount must describe the CONNECT request itself (not the 2-byte method-selection
            // reply left over in the same buffer) so OnSent can detect a short write and drain the
            // rest instead of reading a reply stream that is still missing request bytes.
            BufferCount = handShakeLength;
            connectBytesSent = 0;
            Server.BeginSend(Buffer, ConnectOffset, handShakeLength, SocketFlags.None, OnSent,
                Server);
        }
        catch (Exception ex)
        {
            OnProtocolComplete(ex);
        }
    }

    /// <summary>
    ///     Called when the connection request has been sent.
    /// </summary>
    /// <param name="ar">Stores state information for this asynchronous operation as well as any user-defined data.</param>
    private void OnSent(IAsyncResult ar)
    {
        try
        {
            var sent = Server.EndSend(ar);
            if (sent <= 0) throw new SocketException(10054);

            connectBytesSent += sent;

            // A TCP write may accept only part of the request. Reading the reply now would block
            // forever (the server is still waiting for the remaining CONNECT bytes), so keep
            // sending until the whole request is on the wire.
            if (connectBytesSent < BufferCount)
            {
                Server.BeginSend(Buffer, ConnectOffset + connectBytesSent, BufferCount - connectBytesSent,
                    SocketFlags.None, OnSent, Server);
                return;
            }
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
            return;
        }

        try
        {
            BufferCount = 5;
            Received = 0;
            Server.BeginReceive(Buffer, 0, BufferCount, SocketFlags.None, OnReceive,
                Server);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
        }
    }

    /// <summary>
    ///     Called when a connection reply has been received.
    /// </summary>
    /// <param name="ar">Stores state information for this asynchronous operation as well as any user-defined data.</param>
    private void OnReceive(IAsyncResult ar)
    {
        try
        {
            HandleEndReceive(ar);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
            return;
        }

        try
        {
            if (Received == BufferCount)
                ProcessReply(Buffer);
            else
                Server.BeginReceive(Buffer, Received, BufferCount - Received, SocketFlags.None,
                    OnReceive, Server);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
        }
    }

    /// <summary>
    ///     Processes the received reply.
    /// </summary>
    /// <param name="buffer">The received reply</param>
    /// <exception cref="ProtocolViolationException">The received reply is invalid.</exception>
    private void ProcessReply(byte[] buffer)
    {
        // The reply header (VER REP RSV ATYP …) is still intact in `buffer` here; it is overwritten
        // below by the bound-address read. Validate it before that happens, otherwise a failed
        // CONNECT (REP != 0) is silently treated as a success once the buffer is reused.
        if (buffer[0] != Version5)
            throw new ProtocolViolationException("SOCKS5 connect reply has an unexpected version.");

        if (buffer[1] != 0) throw new ProxyException(buffer[1]);

        int lengthToRead;
        switch (buffer[3])
        {
            case 1:
                lengthToRead = 5; //IPv4 address with port - 1 byte
                break;
            case 3:
                lengthToRead = buffer[4] + 2; //domain name with port
                break;
            case 4:
                lengthToRead = 17; //IPv6 address with port - 1 byte
                break;
            default:
                throw new ProtocolViolationException();
        }

        Received = 0;
        BufferCount = lengthToRead;
        Server.BeginReceive(Buffer, 0, BufferCount, SocketFlags.None, OnReadLast, Server);
    }

    /// <summary>
    ///     Called when the last bytes are read from the socket.
    /// </summary>
    /// <param name="ar">Stores state information for this asynchronous operation as well as any user-defined data.</param>
    private void OnReadLast(IAsyncResult ar)
    {
        try
        {
            HandleEndReceive(ar);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
            return;
        }

        try
        {
            if (Received == BufferCount)
                OnProtocolComplete(null);
            else
                Server.BeginReceive(Buffer, Received, BufferCount - Received, SocketFlags.None,
                    OnReadLast, Server);
        }
        catch (Exception e)
        {
            OnProtocolComplete(e);
        }
    }
}