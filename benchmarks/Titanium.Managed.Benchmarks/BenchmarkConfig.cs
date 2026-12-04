using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Exporters.Json;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;
using Perfolizer.Horology;

namespace Titanium.Managed.Benchmarks;

internal sealed class TlsBenchmarkConfig : ManualConfig
{
    public TlsBenchmarkConfig()
    {
        AddJob(Job.Default
            .WithWarmupCount(1)
            .WithIterationCount(10)
            .WithInvocationCount(1)
            .WithUnrollFactor(1)
            .WithLaunchCount(1)
            .WithId("local"));
        AddDiagnoser(MemoryDiagnoser.Default);
        AddColumn(StatisticColumn.Median, StatisticColumn.P95);
        AddExporter(JsonExporter.Full);
        AddLogger(ConsoleLogger.Default);
    }
}

/// <summary>
/// Steady-state config for the bulk QUIC cell only. <see cref="TlsBenchmarkConfig"/> pins
/// <c>InvocationCount=1</c>, so one bulk iteration is a single 16-transfer batch of about 2 ms.
/// BenchmarkDotNet warns that such an iteration is far below its 100 ms target, and a run made of
/// 2 ms bursts is exposed to P-state changes and background load between bursts. This job asks for
/// 250 ms iterations and deliberately leaves <c>InvocationCount</c> unset, so BenchmarkDotNet's
/// pilot chooses it. Both arms get the same job, so the platform/managed comparison stays fair.
/// The official TLS and QUIC cells stay on <see cref="TlsBenchmarkConfig"/>.
/// </summary>
internal sealed class QuicBulkBenchmarkConfig : ManualConfig
{
    public QuicBulkBenchmarkConfig()
    {
        AddJob(Job.Default
            .WithWarmupCount(3)
            .WithIterationCount(10)
            .WithLaunchCount(1)
            .WithIterationTime(TimeInterval.FromMilliseconds(250))
            .WithId("bulk-steady"));
        AddDiagnoser(MemoryDiagnoser.Default);
        AddColumn(StatisticColumn.Median, StatisticColumn.P95);
        AddExporter(JsonExporter.Full);
        AddLogger(ConsoleLogger.Default);
    }
}
