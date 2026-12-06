# Fail the leg unless every arm this host resolved for the mode and shard produced at least
# one CSV row in every repeat. Gate scripts skip pairs whose arms are absent, so without this
# a wedged arm would leave a one-row-per-job leg green.
param(
    [Parameter(Mandatory)][string] $ResultsDir,
    [Parameter(Mandatory)][string] $Mode,
    [string] $ArmShard = 'all',
    [int] $Repeats = 1,
    [string] $ArmExcludes = ''
)

$ErrorActionPreference = 'Stop'
$probeDir = Split-Path -Parent $MyInvocation.MyCommand.Path

$probeArgs = @('run', '--no-build', '-c', 'Release', '--', '--ramp', '--mode', $Mode, '--print-arms')
if ($ArmShard -and $ArmShard -ne 'all') {
    $probeArgs += @('--arm-shard', $ArmShard)
}
if ($ArmExcludes) {
    $probeArgs += @('--arm-excludes', $ArmExcludes)
}

Push-Location $probeDir
try {
    $expected = @(& dotnet @probeArgs 2>$null | Where-Object { $_ -and $_ -notmatch '^\[' })
}
finally {
    Pop-Location
}

if ($expected.Count -eq 0) {
    if ($ArmExcludes) {
        Write-Host "No arms after exclude '$ArmExcludes' for mode $Mode shard '$ArmShard' - skip OK."
        return
    }
    # macOS .NET 11 cannot run TCP TLS 1.3 rows (upstream dotnet/runtime#138774), so a TLS-only
    # mode/shard resolves to zero arms there. That is the expected outcome, not a failure.
    # Only 1/true re-enables the arms (the workflow may set the variable to '0').
    $allowMacTls13 = $env:TWP_RPS_ALLOW_MACOS_TLS13 -in @('1', 'true', 'True')
    if ($IsMacOS -and -not $allowMacTls13) {
        Write-Host ("skip OK: no runnable arms for mode $Mode shard '$ArmShard' on macOS - every arm needs " +
            'TCP TLS 1.3, blocked upstream by dotnet/runtime#138774 (set TWP_RPS_ALLOW_MACOS_TLS13=1 to re-test).')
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
