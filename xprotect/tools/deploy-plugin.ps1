param([string]$From = 'C:\rsre\plugin', [switch]$ManagementClientOnly)
# Installs the EdgeRec plug-in (EdgeRecPlugin.dll + plugin.def) into %ProgramFiles%\Milestone\MIPPlugins\EdgeRec (lab use; the MSI does this).
# On the Event Server it sets up newly added EdgeRec Axis cameras and the Smart Client profile defaults; in the Management
# Client it adds the "EdgeRec" node under Devices. Run it on the Event Server (restarts the service) and on every computer
# with the Management Client (-ManagementClientOnly; close the Management Client first).
$ErrorActionPreference = 'Stop'
$plugins = Join-Path $env:ProgramFiles 'Milestone\MIPPlugins'
$target = Join-Path $plugins 'EdgeRec'
$state = Join-Path $env:ProgramData 'EdgeRec\setup-applied.txt'  # devices already set up (Event Server)
$svc = 'MilestoneEventServerService'
$service = if ($ManagementClientOnly) { $null } else { Get-Service $svc -ErrorAction SilentlyContinue }

function Invoke-Retry([scriptblock]$Action) {
  # A stopping process can hold the old DLL for a few seconds.
  for ($i = 1; ; $i++) { try { & $Action; return } catch { if ($i -ge 30) { throw }; Start-Sleep -Seconds 1 } }
}

if ($service) { Stop-Service $svc }
try {
  # Earlier names of this plug-in.
  foreach ($old in 'EdgeRecAxis', 'EdgeRecAxisSetup', 'EdgerecSetup') {
    $path = Join-Path $plugins $old
    if (Test-Path $path) { Invoke-Retry { Remove-Item $path -Recurse -Force }; "removed the old plug-in folder $path" }
  }
  if ($service) {
    # The plug-in runs as the Event Server's account and must be able to update its list of set-up devices.
    New-Item -ItemType Directory -Force (Split-Path $state) | Out-Null
    $account = (Get-CimInstance -ClassName Win32_Service | Where-Object { $_.Name -eq $svc }).StartName
    & icacls (Split-Path $state) /grant "${account}:(OI)(CI)M" | Out-Null
    "state folder $(Split-Path $state) writable by $account"
  }
  New-Item -ItemType Directory -Force $target | Out-Null
  foreach ($f in 'EdgeRecPlugin.dll', 'EdgeRecPlugin.pdb', 'plugin.def') {
    Invoke-Retry { Copy-Item (Join-Path $From $f) $target -Force }
  }
  Get-ChildItem $target | ForEach-Object { '  {0,-24} {1,8} {2:s}' -f $_.Name, $_.Length, $_.LastWriteTime }
} finally {
  if ($service) {
    "starting '$($service.DisplayName)'"
    Start-Service $svc
    "running since $((Get-Date).ToString('s'))"
  }
}
