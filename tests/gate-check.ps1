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
$names = 'OML_LOG', 'OML_WARM', 'OML_SERVER_USER_VARIABLES', 'OML_SERVER_HOST', 'OML_SERVER_USER', 'OML_SERVER_PASSWORD', 'OML_LIFETIME_HOST', 'OML_LIFETIME_TOKEN', 'OML_STUDIO_PORT', 'OML_ASK', 'OML_RECENT_PROJECTS'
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
  $keys = 'install', 'publish', 'references', 'pull', 'lifetime', 'studio', 'migrate', 'server', 'agents', 'upskill'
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

  # 0. Written once, applied everywhere: no source file reads a profile switch for itself. Every decision goes through
  #    ProjectConfig.Concern (ConcernOf, Gate, Refuse, Adjust, ApplyEnvironment, OffCommands), which reads every project
  #    the line concerns and fails closed; only src/Project/ProjectConfig.cs reads Values itself. A read that decides
  #    nothing is allowed by file, with the reason; a new one fails here until it goes through Concern or is listed.
  $src = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src'))
  $holders = [ordered]@{   # files that may hold a profile's values (ProjectConfig.Load / ProjectConfig.Values), and why
    'AgentFiles.cs'           = 'the agents.models.* ids it writes into the agent files (no decision; its gate is ProjectConfig.Refuse)'
    'Menu\MenuApp.cs'         = 'the settings editor shows and changes the values'
    'Menu\MenuTest.cs'        = 'reads back what the settings editor wrote'
    'Project\CreateCommand.cs' = 'writes the profile of a new project'
    'Map\ImpactText.cs'       = 'reports.language, the language of the impact report text (no decision)'
  }
  $readers = [ordered]@{   # files that name the profile file without ProjectConfig, and why
    'Terminal\TerminalColors.cs' = 'output.color, the colours of the human view, read before anything else loads (no decision)'
    'CodeMode.cs'                = 'finds the project root by the files there (no value read)'
    'Core\Commands.Read.cs'      ='finds the project root by the files there for find over the project (no value read; Core cannot reach ProjectConfig)'
  }
  $rules = @(
    @{ re = '\.On\("|\.List\("ui\.'; what = 'reads a switch or a list setting of one profile'; allow = @('Menu\MenuTest.cs') },
    @{ re = '\.Get\("(commands|checks|hooks|autoApprove|ui|ask|lane|memory|docs|map|migrate|performance|browser|code\.(use|daemon|requireTerminal))\b'; what = 'reads a switch of one profile as text'; allow = @('Menu\MenuTest.cs') },
    @{ re = 'ProjectConfig\.(Load\(|Values\b)'; what = 'holds one profile'; allow = @($holders.Keys) },
    @{ re = '"oml-config\.json"|ReadAllText\(ProjectConfig\.'; what = 'reads the profile file itself'; allow = @($readers.Keys) }
  )
  $found = @()
  foreach ($file in Get-ChildItem $src -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }) {
    $rel = $file.FullName.Substring($src.Length + 1)
    if ($rel -eq 'Project\ProjectConfig.cs') { continue }
    $n = 0
    foreach ($line in [IO.File]::ReadAllLines($file.FullName)) {
      $n++
      $code = ($line -replace '//.*$', '')   # comments name the settings freely
      foreach ($rule in $rules) { if ($code -match $rule.re -and $rule.allow -notcontains $rel) { $found += "src\$($rel):$n $($rule.what): $($line.Trim())" } }
    }
  }
  Require ($found.Count -eq 0) "a profile switch is read outside ProjectConfig.Concern (route it through ProjectConfig.ConcernOf, or list the file here with why it decides nothing):`n$($found -join "`n")"
  Write-Host "ok   gate: no switch is read outside ProjectConfig.Concern ($($holders.Count) files hold values for what decides nothing)"

  # 1. The CLI, with and without --no-profile.
  foreach ($c in $cases) {
    foreach ($extra in @(@(), @('--no-profile'))) {
      $r = Run ($c.a + $extra)
      Require ($r.Exit -eq 2 -and (Refused $r.Json $c.s)) "oml $($c.a + $extra -join ' '): exit $($r.Exit) $($r.Text)"
    }
  }
  Write-Host "ok   gate: $($cases.Count) commands refused by the CLI, with and without --no-profile"
  # oml agents is no command of oml mcp or oml code (an agent does not install agent files), so only the CLI gate applies.
  foreach ($extra in @(@(), @('--no-profile'))) {
    $r = Run (@('agents', 'status', '--dir', $Tmp) + $extra)
    Require ($r.Exit -eq 2 -and (Refused $r.Json 'commands.agents')) "oml agents status $extra : exit $($r.Exit) $($r.Text)"
  }
  Write-Host 'ok   gate: oml agents refused by the CLI, with and without --no-profile'
  # oml upskill reads private agent history: it is no command of oml mcp or oml code either, so only the CLI gate applies.
  foreach ($extra in @(@(), @('--no-profile'))) {
    $r = Run (@('upskill', 'collect', '--dir', $Tmp) + $extra)
    Require ($r.Exit -eq 2 -and (Refused $r.Json 'commands.upskill')) "oml upskill collect $extra : exit $($r.Exit) $($r.Text)"
  }
  # The gate reads the folder collect reads (the last --dir, option values skipped), so a first --dir cannot hide a switched-off project.
  foreach ($more in @(@('--dir', (Split-Path $Tmp), '--dir', $Tmp), @('--match', '--dir', '--dir', $Tmp))) {
    $r = Run (@('upskill', 'collect') + $more)
    Require ($r.Exit -eq 2 -and (Refused $r.Json 'commands.upskill')) "oml upskill collect $more : exit $($r.Exit) $($r.Text)"
  }
  Write-Host 'ok   gate: oml upskill refused by the CLI, with and without --no-profile'

  # 1b. The project --dir names counts (ProjectConfig.GateFolders), as well as the current folder's, on
  # every route: from a folder with no profile, a project with the switches off refuses agents, upskill and watch
  # (also through oml mcp); from this project (all off), a project with them on is not refused.
  $outside = Join-Path ([IO.Path]::GetTempPath()) ('oml-gate-outside-' + [guid]::NewGuid().ToString('N'))
  $projOff = Join-Path $outside 'off'; $projOn = Join-Path ([IO.Path]::GetTempPath()) ('oml-gate-on-' + [guid]::NewGuid().ToString('N'))
  $plain = Join-Path $outside 'plain'
  foreach ($d in (Join-Path $projOff '.oml'), (Join-Path $projOn '.oml'), $plain) { New-Item -ItemType Directory -Force $d | Out-Null }
  Set-Content (Join-Path $projOff '.oml\oml-config.json') '{ "commands": { "agents": false, "upskill": false, "studio": false } }' -Encoding utf8NoBOM
  Set-Content (Join-Path $projOn '.oml\oml-config.json') '{ "commands": { "agents": true, "upskill": true, "studio": true } }' -Encoding utf8NoBOM
  try {
    Push-Location $plain
    try {
      foreach ($c in @(
          @{ a = @('agents', 'status', '--dir', $projOff); s = 'commands.agents' }, @{ a = @('upskill', 'collect', '--dir', $projOff); s = 'commands.upskill' },
          @{ a = @('watch', '--dir', $projOff); s = 'commands.studio' }, @{ a = @('watch', "--dir=$projOff"); s = 'commands.studio' })) {
        $r = Run $c.a
        Require ($r.Exit -eq 2 -and (Refused $r.Json $c.s)) "from a folder with no profile, oml $($c.a -join ' ') must read the --dir project: exit $($r.Exit) $($r.Text)"
      }
      # oml mcp started in the folder with no profile: the write tool reads the --dir project too.
      $psi = [Diagnostics.ProcessStartInfo]::new($Oml); $psi.ArgumentList.Add('mcp'); $psi.UseShellExecute = $false
      $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.WorkingDirectory = $plain
      $dirMcp = [Diagnostics.Process]::Start($psi)
      try {
        $dirMcp.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = 1; method = 'tools/call'; params = @{ name = 'write'; arguments = @{ args = @('watch', '--dir', $projOff) } } } | ConvertTo-Json -Depth 10 -Compress)); $dirMcp.StandardInput.Flush()
        $line = $dirMcp.StandardOutput.ReadLineAsync(); Require ($line.Wait(60000)) 'oml mcp did not answer in 60 s'
        $body = ($line.Result | ConvertFrom-Json).result.content[0].text | ConvertFrom-Json
        Require ($body.exit -eq 2 -and (Refused $body.output 'commands.studio')) "oml mcp write watch --dir <a project with commands.studio off>: $($line.Result)"
      } finally { try { $dirMcp.StandardInput.Close() } catch { }; if (-not $dirMcp.WaitForExit(10000)) { try { $dirMcp.Kill($true) } catch { } } }
    } finally { Pop-Location }
    # Fail closed (this used to pass the line): from a project with a switch off, a --dir naming a project with it on is
    # refused too; the current folder's project counts as well as every --dir one.
    foreach ($c in @(
        @{ a = @('agents', 'status', '--dir', $projOn); s = 'commands.agents'; at = $Tmp }, @{ a = @('upskill', 'collect', '--dir', $projOn); s = 'commands.upskill'; at = $projOff },
        @{ a = @('watch', '--dir', $projOn); s = 'commands.studio'; at = $projOff })) {
      Push-Location $c.at
      try { $r = Run $c.a } finally { Pop-Location }
      Require ($r.Exit -eq 2 -and (Refused $r.Json $c.s)) "oml $($c.a -join ' ') from a project with $($c.s) off must be refused although the --dir project has it on: exit $($r.Exit) $($r.Text)"
    }
    # A command with no --dir of its own cannot be pointed at a folder with no profile (pull, migrate), and no --dir form
    # hides the current folder's project: --dir=, an empty --dir after a real one, a value that looks like an option, a
    # --dir after a literal -- (upskill reads it).
    foreach ($c in @(
        @{ a = @('pull', 'M', '--dir', $plain); s = 'commands.pull'; at = $Tmp }, @{ a = @('pull', 'M', "--dir=$plain"); s = 'commands.pull'; at = $Tmp },
        @{ a = @('migrate', 'plan', '--out', '--dir', (Join-Path $plain 'Old.oml'), '--name', 'NewMod'); s = 'commands.migrate'; at = $Tmp },
        @{ a = @('upskill', 'collect', '--match', '--', '--dir', $projOff); s = 'commands.upskill'; at = $plain },
        @{ a = @('upskill', 'collect', '--dir', $plain, '--dir', '--x'); s = 'commands.upskill'; at = $projOff })) {
      New-Item -ItemType Directory -Force $c.at | Out-Null
      Push-Location $c.at
      try { $r = Run $c.a } finally { Pop-Location }
      Require ($r.Exit -eq 2 -and (Refused $r.Json $c.s)) "oml $($c.a -join ' ') in $($c.at) must be refused: exit $($r.Exit) $($r.Text)"
    }
  } finally {
    Remove-Item -Recurse -Force $outside, $projOn -ErrorAction SilentlyContinue
  }
  Write-Host 'ok   gate: fails closed: the current folder and every --dir project count (agents, upskill, watch --dir/--dir=, pull and migrate with --dir, oml mcp)'

  # 1c. --help or -h anywhere only prints the usage, for every command (CommandTable.OnlyHelp): the gate lets it by, and
  # nothing runs, also where -h stands as an option's value (review --server --keep -h, check --team T -h).
  foreach ($a in @(@('install', '--help'), @('pull', 'M', '-h'), @('lifetime', 'environments', '--help'), @('migrate', '-h'),
      @('review', '--server', 'M', '3', '4', '--keep', '-h'), @('review', '--server', '-h', '1', '2'), @('check', '--team', 'T', '-h'), @('server', 'pull', 'M', '--help'))) {
    $r = Run $a
    Require ($r.Exit -eq 0 -and $r.Json.setting -eq $null -and $r.Text -notmatch 'is off for this project' -and $r.Text -match "oml $($a[0])") "oml $($a -join ' ') only prints the usage: exit $($r.Exit) $($r.Text)"
  }
  Write-Host 'ok   gate: --help or -h anywhere only prints the usage (the gate lets it by; nothing runs)'

  # 1d. The other decisions read the profile the same way (ProjectConfig.Concern), fail closed: checks.*, ui.targets and
  # ui.themes (the launcher's Adjust) refuse when the current folder's project or any --dir project turns them off or
  # does not support the size or theme, or cannot be read; a hook guard holds when the folder oml runs in has it on,
  # whatever folder the payload names. Each refused line would fail on its own arguments anyway, so nothing starts.
  $cfg = Join-Path ([IO.Path]::GetTempPath()) ('oml-gate-cfg-' + [guid]::NewGuid().ToString('N'))
  $pOn = Join-Path $cfg 'on'; $pOff = Join-Path $cfg 'off'; $pNarrow = Join-Path $cfg 'narrow'; $pBroken = Join-Path $cfg 'broken'
  foreach ($d in $pOn, $pOff, $pNarrow, $pBroken) { New-Item -ItemType Directory -Force (Join-Path $d '.oml') | Out-Null }
  Set-Content (Join-Path $pOn '.oml\oml-config.json') '{ "checks": { "browser": true, "testScenarios": true }, "ui": { "targets": ["desktop", "tablet", "phone"], "themes": ["light", "dark"] } }' -Encoding utf8NoBOM
  Set-Content (Join-Path $pOff '.oml\oml-config.json') '{ "checks": { "browser": false, "testScenarios": false }, "hooks": { "bigDocs": false } }' -Encoding utf8NoBOM
  Set-Content (Join-Path $pNarrow '.oml\oml-config.json') '{ "ui": { "targets": ["desktop"], "themes": ["light"] } }' -Encoding utf8NoBOM
  Set-Content (Join-Path $pBroken '.oml\oml-config.json') '{ broken' -Encoding utf8NoBOM
  try {
    foreach ($c in @(
        @{ at = $pOn; a = @('browser', 'page', '--dir', $pOff); m = 'checks\.browser is off' }, @{ at = $pOff; a = @('browser', 'page', '--dir', $pOn); m = 'checks\.browser is off' },
        @{ at = $pOn; a = @('test', 'scenarios', 'A.oml', 'B.oml', '--dir', $pOff); m = 'checks\.testScenarios is off' }, @{ at = $pOff; a = @('test', 'scenarios', 'A.oml', 'B.oml', '--dir', $pOn); m = 'checks\.testScenarios is off' },
        @{ at = $pOn; a = @('browser', 'page', '--width', '390', '--dir', $pNarrow); m = 'ui\.targets' }, @{ at = $pNarrow; a = @('browser', 'page', '--width', '390', "--dir=$pOn"); m = 'ui\.targets' },
        @{ at = $pOn; a = @('test', 'scenarios', 'A.oml', 'B.oml', '--theme', 'dark', '--dir', $pNarrow); m = 'ui\.themes' }, @{ at = $pNarrow; a = @('browser', 'page', '--theme', 'dark', '--dir', $pOn); m = 'ui\.themes' },
        @{ at = $pOn; a = @('browser', 'page', '--dir', $pBroken); m = 'cannot be read' }, @{ at = $pBroken; a = @('test', 'scenarios', 'A.oml', 'B.oml', '--width', '1366'); m = 'cannot be read' })) {
      Push-Location $c.at
      try { $r = Run $c.a } finally { Pop-Location }
      Require ($r.Exit -eq 2 -and $r.Json.error -match $c.m) "oml $($c.a -join ' ') in $($c.at) must be refused ($($c.m)): exit $($r.Exit) $($r.Text)"
    }
    # What every concerned project supports passes the profile (and then fails on its own missing files; no warm worker).
    $env:OML_WARM = '0'
    Push-Location $pOn
    try { $r = Run @('test', 'scenarios', 'A.oml', 'B.oml', '--width', '1366', '--theme', 'light', '--dir', $pNarrow) } finally { Pop-Location; $env:OML_WARM = $null }
    Require ($r.Json.error -notmatch 'ui\.(targets|themes)|checks\.|cannot be read') "a size and theme every project supports must pass: $($r.Text)"
    # A hook guard (hooks.bigDocs): the folder the hook runs in has it on, the payload's folder off: still refused.
    Push-Location $pOn
    try { $out = (@{ tool_name = 'Read'; cwd = $pOff; tool_input = @{ file_path = 'skill/reference/commands.md' } } | ConvertTo-Json -Compress) | & $Oml hooks check 2>$null; $hookExit = $LASTEXITCODE } finally { Pop-Location }
    Require ($hookExit -eq 2) "hooks.bigDocs on where the hook runs must refuse the read although the payload's folder has it off: exit $hookExit $out"
  } finally { Remove-Item -Recurse -Force $cfg -ErrorAction SilentlyContinue }
  Write-Host 'ok   gate: checks.*, ui.targets, ui.themes and hook guards fail closed across the current folder and every --dir project (and a profile that cannot be read)'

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
    # oml code run went through the folder's daemon, which keeps this oml.exe (its oml server) until it idles out.
    Push-Location $Tmp; try { & $Oml code daemon stop --json 2>&1 | Out-Null } finally { Pop-Location }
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
