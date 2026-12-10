# Rewrite coverage source paths onto this checkout.
#
# dotnet-coverage records the absolute path of the machine that ran the tests. The coverage
# job merges Windows, Linux, and macOS shards, then SonarCloud reads that XML on Windows.
# A path such as /home/runner/work/<repo>/<repo>/src/Foo.cs is not in the Windows checkout,
# so Sonar drops every hit in that file. The diff-coverage gate matches the repo-relative
# suffix and still counts those lines. Rewriting each missing path to the same file in this
# checkout is what lets Sonar see the Linux and macOS hits.
param(
    [string]$CoverageXml = 'coverage/coverage.xml',
    [string]$RepoRoot = '',
    [switch]$SelfTest
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

function Get-RepoRelativePath([string]$path) {
    $normalized = $path.Replace('\', '/')
    foreach ($marker in @('/src/', '/tests/', '/benchmarks/', '/samples/', '/tools/')) {
        $index = $normalized.LastIndexOf($marker)
        if ($index -ge 0) {
            return $normalized.Substring($index + 1)
        }
    }

    return $null
}

function Convert-CoverageSourcePath([string]$path, [string]$root) {
    if ([string]::IsNullOrWhiteSpace($path)) { return $path }
    if (Test-Path -LiteralPath $path) { return $path }

    $relative = Get-RepoRelativePath $path
    if (-not $relative) { return $path }

    $candidate = Join-Path $root ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
    if (-not (Test-Path -LiteralPath $candidate)) { return $path }
    return [IO.Path]::GetFullPath($candidate)
}

function Update-CoverageXmlPaths([string]$Path, [string]$Root) {
    if (-not (Test-Path -LiteralPath $Path)) { throw "coverage xml not found: $Path" }
    if (-not (Test-Path -LiteralPath $Root)) { throw "repo root not found: $Root" }

    $text = [System.IO.File]::ReadAllText($Path)
    $state = @{ Rewritten = 0; Kept = 0 }
    $evaluator = {
        param($match)
        $original = $match.Groups[1].Value
        $mapped = Convert-CoverageSourcePath $original $Root
        if ($mapped -eq $original) {
            $state.Kept = $state.Kept + 1
            return $match.Value
        }

        $state.Rewritten = $state.Rewritten + 1
        $escaped = [System.Security.SecurityElement]::Escape($mapped)
        return 'path="' + $escaped + '"'
    }

    $updated = [regex]::Replace($text, 'path="([^"]*)"', $evaluator)
    if ($state.Rewritten -gt 0) {
        $utf8 = New-Object System.Text.UTF8Encoding $false
        [System.IO.File]::WriteAllText($Path, $updated, $utf8)
    }

    Write-Host "Normalized $($state.Rewritten) coverage path(s); left $($state.Kept) already usable"
    return 0
}

function Invoke-NormalizeSelfTest {
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ('norm-cov-' + [guid]::NewGuid().ToString('n'))
    $src = Join-Path $root 'src\Titanium.Quic.UdpOffload'
    New-Item -ItemType Directory -Path $src | Out-Null
    try {
        $file = Join-Path $src 'LinuxUdp.cs'
        Set-Content -LiteralPath $file -Value 'class LinuxUdp {}' -Encoding UTF8
        $full = [IO.Path]::GetFullPath($file)
        $xml = Join-Path $root 'coverage.xml'
        $linux = '/home/runner/work/titanium-web-proxy/titanium-web-proxy/src/Titanium.Quic.UdpOffload/LinuxUdp.cs'
        $mac = '/Users/runner/work/titanium-web-proxy/titanium-web-proxy/src/Titanium.Quic.UdpOffload/LinuxUdp.cs'
        $missing = 'C:\does-not-exist\src\Missing\NoSuch.cs'
        @"
<?xml version="1.0" encoding="utf-8"?>
<results><modules><module name="a.dll"><source_files>
  <source_file id="1" path="$linux"/>
  <source_file id="2" path="$full"/>
  <source_file id="3" path="$mac"/>
  <source_file id="4" path="$missing"/>
</source_files></module></modules></results>
"@ | Set-Content -LiteralPath $xml -Encoding UTF8

        $code = Update-CoverageXmlPaths $xml $root
        if ($code -ne 0) { throw 'normalize failed' }
        $text = Get-Content -LiteralPath $xml -Raw
        $escaped = [System.Security.SecurityElement]::Escape($full)
        $hits = ([regex]::Matches($text, [regex]::Escape('path="' + $escaped + '"'))).Count
        if ($hits -ne 3) { throw "expected the linux, mac, and windows paths to name the checkout file, found $hits" }
        if ($text -match 'home/runner') { throw 'linux runner path was left in the report' }
        if ($text -match 'Users/runner') { throw 'mac runner path was left in the report' }
        if ($text -notmatch 'does-not-exist') { throw 'a path with no checkout file must stay unchanged' }

        $hash = (Get-FileHash -LiteralPath $xml -Algorithm SHA256).Hash
        $code = Update-CoverageXmlPaths $xml $root
        if ($code -ne 0) { throw 'second normalize failed' }
        $hashAfter = (Get-FileHash -LiteralPath $xml -Algorithm SHA256).Hash
        if ($hash -ne $hashAfter) { throw 'a second normalize rewrote paths that already exist' }

        Write-Host 'Normalize-CoverageXmlPaths self-test passed'
        return 0
    }
    finally {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if ($SelfTest) { exit (Invoke-NormalizeSelfTest) }
if ([string]::IsNullOrWhiteSpace($RepoRoot)) { $RepoRoot = (Get-Location).Path }
exit (Update-CoverageXmlPaths $CoverageXml $RepoRoot)
