# Checks --select <path>, the built-in way to take a few fields out of a command's JSON output (no jq, no pipe):
# the unit tests of the parser and evaluator (tests/SelectTests, no oml.exe), then through oml.exe on a module built with
# `oml new` + `apply`: a launcher command (spec check) and Core commands (inspect, find, describe), --select=<path>,
# the path that does not exist (exit 2 and the keys there, never a stack trace), a path with no value, an error answer
# that stays whole, the same bytes with and without --select (and, when OML_SELECT_BASELINE names another oml.exe, the
# same bytes as that build with no --select at all), --human with --select, commands that print text (refused with exit 2),
# oml batch (a step with its own --select and a --select on the batch), oml mcp (a read call with --select in args, a
# step's --select in a batch through mcp, the error and the refusal), and oml code (helpers.oml.read([... '--select', 'x'])).
# Nothing is published or installed; no Service Studio window; the code part skips with a message when no Python 3.9+ is found.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$work = New-TestFolder $Tmp 'select'
$p = $null
function Require($condition, $message) { if (-not $condition) { throw "select: $message" } }

# oml with stdout and stderr kept apart; the work folder is the current folder.
function Invoke-Oml([string[]]$Arguments) {
  $info = [Diagnostics.ProcessStartInfo]::new($Oml)
  foreach ($a in $Arguments) { $info.ArgumentList.Add($a) }
  $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true; $info.RedirectStandardInput = $true
  $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
  $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.WorkingDirectory = $work
  $process = [Diagnostics.Process]::Start($info)
  $process.StandardInput.Close()
  $out = $process.StandardOutput.ReadToEndAsync(); $err = $process.StandardError.ReadToEndAsync()
  if (-not $process.WaitForExit(240000)) { try { $process.Kill($true) } catch { }; throw "select: oml $($Arguments -join ' ') did not end in 240 s" }
  $process.WaitForExit()
  $json = $null
  try { $json = $out.Result | ConvertFrom-Json -Depth 30 -NoEnumerate } catch { }
  [pscustomobject]@{ Exit = $process.ExitCode; Out = $out.Result; Err = $err.Result; Json = $json }
}

try {
  # 1. The unit tests of the parser and the evaluator.
  $unitProject = Join-Path $PSScriptRoot 'SelectTests\SelectTests.csproj'
  $build = & dotnet build -c Release -v q -nologo $unitProject 2>&1 | Out-String
  Require ($LASTEXITCODE -eq 0) "SelectTests did not build: $build"
  $unitExe = Join-Path $PSScriptRoot 'SelectTests\bin\Release\net10.0\SelectTests.exe'
  $unit = & $unitExe 2>&1 | Out-String
  Require ($LASTEXITCODE -eq 0 -and $unit -match 'select unit tests: \d+ checks, 0 failed') "unit tests: $unit"
  Write-Host "ok   select: unit tests ($([regex]::Match($unit, '\d+ checks').Value) of the parser and the evaluator)"

  # The fixture: a module with entities, built with oml new + apply.
  $module = Join-Path $work 'S.oml'
  & $Oml new (Join-Path $work 'M.oml') --kind CrossDevice --name M | Out-Null
  Require ($LASTEXITCODE -eq 0) 'oml new failed'
  $spec = Join-Path $PSScriptRoot 'datamodel.json'
  $applied = & $Oml apply (Join-Path $work 'M.oml') $spec $module | ConvertFrom-Json
  Require ($LASTEXITCODE -eq 0 -and $applied.saved) 'oml apply did not save the fixture'

  # 2. Core commands: inspect (a list of names), find (a count, a pick), describe (one field).
  $r = Invoke-Oml @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[*].name')
  Require ($r.Exit -eq 0 -and $r.Out.Trim() -ceq '["Customer","Order","OrderLine"]' -and $r.Err -eq '') "inspect --select entities[*].name: exit $($r.Exit) $($r.Out) $($r.Err)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities.length')
  Require ($r.Exit -eq 0 -and $r.Out.Trim() -eq '3') "inspect --select entities.length: $($r.Out)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--only', 'entities', '--own', "--select=entities[?name=Order].name")
  Require ($r.Exit -eq 0 -and $r.Out.Trim() -ceq '["Order"]') "inspect --select=entities[?name=Order].name: $($r.Out)"
  $r = Invoke-Oml @('find', 'Customer', 'S.oml', '--select', 'matches[*].{name,kind}')
  $items = @($r.Json)
  Require ($r.Exit -eq 0 -and $items.Count -ge 1 -and @($items[0].PSObject.Properties.Name).Count -le 2 -and $items[0].name -eq 'Customer') "find --select matches[*].{name,kind}: $($r.Out)"
  $r = Invoke-Oml @('find', 'Customer', 'S.oml', '--select', 'matches[0].qualified')
  Require ($r.Exit -eq 0 -and $r.Out.Trim() -ceq '"M.Customer"') "find --select matches[0].qualified (a string prints as a JSON string): $($r.Out)"
  $r = Invoke-Oml @('describe', 'S.oml', 'Customer')
  Require ($r.Exit -eq 0) "describe: $($r.Out)"
  $key = @($r.Json.PSObject.Properties.Name)[0]
  $r = Invoke-Oml @('describe', 'S.oml', 'Customer', '--select', 'keys')
  Require ($r.Exit -eq 0 -and $r.Out.Trim().StartsWith('[') -and $r.Out -match [regex]::Escape("`"$key`"")) "describe --select keys: $($r.Out)"
  Write-Host 'ok   select: Core commands (inspect list, length, filter and --select=, find pick, describe keys)'

  # 3. A launcher command (it runs in the launcher, not in Core).
  $r = Invoke-Oml @('spec', 'check', $spec, '--select', 'ok')
  Require ($r.Exit -eq 0 -and $r.Out.Trim() -eq 'true') "spec check --select ok: exit $($r.Exit) $($r.Out) $($r.Err)"
  Write-Host 'ok   select: a launcher command (spec check)'

  # 4. A path that does not exist: exit 2, the failed segment and the keys there; no stack trace.
  $r = Invoke-Oml @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[*].nmae')
  Require ($r.Exit -eq 2 -and $r.Json.error -match "no key 'nmae' at 'entities\[\*\]'" -and $r.Json.error -match 'Keys there: .*name' -and $r.Out -notmatch ' at OmlCli' -and $r.Err -eq '') "missing path: exit $($r.Exit) $($r.Out) $($r.Err)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[9]')
  Require ($r.Exit -eq 2 -and $r.Json.error -match '3 items' -and $r.Json.error -match '0\.\.2') "index out of range: $($r.Out)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--own', '--select', 'entities[0')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'never closed' -and $r.Json.error -match 'Syntax:') "bad syntax: $($r.Out)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--own', '--select')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'needs a path') "--select without a path: $($r.Out)"
  # An error answer of the command itself is never filtered: whole, with the command's own exit code.
  $r = Invoke-Oml @('inspect', 'NoSuchFile.oml', '--select', 'name')
  Require ($r.Exit -ne 0 -and $null -ne $r.Json.error -and $r.Json.error -notmatch '--select') "an error answer stays whole: exit $($r.Exit) $($r.Out)"
  Write-Host 'ok   select: a path that does not exist (exit 2, the keys there), index out of range, bad syntax, no path, an error answer kept whole'

  # 4b. A dotted path goes through arrays (entities.name = entities[*].name); an unknown key or filter field is exit 2 with the keys, also in find.
  $r = Invoke-Oml @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities.name')
  Require ($r.Exit -eq 0 -and $r.Out.Trim() -ceq '["Customer","Order","OrderLine"]') "inspect --select entities.name: exit $($r.Exit) $($r.Out)"
  $r = Invoke-Oml @('find', 'Customer', 'S.oml', '--select', 'matches.name')
  Require ($r.Exit -eq 0 -and $r.Out -match '"Customer"') "find --select matches.name: $($r.Out)"
  $r = Invoke-Oml @('find', 'Customer', 'S.oml', '--select', 'matches.nmae')
  Require ($r.Exit -eq 2 -and $r.Json.error -match "no key 'nmae'" -and $r.Json.error -match 'Keys there: .*name') "find --select matches.nmae: exit $($r.Exit) $($r.Out)"
  $r = Invoke-Oml @('find', 'Customer', 'S.oml', '--select', 'matches[?knd=Entity].name')
  Require ($r.Exit -eq 2 -and $r.Json.error -match "no key 'knd'" -and $r.Json.error -match 'Keys there: .*kind') "find --select with a filter on an unknown field: exit $($r.Exit) $($r.Out)"
  $r = Invoke-Oml @('find', 'Customer', 'S.oml', '--select', 'nope')
  Require ($r.Exit -eq 2 -and $r.Json.error -match "no key 'nope'" -and $r.Json.error -match 'Keys there:') "find --select nope: exit $($r.Exit) $($r.Out)"
  Write-Host 'ok   select: dotted paths through arrays; find with an unknown key or filter field is exit 2 with the keys'

  # 5. No --select: the same bytes. `--select .` returns the whole output, byte for byte. With OML_SELECT_BASELINE (an oml.exe
  #    built before --select), the output with no --select is the baseline's, byte for byte.
  foreach ($line in @(@('inspect', 'S.oml'), @('inspect', 'S.oml', '--own', '--only', 'entities'), @('find', 'Customer', 'S.oml'), @('describe', 'S.oml', 'Customer'))) {
    $plain = Invoke-Oml $line
    $whole = Invoke-Oml ($line + @('--select', '.'))
    Require ($plain.Exit -eq 0 -and $whole.Exit -eq 0 -and $plain.Out -ceq $whole.Out) "oml $($line -join ' ') --select . differs from the plain output ($($plain.Out.Length) and $($whole.Out.Length) chars)"
  }
  if ($env:OML_SELECT_BASELINE) {
    $mine = $Oml
    foreach ($line in @(@('inspect', 'S.oml'), @('find', 'Customer', 'S.oml'))) {
      $now = Invoke-Oml $line
      $script:Oml = [IO.Path]::GetFullPath($env:OML_SELECT_BASELINE); $before = Invoke-Oml $line; $script:Oml = $mine
      Require ($now.Out -ceq $before.Out) "oml $($line -join ' '): not the baseline's bytes"
    }
  }
  Write-Host 'ok   select: no --select = the same bytes; --select . = the whole output'

  # 6. --select is a JSON feature: --human and OML_OUTPUT=human print JSON with it.
  $r = Invoke-Oml @('inspect', 'S.oml', '--only', 'entities', '--own', '--human', '--select', 'entities[0].name')
  Require ($r.Exit -eq 0 -and $r.Out.Trim() -ceq '"Customer"') "--human with --select: $($r.Out)"
  # --pretty keeps its meaning: indented JSON.
  $r = Invoke-Oml @('find', 'Customer', 'S.oml', '--pretty', '--select', 'matches[0].{name}')
  Require ($r.Exit -eq 0 -and $r.Out -match "`n" -and $r.Json.name -eq 'Customer') "--pretty with --select: $($r.Out)"
  Write-Host 'ok   select: --human and --pretty'

  # 7. A command that prints text, or runs until stopped: refused, exit 2, nothing else on stdout.
  foreach ($line in @(@('doc', 'rules'), @('mcp'), @('dashboard'))) {
    $r = Invoke-Oml ($line + @('--select', 'x'))
    Require ($r.Exit -eq 2 -and ($r.Json.error -match 'print JSON' -or $r.Json.error -match 'printed text')) "oml $($line -join ' ') --select x: exit $($r.Exit) $($r.Out)"
  }
  # A request for help prints the usage as always, whatever else is on the line (the dashboard's cookbook lines are checked with --help).
  foreach ($line in @(@('help', '--all'), @('find', '--help'), @('inspect', 'S.oml', '--select', 'name', '--help'))) {
    $r = Invoke-Oml ($line + @('--select', 'x'))
    Require ($r.Exit -eq 0 -and $r.Out -match 'oml ') "oml $($line -join ' ') --select x prints the usage: exit $($r.Exit) $($r.Out)"
  }
  # oml code has a --select of its own; the global one does not take it over.
  $r = Invoke-Oml @('code', 'get', 'no-such-execution', '--select', 'result')
  Require ($r.Out -notmatch 'print JSON') "oml code keeps its own --select: $($r.Out)"
  Write-Host 'ok   select: commands that print text or run until stopped are refused with exit 2 (oml code keeps its own --select)'

  # 8. oml batch: a step with its own --select, a step with a bad path (its output is the error; the batch goes on), and a
  #    --select on the batch itself.
  $steps = @{ steps = @(
      @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[*].name'),
      @('find', 'Customer', 'S.oml', '--select', 'matches.length'),
      @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[*].zzz'),
      @('stats', 'S.oml')) } | ConvertTo-Json -Depth 5 -Compress
  Set-Content -LiteralPath (Join-Path $work 'steps.json') -Value $steps -Encoding utf8NoBOM
  $r = Invoke-Oml @('batch', 'steps.json', '--continue')
  Require ($r.Json.results.Count -eq 4) "batch: $($r.Out)"
  Require ((@($r.Json.results[0].output) -join ',') -eq 'Customer,Order,OrderLine' -and $r.Json.results[0].exitCode -eq 0) "batch step 1: $($r.Out)"
  Require ($r.Json.results[1].output -ge 1 -and $r.Json.results[1].exitCode -eq 0) "batch step 2: $($r.Out)"
  Require ($r.Json.results[2].exitCode -eq 2 -and $r.Json.results[2].output.error -match "no key 'zzz'") "batch step 3 (bad path): $($r.Out)"
  Require ($null -ne $r.Json.results[3].output.PSObject.Properties['entities'] -or $null -ne $r.Json.results[3].output.PSObject.Properties['counts'] -or $r.Json.results[3].exitCode -eq 0) "batch step 4 (no select) runs whole: $($r.Out)"
  $r = Invoke-Oml @('batch', 'steps.json', '--continue', '--select', 'results[*].exitCode')
  Require ($r.Out.Trim() -ceq '[0,0,2,0]') "batch --select results[*].exitCode: $($r.Out)"
  Write-Host 'ok   select: oml batch (a step with its own --select, a bad path as that step''s error, --select on the batch)'

  # 9. oml mcp: --select inside args of a read call, inside a step of a batch, the error and a refusal.
  $psi = [Diagnostics.ProcessStartInfo]::new($Oml)
  $psi.ArgumentList.Add('mcp')
  $psi.UseShellExecute = $false
  $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
  $psi.WorkingDirectory = $work
  $p = [Diagnostics.Process]::Start($psi)
  $stderr = $p.StandardError.ReadToEndAsync()
  function Send($message) { $p.StandardInput.WriteLine(($message | ConvertTo-Json -Depth 10 -Compress)); $p.StandardInput.Flush() }
  function Receive {
    $task = $p.StandardOutput.ReadLineAsync()
    if (-not $task.Wait(180000)) { throw 'select: no answer from oml mcp in 180 s' }
    if ($null -eq $task.Result) { throw "select: oml mcp closed stdout; stderr: $($stderr.Result)" }
    $task.Result | ConvertFrom-Json -Depth 30 -NoEnumerate
  }
  $script:nextId = 100
  function Ask($tool, [string[]]$a) {
    $script:nextId++
    Send @{ jsonrpc = '2.0'; id = $script:nextId; method = 'tools/call'; params = @{ name = $tool; arguments = @{ args = $a } } }
    $m = Receive
    Require ($m.id -eq $script:nextId) "oml mcp answered $($m.id), expected $($script:nextId)"
    [pscustomobject]@{ Raw = $m.result.content[0].text; Body = ($m.result.content[0].text | ConvertFrom-Json -Depth 30 -NoEnumerate); IsError = $m.result.isError }
  }
  Send @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'select-check'; version = '1' } } }
  Receive | Out-Null
  Send @{ jsonrpc = '2.0'; method = 'notifications/initialized' }
  $a = Ask 'read' @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[*].name')
  Require ($a.Body.exit -eq 0 -and (@($a.Body.output) -join ',') -eq 'Customer,Order,OrderLine') "mcp read --select: $($a.Raw)"
  $a = Ask 'read' @('find', 'Customer', 'S.oml', '--select', 'matches[0].qualified')
  Require ($a.Body.exit -eq 0 -and $a.Body.output -ceq 'M.Customer') "mcp read --select (a string): $($a.Raw)"
  $a = Ask 'read' @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[*].nmae')
  Require ($a.Body.exit -eq 2 -and $a.Body.output.error -match "no key 'nmae'" -and $a.Body.output.error -match 'Keys there') "mcp read --select missing key: $($a.Raw)"
  $a = Ask 'read' @('doc', 'rules', '--select', 'x')
  Require ($a.Body.exit -eq 2 -and $a.Body.output.error -match 'printed text') "mcp read --select on text: $($a.Raw)"
  $a = Ask 'read' @('inspect', 'S.oml', '--select')
  Require ($a.IsError -eq $true -and $a.Body.output.error -match 'needs a path') "mcp --select without a path: $($a.Raw)"
  $a = Ask 'read' @('inspect', 'S.oml', '--only', 'entities', '--own')
  Require ($a.Body.exit -eq 0 -and $a.Body.output.entities.Count -eq 3) "mcp read without --select is whole: $($a.Raw)"
  $a = Ask 'read' @('batch', 'steps.json', '--continue')
  Require ($a.Body.exit -eq 2 -and $a.Body.output.results[0].exitCode -eq 0 -and $a.Body.output.results[2].exitCode -eq 2) "mcp batch with steps that carry --select: $($a.Raw)"
  $a = Ask 'write' @('apply', 'M.oml', $spec, 'Staged.oml', '--select', 'summary.saved')
  Require ($a.Body.exit -eq 0 -and $a.Body.output -eq $true) "mcp write apply --select summary.saved: $($a.Raw)"
  Write-Host 'ok   select: oml mcp (read with --select, a string, a missing key, text refused, no path, whole without it, a batch whose steps carry it, a write)'
  $p.StandardInput.Close()
  if (-not $p.WaitForExit(30000)) { $p.Kill($true) }

  # 10. oml code: helpers.oml.read([... '--select', 'x']) returns the selected value.
  $python = $null
  $savedPython = $env:OML_PYTHON
  $candidates = if ($savedPython) { , @($savedPython) } else { @(@('py', '-3'), @('python'), @('python3')) }
  foreach ($c in $candidates) {
    try {
      $exe = $c[0]; $rest = @($c | Select-Object -Skip 1)
      $answer = & $exe @rest -I -c "import sys; print(sys.version_info >= (3, 9)); print(sys.executable)" 2>$null
      if ($LASTEXITCODE -eq 0 -and $answer[0] -eq 'True') { $python = $answer[1].Trim(); break }
    } catch { }
  }
  if (-not $python) { Write-Host 'skip select: no Python 3.9 or newer, so oml code was not checked' }
  else {
    New-Item -ItemType Directory -Force (Join-Path $work '.oml\code') | Out-Null
    Set-Content -LiteralPath (Join-Path $work '.oml\codemode.json') -Value '{}' -Encoding utf8NoBOM
    Set-Content -LiteralPath (Join-Path $work '.oml\code\select.py') -Encoding utf8NoBOM -Value @'
oml = helpers.oml
names = oml.read("inspect", "S.oml", "--only", "entities", "--own", "--select", "entities[*].name")
count = oml.read(["find", "Customer", "S.oml", "--select", "matches.length"])
{"names": names, "count": count}
'@
    $r = Invoke-Oml @('code', 'run', '--json', '-f', '.oml/code/select.py')
    Require ($r.Exit -eq 0 -and $r.Json.status -eq 'completed' -and ($r.Json.result.names -join ',') -eq 'Customer,Order,OrderLine' -and $r.Json.result.count -ge 1) "code: helpers.oml.read with --select: exit $($r.Exit) $($r.Out) $($r.Err)"
    Write-Host 'ok   select: oml code (helpers.oml.read with --select returns the selected value)'
  }
}
finally {
  if ($p -and -not $p.HasExited) { try { $p.Kill($true) } catch { } }
  Remove-TestWorkFolder $work
}
