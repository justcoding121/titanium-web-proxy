using System.Buffers;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Titanium.Web.Proxy.EventArguments;
using Titanium.Web.Proxy.Network;

namespace Titanium.Cli.AccessLog;

/// <summary>One completed request, as written to the access log.</summary>
public readonly struct AccessLogEntry
{
    public string? Method { get; init; }
    public string? Url { get; init; }
    public string? Host { get; init; }
    public int Status { get; init; }
    public double? DurationMs { get; init; }
    public string? ClientIp { get; init; }
    public string? Route { get; init; }
    public string? Cluster { get; init; }
    public string? Destination { get; init; }
    public string? Error { get; init; }
    public string? RequestId { get; init; }
    public string? TraceId { get; init; }
}

/// <summary>Appends one JSON object per completed session (opt-in; null writer = no-op).</summary>
public sealed class JsonAccessLogWriter : IDisposable
{
    private static readonly JsonEncodedText TsName = JsonEncodedText.Encode("ts");
    private static readonly JsonEncodedText MethodName = JsonEncodedText.Encode("method");
    private static readonly JsonEncodedText UrlName = JsonEncodedText.Encode("url");
    private static readonly JsonEncodedText HostName = JsonEncodedText.Encode("host");
    private static readonly JsonEncodedText StatusName = JsonEncodedText.Encode("status");
    private static readonly JsonEncodedText DurationName = JsonEncodedText.Encode("durationMs");
    private static readonly JsonEncodedText ClientIpName = JsonEncodedText.Encode("clientIp");
    private static readonly JsonEncodedText RouteName = JsonEncodedText.Encode("route");
    private static readonly JsonEncodedText ClusterName = JsonEncodedText.Encode("cluster");
    private static readonly JsonEncodedText DestinationName = JsonEncodedText.Encode("destination");
    private static readonly JsonEncodedText ErrorName = JsonEncodedText.Encode("error");
    private static readonly JsonEncodedText RequestIdName = JsonEncodedText.Encode("requestId");
    private static readonly JsonEncodedText TraceIdName = JsonEncodedText.Encode("traceId");
    private static readonly byte[] NewLine = Encoding.UTF8.GetBytes(Environment.NewLine);

    private readonly FileStream _file;
    private readonly double _sampleRate;
    private readonly Channel<QueuedAccess> _pending;
    private readonly Task _pump;
    private readonly LiteSink _sink;

    public JsonAccessLogWriter(string path, double sampleRate = 1.0)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.SequentialScan);
        _sampleRate = sampleRate <= 0 ? 0 : Math.Clamp(sampleRate, 0, 1);
        // 8192 absorbs a 100k RPS burst so DropOldest does not thrash the single reader.
        _pending = Channel.CreateBounded<QueuedAccess>(new BoundedChannelOptions(8192)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        _sink = new LiteSink(this);
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Sink used by flat relays and by session completion. One record, one line.</summary>
    internal ILiteAccessLogSink Sink => _sink;

    public static string FormatRecord(AccessLogEntry entry)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using var json = new Utf8JsonWriter(buffer);
        WriteEntry(json, entry, DateTimeOffset.UtcNow);
        json.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string FormatLine(SessionEventArgs session) =>
        FormatRecord(EntryFromSession(session));

    /// <summary>
    /// The peer address is read from the live socket. After the response bytes are sent that socket can
    /// already be closed, and a throw here used to drop the whole line.
    /// </summary>
    internal static string? ReadClientIp(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public void TryWrite(SessionEventArgs session)
    {
        if (!ShouldSample())
        {
            return;
        }

        Enqueue(EntryFromSession(session), DateTimeOffset.UtcNow);
    }

    public void TryWriteRecord(
        string? method,
        string? url,
        string? host,
        int status,
        double? durationMs,
        string? clientIp)
    {
        if (!ShouldSample())
        {
            return;
        }

        Enqueue(new AccessLogEntry
        {
            Method = method,
            Url = url,
            Host = host,
            Status = status,
            DurationMs = durationMs,
            ClientIp = clientIp,
        }, DateTimeOffset.UtcNow);
    }

    private static AccessLogEntry EntryFromSession(SessionEventArgs session)
    {
        var req = session.HttpClient.Request;
        var resp = session.HttpClient.Response;
        var durationMs = session.Timing?.TotalDuration.TotalMilliseconds;
        return new AccessLogEntry
        {
            Method = req.Method,
            Url = req.RequestUri?.ToString() ?? req.Url,
            Host = req.Host ?? req.RequestUri?.Host,
            Status = resp.StatusCode,
            DurationMs = durationMs,
            ClientIp = ReadClientIp(() => session.ClientRemoteEndPoint?.Address.ToString()),
            Route = session.MatchedRoute?.Id,
            Cluster = session.MatchedRoute?.ClusterId,
            Destination = session.UpstreamDestinationId,
            Error = session.ForwarderError == Titanium.Web.Proxy.Abstractions.Diagnostics.ForwarderError.None
                ? null
                : session.ForwarderError.ToString(),
            RequestId = session.ProxyRequestId,
            TraceId = session.ProxyTraceId,
        };
    }

    private static void WriteEntry(Utf8JsonWriter json, in AccessLogEntry entry, DateTimeOffset timestamp)
    {
        json.WriteStartObject();
        json.WriteString(TsName, timestamp.ToString("O", CultureInfo.InvariantCulture));
        WriteStringOrNull(json, MethodName, entry.Method);
        WriteStringOrNull(json, UrlName, entry.Url);
        WriteStringOrNull(json, HostName, entry.Host);
        json.WriteNumber(StatusName, entry.Status);
        if (entry.DurationMs is { } duration)
            json.WriteNumber(DurationName, Math.Round(duration, 3));
        else
            json.WriteNull(DurationName);
        WriteStringOrNull(json, ClientIpName, entry.ClientIp);
        WriteIfPresent(json, RouteName, entry.Route);
        WriteIfPresent(json, ClusterName, entry.Cluster);
        WriteIfPresent(json, DestinationName, entry.Destination);
        WriteIfPresent(json, ErrorName, entry.Error);
        WriteIfPresent(json, RequestIdName, entry.RequestId);
        WriteIfPresent(json, TraceIdName, entry.TraceId);
        json.WriteEndObject();
    }

    private static void WriteStringOrNull(Utf8JsonWriter json, JsonEncodedText name, string? value)
    {
        if (value is null)
            json.WriteNull(name);
        else
            json.WriteString(name, value);
    }

    private static void WriteIfPresent(Utf8JsonWriter json, JsonEncodedText name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            json.WriteString(name, value);
    }

    private bool ShouldSample()
    {
        if (_sampleRate <= 0)
        {
            return false;
        }

        return _sampleRate >= 1.0 || Random.Shared.NextDouble() <= _sampleRate;
    }

    private void Enqueue(AccessLogEntry entry, DateTimeOffset timestamp) =>
        _pending.Writer.TryWrite(new QueuedAccess(entry, timestamp));

    private async Task PumpAsync()
    {
        var reader = _pending.Reader;
        var buffer = new ArrayBufferWriter<byte>(1024);
        using var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = true });
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var item))
            {
                json.Reset(buffer);
                WriteEntry(json, item.Entry, item.Timestamp);
                await json.FlushAsync().ConfigureAwait(false);
                buffer.Write(NewLine);
            }

            if (buffer.WrittenCount == 0)
                continue;

            _file.Write(buffer.WrittenSpan);
            await _file.FlushAsync().ConfigureAwait(false);
            buffer.Clear();
        }
    }

    public void Dispose()
    {
        _pending.Writer.TryComplete();
        try
        {
            _pump.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The line is already flushed or the pump faulted; dispose the file either way.
        }

        _file.Dispose();
    }

    private readonly struct QueuedAccess
    {
        public QueuedAccess(AccessLogEntry entry, DateTimeOffset timestamp)
        {
            Entry = entry;
            Timestamp = timestamp;
        }

        public AccessLogEntry Entry { get; }
        public DateTimeOffset Timestamp { get; }
    }

    private sealed class LiteSink : ILiteAccessLogSink
    {
        private readonly JsonAccessLogWriter _owner;

        public LiteSink(JsonAccessLogWriter owner) => _owner = owner;

        public void Record(in LiteAccessLogRecord record)
        {
            if (!_owner.ShouldSample())
                return;

            _owner.Enqueue(new AccessLogEntry
            {
                Method = record.Method,
                Url = record.Target,
                Status = record.StatusCode,
                DurationMs = record.DurationMs,
                ClientIp = record.ClientIp,
                Route = record.RouteId,
                Cluster = record.ClusterId,
                Destination = record.DestinationId,
                Error = record.Error,
                RequestId = record.RequestId,
                TraceId = record.TraceId,
            }, record.Timestamp);
        }
    }
}
