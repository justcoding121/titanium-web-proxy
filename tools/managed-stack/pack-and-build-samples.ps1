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
