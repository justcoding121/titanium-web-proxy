using System;

namespace Titanium.Quic.Tests;

internal static class TransmitStage
{
    internal static bool Send(
        QuicConnectionCore core,
        in PathInfo path,
        ReadOnlySpan<byte> datagram,
        bool track = false,
        QuicPacketKind kind = default,
        ulong number = 0,
        QuicPlaintextSpans? payload = null,
        bool probe = false,
        bool pmtu = false,
        bool exempt = false) =>
        core.TryStageTransmit(path, datagram, new QuicConnectionCore.TransmitTail(track, kind, number, payload, probe, pmtu, exempt));
}
