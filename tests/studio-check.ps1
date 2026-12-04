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
$job = $null; $tokens = @(); $launchRecord = $null
try {
  $readyFile = Join-Path $Tmp 'ready.txt'; $problems = Join-Path $Tmp 'problems.txt'; $calls = Join-Path $Tmp 'calls.txt'
  # The module names the batch publish's fake launcher "opens": the mock lists them as open modules.
  $openedNames = Join-Path $Tmp 'opened-names.txt'
  # Two free ports in a row, then the mock on them (the helper tries other ports when one is taken).
  $started = Start-OnFreePorts 'Studio mock' -Count 2 -Start { param($port)
    Set-Content $calls ''
    Remove-Item $readyFile -ErrorAction SilentlyContinue
    Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-mock.ps1') -ArgumentList $port, $readyFile, $problems, $calls, '', $openedNames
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
  #    gated call of an oml mcp that an MCP client started, not a shell, also through a wrapper), one launch at a time on
  #    this machine, and at most 3 starts of a new Service Studio in 10 minutes (a file opened in a running one is no start). The launcher is a fake (OML_STUDIO_OPEN_WITH, a .cmd that writes the file it was given): no
  #    real Service Studio is ever started. Every launch counts in the machine's launch record (%ProgramData%\oml-cli, else
  #    %LOCALAPPDATA%\oml-cli), a fake one too, and no variable moves the record or the lock (OML_STUDIO_LAUNCH_LOCK is set
  #    here to show it has no effect): the record is saved and cleared now and put back at the end (regress runs this unit
  #    and studio-addin-check one at a time, group launch).
  $launchRecord = Save-LaunchRecord
  $omlFile = Join-Path $Fixtures 'r0.oml'
  Require-TestFile $omlFile
  $launcher = Join-Path $Tmp 'fake-open.cmd'; $launched = Join-Path $Tmp 'launched.txt'
  Set-Content -LiteralPath $launcher -Value "@echo %~1>>`"$launched`"" -Encoding ascii
  function Launches { if (Test-Path -LiteralPath $launched) { @(Get-Content -LiteralPath $launched | ForEach-Object { $_.Trim() } | Where-Object { $_ }) } else { @() } }
  foreach ($n in $launchNames) { Remove-Item -LiteralPath "Env:$n" -ErrorAction SilentlyContinue }
  $launchLock = [guid]::NewGuid().ToString('N')
  $env:OML_WARM = '0'; $env:OML_STUDIO_OPEN_WITH = $launcher; $env:OML_STUDIO_OPEN_WAIT = '4'; $env:OML_STUDIO_LAUNCH_LOCK = $launchLock
  # Before 2.4.0's fix this variable moved the record to %TEMP%\oml-cli (a fresh value per call gave no count at all).
  $movedRecord = Join-Path ([IO.Path]::GetTempPath()) "oml-cli\oml-studio-launch-$launchLock.txt"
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
  # Shell-Gated starts <program> <arguments> (the last one is mcp), asks for a gated references call and returns its text.
  $env:CLAUDECODE = '1'; $env:OML_STUDIO_PORT = "$($port + 1)"
  function Shell-Gated([string]$Program, [string[]]$Arguments) {
    $psi = [Diagnostics.ProcessStartInfo]::new($Program)
    foreach ($a in $Arguments) { $psi.ArgumentList.Add($a) }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $psi.WorkingDirectory = (Get-Location).Path
    $mcp = [Diagnostics.Process]::Start($psi)
    try {
      $mcpErr = $mcp.StandardError.ReadToEndAsync()
      $ask = {
        param($id, $method, $params)
        $mcp.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $id; method = $method; params = $params } | ConvertTo-Json -Depth 10 -Compress)); $mcp.StandardInput.Flush()
        $task = $mcp.StandardOutput.ReadLineAsync()
        if (-not $task.Wait(120000)) { throw "no answer from $(Split-Path -Leaf $Program) $($Arguments -join ' ') in 120 s" }
        if ($null -eq $task.Result) { throw "oml mcp ($(Split-Path -Leaf $Program)) closed stdout; stderr: $($mcpErr.Result)" }
        $task.Result | ConvertFrom-Json
      }
      $m = & $ask 1 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'studio-check'; version = '1' } }
      Assert ($m.id -eq 1) "oml mcp initialize ($(Split-Path -Leaf $Program)): $($m | ConvertTo-Json -Depth 5 -Compress)"
      $m = & $ask 2 'tools/call' @{ name = 'gated'; arguments = @{ args = @('references', $omlFile) } }
      Assert ($m.id -eq 2) "gated call ($(Split-Path -Leaf $Program)): $($m | ConvertTo-Json -Depth 5 -Compress)"
      return "$($m.result.content[0].text)"
    } finally {
      try { $mcp.StandardInput.Close() } catch { }
      if (-not $mcp.WaitForExit(30000)) { Stop-Process -Id $mcp.Id -Force -ErrorAction SilentlyContinue }
    }
  }
  $text = Shell-Gated $Oml @('mcp')
  Assert ($text -match 'oml mcp was started by (pwsh|powershell)\.exe, a shell, not by an MCP client' -and $text -notmatch '\(through ' -and $text -match 'in Service Studio yourself') "gated call of an oml mcp a shell started: $text"
  Assert (@(Launches).Count -eq 0) "the gated call of an oml mcp a shell started launched Service Studio: $(Launches)"
  Write-Host 'ok   studio launch: the gated call of an oml mcp that a shell started is refused with that reason; nothing launched'
  # A wrapper between the shell and oml mcp (env oml mcp, timeout 600 oml mcp) is looked through: the shell above it is
  # named, with the wrapper (it passed as the client before 2.4.0's fix). Git for Windows' usr\bin\env.exe and timeout.exe
  # (GNU coreutils) are the wrappers here; a machine without Git skips this case with a note.
  $gitUsrBin = $null
  foreach ($root in @((Get-Command git -ErrorAction SilentlyContinue | ForEach-Object { Split-Path -Parent (Split-Path -Parent $_.Source) }), (Join-Path ${env:ProgramFiles} 'Git'))) {
    if ($root -and (Test-Path -LiteralPath (Join-Path $root 'usr\bin\env.exe'))) { $gitUsrBin = Join-Path $root 'usr\bin'; break }
  }
  if ($gitUsrBin) {
    $omlPosix = $Oml.Replace('\', '/')
    $wrapped = @(@{ Program = (Join-Path $gitUsrBin 'env.exe'); Arguments = @($omlPosix, 'mcp') })
    if (Test-Path -LiteralPath (Join-Path $gitUsrBin 'timeout.exe')) { $wrapped += @{ Program = (Join-Path $gitUsrBin 'timeout.exe'); Arguments = @('600', $omlPosix, 'mcp') } }
    foreach ($w in $wrapped) {
      $leaf = Split-Path -Leaf $w.Program
      $text = Shell-Gated $w.Program $w.Arguments
      Assert ($text -match 'oml mcp was started by (pwsh|powershell)\.exe, a shell, not by an MCP client \(through ' -and $text -match [regex]::Escape($leaf) -and $text -match 'in Service Studio yourself') "gated call of an oml mcp started through $leaf from a shell: $text"
    }
    Assert (@(Launches).Count -eq 0) "the gated call of an oml mcp started through a wrapper launched Service Studio: $(Launches)"
    Write-Host "ok   studio launch: an oml mcp started through a wrapper from a shell ($((@($wrapped | ForEach-Object { Split-Path -Leaf $_.Program })) -join ', ')) is refused as the shell's; nothing launched"
  } else { Write-Host 'skip studio launch through a wrapper: no Git for Windows usr\bin\env.exe on this machine, so env oml mcp from a shell is not checked' }

  # The approved gated call of an oml mcp a program that is not a shell started (an MCP client; here Python, else Windows'
  # own cscript running a JScript client) launches: oml mcp sets OML_GATED_APPROVED for its own gated child, which checks
  # its parent (that oml mcp) and oml mcp's parent (no shell). This is the only positive gated-launch case, so a machine
  # with neither host fails here instead of skipping it. OML_TEST_MCP_CLIENT=cscript uses the JScript client.
  $python = $null
  $candidates = @(@('py', '-3'), @('python'), @('python3')); if ($env:OML_PYTHON) { $candidates = @(, @($env:OML_PYTHON)) + $candidates }
  foreach ($c in $candidates) {
    if ($env:OML_TEST_MCP_CLIENT -eq 'cscript') { break }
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
    $clientCommand = @($python) + @('-I', $client, $Oml, $omlFile)
  } else {
    $cscript = Join-Path $env:SystemRoot 'System32\cscript.exe'
    if (-not (Test-Path -LiteralPath $cscript)) { throw 'studio launch through an MCP client: no Python 3.9 or newer (OML_PYTHON, py -3, python, python3) and no cscript.exe; install Python to run this case' }
    $client = Join-Path $Tmp 'mcp-client.js'
    Set-Content -LiteralPath $client -Encoding ascii -Value @'
var a = WScript.Arguments, oml = a(0), target = a(1);
function q(s) { return '"' + s.replace(/\\/g, '\\\\').replace(/"/g, '\\"') + '"'; }
var p = new ActiveXObject('WScript.Shell').Exec('"' + oml + '" mcp');
function ask(id, body) {
  p.StdIn.WriteLine('{"jsonrpc":"2.0","id":' + id + ',' + body + '}');
  while (!p.StdOut.AtEndOfStream) {
    var line = p.StdOut.ReadLine();
    if (line.indexOf('"id":' + id + ',') >= 0 || line.indexOf('"id":' + id + '}') >= 0) return line;
  }
  WScript.StdErr.WriteLine('oml mcp closed stdout'); WScript.Quit(1);
}
ask(1, '"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"studio-check","version":"1"}}');
WScript.StdOut.WriteLine(ask(2, '"method":"tools/call","params":{"name":"gated","arguments":{"args":["references",' + q(target) + ']}}'));
p.StdIn.Close();
for (var i = 0; i < 600 && p.Status == 0; i++) WScript.Sleep(100);
'@
    $clientCommand = @($cscript, '//nologo', '//E:jscript', $client, $Oml, $omlFile)
  }
  if ($clientCommand) {
    $psi = [Diagnostics.ProcessStartInfo]::new($clientCommand[0])
    foreach ($a in @($clientCommand | Select-Object -Skip 1)) { $psi.ArgumentList.Add($a) }
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true; $psi.WorkingDirectory = (Get-Location).Path
    $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
    $py = [Diagnostics.Process]::Start($psi)
    $py.StandardInput.Close()
    $pyOut = $py.StandardOutput.ReadToEndAsync(); $pyErr = $py.StandardError.ReadToEndAsync()
    if (-not $py.WaitForExit(180000)) { Stop-Process -Id $py.Id -Force -ErrorAction SilentlyContinue; throw "the MCP client ($($clientCommand[0])) did not end in 180 s; launches: $(Launches)" }
    $m = ($pyOut.Result -split "`r?`n" | Where-Object { $_.Trim() } | Select-Object -Last 1) | ConvertFrom-Json
    $text = $m.result.content[0].text
    Assert ($m.id -eq 2 -and $text -match "did not open 'Reg'") "approved gated call of an oml mcp an MCP client started: $text $($pyErr.Result)"
    Assert (@(Launches).Count -eq 1) "approved gated call through oml mcp: launches $(Launches)"
    Write-Host "ok   studio launch: the approved gated call of an oml mcp an MCP client (not a shell: $(Split-Path -Leaf $clientCommand[0])) started launches, once"
  }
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
    # B with another OML_STUDIO_LAUNCH_LOCK too: no variable moves the lock (it once made a lock of its own per value).
    foreach ($try in @(@('publish', $launchLock), @('references', $launchLock), @('publish', [guid]::NewGuid().ToString('N')))) {
      $env:OML_STUDIO_LAUNCH_LOCK = $try[1]
      $r = Console-Result (Console-Run @($try[0], $omlFile)) 25
      Assert ($r.Exit -eq 2 -and $r.Error -match 'Another launch of Service Studio is starting') "$($try[0]) while a launch is starting (OML_STUDIO_LAUNCH_LOCK $($try[1])): exit $($r.Exit), $($r.Error)"
    }
    $env:OML_STUDIO_LAUNCH_LOCK = $launchLock
    Assert (@(Launches).Count -eq $before + 1) "a second launch while one was starting started Service Studio too: $(Launches)"
  } finally { $ra = Console-Result $a 90 }
  Assert ($ra.Exit -eq 2 -and $ra.Error -match "did not open 'Reg' within 30 seconds") "the first launch ends with its own timeout: exit $($ra.Exit), $($ra.Error)"
  Write-Host 'ok   studio launch: a second concurrent launch is refused and starts nothing, also with another OML_STUDIO_LAUNCH_LOCK'
  # At most 3 launches in 10 minutes on this machine: the slot is free again once A has ended, until the third launch; the
  # next is refused with when it frees up, and launches nothing.
  $env:OML_STUDIO_OPEN_WAIT = '1'
  $tries = 0
  while (@(Launches).Count -lt 3 -and $tries++ -lt 3) {
    $r = Console-Result (Console-Run @('publish', $omlFile))
    Assert ($r.Exit -eq 2 -and $r.Error -match "did not open 'Reg'") "a launch within the limit: exit $($r.Exit), $($r.Error)"
  }
  # The fake launcher's launches count in the machine's record (the record was cleared at the start of this part).
  Assert (@(Launches).Count -eq 3 -and @(Get-LaunchRecordLines).Count -eq 3) "3 launches, 3 records in the machine's launch record: $(Launches); $(Get-LaunchRecordLines)"
  Assert (-not (Test-Path -LiteralPath $movedRecord)) "OML_STUDIO_LAUNCH_LOCK moved the launch record to $movedRecord"
  $r = Console-Result (Console-Run @('publish', $omlFile))
  Assert ($r.Exit -eq 2 -and $r.Error -match 'Service Studio was launched 3 times on this machine in the last 10 minutes' -and $r.Error -match 'oml starts it again after \d\d:\d\d') "a fourth launch in 10 minutes: exit $($r.Exit), $($r.Error)"
  Assert (@(Launches).Count -eq 3) "a fourth launch in 10 minutes started Service Studio: $(Launches)"
  # Another OML_STUDIO_LAUNCH_LOCK value does not get past the limit either (it once gave each value a record of its own).
  $env:OML_STUDIO_LAUNCH_LOCK = [guid]::NewGuid().ToString('N')
  $r = Console-Result (Console-Run @('publish', $omlFile))
  $env:OML_STUDIO_LAUNCH_LOCK = $launchLock
  Assert ($r.Exit -eq 2 -and $r.Error -match 'Service Studio was launched 3 times' -and @(Launches).Count -eq 3) "a fourth launch with another OML_STUDIO_LAUNCH_LOCK: exit $($r.Exit), $($r.Error); launches $(Launches)"
  Write-Host "ok   studio launch: at most 3 launches in 10 minutes (the fourth is refused with when it frees up); a fake launcher counts in the machine's record and OML_STUDIO_LAUNCH_LOCK moves nothing"

  # Rule 3 counts only a start of a new Service Studio: a file opened while a ServiceStudio.exe of the install that opens it
  # runs (here the folder of the fake launcher, OML_STUDIO_OPEN_WITH) opens there and does not count. A batch publish of 5
  # modules into a running Service Studio therefore publishes all 5 even with the record full (it is: 3 starts above);
  # without one, its first module would start Service Studio and is refused (exit 2, the refusal's own code), nothing
  # opened. The stand-in for a running Service Studio is a copy of Windows' ping.exe named ServiceStudio.exe, pinging
  # 127.0.0.1 until it is stopped. The fake launcher writes each module's name for the mock, which then lists it as open.
  $install = Join-Path $Tmp 'studio-install'; New-Item -ItemType Directory $install | Out-Null
  $batch = Join-Path $Tmp 'batch'; New-Item -ItemType Directory $batch | Out-Null
  $batchNames = 'BatchA', 'BatchB', 'BatchC', 'BatchD', 'BatchE'
  foreach ($n in $batchNames) {
    & $Oml new (Join-Path $batch "$n.oml") --name $n --kind CrossDevice | Out-Null
    Assert ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath (Join-Path $batch "$n.oml"))) "oml new $n for the batch publish: exit $LASTEXITCODE"
  }
  $order = Join-Path $Tmp 'order.json'
  @{ order = @($batchNames | ForEach-Object { @{ module = $_ } }) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $order -Encoding utf8
  $batchLauncher = Join-Path $install 'fake-open-batch.cmd'
  Set-Content -LiteralPath $batchLauncher -Value "@echo %~1>>`"$launched`"`r`n@echo %~n1>>`"$openedNames`"" -Encoding ascii
  Remove-Item -LiteralPath $openedNames -ErrorAction SilentlyContinue
  $env:OML_STUDIO_OPEN_WITH = $batchLauncher; $env:OML_STUDIO_OPEN_WAIT = '30'
  Assert (@(Get-LaunchRecordLines).Count -eq 3) "the record is full before the batch publish: $(Get-LaunchRecordLines)"
  $before = @(Launches).Count
  $r = Console-Result (Console-Run @('publish', '--in', $batch, '--order', $order)) 180
  Assert ($r.Exit -eq 2 -and @(Launches).Count -eq $before -and @(Get-LaunchRecordLines).Count -eq 3) "a batch publish with no Service Studio running and the record full: exit $($r.Exit), $($r.Error); launches $(@(Launches).Count - $before)"
  Write-Host 'ok   studio launch: a batch publish that would start a 4th Service Studio in 10 minutes is refused on its first module (exit 2), nothing opened'
  $fakeStudio = Join-Path $install 'ServiceStudio.exe'
  Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\PING.EXE') -Destination $fakeStudio
  $fakeRunning = Start-Process -FilePath $fakeStudio -ArgumentList '-n', '3600', '127.0.0.1' -WindowStyle Hidden -PassThru
  try {
    Start-Sleep -Milliseconds 500
    Assert (-not $fakeRunning.HasExited -and @(Get-Process -Name ServiceStudio -ErrorAction SilentlyContinue | Where-Object { $_.Id -eq $fakeRunning.Id }).Count -eq 1) "the stand-in ServiceStudio.exe (a copy of ping.exe) is not running"
    $before = @(Launches).Count
    $r = Console-Result (Console-Run @('publish', '--in', $batch, '--order', $order)) 240
    $batchLaunches = @(Launches | Select-Object -Skip $before)
    Assert ($r.Exit -eq 0) "a batch publish of 5 modules into a running Service Studio: exit $($r.Exit), $($r.Error); launches $($batchLaunches -join '|')"
    Assert ($batchLaunches.Count -eq 5 -and (($batchLaunches | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) }) -join ',') -eq ($batchNames -join ',')) "a batch publish of 5 modules opened [$($batchLaunches -join '|')], expected the 5 files in order"
    Assert (@(Get-LaunchRecordLines).Count -eq 3) "a batch publish into a running Service Studio counted launches: $(@(Get-LaunchRecordLines).Count) records, expected the 3 from before"
  } finally { Stop-Process -Id $fakeRunning.Id -Force -ErrorAction SilentlyContinue }
  $env:OML_STUDIO_OPEN_WITH = $launcher; $env:OML_STUDIO_OPEN_WAIT = '1'
  Write-Host 'ok   studio launch: a batch publish of 5 modules into a running Service Studio opens all 5 and counts none, with the record full'
  # An empty order is refused before anything is opened: exit 2, the order file's own message, nothing launched or counted.
  $emptyOrder = Join-Path $Tmp 'order-empty.json'
  Set-Content -LiteralPath $emptyOrder -Value '{"order": []}' -Encoding utf8
  $before = @(Launches).Count
  $r = Console-Result (Console-Run @('publish', '--in', $batch, '--order', $emptyOrder))
  Assert ($r.Exit -eq 2 -and $r.Error -match 'lists no module' -and @(Launches).Count -eq $before -and @(Get-LaunchRecordLines).Count -eq 3) "a batch publish of an empty order: exit $($r.Exit), $($r.Error); launches $(@(Launches).Count - $before), records $(@(Get-LaunchRecordLines).Count)"
  Write-Host 'ok   studio launch: a batch publish of an empty order is refused (exit 2) and launches and counts nothing'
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
  Restore-LaunchRecord $launchRecord
  Remove-TestWorkFolder $Tmp
}
