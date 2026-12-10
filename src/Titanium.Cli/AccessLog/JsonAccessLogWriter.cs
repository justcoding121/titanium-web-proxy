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
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly StreamWriter _writer;
    private readonly double _sampleRate;
    private readonly Channel<string> _pending;
    private readonly Task _pump;
    private readonly LiteSink _sink;

    public JsonAccessLogWriter(string path, double sampleRate = 1.0)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _writer = new StreamWriter(
            new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = false,
        };
        _sampleRate = sampleRate <= 0 ? 0 : Math.Clamp(sampleRate, 0, 1);
        _pending = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        _sink = new LiteSink(this);
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Flat-path sink. Session completions still use <see cref="TryWrite"/>.</summary>
    internal ILiteAccessLogSink Sink => _sink;

    public static string FormatRecord(AccessLogEntry entry)
    {
        var record = new Dictionary<string, object?>
        {
            ["ts"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["method"] = entry.Method,
            ["url"] = entry.Url,
            ["host"] = entry.Host,
            ["status"] = entry.Status,
            ["durationMs"] = entry.DurationMs.HasValue ? Math.Round(entry.DurationMs.Value, 3) : null,
            ["clientIp"] = entry.ClientIp,
        };
        AddIfPresent(record, "route", entry.Route);
        AddIfPresent(record, "cluster", entry.Cluster);
        AddIfPresent(record, "destination", entry.Destination);
        AddIfPresent(record, "error", entry.Error);
        AddIfPresent(record, "requestId", entry.RequestId);
        AddIfPresent(record, "traceId", entry.TraceId);
        return JsonSerializer.Serialize(record, JsonOptions);
    }

    private static void AddIfPresent(Dictionary<string, object?> record, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            record[name] = value;
        }
    }

    public static string FormatLine(SessionEventArgs session)
    {
        var req = session.HttpClient.Request;
        var resp = session.HttpClient.Response;
        var durationMs = session.Timing?.TotalDuration.TotalMilliseconds;
        return FormatRecord(new AccessLogEntry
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
        });
    }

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

        WriteLine(FormatLine(session));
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

        WriteLine(FormatRecord(new AccessLogEntry
        {
            Method = method,
            Url = url,
            Host = host,
            Status = status,
            DurationMs = durationMs,
            ClientIp = clientIp,
        }));
    }

    private bool ShouldSample()
    {
        if (_sampleRate <= 0)
        {
            return false;
        }

        return _sampleRate >= 1.0 || Random.Shared.NextDouble() <= _sampleRate;
    }

    private void WriteLine(string line) => _pending.Writer.TryWrite(line);

    private async Task PumpAsync()
    {
        var reader = _pending.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var line))
                _writer.WriteLine(line);
            _writer.Flush();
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

        _writer.Dispose();
    }

    private sealed class LiteSink : ILiteAccessLogSink
    {
        private readonly JsonAccessLogWriter _owner;

        public LiteSink(JsonAccessLogWriter owner) => _owner = owner;

        public void Record(in LiteAccessLogRecord record)
        {
            if (!_owner.ShouldSample())
                return;

            _owner.WriteLine(FormatRecord(new AccessLogEntry
            {
                Method = record.Method,
                Url = record.Target,
                Status = record.StatusCode,
                DurationMs = record.DurationMs,
                ClientIp = record.ClientIp,
                Route = record.RouteId,
                Cluster = record.ClusterId,
                Destination = record.DestinationId,
            }));
        }
    }
}
