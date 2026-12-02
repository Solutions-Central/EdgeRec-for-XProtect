param([string]$Out = 'dist')
# Builds the EdgeRec for XProtect MSI on Windows: the EdgeRec drivers, the EdgeRec plug-in and the installer. Needs the .NET
# SDK, WiX 5 (dotnet tool install --global wix --version 5.0.2; wix extension add -g WixToolset.UI.wixext/5.0.2
# WixToolset.Util.wixext/5.0.2) and each camera family's app package in cameras\<family>\build (built by its build.sh;
# the GitHub workflow does both). The version is the suite's, from VERSION; each camera app has its own.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$version = (Get-Content (Join-Path $root 'VERSION') -Raw).Trim()

function Get-CameraApp([string]$Family, [string]$Pattern) {
  $app = Get-ChildItem (Join-Path $root "cameras\$Family\build") -Filter $Pattern -ErrorAction SilentlyContinue | Sort-Object LastWriteTime | Select-Object -Last 1
  if (-not $app) { throw "cameras\$Family\build\$Pattern is missing: build the camera app first (cameras/$Family/build.sh)" }
  $app
}

$axisApp = Get-CameraApp 'axis' 'EdgeRec_for_XProtect_*_aarch64.eap'

foreach ($project in 'axis\EdgeRecAxisDriver', 'EdgeRec.Plugin') {
  dotnet build (Join-Path $root "xprotect\$project") -c Release -nologo -v quiet "-p:Version=$version"
  if ($LASTEXITCODE) { throw "building $project failed" }
}

$dist = Join-Path $root $Out
New-Item -ItemType Directory -Force $dist | Out-Null
$msi = Join-Path $dist "EdgeRec-for-XProtect-$version.msi"
wix build (Join-Path $PSScriptRoot 'EdgeRec.wxs') -arch x64 -ext WixToolset.UI.wixext -ext WixToolset.Util.wixext -o $msi `
  -d "Version=$version" `
  -d "AxisDriverDir=$(Join-Path $root 'xprotect\axis\EdgeRecAxisDriver\bin\Release\net48')" `
  -d "AxisCameraApp=$($axisApp.FullName)" `
  -d "PluginDir=$(Join-Path $root 'xprotect\EdgeRec.Plugin\bin\Release\net48')" `
  -d "InstallerDir=$PSScriptRoot"
if ($LASTEXITCODE) { throw 'building the MSI failed' }
Get-ChildItem $dist -Filter *.wixpdb | Remove-Item -Force  # build symbols, not for the release
Copy-Item $axisApp.FullName $dist -Force
Get-ChildItem $dist | ForEach-Object { '{0,-48} {1,10}' -f $_.Name, $_.Length }
