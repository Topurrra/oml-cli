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
  'OML_STUDIO_HOME', 'OML_STUDIO_CANARY', 'OML_STUDIO_URL', 'OML_SERVER_USER_VARIABLES',
  'OML_SESSION', 'CLAUDE_SESSION_ID', 'CLAUDE_CODE_SESSION_ID', 'CODEX_SESSION_ID', 'CLAUDECODE', 'QWEN_CODE', 'GEMINI_CLI', 'CI', 'GITHUB_ACTIONS'
$launchSaved = @{}; foreach ($n in $launchNames) { $launchSaved[$n] = [Environment]::GetEnvironmentVariable($n) }
$job = $null; $addinJob = $null; $tokens = @(); $launchRecord = $null; $cwd = Get-Location
try {
  # A publish that succeeds writes published.json in oml studio's data folder (StudioPublishRecord): this run's, never the real one.
  $publishHome = Join-Path $Tmp 'publish-home'; $env:OML_STUDIO_HOME = $publishHome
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
  #    real Service Studio is ever started. A real launch counts in the machine's launch record (%ProgramData%\oml-cli), a stand-in's (this fake
  #    launcher) in the record of this test's own temp folder (StudioLaunch.IsFakeHost), and no variable moves either record or the
  #    lock (OML_STUDIO_LAUNCH_LOCK is set here to show it has no effect): the record is saved and cleared now and put back at the end (regress runs this unit
  #    and studio-addin-check one at a time, group launch).
  $launchRecord = Save-LaunchRecord
  $realLaunchBefore = @(Get-RealLaunchState)   # the machine's own record, permit and permit log: this part must leave them as they are
  $omlFile = Join-Path $Fixtures 'r0.oml'
  Require-TestFile $omlFile
  $launcher = Join-Path $Tmp 'fake-open.cmd'; $launched = Join-Path $Tmp 'launched.txt'
  Set-Content -LiteralPath $launcher -Value "@echo %~1>>`"$launched`"" -Encoding ascii
  function Launches { if (Test-Path -LiteralPath $launched) { @(Get-Content -LiteralPath $launched | ForEach-Object { $_.Trim() } | Where-Object { $_ }) } else { @() } }
  foreach ($n in $launchNames) { Remove-Item -LiteralPath "Env:$n" -ErrorAction SilentlyContinue }
  $env:OML_STUDIO_HOME = $publishHome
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
  $env:OML_STUDIO_OPEN_WAIT = '60'   # a slow machine (several suites at once) may start B late: A holds the launch slot for 60 s, not 30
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
  } finally { $ra = Console-Result $a 150 }
  Assert ($ra.Exit -eq 2 -and $ra.Error -match "did not open 'Reg' within 60 seconds") "the first launch ends with its own timeout: exit $($ra.Exit), $($ra.Error)"
  Write-Host 'ok   studio launch: a second concurrent launch is refused and starts nothing, also with another OML_STUDIO_LAUNCH_LOCK'
  # At most 3 launches in 10 minutes on this machine: the slot is free again once A has ended, until the third launch; the
  # next is refused with when it frees up, and launches nothing.
  $env:OML_STUDIO_OPEN_WAIT = '1'
  $tries = 0
  while (@(Launches).Count -lt 3 -and $tries++ -lt 3) {
    $r = Console-Result (Console-Run @('publish', $omlFile))
    Assert ($r.Exit -eq 2 -and $r.Error -match "did not open 'Reg'") "a launch within the limit: exit $($r.Exit), $($r.Error)"
  }
  # The fake launcher's launches count in the record of this test's own temp folder (StudioLaunch.IsFakeHost; cleared at the start of this part), never in the machine's.
  Assert (@(Launches).Count -eq 3 -and @(Get-LaunchRecordLines).Count -eq 3) "3 launches, 3 records in the stand-in launch record: $(Launches); $(Get-LaunchRecordLines)"
  Assert-RealLaunchUnchanged $realLaunchBefore 'three fake launches'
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
    # Every module published (version 0 in the mock, as live) is in the record oml studio reads, so its kept lists are read again.
    $publishRecord = Join-Path $publishHome 'published.json'
    $recorded = if (Test-Path -LiteralPath $publishRecord) { @((Get-Content -LiteralPath $publishRecord -Raw | ConvertFrom-Json).PSObject.Properties.Name) } else { @() }
    Assert (@($batchNames | Where-Object { $_ -notin $recorded }).Count -eq 0) "the batch publish did not record every module for oml studio: [$($recorded -join ',')]"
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

  # 5. oml studio's own answers (oml's part inside Service Studio: the mock's scenario addin), on what the live check of
  #    Service Studio 11.55.99 found: every answer under --json is JSON, a name is echoed as the environment spells it, and
  #    nothing left out or not answered reads as "none".
  $addinReady = Join-Path $Tmp 'addin-ready.txt'; $addinProblems = Join-Path $Tmp 'addin-problems.txt'
  $addin = Start-OnFreePorts 'oml studio mock' -Start { param($p)
    Remove-Item $addinReady -ErrorAction SilentlyContinue
    Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-mock.ps1') -ArgumentList $p, $addinReady, $addinProblems, $calls, 'addin'
  } -Ready { Test-Path $addinReady }
  $addinJob = $addin.Handle
  $studioHome = Join-Path $Tmp 'studio-home'
  New-Item -ItemType Directory -Force $studioHome | Out-Null
  Set-Content -LiteralPath (Join-Path $studioHome 'token') -Value 'mock-addin-token' -NoNewline
  Set-Content -LiteralPath (Join-Path $studioHome 'config.json') -Value "{`"port`": $($addin.Port)}"
  foreach ($n in $launchNames) { Remove-Item -LiteralPath "Env:$n" -ErrorAction SilentlyContinue }
  $env:OML_STUDIO_HOME = $studioHome; $env:OML_SERVER_USER_VARIABLES = '0'
  $env:OML_STUDIO_CANARY = Join-Path $Tmp 'studio-canary.json'   # keep this mock out of the real record of Service Studio
  Set-Location $Tmp   # no project profile above the test folder decides for these commands
  function Addin([string[]]$a, [int]$exit) {
    $out = & $Oml studio @a --json 2>$null
    $code = $LASTEXITCODE
    if (Test-Path $addinProblems) { throw "the oml studio mock saw a bad call: $(Get-Content -Raw $addinProblems)" }
    $text = $out -join "`n"
    Assert ($code -eq $exit) "studio $($a -join ' '): exit $code, expected $($exit): $text"
    $text | ConvertFrom-Json
  }
  function Has($o, [string]$name) { $o.PSObject.Properties.Name -contains $name }

  # modules --app: a filter that matches none of a known application's modules is an empty answer (exit 0), not "no modules".
  $r = Addin @('modules', '--app', 'independent modules', '--filter', 'zzzNoMatch') 0
  Assert ($r.total -eq 0 -and $r.application -eq 'Independent Modules' -and $r.next -match "No module of application 'Independent Modules' matches 'zzzNoMatch'") "modules --app --filter with no match: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('modules', '--app', 'No Such App', '--filter', 'x') 2
  Assert ($r.error -match "No application 'No Such App'" -and $r.error -notmatch 'exact name') "modules of an unknown application: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('modules', '--filter', 'BinaryData') 0
  Assert ($r.modules[0].kind -eq 'Extension') "an extension's kind: $($r | ConvertTo-Json -Depth 4 -Compress)"
  Write-Host 'ok   oml studio modules: --app with a filter that matches nothing answers empty; an extension is kind Extension'

  # deps: --limit like the other lists; the real name; a note that the server leaves out system applications (Users).
  $r = Addin @('deps', 'independent modules') 0
  Assert ($r.application -eq 'Independent Modules' -and $r.total -eq 2 -and $r.next -eq 'oml studio pull --app "Independent Modules,OutSystems UI,OutSystems Charts" --out <folder>' -and $r.note -match 'Users' -and $r.note -match 'leaves out system applications') "deps: $($r | ConvertTo-Json -Depth 4 -Compress)"
  $r = Addin @('deps', 'Independent Modules', '--limit', '1') 0
  Assert ($r.total -eq 2 -and $r.returned -eq 1 -and $r.dependsOn[0].name -eq 'OutSystems UI' -and $r.next -match '^1 more: ') "deps --limit: $($r | ConvertTo-Json -Depth 4 -Compress)"
  # --limit cuts dependsOn, never the pull list in next (it pulled without the dependencies left out).
  Assert ($r.next -match [regex]::Escape('oml studio pull --app "Independent Modules,OutSystems UI,OutSystems Charts" --out <folder>') -and $r.next -match 'also those --limit left out') "deps --limit keeps every dependency in next: $($r.next)"
  # An application or module the environment does not have: the closest names (or every application) and a next on the closest,
  # as modules --app gives them (a --filter of the misspelt name, the old next, finds nothing).
  $r = Addin @('deps', 'independent modulez') 2
  Assert ($r.error -match '^No application named independent modulez\.' -and $r.error -match 'Closest: Independent Modules\.' -and $r.next -eq 'oml studio deps "Independent Modules"') "deps of a misspelt application: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('deps', 'No Such App') 2
  Assert ($r.error -match 'Applications: Extensions Lib, Independent Modules, OutSystems UI, Users\.' -and $r.next -eq 'oml studio apps') "deps of an unknown application: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('api', 'outsystems uii') 2
  Assert ($r.error -match 'No application named outsystems uii' -and $r.error -match 'Closest: OutSystems UI' -and $r.next -eq 'oml studio api "OutSystems UI"') "api of a misspelt application: $($r | ConvertTo-Json -Compress)"
  # The environment also has OML, a name inside the misspelling: the near spelling Oml222Theme comes first, and next asks about it
  # (OML was first, by "contains", and next ran oml studio versions OML).
  $r = Addin @('versions', 'oml222thme') 2
  Assert ($r.error -match '^No module named oml222thme\. Closest: Oml222Theme, OML\.' -and $r.next -eq 'oml studio versions Oml222Theme') "versions of a misspelt module: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('consumers', 'oml222thme') 2
  Assert ($r.error -match 'Closest: Oml222Theme, OML\.' -and $r.next -eq 'oml studio consumers Oml222Theme') "consumers of a misspelt module: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('versions', 'Qqqqqqqqqqqq') 2
  Assert ($r.error -eq 'No module named Qqqqqqqqqqqq.' -and $r.next -match '^oml studio modules lists every module') "versions of an unknown module: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('deps', 'Independent Modules', '--bogus', 'x') 2
  Assert ($r.error -match 'deps takes --limit, --refresh\.') "deps names every option it takes: $($r.error)"
  $r = Addin @('api', 'Users', '--bogus') 2
  Assert ($r.error -match 'api takes --refresh\.' -and $r.error -notmatch 'no option') "api names --refresh: $($r.error)"
  $r = Addin @('versions', 'oml222theme') 0
  Assert ($r.module -eq 'Oml222Theme' -and $r.next -match '^oml studio pull Oml222Theme ') "versions echoes the real name: $($r | ConvertTo-Json -Depth 4 -Compress)"
  Write-Host 'ok   oml studio deps and versions: --limit, every option named, the real name, the system applications note'

  # An unknown verb under --json: a JSON error (exit 2) with the closest verb, not plain usage on stderr.
  $r = Addin @('frobnicate') 2
  Assert ($r.error -match "Unknown oml studio verb 'frobnicate'" -and $r.error -match 'oml studio \|') "unknown verb: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('modles') 2
  Assert ($r.error -match 'Did you mean modules\?') "a misspelt verb: $($r.error)"
  # Service Studio's own verbs (close, tabs) with wrong arguments under --json: a JSON error with their usage, not plain text.
  $r = Addin @('close') 2
  Assert ($r.error -match '^oml studio close was given the wrong arguments\. Usage: oml studio tabs \| focus \| close <Module>' -and $r.next -eq 'oml studio --help') "studio close without a module: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('tabs', 'extra') 2
  Assert ($r.error -match 'oml studio tabs was given the wrong arguments' -and $r.next -eq 'oml studio --help') "studio tabs with an extra word: $($r | ConvertTo-Json -Compress)"
  # An option before the verb sends the line past the add-on's parser: an unknown verb is still named, with the closest one
  # (it was "oml studio bogus was given the wrong arguments" and the whole usage).
  $out = & $Oml studio --json bogus 2>$null
  $code = $LASTEXITCODE
  $r = ($out -join "`n") | ConvertFrom-Json
  Assert ($code -eq 2 -and $r.error -match "Unknown oml studio verb 'bogus'" -and $r.error -notmatch 'wrong arguments' -and $r.next -eq 'oml studio --help') "an unknown verb after an option: $($out -join ' ')"
  $out = & $Oml studio --json modles 2>$null
  Assert ($LASTEXITCODE -eq 2 -and (($out -join "`n") | ConvertFrom-Json).error -match 'Did you mean modules\?') "a misspelt verb after an option: $($out -join ' ')"
  Write-Host 'ok   oml studio: an unknown verb is a JSON error with the closest verb; so is a misused open, close, tabs or focus'

  # check: the unknown-option message names the flags too; a repeated flag says so; a module the environment does not have
  # is never sent to be opened, a module that exists but is not open is.
  $r = Addin @('check', 'Oml222Flows', '--bogus') 2
  Assert ($r.error -match 'check takes --keys, --refresh, --cached\.') "check names every option: $($r.error)"
  $r = Addin @('check', 'Oml222Flows', '--cache') 2
  Assert ($r.error -match 'Did you mean --cached\?') "a misspelt flag: $($r.error)"
  $r = Addin @('check', 'Oml222Flows', '--cached', '--cached') 2
  Assert ($r.error -match '^Repeated option --cached') "a repeated flag: $($r.error)"
  $r = Addin @('check', 'NoSuchModuleXyz') 2
  Assert ($r.error -match '^No module named NoSuchModuleXyz on mock-env\.example\.com: there is nothing to open' -and $r.next -match 'oml studio modules --filter NoSuchModuleXyz' -and $r.next -notmatch 'oml studio open') "check of a module that does not exist: $($r | ConvertTo-Json -Compress)"
  # The add-on's words name its MCP tool listModules; oml's error says the oml command (user-facing words only).
  Assert ($r.error -notmatch 'listModules' -and $r.error -match 'oml studio modules lists the modules there') "check of a module that does not exist names the oml command: $($r.error)"
  # The add-on's own close matches put a name inside the word first (OML); oml lists the near spelling first.
  $r = Addin @('check', 'oml222thme') 2
  Assert ($r.error -match 'Close matches: Oml222Theme, OML\.' -and $r.next -notmatch 'oml studio open') "check of a misspelt module, close matches ranked: $($r | ConvertTo-Json -Compress)"
  # An older add-on says "isn't open" for a missing module too: oml's own look-up in the module list tells them apart.
  $r = Addin @('check', 'OldGoneXyz') 2
  Assert ($r.error -match 'has no module named OldGoneXyz' -and $r.next -match 'oml studio modules --filter OldGoneXyz' -and $r.next -notmatch 'oml studio open') "check of a missing module, older add-on: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('check', 'Oml222Theme') 2
  Assert ($r.error -match "isn't open" -and $r.next -match 'oml studio open Oml222Theme') "check of a module that is not open: $($r | ConvertTo-Json -Compress)"
  # Only the not-open refusal of a plain name becomes "has no module named": a key or tabId, or another failure, keeps the add-on's message.
  $key = '0b6f2c1e-4d7a-4c3b-9e8f-1a2b3c4d5e6f'
  $r = Addin @('check', $key) 2
  Assert ($r.error -match "^$key isn't open" -and $r.error -notmatch 'has no module named') "check by module key keeps the add-on's message: $($r | ConvertTo-Json -Compress)"
  # open takes a module's name: never "oml studio open <key>" or "oml studio open <tabId>" (that open would fail).
  Assert ($r.next -match 'oml studio modules' -and $r.next -notmatch [regex]::Escape("oml studio open $key")) "check by module key, next: $($r.next)"
  $r = Addin @('check', 'Oml222Theme/2') 2
  Assert ($r.error -match "isn't open" -and $r.error -notmatch 'has no module named') "check by tabId keeps the add-on's message: $($r | ConvertTo-Json -Compress)"
  # A stale tabId: the add-on's message names its MCP tool listOpenModules; oml says the oml command and to use the name.
  Assert ($r.error -notmatch 'listOpenModules' -and $r.error -match 'oml studio tabs' -and $r.next -match "with the module's name" -and $r.next -match 'oml studio tabs' -and $r.next -notmatch 'oml studio open') "check by a stale tabId: $($r | ConvertTo-Json -Compress)"
  # --keys: a malformed key, another module's key and a key this module's copy lacks are told apart (all three used to say
  # "another version: open the changed module"); keysMissing keeps every key not found (exit 1).
  $own = 'Dh88a0otXEuOfwobLD1OXw'; $theme = 'TD0uH2pbeEmGlaSzwtHg+Q'
  $r = Addin @('check', 'Oml222Flows', '--keys', "$own*FlowA,abc,$theme*X1,$own*Gone") 1
  Assert ($r.keysFound -eq 1 -and @($r.keysMissing).Count -eq 3 -and ($r.keysMalformed -join ',') -eq 'abc' -and $r.keysOtherModule[0].key -eq "$theme*X1" -and $r.keysOtherModule[0].module -eq 'Oml222Theme' -and @($r.keysOtherModule).Count -eq 1) "check --keys sorted: $($r | ConvertTo-Json -Depth 5 -Compress)"
  Assert ($r.note -match '^3 of the 4 keys asked for were not found\.' -and $r.note -match 'abc is not an element key' -and $r.note -match 'belongs to Oml222Theme' -and $r.note -match [regex]::Escape("$own*Gone is Oml222Flows's but not in the copy open")) "check --keys note: $($r.note)"
  Assert ($r.next -match '^Correct abc' -and $r.next -match 'oml studio check Oml222Theme --keys' -and $r.next -match 'Open the changed module file in Service Studio') "check --keys next: $($r.next)"
  $r = Addin @('check', 'Oml222Flows', '--keys', 'abc') 1
  Assert ($r.note -match '^The key asked for was not found\. abc is not an element key' -and $r.next -notmatch 'Open the changed module' -and $null -eq $r.keysOtherModule) "check --keys with a malformed key: $($r | ConvertTo-Json -Depth 5 -Compress)"
  # No key found to learn the module's key from: the module list gives it (Oml222Flows' GUID as the element keys write it).
  $r = Addin @('check', 'Oml222Flows', '--keys', 'ZZZZzzzzZZZZzzzzZZZZzz*Gone') 1
  Assert ($r.keysOtherModule[0].key -eq 'ZZZZzzzzZZZZzzzzZZZZzz*Gone' -and $null -eq $r.keysOtherModule[0].module -and $r.note -match 'belongs to another module' -and $r.next -notmatch 'Open the changed module') "check --keys with an unknown module's key: $($r | ConvertTo-Json -Depth 5 -Compress)"
  $r = Addin @('check', 'Oml222Flows', '--keys', "$own*FlowA") 0
  Assert ($r.keysFound -eq 1 -and $null -eq $r.keysMissing -and $null -eq $r.note -and $r.next -match 'no errors') "check --keys all found: $($r | ConvertTo-Json -Depth 5 -Compress)"
  $r = Addin @('check', 'Busy') 2
  Assert ($r.error -match 'is busy verifying another module' -and $r.error -notmatch 'has no module named') "another failure keeps its message: $($r | ConvertTo-Json -Compress)"
  # The unknown-option message says "Unknown option" and names every option and flag of the verb (uses: --no-count, --refresh).
  $r = Addin @('uses', 'GetName', '--limit', '5') 2
  Assert ($r.error -match '^Unknown option --limit\.' -and $r.error -match 'uses takes --producer, --kind, --project, --refresh, --no-count\.') "uses --limit: $($r.error)"
  Write-Host 'ok   oml studio check: every option named, a repeated flag, a module that does not exist is not sent to be opened, a key, tabId or other failure keeps its message'

  # api: a part not answered is left out (only under problems), exit 1 with problems; the address is the front-office module's
  # when GetApplicationUrl answers empty (urlSource says so; never a guess such as "may not be deployed"), or a note when the
  # details name no front-office module. consumedBy is who uses the application, consumes what it uses (producer), each
  # module with its name and key; changes the same, and an unknown --app is an error.
  $r = Addin @('api', 'users') 1
  $parts = @($r.problems | ForEach-Object { $_.part })
  Assert (-not (Has $r 'consumes') -and -not (Has $r 'consumedBy') -and -not (Has $r 'exposes') -and $r.url -eq 'https://mock-env.example.com/Users/' -and $r.urlSource -match 'front-office module' `
      -and ($parts -join ',') -eq 'Exposes,ConsumedBy,Consumes' -and $r.application -eq 'Users' -and $r.details.frontOfficeModule -eq 'Users' -and $r.next -match '^Under problems: exposes, consumedBy, consumes were not answered and are left out' `
      -and ($r | ConvertTo-Json -Depth 8) -notmatch 'may not be deployed|older than this oml') "api with failed parts: $($r | ConvertTo-Json -Depth 6 -Compress)"
  $r = Addin @('api', 'outsystems ui') 0
  Assert (-not (Has $r 'url') -and $r.urlNote -match "details name no front-office module" -and -not (Has $r 'problems') -and $r.next -match 'oml studio deps "OutSystems UI"' `
      -and @($r.consumedBy).Count -eq 1 -and $r.consumedBy[0].consumer -eq 'Independent Modules' -and $r.consumedBy[0].apiHash -eq 'h-im' -and $r.consumedBy[0].modules[0].module -eq 'OutSystemsUI' `
      -and $r.consumedBy[0].modules[0].key -eq '0c9d8e7f-6a5b-4c3d-9e2f-1a0b9c8d7e6f' -and $r.consumedBy[0].modules[0].elements[0].kind -eq 'WebBlock' `
      -and @($r.consumes).Count -eq 1 -and $r.consumes[0].producer -eq 'Users' -and -not (Has $r.consumes[0] 'application') -and $r.consumes[0].modules[0].module -eq 'Users' `
      -and $r.consumes[0].modules[0].elements[0].name -eq 'User' -and $r.consumesSource -match 'GetApplicationConsumedAPI') "api: consumedBy and consumes: $($r | ConvertTo-Json -Depth 8 -Compress)"
  # description was never filled: the add-on gives it from the environment's public elements, and says once which have none (notes).
  Assert ($r.consumedBy[0].modules[0].elements[0].description -eq 'A button.' -and @($r.notes).Count -eq 1 -and $r.notes[0] -match '^1 of the 2 elements have no description') "api: descriptions and the note: $($r | ConvertTo-Json -Depth 8 -Compress)"
  # An add-on older than this oml (no ConsumedBy, no ConsumesSource): its Consumes is who uses the application, so it is left
  # out with a problem saying to restart Service Studio, never printed as consumes (the original bug again, without a word).
  $r = Addin @('api', 'extensions lib') 1
  Assert (-not (Has $r 'consumes') -and -not (Has $r 'consumedBy') -and $r.problems[0].part -eq 'Consumes' -and $r.problems[0].reason -match '^oml studio is older than this oml: restart Service Studio with oml studio start' `
      -and $r.next -match '^Under problems: consumes was not answered and is left out') "api from an older add-on: $($r | ConvertTo-Json -Depth 8 -Compress)"
  $r = Addin @('changes', '--app', 'No Such App') 2
  Assert ($r.error -match "No application 'No Such App'" -and $r.next -eq 'oml studio apps') "changes of an unknown application: $($r | ConvertTo-Json -Compress)"
  # The commits carry no application (as ListCommits on 11.55.99): each row's comes from the module list, so --app keeps the
  # application's modules (it kept none: every row was dropped and next said the changes were in other applications).
  $r = Addin @('changes', '--app', 'independent modules') 1
  Assert ($r.application -eq 'Independent Modules' -and $r.total -eq 1 -and $r.changes[0].module -eq 'Oml222Theme' -and $r.changes[0].application -eq 'Independent Modules' -and $r.problems[0].part -eq 'DeveloperOperations' -and $r.next -match '^A part under problems was not answered') "changes with a part not answered: $($r | ConvertTo-Json -Depth 5 -Compress)"
  Assert ($r.applicationNote -match '1 change has no application: the environment''s module list has no module GoneModule' -and $r.applicationNote -match 'they are left out|it was in it') "changes --app names the change it cannot place: $($r.applicationNote)"
  $r = Addin @('changes', '--app', 'Users') 1
  Assert ($r.total -eq 0 -and $r.next -match "Nothing in application 'Users' was published since then \(2 changes in other applications; 1 whose application is not known\)" -and $r.next -match 'oml studio changes without --app') "changes of an application with none: $($r | ConvertTo-Json -Depth 5 -Compress)"
  $r = Addin @('changes') 1
  $apps = @($r.changes | ForEach-Object { "$($_.module)=$($_.application)" }) -join ','
  Assert ($r.total -eq 3 -and $apps -eq 'Oml222Theme=Independent Modules,OutSystemsUI=OutSystems UI,GoneModule=' -and $r.applicationNote -match 'GoneModule' -and $r.applicationNote -notmatch '--app') "changes fills each row's application from the module list: $($r | ConvertTo-Json -Depth 5 -Compress)"
  # A module list that cannot be read (the add-on's and oml's own listModules): without --app a note, exit 0 (every change is
  # there; it exited 1); with --app an Applications problem, exit 1 (--app may leave the application's changes out).
  $r = Addin @('changes', '--since', '2001-01-01') 0
  Assert ($r.total -eq 1 -and -not (Has $r 'problems') -and $r.applicationNote -match 'could not be read' -and $r.applicationNote -match 'the changes themselves are whole' -and $r.next -notmatch 'part under problems') "changes, module list unreadable, no --app: $($r | ConvertTo-Json -Depth 5 -Compress)"
  $r = Addin @('changes', '--since', '2001-01-01', '--app', 'Independent Modules') 1
  Assert ($r.total -eq 0 -and $r.problems[0].part -eq 'Applications' -and $r.problems[0].reason -match 'could not be read' -and $r.problems[0].reason -match '--app "Independent Modules" leaves out the 1 change without an application') "changes, module list unreadable, --app: $($r | ConvertTo-Json -Depth 5 -Compress)"
  Write-Host 'ok   oml studio api and changes: parts not answered left out, the Url problem, exit 1 with problems, an unknown --app'

  # search: an unknown --kind or --producer is an error that names the right ones; valid filters that leave nothing say so.
  $r = Addin @('search', 'Customer', '--kind', 'Bogus') 2
  Assert ($r.error -match "No public element in this environment has kind 'Bogus'" -and $r.error -match 'Action, Entity') "search with an unknown kind: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('search', 'Customer', '--producer', 'NoSuchModule') 2
  Assert ($r.error -match "No module named 'NoSuchModule'" -and $r.next -match 'oml studio modules --filter NoSuchModule') "search with an unknown producer: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('search', 'Customer', '--producer', 'Oml222Theme') 0
  Assert ($r.total -eq 0 -and $r.next -match 'drop a filter') "search with valid filters and no element: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('search', 'Get', '--producer', 'users') 0
  Assert ($r.total -eq 0 -and $r.next -match '^Users exposes no public element') "search of a module with no public element: $($r | ConvertTo-Json -Compress)"
  # Empty text is no text (it was refused with "search needs the module's name"): with --producer it lists the producer's elements.
  $r = Addin @('search', '') 2
  Assert ($r.error -match '^search needs the text to search for, --producer <Module> or --kind <Kind>' -and $r.error -notmatch "module's name") "search with empty text: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('search', ' ', '--producer', 'Oml222Flows') 0
  Assert ($r.total -eq 1 -and $r.elements[0].name -eq 'Customer') "search with empty text and --producer: $($r | ConvertTo-Json -Depth 4 -Compress)"
  Write-Host 'ok   oml studio search: an unknown --kind or --producer is named, empty results say why, empty text is no text'

  # layout --flows: a name that matches no flow is refused even when another matches (it was dropped in silence), with the
  # closest flow; the human view shows width and height (null) and keeps a comment's line breaks (the JSON is unchanged).
  $r = Addin @('layout', 'Oml222Flows', '--flows', 'RouteKind,NoSuchFlow') 2
  Assert ($r.error -match '^Oml222Flows has no logic flow NoSuchFlow \(--flows matched /RouteKind\)' -and $r.next -match 'without --flows') "layout --flows with one unknown name: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('layout', 'Oml222Flows', '--flows', 'RouteKind,Othr') 2
  Assert ($r.error -match 'has no logic flow Othr' -and $r.error -match 'Closest: /Other\.') "layout --flows with a misspelt name: $($r | ConvertTo-Json -Compress)"
  # No name matches: the add-on refuses first; its words named its tool (getFlowLayout) and a path the module lacks. And
  # next pointed at a layout dry run oml does not have (layoutFlows).
  $r = Addin @('layout', 'Oml222Flows', '--flows', 'NoSuchFlow') 2
  Assert ($r.error -match 'has no logic flow NoSuchFlow' -and $r.error -notmatch 'getFlowLayout|layoutFlows|Customer_CreateOrUpdate' -and $r.error -match "as each flow's path gives them" -and $r.next -match 'without --flows') "layout --flows with no known name: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('layout', 'Oml222Flows') 0
  Assert (($r.next + ' ' + $r.sizeNote) -notmatch 'layoutFlows|getFlowLayout|dryRun' -and $r.next -match 'width and height are null') "layout names a tool: $($r | ConvertTo-Json -Depth 8 -Compress)"
  $r = Addin @('layout', 'Oml222Flows', '--flows', 'RouteKind,/Other') 0
  Assert ($r.flowCount -eq 2 -and $r.flows[0].comments[0].text -eq "This action runs when ready.`n`nDo:`n- Initialize components;" -and $null -eq $r.flows[0].nodes[0].width) "layout --flows, every name matched: $($r | ConvertTo-Json -Depth 8 -Compress)"
  $human = (& $Oml studio layout Oml222Flows --flows RouteKind --human 2>$null) -join "`n"
  Assert ($LASTEXITCODE -eq 0 -and $human -match '(?m)^\s*width: null\s*$' -and $human -match '(?m)^\s*height: null\s*$') "layout's human view shows width and height: $human"
  Assert ($human -match '(?m)Do:\s*$' -and $human -match '(?m)- Initialize components;\s*$' -and $human -notmatch 'ready\. Do:') "layout's human view keeps the comment's lines: $human"
  $r = Addin @('layout', 'Oml222Flows/7') 2
  Assert ($r.error -match "isn't open" -and $r.next -match "with the module's name" -and $r.next -notmatch 'oml studio open') "layout by a stale tabId: $($r | ConvertTo-Json -Compress)"
  Write-Host 'ok   oml studio layout: an unknown --flows name is refused next to a known one; the human view shows width, height and line breaks'

  # consumers of an extension: not covered (exit 1), never "total 0" as if unused; one of several the same.
  $r = Addin @('consumers', 'BinaryData') 1
  Assert ($r.covered -eq $false -and $r.note -match 'BinaryData is an extension' -and $r.next -match 'oml map uses') "consumers of an extension: $($r | ConvertTo-Json -Compress)"
  $r = Addin @('consumers', 'Oml222Theme') 0
  Assert ($r.total -eq 1 -and -not (Has $r 'covered')) "consumers of a module: $($r | ConvertTo-Json -Depth 4 -Compress)"
  $r = Addin @('consumers', 'BinaryData,Oml222Theme') 1
  $ext = @($r.modules | Where-Object { $_.module -eq 'BinaryData' })[0]
  Assert ($r.notCovered -eq 1 -and $r.failed -eq 0 -and $ext.status -eq 'notCovered' -and $ext.reason -match 'extension' -and $r.next -match 'notCovered') "consumers of an extension and a module: $($r | ConvertTo-Json -Depth 5 -Compress)"
  # No consumers and the module list cannot say whether it is an extension: not "unused" (exit 1), the note says why.
  $r = Addin @('consumers', 'Unlisted') 1
  Assert ($r.extensionChecked -eq $false -and $r.note -match 'whether Unlisted is an extension could not be checked' -and $r.next -match 'oml studio consumers Unlisted') "consumers when the extension check cannot run: $($r | ConvertTo-Json -Compress)"
  Write-Host 'ok   oml studio consumers: an extension is not covered (exit 1), alone or among others; an extension check that cannot run is exit 1'
  Set-Location $cwd

  if (Test-Path $problems) { throw "the Studio mock saw a bad call: $(Get-Content -Raw $problems)" }
  Assert-RealLaunchUnchanged $realLaunchBefore 'the launch checks of studio-check'
} finally {
  Set-Location $cwd
  $env:OML_STUDIO_PORT = $savedPort
  foreach ($n in $launchNames) { [Environment]::SetEnvironmentVariable($n, $launchSaved[$n]) }
  if ($addinJob) { Stop-Job $addinJob -ErrorAction SilentlyContinue; Remove-Job $addinJob -Force -ErrorAction SilentlyContinue }
  if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
  $tokens | ForEach-Object { Remove-Item $_ -ErrorAction SilentlyContinue }
  Restore-LaunchRecord $launchRecord
  Remove-TestWorkFolder $Tmp
}
