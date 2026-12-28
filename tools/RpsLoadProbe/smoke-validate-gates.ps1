# Smoke-test post-ramp gate scripts with synthetic CSVs (seconds, not hours).
# Catches PowerShell/runtime bugs (e.g. List unwrap → fixed-size .Add) before GHA burns a full ramp.
# Usage: pwsh tools/RpsLoadProbe/smoke-validate-gates.ps1

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("twp-gate-smoke-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp -Force | Out-Null

$header = 'timestamp_utc,arm,generator,concurrency,duration_s,ok,errors,rps,error_rate_pct,p50_ms,p99_ms,max_ms,meets_slo,nginx_version,haproxy_version,envoy_version,yarp_version,http_versions,max_cached_connections,method,response_bytes,request_bytes,delay_ms,loss_percent,keepalive,proxy_rss_peak_bytes,proxy_cpu_avg_pct,sample_cpu_count'

function New-Row([string] $arm, [int] $concurrency, [double] $rps, [int] $meetsSlo = 1, [int] $errors = 0) {
    $ts = [DateTime]::UtcNow.ToString('o')
    return "$ts,$arm,dotnet-httpclient,$concurrency,8.0,100,$errors,$rps,0.0000,1.0,2.0,3.0,$meetsSlo,,,,,,2.0,,GET,65536,0,0,0.00,1,,,"
}

function New-RatioRow([string] $arm, [int] $concurrency, [double] $rps, [int] $responseBytes, [double] $p99, [long] $rss) {
    $ts = [DateTime]::UtcNow.ToString('o')
    return "$ts,$arm,dotnet-httpclient,$concurrency,8.0,100,0,$rps,0.0000,1.0,$p99,$p99,1,,,,,2.0,,GET,$responseBytes,0,0,0.00,1,$rss,,"
}

# Same column order as New-Row, with http_versions (column 18) set to the given hint.
function New-VersionRow([string] $arm, [int] $concurrency, [double] $rps, [string] $versionHint, [int] $meetsSlo = 1) {
    $ts = [DateTime]::UtcNow.ToString('o')
    return "$ts,$arm,dotnet-httpclient,$concurrency,8.0,100,0,$rps,0.0000,1.0,2.0,3.0,$meetsSlo,,,,,$versionHint,,GET,65536,0,0,0.00,1,,,"
}

function Write-Fixture([string] $path, [string[]] $rows) {
    @(,$header) + $rows | Set-Content -Path $path -Encoding utf8
}

try {
    Write-Host '=== smoke: validate-lossy-arch-gates (lossy + arch) ===' -ForegroundColor Cyan
    $lossyCsv = Join-Path $tmp 'lossy.csv'
    Write-Fixture $lossyCsv @(
        (New-Row 'twp-reverse-http3-cleartext-lossy' 64 400),
        (New-Row 'yarp-reverse-http3-cleartext-lossy' 64 500),
        (New-Row 'twp-reverse-http2-to-https-lossy' 64 100),
        (New-Row 'yarp-reverse-http2-to-https-lossy' 64 120)
    )
    & pwsh -NoProfile -File (Join-Path $root 'validate-lossy-arch-gates.ps1') -CsvPath $lossyCsv -Suite lossy
    if ($LASTEXITCODE -ne 0) { throw "lossy gate smoke failed (exit $LASTEXITCODE)" }

    $archCsv = Join-Path $tmp 'arch.csv'
    Write-Fixture $archCsv @(
        (New-Row 'twp-reverse-http2-to-https-slow256k' 64 50),
        (New-Row 'yarp-reverse-http2-to-https-slow256k' 64 55),
        (New-Row 'twp-reverse-http2-to-https-early64k' 64 200),
        (New-Row 'yarp-reverse-http2-to-https-early64k' 64 180),
        (New-Row 'twp-reverse-http2-duplex-h2' 32 10),
        (New-Row 'yarp-reverse-http2-to-https-duplex-h2' 32 0 0),
        (New-Row 'twp-reverse-http1-tls-duplex-ws' 64 1000),
        (New-Row 'yarp-reverse-http1-tls-duplex-ws' 64 900)
    )
    & pwsh -NoProfile -File (Join-Path $root 'validate-lossy-arch-gates.ps1') -CsvPath $archCsv -Suite arch
    if ($LASTEXITCODE -ne 0) { throw "arch gate smoke failed (exit $LASTEXITCODE)" }

    Write-Host '=== smoke: validate-heavier-yarp-gates ===' -ForegroundColor Cyan
    $bodiesCsv = Join-Path $tmp 'bodies.csv'
    Write-Fixture $bodiesCsv @(
        (New-Row 'twp-reverse-http1-tls-body64k' 64 9000),
        (New-Row 'yarp-reverse-http1-tls-body64k' 64 8000),
        (New-Row 'twp-reverse-http2-to-https-body256k' 64 1000),
        (New-Row 'yarp-reverse-http2-to-https-body256k' 64 1100)
    )
    & pwsh -NoProfile -File (Join-Path $root 'validate-heavier-yarp-gates.ps1') -CsvPath $bodiesCsv -NameSuffix body64k
    if ($LASTEXITCODE -ne 0) { throw "heavier body64k smoke failed (exit $LASTEXITCODE)" }
    & pwsh -NoProfile -File (Join-Path $root 'validate-heavier-yarp-gates.ps1') -CsvPath $bodiesCsv -NameSuffix body256k
    if ($LASTEXITCODE -ne 0) { throw "heavier body256k smoke failed (exit $LASTEXITCODE)" }

    Write-Host '=== smoke: validate-grpc-yarp-gates (parse-only / skip-ok) ===' -ForegroundColor Cyan
    $grpcCsv = Join-Path $tmp 'grpc.csv'
    # Empty-ish: script should SKIP pairs not present, not crash.
    Write-Fixture $grpcCsv @((New-Row 'twp-grpc-placeholder' 64 1))
    & pwsh -NoProfile -File (Join-Path $root 'validate-grpc-yarp-gates.ps1') -CsvPath $grpcCsv
    if ($LASTEXITCODE -ne 0) { throw "grpc gate smoke failed (exit $LASTEXITCODE)" }

    Write-Host '=== smoke: validate-realworld-gates ===' -ForegroundColor Cyan
    $bulkCsv = Join-Path $tmp 'bulk.csv'
    Write-Fixture $bulkCsv @(
        (New-Row 'twp-reverse-http1-tls-bulk4m' 64 900),
        (New-Row 'yarp-reverse-http1-tls-bulk4m' 64 1000),
        (New-Row 'twp-reverse-http3-cleartext-upload4m' 64 400),
        (New-Row 'yarp-reverse-http3-cleartext-upload4m' 64 450)
    )
    & pwsh -NoProfile -File (Join-Path $root 'validate-realworld-gates.ps1') -CsvPath $bulkCsv -Suite bulk
    if ($LASTEXITCODE -ne 0) { throw "bulk real-world smoke failed (exit $LASTEXITCODE)" }

    $sseCsv = Join-Path $tmp 'sse.csv'
    Write-Fixture $sseCsv @(
        (New-Row 'twp-reverse-http2-cleartext-sse' 64 500),
        (New-Row 'yarp-reverse-http2-sse' 64 600)
    )
    & pwsh -NoProfile -File (Join-Path $root 'validate-realworld-gates.ps1') -CsvPath $sseCsv -Suite sse
    if ($LASTEXITCODE -ne 0) { throw "sse real-world smoke failed (exit $LASTEXITCODE)" }

    # A row whose peer ran but whose TWP arm never appears in the CSV is a wiring defect (renamed
    # or mis-sharded arm), not a throughput number, and must fail rather than silently skip.
    $bulkAbsentTwp = Join-Path $tmp 'bulk-absent-twp.csv'
    Write-Fixture $bulkAbsentTwp @(
        (New-Row 'yarp-reverse-http2-bulk4m' 64 1000)
    )
    $absentOut = & pwsh -NoProfile -File (Join-Path $root 'validate-realworld-gates.ps1') -CsvPath $bulkAbsentTwp -Suite bulk -Concurrency 64 *>&1 |
        ForEach-Object { Write-Host $_; "$_" } | Out-String
    if ($LASTEXITCODE -eq 0) { throw 'bulk gate must fail when the peer ran but the TWP arm is absent from the CSV' }
    if ($absentOut -notmatch 'twp-reverse-http2-cleartext-bulk4m') {
        throw "absent-TWP failure message did not name the missing arm: $absentOut"
    }
    if ($absentOut -match '\{0\}|\{1\}') {
        throw "absent-TWP failure message leaked a format placeholder: $absentOut"
    }

    $tunnelCsv = Join-Path $tmp 'tunnels.csv'
    Write-Fixture $tunnelCsv @(
        (New-Row 'twp-connect-tunnel' 64 4000),
        (New-Row 'twp-cli-connect-tunnel' 64 5000),
        (New-Row 'twp-socks5-tunnel' 64 3000),
        (New-Row 'twp-cli-socks5-tunnel' 64 3500)
    )
    & pwsh -NoProfile -File (Join-Path $root 'validate-realworld-gates.ps1') -CsvPath $tunnelCsv -Suite tunnels
    if ($LASTEXITCODE -ne 0) { throw "tunnel real-world smoke failed (exit $LASTEXITCODE)" }

    $scaleCsv = Join-Path $tmp 'scale.csv'
    Write-Fixture $scaleCsv @(
        (New-Row 'twp-reverse-http1-tls-c2048-mixed' 64 2000),
        (New-Row 'twp-reverse-http1-tls-abort-storm' 64 900),
        (New-VersionRow 'twp-reverse-http1-tls-expect-continue' 64 3000 '1.1-expect100-interim9000')
    )
    & pwsh -NoProfile -File (Join-Path $root 'validate-realworld-gates.ps1') -CsvPath $scaleCsv -Suite scale
    if ($LASTEXITCODE -ne 0) { throw "scale real-world smoke failed (exit $LASTEXITCODE)" }

    # An expect-100 row that never saw an interim response measured the client fallback, not the proxy.
    $scaleFallbackCsv = Join-Path $tmp 'scale-fallback.csv'
    Write-Fixture $scaleFallbackCsv @(
        (New-VersionRow 'twp-reverse-http1-tls-expect-continue' 64 15 '1.1-expect100-nointerim')
    )
    & pwsh -NoProfile -File (Join-Path $root 'validate-realworld-gates.ps1') -CsvPath $scaleFallbackCsv -Suite scale
    if ($LASTEXITCODE -eq 0) { throw 'expect-100 without an interim response must fail the gate' }

    # A leak verdict in http_versions must fail the scale gate.
    $scaleLeakCsv = Join-Path $tmp 'scale-leak.csv'
    $ts = [DateTime]::UtcNow.ToString('o')
    # Same column order as New-Row, with http_versions (column 18) carrying the leak verdict.
    $leakRow = "$ts,twp-reverse-http1-tls-abort-storm,scale-abort-storm,64,8.0,100,0,900,0.0000,1.0,2.0,3.0,1,,,,,abort-leak-fd900+rss180pct,,GET,262144,0,0,0.00,1,,,"
    Write-Fixture $scaleLeakCsv @($leakRow)
    & pwsh -NoProfile -File (Join-Path $root 'validate-realworld-gates.ps1') -CsvPath $scaleLeakCsv -Suite scale
    if ($LASTEXITCODE -eq 0) { throw 'scale leak verdict must fail the gate' }

    Write-Host '=== smoke: validate-managed-vs-platform ===' -ForegroundColor Cyan
    $ratioScript = Join-Path $root 'validate-managed-vs-platform.ps1'
    $managedLinux = Join-Path $tmp 'managed-linux.csv'
    $platformLinux = Join-Path $tmp 'platform-linux.csv'
    Write-Fixture $managedLinux @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 1050 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http2' 64 1030 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http3-cleartext' 64 1100 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http3-cleartext-body256k' 64 950 262144 2.0 1000),
        (New-RatioRow 'twp-reverse-http1' 64 500 64 2.0 1000)
    )
    Write-Fixture $platformLinux @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http2' 64 1000 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http3-cleartext' 64 1000 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http3-cleartext-body256k' 64 1000 262144 2.0 1000),
        (New-RatioRow 'twp-reverse-http1' 64 1000 64 2.0 1000)
    )
    & pwsh -NoProfile -File $ratioScript -ManagedCsv $managedLinux -PlatformCsv $platformLinux -Os linux -LinuxTransport Epoll
    if ($LASTEXITCODE -ne 0) { throw "linux epoll managed-vs-platform smoke failed (exit $LASTEXITCODE)" }

    $managedWin = Join-Path $tmp 'managed-win.csv'
    $platformWin = Join-Path $tmp 'platform-win.csv'
    Write-Fixture $managedWin @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 980 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http2' 64 980 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http3-cleartext' 64 1050 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http3-cleartext-body64k' 64 1000 65536 2.0 1000)
    )
    Write-Fixture $platformWin @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http2' 64 1000 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http3-cleartext' 64 1000 64 2.0 1000),
        (New-RatioRow 'twp-reverse-http3-cleartext-body64k' 64 1000 65536 2.0 1000)
    )
    & pwsh -NoProfile -File $ratioScript -ManagedCsv $managedWin -PlatformCsv $platformWin -Os windows
    if ($LASTEXITCODE -ne 0) { throw "windows managed-vs-platform smoke failed (exit $LASTEXITCODE)" }

    $managedMac = Join-Path $tmp 'managed-mac.csv'
    $platformMac = Join-Path $tmp 'platform-mac.csv'
    $nativeMac = Join-Path $tmp 'native-mac.csv'
    Write-Fixture $managedMac @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.06 105)
    )
    Write-Fixture $platformMac @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 900 64 2.00 100)
    )
    Write-Fixture $nativeMac @(
        (New-RatioRow 'nginx-reverse-http1-tls' 64 1000 64 2.00 100)
    )
    & pwsh -NoProfile -File $ratioScript -ManagedCsv $managedMac -PlatformCsv $platformMac -NativeCsv $nativeMac -Os macos
    if ($LASTEXITCODE -ne 0) { throw "macos managed-vs-platform smoke failed (exit $LASTEXITCODE)" }

    $h1Managed = Join-Path $tmp 'h1-managed.csv'
    $h1Platform = Join-Path $tmp 'h1-platform.csv'
    Write-Fixture $h1Managed @((New-RatioRow 'twp-reverse-http1-tls' 64 1070 64 2.0 1000))
    Write-Fixture $h1Platform @((New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.0 1000))
    & pwsh -NoProfile -File $ratioScript -ManagedCsv $h1Managed -PlatformCsv $h1Platform -Os linux -LinuxTransport Epoll
    if ($LASTEXITCODE -ne 0) { throw "linux epoll 1.07x H1 should pass (exit $LASTEXITCODE)" }
    & pwsh -NoProfile -File $ratioScript -ManagedCsv $h1Managed -PlatformCsv $h1Platform -Os linux -LinuxTransport IoUring
    if ($LASTEXITCODE -eq 0) { throw 'linux iouring 1.07x H1 should fail the 1.10 floor' }

    $p99Managed = Join-Path $tmp 'p99-managed.csv'
    $p99Platform = Join-Path $tmp 'p99-platform.csv'
    Write-Fixture $p99Managed @((New-RatioRow 'twp-reverse-http1-tls' 64 1100 64 2.10 1000))
    Write-Fixture $p99Platform @((New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.00 1000))
    & pwsh -NoProfile -File $ratioScript -ManagedCsv $p99Managed -PlatformCsv $p99Platform -Os linux -LinuxTransport Epoll
    if ($LASTEXITCODE -eq 0) { throw 'p99 +5% should fail the +3% gate' }

    # With repeats, the gate scores medians. One noisy repeat must not decide the verdict: the
    # median p99 here is +0%, and a gate that scored the single fastest repeat per side would take
    # the managed +9% outlier instead and fail a stack that is statistically identical.
    $p99MedManaged = Join-Path $tmp 'p99-med-managed.csv'
    $p99MedPlatform = Join-Path $tmp 'p99-med-platform.csv'
    Write-Fixture $p99MedManaged @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 1100 64 2.00 1000),
        (New-RatioRow 'twp-reverse-http1-tls' 64 1100 64 2.18 1000),
        (New-RatioRow 'twp-reverse-http1-tls' 64 1100 64 2.00 1000)
    )
    Write-Fixture $p99MedPlatform @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.00 1000),
        (New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.00 1000),
        (New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.00 1000)
    )
    & pwsh -NoProfile -File $ratioScript -ManagedCsv $p99MedManaged -PlatformCsv $p99MedPlatform -Os linux -LinuxTransport Epoll
    if ($LASTEXITCODE -ne 0) { throw 'median p99 +0% across repeats must pass the +3% gate' }

    # Errors are not a median: one failing repeat out of three must still fail the zero-error gate.
    $errManaged = Join-Path $tmp 'err-managed.csv'
    $errPlatform = Join-Path $tmp 'err-platform.csv'
    Write-Fixture $errManaged @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 1100 64 2.00 1000),
        "$([DateTime]::UtcNow.ToString('o')),twp-reverse-http1-tls,dotnet-httpclient,64,8.0,100,7,1090,6.4000,1.0,2.0,2.0,1,,,,,2.0,,GET,64,0,0,0.00,1,1000,,",
        (New-RatioRow 'twp-reverse-http1-tls' 64 1100 64 2.00 1000)
    )
    Write-Fixture $errPlatform @(
        (New-RatioRow 'twp-reverse-http1-tls' 64 1000 64 2.00 1000)
    )
    & pwsh -NoProfile -File $ratioScript -ManagedCsv $errManaged -PlatformCsv $errPlatform -Os linux -LinuxTransport Epoll
    if ($LASTEXITCODE -eq 0) { throw 'one repeat with errors must fail the zero-error gate (errors are not a median)' }

    Write-Host '=== smoke: validate-cli-parity ===' -ForegroundColor Cyan
    $cliScript = Join-Path $root 'validate-cli-parity.ps1'
    $cliCsv = Join-Path $tmp 'cli.csv'
    Write-Fixture $cliCsv @(
        (New-Row 'twp-reverse-http1' 64 9000),
        (New-Row 'twp-cli-reverse-http1' 64 8800),
        (New-Row 'twp-reverse-http1-tls' 64 7000),
        (New-Row 'twp-cli-reverse-http1-tls' 64 6900),
        (New-Row 'twp-reverse-http2' 64 5000),
        (New-Row 'twp-cli-reverse-http2' 64 4800),
        (New-Row 'twp-reverse-http3-cleartext' 64 3000),
        (New-Row 'twp-cli-reverse-http3-cleartext' 64 2900)
    )
    & pwsh -NoProfile -File $cliScript -CsvPath $cliCsv -Concurrency 64
    if ($LASTEXITCODE -ne 0) { throw "CLI parity smoke failed (exit $LASTEXITCODE)" }

    # A CLI arm that measured 0 RPS with errors is exactly what a broken CLI wiring looks like.
    $cliBroken = Join-Path $tmp 'cli-broken.csv'
    Write-Fixture $cliBroken @(
        (New-Row 'twp-reverse-http1' 64 9000),
        (New-Row 'twp-cli-reverse-http1' 64 0 1 1000),
        (New-Row 'twp-reverse-http1-tls' 64 7000),
        (New-Row 'twp-cli-reverse-http1-tls' 64 6900),
        (New-Row 'twp-reverse-http2' 64 5000),
        (New-Row 'twp-cli-reverse-http2' 64 4800),
        (New-Row 'twp-reverse-http3-cleartext' 64 3000),
        (New-Row 'twp-cli-reverse-http3-cleartext' 64 2900)
    )
    & pwsh -NoProfile -File $cliScript -CsvPath $cliBroken -Concurrency 64
    if ($LASTEXITCODE -eq 0) { throw 'CLI parity must fail a CLI arm that measured 0 RPS with errors' }

    # A partial pair (library row, CLI arm absent) must fail rather than being skipped.
    $cliPartial = Join-Path $tmp 'cli-partial.csv'
    Write-Fixture $cliPartial @(
        (New-Row 'twp-reverse-http1' 64 9000),
        (New-Row 'twp-cli-reverse-http1' 64 8800),
        (New-Row 'twp-reverse-http2' 64 5000)
    )
    & pwsh -NoProfile -File $cliScript -CsvPath $cliPartial -Concurrency 64
    if ($LASTEXITCODE -eq 0) { throw 'CLI parity must fail a partial pair (H2 library row with no CLI twin)' }

    Write-Host 'All post-ramp gate smokes passed.' -ForegroundColor Green
}
finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}
