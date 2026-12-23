using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Web.Proxy.Http;
using Titanium.Web.Proxy.Models;

namespace Titanium.Web.Proxy.Http3;

/// <summary>
///     Request-only bag for interception-off H3→origin reverse fast paths (H3→H2 / H3→H3 / H3→H1).
///     Avoids <see cref="EventArguments.SessionEventArgs" />, <see cref="HttpWebClient" />,
///     null <c>HttpClientStream</c>, and the unused empty <see cref="Response" /> that the
///     full session graph allocates before origin headers arrive. Only <see cref="Request" /> is kept,
///     for HPACK/QPACK encoding.
/// </summary>
internal sealed class H3H2FastForward
{
    public Request Request { get; set; } = null!;
    public Response? Response { get; set; }

    /// <summary>
    ///     Pre-encoded QPACK HEADERS from the H3→H1 one-pass origin parse (no <see cref="Response"/>
    ///     header graph). When set, the client write path skips <c>EncodeResponse</c>.
    /// </summary>
    public byte[]? PreencodedQpackHeaders { get; set; }

    /// <summary>Valid prefix of <see cref="PreencodedQpackHeaders"/> when the block was rented.</summary>
    public int PreencodedQpackLength { get; set; }

    /// <summary>Return <see cref="PreencodedQpackHeaders"/> to <c>ArrayPool&lt;byte&gt;.Shared</c> after the client write.</summary>
    public bool PreencodedQpackRented { get; set; }

    /// <summary>Already-buffered tiny/medium body paired with <see cref="PreencodedQpackHeaders"/>.</summary>
    public byte[]? PreencodedBody { get; set; }

    /// <summary>
    ///     When <see cref="PreencodedBody"/> was rented from <c>BufferPool</c>, the valid byte count
    ///     (buffer may be larger). 0 means use <c>PreencodedBody.Length</c>.
    /// </summary>
    public int PreencodedBodyLength { get; set; }

    /// <summary>Return <see cref="PreencodedBody"/> to the buffer pool after the client write.</summary>
    public bool PreencodedBodyRented { get; set; }

    /// <summary>
    ///     Streamed origin body for large/chunked H3→H1 responses when QPACK was pre-encoded.
    /// </summary>
    public Func<Stream, CancellationToken, Task>? PreencodedStreamBodyWriter { get; set; }

    public ProxyEndPoint ProxyEndPoint { get; set; } = null!;
    public IExternalProxy? CustomUpStreamProxy { get; set; }
    public IPEndPoint? UpStreamEndPoint { get; set; }
    public int MaxBufferedBodyBytes { get; set; }

    /// <summary>Origin SNI / :authority host when ForwardHost rewrites the connect target.</summary>
    public string? OriginAuthorityHost { get; set; }

    /// <summary>Exact small POST/PUT body. Null when the request is bodiless.</summary>
    public byte[]? SmallBody { get; set; }

    /// <summary>Flat multi-backend connect target. Null keeps the listener forward host.</summary>
    public string? FlatConnectHost { get; set; }

    public int FlatConnectPort { get; set; }

    public string? RouteId { get; set; }

    public string? ClusterId { get; set; }

    public string? DestinationId { get; set; }

    public HeaderWirePatch ResponsePatch { get; set; }

    public int OriginStatus { get; set; }

    /// <summary>Decode :status for the access log. Stays false when the sink is null.</summary>
    public bool CaptureOriginStatus { get; set; }

    public List<byte[]>? InterimQpack { get; set; }

    public byte[]? TrailerQpack { get; set; }

    public Func<CancellationToken, Task<byte[]?>>? TrailersAfterBody { get; set; }

    public IDisposable? ActiveRequest { get; set; }

    public void Reset()
    {
        Request = null!;
        Response = null;
        PreencodedQpackHeaders = null;
        PreencodedQpackLength = 0;
        PreencodedQpackRented = false;
        PreencodedBody = null;
        PreencodedBodyLength = 0;
        PreencodedBodyRented = false;
        PreencodedStreamBodyWriter = null;
        ProxyEndPoint = null!;
        CustomUpStreamProxy = null;
        UpStreamEndPoint = null;
        MaxBufferedBodyBytes = 0;
        OriginAuthorityHost = null;
        SmallBody = null;
        FlatConnectHost = null;
        FlatConnectPort = 0;
        RouteId = null;
        ClusterId = null;
        DestinationId = null;
        ResponsePatch = default;
        OriginStatus = 0;
        CaptureOriginStatus = false;
        InterimQpack = null;
        TrailerQpack = null;
        TrailersAfterBody = null;
        ActiveRequest = null;
    }
}
