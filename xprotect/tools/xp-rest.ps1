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
  'ondemand' {
    # Live feed on demand for every edgerec camera (no arguments):
    # - group "edgerec cameras" holds them;
    # - the Default Start Feed Rule keeps every OTHER camera's feed running (explicit list; re-run after adding cameras);
    # - rule "edgerec: Live feed on demand" starts a feed when a client asks for live and stops it 10 s after the last leaves.
    $edgerecDriver = '7c3f0b9e-4a21-4d6b-9e57-2f8a1c6d0e41'
    $defaultRule = 'e34e9353-e6f5-43ff-8e8f-d4a558159b2b'
    $edgerec = @(); $others = @()
    foreach ($hw in @((Api GET 'hardware?disabled').array)) {
      foreach ($c in @((Api GET "hardware/$($hw.id)/cameras?disabled").array)) {
        if (-not $c) { continue }
        if ($hw.hardwareDriverPath.id -eq $edgerecDriver) { $edgerec += $c } else { $others += $c }
      }
    }
    "edgerec cameras: $($edgerec.Count), other cameras: $($others.Count)"

    $group = @((Api GET 'cameraGroups').array) | Where-Object { $_.displayName -eq 'edgerec cameras' } | Select-Object -First 1
    if (-not $group) {
      $r = Api POST 'cameraGroups' @{ name = 'edgerec cameras'; description = 'Cameras that record to their own SD card with edgerec. Live feed on demand.' }
      $gid = if ($r.result.id) { $r.result.id } elseif ($r.data.id) { $r.data.id } else { $r.result.path.id }
      "created group $gid"
    } else { $gid = $group.id; "group exists: $gid" }
    $members = @((Api GET "cameraGroups/$gid/cameras").array | ForEach-Object { $_.id })
    foreach ($c in $edgerec) {
      if ($members -contains $c.id) { continue }
      Api POST "cameraGroups/$gid/cameras" @{ itemSelection = @{ type = 'cameras'; id = $c.id } } | Out-Null
      "  added $($c.displayName)"
    }

    $rule = (Api GET "rules/$defaultRule").data
    $backup = 'C:\rsre\backup-default-start-feed-rule.json'
    if (-not (Test-Path $backup)) { $rule | ConvertTo-Json -Depth 8 | Set-Content -Path $backup -Encoding UTF8; "saved original rule to $backup" }
    $targets = @($others | ForEach-Object { @{ type = 'cameras'; id = $_.id } })
    Api PATCH "rules/$defaultRule" @{ 'start.StartFeed.DeviceIds' = $targets } | Out-Null
    "Default Start Feed Rule now targets $(@((Api GET "rules/$defaultRule").data.'start.StartFeed.DeviceIds').Count) camera(s), none of them edgerec"

    $name = 'edgerec: Live feed on demand'
    $existing = @((Api GET 'rules').array) | Where-Object { $_.displayName -eq $name } | Select-Object -First 1
    $body = [ordered]@{
      name = $name; description = 'Starts an edgerec camera''s live feed when a client asks for live video and stops it 10 s after the last client leaves. Recordings stay on the camera''s SD card.'
      enabled = $true
      startRuleType = 'Event'; startEventGroup = 'DevicePredefined'; startEventType = 'eeda47ff-4f3d-459e-8143-69896c7c74ad'
      startEventSources = @(@{ type = 'cameraGroups'; id = $gid })
      stopRuleType = 'Event'; stopEventGroup = 'DevicePredefined'; stopEventType = '66bdd008-b856-44b6-b385-b1f6c3f76f1b'
      stopEventSources = @(@{ type = 'cameraGroups'; id = $gid })
      always = $false; withinTimeProfile = $false; outsideTimeProfile = $false; timeOfDayBetween = $false; daysOfWeek = $false
      withinWindow = $false; failoverActive = $false; failoverInactive = $false
      startActions = 'StartFeed'; 'start.StartFeed.DeviceIds' = @(@{ type = 'cameras'; id = '11111111-1111-1111-1111-111111111111' })
      stopActions = 'StopFeed'; 'stop.StopFeed.Delay' = 10
    }
    if ($existing) { Api PATCH "rules/$($existing.id)" $body | Out-Null; "updated rule $($existing.id)" }
    else { $r = Api POST 'rules' $body; "created rule: " + ($r | ConvertTo-Json -Depth 4 -Compress) }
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
      # Video stays on the camera: no recording here, no automatic retrieval; playback reads the SD card directly.
      # (Recordings can still be retrieved by hand from Smart Client.)
      Api PATCH "cameras/$($c.id)" @{ enabled = $true; edgeStorageEnabled = $false; edgeStoragePlaybackEnabled = $true; recordingEnabled = $false } | Out-Null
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
