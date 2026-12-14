# Validate the shipped-CLI versus library reverse rows from a compare-cli CSV.
# Usage:
#   pwsh -NoProfile -File tools/RpsLoadProbe/validate-cli-parity.ps1 -CsvPath rps-ramp-*.csv `
#     [-MinRatio 0.0] [-Concurrency 64]
#
# Every standalone reverse wire must carry both the library arm and its `titanium run` twin, both
# must SLO-pass with a zero error rate (a broken CLI wiring shows up as 0 RPS at 100% errors), and
# the CLI ÷ library ratio is printed so a regression in the shipped binary is visible in the log.
# -MinRatio defaults to 0 (report only): the parity floor is a maintainer decision, not a guess.
#
# Exit 0 when every pair is present and clean, 1 when a pair is missing or erroring, 2 when the CSV
# holds no compare-cli rows at all.

param(
    [Parameter(Mandatory)][string] $CsvPath,
    [double] $MinRatio = 0.0,
    [int] $Concurrency = 64
)

$ErrorActionPreference = 'Stop'

# Library arm → shipped-CLI twin, in wiki-row order.
$pairs = @(
    @{ Row = 'h1c-h1c'; Library = 'twp-reverse-http1'; Cli = 'twp-cli-reverse-http1' },
    @{ Row = 'h1tls-h1c'; Library = 'twp-reverse-http1-tls'; Cli = 'twp-cli-reverse-http1-tls' },
    @{ Row = 'h2tls-h2tls'; Library = 'twp-reverse-http2'; Cli = 'twp-cli-reverse-http2' },
    @{ Row = 'h3-h1c'; Library = 'twp-reverse-http3-cleartext'; Cli = 'twp-cli-reverse-http3-cleartext' }
)

function Get-MedianPeak($rows, [string] $arm, [int] $concurrency) {
    $values = @($rows |
        Where-Object { [string]$_.arm -eq $arm -and [string]$_.concurrency -eq [string]$concurrency } |
        ForEach-Object { [double]$_.rps })
    if ($values.Count -eq 0) { return $null }
    $sorted = @($values | Sort-Object)
    $mid = [int][math]::Floor(($sorted.Count - 1) / 2)
    if ($sorted.Count % 2 -eq 0 -and $sorted.Count -ge 2) {
        return ($sorted[$mid] + $sorted[$mid + 1]) / 2
    }
    return $sorted[$mid]
}

function Get-ErrorTotal($rows, [string] $arm) {
    return [double](@($rows | Where-Object { [string]$_.arm -eq $arm } |
            Measure-Object -Property errors -Sum).Sum)
}

$rows = @(Import-Csv -Path $CsvPath)
$cliArms = @($rows | Where-Object { ([string]$_.arm).StartsWith('twp-cli-reverse-') } |
    Select-Object -ExpandProperty arm -Unique)
if ($cliArms.Count -eq 0) {
    Write-Host 'NO_CLI_ROWS: this CSV holds no twp-cli-reverse-* arm'
    exit 2
}

Write-Host ("CLI parity @ c={0} (library vs shipped titanium run)" -f $Concurrency)

$failed = $false
$checked = 0
foreach ($pair in $pairs) {
    $libraryRps = Get-MedianPeak $rows $pair.Library $Concurrency
    $cliRps = Get-MedianPeak $rows $pair.Cli $Concurrency
    if ($null -eq $libraryRps -and $null -eq $cliRps) {
        Write-Host ("SKIP {0} : not in this shard/CSV" -f $pair.Row) -ForegroundColor DarkYellow
        continue
    }
    if ($null -eq $libraryRps -or $null -eq $cliRps) {
        $missing = if ($null -eq $libraryRps) { $pair.Library } else { $pair.Cli }
        Write-Host ("FAIL {0} : missing arm {1} (partial pair in CSV)" -f $pair.Row, $missing) -ForegroundColor Red
        $failed = $true
        continue
    }

    $checked++
    $libraryErrors = Get-ErrorTotal $rows $pair.Library
    $cliErrors = Get-ErrorTotal $rows $pair.Cli
    $ratio = if ($libraryRps -gt 0) { $cliRps / $libraryRps } else { [double]::NaN }
    $ratioText = if ([double]::IsNaN($ratio)) { 'nan' } else { '{0:N3}' -f $ratio }

    $ok = ($libraryErrors -le 0) -and ($cliErrors -le 0) -and
        (-not [double]::IsNaN($ratio)) -and ($ratio + 1e-9 -ge $MinRatio)
    $color = if ($ok) { 'Green' } else { 'Red' }
    Write-Host ("{0} {1} library={2:N0} cli={3:N0} ratio={4} err={5}/{6} floor={7:N3}" -f `
            $(if ($ok) { 'PASS' } else { 'FAIL' }), $pair.Row, $libraryRps, $cliRps, $ratioText,
        $libraryErrors, $cliErrors, $MinRatio) -ForegroundColor $color
    if (-not $ok) { $failed = $true }
}

if ($checked -eq 0) {
    Write-Host 'NO_PAIRED_ROWS'
    exit 2
}
if ($failed) {
    Write-Host 'CLI_PARITY_FAILED'
    exit 1
}
Write-Host ("CLI_PARITY_OK ({0} pair(s))" -f $checked)
exit 0
