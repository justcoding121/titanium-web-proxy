# Splice paste-compare-product-wiki.ps1 output into wiki/Performance.md product tables.
param(
    [string] $PasteFile = 'tools/RpsLoadProbe/results/wiki-paste-out.txt',
    [string] $WikiFile = 'wiki/Performance.md',
    [string] $HeadSha = 'df172718',
    [string] $PrimaryRunId = '33041445371'
)

$ErrorActionPreference = 'Stop'

$em = [char]0x2014
$mul = [char]0x00D7
$div = [char]0x00F7
$ge = [char]0x2265
$rarr = [char]0x2192
$endash = [char]0x2013

function Test-Utf8Mojibake([string]$text) {
    return $text -match ([string][char]0x00C2 + [char]0x00B7) -or
           $text -match ([string][char]0x00C3 + [char]0x2014) -or
           $text -match ([string][char]0x00C3 + [char]0x00B7) -or
           $text -match ([string][char]0x00F0 + [char]0x0178 + [char]0x00A5 + [char]0x2021)
}

$raw = [System.IO.File]::ReadAllText((Resolve-Path $PasteFile), [System.Text.Encoding]::UTF8)
if (Test-Utf8Mojibake $raw) {
    & "$PSScriptRoot/repair-wiki-mojibake.ps1" -WikiFile $PasteFile
    $raw = [System.IO.File]::ReadAllText((Resolve-Path $PasteFile), [System.Text.Encoding]::UTF8)
}

function Get-Section([string]$name) {
    $marker = "---$name---"
    $start = $raw.IndexOf($marker)
    if ($start -lt 0) { throw "Missing section $name" }
    $start += $marker.Length
    while ($start -lt $raw.Length -and ($raw[$start] -eq "`r" -or $raw[$start] -eq "`n")) { $start++ }
    $next = [regex]::Match($raw.Substring($start), '\r?\n---[A-Z_]+---')
    $end = if ($next.Success) { $start + $next.Index } else { $raw.Length }
    return $raw.Substring($start, $end - $start).TrimEnd()
}

$winRev = Get-Section 'WIN_REVERSE'
$winMitm = Get-Section 'WIN_MITM'
$linRev = Get-Section 'LIN_REVERSE'
$linMitm = Get-Section 'LIN_MITM'
$macRev = Get-Section 'MAC_REVERSE'
$macMitm = Get-Section 'MAC_MITM'

$wiki = [System.IO.File]::ReadAllText((Resolve-Path $WikiFile), [System.Text.Encoding]::UTF8)

$runUrl = "https://github.com/justcoding121/titanium-web-proxy/actions/runs/$PrimaryRunId"
$productLine = "- Product refresh: ``compare-product`` @ ``$HeadSha`` $em [$PrimaryRunId]($runUrl). Heavier/saturation/tls:"
$wiki = [regex]::Replace($wiki, '- Product refresh:.*', [System.Text.RegularExpressions.MatchEvaluator]{ $productLine }, 1)

$tinyGetNote = "Product 5${mul}5 is **~56-byte JSON keep-alive GET**; H2/H3 same-protocol cells are mostly header work with a tiny body (Titanium best case) $em see [Why this comparison is fair](#user-content-why-this-comparison-is-fair)."

$winRevHeader = "Median of **3 repeats** on ``windows-latest`` (4 vCPU / 16 GiB). Bare reverse 5${mul}5 @ ``$HeadSha`` $em ``compare-product`` [$PrimaryRunId]($runUrl). Warmup 2s / measure 8s; tier ``core`` runs concurrency 16 and 64 (median of 3); tier ``exotic`` rows (marked ◇) run one repeat at c=64. Prefer TWP${div}peer ratios over absolute RPS. **RPS cells** include median memory / CPU at the peak-RPS step as ``<br><sub>(MiB / CPU%)</sub>`` (Linux PSS; macOS and Windows Working Set). nginx terminate peers use ``keepalive 256`` + streaming buffers. **HAProxy / Envoy are Linux-only peers** (no official Windows port). Cool-paired laptop numbers are for pre-CI validation only and are not published. $tinyGetNote"

$linRevHeader = "Median of **3 repeats** on ``ubuntu-26.04`` (4 vCPU / 16 GiB). Bare reverse 5${mul}5 @ ``$HeadSha`` $em ``compare-product`` [$PrimaryRunId]($runUrl). Warmup 2s / measure 8s; tier ``core`` runs concurrency 16 and 64 (median of 3); tier ``exotic`` rows (marked ◇) run one repeat at c=64. **Linux nginx is the authoritative nginx baseline.** HAProxy (3.2 ``USE_QUIC``) and Envoy (GitHub release, HTTP/3 compiled in) run on the same loopback shape as nginx/YARP. nginx terminate peers use ``keepalive 256`` + streaming buffers. The RPS workflow installs nginx.org mainline (``http_v3_module``), a QUIC-enabled HAProxy, Envoy, and ``libmsquic``. Prefer ratios over absolute RPS. $tinyGetNote"

$macRevHeader = "Median of **3 repeats** on ``macos-15`` (Apple Silicon M1, 3-core / 7 GB). Bare reverse 5${mul}5 @ ``$HeadSha`` $em ``compare-product`` [$PrimaryRunId]($runUrl). Warmup 2s / measure 8s; tier ``core`` runs concurrency 16 and 64 (median of 3); tier ``exotic`` rows (marked ◇) run one repeat at c=64. Prefer TWP${div}peer ratios over absolute RPS. **RPS cells** include median memory / CPU at the peak-RPS step as ``<br><sub>(MiB / CPU%)</sub>`` (Linux PSS; macOS and Windows Working Set). The RPS workflow installs Homebrew nginx (``http_v3_module``), Homebrew HAProxy with ``USE_QUIC`` (3.2 source fallback), Envoy (Homebrew bottle or pinned darwin-arm64 1.36.7), Homebrew ``libmsquic`` (+ ``DYLD_*``), and YARP. Use the pinned ``macos-15`` label, not ``macos-latest``. $tinyGetNote"

$mitmNote = @(
    "Same Client${mul}Origin wires with interception on (``compare-product`` [$PrimaryRunId]($runUrl)). **Lite** = no-op handlers (unchanged-lite finish). **Full** = append-only header mutation (harness: one probe header each way; product: generic append-only relay via ``MitmCompressedRelayHelper``). nginx/HAProxy/Envoy/YARP cannot MITM. **Lite${div}Reverse** / **Full${div}Reverse** vs bare reverse (**same job / comparison-group shard**). A dash means the bare reverse arm on that row measured **0** sustain in this sweep, so the ratio has no denominator; the Lite and Full columns are still published as measured. Completion gate: Lite ${ge} **0.25${mul}** and Full ${ge} **0.25${mul}** reverse sustain @ c=64 (median of 3 GHA runs); reverse TWP ${div} closest peer ${ge} **0.40${mul}**."
    ""
    "**v1 append-only relay (2026-08-27):** Pre-fix H2${rarr}H2 Full${div}Reverse was **0.13${endash}0.16${mul}** ([32960766249](https://github.com/justcoding121/titanium-web-proxy/actions/runs/32960766249)). Post-fix @ ``df172718``: H2 plain${rarr}H2 plain Full **0.77${endash}0.79${mul}**, H3${rarr}H1 Full **0.91${endash}0.93${mul}**, all MITM arms ${ge} **0.70${mul}** on median of [33041445371](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33041445371), [33055267086](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33055267086), [33055272140](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33055272140)."
    ""
    "**v2 drop-only + non-unique append (2026-08-27):** ``MitmStaticRebuildHelper`` rebuilds static HPACK/QPACK after 1${endash}4 unique header drops; trailing non-unique appends stay on compressed relay. @ ``41f4adee``: all MITM arms ${ge} **0.70${mul}** on GHA median ([33087088466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466), [33087091622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622), [33105885748](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33105885748) Linux; [33087085235](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087085235), [33087088466](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087088466), [33087091622](https://github.com/justcoding121/titanium-web-proxy/actions/runs/33087091622) Windows). H2 plain${rarr}H2 plain Full **0.77${endash}0.79${mul}** (Win) / **0.78${mul}** (Lin)."
) -join "`n"

$winHdrNew = "## Windows $em reverse-proxy peer comparison"
$linHdrNew = "## Linux $em reverse-proxy peer comparison"
$macHdrNew = "## macOS $em reverse-proxy peer comparison"
# Use \r?$ so CRLF wiki files still match (.$ alone can eat CR; bare $ before \n fails when \r remains).
$productHdrPattern = '(?m)^## (Windows|Linux|macOS) .+ (?:Titanium vs nginx(?: vs HAProxy vs Envoy)? vs YARP|reverse-proxy peer comparison)\r?$'
# After Linux product tables: macOS, then Editions / Heavier depending on wiki shape.
$afterLinuxLookahead = '(?=\r?\n## (?:macOS|Editions|Heavier))'
$afterMacLookahead = '(?=\r?\n## (?:Editions|Heavier))'

# Normalize product section headings (old 3-peer or new 5-peer titles).
$wiki = [regex]::Replace($wiki, $productHdrPattern, {
    param($m)
    switch ($m.Groups[1].Value) {
        'Windows' { $winHdrNew }
        'Linux' { $linHdrNew }
        'macOS' { $macHdrNew }
    }
})

# Allow optional intro lines between section heading and ### Reverse (Windows has a Client/Origin blurb).
$wiki = [regex]::Replace($wiki,
    "(?ms)(^## Windows .+? (?:Titanium vs nginx(?: vs HAProxy vs Envoy)? vs YARP|reverse-proxy peer comparison)\r?\n(?:.*?\r?\n)*?### Reverse\r?\n\r?\n).*?(?=\r?\n## Linux)",
    [System.Text.RegularExpressions.MatchEvaluator]{
        param($m)
        $loadGen = "**Load generators:** Reverse inbound H3 arms use **``dotnet-httpclient``** (``http_version=3.0``, ``RequestVersionExact``). nginx/Windows is same-OS only (no QUIC). HAProxy/Envoy are Linux-only terminate peers."
        $m.Groups[1].Value + $winRevHeader + "`n`n" + $loadGen + "`n`n" + $winRev + "`n"
    },
    1)

# Published MITM is Linux only. A Windows reverse paste stops at ## Linux, which drops any MITM subsection.
if ($winMitm -and $winMitm -ne 'DROP' -and $winMitm -ne 'KEEP') {
    Write-Host 'WIN_MITM ignored: MITM tables are Linux only'
}

$wiki = [regex]::Replace($wiki,
    "(?ms)(^## Linux .+? (?:Titanium vs nginx(?: vs HAProxy vs Envoy)? vs YARP|reverse-proxy peer comparison)\r?\n(?:.*?\r?\n)*?### Reverse\r?\n\r?\n).*?(?=\r?\n### MITM)",
    [System.Text.RegularExpressions.MatchEvaluator]{
        param($m) $m.Groups[1].Value + $linRevHeader + "`n`n" + $linRev + "`n"
    },
    1)

$linuxHdrMatch = [regex]::Match($wiki, '(?m)^## Linux .+ (?:Titanium vs nginx(?: vs HAProxy vs Envoy)? vs YARP|reverse-proxy peer comparison)\r?$')
if (-not $linuxHdrMatch.Success) { throw "Missing wiki heading: Linux product section" }
$idx = $linuxHdrMatch.Index
$head = $wiki.Substring(0, $idx)
$tail = $wiki.Substring($idx)

if ($linMitm -ne 'KEEP') {
$tail = [regex]::Replace($tail,
    "(?s)(### MITM \(TWP only\)\r?\n\r?\n).*?$afterLinuxLookahead",
    [System.Text.RegularExpressions.MatchEvaluator]{
        param($m) $m.Groups[1].Value + $mitmNote + "`n`n" + $linMitm + "`n"
    },
    1)
}

$macBlock = @(
    $macHdrNew
    ''
    '### Reverse'
    ''
    $macRevHeader
    ''
    $macRev
    ''
) -join "`n"

$macHdrMatch = [regex]::Match($tail, '(?m)^## macOS .+ (?:Titanium vs nginx(?: vs HAProxy vs Envoy)? vs YARP|reverse-proxy peer comparison)\r?$')
if ($macHdrMatch.Success) {
    $tail = [regex]::Replace($tail,
        "(?ms)(^## macOS .+? (?:Titanium vs nginx(?: vs HAProxy vs Envoy)? vs YARP|reverse-proxy peer comparison)\r?\n(?:.*?\r?\n)*?### Reverse\r?\n\r?\n).*?$afterMacLookahead",
        [System.Text.RegularExpressions.MatchEvaluator]{
            param($m) $m.Groups[1].Value + $macRevHeader + "`n`n" + $macRev + "`n"
        },
        1)
    $macHdrMatch2 = [regex]::Match($tail, '(?m)^## macOS .+ (?:Titanium vs nginx(?: vs HAProxy vs Envoy)? vs YARP|reverse-proxy peer comparison)\r?$')
    if (-not $macHdrMatch2.Success) { throw "Missing wiki heading: macOS product section after reverse paste" }
    if ($macMitm -and $macMitm -ne 'DROP' -and $macMitm -ne 'KEEP') {
        Write-Host 'MAC_MITM ignored: MITM tables are Linux only'
    }
}
else {
    # Insert macOS after Linux product tables and before Editions / Heavier.
    $insertAt = [regex]::Match($tail, '\r?\n## (?:Editions|Heavier)')
    if (-not $insertAt.Success) { throw 'Could not find ## Editions / ## Heavier to insert macOS section' }
    $tail = $tail.Substring(0, $insertAt.Index) + "`n`n" + $macBlock + $tail.Substring($insertAt.Index)
}

$wiki = $head + $tail

$utf8 = New-Object System.Text.UTF8Encoding $false
[System.IO.File]::WriteAllText((Resolve-Path $WikiFile), $wiki, $utf8)
Write-Host "Updated $WikiFile"
