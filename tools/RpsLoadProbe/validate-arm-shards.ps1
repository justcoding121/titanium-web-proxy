# Local asserts: comparison-group shards are exclusive, complete, and keep gate pairs atomic.
# Also asserts the --tier partition: core ∪ exotic == all with no overlap across every mode,
# exotic i/n batching covers every exotic row exactly once, and the cross-OS compare-editions
# lists match the shipped-CLI rows the Windows and macOS legs run.
param(
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$probeDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $probeDir
try {
    dotnet build -c $Configuration --nologo -v q | Out-Host
    $dll = Join-Path $probeDir "bin\$Configuration\net10.0\RpsLoadProbe.dll"
    if (-not (Test-Path $dll)) { throw "Build output missing: $dll" }

    function Get-Arms([string] $Mode, [string] $Shard = 'all', [string] $Tier = '', [string] $ForOs = '') {
        $args = @('run', '--no-build', '-c', $Configuration, '--', '--ramp', '--mode', $Mode, '--print-arms')
        if ($Shard -ne 'all') {
            $args += @('--arm-shard', $Shard)
        }
        if ($Tier -and $Tier -ne 'all') {
            $args += @('--tier', $Tier)
        }
        if ($ForOs) {
            $args += @('--for-os', $ForOs)
        }
        & dotnet @args 2>$null | Where-Object { $_ -and $_ -notmatch '^\[' }
    }

    function Get-Groups([string] $Mode, [string] $Tier = '', [string] $ForOs = '') {
        $args = @('run', '--no-build', '-c', $Configuration, '--', '--ramp', '--mode', $Mode, '--print-groups')
        if ($Tier -and $Tier -ne 'all') {
            $args += @('--tier', $Tier)
        }
        if ($ForOs) {
            $args += @('--for-os', $ForOs)
        }
        & dotnet @args 2>$null |
            Where-Object { $_ -and $_ -notmatch '^\[' } |
            ForEach-Object {
                $p = $_ -split "`t"
                [pscustomobject]@{ Key = $p[0]; Arms = [int]$p[1] }
            }
    }

    Write-Host 'Validating compare-product 3-way comparison-group shards...' -ForegroundColor Cyan
    $all = @(Get-Arms 'compare-product')
    if ($all.Count -lt 10) { throw "Expected many product arms; got $($all.Count)" }

    $s1 = @(Get-Arms 'compare-product' '1/3')
    $s2 = @(Get-Arms 'compare-product' '2/3')
    $s3 = @(Get-Arms 'compare-product' '3/3')
    $union = @($s1 + $s2 + $s3 | Select-Object -Unique)
    if ($union.Count -ne $all.Count) {
        throw "Union size $($union.Count) != all $($all.Count)"
    }
    $missing = $all | Where-Object { $union -notcontains $_ }
    if ($missing) { throw "Missing from union: $($missing -join ', ')" }

    $inter12 = $s1 | Where-Object { $s2 -contains $_ }
    $inter13 = $s1 | Where-Object { $s3 -contains $_ }
    $inter23 = $s2 | Where-Object { $s3 -contains $_ }
    if ($inter12 -or $inter13 -or $inter23) {
        throw "Shard intersection not empty"
    }

    # Gate pairs (Lite/Full/Reverse) and TWP+YARP must share a shard when both present.
    $pairs = @(
        @('twp-reverse-http1', 'twp-mitm-http1', 'twp-mitm-full-http1'),
        @('twp-reverse-http2', 'twp-mitm-http2', 'twp-mitm-full-http2', 'yarp-reverse-http2-to-https'),
        @('twp-reverse-http2-cleartext', 'yarp-reverse-http2', 'nginx-reverse-http2'),
        @('twp-mitm-https-connect', 'twp-mitm-full-https-connect')
    )
    $shards = @(@{ Name = '1/3'; Arms = $s1 }, @{ Name = '2/3'; Arms = $s2 }, @{ Name = '3/3'; Arms = $s3 })
    foreach ($pair in $pairs) {
        $present = @($pair | Where-Object { $all -contains $_ })
        if ($present.Count -lt 2) { continue }
        $homes = @()
        foreach ($arm in $present) {
            $shardHome = ($shards | Where-Object { $_.Arms -contains $arm } | Select-Object -First 1).Name
            if (-not $shardHome) { throw "Arm $arm missing from shards" }
            $homes += $shardHome
        }
        $distinct = $homes | Select-Object -Unique
        if ($distinct.Count -ne 1) {
            throw "Pair split across shards: $($present -join ', ') -> $($homes -join ', ')"
        }
    }

    Write-Host "OK: product $($all.Count) arms -> $($s1.Count)/$($s2.Count)/$($s3.Count) by comparison group" -ForegroundColor Green

    Write-Host 'Validating compare-product-smoke 2-way shards...' -ForegroundColor Cyan
    $smokeAll = @(Get-Arms 'compare-product-smoke')
    $sm1 = @(Get-Arms 'compare-product-smoke' '1/2')
    $sm2 = @(Get-Arms 'compare-product-smoke' '2/2')
    if ((@($sm1 + $sm2 | Select-Object -Unique).Count) -ne $smokeAll.Count) {
        throw 'Smoke shard union incomplete'
    }
    Write-Host "OK: smoke $($smokeAll.Count) arms -> $($sm1.Count)/$($sm2.Count)" -ForegroundColor Green

    Write-Host 'Validating compare-grpc groups (H2 TLS + h2c)...' -ForegroundColor Cyan
    $grpc = @(Get-Arms 'compare-grpc')
    if ($grpc.Count -lt 4) { throw "Expected grpc arms (http2+h2c); got $($grpc.Count)" }
    $g1 = @(Get-Arms 'compare-grpc' '1/2')
    $g2 = @(Get-Arms 'compare-grpc' '2/2')
    if (($g1.Count + $g2.Count) -ne $grpc.Count) {
        throw "gRPC shard union incomplete (shard1=$($g1.Count) shard2=$($g2.Count) all=$($grpc.Count))"
    }
    if ($g1.Count -eq 0 -or $g2.Count -eq 0) {
        throw "gRPC should split into two groups (shard1=$($g1.Count) shard2=$($g2.Count))"
    }
    Write-Host "OK: grpc $($grpc.Count) arms -> $($g1.Count)/$($g2.Count)" -ForegroundColor Green

    Write-Host 'Validating compare-ws-h1tls / compare-ws-h2 single groups...' -ForegroundColor Cyan
    foreach ($mode in @('compare-ws-h1tls', 'compare-ws-h2')) {
        $ws = @(Get-Arms $mode)
        if ($ws.Count -lt 2) { throw "Expected $mode arms; got $($ws.Count)" }
        $w1 = @(Get-Arms $mode '1/2')
        $w2 = @(Get-Arms $mode '2/2')
        if ($w1.Count -ne $ws.Count -or $w2.Count -ne 0) {
            throw "$mode should be one group (shard1=$($w1.Count) shard2=$($w2.Count) all=$($ws.Count))"
        }
        Write-Host "OK: $mode $($ws.Count) arms stay on one shard" -ForegroundColor Green
    }

    # The managed-vs-platform no-regression gate runs one row per stack and pairs the two CSVs, so
    # the mode must resolve exactly the three wires validate-managed-vs-platform.ps1 scores.
    Write-Host 'Validating compare-managed-vs-platform rows...' -ForegroundColor Cyan
    $mvpExpected = @('twp-reverse-http1-tls', 'twp-reverse-http2', 'twp-reverse-http3-cleartext')
    $mvpArms = @(Get-Arms 'compare-managed-vs-platform')
    $mvpMissing = @($mvpExpected | Where-Object { $mvpArms -notcontains $_ })
    if ($mvpMissing) { throw "compare-managed-vs-platform is missing arm(s): $($mvpMissing -join ', ')" }
    $mvpExtra = @($mvpArms | Where-Object { $mvpExpected -notcontains $_ })
    if ($mvpExtra) { throw "compare-managed-vs-platform runs unexpected arm(s): $($mvpExtra -join ', ')" }
    $mvpGroups = @(Get-Groups 'compare-managed-vs-platform')
    if ($mvpGroups.Count -ne $mvpExpected.Count) {
        throw "compare-managed-vs-platform must be one row per wire ($($mvpExpected.Count)); got $($mvpGroups.Count)"
    }
    Write-Host "OK: compare-managed-vs-platform $($mvpArms.Count) arms -> $($mvpGroups.Count) rows" -ForegroundColor Green

    # CLI-versus-library parity: each standalone reverse wire carries the library arm and its
    # `titanium run` twin in one comparison group, so a ratio is read on one host.
    Write-Host 'Validating compare-cli library/shipped-CLI pairs...' -ForegroundColor Cyan
    $cliPairs = @(
        @{ Key = 'h1c-h1c'; Library = 'twp-reverse-http1'; Cli = 'twp-cli-reverse-http1' },
        @{ Key = 'h1tls-h1c'; Library = 'twp-reverse-http1-tls'; Cli = 'twp-cli-reverse-http1-tls' },
        @{ Key = 'h2tls-h2tls'; Library = 'twp-reverse-http2'; Cli = 'twp-cli-reverse-http2' },
        @{ Key = 'h3-h1c'; Library = 'twp-reverse-http3-cleartext'; Cli = 'twp-cli-reverse-http3-cleartext' }
    )
    $cliArms = @(Get-Arms 'compare-cli')
    foreach ($pair in $cliPairs) {
        $rowArms = @(Get-Arms 'compare-cli' $pair.Key)
        if ($rowArms -notcontains $pair.Library) { throw "compare-cli $($pair.Key) is missing library arm $($pair.Library)" }
        if ($rowArms -notcontains $pair.Cli) { throw "compare-cli $($pair.Key) is missing shipped-CLI arm $($pair.Cli)" }
        # One row holds exactly the library arm and its twin, so a shard can never split the pair.
        if ($rowArms.Count -ne 2) {
            throw "compare-cli $($pair.Key) must hold the library arm and its CLI twin only; got $($rowArms -join ', ')"
        }
    }
    if ($cliArms.Count -ne ($cliPairs.Count * 2)) {
        throw "compare-cli must resolve $($cliPairs.Count * 2) arms; got $($cliArms.Count)"
    }
    Write-Host "OK: compare-cli $($cliArms.Count) arms -> $($cliPairs.Count) library/CLI rows" -ForegroundColor Green

    function Assert-ShardUnion([string] $Mode, [int] $N, [string] $Label) {
        Write-Host "Validating $Mode $N-way shards ($Label)..." -ForegroundColor Cyan
        $all = @(Get-Arms $Mode)
        if ($all.Count -lt 2) { throw "Expected $Mode arms; got $($all.Count)" }
        $parts = @()
        for ($i = 1; $i -le $N; $i++) {
            $parts += ,@(Get-Arms $Mode "$i/$N")
        }
        $union = @($parts | ForEach-Object { $_ } | Select-Object -Unique)
        if ($union.Count -ne $all.Count) {
            throw "$Mode ${N}-way union size $($union.Count) != all $($all.Count)"
        }
        for ($a = 0; $a -lt $N; $a++) {
            for ($b = $a + 1; $b -lt $N; $b++) {
                $inter = $parts[$a] | Where-Object { $parts[$b] -contains $_ }
                if ($inter) {
                    throw ("{0} shard {1}/{2} intersects {3}/{2}: {4}" -f $Mode, ($a + 1), $N, ($b + 1), ($inter -join ', '))
                }
            }
        }
        $counts = ($parts | ForEach-Object { $_.Count }) -join '/'
        Write-Host "OK: $Mode $($all.Count) arms -> $counts ($Label)" -ForegroundColor Green
    }

    # Mac Apple Silicon wiki refresh uses finer shards (PERF-GATES.md).
    Assert-ShardUnion 'compare-product' 9 'Mac product'
    Assert-ShardUnion 'compare-bodies' 4 'Mac bodies'
    Assert-ShardUnion 'compare-bulk' 4 'Mac bulk'
    Assert-ShardUnion 'compare-sse' 3 'Mac sse'
    Assert-ShardUnion 'compare-headers' 4 'Mac headers'
    Assert-ShardUnion 'compare-arch' 6 'Mac arch'
    Assert-ShardUnion 'compare-grpc' 4 'Mac grpc'
    Assert-ShardUnion 'compare-post' 2 'Mac post'
    Assert-ShardUnion 'compare-lossy' 2 'Mac lossy'
    Assert-ShardUnion 'compare-tls-cost' 2 'Mac tls-cost'

    # Row-level suite (rps-suite.yml): one job per comparison-group key.
    function Assert-GroupKeys([string] $Mode, [string] $ForOs = '') {
        Write-Host "Validating $Mode row-level group keys$(if ($ForOs) { " (for-os $ForOs)" })..." -ForegroundColor Cyan
        $all = @(Get-Arms $Mode 'all' '' $ForOs)
        $groups = @(Get-Groups $Mode '' $ForOs)
        if ($groups.Count -lt 1) { throw "$Mode printed no groups" }
        if (@($groups.Key | Select-Object -Unique).Count -ne $groups.Count) { throw "$Mode duplicate group keys" }
        $seen = @()
        $armHome = @{}
        foreach ($g in $groups) {
            $armsForKey = @(Get-Arms $Mode $g.Key '' $ForOs)
            if ($armsForKey.Count -ne $g.Arms) {
                throw "$Mode group $($g.Key): --print-groups says $($g.Arms) arms, --arm-shard says $($armsForKey.Count)"
            }
            $dup = $armsForKey | Where-Object { $seen -contains $_ }
            if ($dup) { throw "$Mode group $($g.Key) overlaps earlier group: $($dup -join ', ')" }
            foreach ($arm in $armsForKey) { $armHome[$arm] = $g.Key }
            $seen += $armsForKey
        }
        if (@($seen | Select-Object -Unique).Count -ne $all.Count) {
            throw "$Mode groups cover $(@($seen | Select-Object -Unique).Count) arms; --print-arms lists $($all.Count)"
        }
        # Gate pairs must stay in one group.
        foreach ($pair in @(
                @('twp-reverse-http1', 'twp-mitm-http1', 'twp-mitm-full-http1'),
                @('twp-mitm-https-connect', 'twp-mitm-full-https-connect'))) {
            $present = @($pair | Where-Object { $all -contains $_ })
            if ($present.Count -lt 2) { continue }
            $homes = @($present | ForEach-Object { $armHome[$_] } | Select-Object -Unique)
            if ($homes.Count -ne 1) { throw "$Mode gate pair split across groups: $($present -join ', ') -> $($homes -join ', ')" }
        }
        if ($groups.Count -gt 256) { throw "$Mode has $($groups.Count) groups (> 256 matrix cap)" }
        Write-Host "OK: $Mode $($all.Count) arms -> $($groups.Count) groups" -ForegroundColor Green
    }

    # Edition rows deliberately share their baseline arm (every row lists the CLI/library arm it
    # is divided by), so the exclusive-coverage asserts above do not apply. Assert instead that
    # every row resolves to the arm count --print-groups reports, that every row carries the
    # baseline it divides by, and that no row lists an arm the mode does not run. Arms in no row
    # at all are reported: a few CLI arms exist only as feature baselines.
    function Assert-EditionGroupKeys([string] $ForOs = '') {
        Write-Host "Validating compare-editions row-level group keys$(if ($ForOs) { " (for-os $ForOs)" })..." -ForegroundColor Cyan
        $all = @(Get-Arms 'compare-editions' 'all' '' $ForOs)
        $groups = @(Get-Groups 'compare-editions' '' $ForOs)
        if ($groups.Count -lt 1) { throw 'compare-editions printed no groups' }
        if (@($groups.Key | Select-Object -Unique).Count -ne $groups.Count) { throw 'compare-editions duplicate group keys' }
        if ($groups.Count -gt 256) { throw "compare-editions has $($groups.Count) groups (> 256 matrix cap)" }

        $seen = @()
        foreach ($g in $groups) {
            $armsForKey = @(Get-Arms 'compare-editions' $g.Key '' $ForOs)
            if ($armsForKey.Count -ne $g.Arms) {
                throw ("compare-editions group {0}: --print-groups says {1} arms, --arm-shard says {2}" -f `
                    $g.Key, $g.Arms, $armsForKey.Count)
            }
            if ($armsForKey.Count -lt 2) {
                throw "compare-editions group $($g.Key) has no baseline arm to divide by"
            }
            foreach ($arm in $armsForKey) {
                if ($all -notcontains $arm -and -not $ForOs) {
                    throw "compare-editions group $($g.Key) names arm '$arm' that --print-arms does not list"
                }
            }
            $seen += $armsForKey
        }
        $unique = @($seen | Select-Object -Unique)
        $ungrouped = @($all | Where-Object { $unique -notcontains $_ })
        if ($ungrouped) {
            Write-Host ("  note: {0} edition arm(s) belong to no wiki row: {1}" -f `
                $ungrouped.Count, ($ungrouped -join ', ')) -ForegroundColor DarkYellow
        }
        Write-Host "OK: compare-editions $($all.Count) arms -> $($groups.Count) groups (shared baselines, $($ungrouped.Count) ungrouped)" -ForegroundColor Green
    }

    $suiteModes = @('compare-product', 'compare-bodies', 'compare-post', 'compare-lossy', 'compare-tls-cost',
        'compare-arch', 'compare-saturation', 'compare-grpc', 'compare-ws-h1tls', 'compare-ws-h2',
        'compare-bulk', 'compare-sse', 'compare-headers', 'compare-tunnels', 'compare-scale')
    foreach ($mode in $suiteModes) {
        Assert-GroupKeys $mode
    }
    Assert-EditionGroupKeys

    Write-Host 'Validating --tier core|exotic|all partitions (core ∪ exotic == all, disjoint)...' -ForegroundColor Cyan
    $tierTable = @{}
    foreach ($mode in $suiteModes) {
        $allKeys = @(Get-Groups $mode | Select-Object -ExpandProperty Key)
        $coreKeys = @(Get-Groups $mode 'core' | Select-Object -ExpandProperty Key)
        $exoticKeys = @(Get-Groups $mode 'exotic' | Select-Object -ExpandProperty Key)
        if ($allKeys.Count -lt 1) { throw "$mode printed no groups" }

        $both = @($coreKeys | Where-Object { $exoticKeys -contains $_ })
        if ($both) { throw "$mode core/exotic overlap: $($both -join ', ')" }
        $union = @(($coreKeys + $exoticKeys) | Select-Object -Unique)
        if ($union.Count -ne $allKeys.Count) {
            throw "$mode core+exotic covers $($union.Count) of $($allKeys.Count) group(s)"
        }
        $notInUnion = @($allKeys | Where-Object { $union -notcontains $_ })
        if ($notInUnion) { throw "$mode group(s) in neither tier nor all: $($notInUnion -join ', ')" }
        $notInAll = @($union | Where-Object { $allKeys -notcontains $_ })
        if ($notInAll) { throw "$mode tier emitted unknown group(s): $($notInAll -join ', ')" }

        # Arm-level: --print-arms must agree with --print-groups for each tier.
        $coreArms = @(Get-Arms $mode 'all' 'core')
        $exoticArms = @(Get-Arms $mode 'all' 'exotic')
        $allArms = @(Get-Arms $mode)
        $armOverlap = @($coreArms | Where-Object { $exoticArms -contains $_ })
        if ($armOverlap) { throw "$mode core/exotic arm overlap: $($armOverlap -join ', ')" }
        if ((@($coreArms + $exoticArms | Select-Object -Unique)).Count -ne $allArms.Count) {
            throw "$mode tier arms do not cover every arm"
        }
        if ($exoticArms.Count -eq 0 -and $exoticKeys.Count -gt 0) {
            throw "$mode lists $($exoticKeys.Count) exotic group(s) but resolves zero exotic arms"
        }

        # Exotic rows are batched by the suite; i/n sharding must cover them exactly once.
        if ($exoticArms.Count -gt 0) {
            $n = [Math]::Min(6, $exoticKeys.Count)
            $parts = @()
            for ($i = 1; $i -le $n; $i++) {
                $parts += ,@(Get-Arms $mode "$i/$n" 'exotic')
            }
            $batched = @($parts | ForEach-Object { $_ } | Select-Object -Unique)
            if ($batched.Count -ne $exoticArms.Count) {
                throw ("{0} exotic {1}-way batch covers {2} of {3} arm(s)" -f $mode, $n, $batched.Count, $exoticArms.Count)
            }
            for ($a = 0; $a -lt $n; $a++) {
                for ($b = $a + 1; $b -lt $n; $b++) {
                    $inter = $parts[$a] | Where-Object { $parts[$b] -contains $_ }
                    if ($inter) { throw ("{0} exotic batch {1}/{2} intersects {3}/{2}" -f $mode, ($a + 1), $n, ($b + 1)) }
                }
            }
            $empty = @(1..$n | Where-Object { $parts[$_ - 1].Count -eq 0 })
            if ($empty) { throw "$mode exotic batch(es) empty: $($empty -join ', ')" }
        }

        $tierTable[$mode] = [pscustomobject]@{
            AllKeys = $allKeys.Count; CoreKeys = $coreKeys.Count; ExoticKeys = $exoticKeys.Count
            AllArms = $allArms.Count; CoreArms = $coreArms.Count; ExoticArms = $exoticArms.Count
        }
        Write-Host ("OK: {0} groups all={1} core={2} exotic={3}; arms all={4} core={5} exotic={6}" -f `
            $mode, $allKeys.Count, $coreKeys.Count, $exoticKeys.Count, $allArms.Count, $coreArms.Count, $exoticArms.Count) -ForegroundColor Green
    }

    # Edition rows share their baseline arms, so the tier partition is asserted per row, and a
    # shared baseline legitimately appears in both tiers.
    foreach ($tierName in @('core', 'exotic')) {
        $groupTier = @(Get-Groups 'compare-editions' $tierName)
        # 22 = the 19 original headline edition rows plus the Phase C3 mTLS, JWT+rate-limit, and
        # JSON access-log rows (edition-cli-mtls, edition-cli-jwt-ratelimit, edition-cli-accesslog-json).
        if ($tierName -eq 'core' -and $groupTier.Count -ne 22) {
            throw "compare-editions core must list the 22 headline edition rows; got $($groupTier.Count)"
        }
        foreach ($g in $groupTier) {
            $armsForKey = @(Get-Arms 'compare-editions' $g.Key '' '')
            if ($armsForKey.Count -ne $g.Arms) {
                throw ("compare-editions {0} group {1}: --print-groups says {2} arms, --arm-shard says {3}" -f `
                    $tierName, $g.Key, $g.Arms, $armsForKey.Count)
            }
        }
        Write-Host "OK: compare-editions tier $tierName -> $($groupTier.Count) group(s)" -ForegroundColor Green
    }
    $editionAll = @(Get-Groups 'compare-editions' | Select-Object -ExpandProperty Key)
    $editionCore = @(Get-Groups 'compare-editions' 'core' | Select-Object -ExpandProperty Key)
    $editionExotic = @(Get-Groups 'compare-editions' 'exotic' | Select-Object -ExpandProperty Key)
    if ((@($editionCore | Where-Object { $editionExotic -contains $_ })).Count -ne 0) {
        throw 'compare-editions core/exotic rows overlap'
    }
    if ((@($editionCore + $editionExotic | Select-Object -Unique)).Count -ne $editionAll.Count) {
        throw "compare-editions core+exotic covers $(@($editionCore + $editionExotic | Select-Object -Unique).Count) of $($editionAll.Count) row(s)"
    }
    $editionCoreArms = @(Get-Arms 'compare-editions' 'all' 'core')
    $editionExoticArms = @(Get-Arms 'compare-editions' 'all' 'exotic')
    $editionAllArms = @(Get-Arms 'compare-editions')
    if ((@($editionCoreArms + $editionExoticArms | Select-Object -Unique)).Count -ne $editionAllArms.Count) {
        throw 'compare-editions tier arms do not cover every arm'
    }
    if ($editionExoticArms.Count -eq 0) { throw 'compare-editions exotic tier resolves no arms' }
    $tierTable['compare-editions'] = [pscustomobject]@{
        AllKeys = $editionAll.Count; CoreKeys = $editionCore.Count; ExoticKeys = $editionExotic.Count
        AllArms = $editionAllArms.Count; CoreArms = $editionCoreArms.Count; ExoticArms = $editionExoticArms.Count
    }
    Write-Host ("OK: compare-editions groups all={0} core={1} exotic={2}; arms all={3} core={4} exotic={5}" -f `
        $editionAll.Count, $editionCore.Count, $editionExotic.Count, $editionAllArms.Count, $editionCoreArms.Count, $editionExoticArms.Count) -ForegroundColor Green

    Write-Host 'Validating cross-OS compare-editions lists...' -ForegroundColor Cyan
    $crossOs = @('edition-cli-h1', 'edition-cli-tls', 'edition-route')
    foreach ($tierName in @('core', 'all')) {
        foreach ($os in @('windows', 'macos')) {
            $keys = @(Get-Groups 'compare-editions' $tierName $os | Select-Object -ExpandProperty Key)
            $unexpected = @($keys | Where-Object { $crossOs -notcontains $_ })
            if ($unexpected) {
                throw "compare-editions --for-os $os --tier $tierName emitted non-CLI row(s): $($unexpected -join ', ')"
            }
            if ($keys.Count -eq 0) {
                throw "compare-editions --for-os $os --tier $tierName emitted no rows; the cross-OS CLI rows must be in core"
            }
            if ($os -eq 'windows' -and $keys.Count -ne $crossOs.Count) {
                throw "compare-editions --for-os windows --tier $tierName must emit $($crossOs.Count) CLI rows; got $($keys.Count)"
            }
            # macOS skips the TCP TLS 1.3 row (edition-cli-tls) unless managed client TLS is selected.
            $expectedMac = @($crossOs | Where-Object { $_ -ne 'edition-cli-tls' })
            if ($os -eq 'macos' -and @($keys | Sort-Object) -join ',' -ne (@($expectedMac | Sort-Object) -join ',')) {
                throw "compare-editions --for-os macos --tier $tierName expected $($expectedMac -join ', '); got $($keys -join ', ')"
            }
            Write-Host "OK: editions --for-os $os --tier $tierName -> $($keys -join ', ')" -ForegroundColor Green
        }
        $linux = @(Get-Groups 'compare-editions' $tierName | Select-Object -ExpandProperty Key)
        if ($linux.Count -le $crossOs.Count) {
            throw "compare-editions --tier $tierName on Linux must keep every edition row; got $($linux.Count)"
        }
    }

    # The managed client TLS stack does not use the blocked macOS platform backend, so it keeps
    # the TLS row. Same rule the workflow uses when it dispatches the macOS matrix.
    $macManaged = @(& dotnet run --no-build -c $Configuration -- --ramp --mode compare-editions `
            --print-groups --for-os macos --tier core --client-tls managed 2>$null |
        Where-Object { $_ -and $_ -notmatch '^\[' } | ForEach-Object { ($_ -split "`t")[0] })
    if ($macManaged.Count -ne $crossOs.Count) {
        throw "compare-editions --for-os macos --client-tls managed must emit $($crossOs.Count) rows; got $($macManaged.Count)"
    }
    Write-Host "OK: editions --for-os macos --client-tls managed -> $($macManaged -join ', ')" -ForegroundColor Green

    # Every suite mode with a TCP TLS row: --client-tls managed must keep it on macOS, because the
    # managed client stack never touches the blocked Network.framework backend. This is the contract
    # rps-suite.yml relies on when a dispatch passes client_tls=managed and the macOS leg must run
    # the h1tls-*/h2tls-* rows instead of resolving to zero arms.
    Write-Host 'Validating --client-tls managed keeps macOS TCP TLS rows...' -ForegroundColor Cyan
    foreach ($mode in @('compare-product', 'compare-bodies', 'compare-post', 'compare-arch',
            'compare-bulk', 'compare-sse', 'compare-headers', 'compare-lossy', 'compare-tls-cost')) {
        $defaultKeys = @(Get-Groups $mode 'core' 'macos' | Select-Object -ExpandProperty Key)
        $managedKeys = @(& dotnet run --no-build -c $Configuration -- --ramp --mode $mode `
                --print-groups --tier core --for-os macos --client-tls managed 2>$null |
            Where-Object { $_ -and $_ -notmatch '^\[' } | ForEach-Object { ($_ -split "`t")[0] })
        $defaultTls = @($defaultKeys | Where-Object { $_ -match '^(h1tls|h2tls)' })
        $managedTls = @($managedKeys | Where-Object { $_ -match '^(h1tls|h2tls)' })
        if ($defaultTls.Count -ne 0) {
            throw "$mode --for-os macos without --client-tls managed still lists TCP TLS row(s): $($defaultTls -join ', ')"
        }
        if ($managedTls.Count -eq 0) {
            throw "$mode --for-os macos --client-tls managed dropped every TCP TLS row; the macOS leg would resolve to zero arms"
        }
        if ($managedKeys.Count -le $defaultKeys.Count) {
            throw ("{0} --client-tls managed kept {1} row(s), no more than the {2} default row(s)" -f `
                $mode, $managedKeys.Count, $defaultKeys.Count)
        }
        Write-Host ("OK: {0} macos rows default={1} managed={2} (tls {3})" -f `
            $mode, $defaultKeys.Count, $managedKeys.Count, $managedTls.Count) -ForegroundColor Green
    }

    # The exotic tail is Linux-only for editions (no cross-OS row), so the suite must not dispatch
    # a Windows or macOS leg for it. An empty key list is what gates those jobs off.
    foreach ($os in @('windows', 'macos')) {
        $exoticCrossOs = @(Get-Groups 'compare-editions' 'exotic' $os)
        if ($exoticCrossOs.Count -ne 0) {
            throw "compare-editions --for-os $os --tier exotic must emit no rows; got $($exoticCrossOs.Key -join ', ')"
        }
    }
    Write-Host 'OK: editions exotic tier emits no Windows/macOS rows (Linux-only tail)' -ForegroundColor Green

    # Edition i/n batching must keep each row atomic: a feature arm can never land on a shard
    # without the baseline it is divided by, and the shards must cover every edition arm once.
    foreach ($tierName in @('all', 'core', 'exotic')) {
        $tierGroups = @(Get-Groups 'compare-editions' $tierName)
        if ($tierGroups.Count -le 1) { continue }
        $n = [Math]::Min(6, $tierGroups.Count)
        $tierArms = @(Get-Arms 'compare-editions' 'all' $tierName)
        $parts = @()
        for ($i = 1; $i -le $n; $i++) {
            $parts += ,@(Get-Arms 'compare-editions' "$i/$n" $tierName)
        }
        $empty = @(1..$n | Where-Object { $parts[$_ - 1].Count -eq 0 })
        if ($empty) { throw "compare-editions $tierName batch(es) empty: $($empty -join ', ')" }
        $union = @($parts | ForEach-Object { $_ } | Select-Object -Unique)
        if ($union.Count -ne $tierArms.Count) {
            throw ("compare-editions {0} shards cover {1} of {2} arm(s)" -f $tierName, $union.Count, $tierArms.Count)
        }
        # Each row must be fully contained in at least one shard, so a feature arm always travels
        # with the baseline it is divided by. A shared baseline arm legitimately appears in several
        # shards (one per row that divides by it); the assert is row containment, not exclusivity.
        foreach ($g in $tierGroups) {
            $rowArms = @(Get-Arms 'compare-editions' $g.Key $tierName)
            $complete = @(1..$n | Where-Object {
                    $shardArms = $parts[$_ - 1]
                    @($rowArms | Where-Object { $shardArms -notcontains $_ }).Count -eq 0
                })
            if ($complete.Count -lt 1) {
                throw "compare-editions $tierName row $($g.Key) is split across every shard (no single shard holds the row)"
            }
        }
        Write-Host "OK: compare-editions $tierName $($tierArms.Count) arms -> $($n) atomic row shard(s)" -ForegroundColor Green
    }

    Write-Host 'Validating tier summary table (per-mode core vs exotic counts)...' -ForegroundColor Cyan
    $tierTable.GetEnumerator() | Sort-Object Name | ForEach-Object {
        Write-Host ("  {0,-20} keys core={1,2} exotic={2,2} | arms core={3,2} exotic={4,2}" -f `
            $_.Key, $_.Value.CoreKeys, $_.Value.ExoticKeys, $_.Value.CoreArms, $_.Value.ExoticArms)
    }

    $bad = & dotnet run --no-build -c $Configuration -- --ramp --mode compare-product --print-arms --arm-shard no-such-group 2>$null |
        Where-Object { $_ -and $_ -notmatch '^\[' }
    if ($bad) { throw 'Unknown group key must resolve to zero arms' }

    $badTier = & dotnet run --no-build -c $Configuration -- --ramp --mode compare-product --print-groups --tier bogus 2>&1
    if ($LASTEXITCODE -eq 0) { throw 'Unknown --tier value must fail' }

    Write-Host 'All comparison-group, shard, and tier asserts passed.' -ForegroundColor Green
}
finally {
    Pop-Location
}
