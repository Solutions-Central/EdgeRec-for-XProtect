param([string]$From = 'C:\rsre\setup')
# Installs the EdgeRec Axis setup plug-in (EdgerecSetup.dll + plugin.def) on the Event Server and restarts it.
# Runs ON the XProtect server. The plug-in gives newly added EdgeRec Axis cameras their XProtect settings once.
$ErrorActionPreference = 'Stop'
$target = Join-Path $env:ProgramFiles 'Milestone\MIPPlugins\EdgerecSetup'
$svc = 'MilestoneEventServerService'

Stop-Service $svc
try {
  New-Item -ItemType Directory -Force $target | Out-Null
  foreach ($f in 'EdgerecSetup.dll', 'EdgerecSetup.pdb', 'plugin.def') {
    # The Event Server process can hold the old DLL for a few seconds after the service reports stopped.
    for ($i = 1; ; $i++) {
      try { Copy-Item (Join-Path $From $f) $target -Force; break }
      catch { if ($i -ge 30) { throw }; Start-Sleep -Seconds 1 }
    }
  }
  Get-ChildItem $target | ForEach-Object { '  {0,-20} {1,8} {2:s}' -f $_.Name, $_.Length, $_.LastWriteTime }
} finally {
  "starting '$((Get-Service $svc).DisplayName)'"
  Start-Service $svc
  "running since $((Get-Date).ToString('s'))"
}
