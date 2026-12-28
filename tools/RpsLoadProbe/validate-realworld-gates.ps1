# Validate the Phase C3 real-world modes at their measured concurrency:
#   bulk    - 4 MiB download/upload, TWP ÷ closest peer >= 0.40
#   sse     - server-sent events, TWP ÷ closest peer >= 0.40
#   headers - 4 KiB header blocks, TWP ÷ closest peer >= 0.40
#   tunnels - library host ÷ shipped-CLI twin >= 0.40 (both must be present)
#   scale   - every arm must complete with 0% errors and, for the abort storm, a clean leak verdict
#
# The peer floor is the same 0.40 the other reverse gates use, so a regression here is the same
# class of failure as compare-bodies/compare-post.
param(
    [Parameter(Mandatory)] [string] $CsvPath,
    [Parameter(Mandatory)]
    [ValidateSet('bulk', 'sse', 'headers', 'tunnels', 'scale')]
    [string] $Suite,
    [double] $PeerGate = 0.40,
    # scale arms hold 2,048 connections open, so their meaningful concurrency is 64 unless overridden.
    [int] $Concurrency = 64
)

. (Join-Path $PSScriptRoot 'rps-peer-gate.ps1')

$ErrorActionPreference = 'Stop'

$rows = @(Import-Csv $CsvPath)

function Get-Median([double[]] $values) {
    if ($values.Count -eq 0) { return $null }
    $sorted = @($values | Sort-Object)
    $mid = [int][math]::Floor(($sorted.Count - 1) / 2)
    if ($sorted.Count % 2 -eq 0 -and $sorted.Count -ge 2) {
        return ($sorted[$mid] + $sorted[$mid + 1]) / 2
    }
    return $sorted[$mid]
}

# Prefer the measured concurrency's SLO-pass median; fall back to the best SLO-pass step, then any row.
function Get-ArmSustain([string] $arm) {
    $slo = @($rows | Where-Object { [string]$_.arm -eq $arm -and [int]$_.concurrency -eq $Concurrency -and $_.meets_slo -eq '1' } |
        ForEach-Object { [double]$_.rps })
    $median = Get-Median $slo
    if ($null -ne $median) { return @{ Value = $median; Band = "c$Concurrency-slo" } }

    $anySlo = @($rows | Where-Object { [string]$_.arm -eq $arm -and $_.meets_slo -eq '1' })
    if ($anySlo.Count -gt 0) {
        $bestC = ($anySlo | ForEach-Object { [int]$_.concurrency } | Measure-Object -Maximum).Maximum
        $atBest = @($anySlo | Where-Object { [int]$_.concurrency -eq $bestC } | ForEach-Object { [double]$_.rps })
        return @{ Value = (Get-Median $atBest); Band = "c$bestC-slo" }
    }

    $any = @($rows | Where-Object { [string]$_.arm -eq $arm } | ForEach-Object { [double]$_.rps })
    if ($any.Count -eq 0) { return $null }
    return @{ Value = (Get-Median $any); Band = 'peak-any' }
}

# True when the arm produced at least one row in this shard's CSV. An absent arm means the row was
# not dispatched to this shard (group sharding keeps a whole row on one VM), which is a skip; an arm
# that is present but never sustained is a real failure.
function Test-ArmPresent([string] $arm) {
    return @($rows | Where-Object { [string]$_.arm -eq $arm }).Count -gt 0
}

# Wire rows: TWP arm beside the peer that shares its suffix.
function New-ReversePairs([string[]] $pairs) {
    $list = [System.Collections.Generic.List[hashtable]]::new()
    foreach ($suffix in $pairs) {
        $list.Add(@{ Label = "H1 TLS->H1 plain ($suffix)"; Twp = "twp-reverse-http1-tls-$suffix"; Yarp = "yarp-reverse-http1-tls-$suffix" })
        $list.Add(@{ Label = "H2 TLS->H1 plain ($suffix)"; Twp = "twp-reverse-http2-cleartext-$suffix"; Yarp = "yarp-reverse-http2-$suffix" })
        $list.Add(@{ Label = "H2 TLS->H2 TLS ($suffix)"; Twp = "twp-reverse-http2-$suffix"; Yarp = "yarp-reverse-http2-to-https-$suffix" })
        $list.Add(@{ Label = "H3->H1 plain ($suffix)"; Twp = "twp-reverse-http3-cleartext-$suffix"; Yarp = "yarp-reverse-http3-cleartext-$suffix" })
    }
    return ,$list
}

$pairs = [System.Collections.Generic.List[hashtable]]::new()
switch ($Suite) {
    'bulk' { foreach ($item in (New-ReversePairs @('bulk4m', 'upload4m'))) { $pairs.Add($item) } }
    'sse' { foreach ($item in (New-ReversePairs @('sse'))) { $pairs.Add($item) } }
    'headers' { foreach ($item in (New-ReversePairs @('hdr4k'))) { $pairs.Add($item) } }
}

$failed = $false

if ($Suite -eq 'tunnels') {
    Write-Host "Tunnel library ÷ CLI gates (>= $PeerGate; both arms must be present)" -ForegroundColor Cyan
    $tunnelPairs = @(
        @{ Label = 'HTTP/1.1 CONNECT'; Library = 'twp-connect-tunnel'; Cli = 'twp-cli-connect-tunnel' },
        @{ Label = 'SOCKS4'; Library = 'twp-socks4-tunnel'; Cli = 'twp-cli-socks4-tunnel' },
        @{ Label = 'SOCKS5'; Library = 'twp-socks5-tunnel'; Cli = 'twp-cli-socks5-tunnel' },
        @{ Label = 'MASQUE CONNECT-UDP'; Library = 'twp-masque-connect-udp'; Cli = 'twp-cli-masque-connect-udp' },
        @{ Label = 'Explicit HTTP forward'; Library = 'twp-forward-http1'; Cli = 'twp-cli-forward-http1' },
        @{ Label = 'Explicit HTTPS forward'; Library = 'twp-forward-https'; Cli = 'twp-cli-forward-https' },
        @{ Label = 'Upstream chain'; Library = 'twp-upstream-chain-http1'; Cli = 'twp-cli-upstream-chain-http1' }
    )
    foreach ($p in $tunnelPairs) {
        $library = Get-ArmSustain $p.Library
        $cli = Get-ArmSustain $p.Cli
        if ($null -eq $library -and $null -eq $cli) {
            Write-Host "SKIP $($p.Label) : not in this shard/CSV" -ForegroundColor DarkYellow
            continue
        }
        if ($null -eq $library -or $null -eq $cli) {
            Write-Host "FAIL $($p.Label) : only one side measured (library=$($null -ne $library) cli=$($null -ne $cli))" -ForegroundColor Red
            $failed = $true
            continue
        }
        if ($cli.Value -le 0) {
            Write-Host "FAIL $($p.Label) : CLI twin completed nothing" -ForegroundColor Red
            $failed = $true
            continue
        }
        $ratio = $library.Value / $cli.Value
        $ok = $ratio -ge $PeerGate
        $color = if ($ok) { 'Green' } else { 'Red' }
        Write-Host ("{0} TWP/{1} = {2:N3} (gate {3:N2}; library={4:N1} cli={5:N1})" -f `
            $p.Label, $p.Cli, $ratio, $PeerGate, $library.Value, $cli.Value) -ForegroundColor $color
        if (-not $ok) { $failed = $true }
    }
    if ($failed) { throw 'tunnel gate validation failed' }
    Write-Host 'All tunnel gates passed.' -ForegroundColor Green
    return
}

if ($Suite -eq 'scale') {
    Write-Host "Scale and chaos gates (c=$Concurrency; 0% error, no leak verdict)" -ForegroundColor Cyan
    $scaleArms = @(
        @{ Label = 'c2048-mixed (library)'; Arm = 'twp-reverse-http1-tls-c2048-mixed' },
        @{ Label = 'c2048-mixed (CLI)'; Arm = 'twp-cli-reverse-http1-tls-c2048-mixed' },
        @{ Label = 'client-abort-storm (library)'; Arm = 'twp-reverse-http1-tls-abort-storm' },
        @{ Label = 'client-abort-storm (CLI)'; Arm = 'twp-cli-reverse-http1-tls-abort-storm' },
        @{ Label = 'expect-100-continue (library)'; Arm = 'twp-reverse-http1-tls-expect-continue' },
        @{ Label = 'expect-100-continue (CLI)'; Arm = 'twp-cli-reverse-http1-tls-expect-continue' }
    )
    $seen = 0
    foreach ($arm in $scaleArms) {
        $armRows = @($rows | Where-Object { [string]$_.arm -eq $arm.Arm })
        if ($armRows.Count -eq 0) {
            Write-Host "SKIP $($arm.Label) : not in this shard/CSV" -ForegroundColor DarkYellow
            continue
        }
        $seen++
        $completed = ($armRows | ForEach-Object { [long]$_.ok } | Measure-Object -Sum).Sum
        $worstError = ($armRows | ForEach-Object { [double]$_.error_rate_pct } | Measure-Object -Maximum).Maximum
        $leaked = @($armRows | Where-Object { [string]$_.http_versions -match 'abort-leak' })
        # The expect-100 arm measures the strict interim handshake. A "nointerim" hint means every
        # sample took the client's fallback timeout, so the RPS is a timeout rate, not throughput.
        $fallback = @($armRows | Where-Object { [string]$_.http_versions -match 'expect100-nointerim' })
        if ($completed -le 0) {
            Write-Host "FAIL $($arm.Label) : completed nothing" -ForegroundColor Red
            $failed = $true
            continue
        }
        if ($worstError -gt 0) {
            Write-Host "FAIL $($arm.Label) : worst error rate $worstError% (must be 0)" -ForegroundColor Red
            $failed = $true
            continue
        }
        if ($leaked.Count -gt 0) {
            Write-Host "FAIL $($arm.Label) : leak verdict $($leaked[0].http_versions)" -ForegroundColor Red
            $failed = $true
            continue
        }
        if ($fallback.Count -gt 0) {
            Write-Host ("FAIL {0} : no interim 100 Continue, so the row measured the client fallback timeout" -f $arm.Label) -ForegroundColor Red
            $failed = $true
            continue
        }
        Write-Host ("OK   {0} : {1} completed, 0% error, no leak verdict" -f $arm.Label, $completed) -ForegroundColor Green
    }
    if ($seen -eq 0) { throw "compare-scale shard contained none of the scale arms" }
    if ($failed) { throw 'scale gate validation failed' }
    Write-Host 'All scale gates passed.' -ForegroundColor Green
    return
}

Write-Host "Real-world reverse gates ($Suite; TWP ÷ closest peer >= $PeerGate @ c=$Concurrency)" -ForegroundColor Cyan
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
        # Two different defects share this branch, and they need different fixes: an arm absent from
        # the CSV while its own wire's peer is present is a name/sharding mismatch (the row's arms
        # were split or renamed apart); an arm present but never SLO-passing is a real throughput
        # failure. Reporting them identically once sent a rename bug looking like a perf regression.
        if (-not (Test-ArmPresent $p.Twp)) {
            Write-Host (("FAIL {0} : peer of this row ran but TWP arm {1} is absent from the CSV " +
                '(row/arm wiring mismatch)') -f $p.Label, $p.Twp) -ForegroundColor Red
        }
        else {
            Write-Host "FAIL $($p.Label) : TWP sustain/peak <= 0 ($($p.Twp))" -ForegroundColor Red
        }
        $failed = $true
        continue
    }

    $peer = Get-ClosestPeer $peerSustain $twp.Value $p.Yarp
    if ($null -eq $peer) {
        Write-Host "SKIP $($p.Label) : no peer sustain > 0 (TWP=$($twp.Value))" -ForegroundColor DarkYellow
        continue
    }

    $ok = $peer.Ratio -ge $PeerGate
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host ("{0} TWP/{1} = {2:N3} (gate {3:N2}; peer={4:N1})" -f `
        $(if ($ok) { 'OK  ' } else { 'FAIL' }), $peer.Arm, $peer.Ratio, $PeerGate, $peer.Sustain) -ForegroundColor $color
    if (-not $ok) { $failed = $true }
}

if ($failed) { throw "real-world gate validation failed ($Suite)" }
Write-Host "All real-world gates passed ($Suite)." -ForegroundColor Green
