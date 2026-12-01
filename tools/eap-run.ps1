param([string]$Eap, [string]$Package, [int]$RunSeconds = 12,
      [string]$Camera = $env:EDGEREC_CAMERA,                              # camera address, e.g. 192.168.0.90
      [string]$LoginFile = "$env:USERPROFILE\.axis\camera.txt")          # one line: user:password
# Install an .eap on a camera, start it, and show its log lines. The login is read from $LoginFile and never printed.
# (XProtect installs and updates the app itself; this is for development.)
$ErrorActionPreference = 'Stop'
if (-not $Camera) { throw 'give -Camera or set EDGEREC_CAMERA' }
$cam = $Camera
$line = (Get-Content $LoginFile -TotalCount 1).Trim()
$u, $p = $line.Split(':', 2)
$netrc = Join-Path $PSScriptRoot 'cam.netrc'
Set-Content -Path $netrc -Value "machine $cam login $u password $p" -Encoding ascii -NoNewline
try {
  "=== upload $(Split-Path $Eap -Leaf)"
  & curl.exe -sS --digest --netrc-file $netrc -F "packfil=@$Eap" "http://$cam/axis-cgi/applications/upload.cgi"
  ""
  "=== installed apps"
  $apps = & curl.exe -sS --digest --netrc-file $netrc "http://$cam/axis-cgi/applications/list.cgi"
  ([xml]$apps).reply.application | ForEach-Object { "{0} {1} {2} {3}" -f $_.Name, $_.Version, $_.Status, $_.SignatureStatus }
  "=== start $Package"
  & curl.exe -sS --digest --netrc-file $netrc "http://$cam/axis-cgi/applications/control.cgi?action=start&package=$Package"
  ""
  Start-Sleep -Seconds $RunSeconds
  "=== log lines for $Package"
  $log = & curl.exe -sS --digest --netrc-file $netrc "http://$cam/axis-cgi/systemlog.cgi"
  ($log -split "`n") | Where-Object { $_ -match $Package } | Select-Object -Last 25
} finally {
  Remove-Item $netrc -Force -ErrorAction SilentlyContinue
}
