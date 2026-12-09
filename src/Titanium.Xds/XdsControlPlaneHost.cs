using Titanium.Xds.Wire.Config.Core.V3;
using Titanium.Xds.Wire.Service.Discovery.V3;
using Titanium.Web.Proxy.Configuration;
using Titanium.Web.Proxy.Configuration.Models;
using Titanium.Xds.Ads;

namespace Titanium.Xds;

public sealed class XdsControlPlaneHost : IAsyncDisposable
{
    private readonly TwpConfig _bootstrap;
    private readonly string _stateDirectory;
    private readonly Action<TwpConfig> _onConfigReady;
    private readonly AdsClient _client;
    private TwpConfig? _lastGood;

    public XdsControlPlaneHost(XdsConfig config, TwpConfig bootstrap, string stateDirectory, Action<TwpConfig> onConfigReady)
    {
        _bootstrap = bootstrap;
        _stateDirectory = stateDirectory;
        _onConfigReady = onConfigReady;
        _client = new AdsClient(new AdsClientOptions
        {
            ServerAddress = NormalizeServer(config.Server),
            Node = BuildNode(config),
        });
        _client.ValidateSnapshot += ValidateAsync;
        _client.SnapshotReady += ApplyAsync;
    }

    public AdsConnectionState ConnectionState => _client.State;

    public TwpConfig? LastGoodConfig => _lastGood;

    public void Start(CancellationToken cancellationToken) => _client.Start(cancellationToken);

    public async ValueTask DisposeAsync() => await _client.DisposeAsync();

    private static string NormalizeServer(string? server)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            throw new InvalidOperationException("xds.server is required");
        }

        // Mesh control planes commonly speak cleartext ADS; callers may still pass https:// explicitly.
        return server.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? server
            : $"http://{server}"; // NOSONAR S5332 -- xDS ADS default is cleartext inside the mesh.
    }

    private static Node BuildNode(XdsConfig config) => new()
    {
        Id = config.Node?.Id ?? Environment.MachineName,
        Cluster = config.Node?.Cluster ?? "titanium",
        Locality = config.Node?.Locality?.Zone is { Length: > 0 } zone
            ? new Locality { Zone = zone }
            : null,
    };

    private Task<AdsAckDecision> ValidateAsync(AdsResourceStore store)
    {
        var built = XdsSnapshotBuilder.Build(store, _stateDirectory, _bootstrap);
        if (!built.IsSuccess)
        {
            var detail = built.Error!.ToString();
            return Task.FromResult(new AdsAckDecision { Ack = false, ErrorDetail = detail });
        }

        // ADS delivers one type per response. An Eds cluster has no destinations until CLA arrives, so full
        // TwpConfig validation must wait until every subscribed type has been seen at least once.
        if (!HasSeenAllResourceTypes(store))
        {
            return Task.FromResult(new AdsAckDecision { Ack = true });
        }

        var errors = TwpConfigValidator.Validate(built.Config!);
        if (errors.Count > 0)
        {
            return Task.FromResult(new AdsAckDecision { Ack = false, ErrorDetail = string.Join("; ", errors) });
        }

        return Task.FromResult(new AdsAckDecision { Ack = true });
    }

    private static bool HasSeenAllResourceTypes(AdsResourceStore store) =>
        XdsTypeUrls.ApplyOrder.All(typeUrl => store.TryGetAll(typeUrl, out _));

    private Task ApplyAsync(AdsResourceStore store)
    {
        var built = XdsSnapshotBuilder.Build(store, _stateDirectory, _bootstrap);
        if (!built.IsSuccess || built.Config is null)
        {
            return Task.CompletedTask;
        }

        _lastGood = built.Config;
        _onConfigReady(built.Config);
        return Task.CompletedTask;
    }
}
