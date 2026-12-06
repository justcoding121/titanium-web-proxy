# Starts the CLI with --managed-stack and a loopback reverse proxy, then reads one HTTP response.
# Inspector stays on the platform stack. This script does not change that default.
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..\..")
dotnet build (Join-Path $root "src\Titanium.Cli\Titanium.Cli.csproj") -c Release --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

function Get-LoopbackPort {
    $forbidden = @(8000, 8866, 9080, 9464)
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
        $listener.Start()
        $port = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
        $listener.Stop()
        if ($forbidden -notcontains $port) { return $port }
    }
    throw "Could not reserve a loopback port."
}

$originPort = Get-LoopbackPort
$proxyPort = Get-LoopbackPort
while ($proxyPort -eq $originPort) { $proxyPort = Get-LoopbackPort }

$job = Start-Job -ArgumentList $originPort -ScriptBlock {
    param($port)
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, $port)
    $listener.Start()
    try {
        $client = $listener.AcceptTcpClient()
        try {
            $stream = $client.GetStream()
            $stream.ReadTimeout = 5000
            $buffer = New-Object byte[] 2048
            $received = New-Object System.IO.MemoryStream
            while ($true) {
                $count = $stream.Read($buffer, 0, $buffer.Length)
                if ($count -le 0) { break }
                $received.Write($buffer, 0, $count)
                $text = [System.Text.Encoding]::ASCII.GetString($received.ToArray())
                if ($text.Contains("`r`n`r`n")) { break }
            }
            $payload = [System.Text.Encoding]::ASCII.GetBytes("HTTP/1.1 200 OK`r`nContent-Length: 2`r`nConnection: close`r`n`r`nok")
            $stream.Write($payload, 0, $payload.Length)
        }
        finally { $client.Dispose() }
    }
    finally { $listener.Stop() }
}

$config = @"
schemaVersion: "7.1"
listeners:
  - host: "127.0.0.1"
    port: $proxyPort
    decryptSsl: false
    forwardHost: "127.0.0.1"
    forwardPort: $originPort
"@
$configPath = Join-Path ([System.IO.Path]::GetTempPath()) ("twp-managed-smoke-" + $PID + ".yaml")
$stdout = Join-Path ([System.IO.Path]::GetTempPath()) ("twp-managed-smoke-" + $PID + ".out")
$stderr = Join-Path ([System.IO.Path]::GetTempPath()) ("twp-managed-smoke-" + $PID + ".err")
Set-Content -LiteralPath $configPath -Value $config -Encoding ascii
$exe = Join-Path $root "src\Titanium.Cli\bin\Release\net10.0\titanium.exe"
if (-not (Test-Path -LiteralPath $exe)) {
    $exe = Join-Path $root "src\Titanium.Cli\bin\Release\net10.0\titanium"
}
$proc = $null
try {
    $proc = Start-Process -FilePath $exe -ArgumentList @("run", "-c", $configPath, "--managed-stack") -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $ready = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($proc.HasExited) { break }
        try {
            $probe = [System.Net.Sockets.TcpClient]::new()
            $probe.Connect("127.0.0.1", $proxyPort)
            $probe.Dispose()
            $ready = $true
            break
        }
        catch {
            Start-Sleep -Milliseconds 200
        }
    }
    if (-not $ready) {
        $log = ""
        if (Test-Path $stderr) { $log = Get-Content -LiteralPath $stderr -Raw }
        throw "The CLI did not listen on 127.0.0.1:${proxyPort}. $log"
    }

    $client = [System.Net.Sockets.TcpClient]::new()
    $client.Connect("127.0.0.1", $proxyPort)
    $stream = $client.GetStream()
    $request = [System.Text.Encoding]::ASCII.GetBytes("GET / HTTP/1.1`r`nHost: 127.0.0.1:${proxyPort}`r`nConnection: close`r`n`r`n")
    $stream.Write($request, 0, $request.Length)
    $stream.ReadTimeout = 10000
    $response = New-Object System.IO.MemoryStream
    $buffer = New-Object byte[] 2048
    while ($true) {
        try { $count = $stream.Read($buffer, 0, $buffer.Length) }
        catch { break }
        if ($count -le 0) { break }
        $response.Write($buffer, 0, $count)
    }
    $client.Dispose()
    $body = [System.Text.Encoding]::ASCII.GetString($response.ToArray())
    if ($body -notlike "HTTP/1.1 200 *" -or $body -notlike "*`r`n`r`nok") {
        throw "Unexpected proxy response: $body"
    }
    Write-Output "managed-stack smoke ok"
}
finally {
    if ($proc -and -not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force
        $proc.WaitForExit()
    }
    if ($job) {
        Stop-Job $job -ErrorAction SilentlyContinue
        Remove-Job $job -Force -ErrorAction SilentlyContinue
    }
    Remove-Item -LiteralPath $configPath, $stdout, $stderr -ErrorAction SilentlyContinue
}
