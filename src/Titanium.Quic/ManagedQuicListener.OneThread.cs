using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

public sealed partial class ManagedQuicListener
{
    /// <summary>Throwaway hook: HTTP/3 work after a connection's datagrams are handled on its loop.</summary>
    internal static Action<ManagedQuicConnection>? OneThreadAfterConnection;

    /// <summary>Throwaway hook: return live loop buffers before the loops stop.</summary>
    internal static Action? OneThreadBeforeStop;

    private static readonly ConcurrentDictionary<ManagedQuicConnection, OneThreadLoop> ConnectionLoops = new();

    private static readonly ConcurrentDictionary<ManagedQuicConnection, Tracked> ConnectionTracked = new();

    private OneThreadLoop[]? _oneThreadLoops;

    private void StartOneThreadLoops()
    {
        _oneThreadLoops = new OneThreadLoop[_shards.Length];
        for (int i = 0; i < _shards.Length; i++)
        {
            _shards[i].Index = i;
            var loop = new OneThreadLoop(this, _shards[i], i);
            _shards[i].OneThread = loop;
            _oneThreadLoops[i] = loop;
            loop.Start();
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => DumpOneThreadStats();
    }

    internal static bool TryGetLoop(ManagedQuicConnection connection, out OneThreadLoop? loop) =>
        ConnectionLoops.TryGetValue(connection, out loop);

    internal static void BindConnection(ManagedQuicConnection connection, OneThreadLoop loop) =>
        ConnectionLoops[connection] = loop;

    internal void DumpOneThreadStats()
    {
        if (_oneThreadLoops is null)
        {
            return;
        }

        for (int i = 0; i < _oneThreadLoops.Length; i++)
        {
            _oneThreadLoops[i]?.Dump();
        }
    }

    internal void StopOneThreadLoops()
    {
        if (_oneThreadLoops is null)
        {
            return;
        }

        OneThreadBeforeStop?.Invoke();

        for (int i = 0; i < _oneThreadLoops.Length; i++)
        {
            _oneThreadLoops[i]?.Stop();
        }

        DumpOneThreadStats();
    }

    /// <summary>One dedicated loop: UDP, QUIC, and origin descriptors on the same epoll.</summary>
    internal sealed unsafe class OneThreadLoop
    {
        private readonly ManagedQuicListener _owner;
        private readonly UdpShard _shard;
        private readonly int _index;
        private readonly Dictionary<int, FdReg> _fds = new();
        private readonly ConcurrentQueue<Action> _posts = new();
        private readonly List<Tracked> _owned = [];
        private readonly List<Tracked> _touched = new(4);
        private readonly byte[] _events = new byte[LinuxEpollNative.WaitSlots * 16];
        private Thread? _thread;
        private int _epoll = -1;
        private int _wake = -1;
        private int _udp = -1;
        private int _stop;
        private int _generation;
        private long _busyTicks;
        private long _waitTicks;
        private long _requests;
        private long _waits;
        private long _recvs;
        private long _sends;
        private long _dials;
        private int _clients;
        private int _origins;
        private int _idleOrigins;
        private int _openOrigins;
        private int _listedRequests;
        private int _zombies;
        private int _liveConns;
        private int _reserved;
        private int _placed;
        private long _posted;
        private long _placedRecvs;
        private long _lastDumpTicks;
        private long _ctlAdd;
        private long _ctlMod;
        private long _ctlDel;
        private long _wakeWrites;
        private long _postsSelf;
        private long _postsOther;
        private long _regWake;
        private long _ctlAttach;
        private long _ctlWriteBlock;
        private long _ctlWriteDone;
        private long _ctlPauseWrite;
        private long _ctlResumeWrite;
        private long _ctlPauseFlush;
        private long _ctlResumeFlush;
        private long _ctlRelease;
        private long _postStart;
        private long _postPump;
        private long _postDial;
        private long _postWriteDone;
        private long _postReadDone;
        private long _postUni;
        private long _sendsAtTurn;
        private long _sendsInTurns;
        private long _turnsWithSend;
        private int _wakePending;

        internal OneThreadLoop(ManagedQuicListener owner, UdpShard shard, int index)
        {
            _owner = owner;
            _shard = shard;
            _index = index;
        }

        internal int Index => _index;

        internal int LiveConnections => Volatile.Read(ref _liveConns) + Volatile.Read(ref _reserved);

        internal void ReserveConnection() => Interlocked.Increment(ref _reserved);

        internal void AddOwned(Tracked tracked)
        {
            if (!_owned.Contains(tracked))
            {
                _owned.Add(tracked);
                Interlocked.Increment(ref _liveConns);
                if (Volatile.Read(ref _reserved) > 0)
                {
                    Interlocked.Decrement(ref _reserved);
                }
            }
        }

        internal void RemoveOwned(Tracked tracked)
        {
            if (_owned.Remove(tracked))
            {
                Interlocked.Decrement(ref _liveConns);
            }
        }

        internal void NotePlaced() => Interlocked.Increment(ref _placed);

        internal void NoteUnplaced() => Interlocked.Decrement(ref _placed);

        internal void NotePosted() => Interlocked.Increment(ref _posted);

        internal void OpenPlacedIfNeeded(Tracked? tracked)
        {
            if (tracked is not null)
            {
                _owner.OpenPlacedSocket(tracked, this);
            }
        }

        internal void NoteClient() => Interlocked.Increment(ref _clients);

        internal void NoteRequest() => Interlocked.Increment(ref _requests);

        internal void NoteOrigin(int delta) => Interlocked.Add(ref _origins, delta);

        internal void NoteDial() => Interlocked.Increment(ref _dials);

        internal void NoteRecv() => Interlocked.Increment(ref _recvs);

        internal void NoteSend() => Interlocked.Increment(ref _sends);

        internal void NoteCtlAttach() => Interlocked.Increment(ref _ctlAttach);

        internal void NoteCtlWriteBlock() => Interlocked.Increment(ref _ctlWriteBlock);

        internal void NoteCtlWriteDone() => Interlocked.Increment(ref _ctlWriteDone);

        internal void NoteCtlPauseWrite() => Interlocked.Increment(ref _ctlPauseWrite);

        internal void NoteCtlResumeWrite() => Interlocked.Increment(ref _ctlResumeWrite);

        internal void NoteCtlPauseFlush() => Interlocked.Increment(ref _ctlPauseFlush);

        internal void NoteCtlResumeFlush() => Interlocked.Increment(ref _ctlResumeFlush);

        internal void NoteCtlRelease() => Interlocked.Increment(ref _ctlRelease);

        internal void NotePostStart() => Interlocked.Increment(ref _postStart);

        internal void NotePostPump() => Interlocked.Increment(ref _postPump);

        internal void NotePostDial() => Interlocked.Increment(ref _postDial);

        internal void NotePostWriteDone() => Interlocked.Increment(ref _postWriteDone);

        internal void NotePostReadDone() => Interlocked.Increment(ref _postReadDone);

        internal void NotePostUni() => Interlocked.Increment(ref _postUni);

        internal void SetHttpStats(int openOrigins, int idleOrigins, int listed, int zombies)
        {
            _openOrigins = openOrigins;
            _idleOrigins = idleOrigins;
            _listedRequests = listed;
            _zombies = zombies;
        }

        internal void AssertOnLoop()
        {
            if (!H3OneThreadGate.Enabled)
            {
                return;
            }

            if (!H3OneThreadGate.OnLoop || !ReferenceEquals(H3OneThreadGate.CurrentLoop, this))
            {
                throw new InvalidOperationException("HTTP/3 one-thread request ran off its loop.");
            }

            Debug.Assert(H3OneThreadGate.OnLoop && ReferenceEquals(H3OneThreadGate.CurrentLoop, this));
        }

        internal void Start()
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "twp-h3-loop-" + _index,
            };
            _thread.Start();
        }

        internal void Stop()
        {
            Interlocked.Exchange(ref _stop, 1);
            Wake();
            _thread?.Join(2000);
        }

        internal void Post(Action work)
        {
            if (H3OneThreadGate.OnLoop && ReferenceEquals(H3OneThreadGate.CurrentLoop, this))
            {
                Interlocked.Increment(ref _postsSelf);
            }
            else
            {
                Interlocked.Increment(ref _postsOther);
            }

            _posts.Enqueue(work);
            if (H3OneThreadGate.StickyEnabled
                && H3OneThreadGate.OnLoop
                && ReferenceEquals(H3OneThreadGate.CurrentLoop, this))
            {
                return;
            }

            Wake();
        }

        internal bool IsRegistered(int fd) => _fds.ContainsKey(fd);

        internal void SetHandler(int fd, Action<uint> handler)
        {
            if (_fds.TryGetValue(fd, out FdReg? reg))
            {
                reg.Handler = handler;
            }
        }

        internal void Register(int fd, Action<uint> handler)
        {
            int gen = ++_generation;
            _fds[fd] = new FdReg(gen, handler);
            uint ev = OriginEvents(read: true, write: false);
            if (_epoll >= 0)
            {
                int added = LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, fd, ev, Pack(fd, gen));
                if (added != 0)
                {
                    Interlocked.Increment(ref _ctlMod);
                    _ = LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlMod, fd, ev, Pack(fd, gen));
                }
                else
                {
                    Interlocked.Increment(ref _ctlAdd);
                }
            }

            if (!H3OneThreadGate.StickyEnabled)
            {
                Interlocked.Increment(ref _regWake);
                Wake();
            }
        }

        internal void Modify(int fd, bool read, bool write)
        {
            if (_epoll < 0 || !_fds.TryGetValue(fd, out FdReg? reg))
            {
                return;
            }

            uint ev = OriginEvents(read, write);
            Interlocked.Increment(ref _ctlMod);
            _ = LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlMod, fd, ev, Pack(fd, reg.Generation));
        }

        private static uint OriginEvents(bool read, bool write)
        {
            uint ev = 0;
            if (read)
            {
                ev |= (uint)LinuxEpollNative.EpollIn;
            }

            if (write)
            {
                ev |= (uint)LinuxEpollNative.EpollOut;
            }

            if (H3OneThreadGate.StickyEnabled)
            {
                ev |= LinuxEpollNative.EpollEt | (uint)LinuxEpollNative.EpollRdHup;
            }

            return ev;
        }

        internal void Unregister(int fd)
        {
            _fds.Remove(fd);
            if (_epoll >= 0)
            {
                Interlocked.Increment(ref _ctlDel);
                _ = LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlDel, fd, 0, 0);
            }
        }

        internal void Dump()
        {
            double busyMs = _busyTicks * 1000.0 / Stopwatch.Frequency;
            double waitMs = _waitTicks * 1000.0 / Stopwatch.Frequency;
            string line =
                "h3-one-thread loop=" + _index
                + " id=" + GetHashCode().ToString(CultureInfo.InvariantCulture)
                + " conns=" + Volatile.Read(ref _liveConns)
                + " open_req=" + _listedRequests
                + " origin_socks=" + _openOrigins
                + " placed=" + Volatile.Read(ref _placed)
                + " posted=" + Interlocked.Read(ref _posted)
                + " placed_recvs=" + Interlocked.Read(ref _placedRecvs)
                + " clients=" + Volatile.Read(ref _clients)
                + " requests=" + Interlocked.Read(ref _requests)
                + " origins=" + Volatile.Read(ref _origins)
                + " open_origins=" + _openOrigins
                + " idle_origins=" + _idleOrigins
                + " dials=" + Interlocked.Read(ref _dials)
                + " listed=" + _listedRequests
                + " zombies=" + _zombies
                + " waits=" + Interlocked.Read(ref _waits)
                + " recvs=" + Interlocked.Read(ref _recvs)
                + " sends=" + Interlocked.Read(ref _sends)
                + " busy_ms=" + busyMs.ToString("0.0", CultureInfo.InvariantCulture)
                + " wait_ms=" + waitMs.ToString("0.0", CultureInfo.InvariantCulture)
                + " ctl_add=" + Interlocked.Read(ref _ctlAdd)
                + " ctl_mod=" + Interlocked.Read(ref _ctlMod)
                + " ctl_del=" + Interlocked.Read(ref _ctlDel)
                + " wake=" + Interlocked.Read(ref _wakeWrites)
                + " posts_self=" + Interlocked.Read(ref _postsSelf)
                + " posts_other=" + Interlocked.Read(ref _postsOther)
                + " reg_wake=" + Interlocked.Read(ref _regWake)
                + " ctl_attach=" + Interlocked.Read(ref _ctlAttach)
                + " ctl_wblock=" + Interlocked.Read(ref _ctlWriteBlock)
                + " ctl_wdone=" + Interlocked.Read(ref _ctlWriteDone)
                + " ctl_pw=" + Interlocked.Read(ref _ctlPauseWrite)
                + " ctl_rw=" + Interlocked.Read(ref _ctlResumeWrite)
                + " ctl_pf=" + Interlocked.Read(ref _ctlPauseFlush)
                + " ctl_rf=" + Interlocked.Read(ref _ctlResumeFlush)
                + " ctl_rel=" + Interlocked.Read(ref _ctlRelease)
                + " post_start=" + Interlocked.Read(ref _postStart)
                + " post_pump=" + Interlocked.Read(ref _postPump)
                + " post_dial=" + Interlocked.Read(ref _postDial)
                + " post_wdone=" + Interlocked.Read(ref _postWriteDone)
                + " post_rdone=" + Interlocked.Read(ref _postReadDone)
                + " post_uni=" + Interlocked.Read(ref _postUni)
                + " sends_in_turns=" + Interlocked.Read(ref _sendsInTurns)
                + " turns_send=" + Interlocked.Read(ref _turnsWithSend);
            Console.Error.WriteLine(line);
            try
            {
                File.WriteAllText(
                    "/tmp/h3-one-thread-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
                    + "-" + _index.ToString(CultureInfo.InvariantCulture)
                    + "-" + GetHashCode().ToString(CultureInfo.InvariantCulture) + ".txt",
                    line + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }

        private static ulong Pack(int fd, int generation) => (uint)fd | ((ulong)(uint)generation << 32);

        private void Wake()
        {
            if (_wake < 0)
            {
                return;
            }

            if (H3OneThreadGate.StickyEnabled
                && Interlocked.Exchange(ref _wakePending, 1) != 0)
            {
                return;
            }

            ulong one = 1;
            Interlocked.Increment(ref _wakeWrites);
            _ = LinuxEpollNative.Write(_wake, (byte*)&one, 8);
        }

        private void Run()
        {
            H3OneThreadGate.OnLoop = true;
            H3OneThreadGate.LoopIndex = _index;
            H3OneThreadGate.CurrentLoop = this;
            try
            {
                if (_shard.Transport is not UdpSocketTransport udp)
                {
                    return;
                }

                udp.Socket.Blocking = false;
                _udp = (int)udp.Socket.Handle;
                _epoll = LinuxEpollNative.EpollCreate(LinuxEpollNative.EpollCloExec);
                _wake = LinuxEpollNative.EventFd(0, LinuxEpollNative.EfdNonBlock | LinuxEpollNative.EfdCloExec);
                _ = LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, _udp, LinuxEpollNative.EpollIn, 0);
                _ = LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, _wake, LinuxEpollNative.EpollIn, 1);
                _lastDumpTicks = Stopwatch.GetTimestamp();

                while (Volatile.Read(ref _stop) == 0 && !_owner._stop.IsCancellationRequested)
                {
                    if (H3OneThreadGate.StickyEnabled)
                    {
                        DrainPosts();
                    }

                    int timeout = TimeoutMs();
                    if (H3OneThreadGate.StickyEnabled && !_posts.IsEmpty)
                    {
                        timeout = 0;
                    }

                    long waitStart = Stopwatch.GetTimestamp();
                    int count;
                    fixed (byte* pointer = _events)
                    {
                        count = LinuxEpollNative.EpollWait(_epoll, pointer, LinuxEpollNative.WaitSlots, timeout);
                    }

                    Interlocked.Increment(ref _waits);
                    Interlocked.Add(ref _waitTicks, Stopwatch.GetTimestamp() - waitStart);
                    if (count < 0)
                    {
                        continue;
                    }

                    long busyStart = Stopwatch.GetTimestamp();
                    try
                    {
                        DrainWake();
                        if (H3OneThreadGate.StickyEnabled)
                        {
                            Volatile.Write(ref _wakePending, 0);
                        }

                        DrainPosts();
                        bool udpReady = count == 0;
                        for (int i = 0; i < count; i++)
                        {
                            uint events;
                            ulong data;
                            fixed (byte* pointer = _events)
                            {
                                byte* slot = pointer + (i * LinuxEpollNative.EventStride);
                                events = LinuxEpollNative.ReadEvents(slot);
                                data = LinuxEpollNative.ReadData(slot);
                            }

                            if (data == 0)
                            {
                                udpReady = true;
                            }
                            else if (data != 1)
                            {
                                DispatchFd(data, events);
                            }
                        }

                        if (udpReady)
                        {
                            DrainUdp();
                        }

                        if (H3OneThreadGate.PlaceEnabled)
                        {
                            DrainAllPlaced();
                        }

                        RunTimeouts();
                        if (H3OneThreadGate.StickyEnabled)
                        {
                            DrainPosts();
                        }

                        MaybeDump();
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("h3-one-thread loop=" + _index + " turn: " + ex);
                        try { File.AppendAllText("/tmp/h3-loop-crash.txt", "loop=" + _index + " turn: " + ex + Environment.NewLine); } catch (IOException) { }
                    }

                    Interlocked.Add(ref _busyTicks, Stopwatch.GetTimestamp() - busyStart);
                    long sendsNow = Interlocked.Read(ref _sends);
                    long sendsDelta = sendsNow - _sendsAtTurn;
                    if (sendsDelta > 0)
                    {
                        Interlocked.Increment(ref _turnsWithSend);
                        Interlocked.Add(ref _sendsInTurns, sendsDelta);
                    }

                    _sendsAtTurn = sendsNow;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("h3-one-thread loop=" + _index + " crash: " + ex);
                try { File.AppendAllText("/tmp/h3-loop-crash.txt", "loop=" + _index + " crash: " + ex + Environment.NewLine); } catch (IOException) { }
            }
            finally
            {
                Dump();
                H3OneThreadGate.OnLoop = false;
                H3OneThreadGate.CurrentLoop = null;
                if (_wake >= 0)
                {
                    _ = LinuxEpollNative.Close(_wake);
                }

                if (_epoll >= 0)
                {
                    _ = LinuxEpollNative.Close(_epoll);
                }
            }
        }

        private void DispatchFd(ulong data, uint events)
        {
            int fd = (int)(data & 0xffffffff);
            int gen = (int)(data >> 32);
            if (_fds.TryGetValue(fd, out FdReg? reg) && reg.Generation == gen)
            {
                reg.Handler(events);
            }
        }

        private int TimeoutMs()
        {
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            long earliest = long.MaxValue;
            for (int i = 0; i < _owned.Count; i++)
            {
                Tracked tracked = _owned[i];
                if (tracked.Removed || tracked.Session.IsDisposed)
                {
                    continue;
                }

                long due = tracked.Session.NextTimeoutTicksFast();
                if (due != 0 && due < earliest)
                {
                    earliest = due;
                }

                if (!tracked.Connection.HandshakeCompleted)
                {
                    long deadline = tracked.Deadline.UtcTicks;
                    if (deadline < earliest)
                    {
                        earliest = deadline;
                    }
                }
            }

            long dumpDue = _lastDumpTicks + (2 * Stopwatch.Frequency);
            long nowTicks = Stopwatch.GetTimestamp();
            int dumpMs = dumpDue <= nowTicks ? 1 : Math.Max(1, (int)((dumpDue - nowTicks) * 1000 / Stopwatch.Frequency));

            if (earliest == long.MaxValue)
            {
                return dumpMs;
            }

            long delayTicks = earliest - now.UtcTicks;
            if (delayTicks <= 0)
            {
                return 1;
            }

            int ms = (int)Math.Min(int.MaxValue, Math.Max(1, delayTicks / TimeSpan.TicksPerMillisecond));
            return Math.Min(ms, dumpMs);
        }

        private void MaybeDump()
        {
            long now = Stopwatch.GetTimestamp();
            if (now - _lastDumpTicks < 2 * Stopwatch.Frequency)
            {
                return;
            }

            _lastDumpTicks = now;
            Dump();
        }

        private void DrainWake()
        {
            if (_wake < 0)
            {
                return;
            }

            ulong value = 0;
            while (LinuxEpollNative.Read(_wake, (byte*)&value, 8) == 8)
            {
            }
        }

        private void DrainPosts()
        {
            while (_posts.TryDequeue(out Action? work))
            {
                try
                {
                    work();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("h3-one-thread loop=" + _index + " post: " + ex);
                    try { File.AppendAllText("/tmp/h3-loop-crash.txt", "loop=" + _index + " post: " + ex + Environment.NewLine); } catch (IOException) { }
                }
            }
        }

        private void DrainUdp()
        {
            if (_shard.Transport is not UdpSocketTransport udp)
            {
                return;
            }

            int taken = 0;
            while (taken < 32)
            {
                int queued = ((IUdpPacketTransport)udp).ReceiveQueued(32 - taken);
                if (queued <= 0)
                {
                    break;
                }

                taken += queued;
                NoteRecv();

                try
                {
                    _touched.Clear();
                    for (int i = 0; i < queued; i++)
                    {
                        ReadOnlySpan<byte> datagram = ((IUdpPacketTransport)udp).QueuedDatagram(i);
                        IPEndPoint remote = ((IUdpPacketTransport)udp).QueuedRemote(i);
                        if (TryForward(datagram, remote))
                        {
                            continue;
                        }

                        Tracked? accepted = ValueTaskAccept(datagram, remote, _touched);
                        OneThreadLoop? acceptedHome = accepted?.HomeLoop;
                        if (accepted is not null
                            && acceptedHome is not null
                            && !ReferenceEquals(acceptedHome, this))
                        {
                            byte[] copy = datagram.ToArray();
                            IPEndPoint peer = new(remote.Address, remote.Port);
                            Tracked captured = accepted;
                            NotePosted();
                            acceptedHome.Post(() => acceptedHome.AcceptPosted(captured, copy, peer));
                        }
                    }

                    for (int i = 0; i < _touched.Count; i++)
                    {
                        Tracked tracked = _touched[i];
                        OneThreadLoop? home = tracked.HomeLoop;
                        if (home is not null && !ReferenceEquals(home, this))
                        {
                            home.Post(() =>
                            {
                                _ = _owner.CompleteAsync(tracked);
                                OneThreadAfterConnection?.Invoke(tracked.Connection);
                            });
                            continue;
                        }

                        _ = _owner.CompleteAsync(tracked);
                        BindConnection(tracked.Connection, this);
                        AddOwned(tracked);
                        OneThreadAfterConnection?.Invoke(tracked.Connection);
                    }
                }
                finally
                {
                    ((IUdpPacketTransport)udp).ReleaseQueued();
                }
            }
        }

        private bool TryForward(ReadOnlySpan<byte> datagram, IPEndPoint remote)
        {
            if (!H3OneThreadGate.PlaceEnabled)
            {
                return false;
            }

            if (!_owner.TryPeekTracked(datagram, out Tracked? tracked) || tracked is null)
            {
                return false;
            }

            OneThreadLoop? home = tracked.HomeLoop;
            if (home is null || ReferenceEquals(home, this))
            {
                return false;
            }

            byte[] copy = datagram.ToArray();
            IPEndPoint peer = new(remote.Address, remote.Port);
            NotePosted();
            home.Post(() => home.AcceptPosted(tracked, copy, peer));
            return true;
        }

        internal void AcceptPosted(Tracked tracked, byte[] datagram, IPEndPoint remote)
        {
            _owner.HandlePlacedDatagram(tracked, datagram, remote);
        }

        internal void DrainPlaced(Tracked tracked)
        {
            UdpSocketTransport? socket = tracked.PlacedSocket;
            if (socket is null)
            {
                return;
            }

            int taken = 0;
            while (taken < 32)
            {
                int queued = ((IUdpPacketTransport)socket).ReceiveQueued(32 - taken);
                if (queued <= 0)
                {
                    break;
                }

                taken += queued;
                Interlocked.Increment(ref _placedRecvs);
                NoteRecv();
                try
                {
                    for (int i = 0; i < queued; i++)
                    {
                        _owner.HandlePlacedDatagram(
                            tracked,
                            ((IUdpPacketTransport)socket).QueuedDatagram(i),
                            ((IUdpPacketTransport)socket).QueuedRemote(i));
                    }
                }
                finally
                {
                    ((IUdpPacketTransport)socket).ReleaseQueued();
                }
            }
        }

        private void DrainAllPlaced()
        {
            for (int i = 0; i < _owned.Count; i++)
            {
                Tracked tracked = _owned[i];
                if (tracked.PlacedSocket is not null)
                {
                    DrainPlaced(tracked);
                }
            }
        }

        private Tracked? ValueTaskAccept(ReadOnlySpan<byte> datagram, IPEndPoint remote, List<Tracked> touched)
        {
            var pending = _owner.AcceptDatagramAsync(_shard, datagram, remote, _owner._stop.Token);
            Tracked? tracked = pending.IsCompletedSuccessfully
                ? pending.GetAwaiter().GetResult()
                : pending.AsTask().GetAwaiter().GetResult();
            if (tracked is null)
            {
                return null;
            }

            OneThreadLoop? home = tracked.HomeLoop;
            if (home is not null && !ReferenceEquals(home, this))
            {
                return tracked;
            }

            for (int i = 0; i < touched.Count; i++)
            {
                if (ReferenceEquals(touched[i], tracked))
                {
                    return tracked;
                }
            }

            touched.Add(tracked);
            return tracked;
        }

        private void RunTimeouts()
        {
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            for (int i = _owned.Count - 1; i >= 0; i--)
            {
                Tracked tracked = _owned[i];
                if (tracked.Session.IsDisposed || tracked.Removed)
                {
                    _owned.RemoveAt(i);
                    continue;
                }

                OneThreadAfterConnection?.Invoke(tracked.Connection);

                if (tracked.HomeLoop is not null && !ReferenceEquals(tracked.HomeLoop, this))
                {
                    _owned.RemoveAt(i);
                    Interlocked.Decrement(ref _liveConns);
                    continue;
                }

                long due = tracked.Session.NextTimeoutTicksFast();
                bool handshakeDue = !tracked.Connection.HandshakeCompleted && now > tracked.Deadline;
                if ((due == 0 || due > now.UtcTicks) && !handshakeDue)
                {
                    continue;
                }

                tracked.Session.Timeout(now, out bool flush, out bool notify);
                if (flush)
                {
                    tracked.Session.RequestFlush();
                    NoteSend();
                }

                if (notify)
                {
                    tracked.Session.NotifyStreams();
                }

                if (_owner.Expire(tracked))
                {
                    tracked.Session.RequestFlush();
                }
                else
                {
                    _owner.Publish(tracked);
                }

                OneThreadAfterConnection?.Invoke(tracked.Connection);
            }
        }

        private sealed class FdReg
        {
            internal FdReg(int generation, Action<uint> handler)
            {
                Generation = generation;
                Handler = handler;
            }

            internal int Generation { get; }

            internal Action<uint> Handler { get; set; }
        }
    }
}
