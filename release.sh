#!/bin/bash
# Builds the release files into dist/: the camera app package and EdgeRecAxis-XProtect-<version>.zip (driver with the
# camera app it installs, plug-in, install scripts). The version is the camera app's (app/manifest.json).
set -euo pipefail
cd "$(dirname "$0")"
version=$(sed -n 's/.*"version": *"\([0-9.]*\)".*/\1/p' app/manifest.json | head -1)
./build.sh >/dev/null
eap=$(ls build/XProtect_EdgeRec_Axis_*_aarch64.eap)
for p in EdgeRecAxisDriver EdgeRecAxisPlugin; do
  (cd "xprotect/$p" && rm -rf bin obj && dotnet build -c Release -v quiet -nologo >/dev/null)
done
rm -rf dist && mkdir -p dist/pkg/MIPDrivers/EdgeRecAxis dist/pkg/MIPPlugins/EdgeRecAxis dist/pkg/tools
cp xprotect/EdgeRecAxisDriver/bin/Release/net48/{EdgeRecAxisDriver.dll,EdgeRecAxisDriver.def,EdgeRecAxis.Client.dll,XpMetadata.Core.dll,*.eap} dist/pkg/MIPDrivers/EdgeRecAxis/
cp xprotect/EdgeRecAxisPlugin/bin/Release/net48/{EdgeRecAxisPlugin.dll,plugin.def} dist/pkg/MIPPlugins/EdgeRecAxis/
cp xprotect/tools/deploy-driver.ps1 xprotect/tools/deploy-plugin.ps1 dist/pkg/tools/
cp xprotect/EdgeRecAxisDriver/THIRD-PARTY-NOTICE-Milestone-DemoDriver.md README.md dist/pkg/
(cd dist/pkg && zip -qr "../EdgeRecAxis-XProtect-$version.zip" .)
cp "$eap" dist/
rm -rf dist/pkg
ls -l dist
