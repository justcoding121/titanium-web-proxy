# Orchestrates a Release build + saturation ramp for Titanium.Web.Proxy.
# Works on Windows PowerShell and on ubuntu-latest (pwsh).
#
# Examples:
#   pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare
#   pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode reverse-http1 -Concurrency 32,64,128 -DurationSec 10
#   pwsh tools/RpsLoadProbe/run-rps.ps1 -Mode compare -NginxPath "C:\nginx\nginx.exe"

[CmdletBinding()]
param(
    [ValidateSet(
        'compare', 'compare-http2', 'compare-tls', 'compare-terminate', 'compare-same', 'compare-bridges',
        'compare-http3-cleartext', 'compare-nginx-https', 'compare-haproxy-smoke', 'compare-envoy-smoke', 'compare-mitm', 'compare-matrix', 'compare-product', 'compare-product-smoke', 'compare-spot', 'compare-ceiling',
        'compare-bodies', 'compare-post', 'compare-lossy', 'compare-tls-cost', 'compare-arch', 'compare-grpc',
        'compare-ws-h1tls', 'compare-ws-h2', 'compare-saturation',
        'compare-editions',
        'compare-bulk', 'compare-sse', 'compare-headers', 'compare-tunnels', 'compare-scale',
        'compare-managed-vs-platform', 'compare-cli', 'compare-handler',
        'origin-direct', 'origin-direct-h1tls', 'origin-direct-h2tls', 'origin-direct-h3', 'explicit-pool-sweep',
        'reverse-http1', 'bare-reverse-http1', 'nginx-reverse-http1', 'haproxy-reverse-http1', 'envoy-reverse-http1', 'yarp-reverse-http1',
        'reverse-http1-tls', 'bare-reverse-http1-tls', 'nginx-reverse-http1-tls', 'haproxy-reverse-http1-tls', 'envoy-reverse-http1-tls', 'yarp-reverse-http1-tls',
        'reverse-http1-to-https', 'yarp-reverse-http1-to-https',
        'nginx-reverse-http1-to-https', 'nginx-reverse-http1-tls-to-https',
        'haproxy-reverse-http1-to-https', 'haproxy-reverse-http1-tls-to-https',
        'envoy-reverse-http1-to-https', 'envoy-reverse-http1-tls-to-https',
        'https-mitm', 'http-mitm', 'reverse-http1-mitm', 'mitm-http2-to-http1', 'mitm-http3-to-http1',
        'reverse-http2', 'reverse-http2-cleartext', 'reverse-http2-to-h2c', 'yarp-reverse-http2-to-h2c',
        'reverse-h2c', 'yarp-reverse-h2c', 'reverse-h2c-to-h2c', 'yarp-reverse-h2c-to-h2c',
        'reverse-h2c-to-h1', 'yarp-reverse-h2c-to-h1', 'reverse-h2c-to-https', 'yarp-reverse-h2c-to-https',
        'reverse-h2c-to-h3', 'yarp-reverse-h2c-to-h3',
        'nginx-reverse-http2', 'nginx-reverse-http2-to-https-http1', 'nginx-reverse-http3-cleartext',
        'nginx-reverse-http3-to-https-http1',
        'haproxy-reverse-http2', 'haproxy-reverse-http2-to-https-http1', 'haproxy-reverse-http3-cleartext',
        'haproxy-reverse-http3-to-https-http1',
        'envoy-reverse-http2', 'envoy-reverse-http2-to-https-http1', 'envoy-reverse-http3-cleartext',
        'envoy-reverse-http3-to-https-http1',
        'nginx-reverse-h2c-to-h1', 'nginx-reverse-h2c-to-https',
        'haproxy-reverse-http1-plain-to-h2c', 'haproxy-reverse-http1-plain-to-http2', 'haproxy-reverse-http1-plain-to-http3',
        'haproxy-reverse-http1-to-h2c', 'haproxy-reverse-http11-to-http2', 'haproxy-reverse-http1-to-http3',
        'haproxy-reverse-h2c-to-h1', 'haproxy-reverse-h2c-to-https', 'haproxy-reverse-h2c-to-h2c',
        'haproxy-reverse-h2c', 'haproxy-reverse-h2c-to-h3',
        'haproxy-reverse-http2-to-h2c', 'haproxy-reverse-http2-to-https', 'haproxy-reverse-http2-to-http3',
        'haproxy-reverse-http3-to-h2c', 'haproxy-reverse-http3-to-http2', 'haproxy-reverse-http3-to-http3',
        'envoy-reverse-http1-plain-to-h2c', 'envoy-reverse-http1-plain-to-http2', 'envoy-reverse-http1-plain-to-http3',
        'envoy-reverse-http1-to-h2c', 'envoy-reverse-http11-to-http2', 'envoy-reverse-http1-to-http3',
        'envoy-reverse-h2c-to-h1', 'envoy-reverse-h2c-to-https', 'envoy-reverse-h2c-to-h2c',
        'envoy-reverse-h2c', 'envoy-reverse-h2c-to-h3',
        'envoy-reverse-http2-to-h2c', 'envoy-reverse-http2-to-https', 'envoy-reverse-http2-to-http3',
        'envoy-reverse-http3-to-h2c', 'envoy-reverse-http3-to-http2', 'envoy-reverse-http3-to-http3',
        'yarp-reverse-http2', 'yarp-reverse-http2-to-https',
        'yarp-reverse-http2-to-https-http1', 'yarp-reverse-http1-tls-to-https', 'yarp-reverse-http3-to-https-http1',
        'reverse-http3', 'reverse-http3-cleartext', 'yarp-reverse-http3-cleartext',
        'reverse-http11-to-http2', 'yarp-reverse-http11-to-http2',
        'reverse-http1-to-h2c', 'yarp-reverse-http1-to-h2c',
        'reverse-http1-plain-to-h2c', 'yarp-reverse-http1-plain-to-h2c',
        'reverse-http1-plain-to-http2', 'yarp-reverse-http1-plain-to-http2',
        'reverse-http1-plain-to-http3', 'yarp-reverse-http1-plain-to-http3',
        'reverse-http1-to-http3', 'yarp-reverse-http1-to-http3',
        'reverse-http2-to-http3', 'yarp-reverse-http2-to-http3',
        'reverse-http3-to-http2', 'yarp-reverse-http3-to-http2',
        'reverse-http3-to-h2c', 'yarp-reverse-http3-to-h2c', 'yarp-reverse-http3-to-http3',
        'twp-cli-reverse-http1', 'twp-cli-reverse-http1-tls', 'twp-cli-reverse-http1-route',
        'twp-cli-plus-base-http1', 'twp-cli-plus-cache-http1', 'twp-cli-intercept-http1',
        'twp-cli-plus-waf-http1', 'twp-cli-plus-waf-screen-http1', 'twp-cli-plus-cidr-http1', 'twp-cli-plus-jwt-http1',
        'twp-cli-plus-ratelimit-http1', 'twp-cli-plus-fleet-ratelimit-http1', 'twp-cli-plus-resilience-http1',
        'twp-cli-plus-discovery-file-http1', 'twp-cli-plus-metrics-scrape-http1',
        'twp-cli-plus-cache-hit-http1', 'twp-cli-static-http1', 'twp-cli-logging-http1',
        'twp-cli-lb-leasttime-http1', 'twp-cli-dialect-twp-http1', 'twp-cli-extauth-http1',
        'twp-cli-script-lua-noop-http1', 'twp-cli-script-lua-header-http1', 'twp-cli-script-wasm-noop-http1',
        'twp-cli-slow-upstream-http1', 'twp-cli-script-lua-slow-upstream-http1', 'twp-cli-script-1in50-http1',
        'twp-cli-plugin-dotnet-noop-http1',
        'twp-cli-geo-http1', 'twp-cli-compress-h2-h2', 'twp-cli-compress-h3', 'twp-cli-health-grpc-http1',
        'twp-cli-zoneaware-http1', 'twp-cli-tcp-tlsterm', 'twp-ws-h3', 'twp-cli-compress-zstd-http1',
        'twp-cli-overload-http1', 'twp-cli-hotrestart-http1',
        'explicit-http1-multi', 'explicit-http2-multi')]
    [string] $Mode = 'compare',

    [string] $NginxPath,
    [string] $HaproxyPath,
    [string] $EnvoyPath,
    [string] $Concurrency = '8,16,24,32,48,64,128,256,512',
    [int]    $WarmupSec = 5,
    [int]    $DurationSec = 20,
    [int]    $Repeats = 1,
    [string] $ArmShard = 'all',
    [string] $ArmContains = '',
    [string] $ArmExcludes = '',
    # core | exotic | all. Empty falls back to RPS_TIER, then to all.
    [string] $Tier = '',
    [string] $ResultsDir,
    [ValidateSet('GET', 'POST')]
    [string] $Method = 'GET',
    [int]    $ResponseBytes = 0,
    [int]    $RequestBytes = 0,
    [switch] $NoKeepAlive,
    [int]    $DelayMs = 0,
    [double] $LossPercent = 0,
    [switch] $SkipBuild,
    [switch] $BombardierCheck,
    [switch] $NoStopOnSloFail,
    # Ramp the proxy on the platform TLS/QUIC stacks instead of the shipping managed default
    # (probe --platform-stack). The managed-vs-platform gate runs the same rows twice, once per stack.
    [switch] $PlatformStack,
    [int]    $ArmTimeoutMin = 0
)

$ErrorActionPreference = 'Stop'
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$project  = Join-Path $PSScriptRoot 'RpsLoadProbe.csproj'
$outDir   = Join-Path $PSScriptRoot 'bin/Release/net10.0'
$exeWin   = Join-Path $outDir 'RpsLoadProbe.exe'
$exeUnix  = Join-Path $outDir 'RpsLoadProbe'
if (-not $ResultsDir) {
    $ResultsDir = Join-Path $PSScriptRoot 'results'
}

# Comparison-group tier: -Tier wins, then RPS_TIER (set by rps-suite.yml), then all.
# The probe owns the (mode, key) → tier mapping; this only validates the token so a typo
# fails here instead of silently running every row.
$tierText = if ($Tier) { $Tier } elseif ($env:RPS_TIER) { $env:RPS_TIER } else { 'all' }
$Tier = switch ($tierText.Trim().ToLowerInvariant()) {
    'core' { 'core' }
    'exotic' { 'exotic' }
    'all' { 'all' }
    '' { 'all' }
    default { throw "-Tier must be core, exotic or all (got '$tierText')" }
}

Write-Host ''
Write-Host 'RpsLoadProbe — close browsers / heavy apps before a publishable run.' -ForegroundColor Yellow
Write-Host "Mode=$Mode  tier=$Tier  concurrency=$Concurrency  warmup=${WarmupSec}s  duration=${DurationSec}s  repeats=$Repeats  arm-shard=$ArmShard$(if ($ArmContains) { "  arm-contains=$ArmContains" })$(if ($ArmExcludes) { "  arm-excludes=$ArmExcludes" })$(if ($PlatformStack) { '  stack=platform' } else { '  stack=managed (shipping default)' })" -ForegroundColor Cyan
Write-Host ''

if (-not $SkipBuild) {
    Write-Host 'Building Release...' -ForegroundColor Cyan
    & dotnet build -c Release $project --warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'RpsLoadProbe build failed' }

    # Modes whose arm set contains a shipped-CLI twin. TitaniumCliHost locates titanium.dll, so the
    # CLI must be built first or every twp-cli-* arm fails to start. compare-tls-cost carries the
    # shipped-CLI resumption row (twp-cli-reverse-http1-tls-nc-resume); omitting it here made that
    # row exit early with "Could not locate titanium.dll" and leave the shard with no rows.
    $needsCli = $Mode -match '^(compare-editions|compare-cli|compare-bulk|compare-tunnels|compare-scale|compare-tls-cost|twp-cli-)'
    if ($needsCli) {
        $cliProj = Join-Path $repoRoot 'src/Titanium.Cli/Titanium.Cli.csproj'
        Write-Host 'Building Titanium.Cli Release...' -ForegroundColor Cyan
        & dotnet build -c Release $cliProj --warnaserror
        if ($LASTEXITCODE -ne 0) { throw 'Titanium.Cli build failed' }

        # Script edition arms need Lua + Wasmtime natives beside titanium.dll (same as E2E CI).
        $needsScriptNatives = $Mode -eq 'compare-editions' -or $Mode -match 'twp-cli-script-'
        if ($needsScriptNatives) {
            $cliDll = Get-ChildItem -Recurse -Filter titanium.dll (Join-Path $repoRoot 'src/Titanium.Cli/bin/Release') |
                Select-Object -First 1
            if (-not $cliDll) { throw 'titanium.dll not found after CLI build' }
            $rid = if ($IsWindows) { 'win-x64' }
                elseif ($IsMacOS) {
                    if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'osx-arm64' } else { 'osx-x64' }
                }
                else {
                    if ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'linux-arm64' } else { 'linux-x64' }
                }
            $bundle = Join-Path $repoRoot 'tools/packaging/bundle-scripting-native.ps1'
            Write-Host "Bundling scripting natives ($rid) beside CLI..." -ForegroundColor Cyan
            & pwsh $bundle -Rid $rid -PublishDir $cliDll.DirectoryName -Strict
            if ($LASTEXITCODE -ne 0) { throw 'bundle-scripting-native.ps1 failed' }
        }
    }

    $needsPlus = $Mode -match '^(compare-editions|twp-cli-plus-)'
    if ($needsPlus) {
        $plusProj = Join-Path $repoRoot 'src/Titanium.Plus/Titanium.Plus.csproj'
        if (Test-Path $plusProj) {
            Write-Host 'Building Titanium.Plus Release...' -ForegroundColor Cyan
            & dotnet build -c Release $plusProj --warnaserror
            if ($LASTEXITCODE -ne 0) { throw 'Titanium.Plus build failed' }
        }
    }
}

$probeCmd = $null
$probePrefix = @()
# Prefer the host-native apphost. A Windows bind-mount can leave RpsLoadProbe.exe
# beside a Linux apphost; running the .exe under Docker/Linux fails immediately.
$onWindows = [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
    [System.Runtime.InteropServices.OSPlatform]::Windows)
if ($onWindows -and (Test-Path $exeWin)) {
    $probeCmd = $exeWin
}
elseif (-not $onWindows -and (Test-Path $exeUnix)) {
    $probeCmd = $exeUnix
}
else {
    # Fallback: run the built DLL via the host (covers some RID-less publish layouts).
    $dll = Join-Path $outDir 'RpsLoadProbe.dll'
    if (-not (Test-Path $dll)) { throw "RpsLoadProbe binary not found under $outDir" }
    $probeCmd = 'dotnet'
    $probePrefix = @($dll)
}

New-Item -ItemType Directory -Path $ResultsDir -Force | Out-Null

$probeArgs = $probePrefix + @(
    '--ramp',
    '--mode', $Mode,
    '--tier', $Tier,
    '--concurrency', $Concurrency,
    '--warmup-sec', $WarmupSec,
    '--duration-sec', $DurationSec,
    '--repeats', $Repeats,
    '--arm-shard', $ArmShard,
    '--results-dir', $ResultsDir,
    '--method', $Method,
    '--delay-ms', $DelayMs,
    '--loss-percent', $LossPercent
)
# RPS_CLIENT_TLS / TWP_PROBE_CLIENT_TLS select the load-generator TLS stack. 'managed' is the
# TitaniumHttpHandler path (labelled titanium-httpclient) and skips the macOS platform TLS 1.3
# problem, so the macOS legs can run the TCP TLS rows. Empty keeps dotnet-httpclient.
$clientTls = if ($env:RPS_CLIENT_TLS) { $env:RPS_CLIENT_TLS.Trim().ToLowerInvariant() } else { '' }
if ($clientTls -and $clientTls -ne 'dotnet' -and $clientTls -ne 'default') {
    if ($clientTls -ne 'managed') { throw "RPS_CLIENT_TLS must be managed or dotnet (got '$clientTls')" }
    $probeArgs += @('--client-tls', 'managed')
}
# Shipping default is the managed TLS/QUIC stack, so only the platform side passes a flag. Read
# RPS_PLATFORM_STACK too, so a workflow can select the stack with an env var like the other inputs.
if ($PlatformStack -or ($env:RPS_PLATFORM_STACK -and $env:RPS_PLATFORM_STACK -notin @('0', 'false', 'False'))) {
    $probeArgs += '--platform-stack'
}
if ($ArmContains) {
    $probeArgs += @('--arm-contains', $ArmContains)
}
if ($ArmExcludes) {
    $probeArgs += @('--arm-excludes', $ArmExcludes)
}
if ($ResponseBytes -gt 0) {
    $probeArgs += @('--response-bytes', $ResponseBytes)
}
if ($RequestBytes -gt 0) {
    $probeArgs += @('--request-bytes', $RequestBytes)
}
if ($NoKeepAlive) {
    $probeArgs += '--no-keepalive'
}
if ($NginxPath) {
    $probeArgs += @('--nginx-path', $NginxPath)
}
if ($HaproxyPath) {
    $probeArgs += @('--haproxy-path', $HaproxyPath)
}
if ($EnvoyPath) {
    $probeArgs += @('--envoy-path', $EnvoyPath)
}
if ($NoStopOnSloFail) {
    $probeArgs += '--no-stop-on-slo-fail'
}
if ($ArmTimeoutMin -gt 0) {
    $probeArgs += @('--arm-timeout-min', $ArmTimeoutMin)
}

# Roll the framework-dependent net10.0 probe onto the newest installed major runtime
# (.NET 11 when present). Do not set this for the SDK build above — that would roll the
# .NET 10 SDK host onto the 11 runtime and can break `dotnet build`.
$prevRollForward = $env:DOTNET_ROLL_FORWARD
$env:DOTNET_ROLL_FORWARD = 'LatestMajor'
# macOS .NET 11 needs System.Net.Security.UseNetworkFramework for SslStream to negotiate TLS 1.3,
# but that backend is blocked upstream (dotnet/runtime#138774: ~1-2 concurrent TLS 1.3 handshakes
# per process, plus an unauthenticated Kestrel crash on TCP RST). TCP TLS rows are skipped on macOS
# unless TWP_RPS_ALLOW_MACOS_TLS13=1; the probe applies that filter itself.
# An explicit DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK is honoured, not overwritten (same rule
# as Program.cs), so a run can deliberately select Secure Transport (=0) for diagnosis.
$prevNetworkFramework = $env:DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK
$enableMacTls13 = ($PSVersionTable.PSVersion.Major -ge 6) -and $IsMacOS -and
    [string]::IsNullOrEmpty($prevNetworkFramework)
if ($enableMacTls13) {
    $env:DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK = '1'
}
# macOS: put the probe's own folder on DYLD_FALLBACK_LIBRARY_PATH before the probe starts so
# Http3NativeBootstrap.EnsureAppLocalMsQuicVisible finds an app-local libmsquic.dylib there
# instead of re-launching the probe as a parent + child pair.
$prevDyldFallback = $env:DYLD_FALLBACK_LIBRARY_PATH
$probeDirForDyld = if ($probeCmd -eq 'dotnet' -and $probePrefix.Count -gt 0) {
    Split-Path -Parent $probePrefix[0]
}
elseif ($probeCmd -ne 'dotnet') {
    Split-Path -Parent $probeCmd
}
else {
    $null
}
if (($PSVersionTable.PSVersion.Major -ge 6) -and $IsMacOS -and $probeDirForDyld) {
    $probeDirForDyld = [System.IO.Path]::GetFullPath($probeDirForDyld).TrimEnd('/')
    $dyldParts = @($prevDyldFallback -split ':' | Where-Object { $_ })
    if ($dyldParts -notcontains $probeDirForDyld) {
        $env:DYLD_FALLBACK_LIBRARY_PATH = if ($dyldParts.Count -gt 0) {
            "${probeDirForDyld}:" + ($dyldParts -join ':')
        }
        else {
            $probeDirForDyld
        }
    }
}
try {
    & $probeCmd @probeArgs
    if ($LASTEXITCODE -ne 0) { throw "RpsLoadProbe exited with code $LASTEXITCODE" }
}
finally {
    if ($null -eq $prevRollForward) {
        Remove-Item Env:\DOTNET_ROLL_FORWARD -ErrorAction SilentlyContinue
    }
    else {
        $env:DOTNET_ROLL_FORWARD = $prevRollForward
    }
    if ($enableMacTls13) {
        if ($null -eq $prevNetworkFramework) {
            Remove-Item Env:\DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK -ErrorAction SilentlyContinue
        }
        else {
            $env:DOTNET_SYSTEM_NET_SECURITY_USENETWORKFRAMEWORK = $prevNetworkFramework
        }
    }
    if ($null -eq $prevDyldFallback) {
        Remove-Item Env:\DYLD_FALLBACK_LIBRARY_PATH -ErrorAction SilentlyContinue
    }
    else {
        $env:DYLD_FALLBACK_LIBRARY_PATH = $prevDyldFallback
    }
}

if ($BombardierCheck) {
    $bombardier = Get-Command bombardier -ErrorAction SilentlyContinue
    if (-not $bombardier) {
        Write-Host 'bombardier not on PATH; skipping optional check. Install from https://github.com/codesenberg/bombardier/releases' -ForegroundColor DarkYellow
    }
    else {
        Write-Host ''
        Write-Host 'Optional bombardier check: start --serve in another terminal, then for example:' -ForegroundColor Cyan
        Write-Host '  bombardier -c 256 -d 30s -l http://127.0.0.1:<listen>/'
    }
}

Write-Host ''
Write-Host "Results: $ResultsDir" -ForegroundColor Green
Get-ChildItem $ResultsDir -Filter 'rps-ramp-*.csv' |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 3 |
    ForEach-Object { Write-Host "  $($_.FullName)" }
