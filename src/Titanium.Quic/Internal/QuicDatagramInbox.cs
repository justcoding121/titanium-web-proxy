using System;
using System.Threading.Tasks;

namespace Titanium.Quic;

/// <summary>
/// Bounded queue of received RFC 9221 datagram payloads. A full queue drops the oldest payload.
/// The queue never throws.
/// </summary>
internal sealed class QuicDatagramInbox
{
    internal const int Capacity = 32;

    private readonly byte[]?[] _slots = new byte[Capacity][];

    private int _head;

    private int _count;

    private TaskCompletionSource<bool>? _wait;

    internal void Enqueue(ReadOnlySpan<byte> payload)
    {
        var copy = new byte[payload.Length];
        payload.CopyTo(copy);
        if (_count == Capacity)
        {
            _slots[_head] = null;
            _head = (_head + 1) % Capacity;
            _count--;
        }

        _slots[(_head + _count) % Capacity] = copy;
        _count++;
        Pulse();
    }

    internal bool TryDequeue(out byte[] payload)
    {
        if (_count == 0)
        {
            payload = [];
            return false;
        }

        payload = _slots[_head]!;
        _slots[_head] = null;
        _head = (_head + 1) % Capacity;
        _count--;
        return true;
    }

    internal Task Arm()
    {
        var wait = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _wait = wait;
        return wait.Task;
    }

    internal void Disarm(Task wait)
    {
        if (_wait is { } current && ReferenceEquals(current.Task, wait))
        {
            _wait = null;
        }
    }

    internal void Cancel() => Pulse();

    private void Pulse()
    {
        TaskCompletionSource<bool>? wait = _wait;
        _wait = null;
        wait?.TrySetResult(true);
    }
}

internal enum DatagramSendStatus
{
    Sent,
    NotReady,
    NotNegotiated,
    TooLarge,
}
