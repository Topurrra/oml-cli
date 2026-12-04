# Checks inspect --only: it builds only the sections it names, and what it returns must equal those keys of a full inspect,
# byte for byte (each key's value as the raw JSON text) and in the same order, with and without --own, for every group
# (actions, rest, static), every output key (serverActions, restClients, ...), every plain section, and a few lists, on a
# Reactive module, a Traditional Web module and a Service module. Also: --only on --in, --history and --changed-since.
# Fast: one oml batch builds the fixtures and one more runs every inspect (Service Studio loads once, each module once),
# plus one cold `oml inspect --only` that must print what its batch step printed, and one bad name (exit 2 stops a batch).
# Proved it can fail (2.4.0 trial build, a copy of this file): with $groups['restClients'] set to @('restServices') it failed
# on "OnlyR-5.oml --only restClients returned keys [restClients], the full inspect has [restServices] among them"; with
# "Order" renamed in the full inspect's entities text it failed on "OnlyR-5.oml --only entities differs from the full
# inspect at 'entities'". About 20 s (186 inspects), where one cold process per inspect took minutes.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'inspect-only'
try {
function Require($condition, $message) { if (-not $condition) { throw "inspect-only-check: $message" } }
$dir = $Tmp

# Fixtures: logic.json, rest.json, static.json, ui-sample.json, sql.json and platform.json on a Reactive module (actions, REST, static entities, screens, blocks, roles,
# timers, processes), web.json on a Reactive-type module that holds Traditional Web screens (session variables, UI flows),
# service.json on a Service module. oml new is not a batch step; the applies are the steps of the first batch.
$steps = [System.Collections.Generic.List[object]]::new()
$labels = [System.Collections.Generic.List[string]]::new()
function Step([string]$label, [string[]]$arguments) { $steps.Add($arguments); $labels.Add($label) }
function Build($kind, $name, $specs) {
  $cur = Join-Path $dir "$name-blank.oml"
  $out = (& $Oml new $cur --name $name --kind $kind 2>&1) -join "`n"
  Require ($LASTEXITCODE -eq 0) "oml new $name exited ${LASTEXITCODE}: $out"
  $i = 0
  foreach ($spec in $specs) {
    $next = Join-Path $dir ("$name-$i.oml"); $i++
    Step "apply $spec on $name" @('apply', $cur, (Join-Path $PSScriptRoot $spec), $next)
    $cur = $next
  }
  return $cur
}
$reactive = Build 'CrossDevice' 'OnlyR' @('logic.json', 'rest.json', 'static.json', 'ui-sample.json', 'sql.json', 'platform.json')
$web = Build 'WebResponsive' 'OnlyW' @('web.json')
$service = Build 'Service' 'OnlyS' @('service.json')
$applies = $steps.Count

# --only name -> the output keys it selects.
$groups = [ordered]@{
  actions = @('serverActions', 'serviceActions', 'clientActions'); rest = @('restClients', 'restServices'); static = @('staticEntities')
  serverActions = @('serverActions'); serviceActions = @('serviceActions'); clientActions = @('clientActions')
  restClients = @('restClients'); restServices = @('restServices'); staticEntities = @('staticEntities')
}
foreach ($plain in 'entities', 'structures', 'screens', 'blocks', 'references', 'timers', 'roles', 'processes', 'siteProperties', 'sessionVariables', 'exceptions', 'uiFlows', 'otherContent') { $groups[$plain] = @($plain) }
# Keys that are not sections of the module: they come with every output.
$always = @('name', 'kind', 'unreadable', 'changedSince')
# One name at a time, then lists.
$cases = @($groups.Keys | ForEach-Object { , @($_) }) + @(, @('entities', 'actions')) + @(, @('screens', 'blocks', 'roles', 'siteProperties')) + @(, @('rest', 'static', 'processes', 'timers')) + @(, @('references', 'entities'))

# The comparisons, each a full step and its --only steps: (module, flags, full label, [(label, case)]).
$plan = [System.Collections.Generic.List[object]]::new()
foreach ($mod in $reactive, $web, $service) {
  foreach ($own in @($false, $true)) {
    $extra = @(if ($own) { '--own' })
    $fullLabel = "$([IO.Path]::GetFileName($mod)) $(if ($own) { '--own ' })full"
    Step $fullLabel (@('inspect', $mod) + $extra)
    $each = foreach ($case in $cases) {
      $label = "$([IO.Path]::GetFileName($mod)) $(if ($own) { '--own ' })--only $($case -join ',')"
      Step $label (@('inspect', $mod) + $extra + @('--only', ($case -join ',')))
      , @($label, $case)
    }
    $plan.Add([pscustomobject]@{ Full = $fullLabel; Own = $own; Each = @($each) })
  }
}
# --history and --changed-since go through the same path: --only <x> equals those keys of the full run with the same flags.
$flagSets = @(@('--history'), @('--own', '--history'), @('--changed-since', '2000-01-01'), @('--own', '--changed-since', '2999-01-01'))
foreach ($flags in $flagSets) {
  Step "$($flags -join ' ') full" (@('inspect', $reactive) + $flags)
  foreach ($only in 'entities', 'actions', 'screens', 'actions,rest') { Step "$($flags -join ' ') --only $only" (@('inspect', $reactive) + $flags + @('--only', $only)) }
}
# --only on --in: each module's entry equals the same keys of that module's own run.
$folder = Join-Path $dir 'many'; New-Item -ItemType Directory -Force $folder | Out-Null
Step 'in' @('inspect', '--in', $folder, '--own', '--only', 'actions,screens')
$singles = @(@('R.oml', $reactive), @('W.oml', $web), @('S.oml', $service))
foreach ($pair in $singles) { Step "single $($pair[0])" @('inspect', $pair[1], '--own', '--only', 'actions,screens') }

# The --in folder needs the built modules before the inspect steps run: the first batch builds them, then they are copied.
$stepsFile = Join-Path $dir 'build.json'
[IO.File]::WriteAllText($stepsFile, (@{ steps = @($steps | Select-Object -First $applies) } | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
$buildText = (& $Oml batch $stepsFile) -join "`n"
Require ($LASTEXITCODE -eq 0) "the build batch exited ${LASTEXITCODE}: $buildText"
$build = $buildText | ConvertFrom-Json
for ($i = 0; $i -lt $applies; $i++) { Require ($build.results[$i].exitCode -eq 0 -and $build.results[$i].output.saved) "$($labels[$i]) did not save: $($build.results[$i] | ConvertTo-Json -Depth 20 -Compress)" }
Copy-Item $reactive (Join-Path $folder 'R.oml'); Copy-Item $web (Join-Path $folder 'W.oml'); Copy-Item $service (Join-Path $folder 'S.oml')

$stepsFile = Join-Path $dir 'inspect.json'
[IO.File]::WriteAllText($stepsFile, (@{ steps = @($steps | Select-Object -Skip $applies) } | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
$batchText = (& $Oml batch $stepsFile) -join "`n"
Require ($LASTEXITCODE -eq 0) "the inspect batch exited ${LASTEXITCODE}: $batchText"
$doc = [System.Text.Json.JsonDocument]::Parse($batchText)
$results = @($doc.RootElement.GetProperty('results').EnumerateArray())
Require ($results.Count -eq $steps.Count - $applies) "the inspect batch returned $($results.Count) of $($steps.Count - $applies) results"
# label -> the output's top-level properties, in order: name -> the raw JSON text of its value.
$out = @{}
for ($i = 0; $i -lt $results.Count; $i++) {
  $label = $labels[$applies + $i]
  Require ($results[$i].GetProperty('exitCode').GetInt32() -eq 0) "$label exited $($results[$i].GetProperty('exitCode')): $($results[$i].GetRawText())"
  $h = [ordered]@{}
  foreach ($p in $results[$i].GetProperty('output').EnumerateObject()) { $h[$p.Name] = $p.Value.GetRawText() }
  $out[$label] = $h
}

$checked = 0; $nonEmpty = 0
foreach ($p in $plan) {
  $full = $out[$p.Full]
  Require ($full.Count -gt 3) "$($p.Full) has no sections: $(@($full.Keys) -join ', ')"
  foreach ($pair in $p.Each) {
    $label = $pair[0]; $case = $pair[1]
    $got = $out[$label]
    $keys = @($case | ForEach-Object { $groups[$_] } | Select-Object -Unique)
    if ($p.Own) { $keys = @($keys | Where-Object { $_ -ne 'references' }) }
    # Same keys as the full output has among the asked ones, in the full output's order, nothing else.
    $want = [ordered]@{}
    foreach ($k in $full.Keys) { if ($keys -contains $k) { $want[$k] = $full[$k] } }
    $gotSections = @($got.Keys | Where-Object { $always -notcontains $_ })
    Require ((@($gotSections) -join ',') -ceq (@($want.Keys) -join ',')) "$label returned keys [$($gotSections -join ',')], the full inspect has [$(@($want.Keys) -join ',')] among them"
    foreach ($k in $want.Keys) {
      Require ($got[$k] -ceq $want[$k]) "$label differs from the full inspect at '$k'"
      if ($want[$k] -notin '[]', 'null') { $nonEmpty++ }
    }
    $checked++
  }
}
# The runs above compared something: most of the sections of these modules are not empty.
Require ($checked -ge 150) "only $checked comparisons ran"
Require ($nonEmpty -ge 100) "only $nonEmpty non-empty sections were compared (the fixtures lost their content?)"

foreach ($flags in $flagSets) {
  $full = $out["$($flags -join ' ') full"]
  foreach ($only in 'entities', 'actions', 'screens', 'actions,rest') {
    $got = $out["$($flags -join ' ') --only $only"]
    $keys = @($only -split ',' | ForEach-Object { $groups[$_] } | Select-Object -Unique)
    foreach ($k in $got.Keys) {
      if ($always -contains $k) { continue }
      Require ($keys -contains $k -and $full.Contains($k) -and $got[$k] -ceq $full[$k]) "$($flags -join ' ') --only $only differs at '$k'"
    }
    foreach ($k in $keys) { if ($full.Contains($k)) { Require ($got.Contains($k)) "$($flags -join ' ') --only $only lost '$k'" } }
  }
}

$many = $out['in']['modules'] | ConvertFrom-Json
foreach ($pair in $singles) {
  $entry = $many | Where-Object file -eq $pair[0]
  Require ($null -ne $entry) "--in --only has no entry for $($pair[0]): $($out['in']['modules'])"
  $single = $out["single $($pair[0])"]
  foreach ($k in 'serverActions', 'serviceActions', 'clientActions', 'screens') {
    $a = if ($null -ne $entry.PSObject.Properties[$k]) { ConvertTo-Json @($entry.$k) -Depth 50 -Compress } else { $null }
    $b = if ($single.Contains($k)) { ConvertTo-Json @($single[$k] | ConvertFrom-Json) -Depth 50 -Compress } else { $null }
    Require ($a -ceq $b) "--in --only differs from the single run at '$k' of $($pair[0])"
  }
}

# A cold process prints what its batch step printed (the batch keeps each command's output as it is).
$coldText = (& $Oml inspect $reactive --only rest,static,processes,timers) -join "`n"
Require ($LASTEXITCODE -eq 0) "a cold inspect --only rest,static,processes,timers exited ${LASTEXITCODE}: $coldText"
$cold = [ordered]@{}
$coldDoc = [System.Text.Json.JsonDocument]::Parse($coldText)
foreach ($p in $coldDoc.RootElement.EnumerateObject()) { $cold[$p.Name] = $p.Value.GetRawText() }
$coldDoc.Dispose()
$batchOne = $out["$([IO.Path]::GetFileName($reactive)) --only rest,static,processes,timers"]
Require ((@($cold.Keys) -join ',') -ceq (@($batchOne.Keys) -join ',') -and -not @($cold.Keys | Where-Object { $cold[$_] -cne $batchOne[$_] })) "a cold inspect --only rest,static,processes,timers differs from its batch step: $coldText"
$doc.Dispose()

# Bad names still stop before the module is read; the message names the section.
$bad = (& $Oml inspect $reactive --only entities,nonsense 2>&1) -join "`n"
Require ($LASTEXITCODE -eq 2 -and $bad -like "*nonsense*") "a bad --only name must exit 2 and name it: $bad"
Write-Host "inspect-only-check ok ($checked comparisons, $nonEmpty non-empty sections, $($results.Count) inspects in one batch)"
} finally { Remove-TestWorkFolder $Tmp }
