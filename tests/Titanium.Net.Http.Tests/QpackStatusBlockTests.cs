using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Http3;

namespace Titanium.Net.Http.Tests;

/// <summary>
/// A rented QPACK response block must encode the status it was given, and returning the
/// builder must not leak that status into the next rental.
/// </summary>
[TestClass]
public sealed class QpackStatusBlockTests
{
    [TestMethod]
    public void AReturnedBuilderDoesNotReuseThePreviousStatus()
    {
        byte[] ok;
        using (QpackEncoder.ResponseBlockBuilder first = QpackEncoder.RentResponseBlockBuilder(200, null))
        {
            ok = first.Finish();
        }

        byte[] missing;
        using (QpackEncoder.ResponseBlockBuilder second = QpackEncoder.RentResponseBlockBuilder(404, null))
        {
            missing = second.Finish();
        }

        Assert.IsTrue(ok.Length > 2, "a status block needs the QPACK prefix and a field");
        Assert.AreEqual(0, ok[0], "a block with no dynamic-table inserts starts with a zero required-insert count");
        CollectionAssert.AreNotEqual(ok, missing, "status 404 was encoded as 200");
    }
}
