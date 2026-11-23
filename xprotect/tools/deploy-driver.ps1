param([string]$Source = 'C:\rsre\drv')
# Runs ON the recording server: installs the edgerec MIP driver and restarts the Recording Server service.
$ErrorActionPreference = 'Stop'
$dest = Join-Path $env:ProgramFiles 'Milestone\MIPDrivers\Edgerec'
$svc  = 'Milestone XProtect Recording Server'

"stopping '$svc'"
Stop-Service -Name $svc -Force
(Get-Service -Name $svc).WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))

New-Item -ItemType Directory -Force -Path $dest | Out-Null
Copy-Item -Path (Join-Path $Source '*') -Destination $dest -Force
Get-ChildItem $dest | ForEach-Object { "  {0,-28} {1,8} {2}" -f $_.Name, $_.Length, $_.LastWriteTime.ToString('s') }

"starting '$svc'"
Start-Service -Name $svc
(Get-Service -Name $svc).WaitForStatus('Running', [TimeSpan]::FromMinutes(3))
"running since $((Get-Process -Name VideoOS.Recorder.Service).StartTime.ToString('s'))"
