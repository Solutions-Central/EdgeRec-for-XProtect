param([string]$Out = 'dist')
# Builds the XProtect EdgeRec Axis MSI on Windows: the driver, the plug-in and the installer. Needs the .NET SDK, WiX 5
# (dotnet tool install --global wix --version 5.0.2; wix extension add -g WixToolset.UI.wixext/5.0.2 WixToolset.Util.wixext/5.0.2)
# and the camera app
# package in build\ (built by build.sh; the GitHub workflow does both). The version is the camera app's.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$version = (Get-Content (Join-Path $root 'app\manifest.json') -Raw | ConvertFrom-Json).acapPackageConf.setup.version
$eap = Get-ChildItem (Join-Path $root 'build') -Filter "XProtect_EdgeRec_Axis_$($version -replace '\.', '_')_aarch64.eap" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $eap) { throw "build\XProtect_EdgeRec_Axis_$($version -replace '\.', '_')_aarch64.eap is missing: build the camera app first (build.sh)" }

foreach ($project in 'EdgeRecAxisDriver', 'EdgeRecAxisPlugin') {
  dotnet build (Join-Path $root "xprotect\$project") -c Release -nologo -v quiet "-p:Version=$version"
  if ($LASTEXITCODE) { throw "building $project failed" }
}

$dist = Join-Path $root $Out
New-Item -ItemType Directory -Force $dist | Out-Null
$msi = Join-Path $dist "XProtect-EdgeRec-Axis-$version.msi"
wix build (Join-Path $PSScriptRoot 'EdgeRecAxis.wxs') -arch x64 -ext WixToolset.UI.wixext -ext WixToolset.Util.wixext -o $msi `
  -d "Version=$version" `
  -d "DriverDir=$(Join-Path $root 'xprotect\EdgeRecAxisDriver\bin\Release\net48')" `
  -d "PluginDir=$(Join-Path $root 'xprotect\EdgeRecAxisPlugin\bin\Release\net48')" `
  -d "CameraApp=$($eap.FullName)" `
  -d "InstallerDir=$PSScriptRoot"
if ($LASTEXITCODE) { throw 'building the MSI failed' }
Get-ChildItem $dist -Filter *.wixpdb | Remove-Item -Force  # build symbols, not for the release
Copy-Item $eap.FullName $dist -Force
Get-ChildItem $dist | ForEach-Object { '{0,-48} {1,10}' -f $_.Name, $_.Length }
