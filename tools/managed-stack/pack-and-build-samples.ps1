# Packs the managed libraries into a local feed and builds the three samples from those packages.
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$feed = Join-Path $root "artifacts\managed-feed"
New-Item -ItemType Directory -Force -Path $feed | Out-Null
$projects = @(
    "src\Titanium.Tls\Titanium.Tls.csproj",
    "src\Titanium.Quic.UdpOffload\Titanium.Quic.UdpOffload.csproj",
    "src\Titanium.Quic\Titanium.Quic.csproj",
    "src\Titanium.Http3\Titanium.Http3.csproj",
    "src\Titanium.Net.Http\Titanium.Net.Http.csproj",
    "src\Titanium.Net.Compatibility\Titanium.Net.Compatibility.csproj"
)
foreach ($project in $projects) {
    dotnet pack (Join-Path $root $project) -c Release -o $feed --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
function Assert-ManagedPackage {
    param($Name, [string[]]$ExpectedDeps)
    $nupkg = Get-ChildItem -Path $feed -Filter "$Name.*.nupkg" | Select-Object -First 1
    $snupkg = Get-ChildItem -Path $feed -Filter "$Name.*.snupkg" | Select-Object -First 1
    if (-not $nupkg) { throw "missing nupkg for $Name" }
    if (-not $snupkg) { throw "missing symbols package for $Name" }
    $zip = [System.IO.Compression.ZipFile]::OpenRead($nupkg.FullName)
    try {
        $names = @($zip.Entries | ForEach-Object { $_.FullName })
        foreach ($required in @("README.md", "LICENSE", "icon.png")) {
            if ($names -notcontains $required) { throw "$Name package is missing $required" }
        }
        $nuspecEntry = $zip.Entries | Where-Object { $_.FullName -like "*.nuspec" } | Select-Object -First 1
        $reader = New-Object System.IO.StreamReader($nuspecEntry.Open())
        $xml = [xml]$reader.ReadToEnd()
        $reader.Dispose()
        $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
        $ns.AddNamespace("n", $xml.DocumentElement.NamespaceURI)
        $license = $xml.SelectSingleNode("//n:license", $ns)
        if ($license.InnerText -ne "MIT" -or $license.GetAttribute("type") -ne "expression") {
            throw "$Name license is not the MIT expression"
        }
        $deps = @()
        $nodes = $xml.SelectNodes("//n:dependency", $ns)
        if ($nodes) { $deps = @($nodes | ForEach-Object { $_.id }) }
        foreach ($dep in $deps) {
            if ($dep -like "*Web.Proxy*") { throw "$Name depends on $dep" }
        }
        $actual = @($deps | Sort-Object) -join ","
        $want = @($ExpectedDeps | Sort-Object) -join ","
        if ($actual -ne $want) { throw "$Name dependencies are '$actual', expected '$want'" }
        $dll = $zip.Entries | Where-Object { $_.FullName -eq "lib/net10.0/$Name.dll" } | Select-Object -First 1
        if (-not $dll) { throw "$Name package is missing its assembly" }
        $temp = Join-Path ([System.IO.Path]::GetTempPath()) ("managed-pack-" + [guid]::NewGuid().ToString("n") + ".dll")
        $stream = [System.IO.File]::Create($temp)
        $dll.Open().CopyTo($stream)
        $stream.Dispose()
        $token = [System.Reflection.AssemblyName]::GetAssemblyName($temp).GetPublicKeyToken()
        Remove-Item $temp
        if ($token.Length -eq 0) { throw "$Name is not strong-named" }
    }
    finally {
        $zip.Dispose()
    }
    $sym = [System.IO.Compression.ZipFile]::OpenRead($snupkg.FullName)
    try {
        $pdb = @($sym.Entries | Where-Object { $_.FullName -like "*.pdb" })
        if ($pdb.Count -lt 1) { throw "$Name symbols package has no pdb" }
    }
    finally {
        $sym.Dispose()
    }
    $link = Join-Path $root "src\$Name\obj\Release\net10.0\$Name.sourcelink.json"
    if (-not (Test-Path $link)) { throw "$Name has no Source Link file" }
    $map = Get-Content -LiteralPath $link -Raw
    if ($map -notlike "*justcoding121/titanium-web-proxy*") {
        throw "$Name Source Link does not name this repository"
    }
}

Assert-ManagedPackage "Titanium.Tls" @()
Assert-ManagedPackage "Titanium.Quic.UdpOffload" @()
Assert-ManagedPackage "Titanium.Quic" @("Titanium.Tls", "Titanium.Quic.UdpOffload")
Assert-ManagedPackage "Titanium.Http3" @()
Assert-ManagedPackage "Titanium.Net.Http" @("Titanium.Tls", "Titanium.Quic", "Titanium.Http3")
Assert-ManagedPackage "Titanium.Net.Compatibility" @("Titanium.Tls", "Titanium.Quic")
foreach ($dir in @("Titanium.Tls", "Titanium.Quic", "Titanium.Http3", "Titanium.Net.Http", "Titanium.Net.Compatibility")) {
    foreach ($file in @("PublicAPI.Shipped.txt", "PublicAPI.Unshipped.txt")) {
        $path = Join-Path $root "src\$dir\$file"
        if (-not (Test-Path $path)) { throw "missing $path" }
    }
}
Write-Output "packages ok"

$samples = @(
    "samples\HttpClientManagedStack\HttpClientManagedStack.csproj",
    "samples\TlsStreamEcho\TlsStreamEcho.csproj",
    "samples\QuicEcho\QuicEcho.csproj"
)
foreach ($sample in $samples) {
    dotnet build (Join-Path $root $sample) -c Release --nologo -p:UseManagedPackages=true "-p:RestoreAdditionalProjectSources=$feed"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

dotnet run --project (Join-Path $root "samples\TlsStreamEcho\TlsStreamEcho.csproj") -c Release --no-build --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
dotnet run --project (Join-Path $root "samples\QuicEcho\QuicEcho.csproj") -c Release --no-build --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
