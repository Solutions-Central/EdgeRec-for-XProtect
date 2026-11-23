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
