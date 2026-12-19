# Checks --out <file>, the generic way to keep a whole JSON answer out of the caller's context, and oml mcp's automatic
# save of a big answer (mcp.maxAnswerKb). On a module built with `oml new` + `apply` in a scratch folder:
#   - the CLI: a Core command (inspect) and a launcher command (spec check): the file holds the plain output (compare
#     with the answer without --out), the summary has savedTo, bytes, kind, keys and next, the parent folder is made;
#     --out with --select writes the selected part; an existing file is refused (exit 2, untouched) until --force; an
#     error answer is printed whole and writes nothing; text commands refuse --out (exit 2); commands with their own
#     --out (spec schema, check --init-rules) keep it; a batch step takes --out;
#   - oml mcp: a read call with --out is refused (use write), write with --out saves and summarizes, a batch step too;
#     a big answer is saved under .oml/out with "why" (mcp.maxAnswerKb 1), not when the call has --select or --out, not
#     an error, mcp.maxAnswerKb 0 answers whole, the default (32 KB) answers a small answer whole, files older than
#     7 days are deleted when a new one is written.
# Nothing is published or installed; no Service Studio window; no network.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$work = New-TestFolder $Tmp 'out'
$p = $null
function Require($condition, $message) { if (-not $condition) { throw "out: $message" } }

function Invoke-Oml([string[]]$Arguments) {
  $info = [Diagnostics.ProcessStartInfo]::new($Oml)
  foreach ($a in $Arguments) { $info.ArgumentList.Add($a) }
  $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true; $info.RedirectStandardInput = $true
  $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
  $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.WorkingDirectory = $work
  $process = [Diagnostics.Process]::Start($info)
  $process.StandardInput.Close()
  $out = $process.StandardOutput.ReadToEndAsync(); $err = $process.StandardError.ReadToEndAsync()
  if (-not $process.WaitForExit(240000)) { try { $process.Kill($true) } catch { }; throw "out: oml $($Arguments -join ' ') did not end in 240 s" }
  $process.WaitForExit()
  $json = $null
  try { $json = $out.Result | ConvertFrom-Json -Depth 30 -NoEnumerate } catch { }
  [pscustomobject]@{ Exit = $process.ExitCode; Out = $out.Result; Err = $err.Result; Json = $json }
}
function Read-Saved([string]$path) { [IO.File]::ReadAllText($path, [Text.UTF8Encoding]::new($false)) }

try {
  # The work folder is a project of its own: its config says warm off and usage log off (the nearest config counts alone).
  Set-TestConfig $work
  # The fixture.
  $module = Join-Path $work 'S.oml'
  & $Oml new (Join-Path $work 'M.oml') --kind CrossDevice --name M | Out-Null
  Require ($LASTEXITCODE -eq 0) 'oml new failed'
  $spec = Join-Path $PSScriptRoot 'datamodel.json'
  $applied = & $Oml apply (Join-Path $work 'M.oml') $spec $module | ConvertFrom-Json
  Require ($LASTEXITCODE -eq 0 -and $applied.saved) 'oml apply did not save the fixture'

  # 1. A Core command: the file is the plain output, the summary says where, how big, the keys and what to select.
  $plain = Invoke-Oml @('inspect', 'S.oml', '--own')
  Require ($plain.Exit -eq 0) "inspect: $($plain.Out)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--own', '--out', 'a.json')
  $file = Join-Path $work 'a.json'
  Require ($r.Exit -eq 0 -and $r.Err -eq '') "inspect --out: exit $($r.Exit) $($r.Out) $($r.Err)"
  Require ($r.Json.savedTo -eq $file -and $r.Json.kind -eq 'object' -and $r.Json.bytes -eq (Get-Item $file).Length) "summary: $($r.Out)"
  Require (@($r.Json.keys) -contains 'entities' -and @($r.Json.next).Count -ge 1 -and $r.Json.next[0] -match "^oml inspect S\.oml --own --select '") "keys and next: $($r.Out)"
  Require ((Read-Saved $file).Trim() -ceq $plain.Out.Trim()) 'the file is not the plain output'
  Require ((Read-Saved $file).Length -gt 0 -and [IO.File]::ReadAllBytes($file)[0] -ne 0xEF) 'the file has a BOM'
  Require ($r.Out.Length -lt $plain.Out.Length) 'the summary is not shorter than the answer'
  $first = $r.Json.next[0] -replace '^oml ', ''
  $parts = [regex]::Match($first, "^(.*) --select '(.*)'$")
  $again = Invoke-Oml (@($parts.Groups[1].Value -split ' ') + @('--select', $parts.Groups[2].Value))
  Require ($again.Exit -eq 0) "a next line does not run: $first -> $($again.Out)"
  # An array answer: its length and the keys of its first item.
  $r = Invoke-Oml @('find', 'Customer', 'S.oml', '--select', 'matches', '--out', 'arr.json')
  Require ($r.Exit -eq 0 -and $r.Json.kind -eq 'array' -and $r.Json.length -ge 1 -and @($r.Json.keys) -contains 'name') "array summary: $($r.Out)"
  Write-Host 'ok   out: a Core command (the file is the plain output, summary shape, next lines run, array summary)'

  # 2. A launcher command, and the parent folder is made.
  $r = Invoke-Oml @('spec', 'check', $spec, '--out', 'sub\deeper\b.json')
  Require ($r.Exit -eq 0 -and $r.Json.savedTo -eq (Join-Path $work 'sub\deeper\b.json') -and (Test-Path (Join-Path $work 'sub\deeper\b.json'))) "spec check --out: $($r.Out)"
  $plainSpec = Invoke-Oml @('spec', 'check', $spec)
  Require ((Read-Saved (Join-Path $work 'sub\deeper\b.json')).Trim() -ceq $plainSpec.Out.Trim()) 'spec check: the file is not the plain output'
  $r = Invoke-Oml @('spec', 'check', $spec, "--out=c.json")
  Require ($r.Exit -eq 0 -and (Test-Path (Join-Path $work 'c.json'))) "--out=<file>: $($r.Out)"
  Write-Host 'ok   out: a launcher command (spec check), the parent folder made, --out=<file>'

  # 3. --out with --select: the selected part is written.
  $doc = Invoke-Oml @('doc', '--search', 'entity', '--select', 'hits', '--out', 'doc.json')
  Require ($doc.Exit -eq 0 -and $doc.Json.length -gt 0) "save hits: $($doc.Out)"
  $hits = Read-Saved $doc.Json.savedTo | ConvertFrom-Json -NoEnumerate
  $seen = @{}
  foreach ($next in $doc.Json.next) {
    Require ($next -match "^oml doc --search entity --select '([^']+)'$") "unexpected next: $next"
    $path = $Matches[1]
    $again = Invoke-Oml @('doc', '--search', 'entity', '--select', $path)
    Require ($again.Exit -eq 0) "$next -> $($again.Out)"
    $seen[$path] = $again.Json
  }
  Require ($seen['hits.length'] -eq $hits.Count) 'next should count the saved hits'
  Require ($seen['hits[0]'].title -ceq $hits[0].title) 'next should return the first saved hit'
  Require ($seen['hits[*].{kind,title,open}'].Count -eq $hits.Count) 'next should project the saved hits'

  $r = Invoke-Oml @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[*].name', '--out', 'sel.json')
  Require ($r.Exit -eq 0 -and $r.Json.kind -eq 'array' -and $r.Json.length -eq 3) "--select --out: $($r.Out)"
  Require ((Read-Saved (Join-Path $work 'sel.json')).Trim() -ceq '["Customer","Order","OrderLine"]') "--select --out file: $(Read-Saved (Join-Path $work 'sel.json'))"
  Write-Host 'ok   out: --out with --select writes the selected part'

  # 4. An existing file is refused before the command runs, untouched; --force replaces it.
  $before = Read-Saved $file
  $r = Invoke-Oml @('inspect', 'S.oml', '--own', '--select', 'name', '--out', 'a.json')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'exists' -and $r.Json.error -match '--force' -and (Read-Saved $file) -ceq $before) "overwrite refused: exit $($r.Exit) $($r.Out)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--own', '--select', 'name', '--out', 'a.json', '--force')
  Require ($r.Exit -eq 0 -and $r.Json.savedTo -eq $file -and (Read-Saved $file).Trim() -ceq '"M"') "--force: $($r.Out) / $(Read-Saved $file)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--own', '--out')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'needs a file') "--out without a file: $($r.Out)"
  Write-Host 'ok   out: an existing file is refused until --force; --out with no file'

  # 5. An error answer is printed whole and writes nothing.
  $r = Invoke-Oml @('inspect', 'NoSuchFile.oml', '--out', 'err.json')
  Require ($r.Exit -ne 0 -and $null -ne $r.Json.error -and $null -eq $r.Json.savedTo -and -not (Test-Path (Join-Path $work 'err.json'))) "error answer: exit $($r.Exit) $($r.Out)"
  $r = Invoke-Oml @('inspect', 'S.oml', '--own', '--select', 'nmae', '--out', 'err2.json')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'no key' -and -not (Test-Path (Join-Path $work 'err2.json'))) "bad --select with --out: $($r.Out)"
  Write-Host 'ok   out: error answers are printed whole and never written'

  # 6. Commands that print text or run until stopped refuse it.
  foreach ($line in @(@('doc', 'rules'), @('mcp'), @('dashboard'))) {
    $r = Invoke-Oml ($line + @('--out', 'text.json'))
    Require ($r.Exit -eq 2 -and ($r.Json.error -match 'print JSON' -or $r.Json.error -match 'printed text') -and -not (Test-Path (Join-Path $work 'text.json'))) "oml $($line -join ' ') --out: exit $($r.Exit) $($r.Out)"
  }
  Write-Host 'ok   out: commands that print text or run until stopped are refused with exit 2'

  # 7. A command with its own --out keeps its meaning: no summary, its own file.
  $r = Invoke-Oml @('spec', 'schema', '--out', 'schema.json')
  Require ($r.Exit -eq 0 -and $null -eq $r.Json.savedTo -and (Read-Saved (Join-Path $work 'schema.json')) -match 'schema') "spec schema --out: exit $($r.Exit) $($r.Out)"
  $r = Invoke-Oml @('check', '--init-rules', '--out', 'rules.json')
  Require ($r.Exit -eq 0 -and $null -eq $r.Json.savedTo -and (Test-Path (Join-Path $work 'rules.json'))) "check --init-rules --out: exit $($r.Exit) $($r.Out)"
  $r = Invoke-Oml @('check', 'S.oml', '--out', 'check.html')
  Require ($null -eq $r.Json.savedTo -and (Test-Path (Join-Path $work 'check.html')) -and (Read-Saved (Join-Path $work 'check.html')) -match '<html') "check --out page.html: exit $($r.Exit) $($r.Out)"
  $r = Invoke-Oml @('browser', 'recorder', '--out', 'recorder.js')
  Require ($r.Exit -eq 0 -and $null -eq $r.Json.savedTo -and (Test-Path (Join-Path $work 'recorder.js'))) "browser recorder --out: exit $($r.Exit) $($r.Out)"
  Write-Host 'ok   out: spec schema, check --init-rules, check and browser recorder keep their own --out'

  # 8. A batch step with --out (and --select), the other steps whole.
  $steps = @{ steps = @(
      @('inspect', 'S.oml', '--own', '--out', 'step1.json'),
      @('find', 'Customer', 'S.oml', '--select', 'matches[*].name', '--out', 'step2.json'),
      @('inspect', 'S.oml', '--stats')) } | ConvertTo-Json -Depth 5 -Compress
  Set-Content -LiteralPath (Join-Path $work 'steps.json') -Value $steps -Encoding utf8NoBOM
  $r = Invoke-Oml @('batch', 'steps.json', '--continue')
  Require ($r.Json.results.Count -eq 3 -and $r.Json.results[0].output.savedTo -eq (Join-Path $work 'step1.json') -and $r.Json.results[1].output.kind -eq 'array' -and $null -eq $r.Json.results[2].output.savedTo) "batch: $($r.Out)"
  Require ((Read-Saved (Join-Path $work 'step1.json')).Trim() -ceq $plain.Out.Trim()) 'batch step: the file is not the plain output'
  Write-Host 'ok   out: oml batch (a step with --out, with --select and --out, a step without)'

  # 9. oml mcp.
  # The work folder's own config (made by Set-TestConfig below) says performance.warm off and usage.log off: the server runs cold.
  & $Oml config set mcp.maxAnswerKb 1 --dir $work | Out-Null
  Require ($LASTEXITCODE -eq 0) 'oml config set mcp.maxAnswerKb failed'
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
    if (-not $task.Wait(180000)) { throw 'out: no answer from oml mcp in 180 s' }
    if ($null -eq $task.Result) { throw "out: oml mcp closed stdout; stderr: $($stderr.Result)" }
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
  Send @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'out-check'; version = '1' } } }
  Receive | Out-Null
  Send @{ jsonrpc = '2.0'; method = 'notifications/initialized' }
  $outFolder = Join-Path $work '.oml\out'

  # --out is a write: read refuses it and names write.
  $a = Ask 'read' @('inspect', 'S.oml', '--own', '--out', 'm1.json')
  Require ($a.IsError -eq $true -and $a.Body.output.useTool -eq 'write' -and -not (Test-Path (Join-Path $work 'm1.json'))) "mcp read --out: $($a.Raw)"
  $a = Ask 'write' @('inspect', 'S.oml', '--own', '--out', 'm1.json')
  Require ($a.Body.exit -eq 0 -and $a.Body.output.savedTo -eq (Join-Path $work 'm1.json') -and $null -eq $a.Body.output.why) "mcp write --out: $($a.Raw)"
  Require ((Read-Saved (Join-Path $work 'm1.json')).Trim() -ceq $plain.Out.Trim()) 'mcp --out: the file is not the plain output'
  $a = Ask 'write' @('inspect', 'S.oml', '--own', '--out', 'm1.json')
  Require ($a.IsError -eq $true -and $a.Body.output.error -match 'exists') "mcp --out existing: $($a.Raw)"
  $a = Ask 'write' @('inspect', 'S.oml', '--only', 'entities', '--own', '--select', 'entities[*].name', '--out', 'm2.json')
  Require ($a.Body.exit -eq 0 -and $a.Body.output.length -eq 3 -and (Read-Saved (Join-Path $work 'm2.json')).Trim() -ceq '["Customer","Order","OrderLine"]') "mcp --select --out: $($a.Raw)"
  $a = Ask 'write' @('inspect', 'NoSuchFile.oml', '--out', 'm3.json')
  Require ($null -ne $a.Body.output.error -and -not (Test-Path (Join-Path $work 'm3.json'))) "mcp --out error answer: $($a.Raw)"
  $a = Ask 'read' @('batch', 'steps.json', '--continue')
  Require ($a.IsError -eq $true -and $a.Body.output.useTool -eq 'write') "mcp read batch with a step that has --out: $($a.Raw)"
  $a = Ask 'write' @('batch', 'steps.json', '--continue', '--select', 'results[*].output')
  Require ($a.Body.output[0].error -match 'exists' -and $a.Body.output[1].error -match 'exists') "mcp batch step --out (the files exist from the CLI batch): $($a.Raw)"
  Remove-Item (Join-Path $work 'step1.json'), (Join-Path $work 'step2.json')
  $a = Ask 'write' @('batch', 'steps.json', '--continue', '--select', 'results[*].output')
  Require ($a.Body.output[0].savedTo -eq (Join-Path $work 'step1.json') -and $a.Body.output[1].kind -eq 'array') "mcp batch step --out: $($a.Raw)"
  Write-Host 'ok   out: oml mcp (read refuses --out, write saves, existing refused, --select --out, error whole, batch step)'

  # Automatic save: over mcp.maxAnswerKb (1 here).
  Require (-not (Test-Path $outFolder)) '.oml/out exists before any save'
  $a = Ask 'read' @('inspect', 'S.oml', '--own')
  Require ($a.Body.exit -eq 0 -and $a.Body.output.savedTo -like "$outFolder\inspect-*-*.json" -and $a.Body.output.why -match '^the answer is \d+ KB, over mcp\.maxAnswerKb; it is whole in the file$') "auto-save: $($a.Raw)"
  Require ($a.Body.output.kind -eq 'object' -and @($a.Body.output.keys) -contains 'entities' -and $a.Body.output.next[0] -match '^oml inspect S\.oml --own --select ') "auto-save summary: $($a.Raw)"
  Require ((Read-Saved $a.Body.output.savedTo).Trim() -ceq $plain.Out.Trim() -and $a.Raw.Length -lt $plain.Out.Length) 'auto-save: the file is not the plain output, or the summary is not shorter'
  $a = Ask 'read' @('inspect', 'S.oml', '--own', '--select', 'entities')
  foreach ($suffix in @(@('--select', ''), @('--select', '   '), @('--select='), @('--select=   '))) {
    $line = @('doc', '--search', 'entity', '--top', '20') + $suffix
    $cli = Invoke-Oml $line
    Require ($cli.Exit -eq 2 -and $cli.Json.error -match 'needs a path') "blank CLI selector: $($cli.Out)"
    $bad = Ask 'read' $line
    Require ($bad.IsError -and $bad.Body.output.error -match 'needs a path' -and $bad.Raw.Length -lt 1024) "blank MCP selector: $($bad.Raw)"
  }
  $missing = Ask 'read' @('doc', '--search', 'entity', '--select', '{bad:noSuchKey}')
  Require ($missing.Body.exit -eq 2 -and $missing.Body.output.error -match 'no key') "missing alias: $($missing.Raw)"
  $sparse = Ask 'read' @('doc', '--search', 'entity', '--select', 'hits[*].{kind,optional:noSuchKey}')
  Require ($sparse.Body.exit -eq 0 -and $sparse.Body.output[0].kind -and !$sparse.Body.output[0].optional) "sparse aliases: $($sparse.Raw)"
  Require ($null -eq @($a.Body.output)[0].savedTo -and @($a.Body.output).Count -eq 3) "a call with --select is whole: $($a.Raw)"
  $a = Ask 'read' @('inspect', 'NoSuchFile.oml')
  Require ($null -ne $a.Body.output.error -and $null -eq $a.Body.output.savedTo) "an error is never saved: $($a.Raw)"
  $a = Ask 'read' @('inspect', 'S.oml', '--stats')
  Require ($null -ne $a.Body.output) "a small answer: $($a.Raw)"
  # 0 = never save; the default (32) keeps a small answer whole. mcp reads the profile on each call.
  & $Oml config set mcp.maxAnswerKb 0 --dir $work | Out-Null
  $a = Ask 'read' @('inspect', 'S.oml', '--own')
  Require ($null -eq $a.Body.output.savedTo -and $a.Body.output.entities.Count -eq 3) "mcp.maxAnswerKb 0 answers whole: $($a.Raw)"
  & $Oml config set mcp.maxAnswerKb 32 --dir $work | Out-Null
  $a = Ask 'read' @('inspect', 'S.oml', '--own')
  Require ($null -eq $a.Body.output.savedTo -and $a.Body.output.entities.Count -eq 3) "the default limit keeps a small answer whole: $($a.Raw)"
  Write-Host 'ok   out: oml mcp saves an answer over mcp.maxAnswerKb whole to .oml/out (not with --select, not an error), 0 answers whole, the default keeps small ones whole'

  # Old files: only a save deletes files older than 7 days.
  & $Oml config set mcp.maxAnswerKb 1 --dir $work | Out-Null
  $old = Join-Path $outFolder 'old.json'; $recent = Join-Path $outFolder 'recent.json'
  Set-Content -LiteralPath $old -Value '{}'; Set-Content -LiteralPath $recent -Value '{}'
  (Get-Item $old).LastWriteTime = (Get-Date).AddDays(-8)
  (Get-Item $recent).LastWriteTime = (Get-Date).AddDays(-6)
  $a = Ask 'read' @('version')
  Require ((Test-Path $old) -and (Test-Path $recent)) 'a call that saves nothing deleted a file'
  $a = Ask 'read' @('inspect', 'S.oml', '--own')
  Require ($null -ne $a.Body.output.savedTo -and -not (Test-Path $old) -and (Test-Path $recent)) "old files: old exists $(Test-Path $old), recent exists $(Test-Path $recent): $($a.Raw)"
  Write-Host 'ok   out: files older than 7 days in .oml/out go when a new one is written'
  $p.StandardInput.Close()
  if (-not $p.WaitForExit(30000)) { $p.Kill($true) }
}
finally {
  if ($p -and -not $p.HasExited) { try { $p.Kill($true) } catch { } }
  Remove-TestWorkFolder $work
}
