using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Titanium.Managed.Benchmarks;

/// <summary>
/// <c>probe quic-churn [managed|platform] [in-flight] [rounds] [repeats]</c>: the churn cell's connection
/// loop without BenchmarkDotNet, so the in-flight count can be varied. Each repeat opens in-flight times
/// rounds connections on one long-lived listener and prints completed and failed connections, the wall
/// time, connections per second and the setup latency p50 and p99 over the attempts.
/// </summary>
internal static class QuicChurnProbe
{
    internal static void Run(string[] args)
    {
        StackKind stack = args.Length > 0 && string.Equals(args[0], "platform", StringComparison.OrdinalIgnoreCase) ? StackKind.Platform : StackKind.Managed;
        int inFlight = args.Length > 1 && int.TryParse(args[1], out int parsedInFlight) ? parsedInFlight : 64;
        int rounds = args.Length > 2 && int.TryParse(args[2], out int parsedRounds) ? parsedRounds : 4;
        int repeats = args.Length > 3 && int.TryParse(args[3], out int parsedRepeats) ? parsedRepeats : 3;
        RunAsync(stack, inFlight, rounds, repeats).GetAwaiter().GetResult();
    }

    private static async Task RunAsync(StackKind stack, int inFlight, int rounds, int repeats)
    {
        using var certificate = TlsBenchHarness.CreateEcdsa();
        await using ChurnRig rig = await ChurnRig.StartAsync(stack, certificate).ConfigureAwait(false);
        await rig.OneConnectionAsync().ConfigureAwait(false);
        await rig.DrainServerAsync().ConfigureAwait(false);
        for (int repeat = 0; repeat < repeats; repeat++)
        {
            ChurnBlock block = await ChurnRunner.RunAsync(rig, inFlight, rounds).ConfigureAwait(false);
            double[] attempts = block.Latencies;
            int failed = attempts.Count(value => value < 0);
            double seconds = block.WallMicroseconds / 1_000_000.0;
            Console.WriteLine(
                $"quic-churn stack={stack} in-flight={inFlight} rounds={rounds} repeat={repeat} attempts={attempts.Length} failed={failed} " +
                $"wall-ms={block.WallMicroseconds / 1000.0:F1} conn-per-s={(attempts.Length - failed) / seconds:F0} " +
                $"setup-p50-us={ChurnResults.Percentile(attempts.Select(Math.Abs), 50):F0} setup-p99-us={ChurnResults.Percentile(attempts.Select(Math.Abs), 99):F0}");
        }

        Console.WriteLine($"quic-churn server-handshake-failures={rig.ServerHandshakeFailures} server-handler-failures={rig.ServerHandlerFailures} first-client-failure={rig.FirstClientFailure ?? "none"}");
    }
}
