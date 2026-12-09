using System.Threading.Channels;
using Titanium.Cli.Config;

namespace Titanium.Cli;

/// <summary>
/// Non-blocking console UX for the CLI. Call sites only enqueue; a single background task owns
/// <see cref="Console"/> I/O so callers never block on the console lock. Await
/// <see cref="FlushAsync"/> before process exit so queued lines appear.
/// </summary>
internal static class AsyncConsole
{
    private sealed class Entry
    {
        public bool IsError;
        public bool NewLine = true;
        public string Text = "";
        public TaskCompletionSource? FlushCompletion;
    }

    private static readonly Channel<Entry> Channel = System.Threading.Channels.Channel.CreateUnbounded<Entry>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private static int started;

    private static void EnsureStarted()
    {
        if (Interlocked.Exchange(ref started, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            await foreach (var entry in Channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    await WriteEntryAsync(entry).ConfigureAwait(false);
                }
                catch
                {
                    entry.FlushCompletion?.TrySetResult();
                }
            }
        });
    }

    private static async Task WriteEntryAsync(Entry entry)
    {
        if (entry.FlushCompletion is { } flush)
        {
            flush.TrySetResult();
            return;
        }

        var writer = entry.IsError ? Console.Error : Console.Out;
        if (entry.NewLine)
            await writer.WriteLineAsync(entry.Text).ConfigureAwait(false);
        else
            await writer.WriteAsync(entry.Text).ConfigureAwait(false);
    }

    public static void WriteLine(string message)
    {
        EnsureStarted();
        Channel.Writer.TryWrite(new Entry { Text = SecretRedactor.Redact(message) });
    }

    public static void Write(string message)
    {
        EnsureStarted();
        Channel.Writer.TryWrite(new Entry { Text = SecretRedactor.Redact(message), NewLine = false });
    }

    public static void WriteError(string message)
    {
        EnsureStarted();
        Channel.Writer.TryWrite(new Entry { IsError = true, Text = SecretRedactor.Redact(message) });
    }

    public static void WriteErrorRaw(string message)
    {
        EnsureStarted();
        Channel.Writer.TryWrite(new Entry { IsError = true, NewLine = false, Text = SecretRedactor.Redact(message) });
    }

    /// <summary>Wait until every entry enqueued so far has been written.</summary>
    public static Task FlushAsync()
    {
        if (Volatile.Read(ref started) == 0) return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Channel.Writer.TryWrite(new Entry { FlushCompletion = tcs });
        return tcs.Task;
    }

    /// <summary>
    ///     Block until queued lines are on the console. Interactive prompts write straight to
    ///     <see cref="Console.Out"/>, so they call this first and the notice cannot land after the question.
    /// </summary>
    public static void Flush() => FlushAsync().GetAwaiter().GetResult();
}
