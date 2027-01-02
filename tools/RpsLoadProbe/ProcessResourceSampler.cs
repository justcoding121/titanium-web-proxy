using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Titanium.Web.Proxy.RpsLoadProbe;

/// <summary>
/// Polls RSS and CPU% for a child PID during a measure window.
/// Columns stay named <c>proxy_*</c> even when the sampled PID is the origin (origin-direct arms).
/// Includes the full descendant process tree (serve-proxy → nginx master → workers).
/// </summary>
/// <remarks>
/// <para>
/// <b>Accuracy contract.</b> These numbers feed published CPU and memory tables, so the units are
/// stated here and must not be reinterpreted downstream.
/// </para>
/// <list type="bullet">
/// <item>
/// <see cref="PeakRssBytes"/> is the <b>sum of per-process memory across the sampled process tree</b>.
/// Linux sums PSS from <c>smaps_rollup</c> (VmRSS from <c>status</c> when rollup is unavailable).
/// macOS and Windows sum Working Set. It is a comparable figure across arms, not a delta over an
/// idle baseline — subtract a recorded idle sample if that is what is wanted.
/// </item>
/// <item>
/// <see cref="CpuAvgPercent"/> is <b>normalised to the whole machine</b>: 100 means every logical CPU is
/// busy. It is the time-weighted mean of per-interval busy fractions over the measure window, so a
/// 2 s arm and a 60 s arm are comparable. Divide by 100 and multiply by the logical CPU count to get
/// busy cores.
/// </item>
/// <item>
/// <b>The load generator and the origin are not included,</b> because only the proxy subtree is walked.
/// On a loopback benchmark at c=32 those two processes can consume as much CPU as the proxy itself
/// (measured at 4.8 of 12 cores on a local x64 Linux test host), so this figure must never be presented as "machine
/// utilisation", and an arm's headroom cannot be inferred from it alone.
/// </item>
/// </list>
/// </remarks>
internal sealed record ProcessResourceSample(long PeakRssBytes, double? AvgCpuPercent);

/// <summary>
/// Counters for one process tree at a single instant: summed resident bytes and cumulative CPU time.
/// </summary>
/// <remarks>
/// Two of these bracket a measure window so the CPU figure is a delta over that window alone. That is
/// what the handshake arms need: they are p99-tight, and polling them on a cadence steals CPU from the
/// very handshakes being timed.
/// </remarks>
internal sealed record ProcessTreeCounters(long RssBytes, TimeSpan CpuTime);

internal static class ProcessResourceSampler
{
    private const int MaxPollSamples = 4096;

    /// <summary>
    /// Poll cadence. 200 ms gives 5 samples/s, which is enough for a 10 s window while staying cheap:
    /// on Linux the tree walk itself measured 12–14 ms per pass over ~487 processes, so a faster
    /// cadence would spend a meaningful share of a core on measurement.
    /// </summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>Re-walk the descendant tree at most this often; cached PIDs are reused in between.</summary>
    private static readonly TimeSpan TreeRefreshInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Sample <paramref name="pid"/> and its descendants for approximately <paramref name="duration"/>.
    /// Returns null if the process cannot be opened or no samples succeed.
    /// </summary>
    public static async Task<ProcessResourceSample?> SampleDuringAsync(int pid, TimeSpan duration,
        CancellationToken cancellationToken, bool includeDescendants = true)
    {
        if (pid <= 0 || duration <= TimeSpan.Zero)
            return null;

        try
        {
            var source = TryCreateSource(pid, includeDescendants);
            if (source == null)
                return null;

            return await SampleTreeAsync(duration, source, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Sampling is best-effort; CSV columns stay empty.
        }

        return null;
    }

    /// <summary>
    /// One instantaneous read of <paramref name="pid"/> plus its descendants: summed resident bytes and
    /// cumulative CPU time. Null when the platform is unknown or the process cannot be read.
    /// </summary>
    /// <remarks>
    /// This is the poll-free path. Two captures bracket a measure window (four counter reads in total),
    /// so a short, latency-tight arm pays no sampling overhead at all — see
    /// <see cref="FromWindow"/> for the resulting figures.
    /// </remarks>
    public static ProcessTreeCounters? Capture(int pid, bool includeDescendants = true)
    {
        if (pid <= 0)
            return null;

        try
        {
            var source = TryCreateSource(pid, includeDescendants);
            return source == null ? null : CaptureTree(source);
        }
        catch
        {
            // Sampling is best-effort; CSV columns stay empty.
        }

        return null;
    }

    /// <summary>Whether the tree unique set size (Linux full <c>smaps</c>) is available on this OS.</summary>
    public static bool TreeUniqueRssSupported => RuntimeInformation.IsOSPlatform(OSPlatform.Linux);

    /// <summary>
    /// One instantaneous tree unique set size (USS + shared-once) for <paramref name="pid"/> and its
    /// descendants, computed from full <c>/proc/&lt;pid&gt;/smaps</c>. Null off Linux or when no
    /// process in the tree could be read.
    /// </summary>
    public static long? CaptureTreeUniqueRss(int pid, bool includeDescendants = true)
    {
        if (!TreeUniqueRssSupported || pid <= 0)
            return null;

        try
        {
            var source = TryCreateSource(pid, includeDescendants);
            if (source == null)
                return null;
            source.RefreshTree();
            return CaptureTreeUniqueRss(source);
        }
        catch
        {
            // Sampling is best-effort; CSV columns stay blank.
        }

        return null;
    }

    /// <summary>
    /// Peak tree unique set size over a measure window. Full <c>smaps</c> is slow, so it is sampled a
    /// few times per window (at most about five times, at least two seconds apart) rather than on the
    /// 200 ms RSS poll cadence. Returns null off Linux or when no sample succeeded.
    /// </summary>
    public static async Task<long?> SampleTreeUniqueRssPeakDuringAsync(int pid, TimeSpan duration,
        CancellationToken cancellationToken, bool includeDescendants = true)
    {
        if (!TreeUniqueRssSupported || pid <= 0 || duration <= TimeSpan.Zero)
            return null;

        var interval = TimeSpan.FromSeconds(Math.Max(2.0, duration.TotalSeconds / 5.0));
        var firstDelay = interval < duration ? interval : TimeSpan.FromTicks(duration.Ticks / 2);
        var clock = Stopwatch.StartNew();
        var next = firstDelay;
        long? peak = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var wait = next - clock.Elapsed;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);

            var value = CaptureTreeUniqueRss(pid, includeDescendants);
            if (value is > 0 && (peak is null || value.Value > peak.Value))
                peak = value;

            if (clock.Elapsed >= duration)
                break;
            next += interval;
            if (next > duration)
                next = duration;
        }

        return peak;
    }

    /// <summary>PIDs in the tree rooted at <paramref name="pid"/>, from the platform's child map.</summary>
    public static IReadOnlyList<int> GetTreePids(int pid, bool includeDescendants = true)
    {
        if (pid <= 0)
            return [];
        try
        {
            var source = TryCreateSource(pid, includeDescendants);
            if (source == null)
                return [];
            source.RefreshTree();
            return source.Descendants();
        }
        catch
        {
            return [];
        }
    }

    private static long? CaptureTreeUniqueRss(ITreeSource source)
    {
        var pids = source.Descendants();
        if (pids.Count == 0)
            return null;

        var texts = new List<string>(pids.Count);
        foreach (var pid in pids)
        {
            try
            {
                texts.Add(File.ReadAllText($"/proc/{pid}/smaps"));
            }
            catch
            {
                // process exited between the tree walk and the read
            }
        }

        return texts.Count == 0 ? null : LinuxTreeUniqueRss.Compute(texts);
    }

    /// <summary>
    /// Turn two <see cref="Capture"/> readings into the same sample shape the polling path produces, with
    /// the CPU figure computed over exactly the window they bracket and the RSS figure taken from the
    /// end reading.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The end reading is the right RSS for a short arm: peak and end are the same thing over a window
    /// that never returns to idle, and taking the end avoids a third read inside the window.
    /// </para>
    /// <para>
    /// A non-positive CPU delta means the process was not scheduled (or the counter went backwards across
    /// a PID reuse), so the percentage stays null rather than being published as a fabricated 0%.
    /// </para>
    /// </remarks>
    public static ProcessResourceSample? FromWindow(ProcessTreeCounters before, ProcessTreeCounters after,
        TimeSpan window)
    {
        if (window <= TimeSpan.Zero)
            return null;

        var cpuDelta = after.CpuTime - before.CpuTime;
        double? avgCpu = null;
        var processors = Math.Max(1, Environment.ProcessorCount);
        if (cpuDelta > TimeSpan.Zero)
        {
            var busyFraction = cpuDelta.TotalSeconds / window.TotalSeconds;
            // Same guard the polling path uses: a tick boundary or PID reuse cannot produce a fraction
            // above one busy core per logical CPU.
            if (busyFraction >= 0 && busyFraction <= processors && !double.IsNaN(busyFraction))
                avgCpu = busyFraction / processors * 100.0;
        }

        if (after.RssBytes <= 0 && avgCpu is null)
            return null;

        return new ProcessResourceSample(Math.Max(0, after.RssBytes), avgCpu);
    }

    private static ITreeSource? TryCreateSource(int pid, bool includeDescendants = true)
    {
        if (pid <= 0)
            return null;

        ITreeSource? source;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            source = new WindowsTreeSource(pid);
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            source = new LinuxTreeSource(pid);
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            source = new MacTreeSource(pid);
        else
            source = null;

        return source == null || includeDescendants ? source : new SingleProcessSource(source);
    }

    /// <summary>
    /// Wraps a platform tree source so only the root process is sampled. Used for the
    /// origin-direct client-handler arms, where the metric belongs to the load generator
    /// process and must not include the origin child it spawned.
    /// </summary>
    private sealed class SingleProcessSource : ITreeSource
    {
        private readonly ITreeSource inner;

        public SingleProcessSource(ITreeSource inner)
        {
            this.inner = inner;
            RootPid = inner.RootPid;
        }

        public int RootPid { get; }

        public void RefreshTree() => inner.RefreshTree();

        public IReadOnlyList<int> Descendants()
        {
            // Platform sources populate their process handles while walking the tree.
            _ = inner.Descendants();
            return [RootPid];
        }

        public long? TryReadRssBytes(int pid) => inner.TryReadRssBytes(pid);

        public TimeSpan? TryReadCpuTime(int pid) => inner.TryReadCpuTime(pid);
    }

    /// <summary>Single pass over the tree: summed RSS and summed cumulative CPU time.</summary>
    private static ProcessTreeCounters? CaptureTree(ITreeSource source)
    {
        source.RefreshTree();
        var pids = source.Descendants();
        if (pids.Count == 0)
            return null;

        long rssSum = 0;
        var cpuSum = TimeSpan.Zero;
        var read = 0;
        foreach (var pid in pids)
        {
            var rss = source.TryReadRssBytes(pid);
            var cpu = source.TryReadCpuTime(pid);
            if (rss is null && cpu is null)
                continue;

            read++;
            if (rss is > 0)
                rssSum += rss.Value;
            if (cpu is { } cpuTime)
                cpuSum += cpuTime;
        }

        return read == 0 ? null : new ProcessTreeCounters(rssSum, cpuSum);
    }

    /// <summary>
    /// One platform's process-tree source. Every platform samples through this, so the timing,
    /// tree-refresh and CPU arithmetic are identical everywhere and cannot drift apart.
    /// </summary>
    private interface ITreeSource
    {
        /// <summary>The root of the tree being sampled.</summary>
        int RootPid { get; }

        /// <summary>Refresh the cached child map. Cheap to call when
        /// <see cref="TreeRefreshInterval"/> has not elapsed.</summary>
        void RefreshTree();

        /// <summary>Descendants of <see cref="RootPid"/>, from the cached child map.</summary>
        IReadOnlyList<int> Descendants();

        /// <summary>Resident set bytes for one PID, or null if unavailable.</summary>
        long? TryReadRssBytes(int pid);

        /// <summary>Cumulative CPU time for one PID, or null if unavailable.</summary>
        TimeSpan? TryReadCpuTime(int pid);
    }

    /// <summary>
    /// Keep a cached <see cref="Process"/> only while it is still the same live process. An exited
    /// handle must be dropped: the kernel can reuse the PID, and <see cref="Process.GetProcessById"/>
    /// would otherwise be skipped for the new occupant.
    /// </summary>
    private static bool TryReuseLiveHandle(Dictionary<int, Process> handles, int pid)
    {
        if (!handles.TryGetValue(pid, out var existing))
            return false;

        var exited = true;
        try
        {
            exited = existing.HasExited;
        }
        catch (InvalidOperationException)
        {
            // handle is no longer bound to a process
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // process disappeared between refresh and the query
        }

        if (!exited)
            return true;

        handles.Remove(pid);
        try
        {
            existing.Dispose();
        }
        catch (InvalidOperationException)
        {
            // already released
        }

        return false;
    }

    /// <summary>
    /// Platform-neutral sampling loop.
    /// </summary>
    /// <remarks>
    /// The CPU figure is the mean of per-interval busy fractions whose intervals are weighted by their
    /// real wall duration, which is what makes it time-weighted rather than a plain average of samples.
    /// A plain average over-samples whichever cadence the platform happened to hit and would silently
    /// differ between operating systems.
    /// </remarks>
    private static async Task<ProcessResourceSample?> SampleTreeAsync(TimeSpan duration,
        ITreeSource source, CancellationToken cancellationToken)
    {
        source.RefreshTree();

        long peakRss = 0;
        var cpuSamples = new List<double>(capacity: 64);
        var prevCpuByPid = new Dictionary<int, TimeSpan>();
        var sampleWeights = new List<double>(capacity: 64);
        double cpuWeightedSeconds = 0;
        long? prevWall = null;
        var nextTreeRefresh = Stopwatch.GetTimestamp() +
                              (long)(TreeRefreshInterval.TotalSeconds * Stopwatch.Frequency);
        var deadline = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        var processors = Math.Max(1, Environment.ProcessorCount);

        while (Stopwatch.GetTimestamp() < deadline && cpuSamples.Count < MaxPollSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var now = Stopwatch.GetTimestamp();
            if (now >= nextTreeRefresh)
            {
                source.RefreshTree();
                nextTreeRefresh = now + (long)(TreeRefreshInterval.TotalSeconds * Stopwatch.Frequency);
            }

            var pids = source.Descendants();
            if (pids.Count == 0)
                break;

            long rssSum = 0;
            double cpuDeltaSec = 0;
            var alive = new List<int>(pids.Count);
            var cpuNowByPid = new Dictionary<int, TimeSpan>(pids.Count);

            foreach (var pid in pids)
            {
                var rss = source.TryReadRssBytes(pid);
                var cpu = source.TryReadCpuTime(pid);
                if (rss is null && cpu is null)
                    continue;

                alive.Add(pid);
                if (rss is > 0)
                    rssSum += rss.Value;

                if (cpu is { } cpuNow)
                {
                    cpuNowByPid[pid] = cpuNow;
                    if (prevCpuByPid.TryGetValue(pid, out var prevCpu) && cpuNow >= prevCpu)
                        cpuDeltaSec += (cpuNow - prevCpu).TotalSeconds;
                }
            }

            if (alive.Count == 0)
                break;

            if (rssSum > peakRss)
                peakRss = rssSum;

            if (prevWall is { } wall && cpuNowByPid.Count > 0)
            {
                var wallSec = (now - wall) / (double)Stopwatch.Frequency;
                if (wallSec > 0)
                {
                    var busyFraction = cpuDeltaSec / wallSec;
                    // Guard against a tick boundary or a PID reuse producing a nonsensical fraction.
                    if (busyFraction >= 0 && busyFraction <= processors && !double.IsNaN(busyFraction))
                    {
                        cpuSamples.Add(busyFraction / processors * 100.0);
                        sampleWeights.Add(wallSec);
                        cpuWeightedSeconds += busyFraction * wallSec;
                    }
                }
            }

            prevCpuByPid.Clear();
            foreach (var (pid, cpuNow) in cpuNowByPid)
                prevCpuByPid[pid] = cpuNow;

            prevWall = now;

            var remainingTicks = deadline - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
                break;
            var delay = TimeSpan.FromSeconds(Math.Min(PollInterval.TotalSeconds,
                remainingTicks / (double)Stopwatch.Frequency));
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }

        if (peakRss <= 0 && cpuSamples.Count == 0)
            return null;

        // No CPU intervals (process exited before a second sample, or every counter read failed).
        // Leave the percentage null so the CSV stays blank instead of publishing a misleading 0%.
        double? avgCpu = null;
        if (cpuSamples.Count > 0)
        {
            var totalWeight = 0.0;
            foreach (var w in sampleWeights)
                totalWeight += w;

            // Time-weighted mean. Falls back to the plain mean only if every interval was degenerate,
            // which cannot normally happen because the loop waits at least one poll interval.
            avgCpu = totalWeight > 0
                ? cpuWeightedSeconds / totalWeight / Math.Max(1, Environment.ProcessorCount) * 100.0
                : cpuSamples.Average();
        }

        return new ProcessResourceSample(peakRss, avgCpu);
    }

    private abstract class ProcFsTreeSource : ITreeSource
    {
        private Dictionary<int, List<int>>? childrenByParent;

        protected ProcFsTreeSource(int rootPid) => RootPid = rootPid;

        public int RootPid { get; }

        public void RefreshTree() => childrenByParent = BuildChildMap();

        public IReadOnlyList<int> Descendants()
        {
            childrenByParent ??= BuildChildMap();

            var result = new List<int>();
            var seen = new HashSet<int> { RootPid };
            var queue = new Queue<int>();
            queue.Enqueue(RootPid);

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                result.Add(current);
                if (!childrenByParent.TryGetValue(current, out var kids))
                    continue;
                foreach (var kid in kids)
                {
                    if (seen.Add(kid))
                        queue.Enqueue(kid);
                }
            }

            return result;
        }

        public abstract long? TryReadRssBytes(int pid);

        public abstract TimeSpan? TryReadCpuTime(int pid);

        /// <summary>One pass over <c>/proc</c> building parent → children.</summary>
        protected abstract Dictionary<int, List<int>> BuildChildMap();

        /// <summary>
        /// Shared <c>/proc</c> walk. Each platform's <c>stat</c> layout differs, so the parent-PID parse is
        /// supplied by the caller; the enumeration is here so it happens once per refresh.
        /// </summary>
        protected static Dictionary<int, List<int>> BuildProcFsChildMap(Func<int, int?> readPpid)
        {
            var map = new Dictionary<int, List<int>>();
            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories("/proc");
            }
            catch
            {
                return map;
            }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                if (!int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
                    continue;

                var ppid = readPpid(pid);
                if (ppid is null or <= 0 || ppid == pid)
                    continue;

                if (!map.TryGetValue(ppid.Value, out var list))
                {
                    list = [];
                    map[ppid.Value] = list;
                }

                list.Add(pid);
            }

            return map;
        }
    }

    /// <summary>Linux: <c>smaps_rollup</c> PSS (falls back to <c>status</c> VmRSS),
    /// <c>/proc/&lt;pid&gt;/stat</c> utime+stime.</summary>
    private sealed class LinuxTreeSource : ProcFsTreeSource
    {
        private readonly long clockTicksPerSecond = GetClockTicksPerSecond();

        public LinuxTreeSource(int rootPid) : base(rootPid)
        {
        }

        protected override Dictionary<int, List<int>> BuildChildMap() =>
            BuildProcFsChildMap(pid => TryReadLinuxPpid($"/proc/{pid}/stat"));

        /// <summary>
        /// Prefers PSS from <c>smaps_rollup</c>, because summing <c>VmRSS</c> across a process tree
        /// counts every shared page once per process. That is not a rounding difference: measured on
        /// nginx's own 12-worker tree, sum(VmRSS) was 39,848 kB against a true 8,388 kB, a
        /// <b>4.75x overcount</b>, and it grows with worker count — so it silently penalises exactly
        /// the multi-process peers this harness compares against.
        /// <c>smaps_rollup</c> is one read per process and reports Pss for the whole mapping set.
        /// Falls back to VmRSS where it is unavailable (older kernels, restricted /proc).
        /// </summary>
        public override long? TryReadRssBytes(int pid)
        {
            var pss = TryReadLinuxPssBytes($"/proc/{pid}/smaps_rollup");
            return pss ?? TryReadLinuxRssBytes($"/proc/{pid}/status");
        }

        public override TimeSpan? TryReadCpuTime(int pid)
        {
            var ticks = TryReadLinuxCpuTicks($"/proc/{pid}/stat");
            return ticks is null || clockTicksPerSecond <= 0
                ? null
                : TimeSpan.FromSeconds(ticks.Value / (double)clockTicksPerSecond);
        }
    }

    /// <summary>Darwin: <see cref="Process.WorkingSet64"/> and <see cref="Process.TotalProcessorTime"/>.</summary>
    private sealed class MacTreeSource : ITreeSource
    {
        private readonly Dictionary<int, Process> handles = [];
        private Dictionary<int, List<int>> childrenByParent = [];

        public MacTreeSource(int rootPid) => RootPid = rootPid;

        public int RootPid { get; }

        public void RefreshTree() => childrenByParent = BuildUnixChildMap();

        public IReadOnlyList<int> Descendants()
        {
            var result = new List<int>();
            var seen = new HashSet<int> { RootPid };
            var queue = new Queue<int>();
            queue.Enqueue(RootPid);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                result.Add(current);
                if (!childrenByParent.TryGetValue(current, out var kids))
                    continue;
                foreach (var kid in kids)
                {
                    if (seen.Add(kid))
                        queue.Enqueue(kid);
                }
            }

            foreach (var pid in result)
            {
                if (TryReuseLiveHandle(handles, pid))
                    continue;
                try
                {
                    handles[pid] = Process.GetProcessById(pid);
                }
                catch (ArgumentException)
                {
                    // exited between the walk and the lookup
                }
            }

            return result;
        }

        public long? TryReadRssBytes(int pid) => TryReadCounter(pid, static p => p.WorkingSet64);

        public TimeSpan? TryReadCpuTime(int pid) => TryReadCounter(pid, static p => p.TotalProcessorTime);

        private TimeSpan? TryReadCounter(int pid, Func<Process, TimeSpan> read)
        {
            if (!handles.TryGetValue(pid, out var process))
                return null;
            try
            {
                process.Refresh();
                return process.HasExited ? null : read(process);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        private long? TryReadCounter(int pid, Func<Process, long> read)
        {
            if (!handles.TryGetValue(pid, out var process))
                return null;
            try
            {
                process.Refresh();
                return process.HasExited ? null : read(process);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// One <c>ps</c> call for the whole parent map. The previous implementation forked
        /// <c>pgrep -P</c> once per process, which both cost seconds and inflated the p99 of the arm
        /// under measurement (the reason the refresh interval was throttled in the first place).
        /// </summary>
        private static Dictionary<int, List<int>> BuildUnixChildMap()
        {
            var map = new Dictionary<int, List<int>>();
            try
            {
                using var p = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "/bin/ps",
                        ArgumentList = { "-A", "-o", "pid=,ppid=" },
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    },
                };
                p.Start();
                // Start both reads before WaitForExit. Reading only stdout, or reading after the
                // wait, deadlocks once the stderr pipe fills.
                var stdoutTask = p.StandardOutput.ReadToEndAsync();
                var stderrTask = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(2000))
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                    }
                    catch (InvalidOperationException)
                    {
                        // exited between the timeout and the kill
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // already gone
                    }

                    p.WaitForExit(1000);
                }

                if (!stdoutTask.Wait(TimeSpan.FromSeconds(2)))
                    return map;
                var stdout = stdoutTask.Result;
                stderrTask.Wait(TimeSpan.FromSeconds(1));

                foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2)
                        continue;
                    if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) ||
                        !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppid))
                        continue;
                    if (pid <= 0 || ppid <= 0 || pid == ppid)
                        continue;

                    if (!map.TryGetValue(ppid, out var list))
                    {
                        list = [];
                        map[ppid] = list;
                    }

                    list.Add(pid);
                }
            }
            catch
            {
                // best-effort
            }

            return map;
        }
    }

    /// <summary>Windows: Toolhelp32 snapshot for the tree, <see cref="Process"/> for the counters.</summary>
    private sealed class WindowsTreeSource : ITreeSource
    {
        private readonly Dictionary<int, Process> handles = [];
        private Dictionary<int, List<int>> childrenByParent = [];

        public WindowsTreeSource(int rootPid) => RootPid = rootPid;

        public int RootPid { get; }

        public void RefreshTree() => childrenByParent = BuildWindowsChildMap();

        public IReadOnlyList<int> Descendants()
        {
            var result = new List<int>();
            var seen = new HashSet<int> { RootPid };
            var queue = new Queue<int>();
            queue.Enqueue(RootPid);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                result.Add(current);
                if (!childrenByParent.TryGetValue(current, out var kids))
                    continue;
                foreach (var kid in kids)
                {
                    if (seen.Add(kid))
                        queue.Enqueue(kid);
                }
            }

            foreach (var pid in result)
            {
                if (TryReuseLiveHandle(handles, pid))
                    continue;
                try
                {
                    handles[pid] = Process.GetProcessById(pid);
                }
                catch (ArgumentException)
                {
                    // exited
                }
            }

            return result;
        }

        public long? TryReadRssBytes(int pid) => TryReadCounter(pid, static p => p.WorkingSet64);

        public TimeSpan? TryReadCpuTime(int pid) => TryReadCounter(pid, static p => p.TotalProcessorTime);

        private TimeSpan? TryReadCounter(int pid, Func<Process, TimeSpan> read)
        {
            if (!handles.TryGetValue(pid, out var process))
                return null;
            try
            {
                process.Refresh();
                return process.HasExited ? null : read(process);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        private long? TryReadCounter(int pid, Func<Process, long> read)
        {
            if (!handles.TryGetValue(pid, out var process))
                return null;
            try
            {
                process.Refresh();
                return process.HasExited ? null : read(process);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        private static Dictionary<int, List<int>> BuildWindowsChildMap()
        {
            var childrenByParent = new Dictionary<int, List<int>>();
            var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == INVALID_HANDLE_VALUE)
                return childrenByParent;

            try
            {
                var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
                if (!Process32First(snapshot, ref entry))
                    return childrenByParent;

                do
                {
                    var pid = (int)entry.th32ProcessID;
                    var ppid = (int)entry.th32ParentProcessID;
                    if (pid <= 0 || pid == ppid)
                        continue;

                    if (!childrenByParent.TryGetValue(ppid, out var list))
                    {
                        list = [];
                        childrenByParent[ppid] = list;
                    }

                    list.Add(pid);
                } while (Process32Next(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }

            return childrenByParent;
        }
    }

    private static int? TryReadLinuxPpid(string statPath)
    {
        try
        {
            var line = File.ReadAllText(statPath);
            var closeParen = line.LastIndexOf(')');
            if (closeParen < 0 || closeParen + 2 >= line.Length)
                return null;
            var afterComm = line[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // After ") ": field 3=state (index 0), field 4=ppid (index 1)
            if (afterComm.Length < 2)
                return null;
            if (int.TryParse(afterComm[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ppid))
                return ppid;
        }
        catch
        {
            // ignore
        }

        return null;
    }

    /// <summary>
    /// Reads <c>Pss:</c> in kB from <c>/proc/&lt;pid&gt;/smaps_rollup</c>. Shared pages are apportioned
    /// across the sharers, so summing Pss over a tree does not double-count them.
    /// </summary>
    private static long? TryReadLinuxPssBytes(string rollupPath)
    {
        try
        {
            foreach (var line in File.ReadLines(rollupPath))
            {
                if (!line.StartsWith("Pss:", StringComparison.Ordinal))
                    continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var kb))
                    return kb * 1024;
                return null;
            }
        }
        catch
        {
            // smaps_rollup absent (kernel < 4.14) or /proc restricted
        }

        return null;
    }

    private static long? TryReadLinuxRssBytes(string statusPath)
    {
        try
        {
            foreach (var line in File.ReadLines(statusPath))
            {
                if (!line.StartsWith("VmRSS:", StringComparison.Ordinal))
                    continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture,
                        out var kb))
                    return kb * 1024;
            }
        }
        catch
        {
            // process may have exited
        }

        return null;
    }

    /// <summary>
    /// Reads utime+stime (fields 14+15, 1-based after comm) from <c>/proc/&lt;pid&gt;/stat</c>.
    /// </summary>
    private static long? TryReadLinuxCpuTicks(string statPath)
    {
        try
        {
            var line = File.ReadAllText(statPath);
            var closeParen = line.LastIndexOf(')');
            if (closeParen < 0 || closeParen + 2 >= line.Length)
                return null;

            var afterComm = line[(closeParen + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // After ") ": field 3 is state; fields 14/15 are indices 11/12 in this slice (1-based 14 = index 11).
            if (afterComm.Length < 13)
                return null;
            if (!long.TryParse(afterComm[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out var utime))
                return null;
            if (!long.TryParse(afterComm[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out var stime))
                return null;
            return utime + stime;
        }
        catch
        {
            return null;
        }
    }

    private static long GetClockTicksPerSecond()
    {
        try
        {
            var hz = sysconf(_SC_CLK_TCK);
            if (hz > 0)
                return hz;
        }
        catch
        {
            // fall through
        }

        return 100;
    }

    // ReSharper disable once InconsistentNaming
    private const int _SC_CLK_TCK = 2;

    [DllImport("libc", SetLastError = true)]
    private static extern long sysconf(int name);

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
