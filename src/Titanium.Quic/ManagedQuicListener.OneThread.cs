using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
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

    /// <summary>Test hook. True when this listener is running the one-thread loops.</summary>
    internal bool OneThreadActiveForTest => _oneThreadLoops is not null;

    /// <summary>Test hook. How many one-thread loops this listener started, or 0.</summary>
    internal int OneThreadLoopCountForTest => _oneThreadLoops?.Length ?? 0;

    /// <summary>Test hook. The loop that owns <paramref name="connection"/>, or null.</summary>
    internal static OneThreadLoop? LoopForTest(ManagedQuicConnection connection) =>
        connection.SessionForTest.OneThreadLoop as OneThreadLoop;

    /// <summary>Test hook. The loops this listener started, or an empty array.</summary>
    internal OneThreadLoop[] LoopsForTest => _oneThreadLoops ?? [];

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
    internal static bool ThrowOnNextFinishForTest;

    /// <summary>Test hook. The next pending-send flush throws so the walk cannot skip the following connection.</summary>
    internal static bool ThrowOnNextPendingFlushForTest;

    /// <summary>Test hook. The next epoll wait returns this errno instead of calling the kernel. Zero means off.</summary>
    internal static int FailNextEpollWaitErrnoForTest;

    /// <summary>Test hook. The last loop fault errno, or 0.</summary>
    internal int LastOneThreadFaultForTest => _oneThreadFault;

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
        H3OneThreadGate.LoopCount = loops.Length;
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

        H3OneThreadGate.LoopCount = 0;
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

    private static void DumpLoopCounts(OneThreadLoop[] loops)
    {
        string? path = Environment.GetEnvironmentVariable("TITANIUM_H3_LOOP_COUNTS");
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

    private static void WakeOneThreadLoop(Tracked tracked)
    {
        if (tracked.Loop is OneThreadLoop loop)
        {
            loop.Wake();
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
        private readonly ConcurrentQueue<Action> _resumes = new();
        private readonly ConcurrentQueue<TaskCompletionSource<bool>> _flushWaits = new();
        private readonly object _postGate = new();
        private readonly List<Tracked> _owned = [];
        private readonly List<QuicConnectionSession> _pendingSends = [];
        private readonly List<QuicConnectionSession> _dirty = [];
        private readonly List<(QuicConnectionSession Session, TaskCompletionSource<bool> Done)> _postedFlushes = [];
        private readonly List<Action> _pausedWriters = [];
        private readonly List<(Action<uint> Ready, uint Events)> _originReady = [];
        private readonly Dictionary<Tracked, int> _turnCount = new();
        private readonly Dictionary<int, Action<uint>> _origins = new();
        private readonly object _deadlineGate = new();
        private long _cachedMin = long.MaxValue;
        private Tracked? _minHolder;
        private int _deadlineDirty = 1;
        private readonly byte[] _events = new byte[LinuxEpollNative.WaitSlots * 16];
        private readonly TaskCompletionSource<bool> _running = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Thread? _thread;
        private int _epoll = -1;
        private int _wake = -1;
        private int _udp = -1;
        private int _stop;
        private int _exited;
        private int _posted;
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
        private int _sends;
        private int _postedTotal;
        private int _offThreadPosts;
        private bool _deferSends;
        private bool _moreUdp;
        private bool _workLeft;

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

        internal int SendCountForTest => Volatile.Read(ref _sends);

        internal int PostedTotalForTest => Volatile.Read(ref _postedTotal);

        internal int OffThreadPostsForTest => Volatile.Read(ref _offThreadPosts);

        /// <summary>True while this turn is staging writes. The owning loop flushes dirty sessions at the end.</summary>
        internal bool DeferSends => _deferSends;

        /// <summary>Records a session that must send or acknowledge at the end of this turn.</summary>
        internal void MarkDirty(QuicConnectionSession session)
        {
            if (session.TryMarkLoopDirty())
            {
                _dirty.Add(session);
            }
        }

        /// <summary>Registers a body writer that paused for send room. Resume is a direct call on this thread.</summary>
        internal void AddPausedWriter(Action resume)
        {
            ArgumentNullException.ThrowIfNull(resume);
            if (!_pausedWriters.Contains(resume))
            {
                _pausedWriters.Add(resume);
            }
        }

        /// <summary>Drops a paused writer that finished or failed.</summary>
        internal void RemovePausedWriter(Action resume) => _pausedWriters.Remove(resume);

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

            NoteDeadline(tracked, tracked.Session.NextTimeoutTicksFast());
            if (!tracked.Connection.HandshakeCompleted)
            {
                NoteDeadline(tracked, tracked.Deadline.UtcTicks);
            }
        }

        internal void NoteDeadline(Tracked tracked, long dueTicks)
        {
            lock (_deadlineGate)
            {
                if (dueTicks == 0 || (ReferenceEquals(_minHolder, tracked) && dueTicks > _cachedMin))
                {
                    _deadlineDirty = 1;
                    return;
                }

                if (dueTicks < _cachedMin)
                {
                    _cachedMin = dueTicks;
                    _minHolder = tracked;
                    _deadlineDirty = 0;
                }
            }
        }

        internal void Start()
        {
            if (!TryCreateDescriptors())
            {
                throw new InvalidOperationException("The one-thread loop could not create epoll, eventfd, or the socket watch.");
            }

            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "twp-h3-loop-" + _index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            _thread.Start();
            if (!_running.Task.Wait(TimeSpan.FromSeconds(5)) || Volatile.Read(ref _started) == 0)
            {
                Stop();
                throw new InvalidOperationException("The one-thread loop did not start.");
            }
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
            if (thread is not null && thread != Thread.CurrentThread)
            {
                thread.Join(TimeSpan.FromSeconds(5));
            }

            // The loop has left. Remaining posts run here, and only here, so a waiting writer cannot hang.
            lock (_postGate)
            {
                Interlocked.Exchange(ref _exited, 1);
                Monitor.PulseAll(_postGate);
            }

            DrainPosts();
            DrainCoalescedFlushes();
            FailFlushWaits();
            CloseDescriptors();
            _running.TrySetResult(true);
        }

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

        /// <summary>Runs work on the loop. Off-thread callers wake the loop without a counted post.</summary>
        internal void ResumeOnLoop(Action work)
        {
            ArgumentNullException.ThrowIfNull(work);
            if (IsCurrent)
            {
                work();
                return;
            }

            _resumes.Enqueue(work);
            Wake();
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
                    Monitor.Wait(_postGate);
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
                if (session.TryMarkLoopFlushPending())
                {
                    Wake();
                }

                return default;
            }

            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _flushWaits.Enqueue(done);
            ResumeOnLoop(() =>
            {
                _postedFlushes.Add((session, done));
                MarkDirty(session);
            });
            return new ValueTask(done.Task);
        }

        internal void FlushPosted(QuicConnectionSession session) => MarkDirty(session);

        private void FinishPostedFlushes()
        {
            if (_postedFlushes.Count == 0)
            {
                return;
            }

            int kept = 0;
            for (int i = 0; i < _postedFlushes.Count; i++)
            {
                (QuicConnectionSession session, TaskCompletionSource<bool> done) = _postedFlushes[i];
                if (session.IsDisposed)
                {
                    done.TrySetException(new ObjectDisposedException(nameof(QuicConnectionSession)));
                    continue;
                }

                if (session.LoopFlushIncomplete)
                {
                    _postedFlushes[kept++] = _postedFlushes[i];
                    continue;
                }

                done.TrySetResult(true);
            }

            if (kept == 0)
            {
                _postedFlushes.Clear();
            }
            else if (kept < _postedFlushes.Count)
            {
                _postedFlushes.RemoveRange(kept, _postedFlushes.Count - kept);
            }
        }

        internal void Wake()
        {
            if (IsCurrent)
            {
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
            unsafe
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
                    if (!_posts.IsEmpty || !_resumes.IsEmpty || _workLeft)
                    {
                        timeout = 0;
                    }

                    Volatile.Write(ref _lastWaitTimeoutMs, timeout);
                    int count;
                    long waitStarted = Stopwatch.GetTimestamp();
                    unsafe
                    {
                        fixed (byte* pointer = _events)
                        {
                            count = LinuxEpollNative.EpollWait(_epoll, pointer, LinuxEpollNative.WaitSlots, timeout);
                        }
                    }

                    Interlocked.Increment(ref _epollWaits);
                    Interlocked.Add(ref _epollWaitTicks, Stopwatch.GetElapsedTime(waitStarted).Ticks);

                    int forced = Interlocked.Exchange(ref FailNextEpollWaitErrnoForTest, 0);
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

                    DrainWake();
                    Volatile.Write(ref _wakePending, 0);
                    _deferSends = true;
                    _workLeft = false;
                    _moreUdp = false;
                    DrainPosts();
                    DrainResumes();
                    DrainCoalescedFlushes();
                    bool udpReady = count == 0;
                    _originReady.Clear();
                    for (int i = 0; i < count; i++)
                    {
                        uint events;
                        ulong data;
                        unsafe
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
                    FinishPostedFlushes();
                    for (int again = 0; again < OneThreadFlushAgainLimit; again++)
                    {
                        if (!ResumePausedWriters())
                        {
                            break;
                        }

                        FlushDirty();
                        FinishPostedFlushes();
                    }

                    for (int again = 0; again < OneThreadFlushAgainLimit; again++)
                    {
                        DrainPosts();
                        DrainResumes();
                        DrainCoalescedFlushes();
                        if (_posts.IsEmpty && _resumes.IsEmpty && _dirty.Count == 0)
                        {
                            break;
                        }

                        FlushDirty();
                        FlushPendingSends();
                        FinishPostedFlushes();
                    }

                    DisarmWritableIfIdle();
                    _deferSends = false;
                    Volatile.Write(ref _sends, LinuxUdp.ThreadSendCount);
                    _workLeft = _moreUdp || !_posts.IsEmpty || !_resumes.IsEmpty || _dirty.Count > 0;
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
                H3OneThreadGate.OnLoop = false;
                H3OneThreadGate.CurrentLoop = null;
            }
        }

        private int TimeoutMs()
        {
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            long earliest = EarliestDeadline();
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
                if (_deadlineDirty == 0)
                {
                    return _cachedMin;
                }
            }

            long earliest = long.MaxValue;
            Tracked? holder = null;
            lock (_owned)
            {
                for (int i = 0; i < _owned.Count; i++)
                {
                    Tracked tracked = _owned[i];
                    if (tracked.Removed || tracked.Session.IsDisposed || tracked.Session.FastClosed)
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

            lock (_deadlineGate)
            {
                _cachedMin = earliest;
                _minHolder = holder;
                _deadlineDirty = 0;
                return _cachedMin;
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
            unsafe
            {
                _ = LinuxEpollNative.Read(wake, (byte*)&value, 8);
            }
        }

        private void DrainPosts()
        {
            while (_posts.TryDequeue(out Action? work))
            {
                Interlocked.Decrement(ref _posted);
                lock (_postGate)
                {
                    Monitor.PulseAll(_postGate);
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

        private void DrainResumes()
        {
            while (_resumes.TryDequeue(out Action? work))
            {
                try
                {
                    work();
                }
                catch (Exception)
                {
                    // A resumed callback that faults must not take the loop down.
                }
            }
        }

        private void FailPostedFlushes(QuicConnectionSession session, Exception error)
        {
            for (int i = _postedFlushes.Count - 1; i >= 0; i--)
            {
                if (!ReferenceEquals(_postedFlushes[i].Session, session))
                {
                    continue;
                }

                _postedFlushes[i].Done.TrySetException(error);
                _postedFlushes.RemoveAt(i);
            }
        }

        private void FailFlushWaits()
        {
            while (_flushWaits.TryDequeue(out TaskCompletionSource<bool>? done))
            {
                done.TrySetException(new ObjectDisposedException(nameof(OneThreadLoop)));
            }

            for (int i = 0; i < _postedFlushes.Count; i++)
            {
                _postedFlushes[i].Done.TrySetException(new ObjectDisposedException(nameof(OneThreadLoop)));
            }

            _postedFlushes.Clear();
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

            Tracked[] snapshot;
            lock (_owned)
            {
                snapshot = _owned.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                QuicConnectionSession session = snapshot[i].Session;
                if (!session.LoopFlushPending || session.IsDisposed)
                {
                    continue;
                }

                session.ClearLoopFlushPending();
                MarkDirty(session);
            }
        }

        private void DrainUdp()
        {
            if (_shard.Transport is not UdpSocketTransport udp)
            {
                return;
            }

            _turnCount.Clear();
            int taken = 0;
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
                        AcceptOne(udp.QueuedDatagram(i), udp.QueuedRemote(i));
                    }
                }
                finally
                {
                    udp.ReleaseQueued();
                }
            }

            if (taken >= OneThreadDatagramsPerTurn)
            {
                _moreUdp = true;
            }

            foreach (Tracked tracked in _turnCount.Keys)
            {
                FinishOnLoop(tracked);
                // HTTP asks for an inline accept so the request starts on this loop. A raw
                // connection resumes asynchronously, so one blocked accept cannot stall the shard.
                tracked.Session.FlushPeerAccept(resumeInline: tracked.Session.KeepPeerAcceptOnLoop);
            }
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

            _turnCount.TryGetValue(tracked, out int seen);
            _turnCount[tracked] = seen + 1;
        }

        private void FinishOnLoop(Tracked tracked)
        {
            AssertOnLoop();
            try
            {
                if (ThrowOnNextFinishForTest)
                {
                    ThrowOnNextFinishForTest = false;
                    throw new InvalidOperationException("test fault");
                }

                tracked.Session.ReleaseAcknowledgement();
                tracked.Session.CollectAcknowledgedSends();
                tracked.Session.NotifyStreams();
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
            catch (Exception)
            {
                CloseOwned(tracked);
            }
        }

        private void FlushDirty()
        {
            if (_dirty.Count == 0)
            {
                return;
            }

            QuicConnectionSession[] snapshot = _dirty.ToArray();
            _dirty.Clear();
            for (int i = 0; i < snapshot.Length; i++)
            {
                QuicConnectionSession session = snapshot[i];
                session.ClearLoopDirty();
                if (session.IsDisposed)
                {
                    continue;
                }

                // An incomplete send already owns this session. Retrying now would start a second flush
                // before the first one finishes, and a waiting writer would observe the wrong completion.
                if (session.LoopFlushInFlight)
                {
                    continue;
                }

                try
                {
                    session.ReleaseAcknowledgement();
                    FlushOwned(session);
                }
                catch (Exception)
                {
                    Tracked? owner = FindOwned(session);
                    if (owner is not null)
                    {
                        CloseOwned(owner);
                    }
                }
            }
        }

        private bool ResumePausedWriters()
        {
            if (_pausedWriters.Count == 0)
            {
                return false;
            }

            Action[] snapshot = _pausedWriters.ToArray();
            _pausedWriters.Clear();
            int dirtyBefore = _dirty.Count;
            for (int i = 0; i < snapshot.Length; i++)
            {
                try
                {
                    snapshot[i]();
                }
                catch (Exception)
                {
                    // A paused writer that faults closes its own stream.
                }
            }

            return _dirty.Count > dirtyBefore || _pausedWriters.Count < snapshot.Length;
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

        private void FlushOwned(QuicConnectionSession session)
        {
            AssertOnLoop();
            Task flush = session.FlushOnLoop();
            if (!flush.IsCompleted)
            {
                // A send that cannot finish now must not park the loop. The continuation posts the rest back here.
                flush.ContinueWith(
                    _ =>
                    {
                        session.ClearLoopFlushInFlight();
                        session.TryMarkLoopFlushPending();
                        Wake();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                session.MarkLoopFlushIncomplete();
                session.MarkLoopFlushInFlight();
                if (!_pendingSends.Contains(session))
                {
                    _pendingSends.Add(session);
                }

                ArmWritable();
                return;
            }

            try
            {
                flush.GetAwaiter().GetResult();
                session.ClearLoopFlushIncomplete();
                session.ClearLoopFlushInFlight();
                session.NotifyStreamSendRoom();
            }
            catch (Exception error)
            {
                FailPostedFlushes(session, error);
            }

            NotePendingSend(session);
            Volatile.Write(ref _sends, LinuxUdp.ThreadSendCount);
            DisarmWritableIfIdle();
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

            lock (_owned)
            {
                if (_pendingSends.Count > 0)
                {
                    return;
                }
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
            if (!session.HasPendingTransmit)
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
            QuicConnectionSession[] snapshot;
            lock (_owned)
            {
                snapshot = _pendingSends.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                QuicConnectionSession session = snapshot[i];
                if (session.IsDisposed)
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

                    // Retry staged packets or a waiting coalesced flush.
                    // An in-flight incomplete send stays on the list until its continuation posts the retry.
                    // Bytes already sent and waiting for ACK are not a reason to send again.
                    if (session.LoopFlushInFlight)
                    {
                        continue;
                    }

                    if (!session.HasPendingTransmit && !session.LoopFlushPending && !session.LoopFlushIncomplete)
                    {
                        _pendingSends.Remove(session);
                        continue;
                    }

                    FlushOwned(session);

                    session.NotifyStreamSendRoom();
                }
                catch (Exception)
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
                        CloseOwned(owner);
                    }

                    _pendingSends.Remove(session);
                }
            }
        }

        private void RunTimeouts()
        {
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            long nowTicks = now.UtcTicks;
            Tracked[] snapshot;
            lock (_owned)
            {
                snapshot = _owned.ToArray();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                Tracked tracked = snapshot[i];
                if (tracked.Session.IsDisposed || tracked.Removed)
                {
                    lock (_owned)
                    {
                        _owned.Remove(tracked);
                    }

                    DirtyDeadline(tracked);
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
                        lock (_owned)
                        {
                            _owned.Remove(tracked);
                        }

                        DirtyDeadline(tracked);
                        _owner.Forget(tracked.Key, tracked);
                    }
                    else
                    {
                        _owner.Publish(tracked);
                    }
                }
                catch (Exception)
                {
                    CloseOwned(tracked);
                }
            }
        }

        private void FailLoop(int errno)
        {
            Volatile.Write(ref _owner._oneThreadFault, errno);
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
        }

        private void CloseOwned(Tracked tracked)
        {
            try
            {
                // Close the connection. The listener still owns disposal, so a later DisposeAsync is not a double free.
                tracked.Session.Close(0);
            }
            catch (Exception)
            {
                // Closing one connection must not take the loop down.
            }

            lock (_owned)
            {
                _owned.Remove(tracked);
            }

            DirtyDeadline(tracked);
        }

        private void DirtyDeadline(Tracked tracked)
        {
            bool empty;
            lock (_owned)
            {
                empty = _owned.Count == 0;
            }

            lock (_deadlineGate)
            {
                if (empty || ReferenceEquals(_minHolder, tracked))
                {
                    _deadlineDirty = 1;
                }
            }
        }
    }
}
