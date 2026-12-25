using System;
using System.Net.Sockets;

namespace Titanium.Quic;

/// <summary>
/// Datagram packetization-layer path MTU search. The confirmed size starts at 1200 and never drops below that except by returning to it.
/// </summary>
internal sealed class QuicPathMtu
{
    internal const int Base = 1200;

    private int _confirmed = Base;

    private int _limit = 65527;

    private int? _probe;

    private bool _confirming;

    /// <summary>
    /// How many probes of one size may be lost, one after another, before that size is taken as too large. A probe that was lost for another reason than
    /// the path (a datagram that a busy receiver dropped, or one that left after the packets that followed it and was counted lost on their acknowledgement)
    /// would otherwise end the search one step below the true limit. Three is the number the datagram path MTU discovery specification uses.
    /// </summary>
    internal const int MaxProbes = 3;

    private int _failedSize;

    private int _failedCount;

    internal int Ceiling { get; private set; } = Base;

    /// <summary>True while a probe has been sent and neither acknowledged nor lost.</summary>
    internal bool InFlight => _probe is not null;

    /// <summary>True when no size between the confirmed one and the limit is left to try.</summary>
    internal bool Finished => _probe is null && _limit - _confirmed <= 0;

    /// <summary>Test hook. Starts the search again from the 1200-byte base so a probe can be sent after the search has finished.</summary>
    internal void RestartForTest()
    {
        _confirmed = Base;
        Ceiling = Base;
        _probe = null;
        _confirming = false;
        _failedSize = 0;
        _failedCount = 0;
        if (_limit < Base)
        {
            _limit = Base;
        }
    }

    internal void SetMaximum(int bytes)
    {
        if (bytes < Base)
        {
            bytes = Base;
        }

        if (bytes < _limit)
        {
            _limit = bytes;
        }

        if (Ceiling > bytes)
        {
            Ceiling = bytes;
        }

        if (_confirmed > bytes)
        {
            _confirmed = bytes;
        }
    }

    internal int BeginProbe(bool confirm)
    {
        if (_probe is not null)
        {
            return 0;
        }

        int size;
        if (confirm)
        {
            size = Ceiling;
            _confirming = true;
        }
        else
        {
            int span = _limit - _confirmed;
            size = _confirmed + ((span + 1) / 2);
            if (size <= _confirmed || size > _limit)
            {
                return 0;
            }

            _confirming = false;
        }

        _probe = size;
        return size;
    }

    internal void Acknowledge()
    {
        if (_probe is not int size)
        {
            return;
        }

        _probe = null;
        _confirming = false;
        _failedSize = 0;
        _failedCount = 0;
        if (size > _confirmed)
        {
            _confirmed = size;
        }

        if (_confirmed > Ceiling)
        {
            Ceiling = _confirmed;
        }

        if (Ceiling > _limit)
        {
            Ceiling = _limit;
        }
    }

    internal void Lose()
    {
        if (_probe is not int size)
        {
            return;
        }

        _probe = null;
        if (_confirming || size <= Ceiling)
        {
            _confirmed = Base;
            Ceiling = Base;
            _confirming = false;
            return;
        }

        // One lost probe does not make the size too large. The confirmed size and the limit are left alone, so the search offers the same size again.
        if (size == _failedSize)
        {
            _failedCount++;
        }
        else
        {
            _failedSize = size;
            _failedCount = 1;
        }

        if (_failedCount < MaxProbes)
        {
            return;
        }

        _failedSize = 0;
        _failedCount = 0;
        if (size - 1 < _limit)
        {
            _limit = size - 1;
        }

        if (_limit < _confirmed)
        {
            _limit = _confirmed;
        }

        if (Ceiling > _limit)
        {
            Ceiling = _limit;
        }
    }

    internal void Cancel()
    {
        _probe = null;
        _confirming = false;
    }
}

/// <summary>Sets the socket flag used by path MTU probes, where the platform allows it.</summary>
internal static class QuicDatagramSocket
{
    internal static bool TryEnableDontFragment(Socket socket)
    {
        try
        {
            socket.DontFragment = true;
            return socket.DontFragment;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }
}
