using Microsoft.VisualStudio.TestTools.UnitTesting;
using Titanium.Inspector.Services;

namespace Titanium.Inspector.Tests;

/// <summary>
/// An update may only be applied when the release asset carries a checksum. A manifest
/// without one must be refused instead of installing unverified bytes.
/// </summary>
[TestClass]
public class UpdateChecksumGuardTests
{
    private string _dir = "";
    private SettingsService _settings = null!;

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ti-upd-sha-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _settings = new SettingsService(Path.Combine(_dir, "settings.json"));
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static UpdateCheckResult Check(string? sha256) => new()
    {
        UpdateAvailable = true,
        Message = "7.1.0 available",
        RemoteVersion = "7.1.0",
        ChannelDisplay = "Stable",
        AssetUrl = "https://example.test/TitaniumInspector-linux-x64.zip",
        AssetSha256 = sha256,
        ApplyKind = UpdateApplyKind.Zip,
    };

    [TestMethod]
    public async Task MissingSha256_RefusesBeforeDownloading()
    {
        // The guard returns before any HTTP work, so this passes with the real client factory
        // and never reaches the network.
        var service = new UpdateService(_settings);

        var (ok, message) = await service.DownloadAndStartApplyAsync(Check(null));

        Assert.IsFalse(ok, "An asset without a checksum must not be installed.");
        StringAssert.Contains(message, "SHA256");
    }

    [TestMethod]
    public async Task EmptySha256_RefusesBeforeDownloading()
    {
        var service = new UpdateService(_settings);

        var (ok, message) = await service.DownloadAndStartApplyAsync(Check("   "));

        Assert.IsFalse(ok, "A whitespace checksum must be treated as missing.");
        StringAssert.Contains(message, "SHA256");
    }

    [TestMethod]
    public async Task NoUpdatePackage_StillReportsTheOriginalMessage()
    {
        var service = new UpdateService(_settings);

        var (ok, message) = await service.DownloadAndStartApplyAsync(new UpdateCheckResult
        {
            UpdateAvailable = false,
            Message = "up to date",
        });

        Assert.IsFalse(ok);
        StringAssert.Contains(message, "No update package");
    }
}
