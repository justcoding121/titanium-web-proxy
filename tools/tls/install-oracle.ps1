# Installs an OpenSSL 3.5+ "oracle" for the TLS tests and points TITANIUM_OPENSSL at it.
#
# The tests in tests/Titanium.Tls.Tests that compare against a real TLS peer ask OpenSslOracle for a
# binary and are Inconclusive without one. With TITANIUM_REQUIRE_ORACLE=1 they fail instead, so the
# managed-stack workflow installs the oracle first and never silently skips those comparisons.
#
# Usage:
#   pwsh tools/tls/install-oracle.ps1                 # install if needed, export TITANIUM_OPENSSL
#   pwsh tools/tls/install-oracle.ps1 -MinimumVersion 3.5
#
# On GitHub runners the script also writes TITANIUM_OPENSSL into $GITHUB_ENV so later steps see it.
param(
    [string] $MinimumVersion = '3.5'
)

$ErrorActionPreference = 'Stop'
$minimum = [Version] $MinimumVersion

function Get-OpenSslVersion([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    $text = & $Path version 2>&1
    if ($LASTEXITCODE -ne 0) { return $null }
    # "OpenSSL 3.5.9 29 Sep 2026" (or "LibreSSL 3.3.6" on macOS, which is not the oracle)
    $parts = ($text -join ' ').Split(' ', [System.StringSplitOptions]::RemoveEmptyEntries)
    if ($parts.Length -lt 2 -or $parts[0] -ne 'OpenSSL') { return $null }
    $parsed = $null
    if (-not [Version]::TryParse($parts[1], [ref] $parsed)) { return $null }
    return $parsed
}

function Resolve-Candidate([string[]] $Paths, [string] $Source) {
    foreach ($path in $Paths) {
        $version = Get-OpenSslVersion $path
        if ($null -ne $version -and $version -ge $minimum) {
            # ${Source} not "$Source:" — PowerShell reads `$Source:` as a scope-qualified variable.
            Write-Host "${Source}: $path is OpenSSL $version"
            return $path
        }
        if ($null -ne $version) {
            Write-Host "${Source}: $path is OpenSSL $version (below $minimum)"
        }
    }

    return $null
}

$resolved = Resolve-Candidate @($env:TITANIUM_OPENSSL) 'TITANIUM_OPENSSL'

if (-not $resolved) {
    if ($IsWindows) {
        # Git for Windows bundles a recent OpenSSL and the Git install is on every runner.
        $resolved = Resolve-Candidate @(
            (Join-Path $env:ProgramFiles 'Git\usr\bin\openssl.exe'),
            (Join-Path ${env:ProgramFiles(x86)} 'Git\usr\bin\openssl.exe')
        ) 'git-for-windows'
        if (-not $resolved -and (Get-Command choco -ErrorAction SilentlyContinue)) {
            Write-Host 'git-for-windows has no OpenSSL >= minimum; trying chocolatey openssl.light'
            & choco install openssl.light -y --no-progress 2>&1 | Out-Host
            $resolved = Resolve-Candidate @('C:\Program Files\OpenSSL\bin\openssl.exe') 'chocolatey'
        }
    }
    elseif ($IsMacOS) {
        $env:HOMEBREW_NO_AUTO_UPDATE = '1'
        $env:HOMEBREW_NO_INSTALL_UPGRADE = '1'
        if (-not (brew list --versions openssl@3)) { brew install openssl@3 }
        $prefix = (& brew --prefix openssl@3).Trim()
        $resolved = Resolve-Candidate @(
            (Join-Path $prefix 'bin/openssl'),
            '/opt/homebrew/opt/openssl@3/bin/openssl',
            '/usr/local/opt/openssl@3/bin/openssl'
        ) 'homebrew'
    }
    else {
        # Ubuntu's openssl package is 3.5.x on the 26.04 image; an older distro is a loud failure.
        $sudo = if ($env:CI) { 'sudo' } else { '' }
        if ($sudo) {
            & sudo apt-get update
            & sudo apt-get install -y openssl
        }
        $resolved = Resolve-Candidate @('/usr/bin/openssl', '/usr/local/bin/openssl') 'distro'
    }
}

if (-not $resolved) {
    throw "No OpenSSL $minimum or later was found. Install one, or set TITANIUM_OPENSSL to its path."
}

$finalVersion = Get-OpenSslVersion $resolved
if ($env:GITHUB_ENV) {
    "TITANIUM_OPENSSL=$resolved" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
}
Write-Host "TITANIUM_OPENSSL=$resolved (OpenSSL $finalVersion, minimum $minimum)"
