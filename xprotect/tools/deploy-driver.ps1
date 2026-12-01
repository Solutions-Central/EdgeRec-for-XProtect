param([string]$Source = 'C:\rsre\drv')
# Runs ON the recording server: installs the EdgeRec Axis MIP driver and restarts the Recording Server service.
$ErrorActionPreference = 'Stop'
$drivers = Join-Path $env:ProgramFiles 'Milestone\MIPDrivers'
$dest = Join-Path $drivers 'EdgeRecAxis'
$svc  = 'Milestone XProtect Recording Server'

# Before the rename to EdgeRec Axis the driver lived in MIPDrivers\Edgerec\EdgerecDriver.def. Hardware added then keeps
# that path in its definition until "Update hardware" in Management Client, and the recording server cannot load it
# from anywhere else. So while any hardware still names the old path, the old folder gets the current driver too;
# once none does, the old folder is removed.
$old = Join-Path $drivers 'Edgerec'
$oldTag = 'Edgerec\EdgerecDriver.def'
$dataset = 'C:\ProgramData\Milestone\XProtect Recording Server\Offline\ConfigurationDataset.xml'
$oldInUse = (Test-Path $dataset) -and (Select-String -Path $dataset -SimpleMatch -Pattern $oldTag -Quiet)

"stopping '$svc'"
Stop-Service -Name $svc -Force
(Get-Service -Name $svc).WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))

try {
  New-Item -ItemType Directory -Force -Path $dest | Out-Null
  Copy-Item -Path (Join-Path $Source '*') -Destination $dest -Force
  Get-ChildItem $dest | ForEach-Object { "  {0,-28} {1,8} {2}" -f $_.Name, $_.Length, $_.LastWriteTime.ToString('s') }
  if ($oldInUse) {
    New-Item -ItemType Directory -Force -Path $old | Out-Null
    Get-ChildItem $dest -File | Where-Object { $_.Extension -ne '.def' } | Copy-Item -Destination $old -Force
    Set-Content -Path (Join-Path $old 'EdgerecDriver.def') -Value "<plugin>`r`n   <file name=`"EdgeRecAxisDriver.dll`" debug=`"false`" />`r`n</plugin>" -Encoding ascii
    "NOTE: hardware still names $oldTag; kept $old with this driver. Run 'Update hardware' on it in Management Client."
  } elseif (Test-Path $old) {
    Remove-Item $old -Recurse -Force
    "removed the old driver folder $old (no hardware names it any more)"
  }
} finally {
  "starting '$svc'"
  Start-Service -Name $svc
  (Get-Service -Name $svc).WaitForStatus('Running', [TimeSpan]::FromMinutes(3))
  "running since $((Get-Process -Name VideoOS.Recorder.Service).StartTime.ToString('s'))"
}
