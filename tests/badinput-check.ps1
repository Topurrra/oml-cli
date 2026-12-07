# Checks that no command crashes on a bad file or folder argument: a missing file, a file in a missing folder, an empty
# file, a file with the wrong extension and a path with spaces. A command passes when it exits 1 or 2 and prints no .NET
# crash (no "Unhandled exception", no stack frame lines, no "System." exception type). Each run has 60 s, so a hang fails.
# The commands come from the `oml ` lines of `oml help --all`; a command that is neither tested here nor in $skip fails the
# check, so a new command cannot slip by without a decision. Needs PowerShell 7.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
function Require($condition, $message) { if (-not $condition) { throw $message } }

# Not run, and why: these start a server, open a window, or reach the network, Service Studio's MCP server or LifeTime.
$skip = [ordered]@{
  'create'         = 'makes a project folder in the current folder; tests/create-check.ps1 covers its bad inputs'
  'skill'          = 'rewrites a project''s skill/ folder; tests/create-check.ps1 covers it'
  'dashboard'      = 'starts a web server'
  'plugin'         = 'takes no module path (export --out writes a folder); tests/plugin-check.ps1 covers its bad inputs'
  'show-change'    = 'starts a web server'
  'upskill'        = 'reads the agent session history of this machine (every harness) and writes .upskill/ with --write; tests/upskill-check.ps1 covers it on a made-up home folder'
  'afk'            = 'plan writes .afk in the project folder and runs oml on the modules it finds; tests/afk-check.ps1 covers its refusals'
  'context'        = 'takes a module name and reads the stored map and the project memory, not a path; tests/context-check.ps1 covers its inputs'
  'explorer-menu'  = 'writes Explorer registry entries'
  'lifetime'       = 'reaches the LifeTime server'
  'server'         = 'reaches the platform server; tests/server-check.ps1 covers its bad inputs against a local mock'
  'publish'        = 'publishes through Service Studio'
  'references'     = 'refreshes references through Service Studio'
  'pull'           = 'reads a module from Service Studio'
  'studio'         = 'reaches Service Studio''s MCP server'
  'watch'          = 'reaches Service Studio''s MCP server and downloads modules into .oml/watch; tests/watch-check.ps1 covers its bad input against a mock'
  'browser'        = 'browser start/record/run/page/look/sweep/diff/try start or attach to a browser and reach a running app; browser stop only closes one; browser raw needs a session (tests/qa-check.ps1 covers its refusals)'
  'outsystems-docs' = 'outsystems-docs fetch/update download from GitHub (outsystems-docs status takes no path)'
  'hooks'          = 'hooks install/remove change the project''s Claude settings'
  'agents'         = 'agents install/remove write and delete agent files in the project folder (tests/agents-check.ps1 covers it)'
  'version'        = 'takes no path'
  'templates'      = 'takes no path'
  'expression'     = 'takes no path'
  'model-types'    = 'takes no path'
  'widget-types'   = 'takes no path'
  'selftest'       = 'takes no path and runs for minutes'
  'doctor'         = 'takes no path'
  'explain-warning' = 'takes no path'
  'menu'           = 'interactive: reads the keyboard; tests/menu-check.ps1 covers it'
  'mcp'            = 'takes no path: a server on stdin; tests/mcp-check.ps1 covers bad args and refusals'
  'code'           = 'starts Python; tests/code-check.ps1 covers a missing program file, a bad .oml/codemode.json and a missing Python'
  # map build is tested below; the map queries (overview, uses, impact, data, api, list) take names, not paths.
}
# A template that starts with ! writes to {p}: there a missing file or a wrong extension may simply succeed (exit 0), and
# only a missing folder must fail.
# A template that starts with ~ reads {p} as plain text (or only uses its folder): an empty file, a file of any extension
# and a path with spaces are valid input there, so exit 0 is right; a missing file or folder must still fail.
# command key (first word, or first two for these) -> argument lists. {p} is the path under test, with the extension
# named in $ext for the key; {o} is an output path in an existing folder. One list per argument shape worth trying.
$two = 'app', 'extension', 'test', 'translations', 'font', 'team-rules', 'memory', 'spec', 'learn'
$shapes = [ordered]@{
  'new'                    = @('!new {p}', 'new {p} --template {p}', 'new {o} --from-template {p}')
  'app list'               = @('app list {p}')
  'app extract'            = @('app extract {p} {o}')
  'app check'              = @('app check {p} --producers {p}')
  'app pack'               = @('app pack {p} --name X {p}')
  'extension inspect'      = @('extension inspect {p}')
  'extension new'          = @('!extension new {p} --name X', 'extension new {o} --name X --spec {p}')
  'inspect'                = @('inspect {p} --own', 'inspect --in {p}')
  'describe'               = @('describe {p} Foo', 'describe {o} Foo --in {p}')
  'find'                   = @('find Foo {p}', 'find {p} --text hello', 'find Foo --in {p}')
  'stats'                  = @('stats {p}')
  'header'                 = @('header {p}', 'header --diff {p} {p}')
  'architecture'           = @('architecture --in {p}', 'architecture --in {p} --out {p}', 'architecture --in {p} --publish-order')
  'check'                  = @('check {p}', 'check --in {p}', 'check --diff {p} {p}', '!check --init-rules --out {p}')
  'review'                 = @('review {p} {p}')
  'openapi'                = @('openapi {p}')
  'query'                  = @('query {p} Root{Name}', 'query {p} --fields ESpace')
  'test bdd'               = @('test bdd {p} Foo --bdd {p}')
  'test scenarios'         = @('test scenarios {p} {p}', 'test scenarios {p} {o}')

  'test data'              = @('test data module {p} --entity A:B:C', 'test data create Contact --file {p}')
  'flow'                   = @('flow {p} Foo')
  'tree'                   = @('tree {p} Foo')
  'validate'               = @('validate {p}')
  'apply'                  = @('apply {p} {p} {o}', 'apply --batch {p}')
  'tidy'                   = @('tidy {p} {o}')
  'spec'                   = @('spec check {p}', 'spec check {p} --module {p}', '!spec schema --out {p}')
  'doc'                    = @('doc --search hello --in {p}', '~doc read {p}')
  'team-rules'             = @('team-rules add {p}', 'team-rules remove {p}')
  'memory'                 = @('~memory init --module {p}', 'memory init --dir {p}', 'memory doctor --module {p}', 'memory doctor --file {p}')
  'batch'                  = @('batch {p}')
  'translations export'    = @('translations export {p} {o}')
  'install'                = @('install {p} {p}', 'install --batch {p}')
  'font woff2'             = @('font woff2 {p}')
  'font batch'             = @('font batch {p}')
  'image'                  = @('image {p}', 'image batch {p}', 'image {p} --to svg')
  'log'                    = @('~log summary --file {p}')
  'learn'                  = @('~learn report --file {p}', 'learn report --check {p}', '~learn propose --file {p}')
  'map'                    = @('map build badinput --in {p}')
  'mock'                   = @('mock --all --personas {p}')
  'export'                 = @('export {p} Foo')
  'migrate'                = @('migrate plan {p} --name X', 'migrate status {p} {p}', 'migrate check {p} {p}')
  'config'                 = @('config show --dir {p}')
}
# The extension a path argument should have, by the first word of the shape (default .oml).
$ext = @{ 'app' = '.oap'; 'extension' = '.xif'; 'spec' = '.json'; 'batch' = '.json'; 'apply' = '.json'; 'log' = '.jsonl'; 'learn' = '.jsonl'; 'mock' = '.json';
          'font' = '.ttf'; 'image' = '.png'; 'team-rules' = '.md'; 'translations' = '.oml'; 'architecture' = '.oml' }

# 1. Every command of `oml help --all` is tested or skipped on purpose.
$helpLines = @(& $Oml help --all | Where-Object { $_ -match '^oml ' })
$commands = $helpLines | ForEach-Object {
  $w = ($_ -replace '^oml ', '') -split '[\s|]+'
  if ($two -contains $w[0] -and $w.Count -gt 1 -and $w[1] -match '^[a-z0-9-]+$') { "$($w[0]) $($w[1])" } else { $w[0] }
} | Sort-Object -Unique
$unknown = @($commands | Where-Object { $first = ($_ -split ' ')[0]; -not $skip.Contains($first) -and -not $shapes.Contains($_) -and -not $shapes.Contains($first) })
Require ($unknown.Count -eq 0) "badinput: commands in oml help --all that this check neither tests nor skips: $($unknown -join ', ')"
Write-Host "ok   badinput: $($commands.Count) help commands accounted for ($($skip.Count) skipped by design)"

$dir = Join-Path $Tmp ('badinput-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $dir | Out-Null
$env:OML_MAPS = Join-Path $dir 'maps' # map build must never write the person's maps

# Runs oml with a time limit; returns the exit code and all text.
function Invoke-Oml([string[]]$arguments, [string]$work) {
  $info = [Diagnostics.ProcessStartInfo]::new($Oml)
  foreach ($a in $arguments) { $info.ArgumentList.Add($a) }
  $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true; $info.RedirectStandardInput = $true
  $info.UseShellExecute = $false; $info.CreateNoWindow = $true
  $info.WorkingDirectory = $work
  $process = [Diagnostics.Process]::Start($info)
  $process.StandardInput.Close()
  $out = $process.StandardOutput.ReadToEndAsync(); $err = $process.StandardError.ReadToEndAsync()
  if (-not $process.WaitForExit(60000)) {
    try { $process.Kill($true) } catch { }   # this process only: the one started just above
    return @{ Code = -999; Text = 'TIMEOUT after 60 s' }
  }
  $process.WaitForExit()
  return @{ Code = $process.ExitCode; Text = $out.Result + "`n" + $err.Result }
}

try {
  $bad = New-Object System.Collections.Generic.List[string]
  $runs = 0
  foreach ($shape in $shapes.Keys) {
    foreach ($template in $shapes[$shape]) {
      $first = ($template -split ' ')[0]
      $e = if ($ext.ContainsKey($first)) { $ext[$first] } else { '.oml' }
      $output = $template.StartsWith('!')
      if ($output) { $template = $template.Substring(1) }
      $text = $template.StartsWith('~')
      if ($text) { $template = $template.Substring(1) }
      foreach ($case in 'missing file', 'file in missing folder', 'empty file', 'wrong extension', 'path with spaces') {
        # A fresh folder per run, so nothing one command writes (a store, an output) changes what the next one sees.
        $work = Join-Path $dir ('r' + $runs)
        New-Item -ItemType Directory -Force (Join-Path $work 'with space'), (Join-Path $work 'out') | Out-Null
        $path = switch ($case) {
          'missing file'           { Join-Path $work "nope$e" }
          'file in missing folder' { Join-Path $work "nofolder\x$e" }
          'empty file'             { $f = Join-Path $work "empty$e"; [IO.File]::WriteAllBytes($f, [byte[]]@()); $f }
          'wrong extension'        { $f = Join-Path $work 'wrong.txt'; [IO.File]::WriteAllText($f, 'this is not a module'); $f }
          'path with spaces'       { $f = Join-Path $work "with space\a b$e"; [IO.File]::WriteAllText($f, 'this is not a module'); $f }
        }
        $arguments = @($template -split ' ' | ForEach-Object { $_ -replace '\{p\}', $path -replace '\{o\}', (Join-Path $work "out\o$e") })
        $r = Invoke-Oml $arguments $work
        $runs++
        $problem = $null
        $mayWrite = ($output -and $case -ne 'file in missing folder') -or ($text -and $case -notin 'missing file', 'file in missing folder')
        # A command over several inputs may report the bad one inside its JSON result and exit 0 (inspect --in, find --in, architecture --in).
        if ($r.Code -eq 0 -and $r.Text -match '"(problems|warnings|error)"\s*:\s*\[?\s*(\{|")') { $mayWrite = $true }
        if ($r.Code -ne 1 -and $r.Code -ne 2 -and -not ($mayWrite -and $r.Code -eq 0)) { $problem = "exit $($r.Code), not 1 or 2" }
        elseif ($r.Text -match 'Unhandled exception') { $problem = 'Unhandled exception' }
        elseif ($r.Text -match '(?m)^\s+at \S') { $problem = 'stack frame lines' }
        elseif ($r.Text -match 'System\.[A-Za-z.]*(Exception|Error)\b') { $problem = 'a System. exception type' }
        if ($problem) {
          $line = ($r.Text -split "`n" | Where-Object { $_.Trim() } | Select-Object -First 1)
          $bad.Add("oml $template [$case]: $problem ($line)")
        }
        Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
      }
    }
  }
  if ($bad.Count -gt 0) { $bad | ForEach-Object { Write-Host "     $_" } }
  Require ($bad.Count -eq 0) "badinput: $($bad.Count) of $runs runs crashed or hung"
  Write-Host "ok   badinput: $runs runs on bad paths, none crashed (exit 1 or 2, no stack trace)"

  # 2. --help or -h anywhere prints the usage of every command and runs nothing (CommandTable.OnlyHelp, which the gates
  #    and oml mcp's read tool rely on): each command and subcommand of `oml help --all`, with the flag last, after a
  #    word, and before one. In an empty folder, so a line that ran anyway would leave a file here.
  $helpDir = Join-Path $dir 'help'
  New-Item -ItemType Directory -Force $helpDir | Out-Null
  $heads = [Collections.Generic.List[string]]::new()
  foreach ($l in $helpLines) {
    $w = @($l.Substring(4) -split ' ' | Where-Object { $_ })
    if ($w.Count -eq 0 -or $w[0] -notmatch '^[a-z][a-z-]*$') { continue }
    if (-not $heads.Contains($w[0])) { $heads.Add($w[0]) }
    if ($w.Count -gt 1 -and $w[1] -match '^[a-z][a-z-]*$' -and -not $heads.Contains("$($w[0]) $($w[1])")) { $heads.Add("$($w[0]) $($w[1])") }
  }
  $lines = foreach ($h in $heads) { foreach ($tail in @('--help'), @('x', '-h'), @('-h', 'x')) { , (@($h -split ' ') + $tail) } }
  $answers = $lines | ForEach-Object -ThrottleLimit 8 -Parallel {
    Set-Location $using:helpDir
    $env:OML_LOG = '0'
    $text = (& $using:Oml @_ 2>&1 | Out-String)
    [pscustomobject]@{ Line = $_ -join ' '; First = $_[0]; Code = $LASTEXITCODE; Text = $text }
  }
  $wrong = @($answers | Where-Object { $_.Code -ne 0 -or $_.Text -match 'Unknown (option|command)|Unhandled exception' -or $_.Text -notmatch "(oml(\.exe)? $([regex]::Escape($_.First))\b|usage: .*$([regex]::Escape($_.First)))" })
  if ($wrong.Count -gt 0) { $wrong | ForEach-Object { Write-Host "     oml $($_.Line): exit $($_.Code) $(($_.Text -split "`n" | Select-Object -First 2) -join ' ')" } }
  Require ($wrong.Count -eq 0) "badinput: $($wrong.Count) of $($answers.Count) help lines did not print the usage"
  $left = @(Get-ChildItem $helpDir -Force -Recurse | Where-Object { $_.Name -ne '.oml' -and $_.FullName -notmatch '\\\.oml(\\|$)' })
  Require ($left.Count -eq 0) "badinput: a help line wrote $($left.FullName -join ', ')"
  Write-Host "ok   badinput: $($answers.Count) help lines ($($heads.Count) commands and subcommands; --help last, -h after and before a word) print the usage and run nothing"

  # 3. A subcommand's help is only its own lines (oml map impact --help: the map impact line); the command alone, a
  #    word that is no subcommand, or -h before the subcommand gives every line of the command. Commands that print a
  #    fuller help of their own (CommandTable OwnHelp) and lifetime (its own usage text) are left out.
  $own = @('help', 'spec', 'doc', 'explain-warning', 'code', 'lifetime')
  $narrow = [Collections.Generic.List[string]]::new()
  $subs = 0
  foreach ($a in $answers) {
    $w = @($a.Line -split ' ')
    if ($w[0] -in $own) { continue }
    $cmd = [regex]::Escape($w[0])
    $printed = @($a.Text -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -match "^oml $cmd( |$)" })
    $all = @($helpLines | ForEach-Object { $_.Trim() } | Where-Object { $_ -match "^oml $cmd( |$)" })
    $sub = if ($w.Count -ge 2 -and $w[1] -cmatch '^[a-z][a-z-]*$') { $w[1] } else { $null }
    $subLines = if ($sub) { @($all | Where-Object { $_ -match "^oml $cmd $([regex]::Escape($sub))( |$)" }) } else { @() }
    $want = if ($subLines.Count -gt 0) { $subs++; $subLines } else { $all }
    if (($printed -join "`n") -cne ($want -join "`n")) { $narrow.Add("oml $($a.Line): printed $($printed.Count) usage lines of $($w[0]), expected $($want.Count)") }
  }
  if ($narrow.Count -gt 0) { $narrow | Select-Object -First 15 | ForEach-Object { Write-Host "     $_" } }
  Require ($narrow.Count -eq 0) "badinput: $($narrow.Count) help lines printed other usage lines than their command or subcommand"
  Require ($subs -gt 0) 'badinput: no subcommand help line was checked'
  Write-Host "ok   badinput: $subs subcommand help lines print only their own usage lines; the others print every line of their command"

  # 4. oml help <command> [<subcommand>] (and the quoted "<command> <subcommand>") prints the lines that
  #    oml <command> [<subcommand>] --help prints (oml help map impact: the map impact line alone).
  $helpOf = @{}
  foreach ($a in $answers) { if ($a.Line.EndsWith(' --help')) { $helpOf[$a.Line.Substring(0, $a.Line.Length - 7)] = $a.Text } }
  $asks = foreach ($h in $heads) {
    if (@($h -split ' ')[0] -in $own) { continue }
    , (@('help') + @($h -split ' '))
    if ($h.Contains(' ')) { , @('help', $h) }
  }
  $said = $asks | ForEach-Object -ThrottleLimit 8 -Parallel {
    Set-Location $using:helpDir
    $env:OML_LOG = '0'
    $text = (& $using:Oml @_ 2>&1 | Out-String)
    [pscustomobject]@{ Head = ($_[1..($_.Count - 1)] -join ' '); Line = ($_ | ForEach-Object { if ($_.Contains(' ')) { "`"$_`"" } else { $_ } }) -join ' '; Code = $LASTEXITCODE; Text = $text }
  }
  $differ = [Collections.Generic.List[string]]::new()
  foreach ($s in $said) {
    $cmd = [regex]::Escape(@($s.Head -split ' ')[0])
    $got = @($s.Text -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -match "^oml $cmd( |$)" })
    $want = @($helpOf[$s.Head] -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -match "^oml $cmd( |$)" })
    if ($s.Code -ne 0 -or $want.Count -eq 0 -or ($got -join "`n") -cne ($want -join "`n")) { $differ.Add("oml $($s.Line): exit $($s.Code), $($got.Count) usage lines; oml $($s.Head) --help prints $($want.Count)") }
  }
  if ($differ.Count -gt 0) { $differ | Select-Object -First 15 | ForEach-Object { Write-Host "     $_" } }
  Require ($differ.Count -eq 0) "badinput: $($differ.Count) oml help lines printed other usage lines than the same command's --help"
  Write-Host "ok   badinput: $(@($said).Count) oml help lines (command, subcommand, quoted) print what the command's --help prints"

  # 5. An option a command does not have: exit 2 and the closest real option (spelling, or a word agents use for it:
  #    --output and --html for --out, --folder for --in or --dir), in Core and in the launcher alike; no option close:
  #    every option of the command, whole. In an empty folder, so a line that ran anyway would leave a file here.
  $optDir = Join-Path $dir 'options'
  New-Item -ItemType Directory -Force $optDir | Out-Null
  $m = Join-Path $optDir 'none.oml'
  $guesses = @(
    @(@('find', 'Foo', '--folder', $optDir), '--in'), @(@('check', $m, '--output', (Join-Path $optDir 'r.html')), '--out'),
    @(@('describe', $m, 'Foo', '--output', 'x.sql'), '--out'), @(@('inspect', $m, '--onlyy', 'entities'), '--only'),
    @(@('tidy', $m, '--flow', 'A*'), '--flows'), @(@('watch', '--folder', $optDir), '--dir'), @(@('spec', 'schema', '--output', 'x.json'), '--out'),
    @(@('doc', 'read', 'x.docx', '--outt', 'x.md'), '--out'), @(@('hooks', 'status', '--agnet', 'claude'), '--agent'),
    @(@('map', 'brief', '--modul', 'Y'), '--module'), @(@('doctor', '--txt'), '--text'), @(@('learn', 'report', '--fiel', 'x.jsonl'), '--file'),
    @(@('query', $m, 'Root { Name }', '--max', '5'), '--limit'), @(@('map', 'uses', 'X', '--projec', 'p'), '--project')
  )
  $missed = foreach ($g in $guesses) {
    $r = Invoke-Oml $g[0] $optDir
    if ($r.Code -ne 2 -or $r.Text -notmatch ('[Dd]id you mean ' + [regex]::Escape($g[1]) + '\?')) { "oml $($g[0] -join ' '): exit $($r.Code) $(($r.Text -split "`n" | Select-Object -First 2) -join ' ')" }
  }
  if ($missed) { $missed | ForEach-Object { Write-Host "     $_" } }
  Require (@($missed).Count -eq 0) "badinput: $(@($missed).Count) of $($guesses.Count) unknown options without the closest real one"
  # No close option: the whole list, and an option where the command has none says so.
  $r = Invoke-Oml @('tidy', $m, '--bogus') $optDir
  Require ($r.Code -eq 2 -and $r.Text -match 'Its options: --flows' -and $r.Text -match 'oml tidy <module\.oml>') "badinput: tidy --bogus: $($r.Text)"
  $r = Invoke-Oml @('flow', $m, 'X', '--depth', '2') $optDir
  Require ($r.Code -eq 2 -and $r.Text -match 'oml flow takes no option' -and $r.Text -match 'oml flow <module\.oml> <Action>') "badinput: flow --depth: $($r.Text)"
  # Never the refused option back, nor one the subcommand refuses: map uses has --project only (not build's --in or
  # --app, impact's --force, brief's --module); find's name form has no --top (find --text has); a known option without
  # its value says so; the module as --module where it is the first argument gives the call in the right order.
  $loops = @(
    @(@('map', 'uses', 'X', '--in', 'modules'), 'Its options: --project\.'), @(@('map', 'uses', 'X', '--app', 'Foo'), 'Its options: --project\.'),
    @(@('map', 'uses', 'X', '--forc'), 'Its options: --project\.'), @(@('map', 'data', 'E', '--htm', 'x.html'), 'Its options: --project\.'),
    @(@('map', 'uses', 'X', '--module', 'Y'), 'for oml map brief only'),
    @(@('find', 'Foo', '--top', '5'), 'Unknown option --top for oml find here: it goes with another form\..+--text'), @(@('find', 'Foo', '--limit', '5'), 'Its options: --in\.'),
    @(@('find', 'Foo', '--in'), '--in for oml find needs a value after it'),
    @(@('describe', 'Foo', '--module', $m), ('oml describe takes the module as its first argument, not --module: oml describe ' + [regex]::Escape(($m -replace '\\', '\\')) + ' Foo')),
    @(@('tree', 'Foo', '--module', $m), 'oml tree takes the module as its first argument')
  )
  $loopFails = foreach ($l in $loops) {
    $r = Invoke-Oml $l[0] $optDir
    $mean = [regex]::Matches($r.Text, 'Did you mean (--[a-z-]+)\?') | ForEach-Object { $_.Groups[1].Value }
    $echo = @($mean | Where-Object { $l[0] -contains $_ })
    if ($r.Code -ne 2 -or $r.Text -notmatch $l[1] -or $echo.Count -gt 0) { "oml $($l[0] -join ' '): exit $($r.Code) $(($r.Text -split "`n" | Select-Object -First 2) -join ' ')" }
  }
  if ($loopFails) { $loopFails | ForEach-Object { Write-Host "     $_" } }
  Require (@($loopFails).Count -eq 0) "badinput: $(@($loopFails).Count) of $($loops.Count) option answers offer a refused option or miss the right one"
  # A failure for another reason keeps its own message: find takes --module (no 'Unknown option' on a missing file).
  $r = Invoke-Oml @('find', 'Foo', '--module', $m) $optDir
  Require ($r.Code -eq 2 -and $r.Text -notmatch 'Unknown option') "badinput: find --module <missing file>: $($r.Text)"
  # A module where find wants the name: refused with the order, never searched as a name (an empty answer, exit 0).
  $r = Invoke-Oml @('find', $m) $optDir
  Require ($r.Code -eq 2 -and $r.Text -match 'find takes the element name first' -and $r.Text -match 'oml inspect') "badinput: find <module.oml>: $($r.Text)"
  $r = Invoke-Oml @('find', $m, 'Foo') $optDir
  Require ($r.Code -eq 2 -and $r.Text -match 'The name comes first: oml find Foo ') "badinput: find <module.oml> <Name>: $($r.Text)"
  # An option no usage line lists is refused with exit 2 by every command, also by those that read any word as a file or a
  # name (oml new --bogus wrote a file called --bogus; validate and openapi answered exit 0), and it names its own command.
  $bogus = foreach ($c in @(@('version'), @('selftest'), @('new'), @('new', 'x.oml'), @('validate'), @('validate', 'a.oml'), @('openapi'), @('inspect', 'a.oml'), @('batch'), @('export'), @('flow'),
      @('describe'), @('query'), @('publish'), @('pull'), @('references'), @('install'), @('find'), @('check'), @('review'), @('map', 'impact'), @('memory', 'recall'), @('doc', 'read', 'x'), @('config', 'show'), @('studio', 'permit'), @('upskill', 'collect'), @('afk', 'plan'), @('hooks', 'status'), @('agents', 'status'), @('doctor'), @('log', 'summary'))) {
    $r = Invoke-Oml (@($c) + '--bogus') $optDir
    if ($r.Code -ne 2 -or $r.Text -notmatch '--bogus' -or $r.Text -notmatch ('oml ' + [regex]::Escape($c[0]))) { "oml $($c -join ' ') --bogus: exit $($r.Code) $(($r.Text -split "`n" | Select-Object -First 2) -join ' ')" }
  }
  if ($bogus) { $bogus | ForEach-Object { Write-Host "     $_" } }
  Require (@($bogus).Count -eq 0) "badinput: $(@($bogus).Count) commands ignore --bogus, or do not name themselves"
  $r = Invoke-Oml @('version', '--bogus') $optDir
  Require ($r.Code -eq 2 -and $r.Text -notmatch '"oml":') "badinput: version --bogus printed the version: $($r.Text)"
  # oml log names oml log, never learn usage (the other name of the same command).
  foreach ($bad in @(@('log', '--bogus'), @('log', 'summary', '--bogus'), @('log'))) {
    $r = Invoke-Oml $bad $optDir
    Require ($r.Code -eq 2 -and $r.Text -match 'oml log summary' -and $r.Text -notmatch 'learn usage') "badinput: oml $($bad -join ' '): exit $($r.Code) $($r.Text)"
  }
  $left = @(Get-ChildItem $optDir -Force -Recurse | Where-Object { $_.FullName -notmatch '\\\.oml(\\|$)' })
  Require ($left.Count -eq 0) "badinput: an unknown option wrote $($left.FullName -join ', ')"
  Write-Host "ok   badinput: $($guesses.Count) guessed options answered with the closest real one; no close option lists them all"
} finally {
  Remove-Item -Recurse -Force $dir -ErrorAction SilentlyContinue
}
