# The commands.* switches of the project configuration cannot be got around: with each one off in a temp project, its
# command is refused (exit 2, {error, setting, next}) through the CLI, the CLI with --no-profile, oml batch, oml mcp (read,
# write and gated tools), oml code (the gated call comes back denied, not paused) and the dashboard (its server, pull and
# config endpoints); an agent-style `oml config set commands.<x> on` (or a preset that turns one on) is refused, also with
# OML_ASK=1, with a made-up --from-dashboard proof and from the Settings page of a dashboard an agent started; a profile
# that cannot be read refuses the gated commands; with commands.server on, `oml server modules` gets to its usual "no
# server" outcome. A person's own terminal and a dashboard a person started are not driven here (no terminal). No
# server, LifeTime or Service Studio is reached: the hosts are empty or a closed port. Throws on the first failure.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Tmp = New-TestFolder $Tmp 'gate'
$names = 'OML_LOG', 'OML_SERVER_USER_VARIABLES', 'OML_SERVER_HOST', 'OML_SERVER_USER', 'OML_SERVER_PASSWORD', 'OML_LIFETIME_HOST', 'OML_LIFETIME_TOKEN', 'OML_STUDIO_PORT', 'OML_ASK', 'OML_RECENT_PROJECTS'
$saved = @{}; foreach ($n in $names) { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
$mcp = $null; $dash = $null
Push-Location $Tmp
try {
  function Require($condition, $message) { if (-not $condition) { throw "gate: $message" } }
  $env:OML_LOG = '0'; $env:OML_SERVER_USER_VARIABLES = '0'; $env:OML_ASK = $null
  foreach ($n in 'OML_SERVER_HOST', 'OML_SERVER_USER', 'OML_SERVER_PASSWORD', 'OML_LIFETIME_HOST', 'OML_LIFETIME_TOKEN') { [Environment]::SetEnvironmentVariable($n, $null) }
  $env:OML_STUDIO_PORT = '9'   # a closed port: nothing reaches a real Service Studio
  $env:OML_RECENT_PROJECTS = Join-Path $Tmp 'recent.json'
  New-Item -ItemType Directory -Force (Join-Path $Tmp '.oml') | Out-Null
  Set-Content (Join-Path $Tmp '.oml\codemode.json') '{}' -Encoding utf8NoBOM
  $config = Join-Path $Tmp '.oml\oml-config.json'
  $keys = 'install', 'publish', 'references', 'pull', 'lifetime', 'studio', 'migrate', 'server'
  # Every commands.* off, written as a person would (the file itself), so no `config set` is needed to turn one on again.
  function Set-Commands([bool]$on, [string[]]$only = $keys) {
    $c = [ordered]@{}; foreach ($k in $keys) { $c[$k] = if ($only -contains $k) { $on } else { -not $on } }
    Set-Content $config (@{ commands = $c } | ConvertTo-Json -Depth 3) -Encoding utf8NoBOM
  }
  Set-Commands $false
  & $Oml new (Join-Path $Tmp 'M.oml') --name GateCheck --kind CrossDevice | Out-Null
  Require ($LASTEXITCODE -eq 0) 'oml new failed'

  # Each gated command line and the setting that must refuse it.
  $cases = @(
    @{ a = @('install', 'S.oml', 'M.oml'); s = 'commands.install' }, @{ a = @('publish', 'M.oml'); s = 'commands.publish' },
    @{ a = @('references', 'M'); s = 'commands.references' }, @{ a = @('pull', 'M', '--out', 'P.oml'); s = 'commands.pull' },
    @{ a = @('lifetime', 'environments'); s = 'commands.lifetime' }, @{ a = @('lt', 'apps'); s = 'commands.lifetime' },
    @{ a = @('check', '--team', 'T'); s = 'commands.lifetime' }, @{ a = @('architecture', '--team', 'T'); s = 'commands.lifetime' },
    @{ a = @('studio', 'tabs'); s = 'commands.studio' }, @{ a = @('migrate', 'plan', 'M.oml'); s = 'commands.migrate' },
    @{ a = @('server', 'modules'); s = 'commands.server' }, @{ a = @('review', '--server', 'M', '1', '2'); s = 'commands.server' })
  function Run([string[]]$a) {
    $all = & $Oml @a 2>&1; $exit = $LASTEXITCODE
    $o = (@($all | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) | Out-String)
    [pscustomobject]@{ Exit = $exit; Text = $o; Json = try { $o | ConvertFrom-Json } catch { $null } }
  }
  function Refused($json, [string]$setting) { $json.setting -eq $setting -and $json.error -match [regex]::Escape($setting) -and $json.error -match 'oml-config\.json' -and $json.next -match 'Only the user turns it on' }

  # 1. The CLI, with and without --no-profile.
  foreach ($c in $cases) {
    foreach ($extra in @(@(), @('--no-profile'))) {
      $r = Run ($c.a + $extra)
      Require ($r.Exit -eq 2 -and (Refused $r.Json $c.s)) "oml $($c.a + $extra -join ' '): exit $($r.Exit) $($r.Text)"
    }
  }
  Write-Host "ok   gate: $($cases.Count) commands refused by the CLI, with and without --no-profile"

  # 2. oml batch cannot carry a gated step: refused, nothing runs.
  Set-Content (Join-Path $Tmp 'steps.json') '{ "steps": [ ["inspect", "M.oml", "--own"], ["publish", "M.oml"] ] }' -Encoding utf8NoBOM
  $r = Run @('batch', 'steps.json')
  Require ($r.Exit -eq 2 -and $r.Json.results[1].exitCode -eq 2) "batch with publish: $($r.Text)"
  Write-Host 'ok   gate: oml batch refuses a gated step'

  # 3. oml mcp: each command through the tool that runs it; the refusal is the command's own (exit 2, the setting).
  $psi = [Diagnostics.ProcessStartInfo]::new($Oml)
  $psi.ArgumentList.Add('mcp'); $psi.UseShellExecute = $false; $psi.WorkingDirectory = $Tmp
  $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
  $mcp = [Diagnostics.Process]::Start($psi)
  $mcpErr = $mcp.StandardError.ReadToEndAsync()
  function Send($m) { $mcp.StandardInput.WriteLine(($m | ConvertTo-Json -Depth 10 -Compress)); $mcp.StandardInput.Flush() }
  function Receive {
    $task = $mcp.StandardOutput.ReadLineAsync()
    if (-not $task.Wait(180000)) { throw 'gate: no answer from oml mcp in 180 s' }
    if ($null -eq $task.Result) { throw "gate: oml mcp closed stdout; stderr: $($mcpErr.Result)" }
    $task.Result | ConvertFrom-Json
  }
  Send @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'gate-check'; version = '1' } } }
  $null = Receive
  $id = 10
  $tools = @{ 'studio' = 'read'; 'migrate' = 'write' }
  foreach ($c in $cases) {
    $tool = if ($tools.ContainsKey($c.a[0])) { $tools[$c.a[0]] } else { 'gated' }
    foreach ($extra in @(@(), @('--no-profile'))) {
      $id++
      Send @{ jsonrpc = '2.0'; id = $id; method = 'tools/call'; params = @{ name = $tool; arguments = @{ args = @($c.a + $extra) } } }
      $m = Receive
      $b = $m.result.content[0].text | ConvertFrom-Json
      Require ($m.id -eq $id -and $b.exit -eq 2 -and (Refused $b.output $c.s)) "mcp $tool $($c.a + $extra -join ' '): $($m.result.content[0].text)"
    }
  }
  $mcp.StandardInput.Close(); $null = $mcp.WaitForExit(30000); $mcp = $null
  Write-Host 'ok   gate: oml mcp refuses each command through its tool (read, write, gated), with and without --no-profile'

  # 4. oml code: a gated call comes back denied at once (the program completes; nothing waits for an approval), and a
  #    read call gets oml's own refusal.
  $python = $null
  foreach ($c in @(@('py', '-3'), @('python'), @('python3'))) {
    try { $answer = & $c[0] @($c | Select-Object -Skip 1) -I -c "import sys; print(sys.version_info >= (3, 9))" 2>$null; if ($LASTEXITCODE -eq 0 -and $answer -eq 'True') { $python = $c; break } } catch { }
  }
  if ($env:OML_PYTHON) { $python = @($env:OML_PYTHON) }
  if (-not $python) { Write-Host 'skip gate: oml code (no Python 3.9 or newer)' }
  else {
    New-Item -ItemType Directory -Force (Join-Path $Tmp '.oml\code') | Out-Null
    Set-Content (Join-Path $Tmp '.oml\code\gate.py') -Encoding utf8NoBOM -Value @'
out = {}
for name, args in [("publish", ["publish", "M.oml"]), ("lifetime", ["lifetime", "environments"]), ("server", ["server", "modules"]),
                   ("review", ["review", "--server", "M", "1", "2"]), ("team", ["check", "--team", "T"]), ("lt", ["lt", "apps"])]:
    r = call("oml.gated", {"args": args}, on_error="return")
    out[name] = str(r)
s = call("oml.read", {"args": ["studio", "tabs"]}, on_error="return")
out["studio"] = s
return out
'@
    $info = [Diagnostics.ProcessStartInfo]::new($Oml)
    foreach ($a in 'code', 'run', '--json', '-f', '.oml/code/gate.py') { $info.ArgumentList.Add($a) }
    $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true; $info.RedirectStandardInput = $true
    $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.WorkingDirectory = $Tmp
    $p = [Diagnostics.Process]::Start($info); $p.StandardInput.Close()
    $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit(240000)) { try { $p.Kill($true) } catch { }; throw 'gate: oml code run did not end in 240 s' }
    $p.WaitForExit()
    $r = $out.Result | ConvertFrom-Json -Depth 30
    Require ($p.ExitCode -eq 0 -and $r.status -eq 'completed' -and -not $r.pending) "oml code: exit $($p.ExitCode) $($out.Result) $($err.Result)"
    foreach ($n in 'publish', 'lifetime', 'server', 'review', 'team', 'lt') { Require ($r.result.$n -match 'denied') "oml code $n was not denied: $($r.result.$n)" }
    Require ($r.result.studio.exit -eq 2 -and (Refused $r.result.studio.output 'commands.studio')) "oml code studio: $($r.result.studio | ConvertTo-Json -Depth 6 -Compress)"
    $policy = (Get-Content (Join-Path $Tmp '.oml\codemode\config.json') -Raw | ConvertFrom-Json).policy
    Require (@($policy.deny | Where-Object { $_.tool -eq 'oml.gated' -and $_.args.'args.0' -eq 'install' }).Count -eq 1) "no deny rule for install: $($policy | ConvertTo-Json -Depth 6 -Compress)"
    Write-Host 'ok   gate: oml code denies the gated calls of turned-off commands (no pause) and oml refuses the read'
  }

  # 5. Only the user turns a command on: an agent-style config set (stdout is a pipe here), OML_ASK=1, a preset and a
  #    made-up dashboard proof are refused and change nothing; turning one off is allowed.
  $before = Get-Content $config -Raw
  $r = Run @('config', 'set', 'commands.publish', 'on')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'only the user' -and $r.Json.error -match 'commands\.publish') "agent set commands.publish on: $($r.Text)"
  $env:OML_ASK = '1'
  $r = Run @('config', 'set', 'commands.server', 'on')
  $env:OML_ASK = $null
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'only the user') "OML_ASK=1 set commands.server on: $($r.Text)"
  $r = Run @('config', 'preset', 'careful')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'only the user') "agent preset careful over turned-off commands: $($r.Text)"
  $r = Run @('config', 'set', 'commands.publish', 'on', '--from-dashboard', '00112233445566778899AABBCCDDEEFF')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'from-dashboard') "a made-up dashboard proof: $($r.Text)"
  Require ((Get-Content $config -Raw) -eq $before) 'a refused config change wrote the file'
  $r = Run @('config', 'preset', 'careful', '--dry-run')
  Require ($r.Exit -eq 0) "preset --dry-run is only a preview: $($r.Text)"
  Set-Commands $true
  $r = Run @('config', 'set', 'commands.publish', 'off')
  Require ($r.Exit -eq 0 -and (Get-Content $config -Raw | ConvertFrom-Json).commands.publish -eq $false) "turning commands.publish off: $($r.Text)"
  $r = Run @('config', 'set', 'commands.install', 'on')
  Require ($r.Exit -eq 0) "setting a command that is already on: $($r.Text)"
  Write-Host 'ok   gate: an agent cannot turn a command on (set, OML_ASK=1, preset, made-up proof); off and already-on are allowed'

  # 6. The dashboard: its server and pull endpoints are refused by the gates inside oml server and Core. This dashboard
  #    was started by a script (its output is a file), as an agent would start it, so its Settings page cannot turn a
  #    command on; turning one off still works.
  Set-Commands $false
  $env:OML_SERVER_HOST = '127.0.0.1:9'   # a closed port, should a gate ever let the call through
  $dashOut = Join-Path $Tmp 'dash.out'
  $dash = Start-Process -FilePath $Oml -ArgumentList 'dashboard', '--no-open' -WorkingDirectory $Tmp -RedirectStandardOutput $dashOut -RedirectStandardError "$dashOut.err" -PassThru -WindowStyle Hidden
  $env:OML_SERVER_HOST = $null
  $first = $null
  for ($i = 0; $i -lt 100 -and -not $first; $i++) {
    Start-Sleep -Milliseconds 200
    if (Test-Path $dashOut) { $line = Get-Content $dashOut -TotalCount 1 -ErrorAction SilentlyContinue; if ($line) { $first = $line | ConvertFrom-Json } }
    Require (-not $dash.HasExited) "oml dashboard ended early: $(Get-Content "$dashOut.err" -Raw -ErrorAction SilentlyContinue)"
  }
  Require $first 'oml dashboard printed no address'
  $url = [uri]$first.url
  $base = "http://127.0.0.1:$($url.Port)"
  $headers = @{ 'X-Oml-Key' = [Web.HttpUtility]::ParseQueryString($url.Query)['key'] }
  function Api([string]$Path, $Body) {
    if ($null -eq $Body) { return Invoke-RestMethod "$base/api/$Path" -Headers $headers }
    Invoke-RestMethod "$base/api/$Path" -Method Post -Headers $headers -ContentType 'application/json' -Body ($Body | ConvertTo-Json -Depth 6 -Compress)
  }
  $r = Api 'server/modules'
  Require ($r.code -eq 2 -and (Refused $r.output 'commands.server')) "dashboard server/modules: $($r | ConvertTo-Json -Depth 6 -Compress)"
  $r = Api 'pull' @{ module = 'M' }
  Require ($r.code -eq 2 -and (Refused $r.output 'commands.pull')) "dashboard pull (the gate inside Core): $($r | ConvertTo-Json -Depth 6 -Compress)"
  $before = Get-Content $config -Raw
  $r = Api 'config/set' @{ key = 'commands.publish'; value = 'on' }
  Require ($r.code -eq 2 -and ($r | ConvertTo-Json -Depth 6 -Compress) -match 'started themselves' -and (Get-Content $config -Raw) -eq $before) "a dashboard an agent started turned commands.publish on: $($r | ConvertTo-Json -Depth 6 -Compress)"
  Require ($r.cli -notmatch 'from-dashboard') "the page shows the dashboard's proof: $($r.cli)"
  $r = Api 'config/preset' @{ name = 'careful' }
  Require ($r.code -eq 2 -and (Get-Content $config -Raw) -eq $before) "a dashboard an agent started applied careful over turned-off commands: $($r | ConvertTo-Json -Depth 6 -Compress)"
  Set-Commands $true
  $r = Api 'config/set' @{ key = 'commands.publish'; value = 'off' }
  Require ($r.code -eq 0 -and (Get-Content $config -Raw | ConvertFrom-Json).commands.publish -eq $false) "dashboard config/set commands.publish off: $($r | ConvertTo-Json -Depth 6 -Compress)"
  $null = Api 'shutdown' @{}
  Require ($dash.WaitForExit(15000)) 'oml dashboard did not stop'
  $dash = $null
  Write-Host 'ok   gate: the dashboard refuses server and pull (gates inside oml server and Core); one an agent started cannot turn a command on'

  # 7. commands.server on: oml server goes on to its usual "no server" answer (no host set, no user variables).
  Set-Commands $true
  $r = Run @('server', 'modules')
  Require ($r.Exit -ne 0 -and $r.Json.error -and $r.Json.setting -ne 'commands.server' -and $r.Json.error -notmatch 'commands\.server') "server modules with commands.server on: $($r.Text)"
  Write-Host 'ok   gate: commands.server on lets oml server run (no host: its own message)'

  # 8. A profile that cannot be read never lets a gated command run: breaking the file is no way past a gate.
  Set-Content $config '{ broken' -Encoding utf8NoBOM
  foreach ($a in @(@('publish', 'M.oml'), @('server', 'modules', '--no-profile'))) {
    $r = Run $a
    Require ($r.Exit -eq 2 -and $r.Json.error -match 'cannot be read' -and $r.Json.setting -match '^commands\.') "oml $($a -join ' ') with a broken profile: $($r.Text)"
  }
  $r = Run @('config', 'show')
  Require ($null -eq $r.Json.setting) "config show (not a gated command) was refused by the gate: $($r.Text)"
  Write-Host 'ok   gate: a profile that cannot be read refuses the gated commands'
}
finally {
  if ($mcp) { try { $mcp.Kill($true) } catch { } }
  if ($dash -and -not $dash.HasExited) { try { $dash.Kill($true) } catch { } }
  Pop-Location
  foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Remove-TestFolder $Tmp
}
