using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

public sealed partial class ManagedQuicListener
{
    // Datagrams one turn may take. A bounded turn is the fairness limit: a heavy connection cannot
    // keep the loop, and leftover datagrams stay in the socket for the next turn.
    internal const int OneThreadDatagramsPerTurn = 32;

    // After a flush opens stream room, waiting writers run and the dirty sessions flush again.
    internal const int OneThreadFlushAgainLimit = 4;

    // Action posts waiting for one loop. No-wait flushes do not use this queue: they coalesce on the session.
    // A writer that finds this queue full waits off the loop without spinning; the loop never waits.
    internal const int OneThreadPostCapacity = 1024;

    private OneThreadLoop[]? _oneThreadLoops;

    // Read once when the loops start. The loop checks it every 32 turns, and an env lookup per check costs a lock in the runtime.
    private string? _loopCountsPath;

    /// <summary>Test hook. True when this listener is running the one-thread loops.</summary>
    internal bool OneThreadActiveForTest => _oneThreadLoops is not null;

    /// <summary>Test hook. How many one-thread loops this listener started, or 0.</summary>
    internal int OneThreadLoopCountForTest => _oneThreadLoops?.Length ?? 0;

    /// <summary>Test hook. The loop that owns <paramref name="connection"/>, or null.</summary>
    internal static OneThreadLoop? LoopForTest(ManagedQuicConnection connection) =>
        connection.SessionForTest.OneThreadLoop as OneThreadLoop;

    /// <summary>Test hook. The loops this listener started, or an empty array.</summary>
    internal OneThreadLoop[] LoopsForTest => _oneThreadLoops ?? [];

    /// <summary>Test hook. The tracked entry for a live connection, or null.</summary>
    internal object? TrackedForTest(ManagedQuicConnection connection)
    {
        foreach (KeyValuePair<string, Tracked> entry in _connections)
        {
            if (ReferenceEquals(entry.Value.Connection, connection))
            {
                return entry.Value;
            }
        }

        return null;
    }

    /// <summary>Test hook. Publishes a deadline from the caller thread and wakes the owning loop.</summary>
    internal void ArmOwnedDeadlineForTest(ManagedQuicConnection connection, long utcTicks)
    {
        connection.SessionForTest.SetNextTimeoutTicksForTest(utcTicks);
        foreach (KeyValuePair<string, Tracked> entry in _connections)
        {
            if (ReferenceEquals(entry.Value.Connection, connection))
            {
                NoteNextTimeout(entry.Value, utcTicks);
                return;
            }
        }
    }

    /// <summary>Test hook. The next FinishOnLoop throws so exception isolation can be observed.</summary>
    internal static bool ThrowOnNextFinishForTest { get; set; }

    /// <summary>Test hook. The next pending-send flush throws so the walk cannot skip the following connection.</summary>
    internal static bool ThrowOnNextPendingFlushForTest { get; set; }

    /// <summary>Test hook. The next epoll wait returns this errno instead of calling the kernel. Zero means off.</summary>
    private static int _failNextEpollWaitErrnoForTest;

    internal static int FailNextEpollWaitErrnoForTest
    {
        get => Volatile.Read(ref _failNextEpollWaitErrnoForTest);
        set => Volatile.Write(ref _failNextEpollWaitErrnoForTest, value);
    }

    /// <summary>Test hook. The last loop fault errno, or 0.</summary>
    internal int LastOneThreadFaultForTest => Volatile.Read(ref _oneThreadFault);

    private int _oneThreadFault;

    private bool TryStartOneThreadLoops()
    {
        if (!H3OneThreadGate.IsEnabled)
        {
            return false;
        }

        if (H3OneThreadGate.FailStartForTest)
        {
            return false;
        }

        var loops = new OneThreadLoop[_shards.Length];
        _loopCountsPath = Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS");
        try
        {
            for (int i = 0; i < _shards.Length; i++)
            {
                if (_shards[i].Transport is not UdpSocketTransport)
                {
                    throw new InvalidOperationException("The one-thread loop needs a UDP socket.");
                }

                loops[i] = new OneThreadLoop(this, _shards[i], i);
                loops[i].Start();
            }
        }
        catch (Exception)
        {
            for (int i = 0; i < loops.Length; i++)
            {
                loops[i]?.Stop();
            }

            return false;
        }

        _oneThreadLoops = loops;
        H3OneThreadGate.SetLoopCount(loops.Length);
        for (int i = 0; i < _shards.Length; i++)
        {
            _shards[i].Loop = loops[i].Running;
        }

        return true;
    }

    private void StopOneThreadLoops()
    {
        OneThreadLoop[]? loops = _oneThreadLoops;
        if (loops is null)
        {
            return;
        }

        H3OneThreadGate.SetLoopCount(0);
        DumpLoopCounts(loops);

        for (int i = 0; i < loops.Length; i++)
        {
            loops[i].Stop();
        }
    }

    private void DumpLoopCountsNow()
    {
        OneThreadLoop[]? loops = _oneThreadLoops;
        if (loops is not null)
        {
            DumpLoopCounts(loops);
        }
    }

    private void DumpLoopCounts(OneThreadLoop[] loops)
    {
        string? path = _loopCountsPath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        int turns = 0;
        int waits = 0;
        long waitTicks = 0;
        int ctl = 0;
        int originCtl = 0;
        int wakes = 0;
        int recv = 0;
        int posts = 0;
        int offThread = 0;
        for (int i = 0; i < loops.Length; i++)
        {
            turns += loops[i].TurnCountForTest;
            waits += loops[i].EpollWaitCountForTest;
            waitTicks += loops[i].EpollWaitTicksForTest;
            ctl += loops[i].EpollCtlCountForTest;
            originCtl += loops[i].OriginCtlCountForTest;
            wakes += loops[i].WakeCountForTest;
            recv += loops[i].RecvCountForTest;
            posts += loops[i].PostedTotalForTest;
            offThread += loops[i].OffThreadPostsForTest;
        }

        string text = "turns=" + turns.ToString(CultureInfo.InvariantCulture)
            + " epollWait=" + waits.ToString(CultureInfo.InvariantCulture)
            + " epollWaitMs=" + (waitTicks / TimeSpan.TicksPerMillisecond).ToString(CultureInfo.InvariantCulture)
            + " epollCtl=" + ctl.ToString(CultureInfo.InvariantCulture)
            + " originCtl=" + originCtl.ToString(CultureInfo.InvariantCulture)
            + " eventfd=" + wakes.ToString(CultureInfo.InvariantCulture)
            + " recv=" + recv.ToString(CultureInfo.InvariantCulture)
            + " send=" + LinuxUdp.SendCount.ToString(CultureInfo.InvariantCulture)
            + " posts=" + posts.ToString(CultureInfo.InvariantCulture)
            + " offThreadPosts=" + offThread.ToString(CultureInfo.InvariantCulture)
            + " tp=" + ThreadPool.CompletedWorkItemCount.ToString(CultureInfo.InvariantCulture)
            + Environment.NewLine;
        File.WriteAllText(path, text);
    }

    private void BindOneThreadLoop(Tracked tracked)
    {
        OneThreadLoop[]? loops = _oneThreadLoops;
        if (loops is null || tracked.Shard is null)
        {
            return;
        }

        for (int i = 0; i < _shards.Length; i++)
        {
            if (ReferenceEquals(_shards[i], tracked.Shard))
            {
                loops[i].Own(tracked);
                return;
            }
        }
    }

    // The deadline is stored before the wake: a loop woken first could compute its next wait from the old deadline and
    // sleep past the new one. The loop's own thread needs no wake, because every turn computes the wait again.
    private static void PublishLoopDeadline(Tracked tracked, long dueTicks)
    {
        if (tracked.Loop is OneThreadLoop loop)
        {
            loop.PublishDeadline(tracked, dueTicks);
        }
    }

    /// <summary>
    /// One dedicated thread: its UDP socket, epoll set, wake event, post queue, and the QUIC timers of
    /// the connections it accepted. A connection stays on the loop that accepted it.
    /// </summary>
    internal sealed class OneThreadLoop
    {
        private const int EpollCtlMod = 3;
        private const int EpollCtlDel = 2;

        private readonly ManagedQuicListener _owner;
        private readonly UdpShard _shard;
        private readonly int _index;
        private readonly ConcurrentQueue<Action> _posts = new();
        private readonly ConcurrentQueue<TaskCompletionSource<bool>> _flushWaits = new();
        private readonly ConcurrentQueue<QuicConnectionSession> _pendingFlushes = new();
        private readonly object _postGate = new();
        private readonly List<Tracked> _owned = [];
        // Only the loop thread touches this list; the _owned lock does not protect it.
        private readonly List<QuicConnectionSession> _pendingSends = [];
        private readonly List<QuicConnectionSession> _dirty = [];
        private readonly List<QuicConnectionSession> _scratchDirty = [];
        private readonly List<QuicConnectionSession> _scratchPendingSends = [];
        private readonly List<Tracked> _scratchOwned = [];
        // Session-scoped paused writers. Lists stay with the session until it leaves the loop so a pause
        // does not allocate on every turn. Unscoped writers keep the Action-only test overload.
        private readonly Dictionary<QuicConnectionSession, List<Action>> _pausedBySession = [];
        private readonly HashSet<Action> _unscopedPausedWriters = [];
        private readonly List<Action> _scratchPausedWriters = [];
        private readonly List<List<Action>> _pausedListPool = [];
        private readonly List<QuicConnectionSession> _progressSessions = [];
        private readonly List<QuicConnectionSession> _scratchProgress = [];
        private int _pausedWriterCount;
        private bool _unscopedProgressDirty;
        private readonly List<(Action<uint> Ready, uint Events)> _originReady = [];
        private readonly List<Tracked> _turnTouched = [];
        // Last short-header match on this loop. A burst from one connection skips the dictionary lookup.
        private Tracked? _lastShort;
        private readonly byte[] _lastCid = new byte[QuicDatagramReader.MaxConnectionIdLength];
        private int _lastCidLen;
        // Direct-mapped short-header cache. Interleaved connections at concurrency 32 miss a single last-hit slot.
        private const int ShortCacheSlots = 64;
        private readonly Tracked?[] _shortTracked = new Tracked?[ShortCacheSlots];
        private readonly byte[] _shortCids = new byte[ShortCacheSlots * QuicDatagramReader.MaxConnectionIdLength];
        private readonly byte[] _shortLens = new byte[ShortCacheSlots];
        private readonly Dictionary<int, Action<uint>> _origins = new();
        private readonly List<Action> _shutdownCallbacks = new();
        private readonly Lock _deadlineGate = new();
        private long _cachedMin = long.MaxValue;
        private Tracked? _minHolder;
        private int _deadlineDirty = 1;
        private int _deadlineGateAcquires;
        private int _cleanupDirty;
        private readonly byte[] _events = new byte[LinuxEpollNative.WaitSlots * 16];
        private readonly TaskCompletionSource<bool> _running = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Thread? _thread;
        private int _epoll = -1;
        private int _wake = -1;
        private int _udp = -1;
        private int _stop;
        private int _exited;
        private int _posted;
        private int _postWaiters;
        private int _started;
        private long _lastWaitTimeoutMs = -1;
        private int _wakeCount;
        private int _loopThreadId;
        private int _turns;
        private int _udpOutArmed;
        private int _timeoutWalks;
        private int _originCtl;
        private int _wakePending;
        private int _epollWaits;
        private long _epollWaitTicks;
        private int _epollCtl;
        private int _recv;
        private int _postedTotal;
        private int _offThreadPosts;
        private bool _deferSends;
        private bool _moreUdp;
        private bool _workLeft;

        /// <summary>The clock sample of the current turn. Owned writes reuse it instead of calling GetUtcNow per chunk.</summary>
        internal DateTimeOffset TurnNow { get; private set; }

        internal OneThreadLoop(ManagedQuicListener owner, UdpShard shard, int index)
        {
            _owner = owner;
            _shard = shard;
            _index = index;
        }

        internal Task Running => _running.Task;

        internal int ThreadIdForTest => Volatile.Read(ref _loopThreadId);

        internal long LastWaitTimeoutMsForTest => Volatile.Read(ref _lastWaitTimeoutMs);

        internal int WakeCountForTest => Volatile.Read(ref _wakeCount);

        internal int TurnCountForTest => Volatile.Read(ref _turns);

        internal int TimeoutWalkCountForTest => Volatile.Read(ref _timeoutWalks);

        internal int OriginCtlCountForTest => Volatile.Read(ref _originCtl);

        internal int PostedCountForTest => Volatile.Read(ref _posted);

        internal int EpollWaitCountForTest => Volatile.Read(ref _epollWaits);

        internal long EpollWaitTicksForTest => Volatile.Read(ref _epollWaitTicks);

        internal int EpollCtlCountForTest => Volatile.Read(ref _epollCtl);

        internal int RecvCountForTest => Volatile.Read(ref _recv);

        internal int PostedTotalForTest => Volatile.Read(ref _postedTotal);

        internal int OffThreadPostsForTest => Volatile.Read(ref _offThreadPosts);

        /// <summary>True while this turn is staging writes. The owning loop flushes dirty sessions at the end.</summary>
        internal bool DeferSends => _deferSends && ThreadFacts.ManagedThreadId == Volatile.Read(ref _loopThreadId);

        /// <summary>Records a session that must send or acknowledge at the end of this turn.</summary>
        internal void MarkDirty(QuicConnectionSession session)
        {
            if (session.TryMarkLoopDirty())
            {
                _dirty.Add(session);
            }
        }

        /// <summary>Registers a body writer that paused for send room. Resume is a direct call on this thread.</summary>
        internal void AddPausedWriter(Action resume) => AddPausedWriter(session: null, resume);

        /// <summary>Registers a paused writer owned by <paramref name="session"/>. Only that session's send progress resumes it.</summary>
        internal void AddPausedWriter(QuicConnectionSession? session, Action resume)
        {
            ArgumentNullException.ThrowIfNull(resume);
            if (!IsCurrent)
            {
                return;
            }

            if (session is null)
            {
                if (_unscopedPausedWriters.Add(resume))
                {
                    _pausedWriterCount++;
                }

                return;
            }

            if (!_pausedBySession.TryGetValue(session, out List<Action>? writers))
            {
                writers = RentPausedList();
                _pausedBySession[session] = writers;
            }

            if (!writers.Contains(resume))
            {
                writers.Add(resume);
                _pausedWriterCount++;
                session.NoteLoopPausedWriter(1);
            }
        }

        /// <summary>Drops a paused writer that finished or failed.</summary>
        internal void RemovePausedWriter(Action resume) => RemovePausedWriter(session: null, resume);

        /// <summary>Drops a session-owned paused writer that finished or failed.</summary>
        internal void RemovePausedWriter(QuicConnectionSession? session, Action resume)
        {
            if (!IsCurrent)
            {
                return;
            }

            if (session is null)
            {
                if (_unscopedPausedWriters.Remove(resume))
                {
                    _pausedWriterCount--;
                }

                RemovePausedWriterFromSessions(resume);
                return;
            }

            if (!_pausedBySession.TryGetValue(session, out List<Action>? writers))
            {
                return;
            }

            if (writers.Remove(resume))
            {
                _pausedWriterCount--;
                session.NoteLoopPausedWriter(-1);
            }
        }

        private List<Action> RentPausedList()
        {
            int last = _pausedListPool.Count - 1;
            if (last < 0)
            {
                return [];
            }

            List<Action> list = _pausedListPool[last];
            _pausedListPool.RemoveAt(last);
            return list;
        }

        private void ReturnPausedList(List<Action> writers)
        {
            writers.Clear();
            _pausedListPool.Add(writers);
        }

        private void RemovePausedWriterFromSessions(Action resume)
        {
            foreach (KeyValuePair<QuicConnectionSession, List<Action>> entry in _pausedBySession)
            {
                if (entry.Value.Remove(resume))
                {
                    _pausedWriterCount--;
                    entry.Key.NoteLoopPausedWriter(-1);
                    return;
                }
            }
        }

        private void NoteSendProgress(QuicConnectionSession session)
        {
            if (_unscopedPausedWriters.Count > 0)
            {
                _unscopedProgressDirty = true;
            }
            if (!session.HasLoopPausedWriters)
            {
                return;
            }

            for (int i = 0; i < _progressSessions.Count; i++)
            {
                if (ReferenceEquals(_progressSessions[i], session))
                {
                    return;
                }
            }

            _progressSessions.Add(session);
        }

        private bool HasSendProgress => _unscopedProgressDirty || _progressSessions.Count > 0;

        private void ClearSendProgress()
        {
            _unscopedProgressDirty = false;
            _progressSessions.Clear();
        }

        private void DropProgress(QuicConnectionSession session)
        {
            for (int i = _progressSessions.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_progressSessions[i], session))
                {
                    _progressSessions.RemoveAt(i);
                }
            }
        }

        /// <summary>Wakes paused writers for a session that is leaving so they cannot starve.</summary>
        private void ReleasePausedWriters(QuicConnectionSession session)
        {
            if (!_pausedBySession.TryGetValue(session, out List<Action>? writers))
            {
                DropProgress(session);
                return;
            }

            _pausedBySession.Remove(session);
            DropProgress(session);
            session.NoteLoopPausedWriter(-writers.Count);
            if (writers.Count == 0)
            {
                ReturnPausedList(writers);
                return;
            }

            _scratchPausedWriters.Clear();
            _scratchPausedWriters.AddRange(writers);
            _pausedWriterCount -= writers.Count;
            ReturnPausedList(writers);
            try
            {
                for (int i = 0; i < _scratchPausedWriters.Count; i++)
                {
                    try
                    {
                        _scratchPausedWriters[i]();
                    }
                    catch (Exception)
                    {
                        // A paused writer that faults closes its own stream.
                    }
                }
            }
            finally
            {
                _scratchPausedWriters.Clear();
            }
        }

        internal int OwnedCountForTest
        {
            get
            {
                lock (_owned)
                {
                    return _owned.Count;
                }
            }
        }

        internal int Index => _index;

        internal int ShardIndex => _index;

        internal int PausedWriterCountForTest => _pausedWriterCount;

        internal int DeadlineGateAcquireCountForTest => Volatile.Read(ref _deadlineGateAcquires);

        /// <summary>Test hook. The wait the next turn would compute.</summary>
        internal int TimeoutMsForTest() => TimeoutMs();

        internal int PendingSendCountForTest => _pendingSends.Count;

        /// <summary>Test hook. Walks the owned connections for the earliest deadline as a turn does after a change.</summary>
        internal long RecomputeDeadlineForTest()
        {
            lock (_deadlineGate)
            {
                Volatile.Write(ref _deadlineDirty, 1);
            }

            return EarliestDeadline();
        }

        internal int OriginWatchCountForTest => _origins.Count;

        /// <summary>Registers an origin socket on this loop. Only the loop thread may call this.</summary>
        internal void WatchOrigin(int fd, Action<uint> onReady)
        {
            ArgumentNullException.ThrowIfNull(onReady);
            if (_epoll < 0 || fd <= 1)
            {
                return;
            }

            if (_origins.ContainsKey(fd))
            {
                _origins[fd] = onReady;
                return;
            }

            _origins[fd] = onReady;
            uint events = OriginEvents(write: false);
            Interlocked.Increment(ref _originCtl);
            Interlocked.Increment(ref _epollCtl);
            if (LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, fd, events, (ulong)fd) != 0)
            {
                Interlocked.Increment(ref _originCtl);
                Interlocked.Increment(ref _epollCtl);
                _ = LinuxEpollNative.Control(_epoll, EpollCtlMod, fd, events, (ulong)fd);
            }
        }

        /// <summary>Changes the origin handler without touching epoll when the socket is already registered.</summary>
        internal void SetOriginHandler(int fd, Action<uint> onReady)
        {
            ArgumentNullException.ThrowIfNull(onReady);
            if (_origins.ContainsKey(fd))
            {
                _origins[fd] = onReady;
                return;
            }

            WatchOrigin(fd, onReady);
        }

        /// <summary>Asks for origin EPOLLOUT only after a send would block, or drops it when the send finishes.</summary>
        internal void ModifyOrigin(int fd, bool write)
        {
            if (_epoll < 0 || fd <= 1 || !_origins.ContainsKey(fd))
            {
                return;
            }

            Interlocked.Increment(ref _originCtl);
            Interlocked.Increment(ref _epollCtl);
            _ = LinuxEpollNative.Control(_epoll, EpollCtlMod, fd, OriginEvents(write), (ulong)fd);
        }

        /// <summary>Removes an origin socket from this loop so today's relay can read it.</summary>
        internal void UnwatchOrigin(int fd)
        {
            _origins.Remove(fd);
            if (_epoll >= 0 && fd > 1)
            {
                Interlocked.Increment(ref _originCtl);
                Interlocked.Increment(ref _epollCtl);
                _ = LinuxEpollNative.Control(_epoll, EpollCtlDel, fd, 0, 0);
            }
        }

        private static uint OriginEvents(bool write)
        {
            uint events = (uint)(LinuxEpollNative.EpollIn | LinuxEpollNative.EpollErr
                | LinuxEpollNative.EpollHup | LinuxEpollNative.EpollRdHup) | LinuxEpollNative.EpollEt;
            if (write)
            {
                events |= (uint)LinuxEpollNative.EpollOut;
            }

            return events;
        }

        internal bool IsCurrent =>
            H3OneThreadGate.OnLoop && ReferenceEquals(H3OneThreadGate.CurrentLoop, this);

        internal void Own(Tracked tracked)
        {
            tracked.Loop = this;
            tracked.Session.AttachOneThreadLoop(this);
            lock (_owned)
            {
                if (!_owned.Contains(tracked))
                {
                    _owned.Add(tracked);
                }
            }

            tracked.OnLoop = true;

            // Read the deadline again after OnLoop is set: a deadline noted before that is ignored.
            NoteDeadline(tracked, tracked.Session.NextTimeoutTicksFast());
            if (!tracked.Connection.HandshakeCompleted)
            {
                NoteDeadline(tracked, tracked.Deadline.UtcTicks);
            }
        }

        internal void PublishDeadline(Tracked tracked, long dueTicks)
        {
            if (NoteDeadline(tracked, dueTicks) && !IsCurrent)
            {
                Wake();
            }
        }

        /// <summary>Stores a connection's new deadline. True when it is the earliest one, so a loop that already waits must be woken.</summary>
        internal bool NoteDeadline(Tracked tracked, long dueTicks)
        {
            lock (_deadlineGate)
            {
                Interlocked.Increment(ref _deadlineGateAcquires);
                if (!tracked.OnLoop)
                {
                    return false;
                }

                long cachedMin = _cachedMin;
                if (dueTicks == 0 || (ReferenceEquals(_minHolder, tracked) && dueTicks > cachedMin))
                {
                    // The loop wakes at the old, earlier deadline and recomputes. It needs no extra wake for that.
                    Volatile.Write(ref _deadlineDirty, 1);
                    return false;
                }

                if (dueTicks >= cachedMin)
                {
                    return false;
                }

                Volatile.Write(ref _cachedMin, dueTicks);
                _minHolder = tracked;
                Volatile.Write(ref _deadlineDirty, 0);
                return true;
            }
        }

        // Lock order: _deadlineGate may be held while taking _owned, never the other way around. Removal takes both
        // in that order, so a concurrent NoteDeadline either sees the connection before removal or ignores it after.
        private void RemoveOwned(Tracked tracked)
        {
            lock (_deadlineGate)
            {
                Interlocked.Increment(ref _deadlineGateAcquires);
                lock (_owned)
                {
                    _owned.Remove(tracked);
                }

                tracked.OnLoop = false;
                if (ReferenceEquals(_minHolder, tracked))
                {
                    _minHolder = null;
                    Volatile.Write(ref _deadlineDirty, 1);
                }
            }

            ReleasePausedWriters(tracked.Session);
            if (ReferenceEquals(_lastShort, tracked))
            {
                _lastShort = null;
                _lastCidLen = 0;
            }

            for (int i = 0; i < ShortCacheSlots; i++)
            {
                if (ReferenceEquals(_shortTracked[i], tracked))
                {
                    _shortTracked[i] = null;
                    _shortLens[i] = 0;
                }
            }
        }

        internal void Start()
        {
            if (!TryCreateDescriptors())
            {
                throw new InvalidOperationException("The one-thread loop could not create epoll, eventfd, or the socket watch.");
            }

            try
            {
                _thread = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "twp-h3-loop-" + _index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
                _thread.Start();
            }
            catch (Exception exception)
            {
                _thread = null;
                CloseDescriptors();
                throw new InvalidOperationException("The one-thread loop could not start its thread.", exception);
            }
            if (!_running.Task.Wait(TimeSpan.FromSeconds(5)) || Volatile.Read(ref _started) == 0)
            {
                Stop();
                throw new InvalidOperationException("The one-thread loop did not start.");
            }
        }

        /// <summary>Registers cleanup that must run once after the loop has stopped, before its descriptors close.</summary>
        internal void RegisterShutdown(Action callback)
        {
            ArgumentNullException.ThrowIfNull(callback);
            lock (_shutdownCallbacks)
            {
                if (Volatile.Read(ref _exited) == 0)
                {
                    _shutdownCallbacks.Add(callback);
                    return;
                }
            }

            callback();
        }

        internal void Stop()
        {
            Interlocked.Exchange(ref _stop, 1);
            Wake();
            lock (_postGate)
            {
                Monitor.PulseAll(_postGate);
            }

            Thread? thread = _thread;
            if (thread is not null
                && thread != Thread.CurrentThread
                && (thread.ThreadState & System.Threading.ThreadState.Unstarted) == 0)
            {
                thread.Join(TimeSpan.FromSeconds(5));
            }

            // The loop has left. Remaining posts run here, and only here, so a waiting writer cannot hang.
            lock (_postGate)
            {
                Interlocked.Exchange(ref _exited, 1);
                Monitor.PulseAll(_postGate);
            }

            Action[] shutdown;
            lock (_shutdownCallbacks)
            {
                shutdown = _shutdownCallbacks.ToArray();
                _shutdownCallbacks.Clear();
            }

            for (int i = 0; i < shutdown.Length; i++)
            {
                try
                {
                    shutdown[i]();
                }
                catch (Exception)
                {
                }
            }

            DrainPosts();
            DrainCoalescedFlushes();
            FailFlushWaits();
            ClearOwnedReferences();
            CloseDescriptors();
            _running.TrySetResult(true);
        }

        private void ClearOwnedReferences()
        {
            lock (_owned)
            {
                _owned.Clear();
            }

            _dirty.Clear();
            _scratchDirty.Clear();
            _pendingSends.Clear();
            _scratchPendingSends.Clear();
            _progressSessions.Clear();
            _scratchProgress.Clear();
            _pausedBySession.Clear();
            _unscopedPausedWriters.Clear();
            _pausedListPool.Clear();
            _turnTouched.Clear();
            _lastShort = null;
            Array.Clear(_shortTracked, 0, _shortTracked.Length);
        }

        /// <summary>Test hook. Calls the deadline publication path for a tracked connection, live or removed, as a session does.</summary>
        internal void NoteDeadlineForTest(object tracked, long dueTicks) =>
            PublishDeadline((Tracked)tracked, dueTicks);

        /// <summary>Test hook. Arms UDP EPOLLOUT so a missing disarm can be observed.</summary>
        internal void ArmWritableForTest()
        {
            var done = new ManualResetEventSlim(false);
            Post(() =>
            {
                ArmWritable();
                done.Set();
            });
            if (!done.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("The loop did not arm UDP writability.");
            }
        }

        /// <summary>Test hook. Parks the loop until <paramref name="released"/> is set.</summary>
        internal void HoldForTest(ManualResetEventSlim released)
        {
            var entered = new ManualResetEventSlim(false);
            Post(() =>
            {
                entered.Set();
                released.Wait();
            });
            if (!entered.Wait(TimeSpan.FromSeconds(5)))
            {
                throw new TimeoutException("The loop did not enter the hold.");
            }
        }

        internal void Post(Action work)
        {
            ArgumentNullException.ThrowIfNull(work);
            if (IsCurrent)
            {
                // The loop never waits on its own queue. A full queue still accepts work from this thread.
                _posts.Enqueue(work);
                Interlocked.Increment(ref _posted);
                Interlocked.Increment(ref _postedTotal);
                return;
            }

            bool runHere = false;
            lock (_postGate)
            {
                while (Volatile.Read(ref _posted) >= OneThreadPostCapacity
                    && Volatile.Read(ref _stop) == 0
                    && Volatile.Read(ref _exited) == 0)
                {
                    _postWaiters++;
                    Monitor.Wait(_postGate);
                    _postWaiters--;
                }

                if (Volatile.Read(ref _exited) != 0)
                {
                    runHere = true;
                }
                else
                {
                    _posts.Enqueue(work);
                    Interlocked.Increment(ref _posted);
                    Interlocked.Increment(ref _postedTotal);
                    Interlocked.Increment(ref _offThreadPosts);
                }
            }

            if (runHere)
            {
                work();
                return;
            }

            Wake();
        }

        internal ValueTask PostFlush(QuicConnectionSession session, bool wait)
        {
            if (!wait)
            {
                // One pending flag per session. Extra writers coalesce, and this path allocates nothing.
                QueuePendingFlush(session);
                return default;
            }

            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _flushWaits.Enqueue(done);
            Post(() => CompletePostedFlush(session, done));
            return new ValueTask(done.Task);
        }

        private void QueuePendingFlush(QuicConnectionSession session)
        {
            if (session.TryMarkLoopFlushPending())
            {
                _pendingFlushes.Enqueue(session);
                Wake();
            }
        }

        /// <summary>Marks a disposed session for cleanup on the loop and wakes it.</summary>
        internal void NotifyDisposed()
        {
            Interlocked.Increment(ref _cleanupDirty);
            Wake();
        }

        /// <summary>Marks a removed session for cleanup on the loop. Off-loop removals wake the loop.</summary>
        internal void NotifyCleanup()
        {
            Interlocked.Increment(ref _cleanupDirty);
            if (IsCurrent)
            {
                _workLeft = true;
            }
            else
            {
                Wake();
            }
        }

        internal void FlushPosted(QuicConnectionSession session) => FlushOwned(session);

        private void CompletePostedFlush(QuicConnectionSession session, TaskCompletionSource<bool> done)
        {
            try
            {
                Task flush = session.FlushOnLoop();
                if (!flush.IsCompleted)
                {
                    flush.ContinueWith(
                        task => Post(() =>
                        {
                            try
                            {
                                task.GetAwaiter().GetResult();
                                done.TrySetResult(true);
                            }
                            catch (Exception error)
                            {
                                done.TrySetException(error);
                            }
                        }),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    return;
                }

                flush.GetAwaiter().GetResult();
                done.TrySetResult(true);
            }
            catch (Exception error)
            {
                done.TrySetException(error);
            }
        }

        internal void Wake()
        {
            if (IsCurrent)
            {
                _workLeft = true;
                return;
            }

            int wake = Volatile.Read(ref _wake);
            if (wake < 0)
            {
                return;
            }

            if (Interlocked.Exchange(ref _wakePending, 1) != 0)
            {
                return;
            }

            Interlocked.Increment(ref _wakeCount);
            ulong one = 1;
            unsafe // NOSONAR S6640 -- eventfd write of an 8-byte stack local.
            {
                _ = LinuxEpollNative.Write(wake, (byte*)&one, 8);
            }
        }

        [Conditional("DEBUG")]
        internal void AssertOnLoop()
        {
            Debug.Assert(IsCurrent, "Only the owning loop thread may touch this connection's QUIC socket, timers, and send.");
        }

        private bool TryCreateDescriptors()
        {
            if (H3OneThreadGate.FailDescriptorsForTest)
            {
                return false;
            }

            if (_shard.Transport is not UdpSocketTransport udp)
            {
                return false;
            }

            try
            {
                udp.Socket.Blocking = false;
                _udp = (int)udp.Socket.Handle;
                _epoll = LinuxEpollNative.EpollCreate(LinuxEpollNative.EpollCloExec);
                if (_epoll < 0)
                {
                    return false;
                }

                _wake = LinuxEpollNative.EventFd(0, LinuxEpollNative.EfdNonBlock | LinuxEpollNative.EfdCloExec);
                if (_wake < 0)
                {
                    CloseDescriptors();
                    return false;
                }

                Interlocked.Add(ref _epollCtl, 2);
                if (LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, _udp, (uint)LinuxEpollNative.EpollIn, 0) != 0
                    || LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, _wake, (uint)LinuxEpollNative.EpollIn, 1) != 0)
                {
                    CloseDescriptors();
                    return false;
                }

                return true;
            }
            catch (Exception)
            {
                CloseDescriptors();
                return false;
            }
        }

        private void CloseDescriptors()
        {
            int wake = Interlocked.Exchange(ref _wake, -1);
            if (wake >= 0)
            {
                _ = LinuxEpollNative.Close(wake);
            }

            int epoll = Interlocked.Exchange(ref _epoll, -1);
            if (epoll >= 0)
            {
                _ = LinuxEpollNative.Close(epoll);
            }

            _udp = -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void Run()
        {
            H3OneThreadGate.OnLoop = true;
            H3OneThreadGate.CurrentLoop = this;
            Volatile.Write(ref _loopThreadId, ThreadFacts.ManagedThreadId);
            Volatile.Write(ref _started, 1);
            _running.TrySetResult(true);
            try
            {
                while (Volatile.Read(ref _stop) == 0 && !_owner._stop.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _turns);
                    int timeout = TimeoutMs();
                    if (!_posts.IsEmpty || _workLeft || Volatile.Read(ref _cleanupDirty) != 0)
                    {
                        timeout = 0;
                    }

                    Volatile.Write(ref _lastWaitTimeoutMs, timeout);
                    int count;
                    long waitStarted = Stopwatch.GetTimestamp();
                    unsafe // NOSONAR S6640 -- epoll_wait fills the loop's fixed WaitSlots event array.
                    {
                        fixed (byte* pointer = _events)
                        {
                            count = LinuxEpollNative.EpollWait(_epoll, pointer, LinuxEpollNative.WaitSlots, timeout);
                        }
                    }

                    Interlocked.Increment(ref _epollWaits);
                    Interlocked.Add(ref _epollWaitTicks, Stopwatch.GetElapsedTime(waitStarted).Ticks);

                    int forced = Interlocked.Exchange(ref _failNextEpollWaitErrnoForTest, 0);
                    if (forced != 0)
                    {
                        count = -1;
                    }

                    if (count < 0)
                    {
                        int errno = forced != 0 ? forced : Marshal.GetLastPInvokeError();
                        if (errno == LinuxEpollNative.EIntr)
                        {
                            continue;
                        }

                        FailLoop(errno);
                        break;
                    }

                    bool wakeReady = false;
                    unsafe // NOSONAR S6640 -- reads one event slot inside the loop's fixed event array.
                    {
                        fixed (byte* pointer = _events)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                if (LinuxEpollNative.ReadData(pointer + (i * LinuxEpollNative.EventStride)) == 1)
                                {
                                    wakeReady = true;
                                    break;
                                }
                            }
                        }
                    }

                    if (wakeReady)
                    {
                        DrainWake();
                    }

                    Volatile.Write(ref _wakePending, 0);
                    TurnNow = TimeProvider.System.GetUtcNow();
                    _deferSends = true;
                    _workLeft = false;
                    _moreUdp = false;
                    DrainPosts();
                    DrainCoalescedFlushes();
                    bool udpReady = count == 0;
                    _originReady.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        uint events;
                        ulong data;
                        unsafe // NOSONAR S6640 -- reads one event slot inside the loop's fixed event array.
                        {
                            fixed (byte* pointer = _events)
                            {
                                byte* slot = pointer + (i * LinuxEpollNative.EventStride);
                                events = LinuxEpollNative.ReadEvents(slot);
                                data = LinuxEpollNative.ReadData(slot);
                            }
                        }

                        if (data == 0)
                        {
                            udpReady = true;
                        }
                        else if (data != 1 && _origins.TryGetValue((int)data, out Action<uint>? originReady))
                        {
                            _originReady.Add((originReady, events));
                        }
                        else if (data != 1 && (events & (uint)(LinuxEpollNative.EpollOut | LinuxEpollNative.EpollIn)) != 0)
                        {
                            udpReady = true;
                        }
                    }

                    if ((udpReady || timeout == 0) && !SkipUdpDrainForTest)
                    {
                        DrainUdp();
                    }

                    RunTimeouts();
                    for (int i = 0; i < _originReady.Count; i++)
                    {
                        (Action<uint> ready, uint events) = _originReady[i];
                        try
                        {
                            ready(events);
                        }
                        catch (Exception)
                        {
                            // An origin callback that faults must not take the loop down.
                        }
                    }

                    FlushDirty();
                    FlushPendingSends();
                    for (int again = 0; again < OneThreadFlushAgainLimit; again++)
                    {
                        if (_pausedWriterCount == 0)
                        {
                            // Drop leftover progress so a writer that pauses later waits for a new ACK, flush, or timeout.
                            ClearSendProgress();
                            break;
                        }

                        if (!HasSendProgress)
                        {
                            break;
                        }

                        if (!ResumePausedWriters())
                        {
                            break;
                        }

                        FlushDirty();
                    }

                    DrainPosts();
                    DrainCoalescedFlushes();
                    if (!_posts.IsEmpty || _dirty.Count > 0)
                    {
                        FlushDirty();
                    }

                    if (_pausedWriterCount == 0)
                    {
                        // A late flush is progress for writers already paused. With none paused, drop the bit so the next pause waits for later progress.
                        ClearSendProgress();
                    }

                    DisarmWritableIfIdle();
                    _deferSends = false;
                    _workLeft = _moreUdp || !_posts.IsEmpty || _dirty.Count > 0 || _workLeft;
                    if ((_turns & 31) == 0)
                    {
                        _owner.DumpLoopCountsNow();
                    }
                }
            }
            finally
            {
                DrainPosts();
                DrainCoalescedFlushes();
                _deferSends = false;
                Volatile.Write(ref _loopThreadId, 0);
                H3OneThreadGate.OnLoop = false;
                H3OneThreadGate.CurrentLoop = null;
            }
        }

        private int TimeoutMs()
        {
            // Session deadlines use TimeProvider.System UTC ticks. Stay in that domain.
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            long earliest;
            if (Volatile.Read(ref _deadlineDirty) == 0)
            {
                earliest = Volatile.Read(ref _cachedMin);
            }
            else
            {
                earliest = EarliestDeadline();
            }

            if (earliest == long.MaxValue)
            {
                return -1;
            }

            long delayTicks = earliest - now.UtcTicks;
            if (delayTicks <= 0)
            {
                return 0;
            }

            long ms = delayTicks / TimeSpan.TicksPerMillisecond;
            if (ms <= 0)
            {
                return 1;
            }

            return ms > int.MaxValue ? int.MaxValue : (int)ms;
        }

        private long EarliestDeadline()
        {
            lock (_deadlineGate)
            {
                Interlocked.Increment(ref _deadlineGateAcquires);
                if (Volatile.Read(ref _deadlineDirty) == 0)
                {
                    return Volatile.Read(ref _cachedMin);
                }

                long earliest = long.MaxValue;
                Tracked? holder = null;
                lock (_owned)
                {
                    for (int i = 0; i < _owned.Count; i++)
                    {
                        Tracked tracked = _owned[i];
                        // Never take a session gate here: a session publishes its deadline under its gate and then
                        // waits for _deadlineGate, so that would be a deadlock. A closed session that is not disposed may still have a timer.
                        if (tracked.Removed || tracked.Session.DisposedFast)
                        {
                            continue;
                        }

                        long due = tracked.Session.NextTimeoutTicksFast();
                        if (due != 0 && due < earliest)
                        {
                            earliest = due;
                            holder = tracked;
                        }

                        if (!tracked.Connection.HandshakeCompleted)
                        {
                            long deadline = tracked.Deadline.UtcTicks;
                            if (deadline < earliest)
                            {
                                earliest = deadline;
                                holder = tracked;
                            }
                        }
                    }
                }

                Volatile.Write(ref _cachedMin, earliest);
                _minHolder = holder;
                Volatile.Write(ref _deadlineDirty, 0);
                return earliest;
            }
        }

        private void DrainWake()
        {
            int wake = _wake;
            if (wake < 0)
            {
                return;
            }

            ulong value = 0;
            unsafe // NOSONAR S6640 -- eventfd read into an 8-byte stack local.
            {
                _ = LinuxEpollNative.Read(wake, (byte*)&value, 8);
            }
        }

        private void DrainPosts()
        {
            while (_posts.TryDequeue(out Action? work))
            {
                Interlocked.Decrement(ref _posted);
                if (Volatile.Read(ref _postWaiters) != 0)
                {
                    lock (_postGate)
                    {
                        Monitor.PulseAll(_postGate);
                    }
                }

                try
                {
                    work();
                }
                catch (Exception)
                {
                    // A posted callback that faults must not take the loop down.
                }
            }
        }

        private void FailFlushWaits()
        {
            while (_flushWaits.TryDequeue(out TaskCompletionSource<bool>? done))
            {
                done.TrySetException(new ObjectDisposedException(nameof(OneThreadLoop)));
            }
        }

        /// <summary>Test hook. Leaves coalesced flushes pending so a retry must use product transmit state.</summary>
        internal bool SkipCoalescedFlushForTest;

        /// <summary>Test hook. Leaves UDP receives queued so a pending send can only leave through the pending-flush list.</summary>
        internal bool SkipUdpDrainForTest;

        private void DrainCoalescedFlushes()
        {
            if (SkipCoalescedFlushForTest)
            {
                return;
            }

            while (_pendingFlushes.TryDequeue(out QuicConnectionSession? session))
            {
                if (!session.LoopFlushPending || session.DisposedFast)
                {
                    continue;
                }

                session.ClearLoopFlushPending();
                MarkDirty(session);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void DrainUdp()
        {
            if (_shard.Transport is not UdpSocketTransport udp)
            {
                return;
            }

            _turnTouched.Clear();
            DateTimeOffset now = TurnNow == default ? TimeProvider.System.GetUtcNow() : TurnNow;
            TurnNow = now;
            int taken = 0;
            Tracked? open = null;
            try
            {
                while (taken < OneThreadDatagramsPerTurn)
                {
                    int queued = udp.ReceiveQueued(OneThreadDatagramsPerTurn - taken);
                    if (queued <= 0)
                    {
                        break;
                    }

                    Interlocked.Add(ref _recv, queued);
                    taken += queued;
                    try
                    {
                        for (int i = 0; i < queued; i++)
                        {
                            AcceptDrainDatagram(udp, i, now, ref open);
                        }
                    }
                    finally
                    {
                        udp.ReleaseQueued();
                    }
                }
            }
            finally
            {
                EndDrainBatch(ref open);
            }

            if (taken >= OneThreadDatagramsPerTurn)
            {
                _moreUdp = true;
            }

            for (int i = 0; i < _turnTouched.Count; i++)
            {
                Tracked tracked = _turnTouched[i];
                tracked.TurnNoted = false;
                FinishOnLoop(tracked);
                // HTTP runs on this loop. Accept resumes here so DispatchBidirectional stays on the loop thread.
                tracked.Session.FlushPeerAccept();
            }

            _turnTouched.Clear();
        }

        private void AcceptDrainDatagram(UdpSocketTransport udp, int index, DateTimeOffset now, ref Tracked? open)
        {
            ReadOnlySpan<byte> datagram = udp.QueuedDatagram(index);
            Tracked? known = null;
            bool shortHeader = !datagram.IsEmpty && (datagram[0] & 0x80) == 0;
            if (shortHeader
                && !TryMatchLastShort(datagram, out known)
                && !TryMatchCachedShort(datagram, out known))
            {
                _owner.TryMatchShort(datagram, out known, out int matchedLength);
                RememberLastShort(datagram, known, matchedLength);
            }

            IPEndPoint remote;
            if (known is not null && udp.QueuedRemoteEquals(index, known.Session.RemoteEndPoint))
            {
                remote = known.Session.RemoteEndPoint;
            }
            else
            {
                remote = udp.QueuedRemote(index);
            }

            bool batch = known is not null
                && known.Connection.HandshakeCompleted
                && !known.Session.HasPendingHello
                && (known.Loop is not OneThreadLoop owner || owner.IsCurrent);

            if (open is not null && (!batch || !ReferenceEquals(open, known)))
            {
                EndDrainBatch(ref open);
            }

            if (batch && open is null)
            {
                known!.Session.BeginReceiveBatch(now);
                open = known;
            }

            Tracked? tracked;
            try
            {
                ValueTask<Tracked?> pending = _owner.AcceptDatagramOnLoopAsync(_shard, datagram, remote, now: now, receiveBatch: open is not null);
                tracked = pending.IsCompletedSuccessfully
                    ? pending.Result
                    : pending.AsTask().GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                EndDrainBatch(ref open);
                return;
            }

            if (tracked is null)
            {
                return;
            }

            if (!tracked.TurnNoted)
            {
                tracked.TurnNoted = true;
                _turnTouched.Add(tracked);
            }
        }

        private bool TryMatchLastShort(ReadOnlySpan<byte> datagram, out Tracked? known)
        {
            known = null;
            Tracked? last = _lastShort;
            int cidLen = _lastCidLen;
            if (last is null
                || last.Removed
                || last.Session.DisposedFast
                || cidLen <= 0
                || datagram.Length < 2 + cidLen
                || _owner.HasLiveIdLongerThan(cidLen)
                || !datagram.Slice(1, cidLen).SequenceEqual(_lastCid.AsSpan(0, cidLen)))
            {
                return false;
            }

            known = last;
            return true;
        }

        private void RememberLastShort(ReadOnlySpan<byte> datagram, Tracked? known, int matchedLength)
        {
            if (known is null || matchedLength <= 0 || datagram.Length < 1 + matchedLength)
            {
                return;
            }

            datagram.Slice(1, matchedLength).CopyTo(_lastCid);
            _lastCidLen = matchedLength;
            _lastShort = known;
            int slot = ShortCacheSlot(datagram);
            datagram.Slice(1, matchedLength).CopyTo(_shortCids.AsSpan(slot * QuicDatagramReader.MaxConnectionIdLength));
            _shortLens[slot] = (byte)matchedLength;
            _shortTracked[slot] = known;
        }

        private bool TryMatchCachedShort(ReadOnlySpan<byte> datagram, out Tracked? known)
        {
            known = null;
            int slot = ShortCacheSlot(datagram);
            Tracked? cached = _shortTracked[slot];
            int cidLen = _shortLens[slot];
            if (cached is null
                || cached.Removed
                || cached.Session.DisposedFast
                || cidLen <= 0
                || datagram.Length < 2 + cidLen
                || _owner.HasLiveIdLongerThan(cidLen)
                || !datagram.Slice(1, cidLen).SequenceEqual(_shortCids.AsSpan(slot * QuicDatagramReader.MaxConnectionIdLength, cidLen)))
            {
                return false;
            }

            known = cached;
            _lastShort = cached;
            _lastCidLen = cidLen;
            _shortCids.AsSpan(slot * QuicDatagramReader.MaxConnectionIdLength, cidLen).CopyTo(_lastCid);
            return true;
        }

        private static int ShortCacheSlot(ReadOnlySpan<byte> datagram)
        {
            int mix = datagram.Length > 1 ? datagram[1] : 0;
            if (datagram.Length > 2)
            {
                mix ^= datagram[2] << 1;
            }

            return mix & (ShortCacheSlots - 1);
        }

        private static void EndDrainBatch(ref Tracked? open)
        {
            if (open is null)
            {
                return;
            }

            try
            {
                open.Session.EndReceiveBatch();
            }
            finally
            {
                open = null;
            }
        }

        /// <summary>Test hook. Handles one datagram as if its shard had just received it on this loop.</summary>
        internal void AcceptDatagramForTest(ReadOnlySpan<byte> datagram, IPEndPoint remote) =>
            _ = _owner.AcceptDatagramOnLoopAsync(_shard, datagram, remote).AsTask().GetAwaiter().GetResult();

        internal void RouteDatagram(ReadOnlySpan<byte> datagram, IPEndPoint remote)
        {
            int length = datagram.Length;
            byte[] copy = ArrayPool<byte>.Shared.Rent(length);
            datagram.CopyTo(copy);
            Post(() => AcceptRoutedDatagram(copy, length, remote, -1));
        }

        internal void RouteInitialForShard(ReadOnlySpan<byte> datagram, IPEndPoint remote, int ownerShard)
        {
            int length = datagram.Length;
            byte[] copy = ArrayPool<byte>.Shared.Rent(length);
            datagram.CopyTo(copy);
            Post(() => AcceptRoutedDatagram(copy, length, remote, ownerShard));
        }

        private void AcceptRoutedDatagram(byte[] datagram, int length, IPEndPoint remote, int ownerShardOverride)
        {
            Tracked? tracked = null;
            try
            {
                if (IsCurrent)
                {
                    ValueTask<Tracked?> pending = _owner.AcceptDatagramOnLoopAsync(_shard, datagram.AsSpan(0, length), remote, routeToOwner: false, ownerShardOverride);
                    tracked = pending.IsCompletedSuccessfully
                        ? pending.Result
                        : pending.AsTask().GetAwaiter().GetResult();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(datagram);
            }

            if (tracked is null)
            {
                return;
            }

            FinishOnLoop(tracked);
            tracked.Session.FlushPeerAccept();
        }

        private void AcceptOne(ReadOnlySpan<byte> datagram, IPEndPoint remote)
        {
            Tracked? tracked;
            try
            {
                ValueTask<Tracked?> pending = _owner.AcceptDatagramOnLoopAsync(_shard, datagram, remote);
                tracked = pending.IsCompletedSuccessfully
                    ? pending.Result
                    : pending.AsTask().GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                return;
            }

            if (tracked is null)
            {
                return;
            }

            if (!tracked.TurnNoted)
            {
                tracked.TurnNoted = true;
                _turnTouched.Add(tracked);
            }
        }

        private void FinishOnLoop(Tracked tracked)
        {
            AssertOnLoop();
            try
            {
                if (_owner.NextCompleteExceptionForTest is { } completeError)
                {
                    _owner.NextCompleteExceptionForTest = null;
                    throw completeError;
                }

                if (_owner.FaultNextCompleteForTest)
                {
                    _owner.FaultNextCompleteForTest = false;
                    throw new InvalidOperationException("injected complete fault");
                }

                if (ThrowOnNextFinishForTest)
                {
                    ThrowOnNextFinishForTest = false;
                    throw new InvalidOperationException("test fault");
                }

                tracked.Session.FinishReceiveOnLoop();
                NoteSendProgress(tracked.Session);
                if (_owner.Expire(tracked))
                {
                    MarkDirty(tracked.Session);
                }
                else
                {
                    _owner.Publish(tracked);
                    MarkDirty(tracked.Session);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ContainOwned(tracked, exception);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void FlushDirty()
        {
            if (_dirty.Count == 0)
            {
                return;
            }

            _scratchDirty.Clear();
            _scratchDirty.AddRange(_dirty);
            _dirty.Clear();
            try
            {
                for (int i = 0; i < _scratchDirty.Count; i++)
                {
                    QuicConnectionSession session = _scratchDirty[i];
                    session.ClearLoopDirty();
                    if (session.DisposedFast)
                    {
                        ReleasePausedWriters(session);
                        continue;
                    }

                    try
                    {
                        // FinishReceiveOnLoop already released a hold from this turn. A second call is a no-op
                        // when nothing is held, and still covers a session that was only marked dirty by a write.
                        session.ReleaseAcknowledgement();
                        FlushOwned(session);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        Tracked? owner = FindOwned(session);
                        if (owner is not null)
                        {
                            ContainOwned(owner, exception);
                        }
                    }
                }
            }
            finally
            {
                _scratchDirty.Clear();
            }
        }

        private bool ResumePausedWriters()
        {
            if (_pausedWriterCount == 0)
            {
                ClearSendProgress();
                return false;
            }

            int dirtyBefore = _dirty.Count;
            int before = _pausedWriterCount;
            bool ran = false;

            if (_unscopedProgressDirty && _unscopedPausedWriters.Count > 0)
            {
                ran |= ResumeWriterList(_unscopedPausedWriters);
            }

            _scratchProgress.Clear();
            _scratchProgress.AddRange(_progressSessions);

            ClearSendProgress();
            try
            {
                for (int i = 0; i < _scratchProgress.Count; i++)
                {
                    QuicConnectionSession session = _scratchProgress[i];
                    if (_pausedBySession.TryGetValue(session, out List<Action>? writers) && writers.Count > 0)
                    {
                        ran |= ResumeSessionWriters(session, writers);
                    }
                }
            }
            finally
            {
                _scratchProgress.Clear();
            }

            return ran && (_dirty.Count > dirtyBefore || _pausedWriterCount < before);
        }

        private bool ResumeWriterList(HashSet<Action> writers)
        {
            _scratchPausedWriters.Clear();
            foreach (Action resume in writers)
            {
                _scratchPausedWriters.Add(resume);
            }

            writers.Clear();
            _pausedWriterCount -= _scratchPausedWriters.Count;
            try
            {
                for (int i = 0; i < _scratchPausedWriters.Count; i++)
                {
                    try
                    {
                        _scratchPausedWriters[i]();
                    }
                    catch (Exception)
                    {
                        // A paused writer that faults closes its own stream.
                    }
                }

                return _scratchPausedWriters.Count > 0;
            }
            finally
            {
                _scratchPausedWriters.Clear();
            }
        }

        private bool ResumeSessionWriters(QuicConnectionSession session, List<Action> writers)
        {
            _scratchPausedWriters.Clear();
            _scratchPausedWriters.AddRange(writers);
            writers.Clear();
            _pausedWriterCount -= _scratchPausedWriters.Count;
            session.NoteLoopPausedWriter(-_scratchPausedWriters.Count);
            try
            {
                for (int i = 0; i < _scratchPausedWriters.Count; i++)
                {
                    try
                    {
                        _scratchPausedWriters[i]();
                    }
                    catch (Exception)
                    {
                        // A paused writer that faults closes its own stream.
                    }
                }

                return _scratchPausedWriters.Count > 0;
            }
            finally
            {
                _scratchPausedWriters.Clear();
            }
        }

        private Tracked? FindOwned(QuicConnectionSession session)
        {
            lock (_owned)
            {
                for (int j = 0; j < _owned.Count; j++)
                {
                    if (ReferenceEquals(_owned[j].Session, session))
                    {
                        return _owned[j];
                    }
                }
            }

            return null;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private void FlushOwned(QuicConnectionSession session)
        {
            if (!IsCurrent)
            {
                return;
            }

            if (session.OneThreadLoop is OneThreadLoop owner && !ReferenceEquals(owner, this))
            {
                owner.QueuePendingFlush(session);
                return;
            }

            AssertOnLoop();
            NoteSendProgress(session);
            try
            {
                Task flush = session.FlushOnLoop();
                if (!flush.IsCompleted)
                {
                    // A send that cannot finish now must not park the loop. The continuation posts the rest back here.
                    flush.ContinueWith(
                        completed => Post(() => CompleteLoopFlush(session, completed)),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    if (!_pendingSends.Contains(session))
                    {
                        _pendingSends.Add(session);
                    }

                    ArmWritable();
                    return;
                }

                flush.GetAwaiter().GetResult();
                session.NotifyStreamSendRoom();
            }
            catch (Exception exception)
            {
                if (exception is SocketException)
                {
                    NotePendingSend(session);
                    DisarmWritableIfIdle();
                    return;
                }

                ContainFlushFault(session, exception);
                DisarmWritableIfIdle();
                return;
            }

            NotePendingSend(session);
            DisarmWritableIfIdle();
        }

        private void CompleteLoopFlush(QuicConnectionSession session, Task flush)
        {
            if (!IsCurrent)
            {
                try
                {
                    flush.GetAwaiter().GetResult();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    // The loop has exited, so there is no owned state to update; observing the result ends the fault cleanly.
                }

                return;
            }

            try
            {
                flush.GetAwaiter().GetResult();
                QueuePendingFlush(session);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (exception is SocketException)
                {
                    return;
                }

                ContainFlushFault(session, exception);
            }
        }

        private void ContainFlushFault(QuicConnectionSession session, Exception exception)
        {
            if (IsCurrent)
            {
                _pendingSends.Remove(session);
            }
            Tracked? owner = FindOwned(session);
            if (owner is null)
            {
                try
                {
                    session.CloseAfterFault(exception);
                }
                catch (Exception closeError) when (closeError is not OutOfMemoryException)
                {
                    // The connection is already leaving the loop, so a close failure changes nothing.
                }

                return;
            }

            ContainOwned(owner, exception);
        }

        private void ContainOwned(Tracked tracked, Exception exception)
        {
            _owner.Contain(tracked, exception);
            if (tracked.Removed || tracked.Session.IsClosed || tracked.Session.IsDisposed)
            {
                RemoveOwned(tracked);
            }
        }

        private void ArmWritable()
        {
            if (_epoll < 0 || _udp < 0)
            {
                return;
            }

            Interlocked.Increment(ref _epollCtl);
            _ = LinuxEpollNative.Control(
                _epoll,
                EpollCtlMod,
                _udp,
                (uint)(LinuxEpollNative.EpollIn | LinuxEpollNative.EpollOut),
                0);
            Volatile.Write(ref _udpOutArmed, 1);
        }

        private void DisarmWritableIfIdle()
        {
            if (Volatile.Read(ref _udpOutArmed) == 0 || _epoll < 0 || _udp < 0)
            {
                return;
            }

            if (_pendingSends.Count > 0)
            {
                return;
            }

            Interlocked.Increment(ref _epollCtl);
            _ = LinuxEpollNative.Control(
                _epoll,
                EpollCtlMod,
                _udp,
                (uint)LinuxEpollNative.EpollIn,
                0);
            Volatile.Write(ref _udpOutArmed, 0);
        }

        private void NotePendingSend(QuicConnectionSession session)
        {
            // The snapshot is published under the gate on every path that can stage or retire a packet, including
            // the flush that just ran. An off-loop writer posts another flush, so a brief stale false cannot strand
            // a send: the posted flush runs on the next turn.
            if (!session.HasPendingTransmitFast)
            {
                _pendingSends.Remove(session);
                return;
            }

            if (!_pendingSends.Contains(session))
            {
                _pendingSends.Add(session);
            }
        }

        private void FlushPendingSends()
        {
            if (_pendingSends.Count == 0)
            {
                return;
            }

            _scratchPendingSends.Clear();
            _scratchPendingSends.AddRange(_pendingSends);

            try
            {
                for (int i = 0; i < _scratchPendingSends.Count; i++)
                {
                    QuicConnectionSession session = _scratchPendingSends[i];
                    if (session.DisposedFast)
                    {
                        _pendingSends.Remove(session);
                        continue;
                    }

                    try
                    {
                        if (ThrowOnNextPendingFlushForTest)
                        {
                            ThrowOnNextPendingFlushForTest = false;
                            throw new InvalidOperationException("pending flush fault");
                        }

                        // An incomplete flush can leave stream bytes that are not yet a staged packet.
                        FlushOwned(session);

                        session.NotifyStreamSendRoom();
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        Tracked? owner = null;
                        lock (_owned)
                        {
                            for (int j = 0; j < _owned.Count; j++)
                            {
                                if (ReferenceEquals(_owned[j].Session, session))
                                {
                                    owner = _owned[j];
                                    break;
                                }
                            }
                        }

                        if (owner is not null)
                        {
                            ContainOwned(owner, exception);
                        }

                        _pendingSends.Remove(session);
                        FlushOtherOwned(session);
                    }
                }
            }
            finally
            {
                _scratchPendingSends.Clear();
            }
        }

        private void FlushOtherOwned(QuicConnectionSession failed)
        {
            var others = new List<QuicConnectionSession>();
            lock (_owned)
            {
                for (int i = 0; i < _owned.Count; i++)
                {
                    QuicConnectionSession candidate = _owned[i].Session;
                    if (!ReferenceEquals(candidate, failed) && !candidate.DisposedFast && !_pendingSends.Contains(candidate))
                    {
                        others.Add(candidate);
                    }
                }
            }

            for (int i = 0; i < others.Count; i++)
            {
                QuicConnectionSession candidate = others[i];
                if (candidate.DisposedFast)
                {
                    continue;
                }

                try
                {
                    FlushOwned(candidate);
                    candidate.NotifyStreamSendRoom();
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    Tracked? owner = FindOwned(candidate);
                    if (owner is not null)
                    {
                        ContainOwned(owner, exception);
                    }
                }
            }
        }

        private void RunTimeouts()
        {
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            long nowTicks = now.UtcTicks;
            if (Volatile.Read(ref _deadlineDirty) == 0
                && Volatile.Read(ref _cachedMin) > nowTicks
                && Volatile.Read(ref _cleanupDirty) == 0)
            {
                // Fast path: a clean, future deadline cache means no timer can be due. The gate is only needed when it changes.
                return;
            }

            lock (_deadlineGate)
            {
                Interlocked.Increment(ref _deadlineGateAcquires);
                if (Volatile.Read(ref _deadlineDirty) == 0 && Volatile.Read(ref _cachedMin) > nowTicks && Volatile.Read(ref _cleanupDirty) == 0)
                {
                    return;
                }
            }

            int seenCleanup = Volatile.Read(ref _cleanupDirty);
            _scratchOwned.Clear();
            lock (_owned)
            {
                _scratchOwned.AddRange(_owned);
            }

            // Clear only the notifications seen before the snapshot. A notify that raced in keeps the counter
            // non-zero, so the next turn runs another sweep instead of losing the cleanup.
            _ = Interlocked.CompareExchange(ref _cleanupDirty, 0, seenCleanup);

            try
            {
                for (int i = 0; i < _scratchOwned.Count; i++)
                {
                    Tracked tracked = _scratchOwned[i];
                    if (tracked.Session.DisposedFast || tracked.Removed)
                    {
                        RemoveOwned(tracked);
                        _owner.Forget(tracked.Key, tracked);
                        continue;
                    }

                    long due = tracked.Session.NextTimeoutTicksFast();
                    bool handshakeDue = !tracked.Connection.HandshakeCompleted && tracked.Deadline.UtcTicks <= nowTicks;
                    if ((due == 0 || due > nowTicks) && !handshakeDue)
                    {
                        continue;
                    }

                    try
                    {
                        Interlocked.Increment(ref _timeoutWalks);
                        tracked.Session.Timeout(now, out bool flush, out bool notify);
                        NoteSendProgress(tracked.Session);
                        if (flush)
                        {
                            MarkDirty(tracked.Session);
                        }

                        if (notify)
                        {
                            tracked.Session.NotifyStreams();
                        }

                        if (_owner.Expire(tracked))
                        {
                            MarkDirty(tracked.Session);
                            RemoveOwned(tracked);
                            _owner.Forget(tracked.Key, tracked);
                        }
                        else if (tracked.Session.IsClosed && !tracked.Connection.HandshakeCompleted)
                        {
                            tracked.Session.Dispose();
                            RemoveOwned(tracked);
                            _owner.Forget(tracked.Key, tracked);
                        }
                        else
                        {
                            if (tracked.Session.IdleTimedOut)
                            {
                                RemoveOwned(tracked);
                                _owner.Forget(tracked.Key, tracked);
                                continue;
                            }

                            _owner.Publish(tracked);
                        }
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        ContainOwned(tracked, exception);
                    }
                }
            }
            finally
            {
                _scratchOwned.Clear();
            }
        }

        private void FailLoop(int errno)
        {
            Trace.TraceError("The HTTP/3 one-thread loop stopped after epoll_wait errno " + errno.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
            Tracked[] snapshot;
            lock (_owned)
            {
                snapshot = _owned.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                CloseOwned(snapshot[i]);
            }

            int[] originFds = [.. _origins.Keys];
            for (int i = 0; i < originFds.Length; i++)
            {
                UnwatchOrigin(originFds[i]);
            }

            Interlocked.Exchange(ref _stop, 1);
            Volatile.Write(ref _owner._oneThreadFault, errno);
        }

        private void CloseOwned(Tracked tracked)
        {
            try
            {
                tracked.Session.Close(0);
            }
            catch (Exception)
            {
                // Closing one connection must not take the loop down.
            }

            try
            {
                tracked.Session.NotifyStreams();
            }
            catch (Exception)
            {
                // A connection being closed must still leave the owned set.
            }

            try
            {
                // The failing loop owns disposal now. Disposal is idempotent if the listener disposes the session again.
                tracked.Session.Dispose();
            }
            catch (Exception)
            {
                // Disposing one connection must not take the loop down.
            }

            _owner.Forget(tracked.Key, tracked);
            RemoveOwned(tracked);
        }
    }
}
