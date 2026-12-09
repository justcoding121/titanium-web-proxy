using System.Reflection;
using System.Runtime.Loader;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Config;

namespace Titanium.Cli.Tests;

[TestClass]
public class PlusLoaderTests
{
    [TestMethod]
    public void TryLoadFrom_UsesDefaultContext_ReusesAssembly_AndResolvesOnlyListedNames()
    {
        var plusDir = LocatePlusOutputDirectory();
        var stage = Path.Combine(Path.GetTempPath(), "twp-plus-load-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var dllNames = new List<string>();
            foreach (var file in Directory.EnumerateFiles(plusDir, "*.dll"))
            {
                var name = Path.GetFileName(file);
                File.Copy(file, Path.Combine(stage, name), overwrite: true);
                dllNames.Add(name);
            }

            dllNames.Add("Titanium.Plus.files");
            dllNames.Sort(StringComparer.Ordinal);
            File.WriteAllLines(Path.Combine(stage, "Titanium.Plus.files"), dllNames);

            Assert.IsNull(
                PlusLoader.TryResolveListedDependency(new AssemblyName("NotAPlusBundleAssembly")),
                "A name absent from Titanium.Plus.files must not resolve.");

            var module = PlusLoader.TryLoadFrom(stage, out var warning);
            Assert.IsNull(warning, warning);
            Assert.IsNotNull(module);
            var plusAssembly = module.GetType().Assembly;
            Assert.AreSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(plusAssembly));

            var again = PlusLoader.TryLoadFrom(stage, out var secondWarning);
            Assert.IsNull(secondWarning, secondWarning);
            Assert.AreSame(plusAssembly, again!.GetType().Assembly);

            var bcrypt = PlusLoader.TryResolveListedDependency(new AssemblyName("BCrypt.Net-Next"));
            Assert.IsNotNull(bcrypt, "BCrypt.Net-Next is in the Plus bundle and must resolve.");
            Assert.AreSame(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(bcrypt));

            Assert.IsNull(PlusLoader.TryResolveListedDependency(new AssemblyName("NotAPlusBundleAssembly")));
        }
        finally
        {
            try
            {
                Directory.Delete(stage, recursive: true);
            }
            catch (Exception)
            {
                // The loaded assemblies keep the staged files mapped. The temp directory can stay.
            }
        }
    }

    private static string LocatePlusOutputDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            foreach (var config in new[] { "Release", "Debug" })
            {
                var plus = Path.Combine(dir.FullName, "src", "Titanium.Plus", "bin", config, "net10.0", "Titanium.Plus.dll");
                if (File.Exists(plus))
                {
                    return Path.GetDirectoryName(plus)!;
                }
            }

            dir = dir.Parent;
        }

        Assert.Fail("Build src/Titanium.Plus before PlusLoaderTests.");
        return "";
    }

    [TestCleanup]
    public void Cleanup()
    {
        PlusPaths.HomeForTests = null;
        PlusPaths.XdgDataHomeForTests = null;
        PlusPaths.IsRootForTests = null;
        PlusPaths.IsLinuxForTests = null;
        PlusLoader.ResetDirectoryTrustForTests();
    }

    [TestMethod]
    public void ClassifyOwnership_PrivatePrimaryGroupIsSafeToTighten()
    {
        var trust = PlusLoader.ClassifyOwnership(
            exists: true,
            fileUid: 1000,
            fileGid: 1000,
            euid: 1000,
            egid: 1000,
            groupLine: "user:x:1000:",
            userName: "user");

        Assert.IsTrue(trust.OwnedByCurrentUser);
        Assert.IsTrue(trust.PrivateOrSoleGroup);
        Assert.IsFalse(trust.ProbeFailed);
    }

    [TestMethod]
    public void ClassifyOwnership_SharedGroupAndForeignOwnerAreNotTightened()
    {
        var shared = PlusLoader.ClassifyOwnership(
            true, 1000, 1000, 1000, 1000, "users:x:1000:user,other", "user");
        Assert.IsTrue(shared.OwnedByCurrentUser);
        Assert.IsFalse(shared.PrivateOrSoleGroup, "another member makes the group shared");

        var foreign = PlusLoader.ClassifyOwnership(
            true, 0, 0, 1000, 1000, "root:x:0:", "user");
        Assert.IsFalse(foreign.OwnedByCurrentUser);
        Assert.IsFalse(foreign.PrivateOrSoleGroup, "a different primary GID is not this user's private group");

        Assert.IsTrue(PlusLoader.GroupListsOtherMembers(null, "user"), "an unknown group is treated as shared");
        Assert.IsFalse(PlusLoader.GroupListsOtherMembers("user:x:1000:user", "user"));
    }

    [TestMethod]
    public void TryLoad_RefusesWhenOwnershipCannotBeProven()
    {
        using var layout = new PluginLayout();
        PlusLoader.DirectoryGroupTrustForTests = _ => new PlusLoader.DirectoryGroupTrust(false, false, ProbeFailed: true);

        var module = PlusLoader.TryLoad(out var warning);

        Assert.IsNull(module);
        StringAssert.Contains(warning, "writable by other users");
    }

    [TestMethod]
    public void TryLoad_RefusesWhenASharedGroupCanWrite()
    {
        using var layout = new PluginLayout();
        PlusLoader.DirectoryGroupTrustForTests = _ => new PlusLoader.DirectoryGroupTrust(true, false, false);
        PlusLoader.WritableByOtherUsersForTests = _ => true;

        var module = PlusLoader.TryLoad(out var warning);

        Assert.IsNull(module);
        StringAssert.Contains(warning, "writable by other users");
    }

    [TestMethod]
    public void TryLoad_RefusesWhenClearingGroupWriteFails()
    {
        using var layout = new PluginLayout();
        PlusLoader.DirectoryGroupTrustForTests = _ => new PlusLoader.DirectoryGroupTrust(true, true, false);
        PlusLoader.ClearGroupWriteForTests = _ => false;

        var module = PlusLoader.TryLoad(out var warning);

        Assert.IsNull(module);
        StringAssert.Contains(warning, "writable by other users");
    }

    [TestMethod]
    public void TryLoad_ContinuesPastAPrivateGroupOnceGroupWriteIsCleared()
    {
        using var layout = new PluginLayout();
        File.WriteAllLines(
            Path.Combine(layout.Plugin, "Titanium.Plus.files"),
            ["Titanium.Plus.dll", "Missing.Dependency.dll"]);
        PlusLoader.DirectoryGroupTrustForTests = _ => new PlusLoader.DirectoryGroupTrust(true, true, false);
        PlusLoader.ClearGroupWriteForTests = _ => true;
        PlusLoader.WritableByOtherUsersForTests = _ => false;

        var module = PlusLoader.TryLoad(out var warning);

        Assert.IsNull(module);
        StringAssert.Contains(warning, "incomplete");
    }

    private sealed class PluginLayout : IDisposable
    {
        private readonly string _root;

        public PluginLayout()
        {
            _root = Path.Combine(Path.GetTempPath(), "twp-plus-trust-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            PlusPaths.HomeForTests = _root;
            PlusPaths.IsLinuxForTests = true;
            PlusPaths.IsRootForTests = false;
            Plugin = PlusPaths.Directory();
            Directory.CreateDirectory(Plugin);
            File.WriteAllText(Path.Combine(Plugin, "Titanium.Plus.dll"), "placeholder");
        }

        public string Plugin { get; }

        public void Dispose()
        {
            PlusLoader.ResetDirectoryTrustForTests();
            PlusPaths.HomeForTests = null;
            PlusPaths.IsLinuxForTests = null;
            PlusPaths.IsRootForTests = null;
            try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
        }
    }
}
