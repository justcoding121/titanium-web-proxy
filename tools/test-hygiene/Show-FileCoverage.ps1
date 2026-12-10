# Print line coverage for one or more product source files from a VS coverage XML.
# Used locally while writing behavior tests: uncovered spans tell you which branches to hit next.
param(
    [string]$CoverageXml = 'coverage/coverage.xml',
    [string]$File = '',
    [int]$Top = 0,
    [switch]$SelfTest
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'CoverageXml.ps1')

function Invoke-ShowFileCoverage([string]$CoverageXml, [string]$File, [int]$Top) {
    if (-not (Test-Path -LiteralPath $CoverageXml)) {
        Write-Error "Coverage XML not found: $CoverageXml"
        return 1
    }

    # One streaming pass, keyed by repo-relative path. Do not load an XmlDocument and do not
    # SelectNodes once per file: source ids restart at 1 in every module, and walking that DOM
    # per path is what blew the coverage job's 30 minute timeout on an 80MB+ report.
    $index = Get-CoverageIndex $CoverageXml
    $stats = $index.ListForReport($File)

    if ($stats.Count -eq 0) {
        if (-not [string]::IsNullOrWhiteSpace($File)) {
            Write-Host "No coverage ranges matched File='$File'."
        }
        else {
            Write-Host "No product source files found under src/ in $CoverageXml."
        }
        return 0
    }

    $ordered = if ($Top -gt 0) {
        @($stats | Sort-Object Uncovered -Descending | Select-Object -First $Top)
    }
    elseif (-not [string]::IsNullOrWhiteSpace($File)) {
        @($stats | Sort-Object Path)
    }
    else {
        @($stats | Sort-Object Uncovered -Descending)
    }

    foreach ($item in $ordered) {
        $pct = if ($item.Total -eq 0) { 0.0 } else { [math]::Round(100.0 * $item.Covered / $item.Total, 2) }
        Write-Host ("{0}: {1}% ({2}/{3} lines; {4} uncovered)" -f $item.Path, $pct, $item.Covered, $item.Total, $item.Uncovered)
        if ($item.Uncovered -gt 0) {
            $spanText = (@($item.Spans) -join ', ')
            if ($spanText.Length -gt 400) {
                $spanText = $spanText.Substring(0, 400) + '...'
            }
            Write-Host ("  uncovered: {0}" -f $spanText)
        }
    }

    return 0
}

function Invoke-ShowSelfTest {
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ("show-cov-" + [guid]::NewGuid().ToString('n'))
    New-Item -ItemType Directory -Path $root | Out-Null
    try {
        $xml = Join-Path $root 'coverage.xml'
        @'
<?xml version="1.0" encoding="utf-8"?>
<results><modules>
  <module name="a.dll">
    <functions><function name="A" type_name="A"><ranges>
      <range source_id="1" start_line="1" end_line="2" covered="yes"/>
      <range source_id="1" start_line="3" end_line="3" covered="no"/>
      <range source_id="2" start_line="10" end_line="10" covered="no"/>
    </ranges></function></functions>
    <source_files>
      <source_file id="1" path="C:\repo\src\App\A.cs"/>
      <source_file id="2" path="C:\repo\src\App\B.cs"/>
    </source_files>
  </module>
  <module name="b.dll">
    <functions><function name="A" type_name="A"><ranges>
      <range source_id="1" start_line="3" end_line="3" covered="partial"/>
      <range source_id="1" start_line="4" end_line="4" covered="no"/>
    </ranges></function></functions>
    <source_files>
      <source_file id="1" path="D:\other\src\App\A.cs"/>
    </source_files>
  </module>
</modules></results>
'@ | Set-Content -LiteralPath $xml -Encoding UTF8

        $out = @(
            & (Get-PowerShellHost) -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -CoverageXml $xml -Top 10
        )
        if ($LASTEXITCODE -ne 0) { throw "show self-test exit $LASTEXITCODE" }
        $text = $out -join "`n"
        if ($text -notmatch 'src/App/A\.cs: 75% \(3/4 lines; 1 uncovered\)') { throw "A.cs stats missing: $text" }
        if ($text -notmatch 'src/App/B\.cs: 0% \(0/1 lines; 1 uncovered\)') { throw "B.cs stats missing: $text" }
        if ($text -notmatch 'uncovered: 4') { throw "A uncovered span missing: $text" }
        if ($text -notmatch 'uncovered: 10') { throw "B uncovered span missing: $text" }

        $one = @(
            & (Get-PowerShellHost) -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -CoverageXml $xml -File 'src/App/B.cs'
        )
        if ($LASTEXITCODE -ne 0) { throw "file filter exit $LASTEXITCODE" }
        if (($one -join "`n") -notmatch 'src/App/B\.cs: 0%') { throw "file filter missed B" }
        if (($one -join "`n") -match 'src/App/A\.cs') { throw "file filter included A" }
        Write-Host 'Show-FileCoverage self-test passed'
        return 0
    }
    finally {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) { exit (Invoke-ShowSelfTest) }
exit (Invoke-ShowFileCoverage $CoverageXml $File $Top)
