# Compares fresh BenchmarkDotNet full JSON exports against the committed baselines.
#
# The baselines live per machine under src/Titanium.Tls/design/perf-baselines/<machine>/ and
# src/Titanium.Quic/design/perf-baselines/<machine>/ as runN-<cell>.json, three runs per cell. This
# script takes the median of those three run medians as the reference for each benchmark and prints
# the fresh/reference ratio.
#
# Advisory only: a ratio above -ThresholdPercent prints a warning and never fails the job, because the
# runner is not the machine the baseline was recorded on. Use -FailOnRegression to make it a gate.
#
#   pwsh tools/managed-stack/compare-perf-regression.ps1 `
#       -BaselineDir src/Titanium.Tls/design/perf-baselines/linuxmini -FreshDir artifacts/perf-tls
param(
    [Parameter(Mandatory = $true)] [string] $BaselineDir,
    [Parameter(Mandatory = $true)] [string] $FreshDir,
    [double] $ThresholdPercent = 10,
    [string] $Label = 'perf',
    [switch] $FailOnRegression
)

$ErrorActionPreference = 'Stop'

function Get-Medians([string] $dir) {
    # BenchmarkDotNet spells the parameter list differently across exporter versions
    # ("Stack:" vs "stack:"), so keys are matched case-insensitively.
    $map = [System.Collections.Generic.Dictionary[string, System.Collections.Generic.List[double]]]::new(
        [System.StringComparer]::OrdinalIgnoreCase)
    foreach ($file in Get-ChildItem -LiteralPath $dir -Recurse -Filter '*.json' -File) {
        $json = $null
        try {
            $json = Get-Content -Raw -LiteralPath $file.FullName | ConvertFrom-Json
        }
        catch {
            continue
        }

        if ($null -eq $json -or $null -eq $json.Benchmarks) { continue }
        foreach ($benchmark in $json.Benchmarks) {
            $name = $benchmark.FullName
            $median = $benchmark.Statistics.Median
            if ([string]::IsNullOrWhiteSpace($name) -or $null -eq $median) { continue }
            if (-not $map.ContainsKey($name)) { $map[$name] = [System.Collections.Generic.List[double]]::new() }
            $map[$name].Add([double] $median)
        }
    }

    $out = [System.Collections.Generic.Dictionary[string, double]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($name in $map.Keys) {
        $values = @($map[$name] | Sort-Object)
        $mid = [int] [math]::Floor($values.Count / 2)
        $out[$name] = if ($values.Count % 2 -eq 0) { ($values[$mid - 1] + $values[$mid]) / 2 } else { $values[$mid] }
    }

    return $out
}

if (-not (Test-Path -LiteralPath $BaselineDir)) {
    Write-Host "[$Label] no baseline directory at $BaselineDir; nothing to compare."
    exit 0
}

$baseline = Get-Medians $BaselineDir
if ($baseline.Count -eq 0) {
    Write-Host "[$Label] no baseline benchmarks under $BaselineDir; nothing to compare."
    exit 0
}

if (-not (Test-Path -LiteralPath $FreshDir)) {
    Write-Host "[$Label] no fresh export directory at $FreshDir; nothing to compare."
    exit 0
}

$fresh = Get-Medians $FreshDir
if ($fresh.Count -eq 0) {
    Write-Host "[$Label] no fresh BenchmarkDotNet export under $FreshDir; nothing to compare."
    exit 0
}

$limit = 1.0 + ($ThresholdPercent / 100.0)
$rows = [System.Collections.Generic.List[string]]::new()
$regressions = [System.Collections.Generic.List[string]]::new()
$missing = [System.Collections.Generic.List[string]]::new()

$rows.Add('| Benchmark | Baseline median (ns) | Fresh median (ns) | Ratio | Verdict |')
$rows.Add('| --- | ---: | ---: | ---: | --- |')
foreach ($name in ($baseline.Keys | Sort-Object)) {
    if (-not $fresh.ContainsKey($name)) {
        $missing.Add($name)
        continue
    }

    $before = $baseline[$name]
    $after = $fresh[$name]
    $ratio = if ($before -eq 0) { 0 } else { $after / $before }
    # Above 1.00 is slower than the committed baseline (every median here is a time).
    $verdict = if ($ratio -gt $limit) { 'WARN slower' } else { 'ok' }
    if ($ratio -gt $limit) {
        $regressions.Add(('{0:N3}x {1}' -f $ratio, $name))
    }

    $rows.Add(('| {0} | {1:N1} | {2:N1} | {3:N3} | {4} |' -f $name, $before, $after, $ratio, $verdict))
}

$title = "$Label advisory benchmark check against $BaselineDir (warn above $ThresholdPercent% slower)"
Write-Host $title
Write-Host ''
$rows | ForEach-Object { Write-Host $_ }
if ($missing.Count -gt 0) {
    Write-Host ''
    Write-Host "Not measured this run (baseline only): $($missing.Count)"
}

if ($env:GITHUB_STEP_SUMMARY) {
    $summary = [System.Collections.Generic.List[string]]::new()
    $summary.Add("### $title")
    $summary.Add('')
    $summary.Add('Advisory: the runner is not the machine the baseline was recorded on, so a ratio here is a coarse')
    $summary.Add('regression tripwire rather than a parity number. Nothing in this job fails the pull request.')
    $summary.Add('')
    $summary | ForEach-Object { $_ } | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
    $rows | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}

if ($regressions.Count -eq 0) {
    Write-Host ''
    Write-Host "[$Label] no benchmark is more than $ThresholdPercent% slower than its baseline."
    exit 0
}

Write-Host ''
foreach ($regression in $regressions) {
    Write-Warning "[$Label] slower than the committed baseline: $regression"
}

if ($env:GITHUB_STEP_SUMMARY) {
    "`n**$($regressions.Count) benchmark(s) more than $ThresholdPercent% slower:**`n" |
        Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
    $regressions | ForEach-Object { "- $_" } | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}

if ($FailOnRegression) {
    throw "[$Label] $($regressions.Count) benchmark(s) regressed more than $ThresholdPercent%."
}

Write-Host "[$Label] advisory only; not failing the job."
exit 0
