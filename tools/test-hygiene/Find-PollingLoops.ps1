#Requires -Version 5.1
<#
.SYNOPSIS
  Flags hand-rolled "wait for a background effect" loops in tests.

.DESCRIPTION
  Tests that assert on a signal a background task sets shortly afterwards are the main source of
  flakes in this repo. Hand-written poll loops look equivalent but are not:

    var deadline = Environment.TickCount64 + 2_000;      # fixed wall-clock budget
    while (requests == 0 && Environment.TickCount64 < deadline)
        await Task.Delay(1);
    Assert.AreEqual(1, requests);
    Assert.AreEqual(1, duration);                        # asserts a SECOND signal, never awaited

  That exact shape failed LiteRequest_IsCountedOnce_AndTheActiveGaugeReturns with
  Expected:<1> Actual:<0> on both the attempt and the retry, because ProxyMetrics.RecordRequest
  publishes the counter before the duration histogram.

  This check reports the *risky* shape - a local variable named like a deadline combined with a
  clock comparison in a while condition - and points at Titanium.TestKit.Shared.Wait, which waits
  on the real condition and fails with the observed state. Plenty of legitimate uses exist
  (polling a state machine under test, deliberate slow-path coverage), so findings are reported as
  warnings by default and only fail the build with -FailOnFindings.

.PARAMETER Root
  Directory to scan. Defaults to tests/.

.PARAMETER FailOnFindings
  Treat findings as errors. CI passes this for the assemblies that must stay clean.

.PARAMETER Exclude
  Additional path fragments to skip, on top of obj/bin.

.EXAMPLE
  pwsh -File tools/test-hygiene/Find-PollingLoops.ps1 -Root tests -FailOnFindings
#>
param(
    [string] $Root = 'tests',
    [switch] $FailOnFindings,
    [string[]] $Exclude = @(),
    [switch] $SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Find-PollingLoop {
    param([string[]] $Lines)

    $findings = New-Object System.Collections.Generic.List[object]
    # A deadline-named local, e.g. $countedBy / $metricDeadline / $enabledBy / $deadline / $end.
    $deadlineVar = '[a-zA-Z]*(?:[Dd]eadline|[Bb]y|end|End)\b'
    for ($i = 0; $i -lt $Lines.Count; $i++) {
        $line = $Lines[$i]

        # (a) A clock comparison inside a while condition is the tell.
        if ($line -match 'while\s*\([^)]*(TickCount64|DateTime\.(Utc)?Now|Stopwatch\.GetTimestamp)[^)]*<' -or
            $line -match 'while\s*\([^)]*Environment\.TickCount64\s*<' -or
            $line -match 'while\s*\([^)]*(TickCount64|DateTime\.(Utc)?Now)\s*<' ) {
            $findings.Add([pscustomobject]@{
                    Line = $i + 1
                    Kind = 'clock-bounded poll loop'
                    Text = $line.Trim()
                })
            continue
        }

        # (b) A deadline variable computed from the clock, which (a) then consumes.
        if ($line -imatch "\b$deadlineVar\s*=\s*(Environment\.TickCount64|DateTime\.(Utc)?Now)") {
            $findings.Add([pscustomobject]@{
                    Line = $i + 1
                    Kind = 'wall-clock deadline budget'
                    Text = $line.Trim()
                })
        }
    }
    return $findings
}

function Invoke-SelfTest {
    $risky = @(
        '            var countedBy = Environment.TickCount64 + 2_000;'
        '            while (requests == 0 && Environment.TickCount64 < countedBy)'
        '                await Task.Delay(1);'
    )
    if (@(Find-PollingLoop -Lines $risky).Count -lt 2) {
        throw 'self-test: the flake shape from LiteRequest_IsCountedOnce was not detected'
    }

    $deadline = @(
        '            var metricDeadline = DateTime.UtcNow.AddSeconds(2);'
        '            while (requests < 1 && DateTime.UtcNow < metricDeadline)'
        '                await Task.Delay(15);'
    )
    if (@(Find-PollingLoop -Lines $deadline).Count -lt 2) {
        throw 'self-test: a DateTime.UtcNow deadline loop was not detected'
    }

    $clean = @(
        '            await Wait.UntilAsync('
        '                () => requests >= 1 && duration >= 1,'
        '                "the reply is recorded once, with its duration sample");'
        '            Assert.AreEqual(1, requests);'
    )
    if (@(Find-PollingLoop -Lines $clean).Count -ne 0) {
        throw 'self-test: a Wait.UntilAsync-based wait was reported as a poll loop'
    }

    # A while loop over a clock is still a poll loop even without a named deadline.
    $inline = @('            while (DateTime.UtcNow < end) { await Task.Delay(1); }')
    if (@(Find-PollingLoop -Lines $inline).Count -lt 1) {
        throw 'self-test: an inline clock while-loop was not detected'
    }

    Write-Host 'Find-PollingLoops self-test ok'
    return 0
}

if ($SelfTest) {
    exit (Invoke-SelfTest)
}

$skip = @('\obj\', '\bin\', '\node_modules\') + $Exclude
$files = Get-ChildItem -Path $Root -Recurse -Filter '*.cs' -File -ErrorAction SilentlyContinue |
    Where-Object {
        $p = $_.FullName
        foreach ($s in $skip) { if ($p -like "*$s*") { return $false } }
        return $true
    }

$total = 0
$affected = New-Object System.Collections.Generic.List[string]
foreach ($file in $files) {
    $findings = @(Find-PollingLoop -Lines (Get-Content -LiteralPath $file.FullName))
    if ($findings.Count -eq 0) { continue }
    $rel = $file.FullName.Substring((Get-Location).Path.Length + 1)
    $affected.Add($rel)
    foreach ($f in $findings) {
        $total++
        $msg = "$rel($($f.Line)): $($f.Kind): $($f.Text)"
        if ($FailOnFindings) { Write-Host "::error::$msg" } else { Write-Host "::warning::$msg" }
    }
}

Write-Host ''
Write-Host ("Polling loops: {0} finding(s) across {1} file(s)." -f $total, $affected.Count)
Write-Host 'Prefer Titanium.TestKit.Shared.Wait.UntilAsync: wait on every signal the asserts need,'
Write-Host 'and fail with the observed state instead of a bare Expected/Actual pair.'

if ($FailOnFindings -and $total -gt 0) { exit 1 }
exit 0

