param([string[]]$Paths, [string]$OutFile)
# GET camera URLs with digest auth. Credentials come from ~/.axis/p3267.txt via a temporary netrc; never printed.
$cam = '10.0.2.11'
$line = (Get-Content "$env:USERPROFILE\.axis\p3267.txt" -TotalCount 1).Trim()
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
