using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Helpers;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class ClientProcessIdTests
{
    [TestMethod]
    public void IsSupported_MatchesCurrentOsFamily()
    {
        var expected = OperatingSystem.IsWindows()
            || OperatingSystem.IsLinux()
            || OperatingSystem.IsMacOS();
        Assert.AreEqual(expected, ClientProcessId.IsSupported);
    }

    [TestMethod]
    public async Task GetProcessIdByLocalPort_ResolvesOwnListeningSocket_WhenSupported()
    {
        if (!ClientProcessId.IsSupported)
        {
            Assert.Inconclusive("Client process id lookup is not supported on this OS.");
            return;
        }

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        // Give the OS a moment to publish the socket in the TCP table / libproc.
        var pid = 0;
        for (var attempt = 0; attempt < 20 && pid <= 0; attempt++)
        {
            pid = TcpHelper.GetProcessIdByLocalPort(System.Net.Sockets.AddressFamily.InterNetwork, port);
            if (pid <= 0)
            {
                await Task.Delay(25);
            }
        }

        Assert.AreEqual(Environment.ProcessId, pid);
    }

    /// <summary>
    ///     The proxy listens on <see cref="System.Net.IPAddress.Any" />, so the lookup asks for
    ///     <see cref="System.Net.Sockets.AddressFamily.InterNetwork" />. Browsers and .NET's own
    ///     <c>HttpClient</c> open dual-mode IPv6 sockets, whose connection is listed only in
    ///     <c>/proc/net/tcp6</c> as an IPv4-mapped address. Reading just the family's own table made every
    ///     CONNECT resolve to no owner, which left the process column blank for the Inspector's own
    ///     example.com check on Linux.
    /// </summary>
    [TestMethod]
    public async Task GetProcessIdByLocalPort_ResolvesDualStackClientSeenInTcp6_WhenSupported()
    {
        if (!ClientProcessId.IsSupported || !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Linux-only dual-stack socket table behaviour.");
            return;
        }

        if (!System.Net.Sockets.Socket.OSSupportsIPv6)
        {
            Assert.Inconclusive("IPv6 is unavailable; a dual-mode client cannot be created.");
            return;
        }

        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;

        // Dual-mode IPv6 client to an IPv4 destination: the connection appears only in /proc/net/tcp6.
        using var client = new System.Net.Sockets.TcpClient
        {
            Client = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetworkV6,
                System.Net.Sockets.SocketType.Stream,
                System.Net.Sockets.ProtocolType.Tcp)
            {
                DualMode = true,
            },
        };

        var connect = client.ConnectAsync(System.Net.IPAddress.Loopback, port);
        using var accepted = await listener.AcceptSocketAsync();
        await connect;
        var clientPort = ((System.Net.IPEndPoint)client.Client.LocalEndPoint!).Port;

        var pid = 0;
        for (var attempt = 0; attempt < 20 && pid <= 0; attempt++)
        {
            pid = TcpHelper.GetProcessIdByLocalPort(System.Net.Sockets.AddressFamily.InterNetwork, clientPort);
            if (pid <= 0)
            {
                await Task.Delay(25);
            }
        }

        accepted.Dispose();
        Assert.AreEqual(Environment.ProcessId, pid);
    }
}

[TestClass]
public class LinuxProcNetTcpTests
{
    private const string SampleTcpTable = """
        sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
         0: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 12345 1 0000000000000000 100 0 0 10 0
         1: 00000000:0050 0100007F:ABCD 01 00000000:00000000 00:00000000 00000000     0        0 99999 1 0000000000000000 100 0 0 10 0
        """;

    private const string SampleTcp6Table = """
        sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
         0: 00000000000000000000000000000001:0050 00000000000000000000000000000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 54321 1 0000000000000000 100 0 0 10 0
        """;

    [TestMethod]
    public void TryParseLocalPortAndInode_ParsesIpv4Line()
    {
        var line =
            "   0: 0100007F:1F90 00000000:0000 0A 00000000:00000000 00:00000000 00000000     0        0 12345 1 0000000000000000 100 0 0 10 0";
        Assert.IsTrue(LinuxProcNetTcp.TryParseLocalPortAndInode(line, out var port, out var inode));
        Assert.AreEqual(0x1F90, port);
        Assert.AreEqual(12345L, inode);
    }

    [TestMethod]
    public void TryParseLocalPortAndInode_SkipsHeader()
    {
        Assert.IsFalse(LinuxProcNetTcp.TryParseLocalPortAndInode(
            "sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode",
            out _, out _));
    }

    [TestMethod]
    public void TryFindInodeForLocalPort_FindsMatchAndMiss()
    {
        Assert.IsTrue(LinuxProcNetTcp.TryFindInodeForLocalPort(SampleTcpTable, 8080, out var inode));
        Assert.AreEqual(12345L, inode);

        Assert.IsFalse(LinuxProcNetTcp.TryFindInodeForLocalPort(SampleTcpTable, 443, out _));
    }

    [TestMethod]
    public void TryFindInodeForLocalPort_ParsesIpv6Table()
    {
        Assert.IsTrue(LinuxProcNetTcp.TryFindInodeForLocalPort(SampleTcp6Table, 80, out var inode));
        Assert.AreEqual(54321L, inode);
    }

    [TestMethod]
    public void FindProcessIdByInode_ReturnsZeroForMissingInode()
    {
        Assert.AreEqual(0, LinuxProcNetTcp.FindProcessIdByInode(0));
        Assert.AreEqual(0, LinuxProcNetTcp.FindProcessIdByInode(-1));
    }

    [TestMethod]
    public void FindProcessIdByInode_ResolvesFromFakeProcTree()
    {
        var root = Path.Combine(Path.GetTempPath(), "twp-proc-" + Guid.NewGuid().ToString("N"));
        var pid = 4242;
        var inode = 777001L;
        var fdDir = Path.Combine(root, pid.ToString(), "fd");
        Directory.CreateDirectory(fdDir);

        // Regular file named like an fd; create a symlink to socket:[inode] when the OS allows it.
        var linkPath = Path.Combine(fdDir, "3");
        try
        {
            File.CreateSymbolicLink(linkPath, $"socket:[{inode}]");
        }
        catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            Assert.Inconclusive("Symbolic links unavailable: " + ex.Message);
            return;
        }

        try
        {
            Assert.AreEqual(pid, LinuxProcNetTcp.FindProcessIdByInode(inode, root));
            Assert.AreEqual(0, LinuxProcNetTcp.FindProcessIdByInode(inode + 1, root));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    [TestMethod]
    public void TryFindPreferredInode_PrefersEstablishedOverTimeWait()
    {
        const string table = """
            sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
             0: 0100007F:1F90 00000000:0000 06 00000000:00000000 00:00000000 00000000     0        0 111 1 0000000000000000 100 0 0 10 0
             1: 0100007F:1F90 0200007F:0050 01 00000000:00000000 00:00000000 00000000     0        0 222 1 0000000000000000 100 0 0 10 0
            """;

        Assert.IsTrue(LinuxProcNetTcp.TryFindPreferredInode(table, 0x1F90, out var inode, out var live));
        Assert.AreEqual(222L, inode);
        Assert.IsTrue(live);
        Assert.IsTrue(LinuxProcNetTcp.IsLiveTcpState(0x01));
        Assert.IsFalse(LinuxProcNetTcp.IsLiveTcpState(0x06));
        Assert.IsFalse(LinuxProcNetTcp.IsLiveTcpState(0x07));
    }

    [TestMethod]
    public void TryFindPreferredInode_TreatsANonEstablishedLiveStateAsLive()
    {
        // ESTABLISHED returns before the accumulator. SYN_SENT is live and is not state 01.
        const string table = """
            sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
             0: 0100007F:1F90 00000000:0000 02 00000000:00000000 00:00000000 00000000     0        0 333 1 0000000000000000 100 0 0 10 0
            """;

        Assert.IsTrue(LinuxProcNetTcp.TryFindPreferredInode(table, 0x1F90, out var inode, out var live));
        Assert.AreEqual(333L, inode);
        Assert.IsTrue(live);
    }

    [TestMethod]
    public void ResolveLinuxProcessId_UsesTheOtherTableOnlyWhenThePreferredTableHasNoLiveRow()
    {
        const string timeWaitV4 = """
            sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
             0: 0100007F:0050 00000000:0000 06 00000000:00000000 00:00000000 00000000     0        0 10 1 0000000000000000 100 0 0 10 0
            """;
        const string establishedV6 = """
            sl  local_address                         remote_address                        st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode
             0: 00000000000000000000000000000001:0050 00000000000000000000000000000000:0000 01 00000000:00000000 00:00000000 00000000     0        0 77 1 0000000000000000 100 0 0 10 0
            """;

        long walked = 0;
        var pid = TcpHelper.ResolveLinuxProcessId(80, timeWaitV4, establishedV6, inode =>
        {
            walked = inode;
            return 4242;
        });
        Assert.AreEqual(77L, walked);
        Assert.AreEqual(4242, pid);

        walked = 0;
        var primaryLive = TcpHelper.ResolveLinuxProcessId(80, establishedV6, timeWaitV4, inode =>
        {
            walked = inode;
            return 7;
        });
        Assert.AreEqual(77L, walked);
        Assert.AreEqual(7, primaryLive);

        var onlyClosed = TcpHelper.ResolveLinuxProcessId(80, timeWaitV4, null, inode => (int)inode);
        Assert.AreEqual(10, onlyClosed);
        Assert.AreEqual(0, TcpHelper.ResolveLinuxProcessId(80, null, null, _ => 1));
    }
}
