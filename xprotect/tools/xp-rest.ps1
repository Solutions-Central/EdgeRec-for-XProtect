param(
  [string]$Action = 'drivers',     # drivers | hardware | camera | add
  [string]$Address = '',           # for add: camera address, e.g. http://10.0.2.11/
  [string]$Name = 'edgerec'        # for add: hardware name
)
# Runs ON the management server. Uses XProtect's documented REST API (API Gateway) with a Windows-credentials token.
# For 'add', the camera login is read from stdin as user:password (never printed).
$ErrorActionPreference = 'Stop'
$base = 'http://localhost'

function Get-Token {
  $body = 'grant_type=windows_credentials&client_id=GrantValidatorClient'
  $t = Invoke-RestMethod -Method Post -Uri "$base/IDP/connect/token" -Body $body -ContentType 'application/x-www-form-urlencoded' -UseDefaultCredentials
  return $t.access_token
}

$headers = @{ Authorization = 'Bearer ' + (Get-Token) }
function Api([string]$Method, [string]$Path, $Body = $null) {
  $req = @{ Method = $Method; Uri = "$base/API/rest/v1/$Path"; Headers = $headers; ContentType = 'application/json' }
  if ($null -ne $Body) { $req.Body = ($Body | ConvertTo-Json -Depth 8) }
  Invoke-RestMethod @req
}

$rs = (Api GET 'recordingServers').array | Select-Object -First 1
"recording server: $($rs.displayName) ($($rs.id))"

switch ($Action) {
  'drivers' {
    $drivers = (Api GET "recordingServers/$($rs.id)/hardwareDrivers").array
    "drivers: $($drivers.Count)"
    $drivers | Where-Object { $_.displayName -match 'edgerec|MIP' -or $_.driverType -match 'MIP' } |
      ForEach-Object { "  {0} | number {1} | group {2} | id {3}" -f $_.displayName, $_.number, $_.groupName, $_.id }
  }
  'hardware' {
    (Api GET "recordingServers/$($rs.id)/hardware").array | ForEach-Object {
      "  {0} | {1} | enabled {2} | driver {3} | id {4}" -f $_.displayName, $_.address, $_.enabled, $_.hardwareDriverPath.id, $_.id }
  }
  'get' {
    # Address = REST path under /API/rest/v1/, e.g. cameras/<id>
    $r = Api GET $Address
    $json = $r | ConvertTo-Json -Depth 6
    if ($json.Length -gt 6000) { $json.Substring(0, 6000) + "`n..." } else { $json }
  }
  'getfull' {
    # Like get, without truncation.
    Api GET $Address | ConvertTo-Json -Depth 8
  }
  'nomotion' {
    # Address = camera id. Turns off the recording server's own motion detection for that camera.
    Api PATCH "motionDetections/$Address" @{ enabled = $false } | Out-Null
    "motion detection on camera $Address enabled = " + (Api GET "motionDetections/$Address").data.enabled
  }
  'delete' {
    # Address = REST path, e.g. hardware/<id>
    Api DELETE $Address | Out-Null
    "deleted $Address"
  }
  'setup' {
    # Address = hardware id. Enables it and sets the edgerec layout: video stays on the camera (edge playback,
    # no recording on the recording server); metadata is also recorded centrally for metadata search.
    Api PATCH "hardware/$Address" @{ enabled = $true } | Out-Null
    # Lists leave out disabled devices unless asked with ?disabled, and newly added devices start disabled.
    $ofHardware = { param($kind) @((Api GET "hardware/$Address/$($kind)?disabled").array) }
    foreach ($c in (& $ofHardware 'cameras')) {
      if (-not $c) { continue }
      Api PATCH "cameras/$($c.id)" @{ enabled = $true; edgeStorageEnabled = $true; edgeStoragePlaybackEnabled = $true; recordingEnabled = $false } | Out-Null
      # The camera's own analytics find people and vehicles; the recording server's motion detection would only cost CPU.
      Api PATCH "motionDetections/$($c.id)" @{ enabled = $false } | Out-Null
      "camera   $($c.id)  $($c.displayName)  (server motion detection off)"
    }
    foreach ($m in (& $ofHardware 'metadata')) {
      if (-not $m) { continue }
      Api PATCH "metadata/$($m.id)" @{ enabled = $true; edgeStorageEnabled = $true; edgeStoragePlaybackEnabled = $true; recordingEnabled = $true } | Out-Null
      "metadata $($m.id)  $($m.displayName)"
    }
  }
  'tasks' {
    # Address = REST path of an object, e.g. hardware/<id>. Lists the tasks it supports.
    $r = Api GET "$($Address)?tasks"
    ($r.array | ForEach-Object { "  {0} ({1})" -f $_.id, $_.displayName }) -join "`n"
  }
  'task' {
    # Address = "<path>|<taskId>" with ~ instead of | when called through cmd.exe. Runs it and waits.
    # A JSON body may come on stdin (the task's parameters); without one the API answers with the parameter template.
    $path, $taskName = ($Address -replace '~', '|').Split('|', 2)
    $bodyText = if ([Console]::IsInputRedirected) { [Console]::In.ReadToEnd() -replace '^[^\x21-\x7E]+', '' } else { '' }
    $r = if ($bodyText.Trim()) { Api POST "$($path)?task=$taskName" ($bodyText | ConvertFrom-Json) } else { Api POST "$($path)?task=$taskName" }
    $id = $r.result.path.id
    if (-not $id) { $r | ConvertTo-Json -Depth 6; break }
    for ($i = 0; $i -lt 90; $i++) {
      Start-Sleep -Seconds 2
      $t = (Api GET "tasks/$id").data
      if ($t.state -match 'Success|Error|Fail') { break }
    }
    $t | ConvertTo-Json -Depth 6
  }
  'patch' {
    # Address = REST path; the JSON body comes on stdin. Prints the fields that were sent, as now stored.
    $json = [Console]::In.ReadToEnd() -replace '^[^\x21-\x7E]+', ''
    $body = $json | ConvertFrom-Json
    Api PATCH $Address $body | Out-Null
    $now = (Api GET $Address).data
    foreach ($p in $body.PSObject.Properties) { "  {0} = {1}" -f $p.Name, ($now.($p.Name) | ConvertTo-Json -Compress) }
  }
  'enable' {
    # Address = hardware id. Enables the hardware and all its cameras and metadata devices.
    Api PATCH "hardware/$Address" @{ enabled = $true } | Out-Null
    "hardware enabled"
    foreach ($kind in 'cameras', 'metadata') {
      foreach ($d in @((Api GET "hardware/$Address/$kind").array)) {
        if ($d) { Api PATCH "$kind/$($d.id)" @{ enabled = $true } | Out-Null; "  enabled $kind $($d.displayName)" }
      }
    }
  }
  'inspect' {
    # Address = hardware id. Shows its devices and every camera field about recording, edge storage or playback.
    $hw = (Api GET "hardware/$Address").data
    "hardware: $($hw.displayName) | $($hw.address) | enabled $($hw.enabled) | model $($hw.model)"
    foreach ($kind in 'cameras', 'metadata') {
      $list = Api GET "hardware/$Address/$kind"
      "  $kind -> " + (($list | ConvertTo-Json -Depth 2 -Compress) -replace '(.{300}).+', '$1...')
      foreach ($d in @($list.array)) {
        if (-not $d) { continue }
        "  {0}: {1} | enabled {2} | id {3}" -f $kind, $d.displayName, $d.enabled, $d.id
        if ($kind -eq 'cameras') {
          $d.PSObject.Properties | Where-Object { $_.Name -match 'edge|record|remote|playback|retriev|prebuffer|motion' } |
            ForEach-Object { "      {0} = {1}" -f $_.Name, ($_.Value | ConvertTo-Json -Compress -Depth 3) }
        }
      }
    }
  }
  'add' {
    $login = [Console]::In.ReadLine() -replace '^[^\x21-\x7E]+', ''   # drop a byte-order mark in whatever form it was decoded
    $user, $pass = $login.Split(':', 2)
    $driver = (Api GET "recordingServers/$($rs.id)/hardwareDrivers").array | Where-Object { $_.displayName -match 'edgerec' } | Select-Object -First 1
    if (-not $driver) { throw 'edgerec driver not registered on this recording server' }
    $body = @{ hardwareAddress = $Address; hardwareDriverPath = @{ type = 'hardwareDrivers'; id = $driver.id }; userName = $user; password = $pass; hardwareName = $Name }
    $task = Api POST "recordingServers/$($rs.id)?task=AddHardware" $body
    $taskId = $task.result.path.id
    if (-not $taskId) { $taskId = $task.data.path.id }
    "task: $taskId"
    for ($i = 0; $i -lt 60; $i++) {
      Start-Sleep -Seconds 2
      $t = (Api GET "tasks/$taskId").data
      if ($t.state -match 'Success|Error|Fail' -or $t.progress -ge 100) { break }
    }
    $t | ConvertTo-Json -Depth 6
  }
}
