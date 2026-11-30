using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Cli.Updates;

namespace Titanium.Cli.Tests;

/// <summary>
/// The CLI must refuse an update asset that carries no checksum, and must not leave a
/// file behind when it does.
/// </summary>
[TestClass]
public class UpdateChecksumGuardTests
{
    private string _dir = "";

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ti-cli-sha-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [TestMethod]
    public async Task MissingSha256_RefusesWithoutWritingTheAsset()
    {
        var dest = Path.Combine(_dir, "cli.zip");
        var asset = new AssetBlock
        {
            // Reachable-looking URL; the guard must trip before any request is made.
            Url = "https://example.test/Titanium.Cli-linux-x64.zip",
            Sha256 = null,
        };

        var stderr = new StringWriter();
        var previous = Console.Error;
        int rc;
        try
        {
            Console.SetError(stderr);
            rc = await UpdateCommand.DownloadVerifiedAssetAsync(asset, dest, "SHA256 mismatch");
            // Console output is queued to a background writer; flush so the captured text is complete.
            await Titanium.Cli.AsyncConsole.FlushAsync();
        }
        finally
        {
            Console.SetError(previous);
        }

        Assert.AreNotEqual(0, rc, "A missing checksum must fail the update.");
        Assert.IsFalse(File.Exists(dest), "Nothing may be written when the checksum is missing.");
        // Reporting "download failed" here hid the real cause: the manifest has no digest.
        StringAssert.Contains(stderr.ToString(), "has no SHA256 checksum");
    }

    [TestMethod]
    public async Task EmptySha256_RefusesWithoutWritingTheAsset()
    {
        var dest = Path.Combine(_dir, "cli.zip");
        var asset = new AssetBlock
        {
            Url = "https://example.test/Titanium.Cli-linux-x64.zip",
            Sha256 = "  ",
        };

        var rc = await UpdateCommand.DownloadVerifiedAssetAsync(asset, dest, "SHA256 mismatch");

        Assert.AreNotEqual(0, rc, "A whitespace checksum must be treated as missing.");
        Assert.IsFalse(File.Exists(dest));
    }
}