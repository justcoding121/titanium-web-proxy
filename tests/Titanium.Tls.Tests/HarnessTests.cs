using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

[TestClass]
public sealed class HarnessTests
{
    [TestMethod]
    public void OpenSslOnThisMachineReportsAtLeast35()
    {
        if (!OpenSslOracle.Require(new Version(3, 5)))
        {
            Assert.Inconclusive("OpenSSL 3.5 or later was not found.");
        }
    }

    [TestMethod]
    public void FixedEntropyReturnsScriptedBytesAndThenFails()
    {
        FixedEntropy entropy = new(new byte[] { 1, 2, 3, 4 });
        byte[] first = new byte[2];
        entropy.Fill(first);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, first);
        Assert.ThrowsException<InvalidOperationException>(() => entropy.Fill(new byte[3]));
    }

    [TestMethod]
    public void PublicTypeNamesDoNotCollideWithTheBcl()
    {
        HashSet<string> bcl = new(StringComparer.Ordinal);
        foreach (string assemblyName in new[] { "System.Net.Security", "System.Net.Quic", "System.Net.Sockets", "System.Security.Authentication" })
        {
            Assembly assembly;
            try
            {
                assembly = Assembly.Load(new AssemblyName(assemblyName));
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            foreach (Type type in assembly.GetExportedTypes())
            {
                bcl.Add(type.Name);
            }
        }

        foreach (Type type in typeof(AssemblyMarker).Assembly.GetExportedTypes())
        {
            Assert.IsFalse(bcl.Contains(type.Name), type.FullName);
        }
    }
}
