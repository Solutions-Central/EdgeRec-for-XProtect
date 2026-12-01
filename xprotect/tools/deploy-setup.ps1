param([string]$From = 'C:\rsre\setup')
# Installs the EdgeRec Axis setup plug-in (EdgeRecAxisSetup.dll + plugin.def) on the Event Server and restarts it.
# Runs ON the XProtect server. The plug-in gives newly added EdgeRec Axis cameras their XProtect settings once.
$ErrorActionPreference = 'Stop'
$plugins = Join-Path $env:ProgramFiles 'Milestone\MIPPlugins'
$target = Join-Path $plugins 'EdgeRecAxisSetup'
$oldTarget = Join-Path $plugins 'EdgerecSetup'                     # before the rename to EdgeRec Axis
$state = Join-Path $env:ProgramData 'EdgeRecAxis\setup-applied.txt'  # devices already set up
$oldState = Join-Path $env:ProgramData 'Edgerec\setup-applied.txt'
$svc = 'MilestoneEventServerService'

Stop-Service $svc
try {
  # The Event Server process can hold the old DLLs for a few seconds after the service reports stopped.
  function Invoke-Retry([scriptblock]$Action) {
    for ($i = 1; ; $i++) { try { & $Action; return } catch { if ($i -ge 30) { throw }; Start-Sleep -Seconds 1 } }
  }
  if (Test-Path $oldTarget) {
    Invoke-Retry { Remove-Item $oldTarget -Recurse -Force }
    "removed the old plug-in folder $oldTarget"
  }
  if ((Test-Path $oldState) -and -not (Test-Path $state)) {
    New-Item -ItemType Directory -Force (Split-Path $state) | Out-Null
    Copy-Item $oldState $state
    Remove-Item (Split-Path $oldState) -Recurse -Force
    "moved the list of set-up devices to $state"
  }
  # The plug-in runs as the Event Server's account and must be able to update its list of set-up devices, also when
  # this script (an administrator) created the folder or moved the list.
  New-Item -ItemType Directory -Force (Split-Path $state) | Out-Null
  $account = (Get-CimInstance -ClassName Win32_Service | Where-Object { $_.Name -eq $svc }).StartName
  & icacls (Split-Path $state) /grant "${account}:(OI)(CI)M" | Out-Null
  "state folder $(Split-Path $state) writable by $account"
  New-Item -ItemType Directory -Force $target | Out-Null
  foreach ($f in 'EdgeRecAxisSetup.dll', 'EdgeRecAxisSetup.pdb', 'plugin.def') {
    Invoke-Retry { Copy-Item (Join-Path $From $f) $target -Force }
  }
  Get-ChildItem $target | ForEach-Object { '  {0,-24} {1,8} {2:s}' -f $_.Name, $_.Length, $_.LastWriteTime }
} finally {
  "starting '$((Get-Service $svc).DisplayName)'"
  Start-Service $svc
  "running since $((Get-Date).ToString('s'))"
}
