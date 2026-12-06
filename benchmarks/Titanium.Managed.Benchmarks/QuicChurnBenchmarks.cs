using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Quic;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Engines;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using Titanium.Quic;

#pragma warning disable CA1416 // The platform stack is an optional peer, started only when the listener flag is set.

namespace Titanium.Managed.Benchmarks;

/// <summary>
/// Connection churn: the shape a proxy runs, one new QUIC connection after another against a listener
/// that already exists. The listener is created once in <c>GlobalSetup</c> and reused for the whole cell.
/// <para>
/// Inside the per-connection setup latency: <c>ConnectAsync</c> (a real handshake), opening a
/// bidirectional stream, writing one byte, the server accepting the connection and the stream and
/// reading the byte, and the one-byte echo arriving back at the client. Outside it: building the
/// client options, closing the connection, and the server-side teardown.
/// </para>
/// <para>
/// Inside the connections-per-second wall time (one invocation): everything above plus the client
/// <c>CloseAsync</c> and <c>DisposeAsync</c>, and waiting until the server has torn down every connection of
/// the invocation. Outside both: creating the certificate, binding the listener and one smoke
/// connection, all of which are <c>GlobalSetup</c> work.
/// </para>
/// <para>
/// A connection that does not complete is not hidden. Its attempt stays in the sample set with the time
/// it took to fail (so it lands in the tail of the percentiles) and is counted in the <c>Failed</c> column.
/// <c>Conn/s</c> counts completed connections only.
/// </para>
/// <para>
/// BenchmarkDotNet reports one time per invocation (here divided by <c>OperationsPerInvoke</c>), so its
/// own percentile columns would be percentiles of batch means, not of connections. The per-connection
/// latencies are therefore recorded here and the columns of <see cref="ChurnColumnsAttribute"/> are added
/// to this cell only.
/// </para>
/// </summary>
[Config(typeof(TlsBenchmarkConfig))]
[ChurnColumns]
public class QuicChurnBenchmarks
{
    /// <summary>Connections one sequential invocation opens and closes back to back.</summary>
    internal const int SequentialConnections = 200;

    /// <summary>Connections kept in flight at once by the concurrent sub-case.</summary>
    internal const int ConcurrentInFlight = 64;

    /// <summary>Connections each in-flight worker opens, one after another, per concurrent invocation.</summary>
    internal const int ConcurrentRounds = 4;

    internal const int ConcurrentConnections = ConcurrentInFlight * ConcurrentRounds;

    private X509Certificate2 _certificate = null!;

    private ChurnRig _rig = null!;

    private readonly List<ChurnBlock> _blocks = new();

    public static IEnumerable<StackKind> Stacks() => QuicBenchHarness.Stacks();

    [ParamsSource(nameof(Stacks))]
    public StackKind Stack { get; set; }

    [GlobalSetup(Target = nameof(Sequential200))]
    public Task SetupSequential() => SetupAsync(nameof(Sequential200));

    [GlobalSetup(Target = nameof(Concurrent64))]
    public Task SetupConcurrent() => SetupAsync(nameof(Concurrent64));

    [GlobalCleanup(Target = nameof(Sequential200))]
    public Task CleanupSequential() => CleanupAsync(nameof(Sequential200));

    [GlobalCleanup(Target = nameof(Concurrent64))]
    public Task CleanupConcurrent() => CleanupAsync(nameof(Concurrent64));

    /// <summary>
    /// 200 connections opened and closed back to back, one at a time. The cell reports time per
    /// connection, so 1 / Mean is the sequential connections per second.
    /// </summary>
    [Benchmark(OperationsPerInvoke = SequentialConnections)]
    public async Task Sequential200()
    {
        _blocks.Add(await ChurnRunner.RunAsync(_rig, inFlight: 1, rounds: SequentialConnections).ConfigureAwait(false));
    }

    /// <summary>
    /// 64 connections in flight at once, each of the 64 workers opening and closing
    /// <see cref="ConcurrentRounds"/> connections in turn, so 256 connections per invocation with the
    /// in-flight count held at 64 until the last round drains. The cell reports time per connection.
    /// </summary>
    [Benchmark(OperationsPerInvoke = ConcurrentConnections)]
    public async Task Concurrent64()
    {
        _blocks.Add(await ChurnRunner.RunAsync(_rig, ConcurrentInFlight, ConcurrentRounds).ConfigureAwait(false));
    }

    private async Task SetupAsync(string caseName)
    {
        _certificate = TlsBenchHarness.CreateEcdsa();
        _blocks.Clear();
        ChurnResults.Delete(Stack, caseName);
        _rig = await ChurnRig.StartAsync(Stack, _certificate).ConfigureAwait(false);

        // One smoke connection proves the listener answers before anything is timed. Its latency is discarded.
        double smoke = await _rig.OneConnectionAsync().ConfigureAwait(false);
        if (smoke < 0)
        {
            throw new InvalidOperationException("The smoke connection failed: " + _rig.FirstClientFailure);
        }

        await _rig.DrainServerAsync().ConfigureAwait(false);
    }

    private async Task CleanupAsync(string caseName)
    {
        ChurnResults.Write(Stack, caseName, _blocks, _rig);
        await _rig.DisposeAsync().ConfigureAwait(false);
        _certificate.Dispose();
    }
}

/// <summary>
/// One invocation: its wall time and the setup latency of every connection attempt in it, in
/// microseconds. A negative latency is a failed attempt and its magnitude is the time it took to fail.
/// </summary>
internal readonly record struct ChurnBlock(double WallMicroseconds, double[] Latencies);

/// <summary>Runs <c>inFlight</c> workers that each open and close <c>rounds</c> connections one after another.</summary>
internal static class ChurnRunner
{
    internal static async Task<ChurnBlock> RunAsync(ChurnRig rig, int inFlight, int rounds)
    {
        var latencies = new double[inFlight * rounds];
        long start = Stopwatch.GetTimestamp();
        if (inFlight == 1)
        {
            for (int i = 0; i < rounds; i++)
            {
                latencies[i] = await rig.OneConnectionAsync().ConfigureAwait(false);
            }
        }
        else
        {
            var workers = new Task[inFlight];
            for (int w = 0; w < inFlight; w++)
            {
                int worker = w;
                workers[w] = Task.Run(async () =>
                {
                    for (int round = 0; round < rounds; round++)
                    {
                        latencies[(round * inFlight) + worker] = await rig.OneConnectionAsync().ConfigureAwait(false);
                    }
                });
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }

        await rig.DrainServerAsync().ConfigureAwait(false);
        return new ChurnBlock(Stopwatch.GetElapsedTime(start).TotalMicroseconds, latencies);
    }
}

/// <summary>The long-lived listener, its accept loop, and the client side of one connection.</summary>
internal abstract class ChurnRig : IAsyncDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _stop = new();

    private readonly object _gate = new();

    private readonly List<Task> _handlers = new();

    private Task _acceptLoop = Task.CompletedTask;

    private Exception? _fatal;

    private int _serverHandshakeFailures;

    private int _serverHandlerFailures;

    private string? _firstClientFailure;

    private string? _firstServerFailure;

    /// <summary>Gets the first client-side failure message, or null.</summary>
    internal string? FirstClientFailure => Volatile.Read(ref _firstClientFailure);

    /// <summary>Gets how many accepted handshakes the server reported as failed, over the whole run.</summary>
    internal int ServerHandshakeFailures => Volatile.Read(ref _serverHandshakeFailures);

    /// <summary>Gets how many accepted connections failed on the server after the handshake, over the whole run.</summary>
    internal int ServerHandlerFailures => Volatile.Read(ref _serverHandlerFailures);

    /// <summary>Gets the first server-side failure message, or null.</summary>
    internal string? FirstServerFailure => Volatile.Read(ref _firstServerFailure);

    internal static async Task<ChurnRig> StartAsync(StackKind stack, X509Certificate2 certificate)
    {
        ChurnRig rig = stack == StackKind.Platform ? new PlatformRig() : new ManagedRig();
        try
        {
            await rig.ListenAsync(certificate).ConfigureAwait(false);
            rig._acceptLoop = Task.Run(rig.AcceptLoopAsync);
            return rig;
        }
        catch
        {
            await rig.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Opens one connection and a stream on it, round-trips one byte, closes the connection, and returns
    /// the setup latency in microseconds. A connection that fails to complete returns the negative of the
    /// time it took to fail.
    /// </summary>
    internal async Task<double> OneConnectionAsync()
    {
        ThrowIfFatal();
        var buffer = new byte[1];
        using var budget = new CancellationTokenSource(Budget);
        object options = NewClientOptions();
        long start = Stopwatch.GetTimestamp();
        IAsyncDisposable? connection = null;
        try
        {
            connection = await ConnectAsync(options, budget.Token).ConfigureAwait(false);
            Stream stream = await OpenStreamAsync(connection, budget.Token).ConfigureAwait(false);
            await stream.WriteAsync(buffer, budget.Token).ConfigureAwait(false);
            int read = await stream.ReadAsync(buffer, budget.Token).ConfigureAwait(false);
            double latency = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (read != 1)
            {
                throw new EndOfStreamException("The echo of the setup byte did not arrive.");
            }

            await stream.DisposeAsync().ConfigureAwait(false);
            return latency;
        }
        catch (Exception exception) when (IsCloseException(exception))
        {
            Interlocked.CompareExchange(ref _firstClientFailure, exception.GetType().Name + ": " + exception.Message, null);
            return -Math.Max(1.0, Stopwatch.GetElapsedTime(start).TotalMicroseconds);
        }
        finally
        {
            if (connection is not null)
            {
                try
                {
                    await CloseAsync(connection, budget.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (IsCloseException(exception))
                {
                }

                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Waits until the server side has finished with every connection accepted so far.</summary>
    internal async Task DrainServerAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (_gate)
            {
                pending = _handlers.ToArray();
                _handlers.Clear();
            }

            if (pending.Length == 0)
            {
                break;
            }

            await Task.WhenAll(pending).WaitAsync(Budget).ConfigureAwait(false);
        }

        ThrowIfFatal();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try
        {
            await StopListenerAsync().ConfigureAwait(false);
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or QuicException)
        {
        }

        _stop.Dispose();
    }

    protected abstract Task ListenAsync(X509Certificate2 certificate);

    protected abstract Task StopListenerAsync();

    protected abstract object NewClientOptions();

    protected abstract Task<IAsyncDisposable> ConnectAsync(object options, CancellationToken cancellationToken);

    protected abstract Task<Stream> OpenStreamAsync(IAsyncDisposable connection, CancellationToken cancellationToken);

    /// <summary>Accepts the next connection that finished its handshake. A handshake that failed on the server throws here.</summary>
    protected abstract Task<IAsyncDisposable> AcceptAsync(CancellationToken cancellationToken);

    /// <summary>Accepts the next stream on a server connection.</summary>
    protected abstract Task<Stream> AcceptStreamAsync(IAsyncDisposable connection, CancellationToken cancellationToken);

    /// <summary>Sends CONNECTION_CLOSE with error code 0. Disposing alone does not send it on the managed stack, so both stacks close the same way.</summary>
    protected abstract Task CloseAsync(IAsyncDisposable connection, CancellationToken cancellationToken);

    /// <summary>The exceptions a connection that ends badly or is torn down can throw. Anything else is a bug in the harness and stops the run.</summary>
    protected virtual bool IsCloseException(Exception exception) =>
        exception is IOException or QuicException or ObjectDisposedException or OperationCanceledException;

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                IAsyncDisposable connection = await AcceptAsync(_stop.Token).ConfigureAwait(false);
                Task handler = HandleAsync(connection);
                lock (_gate)
                {
                    _handlers.Add(handler);
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (IsCloseException(exception))
            {
                // A handshake the listener gave up on. It is counted and the loop keeps accepting.
                Interlocked.Increment(ref _serverHandshakeFailures);
                Interlocked.CompareExchange(ref _firstServerFailure, "accept: " + exception.GetType().Name + ": " + exception.Message, null);
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref _fatal, exception, null);
                return;
            }
        }
    }

    private async Task HandleAsync(IAsyncDisposable connection)
    {
        try
        {
            using var budget = new CancellationTokenSource(Budget);
            var buffer = new byte[1];
            Stream stream = await AcceptStreamAsync(connection, budget.Token).ConfigureAwait(false);
            if (await stream.ReadAsync(buffer, budget.Token).ConfigureAwait(false) != 1)
            {
                throw new EndOfStreamException("The setup byte did not arrive.");
            }

            await stream.WriteAsync(buffer, budget.Token).ConfigureAwait(false);

            // The client closes its connection next. Reading to the end holds the server open until it does,
            // so the teardown cost is the same on both stacks and is paid inside the invocation.
            try
            {
                while (await stream.ReadAsync(buffer, budget.Token).ConfigureAwait(false) > 0)
                {
                }
            }
            catch (Exception exception) when (IsCloseException(exception))
            {
            }

            await stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (IsCloseException(exception))
        {
            Interlocked.Increment(ref _serverHandlerFailures);
            Interlocked.CompareExchange(ref _firstServerFailure, "handler: " + exception.GetType().Name + ": " + exception.Message, null);
        }
        catch (Exception exception)
        {
            Interlocked.CompareExchange(ref _fatal, exception, null);
        }
        finally
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (IsCloseException(exception))
            {
            }
        }
    }

    private void ThrowIfFatal()
    {
        Exception? fatal = Volatile.Read(ref _fatal);
        if (fatal is not null)
        {
            throw new InvalidOperationException("The churn harness failed: " + fatal.Message, fatal);
        }
    }

    private sealed class ManagedRig : ChurnRig
    {
        private ManagedQuicListener _listener = null!;

        protected override async Task ListenAsync(X509Certificate2 certificate)
        {
            _listener = await ManagedQuicListener.ListenAsync(new ManagedQuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new ManagedQuicServerConnectionOptions
                {
                    ServerAuthenticationOptions = QuicBenchHarness.ServerOptions(certificate),
                }),
            }).ConfigureAwait(false);
            QuicBenchHarness.RequireEphemeral(_listener.LocalEndPoint.Port);
        }

        protected override async Task StopListenerAsync()
        {
            if (_listener is not null)
            {
                await _listener.DisposeAsync().ConfigureAwait(false);
            }
        }

        protected override object NewClientOptions() => new ManagedQuicClientConnectionOptions
        {
            RemoteEndPoint = _listener.LocalEndPoint,
            ClientAuthenticationOptions = QuicBenchHarness.ClientOptions(),
        };

        protected override async Task<IAsyncDisposable> ConnectAsync(object options, CancellationToken cancellationToken) =>
            await ManagedQuicConnection.ConnectAsync((ManagedQuicClientConnectionOptions)options, cancellationToken).ConfigureAwait(false);

        protected override async Task<Stream> OpenStreamAsync(IAsyncDisposable connection, CancellationToken cancellationToken) =>
            await ((ManagedQuicConnection)connection).OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken).ConfigureAwait(false);

        protected override async Task<IAsyncDisposable> AcceptAsync(CancellationToken cancellationToken) =>
            await _listener.AcceptConnectionAsync(cancellationToken).ConfigureAwait(false);

        protected override async Task<Stream> AcceptStreamAsync(IAsyncDisposable connection, CancellationToken cancellationToken) =>
            await ((ManagedQuicConnection)connection).AcceptInboundStreamAsync(cancellationToken).ConfigureAwait(false);

        protected override async Task CloseAsync(IAsyncDisposable connection, CancellationToken cancellationToken) =>
            await ((ManagedQuicConnection)connection).CloseAsync(0, cancellationToken).ConfigureAwait(false);
    }

    private sealed class PlatformRig : ChurnRig
    {
        private QuicListener _listener = null!;

        protected override async Task ListenAsync(X509Certificate2 certificate)
        {
            if (!QuicBenchHarness.PlatformListenerAllowed)
            {
                throw new InvalidOperationException("Set TITANIUM_QUIC_PLATFORM_LISTENER=1 to start the platform QUIC listener.");
            }

            if (!QuicListener.IsSupported)
            {
                throw new InvalidOperationException("The platform QUIC listener is not supported on this machine.");
            }

            _listener = await QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ApplicationProtocols = new List<System.Net.Security.SslApplicationProtocol> { QuicBenchHarness.Protocol },
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                {
                    DefaultCloseErrorCode = 0,
                    DefaultStreamErrorCode = 0,
                    IdleTimeout = TimeSpan.FromMinutes(1),
                    MaxInboundBidirectionalStreams = 4,
                    ServerAuthenticationOptions = QuicBenchHarness.ServerOptions(certificate),
                }),
            }).ConfigureAwait(false);
            QuicBenchHarness.RequireEphemeral(_listener.LocalEndPoint.Port);
        }

        protected override async Task StopListenerAsync()
        {
            if (_listener is not null)
            {
                await _listener.DisposeAsync().ConfigureAwait(false);
            }
        }

        protected override object NewClientOptions() => new QuicClientConnectionOptions
        {
            RemoteEndPoint = _listener.LocalEndPoint,
            DefaultCloseErrorCode = 0,
            DefaultStreamErrorCode = 0,
            IdleTimeout = TimeSpan.FromMinutes(1),
            ClientAuthenticationOptions = QuicBenchHarness.ClientOptions(),
        };

        protected override async Task<IAsyncDisposable> ConnectAsync(object options, CancellationToken cancellationToken) =>
            await QuicConnection.ConnectAsync((QuicClientConnectionOptions)options, cancellationToken).ConfigureAwait(false);

        protected override async Task<Stream> OpenStreamAsync(IAsyncDisposable connection, CancellationToken cancellationToken) =>
            await ((QuicConnection)connection).OpenOutboundStreamAsync(QuicStreamType.Bidirectional, cancellationToken).ConfigureAwait(false);

        protected override async Task<IAsyncDisposable> AcceptAsync(CancellationToken cancellationToken) =>
            await _listener.AcceptConnectionAsync(cancellationToken).ConfigureAwait(false);

        protected override async Task<Stream> AcceptStreamAsync(IAsyncDisposable connection, CancellationToken cancellationToken) =>
            await ((QuicConnection)connection).AcceptInboundStreamAsync(cancellationToken).ConfigureAwait(false);

        protected override async Task CloseAsync(IAsyncDisposable connection, CancellationToken cancellationToken) =>
            await ((QuicConnection)connection).CloseAsync(0, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The hand-off between the benchmark process, which records the per-connection latencies, and the
/// BenchmarkDotNet host, whose columns print them. One text file per stack and sub-case.
/// </summary>
internal static class ChurnResults
{
    internal static string Directory
    {
        get
        {
            string? overridden = Environment.GetEnvironmentVariable("TITANIUM_CHURN_DIR");
            return string.IsNullOrEmpty(overridden) ? Path.Combine(Path.GetTempPath(), "titanium-churn") : overridden;
        }
    }

    internal static string PathFor(StackKind stack, string caseName) =>
        Path.Combine(Directory, stack.ToString() + "-" + caseName + ".csv");

    internal static void Delete(StackKind stack, string caseName)
    {
        System.IO.Directory.CreateDirectory(Directory);
        File.Delete(PathFor(stack, caseName));
    }

    /// <summary>
    /// One line per invocation, in the order they ran: <c>wallMicroseconds;count;latency,latency,...</c> in
    /// microseconds, a failed attempt written as a negative number. A last line starting with <c>#</c> carries
    /// the server-side failure counts and the first failure message for the whole run.
    /// </summary>
    internal static void Write(StackKind stack, string caseName, IReadOnlyList<ChurnBlock> blocks, ChurnRig rig)
    {
        var text = new StringBuilder();
        foreach (ChurnBlock block in blocks)
        {
            text.Append(block.WallMicroseconds.ToString("F1", CultureInfo.InvariantCulture)).Append(';')
                .Append(block.Latencies.Length.ToString(CultureInfo.InvariantCulture)).Append(';')
                .AppendJoin(',', block.Latencies.Select(value => value.ToString("F1", CultureInfo.InvariantCulture)))
                .Append('\n');
        }

        text.Append("# serverHandshakeFailures=").Append(rig.ServerHandshakeFailures.ToString(CultureInfo.InvariantCulture))
            .Append(" serverHandlerFailures=").Append(rig.ServerHandlerFailures.ToString(CultureInfo.InvariantCulture))
            .Append(" firstClientFailure=").Append(rig.FirstClientFailure ?? "none")
            .Append(" firstServerFailure=").Append(rig.FirstServerFailure ?? "none")
            .Replace("\r", " ").Append('\n');
        File.WriteAllText(PathFor(stack, caseName), text.ToString());
    }

    /// <summary>Every invocation the benchmark process ran, in order, jitting and warm-up included, and the footer text.</summary>
    internal static (List<ChurnBlock> Blocks, string Footer)? Read(StackKind stack, string caseName)
    {
        string path = PathFor(stack, caseName);
        if (!File.Exists(path))
        {
            return null;
        }

        var blocks = new List<ChurnBlock>();
        string footer = string.Empty;
        foreach (string line in File.ReadAllLines(path))
        {
            if (line.StartsWith('#'))
            {
                footer = line;
                continue;
            }

            string[] parts = line.Split(';');
            double[] latencies = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            blocks.Add(new ChurnBlock(double.Parse(parts[0], CultureInfo.InvariantCulture), latencies));
        }

        return (blocks, footer);
    }

    /// <summary>Nearest-rank percentile: the smallest sample with at least <paramref name="percent"/> percent of the samples at or below it.</summary>
    internal static double Percentile(IEnumerable<double> samples, double percent)
    {
        double[] sorted = samples.OrderBy(value => value).ToArray();
        int rank = (int)Math.Ceiling(percent / 100.0 * sorted.Length);
        return sorted[Math.Clamp(rank, 1, sorted.Length) - 1];
    }
}

/// <summary>
/// Adds the churn columns to the one cell this attribute is placed on. It is a configuration attribute,
/// so BenchmarkDotNet merges it with the class's <c>[Config(typeof(TlsBenchmarkConfig))]</c> and no other
/// cell, and not <c>TlsBenchmarkConfig</c> itself, changes.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class ChurnColumnsAttribute : Attribute, IConfigSource
{
    public IConfig Config { get; } = ManualConfig.CreateEmpty()
        .AddColumn(
            new ChurnColumn("Setup p50 (us)", "Connection setup latency, 50th percentile over every measured connection attempt, microseconds. A failed attempt counts at the time it took to fail.", ChurnStat.P50),
            new ChurnColumn("Setup p99 (us)", "Connection setup latency, 99th percentile (nearest rank) over every measured connection attempt, microseconds. A failed attempt counts at the time it took to fail.", ChurnStat.P99),
            new ChurnColumn("Conn/s", "Completed connections per second: completed connections divided by the summed wall time of the measured invocations.", ChurnStat.ConnectionsPerSecond),
            new ChurnColumn("Failed", "Connection attempts that did not complete, over the measured invocations, out of Attempts.", ChurnStat.Failed),
            new ChurnColumn("Attempts", "Connection attempts in the measured invocations.", ChurnStat.Attempts),
            new ChurnColumn("Server errors", "Handshakes and connections the server side reported as failed over the whole process, warm-up included.", ChurnStat.ServerErrors));
}

internal enum ChurnStat
{
    P50,
    P99,
    ConnectionsPerSecond,
    Failed,
    Attempts,
    ServerErrors,
}

internal sealed class ChurnColumn : IColumn
{
    private readonly ChurnStat _stat;

    internal ChurnColumn(string name, string legend, ChurnStat stat)
    {
        ColumnName = name;
        Legend = legend;
        _stat = stat;
    }

    public string Id => "Churn." + ColumnName;

    public string ColumnName { get; }

    public string Legend { get; }

    public bool AlwaysShow => true;

    public ColumnCategory Category => ColumnCategory.Custom;

    public int PriorityInCategory => (int)_stat;

    public bool IsNumeric => true;

    public UnitType UnitType => UnitType.Dimensionless;

    public bool IsAvailable(Summary summary) => true;

    public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => false;

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase) => GetValue(summary, benchmarkCase, SummaryStyle.Default);

    public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
    {
        string? stackText = benchmarkCase.Parameters.Items.FirstOrDefault(item => item.Name == nameof(QuicChurnBenchmarks.Stack))?.Value?.ToString();
        if (!Enum.TryParse(stackText, out StackKind stack))
        {
            return "?";
        }

        (List<ChurnBlock> Blocks, string Footer)? file = ChurnResults.Read(stack, benchmarkCase.Descriptor.WorkloadMethod.Name);
        BenchmarkReport? report = summary[benchmarkCase];
        if (file is null || report is null)
        {
            return "n/a";
        }

        List<ChurnBlock> all = file.Value.Blocks;

        // The invocations the benchmark process recorded are, in order, the jitting call, the warm-up, the
        // actual iterations, and then one extra allocation-measurement call. BenchmarkDotNet lists the
        // warm-up and the actual iterations as workload measurements but not the jitting call, so the first
        // recorded invocation may or may not have a measurement. Take the start offset where the recorded
        // wall times are closest to BenchmarkDotNet's own, refuse the result if any pair differs by more than
        // 2 percent plus 3 ms (BenchmarkDotNet times the call from outside, so it reads a little longer),
        // and keep the invocations BenchmarkDotNet calls Actual.
        List<Measurement> workload = report.AllMeasurements
            .Where(measurement => measurement.IterationMode == IterationMode.Workload && measurement.IterationStage is IterationStage.Jitting or IterationStage.Warmup or IterationStage.Actual)
            .ToList();
        int bestOffset = -1;
        double bestError = double.MaxValue;
        for (int offset = 0; offset + workload.Count <= all.Count; offset++)
        {
            double error = 0;
            for (int i = 0; i < workload.Count; i++)
            {
                error += Math.Abs((workload[i].Nanoseconds / 1000.0) - all[offset + i].WallMicroseconds);
            }

            if (error < bestError)
            {
                bestError = error;
                bestOffset = offset;
            }
        }

        if (bestOffset < 0)
        {
            return "mismatch";
        }

        var blocks = new List<ChurnBlock>();
        for (int i = 0; i < workload.Count; i++)
        {
            double measuredMicroseconds = workload[i].Nanoseconds / 1000.0;
            if (Math.Abs(measuredMicroseconds - all[bestOffset + i].WallMicroseconds) > (0.02 * measuredMicroseconds) + 3000)
            {
                return "mismatch";
            }

            if (workload[i].IterationStage == IterationStage.Actual)
            {
                blocks.Add(all[bestOffset + i]);
            }
        }
        if (blocks.Count == 0)
        {
            return "n/a";
        }

        double[] attempts = blocks.SelectMany(block => block.Latencies).ToArray();
        switch (_stat)
        {
            case ChurnStat.P50:
                return ChurnResults.Percentile(attempts.Select(Math.Abs), 50).ToString("F1", CultureInfo.InvariantCulture);
            case ChurnStat.P99:
                return ChurnResults.Percentile(attempts.Select(Math.Abs), 99).ToString("F1", CultureInfo.InvariantCulture);
            case ChurnStat.ConnectionsPerSecond:
                double completed = attempts.Count(value => value > 0);
                double seconds = blocks.Sum(block => block.WallMicroseconds) / 1_000_000.0;
                return (completed / seconds).ToString("F0", CultureInfo.InvariantCulture);
            case ChurnStat.Failed:
                return attempts.Count(value => value < 0).ToString(CultureInfo.InvariantCulture);
            case ChurnStat.Attempts:
                return attempts.Length.ToString(CultureInfo.InvariantCulture);
            default:
                string footer = file.Value.Footer;
                int handshake = FooterNumber(footer, "serverHandshakeFailures=");
                int handler = FooterNumber(footer, "serverHandlerFailures=");
                return (handshake + handler).ToString(CultureInfo.InvariantCulture);
        }
    }

    public override string ToString() => ColumnName;

    private static int FooterNumber(string footer, string key)
    {
        int at = footer.IndexOf(key, StringComparison.Ordinal);
        if (at < 0)
        {
            return 0;
        }

        int start = at + key.Length;
        int end = start;
        while (end < footer.Length && char.IsDigit(footer[end]))
        {
            end++;
        }

        return int.Parse(footer.AsSpan(start, end - start), CultureInfo.InvariantCulture);
    }
}
