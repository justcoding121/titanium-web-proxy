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
using System.Net.Sockets;
using System.Text;
using Titanium.Web.Proxy.Diagnostics;

namespace Titanium.Web.Proxy.ProxySocket.Authentication;

/// <summary>
///     This class implements the 'username/password authentication' scheme.
/// </summary>
internal sealed class AuthUserPass : AuthMethod
{
    /// <summary>RFC 1929 encodes ULEN/PLEN in a single octet.</summary>
    private const int MaxRfc1929FieldLength = 255;

    /// <summary>The only defined version of the RFC 1929 username/password subnegotiation.</summary>
    private const byte SubnegotiationVersion = 1;

    /// <summary>Holds the value of the Password property.</summary>
    private string password = string.Empty;

    // private variables
    /// <summary>Holds the value of the Username property.</summary>
    private string username = string.Empty;

    /// <summary>Validated UTF-8 byte length of <see cref="Username" /> (fits the one-octet ULEN field).</summary>
    private int usernameByteLength;

    /// <summary>Validated UTF-8 byte length of <see cref="Password" /> (fits the one-octet PLEN field).</summary>
    private int passwordByteLength;

    /// <summary>Number of subnegotiation bytes confirmed written to the socket.</summary>
    private int sentBytes;

    /// <summary>
    ///     Initializes a new AuthUserPass instance.
    /// </summary>
    /// <param name="server">The socket connection with the proxy server.</param>
    /// <param name="user">The username to use.</param>
    /// <param name="pass">The password to use.</param>
    /// <exception cref="ArgumentNullException"><c>user</c> -or- <c>pass</c> is null.</exception>
    public AuthUserPass(Socket server, string user, string pass) : base(server)
    {
        Username = user;
        Password = pass;
    }

    /// <summary>
    ///     Gets or sets the username to use when authenticating with the proxy server.
    /// </summary>
    /// <value>The username to use when authenticating with the proxy server.</value>
    /// <exception cref="ArgumentNullException">The specified value is null.</exception>
    /// <exception cref="ArgumentException">
    ///     The value does not fit the RFC 1929 one-octet ULEN field when encoded as UTF-8.
    /// </exception>
    private string Username
    {
        get => username;
        set
        {
            username = value ?? throw new ArgumentNullException(nameof(value));
            usernameByteLength = ValidateRfc1929Length(Encoding.UTF8.GetByteCount(username),
                nameof(value));
        }
    }

    /// <summary>
    ///     Gets or sets the password to use when authenticating with the proxy server.
    /// </summary>
    /// <value>The password to use when authenticating with the proxy server.</value>
    /// <exception cref="ArgumentNullException">The specified value is null.</exception>
    /// <exception cref="ArgumentException">
    ///     The value does not fit the RFC 1929 one-octet PLEN field when encoded as UTF-8.
    /// </exception>
    private string Password
    {
        get => password;
        set
        {
            password = value ?? throw new ArgumentNullException(nameof(value));
            passwordByteLength = ValidateRfc1929Length(Encoding.UTF8.GetByteCount(password),
                nameof(value));
        }
    }

    /// <summary>
    ///     Creates an array of bytes that has to be sent if the user wants to authenticate with the username/password
    ///     authentication scheme.
    /// </summary>
    /// <returns>
    ///     An array of bytes that has to be sent if the user wants to authenticate with the username/password
    ///     authentication scheme.
    /// </returns>
    private void GetAuthenticationBytes(Memory<byte> buffer)
    {
        // RFC 1929 encodes both ULEN and PLEN as a single octet, so the UTF-8 byte length (not the
        // char count) is what must fit in 255; both lengths were validated when the values were set.
        var span = buffer.Span;
        span[0] = SubnegotiationVersion;
        span[1] = (byte)usernameByteLength;
        Encoding.UTF8.GetBytes(Username, span.Slice(2, usernameByteLength));
        span[usernameByteLength + 2] = (byte)passwordByteLength;
        Encoding.UTF8.GetBytes(Password, span.Slice(usernameByteLength + 3, passwordByteLength));
    }

    private int GetAuthenticationLength()
    {
        return 3 + usernameByteLength + passwordByteLength;
    }

    /// <summary>
    ///     Rejects an RFC 1929 field whose UTF-8 encoding cannot fit the protocol's one-octet length
    ///     prefix. The check is on the encoded byte count, not the character count: a 200-character
    ///     non-ASCII user name can exceed 255 bytes, and the truncated prefix would desynchronize the
    ///     subnegotiation and send a corrupted credential.
    /// </summary>
    /// <param name="byteLength">UTF-8 byte length of the field.</param>
    /// <param name="paramName">Name of the originating parameter or property, for the exception.</param>
    /// <exception cref="ArgumentException">The UTF-8 encoding exceeds 255 bytes.</exception>
    private static int ValidateRfc1929Length(int byteLength, string paramName)
    {
        if (byteLength > MaxRfc1929FieldLength)
            throw new ArgumentException(
                $"SOCKS5 username/password must encode to at most {MaxRfc1929FieldLength} UTF-8 bytes " +
                $"(got {byteLength}).",
                paramName);

        return byteLength;
    }

    /// <summary>
    ///     Starts the asynchronous authentication process.
    /// </summary>
    /// <param name="callback">The method to call when the authentication is complete.</param>
    public override void BeginAuthenticate(HandShakeComplete callback)
    {
        var length = GetAuthenticationLength();
        Buffer = ArrayPool<byte>.Shared.Rent(length);
        GetAuthenticationBytes(Buffer);
        CallBack = callback;
        Server.BeginSend(Buffer, 0, length, SocketFlags.None, OnSent, Server);
    }

    /// <summary>
    ///     Called when the authentication bytes have been sent.
    /// </summary>
    /// <param name="ar">Stores state information for this asynchronous operation as well as any user-defined data.</param>
    private void OnSent(IAsyncResult ar)
    {
        try
        {
            var sent = Server.EndSend(ar);
            if (sent <= 0) throw new SocketException(10054);

            var expected = GetAuthenticationLength();
            sentBytes += sent;

            // A partial write leaves the server waiting for the rest of the subnegotiation; the
            // remainder must be written before the reply can arrive.
            if (sentBytes < expected)
            {
                Server.BeginSend(Buffer, sentBytes, expected - sentBytes, SocketFlags.None, OnSent, Server);
                return;
            }

            Server.BeginReceive(Buffer, 0, 2, SocketFlags.None, OnReceive, Server);
        }
        catch (Exception e)
        {
            OnCallBack(e);
        }
    }

    /// <summary>
    ///     Called when the socket received an authentication reply.
    /// </summary>
    /// <param name="ar">Stores state information for this asynchronous operation as well as any user-defined data.</param>
    private void OnReceive(IAsyncResult ar)
    {
        try
        {
            var recv = Server.EndReceive(ar);
            if (recv <= 0)
                throw new SocketException(10054);

            Received += recv;
            if (Received == 2)
            {
                // RFC 1929 §2: the server replies with VER (must be 1) then STATUS (0 = success).
                // Checking STATUS alone would accept a reply from a server that answered a different
                // subnegotiation version, where byte 1 means something else entirely.
                if (Buffer[0] != SubnegotiationVersion)
                    throw new ProxyException(
                        $"Unexpected SOCKS5 username/password subnegotiation version {Buffer[0]}.");

                if (Buffer[1] == 0)
                    OnCallBack(null);
                else
                    throw new ProxyException("Username/password combination not accepted.");
            }
            else
                Server.BeginReceive(Buffer, Received, 2 - Received, SocketFlags.None,
                    OnReceive, Server);
        }
        catch (Exception e)
        {
            OnCallBack(e);
        }
    }

    private void OnCallBack(Exception? exception)
    {
        // This buffer held the RFC 1929 username/password subnegotiation packet - the plaintext
        // proxy password in the clear. Returning it to the shared pool without clearing it first
        // would leave that plaintext sitting in a buffer any unrelated caller could rent next and,
        // depending on how much of it they actually overwrite before reading, potentially observe.
        ArrayPool<byte>.Shared.Return(TakeBuffer(), clearArray: true);
        if (exception == null) ProxyMetrics.AuthRoundCompleted("socks5-userpass");
        CallBack(exception);
    }
}