# Titanium.Xds

Lazy-loaded CLI assembly for Titanium's **ADS** (Aggregated Discovery Service) xDS v3 client.

## Vendored protos (Apache-2.0)

Minimal `.proto` subsets live under `protos/wire/`. They are derived from the Apache-2.0 data-plane API (reference tag **v1.32.2**, 2024-10). See [NOTICE](NOTICE) for the upstream attribution. [cncf/xds](https://github.com/cncf/xds) covers only the neutral `xds.*` and `udpa.*` packages and is not the source of these ADS resource protos.

Trimmed files keep data-plane API wire package names and type URLs. Local imports are `protos/wire/`. Generated C# namespaces are `Titanium.Xds.Wire.*`. Checked-in copies keep the historical upstream relative layout under `protos/wire/` (the historical wire-package directory prefix is not part of the local path). See [NOTICE](NOTICE). Google well-known types ship with `Grpc.Tools` (not vendored here).

| Area | Historical upstream path | Notes |
|------|--------------------------|--------|
| ADS / discovery | `envoy/service/discovery/v3/` | reference tag **v1.32.2** (2024-10) |
| Cluster (CDS) | `envoy/config/cluster/v3/cluster.proto` | trimmed fields |
| Endpoint (EDS) | `envoy/config/endpoint/v3/endpoint.proto` | trimmed fields |
| Route (RDS) | `envoy/config/route/v3/route.proto` | trimmed fields |
| Listener (LDS) | `envoy/config/listener/v3/listener.proto` | trimmed fields |
| Secret (SDS) | `envoy/extensions/transport_sockets/tls/v3/secret.proto` | trimmed fields |
| HCM / TCP proxy filters | `envoy/extensions/filters/network/...` | trimmed typed_config targets |

Vendored proto license: Apache-2.0 (same as the upstream data-plane API). The Titanium.Xds assembly itself is [PolyForm Noncommercial 1.0.0](../../licenses/PolyForm-Noncommercial-1.0.0.txt) (see [LICENSE](LICENSE)).

## Deviations

- Field numbers and messages are **trimmed** for the supported subset; this is not a full data-plane API vendoring yet.
- Wire interop with standard ADS control planes is the goal; today tests use a **fake ADS** server with the same trimmed messages.
- The supported-field contract is the v1 list documented on the xDS page of the public docs site. Follow-up work imports the full upstream files via `Grpc.Tools`.

## Build size (informational)

The MIT CLI zip does not include this assembly. `titanium update --plus` installs `Titanium.Xds.dll` and its libraries beside the CLI. They are loaded at runtime only when `xds:` is configured.
