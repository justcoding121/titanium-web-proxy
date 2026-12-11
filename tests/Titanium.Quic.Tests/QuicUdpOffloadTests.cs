using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Quic.UdpOffload;

namespace Titanium.Quic.Tests;

[TestClass]
public sealed class QuicUdpOffloadTests
{
    [TestMethod]
    public async Task ABatchArrivesAsSeparateDatagrams()
    {
        using var left = new UdpSocketTransport();
        using var right = new UdpSocketTransport();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        ReadOnlyMemory<byte>[] payloads = [new byte[] { 9, 8 }, new byte[] { 7 }, new byte[] { 6, 5, 4 }];
        var buffers = new byte[3][];
        var pending = new Task<UdpReceived>[3];
        for (int i = 0; i < payloads.Length; i++)
        {
            buffers[i] = new byte[16];
            pending[i] = right.ReceiveAsync(buffers[i], cancel.Token).AsTask();
        }

        int sent = await left.SendBatchAsync(payloads, right.LocalEndpoint, cancel.Token);
        Assert.AreEqual(6, sent);
        for (int i = 0; i < payloads.Length; i++)
        {
            UdpReceived received = await pending[i];
            Assert.AreEqual(payloads[i].Length, received.Count);
            CollectionAssert.AreEqual(payloads[i].ToArray(), buffers[i].AsSpan(0, received.Count).ToArray());
        }
    }

    [TestMethod]
    public async Task AFlightWhoseLastDatagramIsShorterArrivesIntact()
    {
        // Equal-sized datagrams and a shorter last one are what a flight of full packets looks like. Where the segmented send is
        // used, the kernel must cut it into the same datagrams that were handed in.
        using var left = new UdpSocketTransport();
        using var right = new UdpSocketTransport();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int[] sizes = [1200, 1200, 1200, 1200, 1200, 700];
        var payloads = new ReadOnlyMemory<byte>[sizes.Length];
        var buffers = new byte[sizes.Length][];
        var pending = new Task<UdpReceived>[sizes.Length];
        for (int i = 0; i < sizes.Length; i++)
        {
            var bytes = new byte[sizes[i]];
            for (int j = 0; j < bytes.Length; j++)
            {
                bytes[j] = (byte)((i * 41) + j);
            }

            payloads[i] = bytes;
            buffers[i] = new byte[2048];
            pending[i] = right.ReceiveAsync(buffers[i], cancel.Token).AsTask();
        }

        int sent = await left.SendBatchAsync(payloads, right.LocalEndpoint, cancel.Token);
        Assert.AreEqual(sizes.Sum(), sent);
        for (int i = 0; i < sizes.Length; i++)
        {
            UdpReceived received = await pending[i];
            Assert.AreEqual(sizes[i], received.Count, "datagram " + i);
            CollectionAssert.AreEqual(payloads[i].ToArray(), buffers[i].AsSpan(0, received.Count).ToArray(), "datagram " + i);
        }
    }

    [TestMethod]
    public void LinuxEnablesTheBatchAfterTheProbe()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("TITANIUM_UDP_OFFLOAD") == "0")
        {
            Assert.IsFalse(UdpOffloadBatch.IsEnabled);
            return;
        }

        Assert.IsTrue(UdpOffloadBatch.IsEnabled);
    }

    [TestMethod]
    public void OffloadImportsAreTheSocketBatchCalls()
    {
        Assembly assembly = typeof(UdpOffloadBatch).Assembly;
        var found = new List<string>();
        foreach (Type type in assembly.GetTypes())
        {
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (!method.Attributes.HasFlag(MethodAttributes.PinvokeImpl))
                {
                    continue;
                }

                string name = method.GetCustomAttribute<System.Runtime.InteropServices.DllImportAttribute>()?.EntryPoint ?? method.Name;
                found.Add(name);
            }
        }

        found.Sort(StringComparer.Ordinal);
        // UDP batch calls, the Linux epoll reactor, and the opt-in io_uring reactor (one syscall, mmap, munmap).
        // Darwin sendto and recvfrom use the same entry points as the Windows imports, so each name appears twice.
        string[] expected =
        [
            "WSAGetLastError",
            "close",
            "epoll_create1",
            "epoll_ctl",
            "epoll_wait",
            "eventfd",
            "mmap",
            "munmap",
            "read",
            "recv",
            "recvfrom",
            "recvfrom",
            "recvmmsg",
            "send",
            "sendmmsg",
            "sendto",
            "sendto",
            "syscall",
            "write",
        ];
        Assert.AreEqual(string.Join(",", expected), string.Join(",", found));
        foreach (AssemblyName referenced in assembly.GetReferencedAssemblies())
        {
            string name = referenced.Name ?? string.Empty;
            Assert.IsFalse(name.Contains("Cryptography", StringComparison.Ordinal), name);
            Assert.IsFalse(name.Contains("Process", StringComparison.Ordinal), name);
        }
    }
}
