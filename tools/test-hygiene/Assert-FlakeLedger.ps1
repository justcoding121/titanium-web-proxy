#Requires -Version 5.1
<#
.SYNOPSIS
  Fails a test job when a test only passed because it was retried, unless that flake is on the ledger.

.DESCRIPTION
  tools/ci/Invoke-DotnetTestRetry.ps1 retries a small failing set and then reports it to
  flaky-retried.json. Historically nothing read that file, so a retried-to-green test was indistinguish-
  able from a deterministic one and flakes accumulated until they blocked a release.

  This script reads the report and enforces tools/test-hygiene/flake-ledger.md:
    - a retried test that is not on the ledger            -> error (the check fails)
    - a retried test on the ledger whose expiry has passed -> error
    - a test on the ledger that did not flake this run     -> warning (the entry is stale)

  A flake is debt; the ledger makes it visible, owned and dated instead of silent.

.PARAMETER Report
  The flaky-retried.json produced by Invoke-DotnetTestRetry.ps1. Missing file means no retries happened.

.PARAMETER Ledger
  The ledger markdown. Defaults to flake-ledger.md next to this script.

.PARAMETER AsOf
  Date used to evaluate expiry. Defaults to today (UTC). Exists for the self-test.

.EXAMPLE
  pwsh -File tools/test-hygiene/Assert-FlakeLedger.ps1 -Report coverage/unit/flaky-retried.json
#>
param(
    [string] $Report = 'coverage/flaky-retried.json',
    [string] $Ledger = (Join-Path $PSScriptRoot 'flake-ledger.md'),
    [datetime] $AsOf = [datetime]::UtcNow.Date,
    [switch] $SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-LedgerRows {
    param([string] $Path)

    $rows = @{}
    if (-not (Test-Path -LiteralPath $Path)) { return $rows }

    foreach ($line in Get-Content -LiteralPath $Path) {
        $t = $line.Trim()
        if (-not $t.StartsWith('|')) { continue }
        # Skip the header row and the --- separator row.
        if ($t -match '^\|\s*test\s*\|') { continue }
        if ($t -match '^\|\s*-{2,}') { continue }
        $cells = $t.Trim('|').Split('|') | ForEach-Object { $_.Trim() }
        if ($cells.Count -lt 4) { continue }
        $name = $cells[0].Trim('`')
        if ([string]::IsNullOrWhiteSpace($name)) { continue }

        $expiry = $null
        $parsed = [datetime]::MinValue
        if ([datetime]::TryParse($cells[2], [ref] $parsed)) { $expiry = $parsed.Date }

        $rows[$name] = [pscustomobject]@{
            test       = $name
            owner      = $cells[1]
            expires    = $expiry
            root_cause = $cells[3]
        }
    }
    return $rows
}

function Read-RetriedTests {
    param([string] $Path)

    if (-not (Test-Path -LiteralPath $Path)) { return @() }
    $raw = Get-Content -LiteralPath $Path -Raw -ErrorAction SilentlyContinue
    if ([string]::IsNullOrWhiteSpace($raw)) { return @() }
    try { $entries = @($raw | ConvertFrom-Json) } catch { return @() }
    # Entries are { test, attempt1, attempt2 }. Only attempt1 -> Passed counts as a masked flake:
    # a test that was retried and still failed is an ordinary failure, reported by the test job.
    return @($entries | Where-Object {
            $_ -and $_.test -and "$($_.attempt2)" -eq 'Passed'
        } | ForEach-Object { [string]$_.test })
}

function Invoke-Check {
    param([string] $ReportPath, [string] $LedgerPath, [datetime] $Date, [switch] $SelfTest)

    # Self-test cases deliberately fail; emitting ::error::/::warning:: workflow commands for them
    # attached three bogus failure annotations to every PR that ran lint-workflows.
    $emitAnnotations = -not $SelfTest
    $ledger = Read-LedgerRows $LedgerPath
    $retried = Read-RetriedTests $ReportPath
    $errors = New-Object System.Collections.Generic.List[string]
    $warnings = New-Object System.Collections.Generic.List[string]

    foreach ($test in $retried) {
        if ($test -eq '<whole-batch-retry>') {
            # Invoke-DotnetTestRetry fell back to re-running the whole batch and that rerun passed.
            # There is no single test name to fix, so this can never be ledgered: the point is that
            # a batch failure must not be absorbed by a rerun.
            $errors.Add(@(
                    "A test run failed and only passed when the whole batch was re-run."
                    "  The rerun hides which test was broken and why, so the job cannot be trusted."
                    "  Split the failure under the per-test retry cap (MaxRetriedTests) so the retried test"
                    "  is named, then fix it at the source - see Titanium.TestKit.Shared.Wait."
                ) -join [Environment]::NewLine)
            continue
        }

        if (-not $ledger.ContainsKey($test)) {
            $errors.Add(@(
                    "Retried flaky test with no ledger entry: $test"
                    "  It failed, then passed on retry. That is a broken test, not a green one."
                    "  Fix the race at its source (wait on every signal the asserts need - see Titanium.TestKit.Shared.Wait),"
                    "  or add a row to $LedgerPath with an owner, an expiry date and a real root cause."
                ) -join [Environment]::NewLine)
            continue
        }

        $row = $ledger[$test]
        if ($null -eq $row.expires) {
            $errors.Add("Ledger entry for $test has no parsable expiry date in column 3.")
            continue
        }
        if ($row.expires -lt $Date) {
            $errors.Add(@(
                    "Ledger entry for $test expired on $($row.expires.ToString('yyyy-MM-dd')) (owner: $($row.owner))."
                    "  Fix the test, or extend the date deliberately as part of a reviewed change."
                ) -join [Environment]::NewLine)
        }
        if ([string]::IsNullOrWhiteSpace($row.root_cause) -or $row.root_cause -match '^(flaky|unknown|tbd|n/?a)$') {
            $errors.Add("Ledger entry for $test needs a concrete root_cause, not '$($row.root_cause)'.")
        }
        if ([string]::IsNullOrWhiteSpace($row.owner)) {
            $errors.Add("Ledger entry for $test needs an owner.")
        }
    }

    foreach ($name in $ledger.Keys) {
        if ($retried -notcontains $name) {
            $warnings.Add("Ledger entry for $name no longer flakes. Remove the row if it is fixed.")
        }
    }

    foreach ($w in $warnings) {
        if ($emitAnnotations) { Write-Host "::warning::$w" } else { Write-Host "warning: $w" }
    }

    if ($errors.Count -gt 0) {
        foreach ($e in $errors) {
            $text = $e -replace "`n", ' '
            if ($emitAnnotations) { Write-Host "::error::$text" } else { Write-Host "error: $text" }
        }
        Write-Host ''
        Write-Host "Flake ledger check FAILED ($($errors.Count) problem(s))."
        return 1
    }

    $summary = if (@($retried).Count -eq 0) {
        'No test needed a retry.'
    }
    else {
        "All $(@($retried).Count) retried test(s) are on the ledger with a live expiry."
    }
    Write-Host "Flake ledger check passed. $summary"
    return 0
}

function Invoke-SelfTest {
    $tmp = Join-Path ([System.IO.Path]::GetTempPath()) ("flake-ledger-selftest-" + [guid]::NewGuid().ToString('n'))
    New-Item -ItemType Directory -Force -Path $tmp | Out-Null
    try {
        $ledger = Join-Path $tmp 'ledger.md'
        $report = Join-Path $tmp 'report.json'
        $today = [datetime]'2026-12-02'

        $header = @(
            '| test | owner | expires | root_cause |',
            '| --- | --- | --- | --- |'
        )

        function Write-Case([string[]] $ledgerRows, [string] $json) {
            $body = $header + $ledgerRows -join "`n"
            Set-Content -LiteralPath $ledger -Value $body -Encoding utf8
            Set-Content -LiteralPath $report -Value $json -Encoding utf8
        }

        # 1. No retries at all -> pass.
        Write-Case @() '[]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 0) { throw 'self-test: empty report should pass' }

        # 2. A retried test with no ledger row -> fail.
        Write-Case @() '[{"test":"A.B","attempt1":"Failed","attempt2":"Passed"}]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 1) { throw 'self-test: unledgered retry should fail' }

        # 3. Ledgered, live expiry, real root cause -> pass.
        Write-Case @('| A.B | alice | 2027-01-01 | polled counter, asserted histogram |') `
            '[{"test":"A.B","attempt1":"Failed","attempt2":"Passed"}]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 0) { throw 'self-test: live ledger row should pass' }

        # 4. Ledgered but expired -> fail.
        Write-Case @('| A.B | alice | 2026-01-01 | polled counter, asserted histogram |') `
            '[{"test":"A.B","attempt1":"Failed","attempt2":"Passed"}]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 1) { throw 'self-test: expired row should fail' }

        # 5. Ledgered but "flaky" as the root cause -> fail.
        Write-Case @('| A.B | alice | 2027-01-01 | flaky |') `
            '[{"test":"A.B","attempt1":"Failed","attempt2":"Passed"}]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 1) { throw 'self-test: vague root cause should fail' }

        # 6. Retried twice and still failed -> ordinary failure, not a masked flake -> pass.
        Write-Case @() '[{"test":"A.B","attempt1":"Failed","attempt2":"Failed"}]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 0) { throw 'self-test: still-failing retry should pass here' }

        # 7. Ledger row that no longer flakes -> warning only, still pass.
        Write-Case @('| X.Y | bob | 2027-01-01 | some real cause |') '[]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 0) { throw 'self-test: stale row should only warn' }

        # 8. Missing report file -> pass (no retries ran).
        if ((Invoke-Check (Join-Path $tmp 'absent.json') $ledger $today -SelfTest) -ne 0) {
            throw 'self-test: missing report should pass'
        }

        # 9. Whole-batch retry that passed -> fail. This entry has no single test name, so it can
        #    never be ledgered; a batch failure absorbed by a rerun must always fail the job.
        Write-Case @() '[{"test":"<whole-batch-retry>","attempt1":"Failed","attempt2":"Passed"}]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 1) {
            throw 'self-test: whole-batch retry that passed should fail'
        }

        # 10. Whole-batch retry that also failed -> ordinary failure, reported by the test job -> pass.
        Write-Case @() '[{"test":"<whole-batch-retry>","attempt1":"Failed","attempt2":"Failed"}]'
        if ((Invoke-Check $report $ledger $today -SelfTest) -ne 0) {
            throw 'self-test: whole-batch retry that still failed should pass here'
        }

        Write-Host 'Assert-FlakeLedger self-test ok'
        return 0
    }
    finally {
        Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) { exit (Invoke-SelfTest) }
exit (Invoke-Check $Report $Ledger $AsOf)
