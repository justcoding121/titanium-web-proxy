# Sub-plan 11 Part E: copy the working tree's changed and new files to the scratch tree on linuxmini, so a build and a
# test can run there before anything is committed. The remote scratch tree never commits and never pushes.
#   pwsh tools/managed-stack/part-e-sync.ps1
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..\..')
$remote = 'jehonathant@linuxmini'
$ssh = @('-o', 'BatchMode=yes', '-o', 'ConnectTimeout=10')
$files = @()
$files += git diff --name-only HEAD
$files += git ls-files --others --exclude-standard | Where-Object { $_ -notlike 'tools/managed-stack/count-anvil.sh' }
$files = $files | Where-Object { $_ -and (Test-Path $_) } | Sort-Object -Unique
$list = Join-Path $env:TEMP 'part-e-files.txt'
[IO.File]::WriteAllLines($list, $files)
$tar = Join-Path $env:TEMP 'part-e-sync.tar'
if (Test-Path $tar) { Remove-Item $tar }
tar -cf $tar -T $list
scp @ssh $tar "${remote}:p11-E/part-e-sync.tar" | Out-Null
ssh @ssh linuxmini 'cd ~/p11-E/twp && tar -xf ../part-e-sync.tar && echo synced'
"$($files.Count) files"
