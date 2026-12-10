# Drop repeated source_file ids inside each module of a dynamic coverage XML.
# ReportGenerator 5.6.3 (DynamicCodeCoverageReportPreprocessor.AddMissingTypeNames) does
# source_file.ToDictionary(id => file name) when any function has an empty type_name.
# dotnet-coverage merge repeats id "1" for every session it concatenates, and that insert throws
# "An item with the same key has already been added. Key: 1". The parser keeps the first path for
# an id, so dropping the repeats does not change line totals. This is not a Cobertura line merge:
# the report is Visual Studio dynamic coverage XML, and CoberturaParser already tolerates a
# repeated line number.
param(
    [string]$CoverageXml = 'coverage/coverage.xml',
    [switch]$SelfTest,
    [switch]$Benchmark
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'CoverageXml.ps1')

function Invoke-RepairSelfTest {
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ("repair-cov-" + [guid]::NewGuid().ToString('n'))
    New-Item -ItemType Directory -Path $root | Out-Null
    try {
        $xml = Join-Path $root 'coverage.xml'
        @'
<?xml version="1.0" encoding="utf-8"?>
<results><modules>
  <module name="a.dll">
    <functions>
      <function name="M" type_name="">
        <ranges>
          <range source_id="1" start_line="1" end_line="2" covered="yes"/>
          <range source_id="2" start_line="4" end_line="4" covered="no"/>
        </ranges>
      </function>
    </functions>
    <source_files>
      <source_file id="1" path="C:\repo\src\Titanium.Tls\Foo.cs"/>
      <source_file id="1" path="C:\repo\src\Titanium.Quic\Other.cs"/>
      <source_file id="2" path="C:\repo\src\Titanium.Tls\Bar.cs"/>
    </source_files>
  </module>
</modules></results>
'@ | Set-Content -LiteralPath $xml -Encoding UTF8

        $before = [System.IO.File]::ReadAllBytes($xml)
        $clean = Join-Path $root 'clean.xml'
        Copy-Item -LiteralPath $xml -Destination $clean
        # The clean file has one id each after we strip the duplicate by hand for the no-op check.
        @'
<?xml version="1.0" encoding="utf-8"?>
<results><modules>
  <module name="a.dll">
    <source_files>
      <source_file id="1" path="C:\repo\src\Titanium.Tls\Foo.cs"/>
      <source_file id="2" path="C:\repo\src\Titanium.Tls\Bar.cs"/>
    </source_files>
  </module>
</modules></results>
'@ | Set-Content -LiteralPath $clean -Encoding UTF8
        $hash = (Get-FileHash -LiteralPath $clean -Algorithm SHA256).Hash
        $code = Repair-DynamicCoverageFile $clean
        if ($code -ne 0) { throw 'repair of unique ids failed' }
        $hashAfter = (Get-FileHash -LiteralPath $clean -Algorithm SHA256).Hash
        if ($hash -ne $hashAfter) { throw 'repair rewrote a report that had no duplicate ids' }

        $code = Repair-DynamicCoverageFile $xml
        if ($code -ne 0) { throw 'repair failed' }
        $text = Get-Content -LiteralPath $xml -Raw
        $idCount = ([regex]::Matches($text, '<source_file id="1"')).Count
        if ($idCount -ne 1) { throw "expected one remaining source_file id=1, found $idCount" }
        if ($text -notmatch 'Titanium\.Tls\\Foo\.cs' -and $text -notmatch 'Titanium\.Tls/Foo\.cs') {
            throw 'repair dropped the first path for id 1'
        }
        if ($text -match 'Other\.cs') { throw 'repair kept the duplicate path for id 1' }
        if ($text -notmatch 'Bar\.cs') { throw 'repair dropped id 2' }

        $index = Get-CoverageIndex $xml
        $foo = $index.Match('src/Titanium.Tls/Foo.cs')
        if ($foo.Count -eq 0) { throw 'Foo.cs missing after repair' }
        if (-not $foo[0].IsCovered(1) -or -not $foo[0].IsCovered(2)) { throw 'Foo.cs lost covered lines' }
        $bar = $index.Match('src/Titanium.Tls/Bar.cs')
        if ($bar.Count -eq 0 -or $bar[0].IsCovered(4)) { throw 'Bar.cs should be an uncovered line 4' }
        $other = $index.Match('src/Titanium.Quic/Other.cs')
        if ($other.Count -ne 0) { throw 'duplicate path must not become its own file' }

        # The dictionary ReportGenerator builds throws on the duplicate and accepts the repaired file.
        $dup = @{ '1' = 'Foo.cs' }
        $threw = $false
        try { $dup.Add('1', 'Other.cs') } catch { $threw = $true }
        if (-not $threw) { throw 'expected the duplicate id insert to throw' }

        Write-Host 'Repair-DynamicCoverageXml self-test passed'
        return 0
    }
    finally {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-CoverageBenchmark {
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ("cov-bench-" + [guid]::NewGuid().ToString('n'))
    New-Item -ItemType Directory -Path $root | Out-Null
    try {
        Initialize-CoverageType
        $xml = Join-Path $root 'coverage.xml'
        $modules = 300
        $ranges = 4500
        $write = [System.Diagnostics.Stopwatch]::StartNew()
        [Twp.TestHygiene.CoverageIndex]::WriteSynthetic($xml, $modules, $ranges)
        $write.Stop()
        $bytes = (Get-Item -LiteralPath $xml).Length
        $mb = [math]::Round($bytes / 1MB, 1)

        $repairWatch = [System.Diagnostics.Stopwatch]::StartNew()
        $code = Repair-DynamicCoverageFile $xml
        $repairWatch.Stop()
        if ($code -ne 0) { throw 'benchmark repair failed' }

        $load = [System.Diagnostics.Stopwatch]::StartNew()
        $index = Get-CoverageIndex $xml
        $matched = 0
        for ($i = 0; $i -lt $modules; $i++) {
            $hits = $index.Match("src/Comp/File$i.cs")
            if ($hits.Count -eq 0) { throw "benchmark missed src/Comp/File$i.cs" }
            $matched += $hits.Count
        }
        $load.Stop()

        $show = [System.Diagnostics.Stopwatch]::StartNew()
        & (Get-PowerShellHost) -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'Show-FileCoverage.ps1') -CoverageXml $xml -Top 10 | Out-Null
        $showExit = $LASTEXITCODE
        $show.Stop()
        if ($showExit -ne 0) { throw "benchmark Show-FileCoverage exit $showExit" }

        Write-Host ("Synthetic coverage {0} MB, {1} files x {2} ranges" -f $mb, $modules, $ranges)
        Write-Host ("Write {0:N2}s; repair {1:N2}s; index+{2} lookups {3:N2}s; Show-FileCoverage -Top 10 {4:N2}s" -f $write.Elapsed.TotalSeconds, $repairWatch.Elapsed.TotalSeconds, $modules, $load.Elapsed.TotalSeconds, $show.Elapsed.TotalSeconds)
        if ($load.Elapsed.TotalSeconds -ge 5) {
            throw "index of $mb MB took $([math]::Round($load.Elapsed.TotalSeconds, 2))s"
        }
        if ($show.Elapsed.TotalSeconds -ge 8) {
            throw "Show-FileCoverage took $([math]::Round($show.Elapsed.TotalSeconds, 2))s"
        }
        Write-Host 'Coverage benchmark passed'
        return 0
    }
    finally {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) { exit (Invoke-RepairSelfTest) }
if ($Benchmark) { exit (Invoke-CoverageBenchmark) }
exit (Repair-DynamicCoverageFile $CoverageXml)
