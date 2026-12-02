param(
  [string]$Source = 'C:\rsre\drv',
  [ValidateSet('EdgeRecAxis', 'EdgeRecBosch')] [string]$Driver = 'EdgeRecAxis'
)
# Runs ON the recording server: installs an EdgeRec MIP driver (EdgeRec Axis comes with the camera app it installs on
# cameras) and restarts the Recording Server service.
$ErrorActionPreference = 'Stop'
$drivers = Join-Path $env:ProgramFiles 'Milestone\MIPDrivers'
$dest = Join-Path $drivers $Driver
$def = "${Driver}Driver.def"
$svc  = 'Milestone XProtect Recording Server'

"stopping '$svc'"
Stop-Service -Name $svc -Force
(Get-Service -Name $svc).WaitForStatus('Stopped', [TimeSpan]::FromMinutes(2))

# Driver host processes of this driver that outlived the recording server (seen when the service was restarted while
# they were still starting) keep the DLLs locked. With the service stopped they have no owner; stop them.
foreach ($proc in @(Get-CimInstance Win32_Process | Where-Object { $_.Name -like 'VideoOS.IO.Drivers.DriverFrameworkProcess*' })) {
  $arg = (($proc.CommandLine -split '\s+') | Where-Object { $_ })[-1].Trim('"')
  $arg += '=' * ((4 - $arg.Length % 4) % 4)
  try { $info = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($arg)) } catch { continue }
  if ($info -like "*$def*") {
    "stopping leftover driver process $($proc.ProcessId)"
    Stop-Process -Id $proc.ProcessId -Force -ErrorAction SilentlyContinue
  }
}

try {
  New-Item -ItemType Directory -Force -Path $dest | Out-Null
  # One camera app package per driver: the driver installs the newest one it finds.
  # Driver processes can hold the DLLs for a while after the service reports stopped.
  for ($i = 1; ; $i++) {
    try {
      Get-ChildItem $dest -Filter '*.eap' | Remove-Item -Force
      Copy-Item -Path (Join-Path $Source '*') -Destination $dest -Force
      break
    } catch {
      if ($i -ge 60) { throw }
      Start-Sleep -Seconds 1
    }
  }
  Get-ChildItem $dest | ForEach-Object { "  {0,-40} {1,8} {2}" -f $_.Name, $_.Length, $_.LastWriteTime.ToString('s') }
} finally {
  "starting '$svc'"
  Start-Service -Name $svc
  (Get-Service -Name $svc).WaitForStatus('Running', [TimeSpan]::FromMinutes(3))
  "running since $((Get-Process -Name VideoOS.Recorder.Service).StartTime.ToString('s'))"
}
