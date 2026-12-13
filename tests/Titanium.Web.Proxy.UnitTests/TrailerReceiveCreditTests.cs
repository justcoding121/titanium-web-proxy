using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Web.Proxy.Http2;

namespace Titanium.Web.Proxy.UnitTests;

[TestClass]
public class TrailerReceiveCreditTests
{
    [TestMethod]
    public void FiveHundredTrailerEnds_LeaveTheCreditTableEmpty()
    {
        var table = new FastStreamIntTable();
        var gate = new object();
        for (var i = 0; i < 500; i++)
        {
            var id = (i * 2) + 1;
            lock (gate)
                table[id] = 64;
            FastStreamIntTable.ReleaseClosed(table, gate, id);
        }

        Assert.AreEqual(0, table.Count);
        Assert.IsFalse(table.HasOverflow);

        for (var i = 0; i < 500; i++)
        {
            lock (gate)
                table[(i * 2) + 1] = 32;
        }

        Assert.IsTrue(table.HasOverflow);
        for (var i = 0; i < 500; i++)
            FastStreamIntTable.ReleaseClosed(table, gate, (i * 2) + 1);

        Assert.AreEqual(0, table.Count);
        Assert.IsFalse(table.HasOverflow);
        FastStreamIntTable.ReleaseClosed(table, gate, 0);
        FastStreamIntTable.ReleaseClosed(table, gate, -1);
        Assert.AreEqual(0, table.Count);
    }
}
