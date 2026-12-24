using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic;

public sealed partial class ManagedQuicListener
{
    /// <summary>Throwaway hook: HTTP/3 work after a connection's datagrams are handled on its loop.</summary>
    internal static Action<ManagedQuicConnection>? OneThreadAfterConnection;

    /// <summary>Throwaway hook: origin and other descriptors owned by this loop.</summary>
    internal static Action<int>? OneThreadPumpLoop;

    private static readonly ConcurrentDictionary<ManagedQuicConnection, OneThreadLoop> ConnectionLoops = new();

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

        for (int i = 0; i < _oneThreadLoops.Length; i++)
        {
            _oneThreadLoops[i]?.Stop();
        }

        DumpOneThreadStats();
    }

    /// <summary>One dedicated loop: UDP, QUIC, and later origin descriptors on the same epoll.</summary>
    internal sealed unsafe class OneThreadLoop
    {
        private readonly ManagedQuicListener _owner;
        private readonly UdpShard _shard;
        private readonly int _index;
        private readonly ConcurrentDictionary<int, Action<uint>> _fds = new();
        private readonly ConcurrentQueue<Action> _posts = new();
        private readonly byte[] _events = new byte[LinuxEpollNative.WaitSlots * 16];
        private Thread? _thread;
        private int _epoll = -1;
        private int _wake = -1;
        private int _udp = -1;
        private int _stop;
        private long _busyTicks;
        private long _waitTicks;
        private long _requests;
        private int _clients;
        private int _origins;

        internal OneThreadLoop(ManagedQuicListener owner, UdpShard shard, int index)
        {
            _owner = owner;
            _shard = shard;
            _index = index;
        }

        internal int Index => _index;

        internal void NoteClient() => Interlocked.Increment(ref _clients);

        internal void NoteRequest() => Interlocked.Increment(ref _requests);

        internal void NoteOrigin(int delta) => Interlocked.Add(ref _origins, delta);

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
            _posts.Enqueue(work);
            Wake();
        }

        internal void Register(int fd, Action<uint> handler)
        {
            _fds[fd] = handler;
            if (_epoll >= 0)
            {
                _ = LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlAdd, fd, LinuxEpollNative.EpollIn, (ulong)(uint)fd);
            }

            Wake();
        }

        internal void Modify(int fd, bool write)
        {
            if (_epoll < 0)
            {
                return;
            }

            uint ev = (uint)LinuxEpollNative.EpollIn;
            if (write)
            {
                ev |= (uint)LinuxEpollNative.EpollOut;
            }

            _ = LinuxEpollNative.Control(_epoll, 3, fd, ev, (ulong)(uint)fd);
        }

        internal void Unregister(int fd)
        {
            _fds.TryRemove(fd, out _);
            if (_epoll >= 0)
            {
                _ = LinuxEpollNative.Control(_epoll, LinuxEpollNative.EpollCtlDel, fd, 0, 0);
            }
        }

        internal void Dump()
        {
            double busyMs = _busyTicks * 1000.0 / Stopwatch.Frequency;
            double waitMs = _waitTicks * 1000.0 / Stopwatch.Frequency;
            string line =
                "h3-one-thread loop=" + _index
                + " clients=" + Volatile.Read(ref _clients)
                + " requests=" + Interlocked.Read(ref _requests)
                + " origins=" + Volatile.Read(ref _origins)
                + " busy_ms=" + busyMs.ToString("0.0", CultureInfo.InvariantCulture)
                + " wait_ms=" + waitMs.ToString("0.0", CultureInfo.InvariantCulture);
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

        private void Wake()
        {
            if (_wake < 0)
            {
                return;
            }

            ulong one = 1;
            _ = LinuxEpollNative.Write(_wake, (byte*)&one, 8);
        }

        private void Run()
        {
            H3OneThreadGate.OnLoop = true;
            H3OneThreadGate.LoopIndex = _index;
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

                while (Volatile.Read(ref _stop) == 0 && !_owner._stop.IsCancellationRequested)
                {
                    int timeout = TimeoutMs();
                    long waitStart = Stopwatch.GetTimestamp();
                    int count;
                    fixed (byte* pointer = _events)
                    {
                        count = LinuxEpollNative.EpollWait(_epoll, pointer, LinuxEpollNative.WaitSlots, timeout);
                    }

                    Interlocked.Add(ref _waitTicks, Stopwatch.GetTimestamp() - waitStart);
                    if (count < 0)
                    {
                        continue;
                    }

                    long busyStart = Stopwatch.GetTimestamp();
                    DrainWake();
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
                        else if (data != 1 && _fds.TryGetValue((int)data, out Action<uint>? handler))
                        {
                            handler(events);
                        }
                    }

                    if (udpReady)
                    {
                        DrainUdp();
                    }

                    RunTimeouts();
                    OneThreadPumpLoop?.Invoke(_index);
                    Interlocked.Add(ref _busyTicks, Stopwatch.GetTimestamp() - busyStart);
                }
            }
            finally
            {
                H3OneThreadGate.OnLoop = false;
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

        private int TimeoutMs()
        {
            TimeSpan delay = _owner.NextDelay(TimeProvider.System.GetUtcNow());
            if (delay == TimeSpan.MaxValue)
            {
                return -1;
            }

            if (delay <= TimeSpan.Zero)
            {
                return 0;
            }

            double ms = delay.TotalMilliseconds;
            return ms >= int.MaxValue ? int.MaxValue : Math.Max(1, (int)ms);
        }

        private void DrainWake()
        {
            if (_wake < 0)
            {
                return;
            }

            ulong value = 0;
            _ = LinuxEpollNative.Read(_wake, (byte*)&value, 8);
        }

        private void DrainPosts()
        {
            while (_posts.TryDequeue(out Action? work))
            {
                work();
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

                try
                {
                    var touched = new List<Tracked>(4);
                    for (int i = 0; i < queued; i++)
                    {
                        ValueTaskAccept(((IUdpPacketTransport)udp).QueuedDatagram(i), ((IUdpPacketTransport)udp).QueuedRemote(i), touched);
                    }

                    for (int i = 0; i < touched.Count; i++)
                    {
                        Tracked tracked = touched[i];
                        _ = _owner.CompleteAsync(tracked);
                        BindConnection(tracked.Connection, this);
                        OneThreadAfterConnection?.Invoke(tracked.Connection);
                    }
                }
                finally
                {
                    ((IUdpPacketTransport)udp).ReleaseQueued();
                }
            }
        }

        private void ValueTaskAccept(ReadOnlySpan<byte> datagram, IPEndPoint remote, List<Tracked> touched)
        {
            var pending = _owner.AcceptDatagramAsync(_shard, datagram, remote, _owner._stop.Token);
            Tracked? tracked = pending.IsCompletedSuccessfully
                ? pending.GetAwaiter().GetResult()
                : pending.AsTask().GetAwaiter().GetResult();
            if (tracked is null)
            {
                return;
            }

            for (int i = 0; i < touched.Count; i++)
            {
                if (ReferenceEquals(touched[i], tracked))
                {
                    return;
                }
            }

            touched.Add(tracked);
        }

        private void RunTimeouts()
        {
            DateTimeOffset now = TimeProvider.System.GetUtcNow();
            TimeSpan delay = _owner.NextDelay(now);
            if (delay > TimeSpan.Zero && delay != TimeSpan.MaxValue)
            {
                return;
            }

            _ = _owner.OnTimeoutAsync(now);
            foreach (KeyValuePair<string, Tracked> entry in _owner._connections)
            {
                Tracked tracked = entry.Value;
                if (tracked.Shard?.OneThread == this)
                {
                    OneThreadAfterConnection?.Invoke(tracked.Connection);
                }
            }
        }
    }
}
