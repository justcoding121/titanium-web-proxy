# Spot gate: compare-spot @ c=64, Full÷Reverse >= 0.25 and reverse TWP÷closest peer >= 0.40.
# Skip the peer ratio when no peer SLO-passes (same policy as validate-compare-product-gates.ps1).
[CmdletBinding()]
param(
    [int] $Concurrency = 64,
    [int] $WarmupSec = 2,
    [int] $DurationSec = 8,
    [double] $MitmRatioGate = 0.25,
    [double] $ReverseYarpGate = 0.40,
    [switch] $SkipBuild
)

. (Join-Path $PSScriptRoot 'rps-peer-gate.ps1')

$ErrorActionPreference = 'Stop'
$scriptDir = $PSScriptRoot
$resultsDir = Join-Path $scriptDir 'results/spot-matrix'

& (Join-Path $scriptDir 'run-rps.ps1') `
    -Mode compare-spot `
    -Concurrency $Concurrency `
    -WarmupSec $WarmupSec `
    -DurationSec $DurationSec `
    -Repeats 1 `
    -ResultsDir $resultsDir `
    -SkipBuild:$SkipBuild

$csv = Get-ChildItem $resultsDir -Filter 'rps-ramp-*.csv' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
# macOS .NET 11 cannot run TCP TLS 1.3 arms (upstream dotnet/runtime#138774), so the probe drops
# those arms before the ramp. Pairs built only from dropped arms are then skipped, while a missing
# cleartext or HTTP/3 arm still fails.
$macTlsBlocked = $IsMacOS -and ($env:TWP_RPS_ALLOW_MACOS_TLS13 -notin @('1', 'true', 'True'))
$runnableArms = $null
if ($macTlsBlocked) {
    $runnableArms = @(& dotnet run --no-build -c Release --project $scriptDir -- --ramp --mode compare-spot --print-arms 2>$null |
        Where-Object { $_ -and $_ -notmatch '^\[' })
}
function Test-ArmRunnable([string] $arm) {
    if ($null -eq $runnableArms) { return $true }
    return ($runnableArms -contains $arm)
}
function Test-PairBlocked([string] $first, [string] $second = '') {
    if (-not $macTlsBlocked) { return $false }
    if (Test-ArmRunnable $first) { return $false }
    if ($second -and (Test-ArmRunnable $second)) { return $false }
    return $true
}

if (-not $csv) {
    if ($macTlsBlocked) {
        Write-Host 'skip OK: no CSV under results (every compare-spot arm needs macOS TCP TLS 1.3, blocked upstream by dotnet/runtime#138774).'
        return
    }
    throw "No CSV under $resultsDir"
}

$rows = Import-Csv $csv.FullName
$rpsAtC = @{}
foreach ($row in $rows) {
    if ([int]$row.concurrency -ne $Concurrency) { continue }
    if ($row.meets_slo -ne '1') { continue }
    $rpsAtC[$row.arm] = [double]$row.rps
}

function Get-Ratio([string]$NumeratorArm, [string]$DenominatorArm) {
    if (-not $rpsAtC.ContainsKey($NumeratorArm)) {
        return $null
    }
    if (-not $rpsAtC.ContainsKey($DenominatorArm)) {
        return $null
    }
    $den = $rpsAtC[$DenominatorArm]
    if ($den -le 0) { return $null }
    return $rpsAtC[$NumeratorArm] / $den
}

$mitmPairs = @(
    @{ Label = 'H3→H1 plain'; Full = 'twp-mitm-full-http3-cleartext'; Reverse = 'twp-reverse-http3-cleartext' },
    @{ Label = 'H3→H1 TLS'; Full = 'twp-mitm-full-http3-to-http1'; Reverse = 'twp-reverse-http3-to-https-http1' },
    @{ Label = 'H3→H3'; Full = 'twp-mitm-full-http3'; Reverse = 'twp-reverse-http3' },
    @{ Label = 'H1 plain'; Full = 'twp-mitm-full-http1'; Reverse = 'twp-reverse-http1' },
    @{ Label = 'H2 h2c→h2c'; Full = 'twp-mitm-full-h2c-to-h2c'; Reverse = 'twp-reverse-h2c-to-h2c' },
    @{ Label = 'H2 TLS→h2c'; Full = 'twp-mitm-full-http2-to-h2c'; Reverse = 'twp-reverse-http2-to-h2c' },
    @{ Label = 'H2 plain'; Full = 'twp-mitm-full-http2-cleartext'; Reverse = 'twp-reverse-http2-cleartext' },
    @{ Label = 'H2 TLS'; Full = 'twp-mitm-full-http2'; Reverse = 'twp-reverse-http2' }
)

$reversePairs = @(
    @{ Label = 'Reverse H3→H1 TWP÷YARP'; Twp = 'twp-reverse-http3-to-https-http1'; Yarp = 'yarp-reverse-http3-to-https-http1' },
    @{ Label = 'Reverse H3→H3 TWP÷YARP'; Twp = 'twp-reverse-http3'; Yarp = 'yarp-reverse-http3-to-http3' }
)

$failed = $false
Write-Host ''
Write-Host "Spot matrix ($($csv.Name) @ c=$Concurrency)" -ForegroundColor Cyan

foreach ($pair in $mitmPairs) {
    if (Test-PairBlocked $pair.Full $pair.Reverse) {
        Write-Host ("SKIP {0}: arm blocked on macOS by upstream dotnet/runtime#138774" -f $pair.Label) -ForegroundColor DarkYellow
        continue
    }
    $ratio = Get-Ratio $pair.Full $pair.Reverse
    if ($null -eq $ratio) {
        Write-Host ("FAIL {0}: missing arm data" -f $pair.Label) -ForegroundColor Red
        $failed = $true
        continue
    }
    $ok = $ratio -ge $MitmRatioGate
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host ("{0} Full÷Reverse = {1:N3} (gate {2:N2})" -f $pair.Label, $ratio, $MitmRatioGate) -ForegroundColor $color
    if (-not $ok) { $failed = $true }
}

foreach ($pair in $reversePairs) {
    if (Test-PairBlocked $pair.Twp $pair.Yarp) {
        Write-Host ("SKIP {0}: arm blocked on macOS by upstream dotnet/runtime#138774" -f $pair.Label) -ForegroundColor DarkYellow
        continue
    }
    if (-not $rpsAtC.ContainsKey($pair.Twp)) {
        Write-Host ("FAIL {0}: missing TWP arm data" -f $pair.Label) -ForegroundColor Red
        $failed = $true
        continue
    }
    $peer = Get-ClosestPeer $rpsAtC $rpsAtC[$pair.Twp] $pair.Yarp
    if ($null -eq $peer) {
        Write-Host ("SKIP {0}: no SLO-pass peer (TWP present)" -f $pair.Label) -ForegroundColor DarkYellow
        continue
    }
    $ok = $peer.Ratio -ge $ReverseYarpGate
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host ("{0} TWP/{1} = {2:N3} (gate {3:N2})" -f $pair.Label, $peer.Arm, $peer.Ratio, $ReverseYarpGate) -ForegroundColor $color
    if (-not $ok) { $failed = $true }
}

if ($failed) {
    throw 'Spot matrix gate failed'
}

Write-Host 'Spot matrix: all gates passed.' -ForegroundColor Green
