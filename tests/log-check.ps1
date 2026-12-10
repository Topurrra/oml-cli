# Checks the usage log (project config usage.log, on by default; the file is %LOCALAPPDATA%\oml-cli\usage.jsonl) and `oml log summary`:
# nothing written with usage.log off, one line per command and per run step with it, no folder, token or argument contents in the
# file, the summary numbers, and a set OML_LOG is ignored. LOCALAPPDATA is redirected to a scratch folder so the file is this test's.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'log'
try {
function Require($condition, $message) { if (-not $condition) { throw $message } }
$dir = Join-Path $Tmp ('log-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $dir | Out-Null
$saved = @{}; foreach ($name in 'OML_LOG', 'OML_LOG_CHECK_TOKEN', 'LOCALAPPDATA') { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$localApp = Join-Path $dir 'localappdata'; New-Item -ItemType Directory -Force $localApp | Out-Null
$env:LOCALAPPDATA = $localApp
$default = Join-Path $localApp 'oml-cli\usage.jsonl'
function Lines($file) { if (Test-Path $file) { @(Get-Content $file | Where-Object { $_ } | ForEach-Object { $_ | ConvertFrom-Json }) } else { @() } }
# a project folder of its own: its config says usage.log, warm is off
$offDir = Join-Path $dir 'off'; New-Item -ItemType Directory -Force $offDir | Out-Null; Set-TestConfig $offDir @{ 'usage.log' = $false }
$logDir = Join-Path $dir 'on'; New-Item -ItemType Directory -Force $logDir | Out-Null; Set-TestConfig $logDir @{ 'usage.log' = $true }
try {
  $mod = Join-Path $dir 'LogApp.oml'
  Push-Location $offDir
  try {
    & $Oml new $mod --name LogApp --kind CrossDevice | Out-Null
    Require ($LASTEXITCODE -eq 0) 'log-check: could not build the test module'
  } finally { Pop-Location }

  # 1. usage.log off in the project config: nothing is written, whatever OML_LOG says. The scratch LOCALAPPDATA holds only this
  # test's file, so the file must not exist at all.
  Push-Location $offDir
  try {
    foreach ($ignored in @($null, '0', '1', (Join-Path $dir 'elsewhere.jsonl'))) {
      $env:OML_LOG = $ignored
      & $Oml version | Out-Null; & $Oml inspect $mod --own | Out-Null; & $Oml spec check (Join-Path $PSScriptRoot 'datamodel.json') | Out-Null
      Require (-not (Test-Path $default)) "log: usage.log off wrote the default file (OML_LOG='$ignored')"
      Require (-not (Test-Path (Join-Path $dir 'elsewhere.jsonl'))) 'log: OML_LOG=<path> was used as a log file'
    }
    # a config the command line turned off: oml config set usage.log off on a project that logged
    $turned = Join-Path $dir 'turned'; New-Item -ItemType Directory -Force $turned | Out-Null; Set-TestConfig $turned @{ 'usage.log' = $true }
    Push-Location $turned
    try {
      & $Oml config set usage.log off | Out-Null
      Require ($LASTEXITCODE -eq 0) 'log: oml config set usage.log off failed'
      $env:OML_LOG = $null
      Remove-Item $default -Force -ErrorAction SilentlyContinue
      & $Oml version | Out-Null; & $Oml inspect $mod --own | Out-Null
      Require (-not (Test-Path $default)) 'log: usage.log set off with oml config set still wrote a line'
    } finally { Pop-Location }
  } finally { Pop-Location }
  Write-Host 'ok   log: nothing is written with usage.log off (project config), whatever OML_LOG is'

  # 1b. A set OML_LOG is ignored, and oml config show says so.
  Push-Location $logDir
  try {
    $env:OML_LOG = '0'
    $show = & $Oml config show | ConvertFrom-Json
    Require ($LASTEXITCODE -eq 0 -and (@($show.ignoredVariables) -contains 'OML_LOG is set but ignored: use usage.log')) "log: config show lacks the ignored line for OML_LOG: $($show | ConvertTo-Json -Depth 5 -Compress)"
    # with the config on, OML_LOG=0 does not stop the line, and a path does not move it
    Remove-Item $default -Force -ErrorAction SilentlyContinue
    & $Oml version | Out-Null
    Require ((Lines $default).Count -eq 1) 'log: OML_LOG=0 stopped a logging project'
    $env:OML_LOG = Join-Path $dir 'moved.jsonl'
    & $Oml version | Out-Null
    Require ((Lines $default).Count -eq 2 -and -not (Test-Path (Join-Path $dir 'moved.jsonl'))) 'log: OML_LOG=<path> moved the log'
    $env:OML_LOG = $null
    $show2 = & $Oml config show | ConvertFrom-Json
    Require (-not (@($show2.ignoredVariables) -match 'OML_LOG')) 'log: config show names OML_LOG when it is not set'
  } finally { Pop-Location }
  Write-Host 'ok   log: OML_LOG is ignored and config show says so'

  # 2. One line per command, one per run step (the config of the project folder turns the log on).
  Remove-Item $default -Force -ErrorAction SilentlyContinue
  $log = $default
  $secretFolder = Join-Path $dir 'secret folder with spaces'
  $token = 'fake-token-' + [guid]::NewGuid().ToString('N')
  $env:OML_LOG_CHECK_TOKEN = $token
  Push-Location $logDir
  $version = & $Oml version
  & $Oml inspect $mod --own --only entities | Out-Null
  & $Oml describe $mod 'NoSuchThing' | Out-Null; Require ($LASTEXITCODE -eq 2) 'log-check: describe should fail'
  & $Oml inspect (Join-Path $secretFolder 'Missing.oml') | Out-Null
  & $Oml spec check (Join-Path $PSScriptRoot 'datamodel.json') | Out-Null
  & $Oml no-such-command | Out-Null; Require ($LASTEXITCODE -eq 2) 'log-check: an unknown command fails'
  & $Oml bogus-command 2>$null | Out-Null
  $steps = Join-Path $dir 'steps.json'
  Set-Content $steps (@{ steps = @(@('inspect', $mod, '--own'), @('install', 'a.oml', 'b.oml'), @('validate', $mod)) } | ConvertTo-Json -Depth 5 -Compress) -Encoding utf8
  & $Oml batch $steps --continue | Out-Null
  Pop-Location
  $rows = Lines $log
  # version, inspect, describe, inspect (missing), spec check, no-such-command, bogus-command, run + 3 steps = 11
  Require ($rows.Count -eq 11) "log: expected 11 lines, got $($rows.Count): $(($rows.cmd) -join ', ')"
  Require ((($rows.cmd) -join ',') -ceq 'version,inspect,describe,inspect,spec check,no-such-command,bogus-command,inspect,install,validate,batch') `
    "log: command names are $(($rows.cmd) -join ',')"
  foreach ($row in $rows) {
    Require ($row.ts -and $row.exit -ge 0 -and $row.ms -ge 0 -and $row.bytes -ge 0) "log: line shape: $($row | ConvertTo-Json -Compress)"
  }
  Require ($rows[0].exit -eq 0 -and -not $rows[0].error -and $rows[0].bytes -ge ([Text.Encoding]::UTF8.GetByteCount($version) - 2)) 'log: version line (exit, bytes)'
  Require ($rows[1].module -ceq 'LogApp.oml' -and $rows[1].bytes -ge 3) 'log: module file name and output size'
  Require ($rows[2].exit -eq 2 -and $rows[2].error -match 'NoSuchThing' -and $rows[2].error.Length -le 200) 'log: failure message'
  Require ($rows[3].error -ceq 'File not found: Missing.oml' -and $rows[3].module -ceq 'Missing.oml') "log: folders must be removed from messages: '$($rows[3].error)'"
  Require ($rows[5].exit -eq 2 -and $rows[5].error -match 'Unknown command') 'log: unknown command failure'
  Require ($rows[6].exit -eq 2 -and $rows[6].error) 'log: unknown command failure'
  Require (($rows[7..9] | Where-Object { $_.run -eq $true }).Count -eq 3 -and -not $rows[10].run) 'log: run steps are marked, the run line is not'
  Require ($rows[8].exit -eq 2 -and $rows[8].error -match 'not allowed') 'log: refused run step'
  Require (@(Get-Content $log | Where-Object { $_ -notmatch '"ts":"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z"' }).Count -eq 0) 'log: ts is not an ISO UTC time'
  Write-Host 'ok   log: one line per command and per run step, file name only, failure message'

  # 3. Nothing private in the file: no folder, no token, no environment value, no argument contents.
  $text = Get-Content $log -Raw
  foreach ($private in @($dir, $secretFolder, 'secret folder', $token, $env:USERPROFILE, $env:LOCALAPPDATA, 'datamodel.json')) {
    Require (-not $text.Contains($private)) "log: the file contains '$private'"
  }
  Write-Host 'ok   log: no folder, token, environment value or argument content in the file'

  # 4. A log folder that cannot be made never breaks the command: oml-cli under LOCALAPPDATA is a file here.
  $blocked = Join-Path $dir 'blocked'; New-Item -ItemType Directory -Force $blocked | Out-Null
  Set-Content (Join-Path $blocked 'oml-cli') 'x'
  $env:LOCALAPPDATA = $blocked
  Push-Location $logDir
  try { $v = & $Oml version | ConvertFrom-Json } finally { Pop-Location; $env:LOCALAPPDATA = $localApp }
  Require ($LASTEXITCODE -eq 0 -and $v.oml) 'log: an unusable log location broke the command'
  Write-Host 'ok   log: an unusable log location does not break the command'

  # 5. Summary (run from the folder whose log is off, so reading the log writes no line).
  Push-Location $offDir
  $summary = & $Oml log summary --file $log | ConvertFrom-Json
  Require ($LASTEXITCODE -eq 0 -and $summary.lines -eq 11) 'log summary: line count'
  $inspect = $summary.commands | Where-Object command -eq 'inspect'
  Require ($inspect.count -eq 3 -and $inspect.failures -eq 1 -and $inspect.medianMs -ge 0) 'log summary: inspect count, failures, median'
  Require ($inspect.topFailures[0].message -ceq 'File not found: Missing.oml' -and $inspect.topFailures[0].count -eq 1) 'log summary: top failure message'
  Require ($summary.commands[0].command -ceq 'inspect') 'log summary: most used command first'
  # Most common failures first, all of them (the summary never cuts a list: 7 different messages here).
  $many = Join-Path $dir 'many.jsonl'
  $generated = foreach ($i in 1..20) { $m = 'problem ' + [char](97 + ($i % 7)); '{"ts":"2026-01-01T00:00:00.000Z","cmd":"apply","exit":1,"ms":' + ($i * 10) + ',"bytes":5,"error":"' + $m + '"}' }
  $generated | Set-Content $many; 'not json' | Add-Content $many
  $s2 = & $Oml log summary --file $many | ConvertFrom-Json
  $apply = $s2.commands[0]
  Require ($apply.count -eq 20 -and $apply.failures -eq 20 -and $apply.medianMs -eq 105 -and $apply.topFailures.Count -eq 7 -and $apply.topFailures[0].count -eq 3 -and $apply.topFailures[6].count -eq 2) 'log summary: median of 20, all 7 failure messages, most common first'
  Require ($apply.topFailures[0].count -ge $apply.topFailures[4].count) 'log summary: failures are sorted by count'
  $missing = & $Oml log summary --file (Join-Path $dir 'none.jsonl'); Require ($LASTEXITCODE -eq 2 -and ($missing -join '') -match 'No usage log') 'log summary: missing file'
  Write-Host 'ok   log summary: count, failures, median, top 5 failures'

  # --hours: only recent lines, and per session oml's seconds vs the seconds between commands. One session of 3
  # commands (2 s, 3 s and a run of 5 s whose 4 s step is not counted twice) over 60 s; a 2-hour gap starts another;
  # a line from 3 days ago is left out.
  $timed = Join-Path $dir 'timed.jsonl'
  function At($minutesAgo, $cmd, $ms, $extra = '') { '{"ts":"' + [DateTime]::UtcNow.AddMinutes(-$minutesAgo).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") + '","cmd":"' + $cmd + '","exit":0,"ms":' + $ms + ',"bytes":1' + $extra + '}' }
  @((At 4320 'inspect' 9000), (At 181 'inspect' 2000), (At 180.5 'validate' 3000), (At 180.1 'inspect' 4000 ',"run":true'), (At 180 'batch' 5000), (At 10 'apply' 1000)) | Set-Content $timed
  $s3 = & $Oml log summary --hours 24 --file $timed | ConvertFrom-Json
  Require ($LASTEXITCODE -eq 0 -and $s3.lines -eq 5 -and $s3.hours -eq 24) "log summary --hours: lines $($s3.lines)"
  Require ($s3.sessions.Count -eq 2) "log summary --hours: $($s3.sessions.Count) sessions, expected 2"
  $first = $s3.sessions[0]
  Require ($first.commands -eq 3 -and $first.omlSeconds -eq 10 -and $first.wallSeconds -eq 62 -and $first.betweenCommandsSeconds -eq 52) "log summary --hours: first session $($first | ConvertTo-Json -Compress)"
  Require ($first.slowest[0] -ceq 'batch 1x 5s') "log summary --hours: slowest $($first.slowest -join '; ')"
  Require ($s3.commands[0].command -ceq 'batch' -and $s3.commands[0].totalSeconds -eq 5) 'log summary --hours: commands sorted by total seconds'
  & $Oml log summary --hours nope --file $timed | Out-Null; Require ($LASTEXITCODE -eq 2) 'log summary: --hours takes a number'
  Write-Host 'ok   log summary --hours: recent lines only, oml vs between-commands seconds per session'

  Pop-Location

  # 6. On by default: a project config that does not say usage.log, and one that says true, write the default file.
  $defDir = Join-Path $dir 'default'; New-Item -ItemType Directory -Force (Join-Path $defDir '.oml') | Out-Null
  [IO.File]::WriteAllText((Join-Path $defDir '.oml\oml-config.json'), '{ "performance.warm": false }', (New-Object Text.UTF8Encoding $false))
  Remove-Item $default -Force -ErrorAction SilentlyContinue
  foreach ($on in @($defDir, $logDir)) {
    $was = if (Test-Path $default) { (Get-Item $default).Length } else { 0 }
    Push-Location $on
    try { & $Oml version | Out-Null } finally { Pop-Location }
    $last = Get-Content $default -Tail 1 | ConvertFrom-Json
    Require ($last.cmd -ceq 'version' -and (Get-Item $default).Length -gt $was) "log: '$on' did not write the default file"
  }
  Write-Host 'ok   log: on by default (no key, true) to %LOCALAPPDATA%\oml-cli\usage.jsonl'

  # 7. At 20 MB the file moves to <file>.1 and a new one starts; one older file is kept.
  Remove-Item $default -Force -ErrorAction SilentlyContinue
  $f = [IO.File]::Open($default, 'Create', 'Write'); try { $f.SetLength(20MB) } finally { $f.Dispose() }
  Set-Content "$default.1" 'old'
  Push-Location $logDir
  try { & $Oml version | Out-Null } finally { Pop-Location }
  Require ((Get-Item "$default.1").Length -eq 20MB -and (Get-Item $default).Length -lt 1KB -and ((Get-Content $default -Tail 1 | ConvertFrom-Json).cmd -ceq 'version')) 'log: rotation at 20 MB'
  Write-Host 'ok   log: rotates at 20 MB to <file>.1'
} finally {
  foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}
} finally { Remove-TestWorkFolder $Tmp }
