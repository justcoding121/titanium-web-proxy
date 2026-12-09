# Run `dotnet test` once; on a small failure set, retry only those tests and report them.
# Whole-batch retry is the fallback when TRX is missing or too many tests failed.
param(
    [Parameter(ParameterSetName = 'Run', Mandatory = $true)][object]$Arguments,
    [Parameter(ParameterSetName = 'Run', Mandatory = $true)][string]$ResultsDir,
    [Parameter(ParameterSetName = 'Run')][int]$MaxRetriedTests = 5,
    [Parameter(ParameterSetName = 'SelfTest')][switch]$SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function ConvertTo-ArgArray([object]$Value) {
    if ($null -eq $Value) { return @() }
    if ($Value -is [string]) { return @([string]$Value) }
    if ($Value -is [System.Collections.IEnumerable]) {
        $list = New-Object System.Collections.Generic.List[string]
        foreach ($item in $Value) {
            if ($null -ne $item -and "$item" -ne '') { [void]$list.Add([string]$item) }
        }
        return $list.ToArray()
    }
    return @([string]$Value)
}

function Expand-RspArgs([string[]]$argsIn) {
    $out = New-Object System.Collections.Generic.List[string]
    foreach ($a in $argsIn) {
        if ($a -like '@*') {
            $rsp = $a.Substring(1).Trim('"')
            if (-not (Test-Path -LiteralPath $rsp)) { throw "rsp file not found: $rsp" }
            Get-Content -LiteralPath $rsp | ForEach-Object {
                $t = $_.Trim()
                if ($t) { [void]$out.Add($t) }
            }
        }
        else {
            [void]$out.Add($a)
        }
    }
    return $out.ToArray()
}

function Get-FailedTestsFromTrx([string]$trxPath) {
    if (-not (Test-Path -LiteralPath $trxPath)) { return @() }
    $raw = Get-Content -LiteralPath $trxPath -Raw -ErrorAction SilentlyContinue
    if ([string]::IsNullOrWhiteSpace($raw)) { return @() }
    try { [xml]$doc = $raw } catch { return @() }
    $ns = New-Object System.Xml.XmlNamespaceManager($doc.NameTable)
    $ns.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')

    $defs = @{}
    foreach ($unit in $doc.SelectNodes('//t:TestDefinitions/t:UnitTest', $ns)) {
        $id = $unit.GetAttribute('id')
        $method = $unit.SelectSingleNode('t:TestMethod', $ns)
        if (-not $method) { continue }
        # TRX may store an assembly-qualified className; FQN filters want the type only.
        $className = (($method.GetAttribute('className') -split ',')[0]).Trim()
        $name = $method.GetAttribute('name')
        if ([string]::IsNullOrWhiteSpace($className) -or [string]::IsNullOrWhiteSpace($name)) { continue }
        $defs[$id] = "$className.$name"
    }

    $failed = New-Object System.Collections.Generic.List[string]
    foreach ($result in $doc.SelectNodes('//t:Results/t:UnitTestResult', $ns)) {
        if ($result.GetAttribute('outcome') -ne 'Failed') { continue }
        $testId = $result.GetAttribute('testId')
        if ($defs.ContainsKey($testId)) {
            $failed.Add([string]$defs[$testId])
        }
        else {
            $fallback = $result.GetAttribute('testName')
            if (-not [string]::IsNullOrWhiteSpace($fallback)) { $failed.Add([string]$fallback) }
        }
    }
    return @($failed | Select-Object -Unique)
}

function Write-RetryReport([object[]]$entries) {
    $jsonPath = Join-Path $ResultsDir 'flaky-retried.json'
    $list = @($entries | Where-Object { $null -ne $_ })
    $json = if ($list.Length -eq 0) { '[]' } else { ConvertTo-Json -InputObject $list -Depth 5 }
    New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null
    Set-Content -LiteralPath $jsonPath -Value $json -Encoding utf8

    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "## Retried tests"
        if ($list.Length -eq 0) {
            Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value "_none_"
        }
        else {
            foreach ($e in $list) {
                Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ("- `{0}`: {1} -> {2}" -f $e.test, $e.attempt1, $e.attempt2)
            }
        }
    }
    foreach ($e in $list) {
        Write-Host ("::warning::Retried flaky test {0} ({1} -> {2})" -f $e.test, $e.attempt1, $e.attempt2)
    }
}

function Get-WholeBatchReport {
    # A whole-batch retry is still a retry. Returning nothing here used to write an empty
    # flaky-retried.json, so Assert-FlakeLedger saw "no flakes" and the job went green even though
    # attempt 1 had failed. The batch is reported as one entry so the ledger gate sees it: attempt2
    # is Passed only when the rerun really was clean, which is the definition of a masked flake.
    # (failed=0 with a non-zero exit means the host crashed, which no test retry can attribute.)
    param(
        [int] $Exit1,
        [int] $ExitBatch,
        [int] $FailedCount,
        [int] $Cap
    )

    if ($Exit1 -eq 0 -and $ExitBatch -eq 0) {
        return @()
    }

    $detail = if ($FailedCount -gt 0) {
        "$FailedCount failing test(s) exceeded the per-test cap of $Cap"
    }
    else {
        'attempt 1 produced no TRX or crashed before reporting tests'
    }

    return @([pscustomobject]@{
            test     = '<whole-batch-retry>'
            attempt1 = 'Failed'
            attempt2 = if ($ExitBatch -eq 0) { 'Passed' } else { 'Failed' }
            detail   = $detail
        })
}

function Invoke-SelfTest {
    $root = Join-Path $PSScriptRoot 'testdata/trx'
    $single = @(Get-FailedTestsFromTrx (Join-Path $root 'single-failure.trx'))
    if ($single.Length -ne 1 -or $single[0] -ne 'Titanium.Web.Proxy.UnitTests.FlakyTests.FlakyOnce') {
        throw "self-test: single-failure expected one FlakyOnce, got: $($single -join ',')"
    }
    $over = @(Get-FailedTestsFromTrx (Join-Path $root 'over-cap.trx'))
    if ($over.Length -lt 6) {
        throw "self-test: over-cap expected >=6 failures, got $($over.Length)"
    }
    if ($over[0] -ne 'Titanium.Web.Proxy.UnitTests.BulkFailTests.Fail1') {
        throw "self-test: assembly-qualified className not stripped: $($over[0])"
    }
    $empty = @(Get-FailedTestsFromTrx (Join-Path $root 'empty-crash.trx'))
    if ($empty.Length -ne 0) {
        throw "self-test: empty-crash expected 0 failures, got $($empty.Length)"
    }
    $missing = @(Get-FailedTestsFromTrx (Join-Path $root 'does-not-exist.trx'))
    if ($missing.Length -ne 0) {
        throw "self-test: missing trx should yield empty list"
    }

    # Whole-batch fallback. A batch that fails and then passes must be REPORTED, because
    # Assert-FlakeLedger reads flaky-retried.json to decide whether CI is green.
    # 1. batch failed, rerun clean -> one <whole-batch-retry> entry that passed on retry.
    $passed = @(Get-WholeBatchReport -Exit1 1 -ExitBatch 0 -FailedCount 12 -Cap 5)
    if ($passed.Length -ne 1) { throw "self-test: whole-batch clean rerun should report one entry, got $($passed.Length)" }
    if ($passed[0].test -ne '<whole-batch-retry>') { throw "self-test: whole-batch entry name was $($passed[0].test)" }
    if ($passed[0].attempt1 -ne 'Failed' -or $passed[0].attempt2 -ne 'Passed') {
        throw "self-test: whole-batch outcome was $($passed[0].attempt1) -> $($passed[0].attempt2), expected Failed -> Passed"
    }
    if ("$($passed[0].detail)" -notmatch 'exceeded the per-test cap of 5') {
        throw "self-test: whole-batch detail lost the cap: $($passed[0].detail)"
    }

    # 2. batch failed, rerun also failed -> still reported, as Failed (an ordinary failure).
    $failedBoth = @(Get-WholeBatchReport -Exit1 1 -ExitBatch 1 -FailedCount 12 -Cap 5)
    if ($failedBoth.Length -ne 1 -or $failedBoth[0].attempt2 -ne 'Failed') {
        throw "self-test: whole-batch failed rerun should report one Failed entry"
    }

    # 3. Host crashed before writing a TRX (failed=0, non-zero exit) -> reported, not swallowed.
    $crash = @(Get-WholeBatchReport -Exit1 1 -ExitBatch 0 -FailedCount 0 -Cap 5)
    if ($crash.Length -ne 1 -or "$($crash[0].detail)" -notmatch 'no TRX or crashed') {
        throw "self-test: crashed attempt 1 should report the crash detail"
    }

    # 4. Both runs clean -> nothing to report (no retry was masked).
    $none = @(Get-WholeBatchReport -Exit1 0 -ExitBatch 0 -FailedCount 0 -Cap 5)
    if ($none.Length -ne 0) { throw "self-test: two clean runs should report nothing, got $($none.Length)" }

    Write-Host 'Invoke-DotnetTestRetry self-test ok'
    exit 0
}

if ($SelfTest) { Invoke-SelfTest }

$effectiveArgs = Expand-RspArgs (ConvertTo-ArgArray $Arguments)

New-Item -ItemType Directory -Force -Path $ResultsDir | Out-Null
$attempt1 = Join-Path $ResultsDir 'attempt1.trx'
$report = New-Object System.Collections.Generic.List[object]

Write-Host "dotnet test (attempt 1) -> $ResultsDir"
$argList = @($effectiveArgs) + @(
    '--logger', "trx;LogFileName=attempt1.trx",
    '--results-directory', $ResultsDir
)
& dotnet test @argList
$exit1 = $LASTEXITCODE
if ($exit1 -eq 0) {
    Write-RetryReport @()
    exit 0
}

    $failed = @(Get-FailedTestsFromTrx $attempt1)
if ($failed.Length -eq 0 -or $failed.Length -gt $MaxRetriedTests) {
    Write-Host ("Per-test retry skipped (failed={0}, cap={1}); whole-batch retry once." -f $failed.Length, $MaxRetriedTests)
    Start-Sleep -Seconds 5
    $batchDir = Join-Path $ResultsDir 'batch-retry'
    New-Item -ItemType Directory -Force -Path $batchDir | Out-Null
    $batchArgs = @($effectiveArgs) + @(
        '--logger', 'trx;LogFileName=batch-retry.trx',
        '--results-directory', $batchDir
    )
    & dotnet test @batchArgs
    $exitBatch = $LASTEXITCODE

    Write-RetryReport (Get-WholeBatchReport -Exit1 $exit1 -ExitBatch $exitBatch -FailedCount $failed.Length -Cap $MaxRetriedTests)
    exit $exitBatch
}

# Preserve an existing --filter (including category) by AND-ing the FQN list.
$existingFilter = $null
for ($i = 0; $i -lt $effectiveArgs.Length; $i++) {
    if ($effectiveArgs[$i] -eq '--filter' -and ($i + 1) -lt $effectiveArgs.Length) {
        $existingFilter = $effectiveArgs[$i + 1]
        break
    }
}

$fqnParts = foreach ($t in $failed) { "FullyQualifiedName=$t" }
$retryFilter = ($fqnParts -join '|')
if ($existingFilter) {
    # Parentheses required: & binds tighter than | in the VSTest filter language.
    $retryFilter = "($existingFilter)&($retryFilter)"
}

$retryArgs = New-Object System.Collections.Generic.List[string]
for ($i = 0; $i -lt $effectiveArgs.Length; $i++) {
    if ($effectiveArgs[$i] -eq '--filter') {
        $i++  # skip value
        continue
    }
    if ($effectiveArgs[$i] -eq '--results-directory' -or $effectiveArgs[$i] -eq '--logger') {
        $i++  # skip value; helper re-adds these
        continue
    }
    $retryArgs.Add($effectiveArgs[$i])
}
$retryArgs.Add('--filter')
$retryArgs.Add($retryFilter)

$retryDir = Join-Path $ResultsDir 'retry'
New-Item -ItemType Directory -Force -Path $retryDir | Out-Null
Write-Host "dotnet test (per-test retry of $($failed.Length) test(s))"
$retryCmd = @($retryArgs.ToArray()) + @(
    '--logger', 'trx;LogFileName=attempt2.trx',
    '--results-directory', $retryDir
)
& dotnet test @retryCmd
$exit2 = $LASTEXITCODE

$attempt2Path = Join-Path $retryDir 'attempt2.trx'
$stillFailed = @(Get-FailedTestsFromTrx $attempt2Path)
foreach ($t in $failed) {
    $outcome2 = if ($stillFailed -contains $t) { 'Failed' } else { 'Passed' }
    if ($exit2 -ne 0 -and $stillFailed.Length -eq 0 -and $outcome2 -eq 'Passed') {
        # No TRX detail; treat as failed if the process failed.
        $outcome2 = 'Failed'
    }
    if ($exit2 -eq 0) { $outcome2 = 'Passed' }
    $report.Add([pscustomobject]@{ test = $t; attempt1 = 'Failed'; attempt2 = $outcome2 })
}

Write-RetryReport $report.ToArray()
exit $exit2
