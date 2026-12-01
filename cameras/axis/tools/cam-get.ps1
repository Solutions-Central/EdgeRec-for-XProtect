param([string[]]$Paths, [string]$OutFile,
      [string]$Camera = $env:EDGEREC_CAMERA,                              # camera address, e.g. 192.168.0.90
      [string]$LoginFile = "$env:USERPROFILE\.axis\camera.txt")          # one line: user:password
# GET camera URLs with digest auth. The login is read from $LoginFile into a temporary netrc and never printed.
if (-not $Camera) { throw 'give -Camera or set EDGEREC_CAMERA' }
$cam = $Camera
$line = (Get-Content $LoginFile -TotalCount 1).Trim()
$u, $p = $line.Split(':', 2)
$netrc = Join-Path $PSScriptRoot 'cam-get.netrc'
Set-Content -Path $netrc -Value "machine $cam login $u password $p" -Encoding ascii -NoNewline
try {
  foreach ($path in $Paths) {
    if ($OutFile) {
      & curl.exe -sS --digest --netrc-file $netrc -o $OutFile -w "HTTP %{http_code}, %{size_download} bytes, %{time_total}s`n" "http://$cam$path"
    } else {
      "=== $path"
      & curl.exe -sS --digest --netrc-file $netrc -w "`n[HTTP %{http_code}]`n" "http://$cam$path"
    }
  }
} finally {
  Remove-Item $netrc -Force -ErrorAction SilentlyContinue
}
