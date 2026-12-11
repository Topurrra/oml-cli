# Canonical commands and the grouped help: every canonical form (inspect --stats, inspect --header, doc library,
# doc warning, spec model-types, spec widget-types, spec expr, new --templates, learn usage, menu explorer,
# doctor --selftest --show, dashboard --change, map mock) works, prints its own --help lines, works in oml batch
# and oml mcp where exposed; `oml doc warning` alone is the warnings topic, `oml spec widgets` a spec key;
# `oml help` lists the 11 areas in order and `oml help --all` has them as headings, with no old name; the search
# has an entry per canonical form. Needs no network and no Service Studio window; selftest itself is not run.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'commands'
$saved = @{}; foreach ($name in 'LOCALAPPDATA') { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$p = $null
try {
function Require($condition, $message) { if (-not $condition) { throw "commands: $message" } }
function Call([string[]]$a) {
  $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { $out = & $Oml @a 2>&1 } finally { $ErrorActionPreference = $prev }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = (($out | ForEach-Object { "$_" }) -join "`n") }
}
$env:LOCALAPPDATA = Join-Path $Tmp 'localappdata'
$mod = Join-Path $Tmp 'Merged.oml'
& $Oml new $mod --name Merged --kind CrossDevice | Out-Null
Require ($LASTEXITCODE -eq 0) 'could not build the test module'
$usage = Join-Path $Tmp 'usage.jsonl'
Set-Content $usage @(
  '{"ts":"2026-01-01T10:00:00.000Z","cmd":"inspect","exit":0,"ms":5,"bytes":10}',
  '{"ts":"2026-01-01T10:00:01.000Z","cmd":"describe","exit":1,"ms":7,"bytes":10,"error":"Element not found"}') -Encoding utf8
$missingMd = Join-Path $Tmp 'missing.md'

# 1. Canonical forms succeed or return their expected exit code.
foreach ($call in @(
  @('inspect', $mod, '--stats'),
  @('inspect', '--stats', $mod),
  @('inspect', $mod, '--own', '--stats'),
  @('inspect', '--header', $mod),
  @('inspect', '--header', '--diff', $mod, $mod),
  @('spec', 'expr', '1+1'),
  @('doc', 'warning', 'NoErrorHandlingInFlow'),
  @('doc', 'warning', 'security', 'warning'),
  @('doc', 'warning', '--catalog', 'Entity_'),
  @('doc', 'library'),
  @('doc', 'library', 'status'),
  @('spec', 'model-types'),
  @('spec', 'model-types', 'IEntity'),
  @('spec', 'widget-types'),
  @('new', '--templates'),
  @('learn', 'usage', '--file', $usage)
)) {
  $r = Call $call
  Require ($r.Exit -eq 0) "canonical 'oml $($call -join ' ')' exited $($r.Exit): $($r.Text)"
}
if ($IsWindows -or $env:OS -eq 'Windows_NT') {
  $r = Call @('menu', 'explorer', '--status')
  Require ($r.Exit -eq 0) "menu explorer --status exited $($r.Exit): $($r.Text)"
}
Require ((Call @('spec', 'expr', '1 +')).Exit -eq 1) 'spec expr invalid should exit 1'
Require ((Call @('doc', 'warning', 'NoSuchWarningAnywhere')).Exit -eq 2) 'doc warning unknown should exit 2'
Require ((Call @('doc', 'library', 'update', '--bogus')).Exit -eq 2) 'doc library --bogus should exit 2'
Require ((Call @('learn', 'usage', '--file', (Join-Path $Tmp 'none.jsonl'))).Exit -eq 2) 'learn usage missing file should exit 2'
Require ((Call @('dashboard', '--change', $missingMd)).Exit -eq 2) 'dashboard --change missing file should exit 2'
Require ((Call @('dashboard', '--no-open', '--change', $missingMd)).Exit -eq 2) 'dashboard --no-open --change missing file should exit 2'
Require ((Call @('dashboard', '--change')).Exit -eq 2) 'dashboard --change without file should exit 2'
Require ((Call @('map', 'mock', '--all', '--project', 'no-such-map-commands-check')).Exit -eq 2) 'map mock unknown project should exit 2'
$r = Call @('doctor', '--show')
Require ($r.Exit -eq 2 -and $r.Text -match 'Unknown option --show') "doctor --show alone is not valid: exit $($r.Exit), $($r.Text)"
Write-Host 'ok   commands: every canonical command form runs with its expected exit code'

# 2. Words that were already answers stay answers.
$w1 = Call @('doc', 'warnings'); $w2 = Call @('doc', 'warning')
Require ($w1.Exit -eq 0 -and $w2.Exit -eq 0 -and $w1.Text -ceq $w2.Text) 'doc warning alone should equal doc warnings'
$r = Call @('spec', 'widgets')
Require ($r.Exit -eq 0 -and $r.Text -match 'Reactive UI') "oml spec widgets is no longer the spec key: exit $($r.Exit)"
$r = Call @('spec', 'types')
Require ($r.Exit -eq 0 -and $r.Text -match 'Data model') "oml spec types is no longer the spec key: exit $($r.Exit)"
Write-Host 'ok   commands: oml doc warning alone, oml spec widgets and oml spec types answer as before'

# 3. Help: each canonical form prints its lines; --version/-v match version.
$forms = @(
  @('inspect', '--stats'), @('inspect', '--header'), @('spec', 'expr'), @('doc', 'warning'),
  @('doc', 'library'), @('spec', 'model-types'), @('spec', 'widget-types'), @('new', '--templates'),
  @('learn', 'usage'), @('menu', 'explorer'), @('doctor', '--selftest', '--show'), @('dashboard', '--change'), @('map', 'mock')
)
foreach ($form in $forms) {
  $n = Call ($form + '--help')
  $lines = @($n.Text -split "`n" | Where-Object { $_ })
  Require ($n.Exit -eq 0 -and $lines.Count -ge 1) "oml $($form -join ' ') --help: exit $($n.Exit), $($n.Text)"
}
$ver = Call @('version')
foreach ($flag in '--version', '-v') {
  $v = Call @($flag)
  Require ($v.Exit -eq 0 -and $ver.Exit -eq 0 -and $v.Text -ceq $ver.Text -and $v.Text) "oml $flag differs from oml version: exit $($v.Exit), $($v.Text) | $($ver.Text)"
}
Write-Host 'ok   commands: oml --version/-v and canonical --help lines work'

# 4. The overview: the 11 areas in order, every command word once; oml help --all: the same areas as headings.
$areas = 'Project', 'Read a module', 'The whole system', 'Change a module', 'Quality', 'Service Studio', 'Test', 'Agents', 'Look things up', 'Other files', 'For people'
$overview = (Call @('help')).Text
Require ($overview -ceq (Call @('--help')).Text) 'oml help and oml --help differ'
$named = @(); $listed = @()
foreach ($line in ($overview -split "`n")) {
  if ($line -match '^([A-Z][A-Za-z ]*): ([a-z][a-z, -]*?)( \(|$)') { $named += $Matches[1]; $listed += @($Matches[2] -split ', ') }
}
Require (($named -join '|') -ceq ($areas -join '|')) "oml help areas: $($named -join ', ')"
Require ($listed.Count -eq @($listed | Select-Object -Unique).Count) "oml help names a command twice: $($listed -join ', ')"
$full = (Call @('help', '--all')).Text
$headings = @($full -split "`n" | Where-Object { $_ -match '^([A-Z][A-Za-z ]*):$' } | ForEach-Object { $Matches[1] })
Require (($headings -join '|') -ceq ($areas -join '|')) "oml help --all headings: $($headings -join ', ')"
$words = @($full -split "`n" | ForEach-Object { if ($_ -match '^oml (\S+)') { $Matches[1] } } | Select-Object -Unique)
Require (@($words | Where-Object { $listed -notcontains $_ }).Count -eq 0) "oml help does not list: $(@($words | Where-Object { $listed -notcontains $_ }) -join ', ')"
foreach ($form in $forms) { Require ($full -match "(?m)^oml $([regex]::Escape($form[0])) .*$([regex]::Escape($form[-1]))") "oml help --all has no line for '$($form -join ' ')'" }
$c = Call @('commands', '--check')
Require ($c.Exit -eq 0) "oml commands --check: $($c.Text)"
Write-Host "ok   commands: oml help lists the $($areas.Count) areas in order, oml help --all has them as headings"

# 5. The search: one entry per canonical form.
$ids = @((Call @('doc', '--search-list')).Text -split "`n" | Where-Object { $_ -like 'command:*' } | ForEach-Object { ($_ -split "`t")[0] -replace '~\d+$', '' })
foreach ($form in $forms) { Require ($ids -contains "command:$($form -join ' ')") "the search has no entry for '$($form -join ' ')'" }
Write-Host 'ok   commands: the search has an entry per canonical form'

# 6. Canonical forms as batch steps.
$newSteps = Join-Path $Tmp 'new.json'
Set-Content $newSteps (@{ steps = @(@('inspect', $mod, '--stats'), @('doc', 'warning', 'NoErrorHandlingInFlow')) } | ConvertTo-Json -Depth 5 -Compress) -Encoding utf8
$n = Call @('batch', $newSteps)
Require ($n.Exit -eq 0) "batch: exit $($n.Exit): $($n.Text)"
$nj = $n.Text | ConvertFrom-Json
Require ($nj.results.Count -eq 2 -and $nj.results[0].exitCode -eq 0 -and $nj.results[1].exitCode -eq 0) 'batch with canonical forms: two passing results expected'
Write-Host 'ok   commands: canonical forms work as batch steps'

# 7. oml mcp: canonical read forms succeed, non-mcp forms refused.
$psi = [Diagnostics.ProcessStartInfo]::new($Oml)
$psi.ArgumentList.Add('mcp')
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
$psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
$psi.WorkingDirectory = $Tmp
$p = [Diagnostics.Process]::Start($psi)
$stderr = $p.StandardError.ReadToEndAsync()
$script:id = 0
function Ask($tool, [string[]]$a) {
  $script:id++
  $p.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $script:id; method = 'tools/call'; params = @{ name = $tool; arguments = @{ args = $a } } } | ConvertTo-Json -Depth 10 -Compress)); $p.StandardInput.Flush()
  $task = $p.StandardOutput.ReadLineAsync()
  if (-not $task.Wait(180000)) { throw 'commands: no answer from oml mcp in 180 s' }
  $m = $task.Result | ConvertFrom-Json
  Require ($m.id -eq $script:id) "mcp answered $($m.id), expected $($script:id)"
  $m
}
$p.StandardInput.WriteLine('{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"commands-check","version":"1"}}}'); $p.StandardInput.Flush()
$null = $p.StandardOutput.ReadLine()
foreach ($cmd in @(@('inspect', 'Merged.oml', '--stats'), @('spec', 'expr', '1+1'), @('doc', 'warning', 'NoErrorHandlingInFlow'), @('inspect', '--header', 'Merged.oml'))) {
  $b = Ask 'read' $cmd
  Require ($b.result.isError -ne $true) "mcp read: $($cmd -join ' ') failed: $($b.result.content[0].text)"
}
foreach ($cmd in @(@('map', 'mock', '--all'), @('learn', 'usage'), @('new', '--templates'))) {
  $b = Ask 'read' $cmd
  Require ($b.result.isError -eq $true) "mcp read: $($cmd -join ' ') must be refused (no tool runs it)"
}
$h = Ask 'read' @('doc', 'library', '--help')
Require ($h.result.isError -ne $true -and $h.result.content[0].text -match 'oml doc library fetch') "mcp read: doc library --help: $($h.result.content[0].text)"
$p.StandardInput.Close()
if (-not $p.WaitForExit(30000)) { $p.Kill() }
Write-Host 'ok   commands: oml mcp runs canonical forms with the right tools'
} finally {
  if ($p -and -not $p.HasExited) { $p.Kill() }
  foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
  Remove-TestWorkFolder $Tmp
}
