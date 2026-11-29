# titanium-gateway

The data plane leaves `dataPlane.managedStack.enabled` false. The managed TLS and QUIC stacks are not a FIPS-validated module, so the chart keeps the platform stack. Set the value to true only when that trade-off is acceptable.
