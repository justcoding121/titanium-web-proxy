# syntax=docker/dockerfile:1.7
#
# Titanium Web Proxy CLI image (linux/amd64 and linux/arm64).
#
# Build from the repository root:
#   docker buildx build -f tools/packaging/docker/Dockerfile -t titanium-web-proxy:dev .
#   docker buildx build --platform linux/amd64,linux/arm64 -f tools/packaging/docker/Dockerfile .
#
# Run with a config mounted at /etc/titanium/twp.yaml (a directory mount, so Kubernetes ConfigMap updates are seen):
#   docker run --rm -p 8080:8080 -v ./conf:/etc/titanium:ro --read-only --tmpfs /tmp titanium-web-proxy:dev
#
# The runtime stage is a chiseled, distroless-style base: no shell, no package manager, non-root user (UID 1654).
# HTTP/3 needs libmsquic, which this image does not carry; use the release zip or a custom base for QUIC listeners.
# Scripting (Lua / Wasmtime) natives are bundled for linux-x64 and linux-arm64 (glibc). Alpine/musl clusters
# should use the linux-musl-* CLI zip or a custom image built from that zip.

ARG DOTNET_VERSION=10.0

# Build on the host architecture and cross-publish for the target one (no emulation of the .NET SDK).
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG TARGETARCH
ARG VERSION=0.0.0-dev
ARG COMMIT=unknown
WORKDIR /src

COPY global.json NuGet.config ./
COPY src/ src/
RUN case "${TARGETARCH}" in \
      amd64) RID=linux-x64 ;; \
      arm64) RID=linux-arm64 ;; \
      *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
    && dotnet publish src/Titanium.Cli/Titanium.Cli.csproj \
         -c Release -r "${RID}" --self-contained true \
         -p:Version="${VERSION}" -p:SourceRevisionId="${COMMIT}" \
         -p:DebugType=None -p:DebugSymbols=false \
         --disable-build-servers \
         -o /out

# Build Lua on BUILDPLATFORM (cross-compile for arm64 only when the builder is not arm64).
# Wasmtime is a prebuilt per-RID download. Avoid QEMU for the C compile:
# RuntimeInformation/uname under buildx often still report the host arch.
# Use the .NET SDK image (known multi-arch) rather than powershell:lts — the latter
# has produced amd64 layers on arm builders ("exec /bin/sh: exec format error").
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS scripting
ARG TARGETARCH
ARG BUILDARCH
WORKDIR /work
COPY tools/packaging tools/packaging
COPY tools/scripting tools/scripting
RUN apt-get update -o Acquire::Retries=5 \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
         -o Acquire::Retries=5 \
         build-essential ca-certificates curl \
    && if [ "${TARGETARCH}" = "arm64" ] && [ "${BUILDARCH}" != "arm64" ]; then \
         DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
           -o Acquire::Retries=5 \
           gcc-aarch64-linux-gnu libc6-dev-arm64-cross; \
       fi \
    && case "${BUILDARCH}" in \
         amd64) PWSH_ARCH=x64 ;; \
         arm64) PWSH_ARCH=arm64 ;; \
         *) echo "unsupported BUILDARCH: ${BUILDARCH}" >&2; exit 1 ;; \
       esac \
    && curl -fsSL --retry 5 --retry-delay 3 --retry-all-errors \
         "https://github.com/PowerShell/PowerShell/releases/download/v7.4.6/powershell-7.4.6-linux-${PWSH_ARCH}.tar.gz" \
         -o /tmp/pwsh.tgz \
    && mkdir -p /opt/microsoft/powershell/7 \
    && tar -xzf /tmp/pwsh.tgz -C /opt/microsoft/powershell/7 \
    && ln -sf /opt/microsoft/powershell/7/pwsh /usr/bin/pwsh \
    && chmod +x /opt/microsoft/powershell/7/pwsh \
    && rm -f /tmp/pwsh.tgz \
    && rm -rf /var/lib/apt/lists/* \
    && case "${TARGETARCH}" in \
         amd64) RID=linux-x64; export CC=gcc ;; \
         arm64) \
           RID=linux-arm64; \
           if [ "${BUILDARCH}" = "arm64" ]; then \
             export CC=gcc; \
           else \
             export CC=aarch64-linux-gnu-gcc; \
             export TITANIUM_SCRIPTING_ALLOW_CROSS=1; \
           fi ;; \
         *) echo "unsupported TARGETARCH: ${TARGETARCH}" >&2; exit 1 ;; \
       esac \
    && mkdir -p /natives \
    && pwsh -NoProfile -File tools/packaging/bundle-scripting-native.ps1 \
         -Rid "${RID}" -PublishDir /natives -Strict \
    && test -f /natives/liblua54.so \
    && test -f /natives/libwasmtime.so

FROM mcr.microsoft.com/dotnet/runtime-deps:${DOTNET_VERSION}-noble-chiseled-extra AS runtime
ARG VERSION=0.0.0-dev
ARG COMMIT=unknown
LABEL org.opencontainers.image.title="Titanium Web Proxy" \
      org.opencontainers.image.description="Titanium Web Proxy CLI: reverse and forward proxy driven by a YAML config" \
      org.opencontainers.image.source="https://github.com/justcoding121/titanium-web-proxy" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${COMMIT}"

WORKDIR /app
COPY --from=build --chown=1654:1654 /out/ /app/
COPY --from=scripting --chown=1654:1654 /natives/liblua54.so /natives/libwasmtime.so /app/
COPY --from=scripting --chown=1654:1654 /natives/THIRD-PARTY-SCRIPTING.txt /natives/LICENSE-WASMTIME.txt /app/
COPY --chown=1654:1654 tools/packaging/THIRD-PARTY-CLI.txt /app/THIRD-PARTY-CLI.txt

# Read-only root friendly: nothing is written under /app. Scratch files go to /tmp (mount an emptyDir or tmpfs).
# Diagnostics are off because the .NET diagnostic IPC socket would otherwise need a writable /tmp.
ENV PATH="/app:${PATH}" \
    HOME=/tmp \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

USER 1654:1654

# Proxy listeners are chosen by the config; 8080 is the chart's default. 9901 is the conventional admin port.
EXPOSE 8080 9901

# SIGTERM flips /readyz to 503, waits server.admin.preStopDelaySeconds, then drains in-flight requests.
STOPSIGNAL SIGTERM

# Exec form only: the image has no shell. The probe reads server.admin from the config and calls /healthz;
# it passes without probing when the admin listener is off or uses port 0.
HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=3 \
    CMD ["titanium", "healthcheck", "--config", "/etc/titanium/twp.yaml"]

ENTRYPOINT ["titanium", "run", "--config", "/etc/titanium/twp.yaml"]
# Default argument: reload when the mounted config changes. Override it by passing other arguments to `docker run`.
CMD ["--watch"]
