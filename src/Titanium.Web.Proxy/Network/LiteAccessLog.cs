using System;

namespace Titanium.Web.Proxy.Network;

/// <summary>
///     One completed exchange recorded without building a session.
/// </summary>
public readonly record struct LiteAccessLogRecord(
    DateTimeOffset Timestamp,
    string Method,
    string Target,
    string Protocol,
    int StatusCode,
    double DurationMs,
    long BytesIn,
    long BytesOut,
    string? ClientIp,
    string? RouteId,
    string? ClusterId,
    string? DestinationId,
    string? Error = null,
    string? RequestId = null,
    string? TraceId = null);

/// <summary>
///     Non-blocking sink for <see cref="LiteAccessLogRecord"/>. Implementations must not do
///     per-call disk I/O on the caller thread.
/// </summary>
public interface ILiteAccessLogSink
{
    void Record(in LiteAccessLogRecord record);
}
