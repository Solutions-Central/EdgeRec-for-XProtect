param([string]$Source = 'C:\rsre\drv')
# Runs ON the recording server: installs the EdgeRec Axis MIP driver (with the camera app it installs on cameras)
# and restarts the Recording Server service.
$ErrorActionPreference = 'Stop'
$drivers = Join-Path $env:ProgramFiles 'Milestone\MIPDrivers'
$dest = Join-Path $drivers 'EdgeRecAxis'
$svc  = 'Milestone XProtect Recording Server'

"stopping '$svc'"
Stop-Service -Name $svc -Force
(Get-Service -Name $svc).WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))

try {
  New-Item -ItemType Directory -Force -Path $dest | Out-Null
  # One camera app package per driver: the driver installs the newest one it finds.
  Get-ChildItem $dest -Filter '*.eap' | Remove-Item -Force
  Copy-Item -Path (Join-Path $Source '*') -Destination $dest -Force
  Get-ChildItem $dest | ForEach-Object { "  {0,-40} {1,8} {2}" -f $_.Name, $_.Length, $_.LastWriteTime.ToString('s') }
} finally {
  "starting '$svc'"
  Start-Service -Name $svc
  (Get-Service -Name $svc).WaitForStatus('Running', [TimeSpan]::FromMinutes(3))
  "running since $((Get-Process -Name VideoOS.Recorder.Service).StartTime.ToString('s'))"
}
