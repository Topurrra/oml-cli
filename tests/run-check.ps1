# Checks `oml batch <steps.json>`: result shape, same output as separate commands, module cache, refusals,
# stopping on exit code 2, --continue, stdin input, and the time of 5 separate processes against one run.
param([string]$Oml, [string]$Tmp, [ValidateSet('all', 'functional', 'timing')][string]$Parts = 'all')   # functional: no timing assertion; timing: they are enforced and the script stops after them
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'run'
try {
function Require($condition, $message) { if (-not $condition) { throw $message } }
function Same($a, $b) { ($a | ConvertTo-Json -Depth 50 -Compress) -ceq ($b | ConvertTo-Json -Depth 50 -Compress) }
function Run-Steps($steps, [string[]]$Options = @(), $Stdin = $false) {
  $file = Join-Path $dir ('steps-' + [guid]::NewGuid().ToString('N') + '.json')
  $json = @{ steps = $steps } | ConvertTo-Json -Depth 10 -Compress
  if ($Stdin) { $text = $json | & $Oml batch - @Options } else { Set-Content $file $json -Encoding utf8; $text = & $Oml batch $file @Options }
  $code = $LASTEXITCODE
  [pscustomobject]@{ Code = $code; Json = (($text -join "`n") | ConvertFrom-Json) }
}
$dir = Join-Path $Tmp ('run-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $dir | Out-Null

# A module built here: the data model fixture on a blank module, plus a spec that adds one entity.
$blank = Join-Path $dir 'blank.oml'; $mod = Join-Path $dir 'RunApp.oml'
& $Oml new $blank --name RunApp --kind CrossDevice | Out-Null
$built = & $Oml apply $blank (Join-Path $PSScriptRoot 'datamodel.json') $mod | ConvertFrom-Json
Require ($LASTEXITCODE -eq 0 -and $built.saved) 'run-check: could not build the test module'
$spec = Join-Path $dir 'widget.json'
Set-Content $spec '{ "entities": [ { "name": "Widget", "attributes": [ { "name": "Label", "type": "Text" } ] } ] }' -Encoding utf8

# 5 steps as one run.
$staged = Join-Path $dir 'Staged.oml'
$steps = @(
  @('inspect', $mod, '--own', '--only', 'entities'),
  @('describe', $mod, 'FetchOrder'),
  @('apply', $mod, $spec, $staged, '--describe', 'Widget'),
  @('validate', $staged, '--warnings'),
  @('describe', $staged, 'Widget')
)
$clock = [Diagnostics.Stopwatch]::StartNew()
$run = Run-Steps $steps
$runWall = $clock.ElapsedMilliseconds
Require ($run.Code -eq 0) "run: exit code $($run.Code), expected 0"
$r = $run.Json.results
Require ($r.Count -eq 5 -and $run.Json.ms -ge 0) 'run: results shape (count, total ms)'
for ($i = 0; $i -lt 5; $i++) {
  Require ($r[$i].step -eq $i + 1 -and (Same @($r[$i].args) $steps[$i]) -and $r[$i].exitCode -eq 0 -and $r[$i].ms -ge 0 -and $null -ne $r[$i].output) "run: step $($i + 1) shape"
}
Require ($r[2].output.saved -eq $true -and $r[2].output.describe.Widget) 'run: apply step output (saved, describe)'
Write-Host "ok   run: results shape for 5 steps (inspect, describe, apply, validate, describe)"

# The same output as separate commands, on the file the run wrote.
$separate = [Diagnostics.Stopwatch]::StartNew()
$one = & $Oml inspect $mod --own --only entities | ConvertFrom-Json
$two = & $Oml describe $mod FetchOrder | ConvertFrom-Json
$four = & $Oml validate $staged --warnings | ConvertFrom-Json
$five = & $Oml describe $staged Widget | ConvertFrom-Json
# inspect lists entities in a different order on each process start (also without run), so compare it as a set.
Require ((Same ($r[0].output.entities.name | Sort-Object) ($one.entities.name | Sort-Object)) -and (Same $r[1].output $two) -and (Same $r[3].output $four) -and (Same $r[4].output $five)) 'run: output differs from the separate command'
Write-Host 'ok   run: step output equals the separate command output'

# Timing: 5 separate processes against one run (each separate process loads Service Studio's model again).
# Warm workers (regress -Warm) make separate processes fast and the model already loaded: the timings prove nothing there.
$warmSetting = (((& $Oml config show) -join "`n" | ConvertFrom-Json).settings | Where-Object { $_.key -eq 'performance.warm' }).value
$timed = "$warmSetting" -ne 'true' -and $Parts -ne 'functional'
if ($timed) {
  $staged2 = Join-Path $dir 'Staged2.oml'
  $separate.Restart()
  & $Oml inspect $mod --own --only entities | Out-Null
  & $Oml describe $mod FetchOrder | Out-Null
  & $Oml apply $mod $spec $staged2 --describe Widget | Out-Null
  & $Oml validate $staged2 --warnings | Out-Null
  & $Oml describe $staged2 Widget | Out-Null
  $separateWall = $separate.ElapsedMilliseconds
  Require ($runWall -lt $separateWall) "run: one run ($runWall ms) was not faster than 5 processes ($separateWall ms)"
  Write-Host "ok   run: 5 steps in one run $runWall ms, as 5 processes $separateWall ms"
}

# Cache: the second describe of the same module skips the load. The first step also starts Service Studio's model.
$cache = Run-Steps @(@('describe', $mod, 'FetchOrder'), @('describe', $mod, 'FetchOrder'), @('describe', $mod, 'FetchOrder'))
Require ($cache.Code -eq 0 -and (-not $timed -or $cache.Json.results[1].ms -lt $cache.Json.results[0].ms -and $cache.Json.results[2].ms -lt $cache.Json.results[0].ms)) `
  "run: cached describe was not faster ($($cache.Json.results.ms -join ', ') ms)"
Require (Same $cache.Json.results[1].output $cache.Json.results[0].output) 'run: cached describe changed its output'
Write-Host "ok   run: module cache (step ms $($cache.Json.results.ms -join ', '))"
if ($Parts -eq 'timing') { return }   # the rest is not a timing part

# A module that a step writes is new to the next step: a missing file fails, then apply makes it, then it loads.
$later = Join-Path $dir 'Later.oml'
$fresh = Run-Steps @(@('describe', $later, 'Widget'), @('apply', $mod, $spec, $later), @('describe', $later, 'Widget')) @('--continue')
Require ($fresh.Json.results[0].exitCode -eq 2 -and $fresh.Json.results[1].exitCode -eq 0 -and $fresh.Json.results[2].exitCode -eq 0) 'run: a file written by apply was not loaded by the next step'
Write-Host 'ok   run: a module written by apply is loaded fresh by the next step'

# Refusals: commands that need a person's confirmation, and run itself.
$refused = Run-Steps @(@('install', 'a.oml', 'b.oml'), @('publish', 'X'), @('references', 'X'), @('pull'), @('batch', 'x.json'), @('new', 'x.oml')) @('--continue')
Require ($refused.Code -eq 2 -and $refused.Json.results.Count -eq 6) 'run: refusals shape'
foreach ($x in $refused.Json.results) { Require ($x.exitCode -eq 2 -and $x.output.error -match 'inside .oml batch.') "run: step '$($x.args[0])' was not refused clearly: $($x.output.error)" }
Require ($refused.Json.results[0].output.error -match "'install' is not allowed inside 'oml batch'") 'run: install refusal text'
Write-Host 'ok   run: install, publish, references, pull, run refused'

# Exit code 2 stops the run; exit code 1 does not; --continue goes on after 2; the run exits with the highest code.
$stop = Run-Steps @(@('install', 'a.oml', 'b.oml'), @('inspect', $mod, '--own'))
Require ($stop.Code -eq 2 -and $stop.Json.results.Count -eq 1 -and $stop.Json.stoppedAfterStep -eq 1) 'run: exit code 2 did not stop the run'
$go = Run-Steps @(@('install', 'a.oml', 'b.oml'), @('inspect', $mod, '--own')) @('--continue')
Require ($go.Code -eq 2 -and $go.Json.results.Count -eq 2 -and $go.Json.results[1].exitCode -eq 0) 'run: --continue did not run the step after exit code 2'
$soft = Run-Steps @(@('describe', $mod, 'FetchOrder', 'NoSuchElement'), @('inspect', $mod, '--own'))
Require ($soft.Code -eq 1 -and $soft.Json.results.Count -eq 2 -and $soft.Json.results[0].exitCode -eq 1 -and $soft.Json.results[1].exitCode -eq 0) 'run: exit code 1 stopped the run or the run exit code is not the highest'
Write-Host 'ok   run: stop on exit 2, --continue, exit 1 does not stop, highest exit code'

# spec runs in the launcher; its text output comes back as a string, its JSON as JSON.
$specStep = Run-Steps @(@('spec', 'check', (Join-Path $PSScriptRoot 'datamodel.json')), @('spec', 'entities'))
Require ($specStep.Code -eq 0 -and $specStep.Json.results[0].output.ok -eq $true -and $specStep.Json.results[1].output -is [string]) 'run: spec steps'
Write-Host 'ok   run: spec steps'

# map runs in the launcher: its read subcommands work in a run; build and impact --html (they write) are refused.
$mapStep = Run-Steps @(@('map', 'list'), @('map', 'build', 'x', '--in', $dir), @('map', 'impact', 'Foo', '--html', (Join-Path $dir 'impact.html')), @('map', 'overview', '--project', 'nosuchmap')) @('--continue')
Require ($mapStep.Json.results.Count -eq 4 -and $mapStep.Json.results[0].exitCode -eq 0 -and $null -ne $mapStep.Json.results[0].output) "run: map list in a run: $($mapStep.Json.results[0] | ConvertTo-Json -Compress -Depth 5)"
Require ($mapStep.Json.results[1].exitCode -eq 2 -and $mapStep.Json.results[1].output.error -match "'map build' is not allowed inside 'oml batch'") 'run: map build refusal'
Require ($mapStep.Json.results[2].exitCode -eq 2 -and $mapStep.Json.results[2].output.error -match '--html' -and -not (Test-Path (Join-Path $dir 'impact.html'))) 'run: map impact --html refusal'
Require ($mapStep.Json.results[3].exitCode -ne 0 -and $mapStep.Json.results[3].output.error -and $mapStep.Json.results[3].output.error -notmatch 'not supported inside') 'run: map overview reaches the map command'
Write-Host 'ok   run: map reads work, map build and impact --html refused'

# stdin, and bad input.
$stdin = Run-Steps @(@('inspect', $mod, '--own'), @('validate', $mod)) @() $true
Require ($stdin.Code -eq 0 -and $stdin.Json.results.Count -eq 2 -and $stdin.Json.results[0].output.name -eq 'RunApp') 'run: steps from stdin'
Write-Host 'ok   run: steps from stdin ("-")'
foreach ($bad in @('{}', '{ "steps": [] }', '{ "steps": [ "inspect" ] }', '{ "steps": [ [] ] }', '{ "steps": [ ["a", 1] ] }', 'not json')) {
  $file = Join-Path $dir 'bad.json'; Set-Content $file $bad -Encoding utf8
  $text = & $Oml batch $file; $code = $LASTEXITCODE
  Require ($code -eq 2 -and ($text -join '') -match '"error"') "run: bad steps file was not refused with exit 2: $bad"
}
$text = & $Oml batch (Join-Path $dir 'missing.json'); Require ($LASTEXITCODE -eq 2 -and ($text -join '') -match 'Cannot read') 'run: missing steps file'
Write-Host 'ok   run: bad steps files refused with exit code 2'

# A chain of staged applies (apply A -> B, apply B -> C ...): the outputs only the next step reads are held open, not written,
# and the result is the same as with every file written (batch.chainInMemory off in a project config): same step outputs, same final module, same exit codes.
function Chain-Specs([string]$Folder, [int]$Count, [bool]$WithAction) {
  New-Item -ItemType Directory -Force $Folder | Out-Null
  for ($i = 1; $i -le $Count; $i++) {
    $entity = '{ "name": "ChainE' + $i + '", "attributes": [ { "name": "Label", "type": "Text" } ] }'
    $action = if ($WithAction -and $i % 2 -eq 0) { ', "serverActions": [ { "name": "ChainA' + $i + '", "flow": [] } ]' } else { '' }
    Set-Content (Join-Path $Folder "c$i.json") ('{ "entities": [ ' + $entity + ' ]' + $action + ' }') -Encoding utf8
  }
}
function Chain-Steps([string]$Folder, [int]$Count, [string]$Source) {
  $steps = @(); $prev = $Source
  for ($i = 1; $i -le $Count; $i++) { $out = Join-Path $Folder "o$i.oml"; $steps += , @('apply', $prev, (Join-Path $Folder "c$i.json"), $out); $prev = $out }
  $steps
}
# A step result as text, without the time and with the folder replaced, to compare two runs.
function Step-Text($result, [string]$Folder) {
  $copy = $result | ConvertTo-Json -Depth 50 | ConvertFrom-Json
  $copy.PSObject.Properties.Remove('ms'); $copy.PSObject.Properties.Remove('staged not written')
  ($copy | ConvertTo-Json -Depth 50 -Compress).Replace($Folder.Replace('\', '\\'), 'D')
}
function Final-Text([string]$File, [string]$Folder) { ((& $Oml inspect $File) -join "`n").Replace($Folder.Replace('\', '\\'), 'D').Replace($Folder, 'D') }

foreach ($mixed in $false, $true) {
  $on = Join-Path $dir "chain-on-$mixed"; $off = Join-Path $dir "chain-off-$mixed"
  Chain-Specs $on 4 $mixed; Chain-Specs $off 4 $mixed
  $a = Run-Steps (Chain-Steps $on 4 $mod)
  # a project whose config turns batch.chainInMemory off (warm and usage log off, as Set-TestConfig does)
  $noChain = Join-Path $dir 'no-chain'; New-Item -ItemType Directory -Force $noChain | Out-Null
  Set-TestConfig $noChain @{ 'batch.chainInMemory' = $false }
  Push-Location $noChain
  try { $b = Run-Steps (Chain-Steps $off 4 $mod) } finally { Pop-Location }
  Require ($a.Code -eq 0 -and $b.Code -eq 0 -and $a.Json.results.Count -eq 4 -and $b.Json.results.Count -eq 4) "run chain: exit codes $($a.Code) $($b.Code)"
  for ($i = 0; $i -lt 4; $i++) {
    Require ((Step-Text $a.Json.results[$i] $on) -ceq (Step-Text $b.Json.results[$i] $off)) "run chain (mixed $mixed): step $($i + 1) differs from the unchained run`n$(Step-Text $a.Json.results[$i] $on)`n$(Step-Text $b.Json.results[$i] $off)"
    Require ($a.Json.results[$i].output.saved -eq $true -and $a.Json.results[$i].exitCode -eq 0) "run chain: step $($i + 1) not saved"
  }
  Require (@(Get-ChildItem $on -Filter 'o*.oml').Count -eq 1 -and (Test-Path (Join-Path $on 'o4.oml'))) "run chain: only the last output must be a file, got: $((Get-ChildItem $on -Filter 'o*.oml').Name -join ', ')"
  Require (@(Get-ChildItem $off -Filter 'o*.oml').Count -eq 4) 'run chain: with batch.chainInMemory off every output must be a file'
  Require ($a.Json.results[0].'staged not written' -and $a.Json.results[2].'staged not written' -and -not $a.Json.results[3].'staged not written' -and -not $b.Json.results[0].'staged not written') 'run chain: the held outputs are marked on their steps, the last is not'
  # The keys in a module are new on every run, so the files are compared by what oml reads from them, not by their bytes.
  Require ((Final-Text (Join-Path $on 'o4.oml') $on) -ceq (Final-Text (Join-Path $off 'o4.oml') $off)) "run chain (mixed $mixed): the last module differs from the unchained one"
  Require ((((& $Oml inspect (Join-Path $on 'o4.oml') --own) -join '') -match 'ChainE4') -and (((& $Oml inspect (Join-Path $on 'o4.oml') --own) -join '') -match 'ChainE1')) 'run chain: the last module lacks an entity of an earlier step'
}
Write-Host 'ok   run: a chain of staged applies gives the same step outputs and the same last module as with every file written; only the last file is written'

# A named output is a file: step 2 reads o1, and a validate step names it too, so o1 is written as always.
$named = Join-Path $dir 'chain-named'; Chain-Specs $named 3 $false
$steps = @(Chain-Steps $named 3 $mod); $steps += , @('validate', (Join-Path $named 'o1.oml'))
$n = Run-Steps $steps
Require ($n.Code -eq 0 -and $n.Json.results[3].exitCode -eq 0 -and (Test-Path (Join-Path $named 'o1.oml')) -and -not (Test-Path (Join-Path $named 'o2.oml')) -and (Test-Path (Join-Path $named 'o3.oml'))) "run chain: an output another step names must be written: exit $($n.Code), files $((Get-ChildItem $named -Filter 'o*.oml').Name -join ', ')"
Require (-not $n.Json.results[0].'staged not written' -and $n.Json.results[1].'staged not written') 'run chain: only o2 is held (o1 is named by the validate step)'
Write-Host 'ok   run: an output that another step names is written; the rest of the chain is held'

# A step that does not apply (a bad spec key) stops nothing it should not: no file for the failing step, the held output the
# failing step never read is written, the earlier held one is not, and the exit code is the step's own.
$broken = Join-Path $dir 'chain-broken'; Chain-Specs $broken 3 $false
Set-Content (Join-Path $broken 'c3.json') '{ "entitiez": [] }' -Encoding utf8
$f = Run-Steps (Chain-Steps $broken 3 $mod)
Require ($f.Code -eq 1 -and $f.Json.results[0].exitCode -eq 0 -and $f.Json.results[1].exitCode -eq 0 -and $f.Json.results[2].exitCode -eq 1 -and $f.Json.results[2].output.saved -eq $false) "run chain: failing last step: exit $($f.Code)"
Require (-not (Test-Path (Join-Path $broken 'o3.oml')) -and (Test-Path (Join-Path $broken 'o2.oml')) -and -not (Test-Path (Join-Path $broken 'o1.oml'))) "run chain: after a failing spec only o2 is a file: $((Get-ChildItem $broken -Filter 'o*.oml').Name -join ', ')"
# A step that fails after it took the held module (the build refuses an unknown type): nothing of the chain is written.
$refused = Join-Path $dir 'chain-refused'; Chain-Specs $refused 3 $false
Set-Content (Join-Path $refused 'c3.json') '{ "entities": [ { "name": "Bad", "attributes": [ { "name": "X", "type": "NoSuchType" } ] } ] }' -Encoding utf8
$g = Run-Steps (Chain-Steps $refused 3 $mod)
Require ($g.Code -eq 1 -and $g.Json.results[2].output.saved -eq $false -and $g.Json.results[0].exitCode -eq 0) "run chain: refused last step: exit $($g.Code)"
# The reports of the held outputs that no file backs say so: saved false (also in the summary), a note naming the failed step, and the batch says it too.
foreach ($k in 0, 1) {
  $r = $g.Json.results[$k]
  Require ($r.output.saved -eq $false -and $r.output.summary.saved -eq $false -and $r.'staged not written' -match 'failed, so nothing was saved' -and $r.'staged not written' -match 'batch\.chainInMemory') "run chain: step $($k + 1) of a failed chain still reports a file: $($r | ConvertTo-Json -Depth 4 -Compress)"
}
Require ($g.Json.results[0].'staged not written' -match 'step 2 ' -and $g.Json.results[1].'staged not written' -match 'step 3 ' -and $g.Json.notWritten -match '2 staged output') "run chain: the batch result does not say the outputs were not written: $($g.Json.notWritten)"
# A chain that ends well says saved true for the held steps (the files are not there by design, with the note).
$ok = Run-Steps (Chain-Steps (Join-Path $dir 'chain-on-False') 4 $mod)
Require ($ok.Code -eq 0 -and $ok.Json.results[0].output.saved -eq $true -and $null -eq $ok.Json.notWritten -and $ok.Json.results[0].'staged not written' -match 'used it from memory') 'run chain: a chain that ended well must report saved true and no notWritten'
# The failing step is a held one too (a 4-step chain whose step 3 is refused and step 4 is cut off by it): steps 1 to 3 report nothing saved.
$chain4 = Join-Path $dir 'chain-refused4'; Chain-Specs $chain4 4 $false
Copy-Item (Join-Path $refused 'c3.json') (Join-Path $chain4 'c3.json') -Force
$h = Run-Steps (Chain-Steps $chain4 4 $mod)
Require ($h.Code -ge 1 -and $h.Json.results[2].output.saved -eq $false -and $h.Json.results[0].output.saved -eq $false -and $h.Json.results[1].output.saved -eq $false -and @(Get-ChildItem $chain4 -Filter 'o*.oml' -ErrorAction SilentlyContinue).Count -eq 0) "run chain: refused middle step: exit $($h.Code), $(@($h.Json.results | ForEach-Object { $_.output.saved }) -join ',')"
Require (@(Get-ChildItem $refused -Filter 'o*.oml' -ErrorAction SilentlyContinue).Count -eq 0) "run chain: a refused step in a chain wrote a file: $((Get-ChildItem $refused -Filter 'o*.oml').Name -join ', ')"
Require ((& $Oml inspect $mod --own | ConvertFrom-Json).name -eq 'RunApp' -and -not (Test-Path (Join-Path $refused 'o3.oml'))) 'run chain: the source changed'
Write-Host 'ok   run: a failing step in a chain writes nothing of its own; a held output nobody took is written; a refused build after a held output writes no file'

# Apply steps that are not a chain are untouched: same source twice, and an output replaced by a later step.
$plain = Join-Path $dir 'chain-plain'; Chain-Specs $plain 2 $false
$p = Run-Steps @(@('apply', $mod, (Join-Path $plain 'c1.json'), (Join-Path $plain 'o1.oml')), @('apply', $mod, (Join-Path $plain 'c2.json'), (Join-Path $plain 'o2.oml')))
Require ($p.Code -eq 0 -and (Test-Path (Join-Path $plain 'o1.oml')) -and (Test-Path (Join-Path $plain 'o2.oml')) -and -not $p.Json.results[0].'staged not written') 'run chain: two applies from one source are two files'
Write-Host 'ok   run: applies that do not chain write every file'
} finally { Remove-TestWorkFolder $Tmp }
