param([string]$Oml, [string]$Tmp)
# oml's Service Studio MCP client against a local mock (tests/studio-mock.ps1), never a real Service Studio:
# an early contract 1 build (listApps) and a newer one (listOpenModules, searchApps, openModule, "MCP contract 2").
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'studio'
function Assert($ok, $what) { if (-not $ok) { throw $what } }
$savedPort = $env:OML_STUDIO_PORT
# The agent and CI variables (Prompt.AgentVariables) are cleared for the launch part: --ask counts only without them.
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

  # 4. oml never opens Service Studio in bulk or without a person (the incident of 46 windows): a .oml file is opened in
  #    Service Studio only when a person is present (--ask / OML_ASK or a console, each without an agent or CI variable, or
  #    oml mcp's approved gated call), one
  #    launch at a time on this machine. The launcher is a fake (OML_STUDIO_OPEN_WITH, a .cmd that writes the file it was
  #    given): no real Service Studio is ever started, and the lock name is private to this test.
  $omlFile = Join-Path $Fixtures 'r0.oml'
  Require-TestFile $omlFile
  $launcher = Join-Path $Tmp 'fake-open.cmd'; $launched = Join-Path $Tmp 'launched.txt'
  Set-Content -LiteralPath $launcher -Value "@echo %~1>>`"$launched`"" -Encoding ascii
  function Launches { if (Test-Path -LiteralPath $launched) { @(Get-Content -LiteralPath $launched | ForEach-Object { $_.Trim() } | Where-Object { $_ }) } else { @() } }
  foreach ($n in $launchNames) { Remove-Item -LiteralPath "Env:$n" -ErrorAction SilentlyContinue }
  $env:OML_WARM = '0'; $env:OML_STUDIO_OPEN_WITH = $launcher; $env:OML_STUDIO_OPEN_WAIT = '4'; $env:OML_STUDIO_LAUNCH_LOCK = [guid]::NewGuid().ToString('N')
  # An agent (stdout is a pipe, no --ask, no approval): publish and references of a file refuse, nothing is launched.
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
  # --ask (the flag or OML_ASK) with an agent or CI variable set is no person (the gates' rule, ProjectConfig.PersonAtTerminal).
  foreach ($agent in 'CLAUDECODE', 'CI') {
    Set-Item -LiteralPath "Env:$agent" -Value '1'
    $r = Run 1 @('publish', $omlFile, '--ask')
    Assert ($r.Exit -eq 2 -and $r.Out -match 'in Service Studio yourself') "publish --ask with $agent set: $($r.Out)"
    $env:OML_ASK = '1'
    $r = Run 1 @('references', $omlFile)
    Assert ($r.Exit -eq 2 -and $r.Out -match 'in Service Studio yourself') "references with OML_ASK and $agent set: $($r.Out)"
    Remove-Item Env:OML_ASK; Remove-Item -LiteralPath "Env:$agent"
  }
  # OML_GATED_APPROVED set by the caller is no approval: it counts only in the child oml mcp started itself.
  $env:OML_GATED_APPROVED = '1'
  foreach ($verb in 'publish', 'references') {
    $r = Run 1 @($verb, $omlFile)
    Assert ($r.Exit -eq 2 -and $r.Out -match 'in Service Studio yourself') "$verb with a self-set OML_GATED_APPROVED: $($r.Out)"
  }
  Remove-Item Env:OML_GATED_APPROVED
  Assert (@(Launches).Count -eq 0) "--ask with an agent variable or a self-set approval launched Service Studio: $(Launches)"
  Write-Host 'ok   studio launch: --ask with an agent or CI variable, and OML_GATED_APPROVED set by the caller, are refused; nothing launched'
  # A person (--ask): the launch happens (the fake launcher gets the file); the fake never opens the module, so the wait ends.
  $env:OML_ASK = '1'
  $r = Run 1 @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Out -match "did not open 'Reg' within 4 seconds") "person path: $($r.Out)"
  Assert (@(Launches).Count -eq 1 -and @(Launches)[0] -eq $omlFile) "person path: the launcher got [$((Launches) -join '|')] count $(@(Launches).Count) expected [$omlFile]"
  Remove-Item Env:OML_ASK
  # The approved gated call of oml mcp is a person's call too: oml mcp sets OML_GATED_APPROVED for its own gated child,
  # which checks that its parent is that oml mcp. An agent variable around the server does not change that.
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
    Assert ($m.id -eq 2 -and $text -match "did not open 'Reg'") "approved gated call through oml mcp: $text"
    Assert (@(Launches).Count -eq 2) "approved gated call through oml mcp: launches $(Launches)"
  } finally {
    try { $mcp.StandardInput.Close() } catch { }
    if (-not $mcp.WaitForExit(30000)) { Stop-Process -Id $mcp.Id -Force -ErrorAction SilentlyContinue }
  }
  Remove-Item Env:CLAUDECODE
  Write-Host 'ok   studio launch: a person (--ask, no agent variable) and the approved gated call of oml mcp launch, once per call'
  # One launch at a time: while A waits for its module to open, B is refused and launches nothing.
  $env:OML_ASK = '1'; $env:OML_STUDIO_OPEN_WAIT = '30'; $env:OML_STUDIO_PORT = "$($port + 1)"
  $a = Start-Process -FilePath $Oml -ArgumentList 'publish', "`"$omlFile`"" -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $Tmp 'a.out') -RedirectStandardError (Join-Path $Tmp 'a.err')
  try {
    $deadline = (Get-Date).AddSeconds(60)
    while (@(Launches).Count -lt 3 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    Assert (@(Launches).Count -eq 3) "the first of two launches did not start: $(Launches)"
    $r = Run 1 @('publish', $omlFile)
    Assert ($r.Exit -eq 2 -and $r.Out -match 'Another launch of Service Studio is starting') "a second launch while one is starting: $($r.Out)"
    Assert (@(Launches).Count -eq 3) "the second launch started Service Studio too: $(Launches)"
    $r = Run 1 @('references', $omlFile)
    Assert ($r.Exit -eq 2 -and $r.Out -match 'Another launch of Service Studio is starting') "references while a launch is starting: $($r.Out)"
  } finally { if (-not $a.HasExited) { if (-not $a.WaitForExit(60000)) { Stop-Process -Id $a.Id -Force -ErrorAction SilentlyContinue } } }
  Assert ($a.ExitCode -eq 2 -and (Get-Content -LiteralPath (Join-Path $Tmp 'a.out') -Raw) -match "did not open 'Reg' within 30 seconds") "the first launch ends with its own timeout: exit $($a.ExitCode)"
  # The slot is free again once A has ended.
  $env:OML_STUDIO_OPEN_WAIT = '2'
  $r = Run 1 @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Out -match "did not open 'Reg'" -and @(Launches).Count -eq 4) "the slot after the first launch ended: $($r.Out) $(Launches)"
  Write-Host 'ok   studio launch: a second concurrent launch is refused and starts nothing; the slot is free when the first ends'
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
  Remove-TestWorkFolder $Tmp
}
