# oml doctor --install: the JSON shape, every check present with a status, detail and (when not ok) a fix, the time
# budget, and the missing-thing cases simulated with environment variables and scratch folders only (PATH, ProgramFiles,
# ProgramFiles(x86), USERPROFILE, APPDATA and LOCALAPPDATA): several oml.exe on PATH, no Python, no Service Studio
# (exit 1), the add-on files (only the studio folder next to oml.exe count), MCP configs with and without an oml MCP server (read only: the files stay as written).
# The real system is never changed. Throws on the first failure.
param([string]$Oml, [string]$Tmp, [ValidateSet('all', 'functional', 'timing')][string]$Parts = 'all')   # functional: no timing assertion; timing: they are enforced (the unit runs whole)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'doctor-install'
function Fail($m) { throw "doctor --install: $m" }
function Require($condition, $message) { if (-not $condition) { Fail $message } }
function Call([string[]]$a) {
  $out = & $Oml doctor @a 2>&1
  $text = ($out | ForEach-Object { "$_" }) -join "`n"
  $json = $null; try { $json = $text | ConvertFrom-Json } catch { }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $text; Json = $json }
}
function Check($r, [string]$name) { $r.Json.checks | Where-Object { $_.name -eq $name } }
$names = 'PATH', 'ProgramFiles', 'ProgramW6432', 'ProgramFiles(x86)', 'USERPROFILE', 'APPDATA', 'LOCALAPPDATA'
$saved = @{}; foreach ($n in $names) { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
Push-Location
try {
  $home1 = Join-Path $Tmp 'home'; $app = Join-Path $Tmp 'appdata'; $work = Join-Path $Tmp 'work'
  foreach ($d in $home1, $app, $work) { New-Item -ItemType Directory -Force $d | Out-Null }
  Set-Location $work
  Set-TestConfig $work   # this folder is its own project (the run config above it would be the project root otherwise)
  $env:USERPROFILE = $home1; $env:APPDATA = $app; $env:LOCALAPPDATA = Join-Path $Tmp 'localappdata'
  $expected = 'dotnet,omlOnPath,serviceStudio,studioAddon,python,mcpServer,mcpConfigCopilot,mcpConfigClaudeCode'

  # 1. This machine: the shape. Several checks may warn here; none of them may lack its fix.
  $r = Call '--install'
  Require ($r.Json -and $r.Json.mode -eq 'install') "no JSON: $($r.Text)"
  Require ((@($r.Json.checks | ForEach-Object { $_.name }) -join ',') -eq $expected) "check names or order: $(@($r.Json.checks | ForEach-Object { $_.name }) -join ',')"
  foreach ($c in $r.Json.checks) {
    Require ($c.status -in 'ok', 'warn', 'fail') "$($c.name) status '$($c.status)'"
    Require ([bool]$c.detail) "$($c.name) has no detail"
    Require ($c.ms -ge 0) "$($c.name) has no ms"
    if ($c.status -in 'warn', 'fail') { Require ([bool]$c.fix) "$($c.name) is $($c.status) without a fix" }
  }
  Require ($r.Json.ok -is [bool] -and $r.Exit -eq $(if ($r.Json.ok) { 0 } else { 1 })) "exit $($r.Exit) does not match ok=$($r.Json.ok)"
  Require ($Parts -eq 'functional' -or $r.Json.totalMs -lt 8000) "total $($r.Json.totalMs) ms is over the budget"
  Require ((Check $r 'mcpServer').status -eq 'ok' -and (Check $r 'mcpServer').detail -match 'read, write, gated') "oml mcp: $((Check $r 'mcpServer').detail)"
  Require ((Check $r 'dotnet').status -eq 'ok' -and (Check $r 'dotnet').detail -match '\.NET 1\d') "dotnet: $((Check $r 'dotnet').detail)"
  Write-Host "ok   doctor --install shape: 8 checks, detail and fix, exit code agrees with ok, total $($r.Json.totalMs) ms"

  # 2. A scratch PATH: none on it, one that is not this oml, then several.
  $a = Join-Path $Tmp 'binA'; $b = Join-Path $Tmp 'binB'; $none = Join-Path $Tmp 'empty'
  foreach ($d in $a, $b, $none) { New-Item -ItemType Directory -Force $d | Out-Null }
  Set-Content (Join-Path $a 'oml.exe') 'x'; Set-Content (Join-Path $b 'oml.exe') 'x'
  $env:PATH = $none
  $c = Check (Call '--install') 'omlOnPath'
  Require ($c.status -eq 'warn' -and $c.detail -match 'not on PATH' -and $c.fix -match 'PATH') "none on PATH: $($c | ConvertTo-Json -Compress)"
  $env:PATH = "$a;$b"
  $c = Check (Call '--install') 'omlOnPath'
  Require ($c.status -eq 'warn' -and $c.detail -match '2 oml.exe on PATH' -and $c.detail.IndexOf($a) -lt $c.detail.IndexOf($b) -and $c.fix -match 'Keep one') "several on PATH: $($c | ConvertTo-Json -Compress)"
  $env:PATH = $a
  $c = Check (Call '--install') 'omlOnPath'
  Require ($c.status -eq 'warn' -and $c.detail -match 'The oml on PATH is' -and $c.detail -match [regex]::Escape($a)) "another oml on PATH: $($c | ConvertTo-Json -Compress)"
  $env:PATH = (Split-Path $Oml) + ";$a"
  $c = Check (Call '--install') 'omlOnPath'
  Require ($c.status -eq 'warn' -and $c.detail -match '2 oml.exe') "this one first plus another: $($c | ConvertTo-Json -Compress)"
  $env:PATH = Split-Path $Oml
  $c = Check (Call '--install') 'omlOnPath'
  Require ($c.status -eq 'ok' -and $c.detail -match 'oml is on PATH') "only this one: $($c | ConvertTo-Json -Compress)"
  Write-Host 'ok   doctor --install PATH: none, one other, several (first wins), this one first, only this one'

  # 3. Python, Service Studio, add-on missing (fresh machine): each with its fix; Service Studio fails the run.
  # PATH holds only oml's folder (no python.exe, py.exe or python3.exe) and Program Files is an empty scratch folder.
  $env:PATH = Split-Path $Oml
  $noPrograms = (New-Item -ItemType Directory -Force (Join-Path $Tmp 'no-program-files')).FullName
  Set-ProgramFilesRoot $noPrograms
  $r = Call '--install'
  $c = Check $r 'python'
  Require ($c.status -eq 'warn' -and $c.detail -match 'py -3' -and $c.fix -match 'Python 3\.9') "no python: $($c | ConvertTo-Json -Compress)"
  $c = Check $r 'serviceStudio'
  Require ($c.status -eq 'fail' -and $c.fix -match 'Install Service Studio 11' -and $c.detail -match [regex]::Escape($noPrograms) -and $r.Exit -eq 1 -and -not $r.Json.ok) "no Service Studio: $($c | ConvertTo-Json -Compress) exit $($r.Exit)"
  # The add-on files are only the studio folder next to oml.exe (bin\studio of the release): ok when the build has both, else the warning.
  $c = Check $r 'studioAddon'
  $addinDir = Join-Path (Split-Path $Oml -Parent) 'studio'
  if ((Test-Path (Join-Path $addinDir 'ServiceStudioBridge.dll')) -and (Test-Path (Join-Path $addinDir 'ServiceStudioBridge.Hook.dll'))) {
    Require ($c.status -eq 'ok' -and $c.detail -match [regex]::Escape($addinDir)) "add-on files next to oml.exe were not ok: $($c | ConvertTo-Json -Compress)"
  } else {
    Require ($c.status -eq 'warn' -and $c.detail -match 'ServiceStudioBridge' -and $c.fix -match 'release zip') "no add-on files next to oml.exe: $($c | ConvertTo-Json -Compress)"
  }
  Write-Host 'ok   doctor --install: no Python (warn, install hint), no Service Studio (fail, exit 1), add-on files next to oml.exe ok or the warning'

  # 4. MCP configs: none, then with an oml MCP server (Copilot: VS Code user mcp.json with comments; Claude Code: .claude.json
  # with a project entry for this folder), then an oml MCP server whose command does not exist. The files stay as written.
  $r = Call '--install'
  foreach ($n in 'mcpConfigCopilot', 'mcpConfigClaudeCode') { $c = Check $r $n; Require ($c.status -eq 'warn' -and $c.fix -and $c.detail -match 'no oml MCP server|No ') "$n without config: $($c | ConvertTo-Json -Compress)" }
  Require ((Check $r 'mcpConfigClaudeCode').fix -match 'claude mcp add oml') 'Claude Code fix is not the claude mcp add command'
  Require ((Check $r 'mcpConfigCopilot').fix -match '"servers"') 'Copilot fix has no servers snippet'
  New-Item -ItemType Directory -Force (Join-Path $app 'Code\User') | Out-Null
  $copilot = Join-Path $app 'Code\User\mcp.json'
  $omlExe = $Oml.Replace('\', '\\')
  Set-Content $copilot "{`n  // my servers`n  `"servers`": { `"oml`": { `"type`": `"stdio`", `"command`": `"$omlExe`", `"args`": [`"mcp`"], }, `"other`": { `"command`": `"x`" } }`n}"
  $claudeJson = Join-Path $home1 '.claude.json'
  $folderKey = ($work).Replace('\', '\\')
  Set-Content $claudeJson "{ `"mcpServers`": { `"other`": { `"command`": `"x`" } }, `"projects`": { `"$folderKey`": { `"mcpServers`": { `"oml`": { `"command`": `"$omlExe`", `"args`": [`"mcp`"] } } }, `"C:\\elsewhere`": { `"mcpServers`": { `"oml2`": { `"command`": `"x`" } } } } }"
  $before = (Get-FileHash $copilot).Hash + (Get-FileHash $claudeJson).Hash
  $r = Call '--install'
  foreach ($n in 'mcpConfigCopilot', 'mcpConfigClaudeCode') { $c = Check $r $n; Require ($c.status -eq 'ok' -and $c.detail -match 'has an oml MCP server') "$n with config: $($c | ConvertTo-Json -Compress)" }
  Require ($before -eq ((Get-FileHash $copilot).Hash + (Get-FileHash $claudeJson).Hash)) 'doctor changed an MCP config file'
  Set-Content $copilot '{ "servers": { "oml": { "command": "C:\\no\\such\\oml.exe", "args": ["mcp"] } } }'
  $c = Check (Call '--install') 'mcpConfigCopilot'
  Require ($c.status -eq 'warn' -and $c.detail -match 'does not exist' -and $c.fix -match 'Change its command') "oml MCP server with a missing command: $($c | ConvertTo-Json -Compress)"
  Set-Content $copilot '{ "servers": { "other": {} } }'
  Set-Content $claudeJson '{ "projects": { "C:\\elsewhere": { "mcpServers": { "oml": { "command": "x" } } } } }'
  $r = Call '--install'
  Require ((Check $r 'mcpConfigCopilot').status -eq 'warn' -and (Check $r 'mcpConfigClaudeCode').status -eq 'warn') 'an oml MCP server of another project counted'
  Write-Host 'ok   doctor --install MCP configs: none (exact fix), Copilot with comments, Claude Code project entry, missing command, other project ignored, files untouched'

  # 5. Options.
  $r = Call '--install', '--selftest'
  Require ($r.Exit -eq 2) "--install --selftest: $($r.Text)"
  $r = Call '--install', '--text'
  Require ($r.Exit -in 0, 1 -and $r.Text -match '^\[(ok|warn|fail)\]') "--install --text: $($r.Text)"
  Write-Host 'ok   doctor --install options: --text, refuses --selftest'
}
finally {
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Pop-Location
  Remove-TestWorkFolder $Tmp
}
