using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Titanium.Web.Proxy.Diagnostics;

internal static class SpikeAlpnDiag
{
    private static readonly string? LogPath = Environment.GetEnvironmentVariable("TWP_ALPN_SPIKE_LOG");
    private static readonly string? RunId = Environment.GetEnvironmentVariable("TWP_ALPN_SPIKE_RUN");
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly object Gate = new();
    private static readonly Dictionary<string, int> Pending = new(StringComparer.Ordinal);
    private static readonly List<string> Recent = new();
    private const int MaxRecent = 500;

    internal static bool Enabled => !string.IsNullOrWhiteSpace(LogPath);

    internal static void Event(string message)
    {
        if (!Enabled) return;
        lock (Gate) AppendLocked("EVENT", message);
    }

    internal static void Begin(string phase)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            Pending.TryGetValue(phase, out var count);
            Pending[phase] = count + 1;
            AppendLocked("BEGIN", phase);
        }
    }

    internal static void End(string phase, string? detail = null)
    {
        if (!Enabled) return;
        lock (Gate)
        {
            if (Pending.TryGetValue(phase, out var count))
            {
                if (count <= 1) Pending.Remove(phase);
                else Pending[phase] = count - 1;
            }
            AppendLocked("END", detail == null ? phase : phase + " " + detail);
        }
    }

    internal static void DumpPending(string label)
    {
        if (!Enabled) return;
        string snapshot;
        lock (Gate)
        {
            var sb = new StringBuilder();
            sb.Append("=== SNAPSHOT ").Append(label).Append(" pending=[");
            foreach (var pair in Pending)
                sb.Append(pair.Key).Append('x').Append(pair.Value).Append(';');
            sb.Append("] ===\n");
            foreach (var line in Recent) sb.Append(line).Append('\n');
            snapshot = sb.ToString();
            Recent.Clear();
        }
        try { File.AppendAllText(LogPath!, snapshot); } catch { }
        Console.WriteLine("[SpikeAlpnDiag] " + snapshot);
    }

    private static void AppendLocked(string kind, string message)
    {
        var prefix = RunId is null ? string.Empty : RunId + " ";
        var line = $"{prefix}{Clock.Elapsed.TotalMilliseconds,9:0.0}ms T{Environment.CurrentManagedThreadId:00} {kind} {message}";
        Recent.Add(line);
        if (Recent.Count > MaxRecent) Recent.RemoveAt(0);
        try { File.AppendAllText(LogPath!, line + "\n"); } catch { }
        Console.WriteLine(line);
    }
}
