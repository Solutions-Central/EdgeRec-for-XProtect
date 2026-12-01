param([string]$From = 'C:\rsre\setup')
# Installs the Edgerec setup plug-in (EdgerecSetup.dll + plugin.def) on the Event Server and restarts it.
# Runs ON the XProtect server. The plug-in gives newly added edgerec cameras their XProtect settings once.
$ErrorActionPreference = 'Stop'
$target = Join-Path $env:ProgramFiles 'Milestone\MIPPlugins\EdgerecSetup'
$svc = 'MilestoneEventServerService'

Stop-Service $svc
New-Item -ItemType Directory -Force $target | Out-Null
foreach ($f in 'EdgerecSetup.dll', 'EdgerecSetup.pdb', 'plugin.def') {
  Copy-Item (Join-Path $From $f) $target -Force
}
Get-ChildItem $target | ForEach-Object { '  {0,-20} {1,8} {2:s}' -f $_.Name, $_.Length, $_.LastWriteTime }
"starting '$((Get-Service $svc).DisplayName)'"
Start-Service $svc
"running since $((Get-Date).ToString('s'))"
