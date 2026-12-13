# Fail the leg unless every arm this host resolved for the mode and shard produced at least
# one CSV row in every repeat. Gate scripts skip pairs whose arms are absent, so without this
# a wedged arm would leave a one-row-per-job leg green.
param(
    [Parameter(Mandatory)][string] $ResultsDir,
    [Parameter(Mandatory)][string] $Mode,
    [string] $ArmShard = 'all',
    [int] $Repeats = 1,
    [string] $ArmExcludes = '',
    # core | exotic | all — must match the tier the ramp ran with, or the expected arm set drifts.
    [string] $Tier = ''
)

$ErrorActionPreference = 'Stop'
$probeDir = Split-Path -Parent $MyInvocation.MyCommand.Path

# Mirrors ComparisonGroup.KeyUsesTcpTls for a group-key shard (not N/M). Numeric shards are not
# TCP-TLS keys; those rely on the probe's dotnet/runtime#138774 log line.
function Test-ShardKeyUsesTcpTls([string] $Shard) {
    if ([string]::IsNullOrWhiteSpace($Shard) -or $Shard -eq 'all') { return $false }
    if ($Shard -match '^\d+/\d+$') { return $false }
    $wire = $Shard.Trim()
    foreach ($suffix in @(
            '-duplex-ws-h1tls', '-duplex-ws-h2', '-duplex-ws',
            '-body64k', '-body256k', '-post64k', '-lossy',
            '-slow256k', '-early64k', '-duplex-h2',
            '-ka-tiny', '-nc-tiny', '-ka-256k')) {
        if ($wire.EndsWith($suffix, [StringComparison]::OrdinalIgnoreCase)) {
            $wire = $wire.Substring(0, $wire.Length - $suffix.Length)
            break
        }
    }
    if ($wire.Equals('https-connect', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    if ($wire.StartsWith('grpc-unary', [StringComparison]::OrdinalIgnoreCase)) { return $true }
    if ($wire.Equals('http-mitm', [StringComparison]::OrdinalIgnoreCase)) { return $false }
    if ($wire.Equals('origin-direct', [StringComparison]::OrdinalIgnoreCase)) { return $false }
    $dash = $wire.IndexOf('-')
    if ($dash -gt 0) {
        $client = $wire.Substring(0, $dash)
        $origin = $wire.Substring($dash + 1)
        $tlsLegs = @('h1tls', 'h2tls')
        return ($tlsLegs -contains $client) -or ($tlsLegs -contains $origin)
    }
    return $wire -match 'Tls'
}

$probeArgs = @('run', '--no-build', '-c', 'Release', '--', '--ramp', '--mode', $Mode, '--print-arms')
if ($ArmShard -and $ArmShard -ne 'all') {
    $probeArgs += @('--arm-shard', $ArmShard)
}
if ($Tier -and $Tier -ne 'all') {
    $probeArgs += @('--tier', $Tier)
}
# The managed client TLS stack does not use the blocked macOS platform backend, so the TCP TLS
# arms stay in the expected set for that run (see Cli.cs / EmbeddedLoadGenerator).
if ($env:RPS_CLIENT_TLS -and $env:RPS_CLIENT_TLS.Trim().ToLowerInvariant() -eq 'managed') {
    $probeArgs += @('--client-tls', 'managed')
}
if ($ArmExcludes) {
    $probeArgs += @('--arm-excludes', $ArmExcludes)
}

$gate = @{ TlsSkipLogged = $false }
Push-Location $probeDir
try {
    # TLS skip is written to stdout (so a fast --print-arms exit cannot drop it). Stderr stays
    # discarded so a native warning cannot fail the gate under ErrorAction Stop.
    $raw = @(& dotnet @probeArgs 2>$null | ForEach-Object { "$_" })
}
finally {
    Pop-Location
}

$expected = @($raw | Where-Object {
    if (-not $_) { return $false }
    $text = [string]$_
    if ($text -match '^\[' ) { return $false }
    # The TLS skip is a log line, not an arm name. Keep it out of the expected set.
    if ($text -match 'dotnet/runtime#138774' -or $text -match 'issues/138774') {
        $gate.TlsSkipLogged = $true
        return $false
    }
    return $true
})

if ($expected.Count -eq 0) {
    if ($ArmExcludes) {
        Write-Host "No arms after exclude '$ArmExcludes' for mode $Mode shard '$ArmShard' - skip OK."
        return
    }
    # macOS .NET 11 cannot run TCP TLS 1.3 rows (upstream dotnet/runtime#138774). A zero-arm result
    # is that skip only when this shard's print-arms logged it, or the shard key itself is TCP TLS
    # (h3-h1tls / h3-h2tls included). An empty cleartext HTTP/3 shard (h3-h3, QUIC unavailable)
    # is a failure. Only 1/true re-enables the arms (the workflow may set the variable to '0').
    $allowMacTls13 = $env:TWP_RPS_ALLOW_MACOS_TLS13 -in @('1', 'true', 'True')
    $shardIsTcpTls = Test-ShardKeyUsesTcpTls $ArmShard
    if ($IsMacOS -and -not $allowMacTls13 -and ($gate.TlsSkipLogged -or $shardIsTcpTls)) {
        $why = if ($shardIsTcpTls) { "shard key '$ArmShard' is TCP TLS" } else { 'probe logged the dotnet/runtime#138774 TLS skip' }
        Write-Host ("skip OK: no runnable arms for mode $Mode shard '$ArmShard' on macOS ($why). " +
            'TCP TLS 1.3 is blocked upstream by dotnet/runtime#138774 (set TWP_RPS_ALLOW_MACOS_TLS13=1 to re-test).')
        return
    }
    throw "No arms resolved for mode $Mode shard '$ArmShard'. A row with no runnable arms is a failure."
}

$csv = Get-ChildItem -Path $ResultsDir -Filter 'rps-ramp-*.csv' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $csv) { throw "No ramp CSV found in $ResultsDir" }

$byArm = Import-Csv $csv.FullName | Group-Object arm -AsHashTable -AsString
$missing = @()
foreach ($arm in $expected) {
    $rows = if ($byArm.ContainsKey($arm)) { $byArm[$arm].Count } else { 0 }
    # Early-stop cuts concurrency steps, never whole repeats, so each repeat leaves rows.
    if ($rows -lt $Repeats) { $missing += "$arm ($rows rows, need >= $Repeats)" }
}

if ($missing) {
    throw ("Ramp incomplete: {0} of {1} arms are short: {2}" -f $missing.Count, $expected.Count, ($missing -join ', '))
}

Write-Host ("Ramp complete: {0} arms, each with >= {1} rows ({2})" -f $expected.Count, $Repeats, $csv.Name)
