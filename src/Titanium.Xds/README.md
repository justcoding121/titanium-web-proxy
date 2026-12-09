# Titanium.Xds

Lazy-loaded CLI assembly for Titanium's **ADS** (Aggregated Discovery Service) xDS v3 client.

## Vendored protos (Apache-2.0)

Minimal `.proto` subsets under `protos/envoy/` are derived from the Apache-2.0 [data-plane-api](https://github.com/envoyproxy/data-plane-api) tree (wire package paths retained for ADS interop). See [NOTICE](NOTICE). Google well-known types ship with `Grpc.Tools` (not vendored here).

| Area | Upstream path (reference) | Notes |
|------|---------------------------|--------|
| ADS / discovery | `envoy/service/discovery/v3/` | `@ commit **v1.32.2** (`envoyproxy/envoy` tag, 2024-10) |
| Cluster (CDS) | `envoy/config/cluster/v3/cluster.proto` | trimmed fields |
| Endpoint (EDS) | `envoy/config/endpoint/v3/endpoint.proto` | trimmed fields |
| Route (RDS) | `envoy/config/route/v3/route.proto` | trimmed fields |
| Listener (LDS) | `envoy/config/listener/v3/listener.proto` | trimmed fields |
| Secret (SDS) | `envoy/extensions/transport_sockets/tls/v3/secret.proto` | trimmed fields |
| HCM / TCP proxy filters | `envoy/extensions/filters/network/...` | trimmed typed_config targets |

Vendored proto license: Apache-2.0 (same as upstream data-plane API). The Titanium.Xds assembly itself is [PolyForm Noncommercial 1.0.0](../../licenses/PolyForm-Noncommercial-1.0.0.txt) (see [LICENSE](LICENSE)).

## Deviations

- Field numbers and messages are **trimmed** for the supported subset; this is not a full data-plane-api vendoring yet.
- Wire interop with standard ADS control planes is the goal; today tests use a **fake ADS** server with the same trimmed messages.
- The supported-field contract is the v1 list documented on the xDS page of the public docs site. Follow-up work imports the full upstream files via `Grpc.Tools`.

## Build size (informational)

The MIT CLI zip does not include this assembly. `titanium update --plus` installs `Titanium.Xds.dll` and its libraries beside the CLI. They are loaded at runtime only when `xds:` is configured.
