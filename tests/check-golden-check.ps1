# oml check's default (flat) output equals oml 2.2.2's on the tests/*.json fixtures: a script that reads 2.2.2's check
# output reads this build's the same way. tests/check-golden.json holds 2.2.2's output, made with 2.2.2's own build
# (main at da43c9c: git worktree add --detach <scratch> main, dotnet build src/OmlCli.csproj -c Release, then
# pwsh -NoProfile -File tests/check-golden-check.ps1 -Oml <scratch>/src/bin/Release/net10.0/oml.exe -Tmp <folder> -Update,
# then git worktree remove <scratch>). Never run -Update with a newer build: the golden is 2.2.2's contract.
# Compared after the noise a run cannot keep: times, generatedAt, omlVersion, input paths, the work folder in texts. 2.2.2
# printed findings, and word lists inside a detail (names a finding lists), in a random order from run to run, so findings
# are sorted and each detail and element is compared as its sorted words (the A/B comparison of 2.2.2 and 2.4.0 did the
# same). One oml batch builds the modules and checks them (Service Studio loads once), plus one cold `oml check` for the
# stdout path. About 15 s. Proved it can fail (a copy of this file and the golden): with CheckBad's 'unused-action' renamed
# in the golden it failed on "CheckBad finding only in 2.2.2" and "only now"; with one word of GoldRest's detail changed
# ("Consumers" to "Callers") it failed on that finding the same way. 2.2.2's build and the 2.4.0 trial build both pass.
param([string]$Oml, [string]$Tmp, [switch]$Update)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'check-golden'
try {
function Require($condition, $message) { if (-not $condition) { throw "check-golden-check: $message" } }
$golden = Join-Path $PSScriptRoot 'check-golden.json'
$dir = [IO.Path]::GetFullPath($Tmp)
$blanks = Join-Path $dir 'blank'; $mods = Join-Path $dir 'mods'
New-Item -ItemType Directory -Force $blanks, $mods | Out-Null

# Module name, kind, spec: every spec here builds on a blank module.
$fixtures = @(
  @('CheckBad', 'CrossDevice', 'check-bad.json'), @('CheckClean', 'CrossDevice', 'check-clean.json'),
  @('CheckWebBad', 'WebResponsive', 'check-web-bad.json'), @('CheckWebClean', 'WebResponsive', 'check-web-clean.json'),
  @('GoldLogic', 'CrossDevice', 'logic.json'), @('GoldRest', 'CrossDevice', 'rest.json'), @('GoldSql', 'CrossDevice', 'sql.json'),
  @('GoldStatic', 'CrossDevice', 'static.json'), @('GoldUi', 'CrossDevice', 'ui-sample.json'), @('GoldPlatform', 'CrossDevice', 'platform.json'),
  @('GoldService', 'Service', 'service.json'), @('GoldWeb', 'WebResponsive', 'web.json'), @('GoldWebLogic', 'WebResponsive', 'logic-web-extended.json')
)
# oml new is not a batch step: the blanks are made side by side.
$made = $fixtures | ForEach-Object -ThrottleLimit 8 -Parallel {
  $out = & $using:Oml new (Join-Path $using:blanks "$($_[0]).oml") --name $_[0] --kind $_[1] 2>&1
  [pscustomobject]@{ Name = $_[0]; Exit = $LASTEXITCODE; Text = ($out | ForEach-Object { "$_" }) -join "`n" }
}
foreach ($m in $made) { Require ($m.Exit -eq 0) "oml new $($m.Name) exited $($m.Exit): $($m.Text)" }

$steps = [System.Collections.Generic.List[object]]::new()
foreach ($f in $fixtures) { $steps.Add(@('apply', (Join-Path $blanks "$($f[0]).oml"), (Join-Path $PSScriptRoot $f[2]), (Join-Path $mods "$($f[0]).oml"))) }
# 2.2.2 had 36 rules. Every rule added since is off by default (CheckCatalog.Classic), so the comparison runs with default
# settings and stays 2.2.2's contract: a new rule never needs this golden changed (new rules have their own fixtures in check-check.ps1).
$rules222 = @('aggregate-unlimited','sql-unlimited','sql-column-order','query-in-loop','server-call-in-client-loop','multiple-server-calls','server-call-in-client-event','large-session-variable','render-assign','self-refreshing-aggregate','site-property-update','timer-long-timeout','anonymous-screen-server','registered-screen','escape-content-off','sql-expand-inline','sql-expand-inline-input','getuserid-client','getuserid-block-argument','site-property-secret','client-variable-secret','rest-no-auth','public-entity-writable','long-flow','deep-nesting','duplicated-flow','missing-description','unused-action','unused-query','upward-reference','side-reference-enduser','cycle','core-ui','foundation-business','large-module','unused-public')
& $Oml check --init-rules --out (Join-Path $dir 'all-rules.json') | Out-Null
Require ($LASTEXITCODE -eq 0) 'oml check --init-rules failed'
$allIds = @((Get-Content -Raw (Join-Path $dir 'all-rules.json') | ConvertFrom-Json).rules | ForEach-Object id)
Require ($rules222.Count -eq 36 -and @($rules222 | Where-Object { $allIds -notcontains $_ }).Count -eq 0) 'the 36 rules of 2.2.2 are not all in the catalog'
$onIds = @((Get-Content -Raw (Join-Path $dir 'all-rules.json') | ConvertFrom-Json).rules | Where-Object enabled | ForEach-Object id)
Require (@($onIds | Where-Object { $rules222 -notcontains $_ }).Count -eq 0) "a rule added after 2.2.2 is on by default: $(@($onIds | Where-Object { $rules222 -notcontains $_ }) -join ', ')"
foreach ($f in $fixtures) { $steps.Add(@('check', (Join-Path $mods "$($f[0]).oml"))) }
$steps.Add(@('check', '--in', $mods))
$stepsFile = Join-Path $dir 'steps.json'
[IO.File]::WriteAllText($stepsFile, (@{ steps = $steps } | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
$batchText = (& $Oml batch $stepsFile) -join "`n"
$batchExit = $LASTEXITCODE
$batch = $batchText | ConvertFrom-Json
Require ($batchExit -eq 0 -and @($batch.results).Count -eq $steps.Count) "oml batch exited $batchExit with $(@($batch.results).Count) of $($steps.Count) results: $batchText"
for ($i = 0; $i -lt $fixtures.Count; $i++) {
  $r = $batch.results[$i]
  Require ($r.exitCode -eq 0 -and $r.output.saved) "$($fixtures[$i][2]) did not save on $($fixtures[$i][0]): $($r | ConvertTo-Json -Depth 20 -Compress)"
}

# The work folder as it appears in texts (both slash forms), and a detail or element as its sorted words.
$paths = @($dir, $dir.Replace('\', '/')) | Sort-Object Length -Descending -Unique
function Clean([string]$s) { foreach ($p in $paths) { $s = $s.Replace($p, '<dir>') }; return $s }
function Words([string]$s) {
  $w = [string[]]@((Clean $s) -split '\s+' | ForEach-Object { $_.Trim().TrimEnd(',', ';', '.', ':') } | Where-Object { $_ })
  [Array]::Sort($w, [StringComparer]::Ordinal)
  return $w -join ' '
}
# Objects with their keys sorted, all the way down; strings cleaned.
function Sorted($o) {
  if ($null -eq $o) { return $null }
  if ($o -is [string]) { return (Clean $o) }
  if ($o -is [System.Collections.IDictionary] -or $o -is [System.Management.Automation.PSCustomObject]) {
    $names = if ($o -is [System.Collections.IDictionary]) { @($o.Keys) } else { @($o.PSObject.Properties.Name) }
    $h = [ordered]@{}
    foreach ($n in ($names | Sort-Object -CaseSensitive)) { $h[$n] = Sorted $o.$n }
    return $h
  }
  if ($o -is [System.Collections.IEnumerable]) { return , @(foreach ($x in $o) { Sorted $x }) }
  return $o
}
function Json($o) { ConvertTo-Json $o -Depth 30 -Compress }
# One check result as compared: what does not depend on the run, findings in a fixed order.
function Canon($r) {
  $findings = @(foreach ($f in @($r.findings)) {
    $g = Sorted $f
    if ($g.Contains('detail')) { $g['detail'] = Words $g['detail'] }
    if ($g.Contains('element')) { $g['element'] = Words $g['element'] }
    $g
  })
  $findings = @($findings | Sort-Object -CaseSensitive { Json $_ })
  $modules = @(@($r.modules) | ForEach-Object { [ordered]@{ application = Clean $_.application; name = $_.name } } | Sort-Object -CaseSensitive { $_.name })
  $warnings = @(@($r.warnings) | ForEach-Object { Json (Sorted $_) } | Sort-Object -CaseSensitive)
  return [ordered]@{ schema = $r.schema; modules = $modules; summary = (Sorted $r.summary); findings = $findings; warnings = $warnings }
}

$got = [ordered]@{}
for ($i = 0; $i -lt $fixtures.Count; $i++) {
  $r = $batch.results[$fixtures.Count + $i]
  Require ($r.exitCode -eq 0) "check $($fixtures[$i][0]) exited $($r.exitCode): $($r | ConvertTo-Json -Depth 20 -Compress)"
  $got[$fixtures[$i][0]] = Canon $r.output
}
$last = $batch.results[$steps.Count - 1]
Require ($last.exitCode -eq 0) "check --in exited $($last.exitCode): $($last | ConvertTo-Json -Depth 20 -Compress)"
$got['--in'] = Canon $last.output

if ($Update) {
  [IO.File]::WriteAllText($golden, ((ConvertTo-Json $got -Depth 30) -replace "`r`n", "`n") + "`n", [Text.UTF8Encoding]::new($false))
  Write-Host "check-golden-check: wrote $golden from $(& $Oml version)"
  return
}

Require (Test-Path -LiteralPath $golden) "no golden file ${golden}: make it with 2.2.2's build and -Update (see this file's header)"
$want = Get-Content -Raw -LiteralPath $golden | ConvertFrom-Json
$wantNames = @($want.PSObject.Properties.Name)
Require ((($wantNames | Sort-Object) -join ',') -ceq ((@($got.Keys) | Sort-Object) -join ',')) "the golden has [$($wantNames -join ', ')], this run checked [$(@($got.Keys) -join ', ')]"
$problems = [System.Collections.Generic.List[string]]::new()
foreach ($name in $wantNames) {
  $w = Sorted $want.$name; $g = $got[$name]
  foreach ($k in 'schema', 'modules', 'summary', 'warnings') {
    if ((Json $w[$k]) -cne (Json $g[$k])) { $problems.Add("$name ${k}: 2.2.2 $(Json $w[$k]) / now $(Json $g[$k])") }
  }
  $wf = @(@($w['findings']) | ForEach-Object { Json $_ }); $gf = @(@($g['findings']) | ForEach-Object { Json $_ })
  foreach ($x in $wf) { if ($gf -cnotcontains $x) { $problems.Add("$name finding only in 2.2.2: $x") } }
  foreach ($x in $gf) { if ($wf -cnotcontains $x) { $problems.Add("$name finding only now: $x") } }
  if ($wf.Count -ne $gf.Count) { $problems.Add("$name findings: 2.2.2 $($wf.Count), now $($gf.Count)") }
}
# The stdout path of a cold process prints the same as the batch step.
$coldText = (& $Oml check (Join-Path $mods 'CheckBad.oml')) -join "`n"
Require ($LASTEXITCODE -eq 0) "oml check CheckBad.oml exited ${LASTEXITCODE}: $coldText"
if ((Json (Canon ($coldText | ConvertFrom-Json))) -cne (Json $got['CheckBad'])) { $problems.Add("CheckBad: a cold oml check differs from its batch step: $coldText") }
Require ($problems.Count -eq 0) "check's flat output differs from 2.2.2's ($($problems.Count)):`n$($problems -join "`n")"
Write-Host "check-golden-check ok ($($got.Count) check outputs equal 2.2.2's, $(@($got.Values | ForEach-Object { @($_.findings).Count } | Measure-Object -Sum).Sum) findings)"
} finally { Remove-TestWorkFolder $Tmp }
