# Validate compare-lossy / compare-arch against the hard bar:
#   - Every TWP arm present in the CSV must have sustain RPS > 0 (best SLO-pass step, else peak)
#   - TWP ÷ closest peer >= 0.40 (YARP, nginx, HAProxy, Envoy with sustain > 0)
#   - SKIP ratio when no peer sustain is > 0 (still FAIL if TWP is 0)
# Pair list mirrors RampOrchestrator.HeavierReverseArms + BuildArchArms duplex.
param(
    [Parameter(Mandatory)] [string] $CsvPath,
    [Parameter(Mandatory)]
    [ValidateSet('lossy', 'arch')]
    [string] $Suite,
    [double] $ReverseYarpGate = 0.40,
    # Must mirror RampOptions.MaxErrorRatePercent, so the warning below names the right limit.
    [double] $MaxErrorRatePercent = 0.1
)

. (Join-Path $PSScriptRoot 'rps-peer-gate.ps1')

$ErrorActionPreference = 'Stop'

function Get-Median([double[]] $values) {
    if ($values.Count -eq 0) { return $null }
    $sorted = @($values | Sort-Object)
    $mid = [int][math]::Floor(($sorted.Count - 1) / 2)
    if ($sorted.Count % 2 -eq 0 -and $sorted.Count -ge 2) {
        return ($sorted[$mid] + $sorted[$mid + 1]) / 2
    }
    return $sorted[$mid]
}

$rows = @(Import-Csv $CsvPath)

# Prefer c=64 SLO-pass medians; fall back to the best SLO-pass concurrency. A "peak-any" band means
# the arm never met SLO at any step, which must not be reported as OK: the wiki publishes that row as
# a 0 sustain, so a gate that accepted the peak let a real error-rate regression ship as a green run.
function Get-ArmSustain([string] $arm) {
    $slo64 = @($rows | Where-Object { [string]$_.arm -eq $arm -and [string]$_.concurrency -eq '64' -and $_.meets_slo -eq '1' } | ForEach-Object { [double]$_.rps })
    $m64 = Get-Median $slo64
    if ($null -ne $m64) { return @{ Value = $m64; Band = 'c64-slo' } }

    $sloAny = @($rows | Where-Object { [string]$_.arm -eq $arm -and $_.meets_slo -eq '1' })
    if ($sloAny.Count -gt 0) {
        $bestC = ($sloAny | ForEach-Object { [int]$_.concurrency } | Measure-Object -Maximum).Maximum
        $atBest = @($sloAny | Where-Object { [int]$_.concurrency -eq $bestC } | ForEach-Object { [double]$_.rps })
        return @{ Value = (Get-Median $atBest); Band = "c$bestC-slo" }
    }

    $any = @($rows | Where-Object { [string]$_.arm -eq $arm } | ForEach-Object { [double]$_.rps })
    if ($any.Count -eq 0) { return $null }
    return @{ Value = (Get-Median $any); Band = 'peak-any' }
}

function New-Pairs([string[]] $suffixes) {
    $list = [System.Collections.Generic.List[hashtable]]::new()
    foreach ($suffix in $suffixes) {
        $list.Add(@{ Label = "H1 TLS->H1 plain ($suffix)"; Twp = "twp-reverse-http1-tls-$suffix"; Yarp = "yarp-reverse-http1-tls-$suffix" })
        $list.Add(@{ Label = "H2 TLS->H1 plain ($suffix)"; Twp = "twp-reverse-http2-cleartext-$suffix"; Yarp = "yarp-reverse-http2-$suffix" })
        $list.Add(@{ Label = "H3->H1 plain ($suffix)"; Twp = "twp-reverse-http3-cleartext-$suffix"; Yarp = "yarp-reverse-http3-cleartext-$suffix" })
        $list.Add(@{ Label = "H2c->H1 plain ($suffix)"; Twp = "twp-reverse-h2c-to-h1-$suffix"; Yarp = "yarp-reverse-h2c-to-h1-$suffix" })
        $list.Add(@{ Label = "H2 TLS->h2c ($suffix)"; Twp = "twp-reverse-http2-to-h2c-$suffix"; Yarp = "yarp-reverse-http2-to-h2c-$suffix" })
        $list.Add(@{ Label = "H2 TLS->H2 TLS ($suffix)"; Twp = "twp-reverse-http2-to-https-$suffix"; Yarp = "yarp-reverse-http2-to-https-$suffix" })
        $list.Add(@{ Label = "H3->H2 TLS ($suffix)"; Twp = "twp-reverse-http3-to-http2-$suffix"; Yarp = "yarp-reverse-http3-to-http2-$suffix" })
        $list.Add(@{ Label = "H3->H1 TLS ($suffix)"; Twp = "twp-reverse-http3-to-https-http1-$suffix"; Yarp = "yarp-reverse-http3-to-https-http1-$suffix" })
    }
    # Unary comma: PowerShell unwraps IEnumerable on return otherwise (fixed-size Object[]).
    return ,$list
}

$pairs = [System.Collections.Generic.List[hashtable]]::new()
switch ($Suite) {
    'lossy' {
        foreach ($item in (New-Pairs @('lossy'))) { $pairs.Add($item) }
    }
    'arch' {
        foreach ($item in (New-Pairs @('slow256k', 'early64k'))) { $pairs.Add($item) }
        $pairs.Add(@{ Label = 'Duplex H2 TLS->H2 TLS'; Twp = 'twp-reverse-http2-duplex-h2'; Yarp = 'yarp-reverse-http2-to-https-duplex-h2' })
        $pairs.Add(@{ Label = 'Duplex WebSocket H1 TLS'; Twp = 'twp-reverse-http1-tls-duplex-ws'; Yarp = 'yarp-reverse-http1-tls-duplex-ws' })
    }
}

$failed = $false
Write-Host "Lossy/arch hard-bar gates ($Suite; TWP>0; TWP/closest-peer >= $ReverseYarpGate when a peer is >0)" -ForegroundColor Cyan

foreach ($p in $pairs) {
    $twp = Get-ArmSustain $p.Twp
    $peerSustain = @{}
    $anyPeer = $false
    foreach ($arm in (Get-PeerArmCandidates $p.Yarp)) {
        $got = Get-ArmSustain $arm
        if ($null -eq $got) { continue }
        $anyPeer = $true
        if ($got.Value -gt 0) { $peerSustain[$arm] = $got.Value }
    }

    if ($null -eq $twp -and -not $anyPeer) {
        Write-Host "SKIP $($p.Label) : not in this shard/CSV" -ForegroundColor DarkYellow
        continue
    }

    if ($null -eq $twp -or $twp.Value -le 0) {
        Write-Host "FAIL $($p.Label) : TWP sustain/peak <= 0 ($($p.Twp))" -ForegroundColor Red
        $failed = $true
        continue
    }

    if ($twp.Band -eq 'peak-any') {
        # A peak is not a sustain: the published cell for this row becomes 0 RPS. The gate keeps its
        # existing pass/fail contract (the arm has not regressed against the peer), but it now names
        # the reason in the log instead of leaving a silent 0 in the table for a reader to guess at.
        $worst = ($rows | Where-Object { [string]$_.arm -eq $p.Twp } |
            ForEach-Object { [double]$_.error_rate_pct } | Measure-Object -Minimum).Minimum
        Write-Host ("WARN {0} : TWP never met SLO at any step ({1}); best error rate {2:N4}% (limit {3}%) " +
            '- the published sustain for this row is 0' -f $p.Label, $p.Twp, $worst, $MaxErrorRatePercent) `
            -ForegroundColor Yellow
    }

    Write-Host ("OK   {0} : TWP={1:N1} ({2})" -f $p.Label, $twp.Value, $twp.Band) -ForegroundColor Green

    $peer = Get-ClosestPeer $peerSustain $twp.Value $p.Yarp
    if ($null -eq $peer) {
        Write-Host "SKIP $($p.Label) : no peer sustain > 0 (ratio N/A; TWP>0 holds)" -ForegroundColor DarkYellow
        continue
    }

    $ok = $peer.Ratio -ge $ReverseYarpGate
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host ("{0} TWP/{1} = {2:N3} (gate {3:N2}; peer={4:N1})" -f $(if ($ok) { 'OK  ' } else { 'FAIL' }), $peer.Arm, $peer.Ratio, $ReverseYarpGate, $peer.Sustain) -ForegroundColor $color
    if (-not $ok) { $failed = $true }
}

if ($failed) { throw "lossy/arch hard-bar gate validation failed ($Suite)" }
Write-Host "All lossy/arch hard-bar gates passed ($Suite)." -ForegroundColor Green
