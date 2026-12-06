namespace Titanium.Tls;

/// <summary>
/// RFC 8470 rules for HTTP requests carried in TLS 1.3 early data.
/// 0-RTT bytes are replayable and are not forward secret.
/// </summary>
public static class TlsEarlyData
{
    /// <summary>The largest early-data body this stack advertises in a ticket, in bytes.</summary>
    public const int MaxEarlyDataSize = 16384;

    /// <summary>The header a proxy adds when it forwarded a request in early data.</summary>
    public const string HeaderName = "Early-Data";

    /// <summary>The only defined value of <see cref="HeaderName"/>.</summary>
    public const string HeaderValue = "1";

    /// <summary>HTTP 425 Too Early. Returned for an unsafe method in early data, or when the upstream rejected early data.</summary>
    public const int TooEarlyStatusCode = 425;

    /// <summary>RFC 8470 allows early data only for safe methods: GET, HEAD, OPTIONS, and TRACE.</summary>
    public static bool IsSafeMethod(string? method) =>
        method is "GET" or "HEAD" or "OPTIONS" or "TRACE";

    /// <summary>
    /// A proxy may place the request in 0-RTT only when the caller asked and the method is safe.
    /// Anything else waits for the handshake.
    /// </summary>
    public static bool MaySendAsEarlyData(string? method, bool callerAsked) =>
        callerAsked && IsSafeMethod(method);

    /// <summary>
    /// True when the response should be 425 Too Early: the request arrived as early data and the method
    /// is not safe, or the upstream rejected the early data.
    /// </summary>
    public static bool ShouldAnswerTooEarly(string? method, bool receivedAsEarlyData, bool upstreamRejectedEarlyData) =>
        receivedAsEarlyData && (!IsSafeMethod(method) || upstreamRejectedEarlyData);
}
