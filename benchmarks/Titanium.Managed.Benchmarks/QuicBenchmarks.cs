using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace Titanium.Managed.Benchmarks;

[Config(typeof(TlsBenchmarkConfig))]
public class QuicHandshakeBenchmarks
{
    private X509Certificate2 _certificate = null!;

    public static IEnumerable<StackKind> Stacks() => QuicBenchHarness.Stacks();

    [ParamsSource(nameof(Stacks))]
    public StackKind Stack { get; set; }

    [GlobalSetup]
    public void Setup() => _certificate = TlsBenchHarness.CreateEcdsa();

    [GlobalCleanup]
    public void Cleanup() => _certificate.Dispose();

    [Benchmark(OperationsPerInvoke = 5)]
    public async Task Handshake()
    {
        for (int i = 0; i < 5; i++)
        {
            await QuicBenchHarness.Handshake(Stack, _certificate).ConfigureAwait(false);
        }
    }
}

[Config(typeof(TlsBenchmarkConfig))]
public class QuicSmallFlowBenchmarks
{
    private X509Certificate2 _certificate = null!;

    private QuicBenchHarness.Opened _opened = null!;

    private byte[] _payload = null!;

    private CancellationTokenSource _stop = null!;

    private Task? _echo;

    public static IEnumerable<StackKind> Stacks() => QuicBenchHarness.Stacks();

    [ParamsSource(nameof(Stacks))]
    public StackKind Stack { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        _certificate = TlsBenchHarness.CreateEcdsa();
        _payload = new byte[QuicBenchHarness.SmallBytes];
        _opened = await QuicBenchHarness.Open(Stack, _certificate).ConfigureAwait(false);
        _stop = new CancellationTokenSource();
        _echo = QuicBenchHarness.Echo(_opened, _stop.Token);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _stop.Cancel();
        await _opened.DisposeAsync().ConfigureAwait(false);
        if (_echo is not null)
        {
            await _echo.ConfigureAwait(false);
        }

        _stop.Dispose();
        _certificate.Dispose();
    }

    [Benchmark(OperationsPerInvoke = 50)]
    public async Task Small100()
    {
        for (int i = 0; i < 50; i++)
        {
            await QuicBenchHarness.Exchange(_opened, _payload).ConfigureAwait(false);
        }
    }
}

[Config(typeof(QuicBulkBenchmarkConfig))]
public class QuicBulkBenchmarks
{
    private X509Certificate2 _certificate = null!;

    private QuicBenchHarness.Opened _opened = null!;

    private byte[] _chunk = null!;

    public static IEnumerable<StackKind> Stacks() => QuicBenchHarness.Stacks();

    [ParamsSource(nameof(Stacks))]
    public StackKind Stack { get; set; }

    [GlobalSetup]
    public async Task Setup()
    {
        _certificate = TlsBenchHarness.CreateEcdsa();
        _chunk = new byte[QuicBenchHarness.ChunkBytes];
        _opened = await QuicBenchHarness.Open(Stack, _certificate).ConfigureAwait(false);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _opened.DisposeAsync().ConfigureAwait(false);
        _certificate.Dispose();
    }

    /// <summary>
    /// One bulk measurement: <see cref="QuicBenchHarness.RepeatedTransfers"/> back-to-back 64 KiB
    /// transfers on the connection opened in setup. <c>OperationsPerInvoke</c> makes BenchmarkDotNet
    /// report time per transfer, so the number means "time to move 64 KiB", not "time to wake a cold
    /// connection and move 64 KiB".
    /// </summary>
    [Benchmark(OperationsPerInvoke = QuicBenchHarness.RepeatedTransfers)]
    public Task Bulk64KiB() =>
        QuicBenchHarness.TransferRepeated(
            _opened,
            _chunk,
            QuicBenchHarness.RepeatedBulkBytes,
            QuicBenchHarness.RepeatedTransfers);
}
