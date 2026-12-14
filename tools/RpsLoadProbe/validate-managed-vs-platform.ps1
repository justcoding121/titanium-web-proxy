# Score Managed ÷ Platform sustain against the OS pass floors.
# Usage:
#   pwsh -NoProfile -File tools/RpsLoadProbe/validate-managed-vs-platform.ps1 `
#     -ManagedCsv managed.csv -PlatformCsv platform.csv [-Os linux|windows|macos] `
#     [-LinuxTransport Auto|Epoll|IoUring|NetworkStream] [-NativeCsv native.csv]
#
# Floors (peak shared-concurrency RPS, Managed ÷ Platform):
#   Linux  H1 TLS  >= 1.05 (Auto, Epoll, NetworkStream) or >= 1.10 (IoUring)
#          H2 TLS  >= 1.03
#          H3      >= 1.10, H3 bulk >= 0.95
#   Windows TLS (H1 or H2) >= 0.98
#           H3 >= 1.05, H3 bulk >= 1.00
#   macOS  no Managed÷Platform RPS floor. Quality gates still apply.
#          With -NativeCsv, the same quality gates score the managed run against each
#          native peer (0% errors, p99 <= +3%, RSS peak <= +5%).
# Plaintext arms are reported and quality-checked, with no RPS floor.
# Exit 0 when every paired arm passes, 1 when a floor fails, 2 when nothing paired.

param(
    [Parameter(Mandatory)][string] $ManagedCsv,
    [Parameter(Mandatory)][string] $PlatformCsv,
    [string] $NativeCsv = '',
    [ValidateSet('', 'linux', 'windows', 'macos')][string] $Os = '',
    [ValidateSet('Auto', 'Epoll', 'IoUring', 'NetworkStream')][string] $LinuxTransport = 'Auto'
)

$ErrorActionPreference = 'Stop'

function Resolve-GateOs([string] $requested) {
    if (-not [string]::IsNullOrWhiteSpace($requested)) { return $requested }
    if ($IsLinux) { return 'linux' }
    if ($IsMacOS) { return 'macos' }
    if ($IsWindows) { return 'windows' }
    return 'linux'
}

function Get-ClientKind([string] $arm) {
    $name = $arm.ToLowerInvariant()
    foreach ($prefix in @('twp-mitm-full-', 'twp-mitm-', 'twp-cli-', 'twp-', 'yarp-', 'nginx-', 'haproxy-', 'envoy-')) {
        if ($name.StartsWith($prefix)) {
            $name = $name.Substring($prefix.Length)
            break
        }
    }
    if ($name.StartsWith('reverse-')) { $name = $name.Substring('reverse-'.Length) }
    if ($name.StartsWith('http3')) { return 'h3' }
    if ($name.StartsWith('http2')) { return 'h2tls' }
    if ($name.StartsWith('http11')) { return 'h1tls' }
    if ($name.StartsWith('h2c')) { return 'h2c' }
    if ($name.StartsWith('http1-tls') -or $name.StartsWith('http1-mitm')) { return 'h1tls' }
    if ($name.StartsWith('http1-to-h2c') -or $name.StartsWith('http1-to-http3')) { return 'h1tls' }
    if ($name.StartsWith('http1')) { return 'h1plain' }
    return 'other'
}

function Test-IsBulk([string] $arm, [int] $responseBytes) {
    if ($responseBytes -ge 8192) { return $true }
    $name = $arm.ToLowerInvariant()
    return $name.Contains('-body') -or $name.Contains('bulk')
}

function Get-RpsFloor([string] $gateOs, [string] $transport, [string] $kind, [bool] $bulk) {
    if ($gateOs -eq 'linux') {
        if ($kind -eq 'h3') { if ($bulk) { return 0.95 } else { return 1.10 } }
        if ($kind -eq 'h2tls') { return 1.03 }
        if ($kind -eq 'h1tls') { if ($transport -eq 'IoUring') { return 1.10 } else { return 1.05 } }
        return $null
    }
    if ($gateOs -eq 'windows') {
        if ($kind -eq 'h3') { if ($bulk) { return 1.00 } else { return 1.05 } }
        if ($kind -eq 'h1tls' -or $kind -eq 'h2tls') { return 0.98 }
        return $null
    }
    return $null
}

function Get-BestByConcurrency($rows) {
    # Every repeat of an arm at one concurrency, kept so the gate can score medians. A gate that
    # compared the single repeat that happened to peak took the p99 of the *fastest* sample on
    # each side, so two statistically identical stacks differed by one repeat's tail noise.
    $byArm = @{}
    foreach ($row in @($rows)) {
        $arm = [string]$row.arm
        if (-not $byArm.ContainsKey($arm)) { $byArm[$arm] = @{} }
        $concurrency = [string]$row.concurrency
        if (-not $byArm[$arm].ContainsKey($concurrency)) {
            $byArm[$arm][$concurrency] = [System.Collections.Generic.List[object]]::new()
        }
        $byArm[$arm][$concurrency].Add($row)
    }
    return $byArm
}

function Get-RowMedian($repeats, [string] $field) {
    $values = @()
    foreach ($row in @($repeats)) {
        $text = [string]$row.$field
        if ([string]::IsNullOrWhiteSpace($text)) { continue }
        $values += [double]$text
    }
    if ($values.Count -eq 0) { return $null }
    $sorted = @($values | Sort-Object)
    $mid = [int][math]::Floor(($sorted.Count - 1) / 2)
    if ($sorted.Count % 2 -eq 0 -and $sorted.Count -ge 2) {
        return ($sorted[$mid] + $sorted[$mid + 1]) / 2
    }
    return $sorted[$mid]
}

function Get-SharedPeak($leftByArm, $rightByArm, [string] $arm) {
    if (-not $leftByArm.ContainsKey($arm) -or -not $rightByArm.ContainsKey($arm)) { return $null }
    $best = $null
    foreach ($concurrency in @($leftByArm[$arm].Keys)) {
        if (-not $rightByArm[$arm].ContainsKey($concurrency)) { continue }
        # Peak is the median RPS of the repeats on this side, at a concurrency both sides ran.
        $rps = Get-RowMedian $leftByArm[$arm][$concurrency] 'rps'
        if ($null -eq $rps) { continue }
        if ($null -eq $best -or $rps -gt [double]$best.Rps) {
            $best = [pscustomobject]@{
                Concurrency = $concurrency
                Rps         = $rps
                Left        = Get-MedianSample $leftByArm[$arm][$concurrency]
                Right       = Get-MedianSample $rightByArm[$arm][$concurrency]
            }
        }
    }
    return $best
}

function Get-RowExtreme($repeats, [string] $field, [string] $kind) {
    # Worst-valued sample for this field, so a gate on "zero errors" cannot be satisfied by a median
    # that hides one bad repeat.
    $values = @()
    foreach ($row in @($repeats)) {
        $text = [string]$row.$field
        if ([string]::IsNullOrWhiteSpace($text)) { continue }
        $values += [double]$text
    }
    if ($values.Count -eq 0) { return $null }
    if ($kind -eq 'max') { return ($values | Measure-Object -Maximum).Maximum }
    return ($values | Measure-Object -Minimum).Minimum
}

function Get-MedianSample($repeats) {
    # A synthetic row carrying the per-repeat medians for throughput and latency, so quality is
    # scored median-vs-median; error columns take the worst repeat, so one failing repeat fails.
    $rps = Get-RowMedian $repeats 'rps'
    $p99 = Get-RowMedian $repeats 'p99_ms'
    $rss = Get-RowMedian $repeats 'proxy_rss_peak_bytes'
    $errors = Get-RowExtreme $repeats 'errors' 'max'
    $rate = Get-RowExtreme $repeats 'error_rate_pct' 'max'
    $bytes = Get-RowMedian $repeats 'response_bytes'
    $first = @($repeats)[0]
    return [pscustomobject]@{
        arm                  = [string]$first.arm
        concurrency          = [string]$first.concurrency
        rps                  = if ($null -eq $rps) { '' } else { $rps }
        p99_ms               = if ($null -eq $p99) { '' } else { $p99 }
        proxy_rss_peak_bytes = if ($null -eq $rss) { '' } else { $rss }
        errors               = if ($null -eq $errors) { '' } else { $errors }
        error_rate_pct       = if ($null -eq $rate) { '' } else { $rate }
        response_bytes       = if ($null -eq $bytes) { '' } else { $bytes }
    }
}

function Get-QualityNote($left, $right) {
    $notes = New-Object System.Collections.Generic.List[string]
    $leftErrors = [double]$left.errors
    $rightErrors = [double]$right.errors
    $leftRate = 0.0
    $rightRate = 0.0
    if (-not [string]::IsNullOrWhiteSpace([string]$left.error_rate_pct)) { $leftRate = [double]$left.error_rate_pct }
    if (-not [string]::IsNullOrWhiteSpace([string]$right.error_rate_pct)) { $rightRate = [double]$right.error_rate_pct }
    if ($leftErrors -gt 0 -or $rightErrors -gt 0 -or $leftRate -gt 0 -or $rightRate -gt 0) {
        $notes.Add('err')
    }

    $p99Text = 'p99=n/a'
    if (-not [string]::IsNullOrWhiteSpace([string]$left.p99_ms) -and -not [string]::IsNullOrWhiteSpace([string]$right.p99_ms)) {
        $leftP99 = [double]$left.p99_ms
        $rightP99 = [double]$right.p99_ms
        if ($rightP99 -gt 0) {
            $delta = ($leftP99 - $rightP99) / $rightP99 * 100.0
            $p99Text = ('p99={0:+0.00;-0.00;+0.00}%' -f $delta)
            if ($delta -gt (3.0 + 1e-6)) { $notes.Add('p99') }
        }
        elseif ($leftP99 -gt $rightP99) {
            $p99Text = 'p99=inf'
            $notes.Add('p99')
        }
        else {
            $p99Text = 'p99=+0.00%'
        }
    }

    $pssText = 'pss=n/a'
    $leftRss = [string]$left.proxy_rss_peak_bytes
    $rightRss = [string]$right.proxy_rss_peak_bytes
    if (-not [string]::IsNullOrWhiteSpace($leftRss) -and -not [string]::IsNullOrWhiteSpace($rightRss)) {
        $leftBytes = [double]$leftRss
        $rightBytes = [double]$rightRss
        if ($rightBytes -gt 0) {
            $delta = ($leftBytes - $rightBytes) / $rightBytes * 100.0
            $pssText = ('pss={0:+0.00;-0.00;+0.00}%' -f $delta)
            if ($leftBytes -gt (($rightBytes * 1.05) + 1.0)) { $notes.Add('pss') }
        }
    }

    return [pscustomobject]@{
        Failed = $notes.Count -gt 0
        Detail = ('err={0} {1} {2}' -f $(if ($notes -contains 'err') { 'FAIL' } else { '0' }), $p99Text, $pssText)
        Why    = ($notes -join ',')
    }
}

function Write-Verdict([bool] $ok, [string] $line) {
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host $line -ForegroundColor $color
}

$gateOs = Resolve-GateOs $Os
Write-Host ("os={0} transport={1}" -f $gateOs, $LinuxTransport)

$managedRows = @(Import-Csv -Path $ManagedCsv)
$platformRows = @(Import-Csv -Path $PlatformCsv)
$managedMap = Get-BestByConcurrency $managedRows
$platformMap = Get-BestByConcurrency $platformRows
$arms = @(@($managedMap.Keys) + @($platformMap.Keys) | Select-Object -Unique | Sort-Object)

$failed = $false
$paired = 0
foreach ($arm in $arms) {
    $peak = Get-SharedPeak $managedMap $platformMap ([string]$arm)
    if ($null -eq $peak) {
        Write-Host ("UNPAIRED {0}" -f $arm)
        continue
    }

    $paired++
    $kind = Get-ClientKind ([string]$arm)
    $responseBytes = 0
    if (-not [string]::IsNullOrWhiteSpace([string]$peak.Left.response_bytes)) {
        $responseBytes = [int]$peak.Left.response_bytes
    }
    $bulk = Test-IsBulk ([string]$arm) $responseBytes
    $floor = Get-RpsFloor $gateOs $LinuxTransport $kind $bulk
    $managedRps = [double]$peak.Left.rps
    $platformRps = [double]$peak.Right.rps
    $ratio = if ($platformRps -gt 0) { $managedRps / $platformRps } else { [double]::NaN }
    $quality = Get-QualityNote $peak.Left $peak.Right
    $rpsFail = $null -ne $floor -and ([double]::IsNaN($ratio) -or ($ratio + 1e-9) -lt [double]$floor)
    $ok = -not $rpsFail -and -not $quality.Failed
    if (-not $ok) { $failed = $true }
    $floorText = if ($null -eq $floor) { 'none' } else { '{0:N3}' -f [double]$floor }
    $ratioText = if ([double]::IsNaN($ratio)) { 'nan' } else { '{0:N3}' -f $ratio }
    $bulkText = if ($bulk) { ' bulk' } else { '' }
    $status = if ($ok) { 'PASS' } else { 'FAIL' }
    Write-Verdict $ok ("{0} {1}{2} {3} c={4} ratio={5} floor={6} {7}" -f $status, $kind, $bulkText, $arm, $peak.Concurrency, $ratioText, $floorText, $quality.Detail)
}

if (-not [string]::IsNullOrWhiteSpace($NativeCsv)) {
    Write-Host 'native-peers (quality only: 0% err, p99 <= +3%, RSS <= +5%)'
    $nativeMap = Get-BestByConcurrency @(Import-Csv -Path $NativeCsv)
    foreach ($arm in @($managedMap.Keys | Sort-Object)) {
        $armText = [string]$arm
        $peerNames = @()
        foreach ($prefix in @('twp-mitm-full-', 'twp-mitm-', 'twp-cli-', 'twp-')) {
            if ($armText.StartsWith($prefix)) {
                $rest = $armText.Substring($prefix.Length)
                $peerNames = @("nginx-$rest", "haproxy-$rest", "envoy-$rest")
                break
            }
        }
        if ($peerNames.Count -eq 0) { continue }
        $anyPeer = $false
        foreach ($peer in $peerNames) {
            if (-not $nativeMap.ContainsKey($peer)) { continue }
            $onePeer = @{}
            $onePeer[$armText] = $nativeMap[$peer]
            $peerPeak = Get-SharedPeak $managedMap $onePeer $armText
            if ($null -eq $peerPeak) { continue }
            $anyPeer = $true
            $managedRps = [double]$peerPeak.Left.rps
            $peerRps = [double]$peerPeak.Right.rps
            $ratio = if ($peerRps -gt 0) { $managedRps / $peerRps } else { [double]::NaN }
            $quality = Get-QualityNote $peerPeak.Left $peerPeak.Right
            if ($quality.Failed) { $failed = $true }
            $ratioText = if ([double]::IsNaN($ratio)) { 'nan' } else { '{0:N3}' -f $ratio }
            $status = if ($quality.Failed) { 'FAIL' } else { 'PASS' }
            Write-Verdict (-not $quality.Failed) ("{0} native {1} vs {2} c={3} ratio={4} {5}" -f $status, $armText, $peer, $peerPeak.Concurrency, $ratioText, $quality.Detail)
        }
        if (-not $anyPeer) {
            Write-Host ("SKIP native {0} : no peer row" -f $armText)
        }
    }
}
elseif ($gateOs -eq 'macos') {
    Write-Host 'NOTE macOS RPS contract is versus native peers; pass -NativeCsv to score it. Managed÷Platform has no RPS floor.'
}

if ($paired -eq 0) {
    Write-Host 'NO_PAIRED_ARMS'
    exit 2
}
if ($failed) {
    Write-Host 'MANAGED_VS_PLATFORM_FAILED'
    exit 1
}
Write-Host 'ALL_GATES_PASSED'
exit 0
