using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Titanium.Web.Proxy.Diagnostics;
using Titanium.Web.Proxy.Network.Tcp;

namespace Titanium.Web.Proxy.Http2;

internal static partial class H2H1SessionlessFastPath
{
    /// <summary>Warm bodiless keep-alive exchanges that finished on a pooled runner.</summary>
    internal static long BodilessRunnerCompletions;

    /// <summary>
    ///     Reusable state machine for a warm keep-alive bodiless GET/HEAD. The pool is a fixed stack so a
    ///     rent on the hot path does not allocate. Anything that is not a single rented write, read, and
    ///     coalesced emit is handed to <see cref="RunAsync"/>.
    /// </summary>
    private sealed class BodilessFastRunner
    {
        private const int PoolCapacity = 128;
        private const int PhaseWrite = 1;
        private const int PhaseFlush = 2;
        private const int PhaseRead = 3;

        private static readonly BodilessFastRunner?[] Pool = new BodilessFastRunner?[PoolCapacity];
        private static readonly Lock Gate = new();
        private static int pooled;
        private static int created;

        private readonly Action _continue;
        private H2H1BridgeContext _context = null!;
        private Http2ConnectionState _connection = null!;
        private ILogger _logger = null!;
        private ConcurrentDictionary<int, byte> _synthetics = null!;
        private Http2StreamState _state = null!;
        private FastWork _work;
        private CancellationToken _token;
        private TcpServerConnection? _origin;
        private byte[]? _wire;
        private int _wireLen;
        private string? _destId;
        private long _started;
        private int _phase;
        private int _settled;
        private int _returned;
        private bool _counted;
        private bool _wrote;
        private ValueTaskAwaiter _writeAwaiter;
        private ValueTaskAwaiter<int> _readAwaiter;

        private BodilessFastRunner() => _continue = Step;

        internal static bool TryTake(out BodilessFastRunner runner)
        {
            lock (Gate)
            {
                if (pooled > 0)
                {
                    runner = Pool[--pooled]!;
                    Pool[pooled] = null;
                    runner._returned = 0;
                    runner._settled = 0;
                    return true;
                }

                if (created >= PoolCapacity)
                {
                    runner = null!;
                    return false;
                }

                created++;
            }

            runner = new BodilessFastRunner();
            return true;
        }

        internal static int PooledForTests
        {
            get
            {
                lock (Gate)
                    return pooled;
            }
        }

        internal void Begin(
            H2H1BridgeContext context,
            Http2ConnectionState connectionState,
            ILogger logger,
            ConcurrentDictionary<int, byte> syntheticStreams,
            Http2StreamState state,
            FastWork work,
            CancellationToken cancellationToken)
        {
            _context = context;
            _connection = connectionState;
            _logger = logger;
            _synthetics = syntheticStreams;
            _state = state;
            _work = work;
            _token = cancellationToken;
            _wire = work.Wire;
            _wireLen = work.Length;
            _destId = work.Target.DestinationId;
            _started = context.Server.LiteAccessLogSink == null && !ProxyMetrics.RequestMetricsEnabled
                ? 0L
                : System.Diagnostics.Stopwatch.GetTimestamp();
            _origin = null;
            _phase = 0;
            _counted = false;
            _wrote = false;
            _writeAwaiter = default;
            _readAwaiter = default;

            try
            {
                if (Stopped(state, cancellationToken))
                {
                    Settle(error: "canceled", status: 502, bytesOut: 0, closeOrigin: true);
                    return;
                }

                _origin = H2H1SessionlessFastPath.TryRent(context, work.Target, noCache: false);
                if (_origin == null)
                {
                    HandOff(resume: null, buffered: false);
                    return;
                }

                BeginWrite();
            }
            catch (Exception ex)
            {
                FaultOrRetry(ex);
            }
        }

        private void Step()
        {
            try
            {
                switch (_phase)
                {
                    case PhaseWrite:
                    case PhaseFlush:
                        AfterWrite();
                        break;
                    case PhaseRead:
                        AfterRead();
                        break;
                }
            }
            catch (Exception ex)
            {
                FaultOrRetry(ex);
            }
        }

        private void BeginWrite()
        {
            ValueTask write;
            try
            {
                write = _origin!.Stream.Transport.WriteAsync(_wire.AsMemory(0, _wireLen), _token);
            }
            catch (Exception ex)
            {
                FaultOrRetry(ex);
                return;
            }

            if (write.IsCompleted)
            {
                try
                {
                    write.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    FaultOrRetry(ex);
                    return;
                }

                AfterWriteBody();
                return;
            }

            _phase = PhaseWrite;
            _writeAwaiter = write.GetAwaiter();
            _writeAwaiter.UnsafeOnCompleted(_continue);
        }

        private void AfterWrite()
        {
            try
            {
                _writeAwaiter.GetResult();
            }
            catch (Exception ex)
            {
                _writeAwaiter = default;
                FaultOrRetry(ex);
                return;
            }

            _writeAwaiter = default;
            if (_phase == PhaseFlush)
            {
                _phase = 0;
                BeginRead();
                return;
            }

            AfterWriteBody();
        }

        private void AfterWriteBody()
        {
            _wrote = true;
            if (Stopped(_state, _token))
            {
                Settle(error: "canceled", status: 502, bytesOut: 0, closeOrigin: true);
                return;
            }

            var pending = _origin!.Stream.UnreadCount;
            if (pending > 0)
            {
                TryFinish();
                return;
            }

            if (_origin.Stream.HasPendingHeaders)
            {
                var flush = _origin.Stream.FlushHeldHeadersAsync(_token);
                if (!flush.IsCompleted)
                {
                    _phase = PhaseFlush;
                    _writeAwaiter = flush.GetAwaiter();
                    _writeAwaiter.UnsafeOnCompleted(_continue);
                    return;
                }

                flush.GetAwaiter().GetResult();
            }

            BeginRead();
        }

        private void BeginRead()
        {
            if (!_origin!.Stream.TryPrepareFill(out var memory))
            {
                OnReadCount(-1);
                return;
            }

            ValueTask<int> read;
            try
            {
                read = _origin.Stream.Transport.ReadAsync(memory, _token);
            }
            catch (Exception ex)
            {
                FaultOrRetry(ex);
                return;
            }

            if (read.IsCompleted)
            {
                int count;
                try
                {
                    count = read.GetAwaiter().GetResult();
                }
                catch (Exception ex) when (IsStale(ex) && !_token.IsCancellationRequested)
                {
                    OnReadCount(-1);
                    return;
                }
                catch (Exception ex)
                {
                    FaultOrRetry(ex);
                    return;
                }

                if (count > 0)
                    _origin.Stream.CommitDirectFill(count);
                else
                    _origin.Stream.MarkTransportClosed();
                OnReadCount(count);
                return;
            }

            _phase = PhaseRead;
            _readAwaiter = read.GetAwaiter();
            _readAwaiter.UnsafeOnCompleted(_continue);
        }

        private void AfterRead()
        {
            int count;
            try
            {
                count = _readAwaiter.GetResult();
            }
            catch (Exception ex) when (IsStale(ex) && !_token.IsCancellationRequested)
            {
                _readAwaiter = default;
                OnReadCount(-1);
                return;
            }
            catch (Exception ex)
            {
                _readAwaiter = default;
                FaultOrRetry(ex);
                return;
            }

            _readAwaiter = default;
            if (count > 0)
                _origin!.Stream.CommitDirectFill(count);
            else
                _origin!.Stream.MarkTransportClosed();
            OnReadCount(count);
        }

        private void OnReadCount(int read)
        {
            if (read <= 0 && CanRetry(new IOException("HTTP/1 origin closed before the response status line."),
                    _work.Idempotent, 0, false, _state, _token))
            {
                HandOffFresh();
                return;
            }

            if (read <= 0)
            {
                FaultOrRetry(new IOException("HTTP/1 origin closed before the response status line."));
                return;
            }

            TryFinish();
        }

        private void TryFinish()
        {
            if (Stopped(_state, _token))
            {
                Settle(error: "canceled", status: 502, bytesOut: 0, closeOrigin: true);
                return;
            }

            if (!_connection.ServerSettingsRelayed.Task.IsCompletedSuccessfully
                || !TryEmitCoalesced(_origin!, _connection, _state, _work.Method, _work.ResponsePatch,
                    out var status, out var sent, out var canPool))
            {
                HandOff(_origin, buffered: true);
                return;
            }

            Interlocked.Increment(ref FastRequests);
            Interlocked.Increment(ref _context.Server.SessionlessH2H1Requests);
            Interlocked.Increment(ref BodilessRunnerCompletions);
            CountIn();
            var close = !canPool || _origin!.Stream.IsClosed || _origin.Stream.IsWriteClosed || _origin.Stream.UnreadCount != 0;
            Settle(error: "None", status, sent, close);
        }

        private void FaultOrRetry(Exception ex)
        {
            if (_wrote && _origin != null && !CanRetry(ex, _work.Idempotent, 0, false, _state, _token))
            {
                var origin = _origin;
                _origin = null;
                CountOut();
                HandOff(origin, buffered: false);
                return;
            }

            _ = ex;
            HandOffFresh();
        }

        private void HandOffFresh()
        {
            var dead = _origin;
            _origin = null;
            if (dead != null)
                _ = _context.Server.TcpConnectionFactory.Release(dead, true);
            CountOut();
            HandOff(resume: null, buffered: false);
        }

        private void HandOff(TcpServerConnection? resume, bool buffered)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0)
                return;

            var context = _context;
            var connection = _connection;
            var logger = _logger;
            var synthetics = _synthetics;
            var state = _state;
            var work = _work;
            var token = _token;
            _origin = null;
            ReturnToPool();
            var started = RunAsync(context, connection, logger, synthetics, state.StreamId, state, work, token, resume, buffered);
            connection.PendingSynthetics.Consume(started);
        }

        private void Settle(string error, int status, int bytesOut, bool closeOrigin, bool originAlreadyReleased = false)
        {
            if (Interlocked.Exchange(ref _settled, 1) != 0)
                return;

            var origin = originAlreadyReleased ? null : _origin;
            _origin = null;
            var route = _work.HasTarget ? _work.Target.RouteId : null;
            var cluster = _work.HasTarget ? _work.Target.ClusterId : null;
            FinishExchange(_context, _connection, _synthetics, _state, _wire, origin, closeOrigin, _counted ? _destId : null,
                _work, status, error, _started, _wireLen, bytesOut, route, cluster);
            _counted = false;
            ReturnToPool();
        }

        private void CountIn()
        {
            if (_counted || _destId == null)
                return;
            _context.InFlight.AddOrUpdate(_destId, 1, static (_, n) => n + 1);
            _counted = true;
        }

        private void CountOut()
        {
            if (!_counted || _destId == null)
                return;
            _context.InFlight.AddOrUpdate(_destId, 0, static (_, n) => n > 0 ? n - 1 : 0);
            _counted = false;
        }

        private void ReturnToPool()
        {
            if (Interlocked.Exchange(ref _returned, 1) != 0)
                return;

            _context = null!;
            _connection = null!;
            _logger = null!;
            _synthetics = null!;
            _state = null!;
            _origin = null;
            _wire = null;
            _work = default;
            _destId = null;
            _phase = 0;
            _writeAwaiter = default;
            _readAwaiter = default;
            lock (Gate)
            {
                if (pooled < Pool.Length)
                    Pool[pooled++] = this;
            }
        }
    }
}
