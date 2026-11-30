using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

/// <summary>
/// The Windows send path: a run of equal-sized datagrams goes out as one cut send (<c>UDP_SEND_MSG_SIZE</c>) from a synchronous non-blocking send. The
/// reader must see the datagrams that were sent, in order, whatever sizes follow each other. The tests also hold on every other system and with the offload off.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class QuicWindowsWireTests
{
    private static byte[] Fill(int length, int seed)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)(seed + (i * 7));
        }

        return bytes;
    }

    private static async Task ExpectAsync(UdpSocketTransport receiver, UdpSocketTransport sender, byte[][] expected, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[65536];
        for (int i = 0; i < expected.Length; i++)
        {
            UdpReceived got = await receiver.ReceiveAsync(buffer, cancellationToken);
            CollectionAssert.AreEqual(expected[i], buffer.AsSpan(0, got.Count).ToArray(), "datagram " + i);
            Assert.AreEqual(sender.LocalEndpoint, got.Remote);
        }
    }

    [TestMethod]
    public async Task RunsOfEqualDatagramsArriveWhole_AndEverySizeAfterThemStaysWhole()
    {
        using var sender = new UdpSocketTransport();
        using var receiver = new UdpSocketTransport();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // Equal-sized runs with a shorter last one, runs of a different size after them, a lone datagram longer than the last piece size, and a run again.
        int[][] batches = [[1200, 1200, 1200, 1200, 300], [1200, 1200, 55, 1200, 1200], [1476, 1476, 1476, 90], [600, 600], [1200, 1200, 1200]];
        int seed = 1;
        foreach (int[] sizes in batches)
        {
            var datagrams = new ReadOnlyMemory<byte>[sizes.Length];
            var expected = new byte[sizes.Length][];
            for (int i = 0; i < sizes.Length; i++)
            {
                expected[i] = Fill(sizes[i], seed++);
                datagrams[i] = expected[i];
            }

            await sender.SendBatchAsync(datagrams, receiver.LocalEndpoint, cancel.Token);
            await ExpectAsync(receiver, sender, expected, cancel.Token);
        }

        // A lone datagram longer than any piece size set before it must not be cut.
        byte[] lone = Fill(1400, 99);
        await sender.SendAsync(lone, receiver.LocalEndpoint, cancel.Token);
        await ExpectAsync(receiver, sender, [lone], cancel.Token);
    }

    [TestMethod]
    public async Task DatagramsThatAreBackToBackInOneBufferAndOnesThatAreNotBothArriveWhole()
    {
        using var sender = new UdpSocketTransport();
        using var receiver = new UdpSocketTransport();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // The session hands over slices of one buffer, side by side.
        byte[] block = Fill(1200 * 5 + 211, 5);
        var together = new ReadOnlyMemory<byte>[6];
        var expected = new byte[6][];
        for (int i = 0; i < 6; i++)
        {
            int length = i < 5 ? 1200 : 211;
            together[i] = block.AsMemory(i * 1200, length);
            expected[i] = together[i].ToArray();
        }

        await sender.SendBatchAsync(together, receiver.LocalEndpoint, cancel.Token);
        await ExpectAsync(receiver, sender, expected, cancel.Token);

        // A run that starts part way into its buffer is sent where it lies, from that offset, and the shorter last piece stays whole.
        byte[] shifted = Fill(100 + (1000 * 4) + 333, 17);
        var offsetRun = new ReadOnlyMemory<byte>[5];
        var expectedOffset = new byte[5][];
        for (int i = 0; i < 5; i++)
        {
            offsetRun[i] = shifted.AsMemory(100 + (i * 1000), i < 4 ? 1000 : 333);
            expectedOffset[i] = offsetRun[i].ToArray();
        }

        await sender.SendBatchAsync(offsetRun, receiver.LocalEndpoint, cancel.Token);
        await ExpectAsync(receiver, sender, expectedOffset, cancel.Token);

        // Separate arrays, and slices with a gap between them, are copied into one send and still arrive whole.
        byte[] first = Fill(1000, 40);
        byte[] second = Fill(1000, 41);
        byte[] gap = Fill(3000, 42);
        var apart = new ReadOnlyMemory<byte>[] { first, gap.AsMemory(0, 1000), second, gap.AsMemory(2000, 1000), gap.AsMemory(0, 77) };
        var expectedApart = new byte[apart.Length][];
        for (int i = 0; i < apart.Length; i++)
        {
            expectedApart[i] = apart[i].ToArray();
        }

        await sender.SendBatchAsync(apart, receiver.LocalEndpoint, cancel.Token);
        await ExpectAsync(receiver, sender, expectedApart, cancel.Token);
    }

    [TestMethod]
    public async Task TheSendOffloadIsOnlyUsedOnWindowsWithTheOffloadOn()
    {
        bool expectedOn = OperatingSystem.IsWindows() && !string.Equals(Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD"), "0", StringComparison.Ordinal);
        if (!expectedOn)
        {
            Assert.IsFalse(UdpOffloadBatch.WindowsSendEnabled);
            return;
        }

        // The probe may find the send offload missing on an old build, and then the portable path carries the same traffic.
        using var sender = new UdpSocketTransport();
        using var receiver = new UdpSocketTransport();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        bool counters = QuicPathCounters.Enabled;
        QuicPathCounters.Enabled = true;
        QuicPathCounters.Snapshot before = QuicPathCounters.Read();
        try
        {
            var datagrams = new ReadOnlyMemory<byte>[20];
            var expected = new byte[20][];
            for (int i = 0; i < datagrams.Length; i++)
            {
                expected[i] = Fill(1200, i);
                datagrams[i] = expected[i];
            }

            await sender.SendBatchAsync(datagrams, receiver.LocalEndpoint, cancel.Token);
            await ExpectAsync(receiver, sender, expected, cancel.Token);
            QuicPathCounters.Snapshot used = QuicPathCounters.Read().Since(before);
            Assert.AreEqual(20, used.SentDatagrams);
            if (UdpOffloadBatch.WindowsSendEnabled)
            {
                Assert.AreEqual(1, used.SendCalls, "twenty equal datagrams are one cut send");
            }
        }
        finally
        {
            QuicPathCounters.Enabled = counters;
        }
    }
}
