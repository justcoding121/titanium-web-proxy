# Fail a pull request when changed lines in a measured file are under 90% covered.
# A qa-waiver label skips the gate. A push that is not a pull request exits 0.
param(
    [string]$CoverageXml = 'coverage/coverage.xml',
    [string]$BaseRef = '',
    [double]$Minimum = 90,
    [switch]$SelfTest
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'CoverageXml.ps1')

function Invoke-ChangedLineGate($Index, $Changed, [double]$Minimum) {
    $covered = 0
    $measured = 0
    $misses = New-Object System.Collections.Generic.List[string]
    foreach ($path in @($Changed.Keys | Sort-Object)) {
        # Diff coverage is a product-code gate. Tests, tools, examples, benchmarks, and
        # samples are not shipping library code exercised by the unit suites.
        if ($path -match '(^|/)(tests|tools|examples|benchmarks|samples)/') {
            continue
        }

        $matched = $Index.Match($path)
        if ($matched.Count -eq 0) {
            Write-Host "Coverage XML has no source entry for $path."
            continue
        }

        $anyRanges = $false
        foreach ($file in $matched) {
            if ($file.RawRanges -gt 0) { $anyRanges = $true; break }
        }
        if (-not $anyRanges) {
            Write-Host "Coverage XML has no ranges to map onto $path."
            continue
        }

        foreach ($lineNo in @($Changed[$path])) {
            $hit = $false
            $known = $false
            foreach ($file in $matched) {
                if ($file.IsKnown([int]$lineNo)) {
                    $known = $true
                    # Same line can be recorded by every test assembly. Prefer any hit over a miss.
                    if ($file.IsCovered([int]$lineNo)) {
                        $hit = $true
                        break
                    }
                }
            }
            if ($known) {
                $measured++
                if ($hit) {
                    $covered++
                }
                else {
                    $misses.Add("${path}:${lineNo}")
                }
            }
        }
    }

    if ($measured -eq 0) {
        Write-Host "Changed lines were not present in the coverage ranges, so diff coverage is not applied."
        return 0
    }

    $pct = [math]::Round(100.0 * $covered / $measured, 2)
    Write-Host "Diff coverage $pct% ($covered/$measured mapped lines)."
    if ($misses.Count -gt 0 -and $misses.Count -le 40) {
        Write-Host "Uncovered changed lines:"
        foreach ($miss in $misses) { Write-Host "  $miss" }
    }
    elseif ($misses.Count -gt 40) {
        Write-Host "Uncovered changed lines ($($misses.Count); first 40):"
        foreach ($miss in ($misses | Select-Object -First 40)) { Write-Host "  $miss" }
    }
    if ($pct + 0.001 -lt $Minimum) {
        Write-Host "::error::Changed-line coverage $pct% is below $Minimum%."
        return 1
    }
    return 0
}

function Invoke-AssertSelfTest {
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ("diff-cov-" + [guid]::NewGuid().ToString('n'))
    New-Item -ItemType Directory -Path $root | Out-Null
    $savedEvent = $env:GITHUB_EVENT_NAME
    $savedWaiver = $env:QA_WAIVER
    try {
        $xml = Join-Path $root 'coverage.xml'
        @'
<?xml version="1.0" encoding="utf-8"?>
<results><modules>
  <module name="a.dll">
    <functions><function name="A" type_name="A"><ranges>
      <range source_id="1" start_line="1" end_line="2" covered="yes"/>
      <range source_id="1" start_line="3" end_line="3" covered="no"/>
      <range source_id="2" start_line="1" end_line="1" covered="yes"/>
    </ranges></function></functions>
    <source_files>
      <source_file id="1" path="C:\repo\src\Titanium.Tls\Foo.cs"/>
      <source_file id="1" path="C:\repo\src\Titanium.Tls\Ignored.cs"/>
      <source_file id="2" path="C:\repo\benchmarks\Titanium.Managed.Benchmarks\BenchmarkConfig.cs"/>
    </source_files>
  </module>
  <module name="b.dll">
    <functions><function name="A" type_name="A"><ranges>
      <range source_id="1" start_line="3" end_line="3" covered="yes"/>
    </ranges></function></functions>
    <source_files>
      <source_file id="1" path="D:\agent\src\Titanium.Tls\Foo.cs"/>
    </source_files>
  </module>
</modules></results>
'@ | Set-Content -LiteralPath $xml -Encoding UTF8

        $index = Get-CoverageIndex $xml
        # Same source id in two modules must not mix Foo.cs with BenchmarkConfig.cs.
        # A second module covering line 3 wins over the miss. tests/, benchmarks/, and samples/ are not scored.
        $changed = @{
            'src/Titanium.Tls/Foo.cs' = @(1, 2, 3)
            'src/Titanium.Tls/AssemblyMarker.cs' = @(1)
            'benchmarks/Titanium.Managed.Benchmarks/BenchmarkConfig.cs' = @(1)
            'samples/TlsStreamEcho/Program.cs' = @(1, 2, 3)
            'tests/Titanium.Tls.Tests/FooTests.cs' = @(1, 2, 3)
        }
        $code = Invoke-ChangedLineGate $index $changed 90
        if ($code -ne 0) { throw "expected the covered src lines to pass, got $code" }

        $low = @{ 'src/Titanium.Tls/Foo.cs' = @(1, 2, 3, 4) }
        # Line 4 is not in a range, so it is not measured. 3/3 stays at 100%.
        $code = Invoke-ChangedLineGate $index $low 90
        if ($code -ne 0) { throw "unmapped lines must not sink the percentage" }

        $miss = @{ 'src/Titanium.Tls/Bar.cs' = @(1) }
        $code = Invoke-ChangedLineGate $index $miss 90
        if ($code -ne 0) { throw "a file with no source entry must not fail the gate" }

        $benchMiss = @{ 'benchmarks/Titanium.Managed.Benchmarks/Other.cs' = @(8) }
        # No source entry: not measured, exit 0. benchmarks/ and samples/ are excluded even when measured.
        $bare = Join-Path $root 'bare.xml'
        @'
<?xml version="1.0" encoding="utf-8"?>
<results><modules>
  <module name="c.dll">
    <functions><function name="B" type_name="B"><ranges>
      <range source_id="1" start_line="8" end_line="8" covered="no"/>
    </ranges></function></functions>
    <source_files>
      <source_file id="1" path="C:\repo\benchmarks\Titanium.Managed.Benchmarks\Other.cs"/>
    </source_files>
  </module>
</modules></results>
'@ | Set-Content -LiteralPath $bare -Encoding UTF8
        $code = Invoke-ChangedLineGate (Get-CoverageIndex $bare) $benchMiss 90
        if ($code -ne 0) { throw "an uncovered benchmark line must not be scored, got $code" }

        $sampleMiss = @{ 'samples/TlsStreamEcho/Program.cs' = @(8) }
        $sampleXml = Join-Path $root 'sample.xml'
        @'
<?xml version="1.0" encoding="utf-8"?>
<results><modules>
  <module name="s.dll">
    <functions><function name="S" type_name="S"><ranges>
      <range source_id="1" start_line="8" end_line="8" covered="no"/>
    </ranges></function></functions>
    <source_files>
      <source_file id="1" path="C:\repo\samples\TlsStreamEcho\Program.cs"/>
    </source_files>
  </module>
</modules></results>
'@ | Set-Content -LiteralPath $sampleXml -Encoding UTF8
        $code = Invoke-ChangedLineGate (Get-CoverageIndex $sampleXml) $sampleMiss 90
        if ($code -ne 0) { throw "an uncovered sample line must not be scored, got $code" }

        $srcMiss = @{ 'src/Titanium.Tls/Foo.cs' = @(3) }
        $srcOnly = Join-Path $root 'src-miss.xml'
        @'
<?xml version="1.0" encoding="utf-8"?>
<results><modules>
  <module name="a.dll">
    <functions><function name="A" type_name="A"><ranges>
      <range source_id="1" start_line="3" end_line="3" covered="no"/>
    </ranges></function></functions>
    <source_files>
      <source_file id="1" path="C:\repo\src\Titanium.Tls\Foo.cs"/>
    </source_files>
  </module>
</modules></results>
'@ | Set-Content -LiteralPath $srcOnly -Encoding UTF8
        $code = Invoke-ChangedLineGate (Get-CoverageIndex $srcOnly) $srcMiss 90
        if ($code -ne 1) { throw "an uncovered src line must still fail the 90% gate" }

        $repo = Join-Path $root 'repo'
        New-Item -ItemType Directory -Path (Join-Path $repo 'src/Titanium.Tls') -Force | Out-Null
        $savedAuthor = $env:GIT_AUTHOR_NAME
        $savedAuthorEmail = $env:GIT_AUTHOR_EMAIL
        $savedCommitter = $env:GIT_COMMITTER_NAME
        $savedCommitterEmail = $env:GIT_COMMITTER_EMAIL
        $env:GIT_AUTHOR_NAME = 'Coverage Gate'
        $env:GIT_AUTHOR_EMAIL = 'coverage-gate@example.com'
        $env:GIT_COMMITTER_NAME = 'Coverage Gate'
        $env:GIT_COMMITTER_EMAIL = 'coverage-gate@example.com'
        Push-Location $repo
        try {
            git init | Out-Null
            Set-Content -LiteralPath (Join-Path $repo 'README') -Value 'base' -Encoding ASCII
            git add README
            git commit -m 'base' | Out-Null
            $base = (git rev-parse HEAD).Trim()
            git checkout -b feature | Out-Null
            @(
                'line one'
                'line two'
                'line three'
            ) | Set-Content -LiteralPath (Join-Path $repo 'src/Titanium.Tls/Foo.cs') -Encoding ASCII
            git add src/Titanium.Tls/Foo.cs
            git commit -m 'change' | Out-Null
            git update-ref refs/remotes/origin/develop $base

            $env:GITHUB_EVENT_NAME = 'pull_request'
            $env:QA_WAIVER = ''
            $out = @(
                & (Get-PowerShellHost) -NoProfile -ExecutionPolicy Bypass -File $PSCommandPath -CoverageXml $xml -BaseRef develop
            )
            $exit = $LASTEXITCODE
        }
        finally {
            Pop-Location
            $env:GIT_AUTHOR_NAME = $savedAuthor
            $env:GIT_AUTHOR_EMAIL = $savedAuthorEmail
            $env:GIT_COMMITTER_NAME = $savedCommitter
            $env:GIT_COMMITTER_EMAIL = $savedCommitterEmail
        }
        if ($exit -ne 0) { throw "backslash path match should score added src lines, got $exit ($($out -join ' | '))" }
        $joined = $out -join "`n"
        if ($joined -notmatch 'Diff coverage 100% \(3/3 mapped lines\)') { throw "gate did not report full coverage: $joined" }

        Write-Host 'Assert-DiffCoverage self-test passed'
        return 0
    }
    finally {
        $env:GITHUB_EVENT_NAME = $savedEvent
        $env:QA_WAIVER = $savedWaiver
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) { exit (Invoke-AssertSelfTest) }

if ($env:GITHUB_EVENT_NAME -and $env:GITHUB_EVENT_NAME -ne 'pull_request') {
    Write-Host "Diff coverage runs on pull requests."
    exit 0
}
if ($env:QA_WAIVER -eq 'true') {
    Write-Host "qa-waiver label is set. Diff coverage is not a failure."
    exit 0
}
if (-not (Test-Path -LiteralPath $CoverageXml)) {
    Write-Host "No coverage file. Diff coverage has nothing to measure."
    exit 0
}
if ([string]::IsNullOrWhiteSpace($BaseRef)) {
    Write-Host "No base ref. Diff coverage has nothing to compare."
    exit 0
}

$diff = git diff --unified=0 "origin/$BaseRef...HEAD" -- '*.cs'
if ($LASTEXITCODE -ne 0) {
    # Exiting 0 here hid a real failure: a shallow checkout has no merge base, so the three-dot diff
    # cannot be computed at all - and the caller read that as "nothing to measure" instead of "the gate
    # never ran". Say so and fail, so the workflow has to provide usable history.
    Write-Host "::error::git diff could not compute origin/$BaseRef...HEAD (no merge base?). Deepen the checkout before this script."
    exit 1
}

$changed = @{}
$file = ''
$nextLine = 0
$inHunk = $false
foreach ($line in $diff) {
    if ($line.StartsWith('+++ b/')) {
        $file = ($line.Substring(6) -replace '\\', '/')
        $inHunk = $false
        continue
    }
    if ($line.StartsWith('@@')) {
        # Score every added line in the hunk so method signatures alone cannot sink the gate.
        $match = [regex]::Match($line, '\+(\d+)(?:,(\d+))?')
        if ($match.Success -and $file) {
            $nextLine = [int]$match.Groups[1].Value
            $inHunk = $true
        }
        continue
    }
    if (-not $inHunk -or -not $file) { continue }
    if ($line.StartsWith('+') -and -not $line.StartsWith('+++')) {
        if (-not $changed.ContainsKey($file)) {
            $changed[$file] = New-Object System.Collections.Generic.List[int]
        }
        $changed[$file].Add($nextLine)
        $nextLine++
        continue
    }
    if ($line.StartsWith('-') -and -not $line.StartsWith('---')) {
        continue
    }
    # context line
    $nextLine++
}

if ($changed.Count -eq 0) {
    Write-Host "No changed C# lines."
    exit 0
}

$index = Get-CoverageIndex $CoverageXml
exit (Invoke-ChangedLineGate $index $changed $Minimum)
