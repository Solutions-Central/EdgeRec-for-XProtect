param([string]$File, [switch]$Live)
# Validates an EdgeRec Axis segment file (or a captured live stream) and summarizes it.
$b = [System.IO.File]::ReadAllBytes($File)
if ($b.Length -lt 32) { "too short: $($b.Length) bytes"; return }
$magic = [System.Text.Encoding]::ASCII.GetString($b, 0, 4)
$codec = [BitConverter]::ToUInt32($b, 8); $w = [BitConverter]::ToUInt16($b, 12); $h = [BitConverter]::ToUInt16($b, 14)
$start = [BitConverter]::ToInt64($b, 16); $fps = [BitConverter]::ToUInt32($b, 24) / 1000.0
"header: magic=$magic codec=$codec ${w}x$h start_us=$start fps=$fps"
$off = 32; $n = 0; $keys = 0; $beats = 0; $first = $null; $last = $null; $prev = $null; $backwards = 0; $bad = $null; $firstKey = $null
$nalInfo = $null
while ($off + 16 -le $b.Length) {
  $ts = [BitConverter]::ToInt64($b, $off); $size = [BitConverter]::ToUInt32($b, $off + 8); $flags = [BitConverter]::ToUInt32($b, $off + 12)
  if ($off + 16 + $size -gt $b.Length) { $bad = "truncated record at offset $off"; break }
  if ($flags -band 2) { $beats++; $off += 16 + $size; continue }
  if ($n -eq 0) { $first = $ts; $firstKey = [bool]($flags -band 1)
    if ($codec -eq 1) {
      # list NAL unit types in the first access unit (Annex-B start codes)
      $types = @(); $p = $off + 16; $end = $off + 16 + $size
      for ($i = $p; $i -lt $end - 4; $i++) {
        if ($b[$i] -eq 0 -and $b[$i+1] -eq 0 -and $b[$i+2] -eq 1) { $types += ($b[$i+3] -band 0x1f); $i += 3 }
      }
      $nalInfo = "first access unit NAL types: " + ($types -join ',') + " (7=SPS 8=PPS 5=IDR 6=SEI 1=slice)"
    } else {
      $nalInfo = "first payload: " + [System.Text.Encoding]::UTF8.GetString($b, $off + 16, [Math]::Min($size, 300))
    }
  }
  if ($prev -ne $null -and $ts -lt $prev) { $backwards++ }
  if ($flags -band 1) { $keys++ }
  $prev = $ts; $last = $ts; $n++; $off += 16 + $size
}
"records=$n keyframes=$keys heartbeats=$beats first_is_key=$firstKey backwards_steps=$backwards"
if ($n -gt 1) { $dur = ($last - $first) / 1e6; "span={0:N3}s  avg interval={1:N1} ms  header start matches first record: {2}" -f $dur, ($dur * 1000 / ($n - 1)), ($Live -or $start -eq $first) }
if ($nalInfo) { $nalInfo }
if ($bad) { "PROBLEM: $bad" } elseif ($off -ne $b.Length -and -not $Live) { "PROBLEM: $($b.Length - $off) trailing bytes" } else { "structure OK ($($b.Length) bytes)" }
