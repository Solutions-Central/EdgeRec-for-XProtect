param([string]$Eap, [string]$Package, [int]$RunSeconds = 12)
# Install an .eap on the lab camera, start it, and show its log lines. Credentials come from ~/.axis/p3267.txt and are never printed.
$ErrorActionPreference = 'Stop'
$cam = '10.0.2.11'
$line = (Get-Content "$env:USERPROFILE\.axis\p3267.txt" -TotalCount 1).Trim()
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
