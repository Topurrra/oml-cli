param([string]$Oml, [string]$Tmp)
# oml's Service Studio MCP client against a local mock (tests/studio-mock.ps1), never a real Service Studio:
# an early contract 1 build (listApps) and a newer one (listOpenModules, searchApps, openModule, "MCP contract 2").
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'studio'
function Assert($ok, $what) { if (-not $ok) { throw $what } }
$savedPort = $env:OML_STUDIO_PORT
# The agent and CI variables (Prompt.AgentVariables) are cleared for the launch part: a console counts only without them.
$launchNames = 'OML_ASK', 'OML_GATED_APPROVED', 'OML_STUDIO_OPEN_WITH', 'OML_STUDIO_OPEN_WAIT', 'OML_STUDIO_LAUNCH_LOCK', 'OML_WARM', 'OML_SERVICE_STUDIO',
  'OML_SESSION', 'CLAUDE_SESSION_ID', 'CLAUDE_CODE_SESSION_ID', 'CODEX_SESSION_ID', 'CLAUDECODE', 'QWEN_CODE', 'GEMINI_CLI', 'CI', 'GITHUB_ACTIONS'
$launchSaved = @{}; foreach ($n in $launchNames) { $launchSaved[$n] = [Environment]::GetEnvironmentVariable($n) }
$job = $null; $tokens = @()
try {
  $readyFile = Join-Path $Tmp 'ready.txt'; $problems = Join-Path $Tmp 'problems.txt'; $calls = Join-Path $Tmp 'calls.txt'
  # Two free ports in a row, then the mock on them (the helper tries other ports when one is taken).
  $started = Start-OnFreePorts 'Studio mock' -Count 2 -Start { param($port)
    Set-Content $calls ''
    Remove-Item $readyFile -ErrorAction SilentlyContinue
    Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-mock.ps1') -ArgumentList $port, $readyFile, $problems, $calls
  } -Ready { Test-Path $readyFile }
  $port = $started.Port; $job = $started.Handle
  $tokenDir = Join-Path ([IO.Path]::GetTempPath()) 'oml-cli'
  $tokens = @((Join-Path $tokenDir "studio-token-$port"), (Join-Path $tokenDir "studio-token-$($port + 1)"))
  $tokens | ForEach-Object { Remove-Item $_ -ErrorAction SilentlyContinue }

  function Run([int]$offset, [string[]]$a) {
    $env:OML_STUDIO_PORT = "$($port + $offset)"
    $out = & $Oml @a 2>&1 | Out-String
    $json = $null; try { $json = ($out -split "`n" | Where-Object { $_.TrimStart().StartsWith('{') } | Select-Object -Last 1) | ConvertFrom-Json } catch { }
    [pscustomobject]@{ Exit = $LASTEXITCODE; Out = $out; Json = $json }
  }
  function Calls([int]$offset) { @(Get-Content $calls | Where-Object { $_ -like "$offset *" } | ForEach-Object { $_.Split(' ')[1] }) }

  # 1. Early build: listApps, no contract line, cannot open.
  $r = Run 0 @('studio')
  Assert ($r.Exit -eq 0 -and $r.Json.apps.Count -eq 2 -and $r.Json.apps[0].name -eq 'Orders' -and $r.Json.canOpen -eq $false -and $null -eq $r.Json.server) "studio on an early build: $($r.Out)"
  Assert ((Calls 0) -contains 'listApps') "early build: listApps was not called: $(Calls 0)"
  Write-Host "ok   studio: an early build lists open modules with listApps"
  $r = Run 0 @('studio', 'open', 'Shop')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'openModule' -and $r.Out -match '11\.55\.99\.65452 or later' -and $r.Out -match 'Open from Environment' -and $r.Out -match 'oml pull Shop') "studio open on an early build: $($r.Out)"
  Write-Host "ok   studio open: an early build refuses with the manual step"
  $r = Run 0 @('query', 'Orders', 'Root { Name }', '--live')
  Assert ($r.Exit -eq 0 -and $r.Out -match 'Orders') "query --live on an early build: $($r.Out)"
  Write-Host "ok   query --live: works on an early build"

  # 2. Newer build: listOpenModules only; listApps is an unknown tool there.
  $r = Run 1 @('studio')
  Assert ($r.Exit -eq 0 -and $r.Json.apps.Count -eq 2 -and $r.Json.apps[0].tabId -eq 't-1' -and $r.Json.canOpen -eq $true -and $r.Json.server -match 'MCP contract 2') "studio on a newer build: $($r.Out)"
  Assert ((Calls 1) -notcontains 'listApps' -and (Calls 1) -contains 'listOpenModules') "newer build: wrong list tool: $(Calls 1)"
  Write-Host "ok   studio: a newer build lists open modules with listOpenModules and shows its contract line"
  $r = Run 1 @('query', 'Orders', 'Root { Name }', '--live')
  Assert ($r.Exit -eq 0 -and $r.Out -match 'Orders') "query --live on a newer build: $($r.Out)"
  $r = Run 1 @('query', 'Shop', 'Root { Name }', '--live')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'not open') "query --live of a closed module: $($r.Out)"
  Write-Host "ok   query --live: checks the open modules through listOpenModules"

  # 3. studio open through searchApps + openModule.
  $r = Run 1 @('studio', 'open', 'Orders')
  Assert ($r.Exit -eq 0 -and $r.Json.status -eq 'alreadyOpen' -and $r.Json.tabIds[0] -eq 't-1') "studio open of an open module: $($r.Out)"
  $r = Run 1 @('studio', 'open', 'Nope')
  Assert ($r.Exit -eq 2 -and $r.Out -match "No module named 'Nope'" -and $r.Out -match 'Close names') "studio open of an unknown module: $($r.Out)"
  $r = Run 1 @('studio', 'open', 'Twin')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'Several modules') "studio open of an ambiguous name: $($r.Out)"
  $r = Run 1 @('studio', 'open', 'Shop', '--environment', 'other.example.com')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'NOT_LOGGED_IN') "studio open on another environment: $($r.Out)"
  Assert (@(Calls 1 | Where-Object { $_ -eq 'openModule' }).Count -eq 0) "openModule was called before a single match: $(Calls 1)"
  $r = Run 1 @('studio', 'open', 'shop')
  Assert ($r.Exit -eq 0 -and $r.Json.status -eq 'opened' -and $r.Json.tabId -eq 't-2' -and $r.Json.module -eq 'Shop' -and $r.Json.application -eq 'Shop App') "studio open: $($r.Out)"
  Assert (@(Calls 1 | Where-Object { $_ -eq 'openModule' }).Count -eq 2) "studio open did not call openModule again while it was opening: $(Calls 1)"
  $r = Run 1 @('studio')
  Assert (@($r.Json.apps | Where-Object { $_.name -eq 'Shop' -and $_.isOpen }).Count -eq 1) "the opened module is not listed: $($r.Out)"
  Write-Host "ok   studio open: finds the module, waits while Studio opens it, refuses unknown and ambiguous names"

  # 4. oml never opens Service Studio in bulk or without a person (the incident of 46 windows), StudioLaunch's three rules:
  #    a person is likely present (a console with no agent or CI variable; --ask and OML_ASK never count; or the approved
  #    gated call of an oml mcp that an MCP client started, not a shell), one launch at a time on this machine, and at most
  #    3 launches in 10 minutes. The launcher is a fake (OML_STUDIO_OPEN_WITH, a .cmd that writes the file it was given): no
  #    real Service Studio is ever started, and the lock and the launch record are private to this test (%TEMP%\oml-cli),
  #    so the person's own record (%ProgramData%\oml-cli) is never touched.
  $omlFile = Join-Path $Fixtures 'r0.oml'
  Require-TestFile $omlFile
  $launcher = Join-Path $Tmp 'fake-open.cmd'; $launched = Join-Path $Tmp 'launched.txt'
  Set-Content -LiteralPath $launcher -Value "@echo %~1>>`"$launched`"" -Encoding ascii
  function Launches { if (Test-Path -LiteralPath $launched) { @(Get-Content -LiteralPath $launched | ForEach-Object { $_.Trim() } | Where-Object { $_ }) } else { @() } }
  foreach ($n in $launchNames) { Remove-Item -LiteralPath "Env:$n" -ErrorAction SilentlyContinue }
  $launchLock = [guid]::NewGuid().ToString('N')
  $env:OML_WARM = '0'; $env:OML_STUDIO_OPEN_WITH = $launcher; $env:OML_STUDIO_OPEN_WAIT = '4'; $env:OML_STUDIO_LAUNCH_LOCK = $launchLock
  $testRecord = Join-Path ([IO.Path]::GetTempPath()) "oml-cli\oml-studio-launch-$launchLock.txt"
  $realRecord = Join-Path $env:ProgramData 'oml-cli\oml-studio-launch.txt'
  $realBefore = if (Test-Path -LiteralPath $realRecord) { Get-Content -Raw -LiteralPath $realRecord } else { $null }
  # A person at a console: oml in a hidden console window of its own (stdin and stdout are that console, not redirected), no
  # agent or CI variable. Its output stays in that window, so the answer is read from the usage log line it writes.
  function Console-Run([string[]]$a, [int]$offset = 1) {
    $log = Join-Path $Tmp ('console-' + [guid]::NewGuid().ToString('N') + '.jsonl')
    $previous = $env:OML_LOG, $env:OML_OUTPUT
    $env:OML_LOG = $log; $env:OML_OUTPUT = 'json'; $env:OML_STUDIO_PORT = "$($port + $offset)"
    try { $p = Start-Process -FilePath $Oml -ArgumentList ($a | ForEach-Object { "`"$_`"" }) -WindowStyle Hidden -PassThru -WorkingDirectory (Get-Location).Path }
    finally { $env:OML_LOG = $previous[0]; $env:OML_OUTPUT = $previous[1] }
    $null = $p.Handle
    [pscustomobject]@{ Process = $p; Log = $log }
  }
  function Console-Result($started, [int]$seconds = 90) {
    if (-not $started.Process.WaitForExit($seconds * 1000)) { Stop-Process -Id $started.Process.Id -Force -ErrorAction SilentlyContinue; throw "a console oml did not end in $seconds s" }
    $line = if (Test-Path -LiteralPath $started.Log) { Get-Content -LiteralPath $started.Log | Select-Object -Last 1 | ConvertFrom-Json } else { $null }
    [pscustomobject]@{ Exit = $started.Process.ExitCode; Error = "$($line.error)" }
  }

  # An agent (stdout is a pipe, no approval): publish and references of a file refuse, nothing is launched.
  foreach ($verb in 'publish', 'references') {
    $r = Run 1 @($verb, $omlFile)
    Assert ($r.Exit -eq 2 -and $r.Out -match 'in Service Studio yourself, then run with the module name' -and $r.Out -match [regex]::Escape('r0.oml')) "$verb of a file without a person: $($r.Out)"
    # The refusal names the person's terminal and oml mcp's gated tool, never --ask (an agent would add it).
    Assert ($r.Out -notmatch '--ask' -and $r.Out -match 'their own terminal' -and $r.Out -match "oml mcp's gated tool") "$verb refusal text: $($r.Out)"
  }
  Assert (@(Launches).Count -eq 0) "an agent's call launched Service Studio: $(Launches)"
  # The same call with a module name launches nothing either: a closed module is a plain refusal.
  $r = Run 1 @('publish', 'Reg')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'not open') "publish of a closed module name: $($r.Out)"
  Assert (@(Launches).Count -eq 0) "a module name launched Service Studio: $(Launches)"
  Write-Host 'ok   studio launch: an agent context is refused (publish and references of a .oml file), nothing launched'
  # --ask (the flag or OML_ASK) is no person, with no agent variable as with one (the gates' rule, ProjectConfig.PersonAtTerminal):
  # an agent whose shell sets none of the variables would otherwise pass by adding --ask.
  foreach ($agent in '', 'CLAUDECODE', 'CI') {
    if ($agent) { Set-Item -LiteralPath "Env:$agent" -Value '1' }
    $r = Run 1 @('publish', $omlFile, '--ask')
    Assert ($r.Exit -eq 2 -and $r.Out -match 'in Service Studio yourself') "publish --ask (agent variable: '$agent'): $($r.Out)"
    $env:OML_ASK = '1'
    $r = Run 1 @('references', $omlFile)
    Assert ($r.Exit -eq 2 -and $r.Out -match 'in Service Studio yourself') "references with OML_ASK (agent variable: '$agent'): $($r.Out)"
    Remove-Item Env:OML_ASK; if ($agent) { Remove-Item -LiteralPath "Env:$agent" }
  }
  # OML_GATED_APPROVED set by the caller is no approval: it counts only in the child oml mcp started itself.
  $env:OML_GATED_APPROVED = '1'
  foreach ($verb in 'publish', 'references') {
    $r = Run 1 @($verb, $omlFile)
    Assert ($r.Exit -eq 2 -and $r.Out -match 'in Service Studio yourself') "$verb with a self-set OML_GATED_APPROVED: $($r.Out)"
  }
  Remove-Item Env:OML_GATED_APPROVED
  Assert (@(Launches).Count -eq 0) "--ask, OML_ASK or a self-set approval launched Service Studio: $(Launches)"
  Write-Host 'ok   studio launch: --ask and OML_ASK (with or without an agent or CI variable) and OML_GATED_APPROVED set by the caller are refused; nothing launched'

  # An oml mcp that a shell started (this test's pwsh, as an agent's shell would) is no MCP client: its gated call is refused
  # with that reason, also when it is approved, and nothing is launched. An agent variable around the server changes nothing.
  $env:CLAUDECODE = '1'; $env:OML_STUDIO_PORT = "$($port + 1)"
  $psi = [Diagnostics.ProcessStartInfo]::new($Oml)
  $psi.ArgumentList.Add('mcp')
  $psi.UseShellExecute = $false
  $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
  $psi.WorkingDirectory = (Get-Location).Path
  $mcp = [Diagnostics.Process]::Start($psi)
  try {
    $mcpErr = $mcp.StandardError.ReadToEndAsync()
    function McpAsk($id, $method, $params) {
      $mcp.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $id; method = $method; params = $params } | ConvertTo-Json -Depth 10 -Compress)); $mcp.StandardInput.Flush()
      $task = $mcp.StandardOutput.ReadLineAsync()
      if (-not $task.Wait(120000)) { throw 'no answer from oml mcp in 120 s' }
      if ($null -eq $task.Result) { throw "oml mcp closed stdout; stderr: $($mcpErr.Result)" }
      $task.Result | ConvertFrom-Json
    }
    $m = McpAsk 1 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'studio-check'; version = '1' } }
    Assert ($m.id -eq 1) "oml mcp initialize: $($m | ConvertTo-Json -Depth 5 -Compress)"
    $m = McpAsk 2 'tools/call' @{ name = 'gated'; arguments = @{ args = @('references', $omlFile) } }
    $text = $m.result.content[0].text
    Assert ($m.id -eq 2 -and $text -match 'oml mcp was started by (pwsh|powershell)\.exe, a shell, not by an MCP client' -and $text -match 'in Service Studio yourself') "gated call of an oml mcp a shell started: $text"
    Assert (@(Launches).Count -eq 0) "the gated call of an oml mcp a shell started launched Service Studio: $(Launches)"
  } finally {
    try { $mcp.StandardInput.Close() } catch { }
    if (-not $mcp.WaitForExit(30000)) { Stop-Process -Id $mcp.Id -Force -ErrorAction SilentlyContinue }
  }
  Write-Host 'ok   studio launch: the gated call of an oml mcp that a shell started is refused with that reason; nothing launched'

  # The approved gated call of an oml mcp a program that is not a shell started (an MCP client; here Python) launches: oml mcp
  # sets OML_GATED_APPROVED for its own gated child, which checks its parent (that oml mcp) and oml mcp's parent (no shell).
  $python = $null
  $candidates = @(@('py', '-3'), @('python'), @('python3')); if ($env:OML_PYTHON) { $candidates = @(, @($env:OML_PYTHON)) + $candidates }
  foreach ($c in $candidates) {
    if (-not (Get-Command $c[0] -ErrorAction SilentlyContinue)) { continue }
    $v = & $c[0] @($c | Select-Object -Skip 1) -c 'import sys; print(sys.version_info >= (3, 9))' 2>$null
    if ($LASTEXITCODE -eq 0 -and "$v".Trim() -eq 'True') { $python = $c; break }
  }
  if ($python) {
    $client = Join-Path $Tmp 'mcp-client.py'
    Set-Content -LiteralPath $client -Encoding utf8 -Value @'
import json, subprocess, sys
oml, target = sys.argv[1], sys.argv[2]
p = subprocess.Popen([oml, 'mcp'], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
def ask(i, method, params):
    p.stdin.write((json.dumps({'jsonrpc': '2.0', 'id': i, 'method': method, 'params': params}) + '\n').encode('utf-8'))
    p.stdin.flush()
    while True:
        line = p.stdout.readline()
        if not line:
            sys.exit('oml mcp closed stdout')
        if line.strip():
            m = json.loads(line)
            if m.get('id') == i:
                return m
ask(1, 'initialize', {'protocolVersion': '2025-06-18', 'capabilities': {}, 'clientInfo': {'name': 'studio-check', 'version': '1'}})
print(json.dumps(ask(2, 'tools/call', {'name': 'gated', 'arguments': {'args': ['references', target]}})))
p.stdin.close()
p.wait(60)
'@
    # Started with redirected stdin, stdout and stderr: Start-Process -NoNewWindow inside a regress job leaves Python hung
    # before its first line (no console, an inherited stdin), as an MCP client never runs.
    $psi = [Diagnostics.ProcessStartInfo]::new($python[0])
    foreach ($a in @($python | Select-Object -Skip 1) + @('-I', $client, $Oml, $omlFile)) { $psi.ArgumentList.Add($a) }
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true; $psi.WorkingDirectory = (Get-Location).Path
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $py = [Diagnostics.Process]::Start($psi)
    $py.StandardInput.Close()
    $pyOut = $py.StandardOutput.ReadToEndAsync(); $pyErr = $py.StandardError.ReadToEndAsync()
    if (-not $py.WaitForExit(180000)) { Stop-Process -Id $py.Id -Force -ErrorAction SilentlyContinue; throw "the Python MCP client did not end in 180 s; launches: $(Launches)" }
    $m = $pyOut.Result | ConvertFrom-Json
    $text = $m.result.content[0].text
    Assert ($m.id -eq 2 -and $text -match "did not open 'Reg'") "approved gated call of an oml mcp an MCP client started: $text $($pyErr.Result)"
    Assert (@(Launches).Count -eq 1) "approved gated call through oml mcp: launches $(Launches)"
    Write-Host 'ok   studio launch: the approved gated call of an oml mcp an MCP client (not a shell) started launches, once'
  } else { Write-Host 'skip studio launch through an MCP client: no Python 3.9 or newer (OML_PYTHON, py -3, python, python3)' }
  Remove-Item Env:CLAUDECODE

  # A person at a console launches (the fake launcher gets the file); the fake never opens the module, so the wait ends.
  $before = @(Launches).Count
  $r = Console-Result (Console-Run @('publish', $omlFile))
  Assert ($r.Exit -eq 2 -and $r.Error -match "did not open 'Reg' within 4 seconds") "a person at a console: exit $($r.Exit), $($r.Error)"
  Assert (@(Launches).Count -eq $before + 1 -and @(Launches)[-1] -eq $omlFile) "a person at a console: the launcher got [$((Launches) -join '|')], expected one more [$omlFile]"
  Write-Host 'ok   studio launch: a person at a console (no agent variable) launches, once per call'
  # One launch at a time: while A waits for its module to open, B (a person too) is refused and launches nothing.
  $env:OML_STUDIO_OPEN_WAIT = '30'
  $before = @(Launches).Count
  $a = Console-Run @('publish', $omlFile)
  try {
    $deadline = (Get-Date).AddSeconds(60)
    while (@(Launches).Count -le $before -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    Assert (@(Launches).Count -eq $before + 1) "the first of two launches did not start: $(Launches)"
    foreach ($verb in 'publish', 'references') {
      $r = Console-Result (Console-Run @($verb, $omlFile)) 25
      Assert ($r.Exit -eq 2 -and $r.Error -match 'Another launch of Service Studio is starting') "$verb while a launch is starting: exit $($r.Exit), $($r.Error)"
    }
    Assert (@(Launches).Count -eq $before + 1) "a second launch while one was starting started Service Studio too: $(Launches)"
  } finally { $ra = Console-Result $a 90 }
  Assert ($ra.Exit -eq 2 -and $ra.Error -match "did not open 'Reg' within 30 seconds") "the first launch ends with its own timeout: exit $($ra.Exit), $($ra.Error)"
  Write-Host 'ok   studio launch: a second concurrent launch is refused and starts nothing'
  # At most 3 launches in 10 minutes on this machine: the slot is free again once A has ended, until the third launch; the
  # next is refused with when it frees up, and launches nothing.
  $env:OML_STUDIO_OPEN_WAIT = '1'
  $tries = 0
  while (@(Launches).Count -lt 3 -and $tries++ -lt 3) {
    $r = Console-Result (Console-Run @('publish', $omlFile))
    Assert ($r.Exit -eq 2 -and $r.Error -match "did not open 'Reg'") "a launch within the limit: exit $($r.Exit), $($r.Error)"
  }
  Assert (@(Launches).Count -eq 3 -and @(Get-Content -LiteralPath $testRecord | Where-Object { $_.Trim() }).Count -eq 3) "3 launches, 3 records: $(Launches); $(Get-Content -Raw -LiteralPath $testRecord -ErrorAction SilentlyContinue)"
  $r = Console-Result (Console-Run @('publish', $omlFile))
  Assert ($r.Exit -eq 2 -and $r.Error -match 'Service Studio was launched 3 times on this machine in the last 10 minutes' -and $r.Error -match 'oml launches it again after \d\d:\d\d') "a fourth launch in 10 minutes: exit $($r.Exit), $($r.Error)"
  Assert (@(Launches).Count -eq 3) "a fourth launch in 10 minutes started Service Studio: $(Launches)"
  $realAfter = if (Test-Path -LiteralPath $realRecord) { Get-Content -Raw -LiteralPath $realRecord } else { $null }
  Assert ($realAfter -eq $realBefore) "the test's fake launches changed the machine's launch record $realRecord"
  Write-Host "ok   studio launch: at most 3 launches in 10 minutes (the fourth is refused with when it frees up); a test's fake launches never count in the machine's record"
  # oml studio start: refused for an agent before anything is looked up or started (a person path is not run here: it would start a Service Studio).
  foreach ($n in 'OML_ASK', 'OML_GATED_APPROVED') { Remove-Item -LiteralPath "Env:$n" -ErrorAction SilentlyContinue }
  $env:OML_SERVICE_STUDIO = Join-Path $Tmp 'no-studio-here'
  $r = Run 1 @('studio', 'start')
  Assert ($r.Exit -eq 2 -and $r.Out -match 'does not start Service Studio without a person' -and $r.Out -notmatch 'not found') "studio start without a person: $($r.Out)"
  Assert ($r.Out -notmatch '--ask' -and $r.Out -match "oml mcp's gated tool") "studio start refusal text: $($r.Out)"
  Write-Host 'ok   studio launch: oml studio start is refused for an agent'

  if (Test-Path $problems) { throw "the Studio mock saw a bad call: $(Get-Content -Raw $problems)" }
} finally {
  $env:OML_STUDIO_PORT = $savedPort
  foreach ($n in $launchNames) { [Environment]::SetEnvironmentVariable($n, $launchSaved[$n]) }
  if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
  $tokens | ForEach-Object { Remove-Item $_ -ErrorAction SilentlyContinue }
  if ($launchLock) { Remove-Item -LiteralPath (Join-Path ([IO.Path]::GetTempPath()) "oml-cli\oml-studio-launch-$launchLock.txt") -ErrorAction SilentlyContinue }
  Remove-TestWorkFolder $Tmp
}
