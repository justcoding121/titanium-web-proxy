using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Titanium.Xds.Tests;

/// <summary>Wait helpers that name the phase and how long it ran when a test times out.</summary>
internal static class AdsPhase
{
    public static async Task Wait(Task task, TimeSpan budget, string phase)
    {
        var started = DateTime.UtcNow;
        try
        {
            await task.WaitAsync(budget).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            var elapsed = DateTime.UtcNow - started;
            throw new AssertFailedException(
                $"{phase} exceeded {budget.TotalSeconds:0.#}s (ran {elapsed.TotalSeconds:0.0}s).",
                ex);
        }
    }

    public static async Task<bool> WaitUntil(Func<bool> condition, TimeSpan budget)
    {
        var started = DateTime.UtcNow;
        while (!condition())
        {
            if (DateTime.UtcNow - started >= budget)
            {
                return false;
            }

            await Task.Delay(10).ConfigureAwait(false);
        }

        return true;
    }

    public static async Task WithStateOnTimeout(Func<Task> body, TimeSpan budget, Func<string> describe)
    {
        var started = DateTime.UtcNow;
        using var timer = new CancellationTokenSource();
        var running = body();
        var delay = Task.Delay(budget, timer.Token);
        if (await Task.WhenAny(running, delay).ConfigureAwait(false) != running)
        {
            var elapsed = DateTime.UtcNow - started;
            throw new AssertFailedException(
                $"Test did not finish within {budget.TotalSeconds:0.#}s (ran {elapsed.TotalSeconds:0.0}s); {describe()}");
        }

        timer.Cancel();
        await running.ConfigureAwait(false);
    }
}
