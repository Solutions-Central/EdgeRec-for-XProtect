param([string]$Source = 'C:\rsre\drv')
# Runs ON the recording server: installs the EdgeRec Axis MIP driver and restarts the Recording Server service.
$ErrorActionPreference = 'Stop'
$drivers = Join-Path $env:ProgramFiles 'Milestone\MIPDrivers'
$dest = Join-Path $drivers 'EdgeRecAxis'
# The driver's folder before the rename to EdgeRec Axis. It has the same driver id, so it must not stay next to the new one.
$old = Join-Path $drivers 'Edgerec'
$svc  = 'Milestone XProtect Recording Server'

"stopping '$svc'"
Stop-Service -Name $svc -Force
(Get-Service -Name $svc).WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))

try {
  if (Test-Path $old) {
    New-Item -ItemType Directory -Force -Path $dest | Out-Null
    if (Test-Path (Join-Path $old 'trace.on')) { Copy-Item (Join-Path $old 'trace.on') $dest -Force }
    Remove-Item $old -Recurse -Force
    "removed the old driver folder $old"
  }
  New-Item -ItemType Directory -Force -Path $dest | Out-Null
  Copy-Item -Path (Join-Path $Source '*') -Destination $dest -Force
  Get-ChildItem $dest | ForEach-Object { "  {0,-28} {1,8} {2}" -f $_.Name, $_.Length, $_.LastWriteTime.ToString('s') }
} finally {
  "starting '$svc'"
  Start-Service -Name $svc
  (Get-Service -Name $svc).WaitForStatus('Running', [TimeSpan]::FromMinutes(3))
  "running since $((Get-Process -Name VideoOS.Recorder.Service).StartTime.ToString('s'))"
}
