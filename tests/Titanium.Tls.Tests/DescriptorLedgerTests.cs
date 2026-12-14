using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Tls.Tests.Support;

namespace Titanium.Tls.Tests;

/// <summary>
///     Pins the rule the descriptor ledger applies: a shared-framework assembly the runtime maps during
///     the window is the only addition it forgives, and every other addition is reported with its target.
/// </summary>
[TestClass]
public sealed class DescriptorLedgerTests
{
    /// <summary>The runtime directory is a rooted path ending in a separator, so prefix matching is exact.</summary>
    [TestMethod]
    public void RuntimeDirectoryIsRootedAndSeparatorTerminated()
    {
        string directory = DescriptorLedger.RuntimeDirectory();

        Assert.IsFalse(string.IsNullOrEmpty(directory), "the runtime directory must resolve");
        Assert.IsTrue(Path.IsPathRooted(directory), "the runtime directory must be rooted");
        Assert.IsTrue(directory.EndsWith(Path.DirectorySeparatorChar),
            "the runtime directory must end in a separator so a sibling name cannot match by prefix");
    }

    /// <summary>A shared-framework assembly mapped during the window is not a handle the code holds.</summary>
    [TestMethod]
    public void SharedFrameworkAssemblyIsForgiven()
    {
        string assembly = DescriptorLedger.RuntimeDirectory() + "System.Collections.Concurrent.dll";

        Assert.IsTrue(DescriptorLedger.IsSharedFrameworkAssembly(assembly));
    }

    /// <summary>A .dll outside the runtime directory is not an assembly the runtime mapped lazily.</summary>
    [TestMethod]
    public void AssemblyOutsideTheRuntimeIsNotForgiven()
    {
        string assembly = Path.Combine(Path.GetTempPath(), "Titanium.NotTheRuntime.dll");

        Assert.IsFalse(DescriptorLedger.IsSharedFrameworkAssembly(assembly),
            "an arbitrary .dll must not be excused as a runtime mapping");
    }

    /// <summary>Native descriptors are never forgiven, whatever the process is doing.</summary>
    [TestMethod]
    public void NativeDescriptorsAreNeverForgiven()
    {
        Assert.IsFalse(DescriptorLedger.IsSharedFrameworkAssembly("pipe:[12345]"));
        Assert.IsFalse(DescriptorLedger.IsSharedFrameworkAssembly("socket:[12345]"));
        Assert.IsFalse(DescriptorLedger.IsSharedFrameworkAssembly("anon_inode:[eventpoll]"));
        Assert.IsFalse(DescriptorLedger.IsSharedFrameworkAssembly("memfd:doublemapper (deleted)"));
        Assert.IsFalse(DescriptorLedger.IsSharedFrameworkAssembly("/dev/urandom"));
        Assert.IsFalse(DescriptorLedger.IsSharedFrameworkAssembly(string.Empty));
    }

    /// <summary>An unchanged set reports nothing, however many descriptors it holds.</summary>
    [TestMethod]
    public void UnchangedSetAddsNothing()
    {
        string[] before = ["3=>pipe:[1]", "5=>socket:[2]"];

        IReadOnlyList<string> added = DescriptorLedger.Added(before, before);

        Assert.AreEqual(0, added.Count);
    }

    /// <summary>A leaked native descriptor is reported with the target that names it.</summary>
    [TestMethod]
    public void LeakedNativeDescriptorIsReported()
    {
        string[] before = ["3=>pipe:[1]"];
        string[] after = ["3=>pipe:[1]", "7=>anon_inode:[eventpoll]"];

        IReadOnlyList<string> added = DescriptorLedger.Added(before, after);

        Assert.AreEqual(1, added.Count);
        Assert.AreEqual("7=>anon_inode:[eventpoll]", added[0]);
    }

    /// <summary>A lazily mapped framework assembly adds two descriptors and neither is reported.</summary>
    [TestMethod]
    public void LazilyMappedAssemblyAddsNothing()
    {
        string assembly = DescriptorLedger.RuntimeDirectory() + "System.Memory.dll";
        string[] before = ["3=>pipe:[1]"];
        string[] after = ["3=>pipe:[1]", "8=>" + assembly, "9=>" + assembly];

        IReadOnlyList<string> added = DescriptorLedger.Added(before, after);

        Assert.AreEqual(0, added.Count);
    }

    /// <summary>
    ///     A descriptor number the kernel recycled with a different target is a new descriptor, so it must
    ///     be counted rather than mistaken for the one that closed.
    /// </summary>
    [TestMethod]
    public void RecycledDescriptorNumberWithNewTargetIsReported()
    {
        string[] before = ["3=>socket:[1]"];
        string[] after = ["3=>socket:[2]"];

        IReadOnlyList<string> added = DescriptorLedger.Added(before, after);

        Assert.AreEqual(1, added.Count);
        Assert.AreEqual("3=>socket:[2]", added[0]);
    }

    /// <summary>Two descriptors sharing one target are tracked separately, so closing one is visible.</summary>
    [TestMethod]
    public void DuplicateTargetsAreCountedIndividually()
    {
        string[] before = ["3=>pipe:[1]", "4=>pipe:[1]"];
        string[] after = ["3=>pipe:[1]", "4=>pipe:[1]", "5=>pipe:[1]"];

        IReadOnlyList<string> added = DescriptorLedger.Added(before, after);

        Assert.AreEqual(1, added.Count);
        Assert.AreEqual("5=>pipe:[1]", added[0]);
    }

    /// <summary>A live capture matches itself, so the ledger is stable across two reads of one process.</summary>
    [TestMethod]
    public void CaptureIsStableAcrossTwoReads()
    {
        if (!DescriptorLedger.IsSupported)
        {
            Assert.Inconclusive("Descriptor targets need /proc.");
            return;
        }

        string[] before = DescriptorLedger.Capture();

        Assert.AreEqual(0, DescriptorLedger.Added(before, DescriptorLedger.Capture()).Count,
            "two captures with nothing in between must report no additions");
        foreach (string entry in before)
        {
            Assert.IsTrue(entry.Contains("=>", StringComparison.Ordinal), $"entry is not fd=>target: {entry}");
        }
    }

    /// <summary>A null side of the comparison is a programming error, not an empty set.</summary>
    [TestMethod]
    public void NullSnapshotIsRejected()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => DescriptorLedger.Added(null!, []));
        Assert.ThrowsExactly<ArgumentNullException>(() => DescriptorLedger.Added([], null!));
    }
}
