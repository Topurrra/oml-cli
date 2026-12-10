# Element paths: a unique top-level name wins, qualified forms work, an ambiguous name lists every candidate with a
# path that works in describe, tree and edits, a path never falls through to another element, edits never reach a
# referenced element, and index paths name the same element on every load.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'paths'
try {
function Require($ok, $message) { if (-not $ok) { throw $message } }
function Oml([string[]]$cliArgs) {
  $text = & $Oml @cliArgs 2>$null
  [pscustomobject]@{ Code = $LASTEXITCODE; Json = (($text -join "`n") | ConvertFrom-Json); Text = ($text -join "`n") }
}
function Apply($source, $json, $out) {
  $spec = Join-Path $Tmp 'paths-spec.json'; Set-Content -Path $spec -Value $json -Encoding utf8
  Remove-Item $out -ErrorAction SilentlyContinue
  & $Oml apply $source $spec $out 2>$null | ConvertFrom-Json
}
function Run([string[][]]$steps) {
  $file = Join-Path $Tmp 'paths-steps.json'
  @{ steps = $steps } | ConvertTo-Json -Depth 6 | Set-Content $file
  ((& $Oml batch $file --continue) -join "`n" | ConvertFrom-Json).results
}

foreach ($p in 'PathsProd', 'PathsTest') { & $Oml new (Join-Path $Tmp "$p-blank.oml") --name $p --kind CrossDevice | Out-Null }
$prod = Join-Path $Tmp 'PathsProd.oml'
$r = Apply (Join-Path $Tmp 'PathsProd-blank.oml') '{ "entities": [{ "name": "Region", "public": true, "attributes": [{ "name": "Label" }] }], "serverActions": [{ "name": "GetThing", "public": true }], "structures": [{ "name": "Thing", "public": true, "attributes": [{ "name": "Label" }] }] }' $prod
Require $r.saved 'producer'
# Names the model accepts side by side: a screen and an entity, a block and a screen in other flows, a flow and a
# screen, a server action and a block, two screen locals, own elements named like referenced ones, a screen named
# like a container in another screen. Plus a switch and a block instance, for index paths.
$m = Join-Path $Tmp 'paths.oml'
$spec = @{
  references = @(@{ producer = $prod; elements = @('Region', 'GetThing', 'Thing') })
  entities = @(@{ name = 'Sector'; attributes = @(@{ name = 'Label' }) }, @{ name = 'Ledger'; attributes = @(@{ name = 'SectorId'; type = 'Sector Identifier' }) })
  staticEntities = @(@{ name = 'Tier'; attributes = @(@{ name = 'Code' }, @{ name = 'Weight'; type = 'Integer' })
    records = @(@{ identifier = 'Gold'; label = 'Gold'; order = 1; values = [ordered]@{ Code = '"g"'; Weight = '3' } }, @{ identifier = 'Silver'; label = 'Silver'; order = 2; values = [ordered]@{ Weight = '2'; Code = '"s"' } }) })
  serverActions = @(@{ name = 'Menu' }, @{ name = 'Report'; flow = @(@{ kind = 'aggregate'; name = 'Rows'; sources = @('Sector', 'Ledger')
      joins = @(@{ type = 'only with'; left = 'Ledger'; right = 'Sector'; condition = 'Ledger.SectorId = Sector.Id' }) }) }, @{ name = 'Classify'; inputs = @(@{ name = 'N'; type = 'Integer' }); outputs = @(@{ name = 'R'; type = 'Integer' })
    flow = @(@{ kind = 'switch'; name = 'S'; cases = @(@{ condition = 'N = 1'; next = 'A1' }, @{ condition = 'N = 2'; next = 'A2' }, @{ condition = 'N = 3'; next = 'A3' }, @{ condition = 'N > 0'; next = 'A4' }); otherwise = 'A0' },
      @{ kind = 'assign'; name = 'A1'; assign = @{ R = '1' }; next = 'End' }, @{ kind = 'assign'; name = 'A2'; assign = @{ R = '2' }; next = 'End' },
      @{ kind = 'assign'; name = 'A3'; assign = @{ R = '3' }; next = 'End' }, @{ kind = 'assign'; name = 'A4'; assign = @{ R = '4' }; next = 'End' },
      @{ kind = 'assign'; name = 'A0'; assign = @{ R = '0' }; next = 'End' }) })
  blocks = @(@{ name = 'Card'; flow = 'Common' }, @{ name = 'Menu'; flow = 'Common' },
    @{ name = 'Badge'; flow = 'Common'; inputs = @(@{ name = 'Zed'; type = 'Text' }, @{ name = 'Alpha'; type = 'Text' }, @{ name = 'Mid'; type = 'Text' }) })
  screens = @(
    @{ name = 'Sector' }, @{ name = 'Card' }, @{ name = 'Admin' }, @{ name = 'Users'; flow = 'Admin' },
    @{ name = 'Other'; locals = @(@{ name = 'Shared'; type = 'Integer' }) }, @{ name = 'Third'; locals = @(@{ name = 'Shared'; type = 'Integer' }) },
    @{ name = 'Region' }, @{ name = 'GetThing'; locals = @(@{ name = 'Thing'; type = 'PathsProd.Thing' }) },
    @{ name = 'Dashboard'; widgets = @(@{ type = 'Expression'; name = 'Caption'; value = '"dashboard caption"' }) },
    @{ name = 'Home'; widgets = @(@{ type = 'Container'; name = 'Dashboard'; children = @(@{ type = 'Expression'; name = 'Title'; value = '"home title"' }, @{ type = 'Expression'; name = 'Caption'; value = '"home caption"' }) }) },
    @{ name = 'Badges'; widgets = @(@{ type = 'BlockInstance'; name = 'Inst'; sourceBlock = 'Badge'; args = [ordered]@{ Mid = '"m"'; Alpha = '"a"'; Zed = '"z"' } }) },
    @{ name = 'Alpha'; actions = @(@{ name = 'Save'; locals = @(@{ name = 'Note'; type = 'Text' }); flow = @() }) }, @{ name = 'Beta'; actions = @(@{ name = 'Save'; flow = @() }) })
} | ConvertTo-Json -Depth 10
$r = Apply (Join-Path $Tmp 'PathsTest-blank.oml') $spec $m
Require ($r.saved -and !$r.newErrors) "the model refused names it should accept: $($r | ConvertTo-Json -Depth 6 -Compress)"

function Kind($path, $module = $m) { $d = Oml @('describe', $module, $path); Require ($d.Code -eq 0) "describe '$path' failed: $($d.Json.error)"; $d.Json }
# This module's own top-level element wins over a referenced and a nested one of the same name.
Require ((Kind 'Region').kind -eq 'Screen') 'own screen Region did not win over PathsProd.Region'
Require ((Kind 'GetThing').kind -eq 'Screen') 'own screen GetThing did not win over PathsProd.GetThing'
Require ((Kind 'PathsProd.Region').element -eq 'PathsProd.Region') 'Module.Name did not pick the reference'
Require ((Kind 'Thing').element -eq 'PathsProd.Thing') 'a referenced element did not win over a nested local'
Require ((Kind 'GetThing/Thing').kind -eq 'LocalVariable') 'Screen/Local did not resolve'
# Qualified forms.
Require ((Kind 'MainFlow/Sector').kind -eq 'Screen') 'Flow/Screen'
Require ((Kind 'Screen:Sector').kind -eq 'Screen') 'Kind:Name (Screen)'
Require ((Kind 'Entity:Sector').kind -eq 'ServerEntity') 'Kind:Name (Entity)'
Require ((Kind 'PathsTest.Admin/Users').element -eq 'PathsTest.Users') 'own Module.Flow/Screen'
Require ((Kind 'Admin/Users').element -eq 'PathsTest.Users') 'the rest of the path did not pick the flow Admin over the screen Admin'
$t = Oml @('tree', $m, 'PathsProd.Thing'); Require ($t.Code -eq 0 -and $t.Json.name -eq 'Thing') 'tree Module.Name'
# One kind name for a UI flow, a screen and a block in a Reactive app, in inspect, tree, describe and flow; inspect says "ui".
$ins = Oml @('inspect', $m)
Require ($ins.Json.kind -eq 'CrossDevice' -and $ins.Json.ui -eq 'Reactive') "inspect ui: $($ins.Json.kind) $($ins.Json.ui)"
$hdr = Oml @('inspect', '--header', $m); Require ($hdr.Json.ui -eq 'Reactive') 'inspect --header ui'
$flowKind = @($ins.Json.uiFlows | Where-Object name -eq 'MainFlow')[0].kind
$tf = Oml @('tree', $m, 'MainFlow', '--depth', '1')
$ts = @($tf.Json.children | Where-Object name -eq 'Sector')[0]
$tb = Oml @('tree', $m, 'Common/Card')
Require ($flowKind -eq 'MobileFlow' -and $tf.Json.kind -eq $flowKind -and $tf.Json.type -eq $flowKind) "flow kind: inspect $flowKind, tree $($tf.Json.kind)/$($tf.Json.type)"
Require ($ts.kind -eq 'Screen' -and $ts.kind -eq (Kind 'MainFlow/Sector').kind -and $ts.type -eq 'MobileScreen') "screen kind: tree $($ts.kind)/$($ts.type)"
Require ($tb.Json.kind -eq 'Block' -and $tb.Json.kind -eq (Kind 'Common/Card').kind) "block kind: tree $($tb.Json.kind)"
$ft = (& $Oml flow $m 'MainFlow/Sector' 2>&1) -join ''
Require ($ft -match "is a Screen, not a flow" -and $ft -notmatch 'WebScreen|MobileScreen') "flow prints the same screen kind: $ft"
$fd = Oml @('find', 'Sector', $m); Require ($fd.Text -match '"kind":"Screen"' -and $fd.Text -notmatch 'MobileScreen|WebScreen') "find screen kind: $($fd.Text)"

# A path never falls through: the first group with a match decides, also for writes.
foreach ($case in @(@('Dashboard/Title', "no element 'Title' under 'Dashboard' \(Screen\)"), @('Region/Label', "no element 'Label' under 'Region' \(Screen\)"))) {
  $d = Oml @('describe', $m, $case[0])
  Require ($d.Code -eq 2 -and $d.Json.error -match $case[1]) "describe $($case[0]) fell through: $($d.Text)"
}
$edits = @(
  @('{"op":"set","element":"Dashboard/Title","properties":{"value":"\"changed\""}}', "no element 'Title' under 'Dashboard' \(Screen\)"),
  @('{"op":"delete","element":"Dashboard/Title"}', "no element 'Title' under 'Dashboard' \(Screen\)"),
  @('{"op":"set","element":"Region/Label","properties":{"description":"changed"}}', "no element 'Label' under 'Region' \(Screen\)"),
  @('{"op":"set","element":"PathsProd.Region/Label","properties":{"description":"changed"}}', 'belongs to the referenced module \w+; it cannot be changed here'),
  @('{"op":"set","element":"Thing","properties":{"description":"changed"}}', 'belongs to the referenced module \w+; it cannot be changed here'))
foreach ($case in $edits) {
  $out = Join-Path $Tmp 'paths-refused.oml'
  $r = Apply $m "{`"edits`":[$($case[0])]}" $out
  Require (!$r.saved -and !(Test-Path $out) -and ($r.problems -join ' ') -match $case[1]) "edit was not refused ($($case[0])): $($r | ConvertTo-Json -Depth 5 -Compress)"
}
# A change must name each part exactly: a part that matches several elements of its group is refused, even when only
# one of them holds the rest of the path. A read may let the rest of the path choose.
Require ((Kind 'Save/Note').kind -eq 'LocalVariable') 'a read of Save/Note did not resolve'
foreach ($case in @(@('Save/Note', "'Save' matches 2 elements.*Alpha/Save \(ScreenAction\), Beta/Save \(ScreenAction\)"), @('Admin/Users', "'Admin' matches 2 elements.*MobileFlow:Admin, Screen:Admin"))) {
  $r = Apply $m "{`"edits`":[{`"op`":`"set`",`"element`":`"$($case[0])`",`"properties`":{`"description`":`"x`"}}]}" (Join-Path $Tmp 'paths-refused.oml')
  Require (!$r.saved -and ($r.problems -join ' ') -match $case[1]) "write $($case[0]) was not refused with its candidates: $($r.problems -join '; ')"
}
foreach ($path in 'Alpha/Save/Note', 'MobileFlow:Admin/Users') {
  $r = Apply $m "{`"edits`":[{`"op`":`"set`",`"element`":`"$path`",`"properties`":{`"description`":`"x`"}}]}" (Join-Path $Tmp 'paths-exact.oml')
  Require ($r.saved -and !$r.problems) "write $path failed: $($r.problems -join '; ')"
}
# The full path changes exactly the nested element, and the screen of the same name stays as it was.
$edited = Join-Path $Tmp 'paths-home.oml'
$r = Apply $m '{"edits":[{"op":"set","element":"Home/Dashboard/Title","properties":{"value":"\"changed title\""}}]}' $edited
Require ($r.saved -and !$r.problems) "Home/Dashboard/Title: $($r.problems -join '; ')"
Require ((Kind 'Screen:Home' $edited).text -match 'Expression Title value="changed title"') 'the edit did not change Home/Dashboard/Title'
Require ((Kind 'Screen:Dashboard' $edited).text -match 'value="dashboard caption"' -and (Kind 'Screen:Dashboard' $edited).text -notmatch 'changed') 'the edit changed the screen Dashboard'
# One widget name in two screens at different depths (Dashboard/Caption, Home/Dashboard/Caption): a change by the bare
# name or under the flow is refused with both exact paths, never made on the shallower one. Each exact path still works.
foreach ($path in 'Caption', 'MainFlow/Caption') {
  foreach ($edit in @("{`"op`":`"set`",`"element`":`"$path`",`"properties`":{`"value`":`"\`"x\`"`"}}", "{`"op`":`"delete`",`"element`":`"$path`"}", "{`"op`":`"rename`",`"element`":`"$path`",`"to`":`"Renamed`"}")) {
    $out = Join-Path $Tmp 'paths-refused.oml'
    $r = Apply $m "{`"edits`":[$edit]}" $out
    Require (!$r.saved -and !(Test-Path $out) -and ($r.problems -join ' ') -match "ambiguous path '$path'.*Container:Dashboard/Caption \(Expression\), Dashboard/Caption \(Expression\)") "a change of $path picked one of two screens' Caption: $($r | ConvertTo-Json -Depth 5 -Compress)"
  }
}
$edited = Join-Path $Tmp 'paths-caption.oml'
$r = Apply $m '{"edits":[{"op":"set","element":"Home/Dashboard/Caption","properties":{"value":"\"changed caption\""}},{"op":"set","element":"Dashboard/Caption","properties":{"value":"\"other caption\""}}]}' $edited
Require ($r.saved -and !$r.problems) "exact Caption paths: $($r.problems -join '; ')"
Require ((Kind 'Screen:Home' $edited).text -match 'Expression Caption value="changed caption"' -and (Kind 'Screen:Dashboard' $edited).text -match 'Expression Caption value="other caption"') 'an exact Caption path did not reach its own screen'
# replaceWidgets reads its "at" path by the same write rules: no fall-through, no referenced element, each part exact.
$widgets = '"widgets":[{"type":"Expression","name":"Fresh","value":"\"fresh\""}]'
foreach ($case in @(@('Dashboard/Title', "no element 'Title' under 'Dashboard' \(Screen\)"), @('Thing', 'belongs to the referenced module \w+; it cannot be changed here'),
    @('Save/Note', "'Save' matches 2 elements.*Alpha/Save \(ScreenAction\), Beta/Save \(ScreenAction\)"), @('Admin/Users', "'Admin' matches 2 elements.*MobileFlow:Admin, Screen:Admin"))) {
  $out = Join-Path $Tmp 'paths-refused.oml'
  $r = Apply $m "{`"edits`":[{`"op`":`"replaceWidgets`",`"at`":`"$($case[0])`",$widgets}]}" $out
  Require (!$r.saved -and !(Test-Path $out) -and ($r.problems -join ' ') -match $case[1]) "replaceWidgets at $($case[0]) was not refused: $($r | ConvertTo-Json -Depth 5 -Compress)"
}
$replaced = Join-Path $Tmp 'paths-replaced.oml'
$r = Apply $m "{`"edits`":[{`"op`":`"replaceWidgets`",`"at`":`"Home/Dashboard`",$widgets},{`"op`":`"replaceWidgets`",`"at`":`"MobileFlow:Admin/Users`",$widgets}]}" $replaced
Require ($r.saved -and !$r.problems) "replaceWidgets at exact paths: $($r.problems -join '; ')"
$homeText = (Kind 'Screen:Home' $replaced).text
Require ($homeText -match 'Container Dashboard' -and $homeText -match 'Expression Fresh' -and $homeText -notmatch 'home title') "replaceWidgets did not replace inside Home/Dashboard: $homeText"
Require ((Kind 'Screen:Dashboard' $replaced).text -match 'value="dashboard caption"') 'replaceWidgets at Home/Dashboard changed the screen Dashboard'
Require ((Kind 'MobileFlow:Admin/Users' $replaced).text -match 'Expression Fresh') 'replaceWidgets at MobileFlow:Admin/Users did not reach the screen Users'

# Ambiguous names: every candidate is listed with its kind and a path, and each path works in describe, tree and edits.
$renames = @(); $expected = @()
foreach ($name in 'Sector', 'Card', 'Admin', 'Shared', 'Menu') {
  $d = Oml @('describe', $m, $name)
  Require ($d.Code -eq 2 -and $d.Json.error -match "ambiguous path '$name': 2 elements match") "describe $name was not ambiguous: $($d.Text)"
  $listed = ($d.Json.error -split 'exact paths: ')[1] -split ', '
  Require ($listed.Count -eq 2) "describe $name listed $($listed.Count) candidates: $($d.Json.error)"
  $tree = Oml @('tree', $m, $name)
  Require ($tree.Code -eq 2 -and $tree.Json.error -eq $d.Json.error) "tree $name did not give the same error"
  $seen = @{}
  foreach ($item in $listed) {
    $path = $item -replace ' \([A-Za-z]+\)$', ''
    $kind = if ($item -match ' \(([A-Za-z]+)\)$') { $Matches[1] } else { ($path -split '/')[-1] -replace ':.*$', '' }
    $one = Kind $path
    Require ($one.kind -eq $kind) "listed path $path gave kind $($one.kind), expected $kind"
    $seen["$($one.element) $($one.kind)"] = 1
    $t = Oml @('tree', $m, $path); Require ($t.Code -eq 0 -and $t.Json.path -eq $path) "tree $path failed: $($t.Json.error)"
    # Locals and widgets of new screens may be renamed; the edit must reach exactly the listed element.
    if ($kind -eq 'LocalVariable') { $new = "$($path -replace '/.*$', '')Shared"; $renames += @{ op = 'rename'; element = $path; to = $new }; $expected += , @("$($path -replace '/.*$', '')/$new", $kind) }
  }
  Require ($seen.Count -eq 2) "the listed paths of $name did not name 2 different elements"
}
$renamed = Join-Path $Tmp 'paths-renamed.oml'
$r = Apply $m (@{ edits = $renames } | ConvertTo-Json -Depth 6) $renamed
Require ($r.saved -and !$r.problems) "renames on the listed paths failed: $($r.problems -join '; ')"
foreach ($e in $expected) { Require ((Kind $e[0] $renamed).kind -eq $e[1]) "rename did not reach $($e[0])" }

# find gives each match a path that describe accepts, and every element apply made resolves by it (one process).
$i = Oml @('inspect', $m, '--own')
$names = @($i.Json.entities.name) + @($i.Json.serverActions.name) + @($i.Json.screens.name) + @($i.Json.blocks.name) + @($i.Json.structures.name) | Sort-Object -Unique
$found = Run @($names | ForEach-Object { , @('find', $_, $m) })
$paths = @($found | ForEach-Object { $_.output.matches } | Where-Object source -eq 'this module' | ForEach-Object { Require ($_.path) "find $($_.name) gave no path"; $_.path })
$paths += @(@($i.Json.screens) + @($i.Json.blocks) | ForEach-Object { "$($_.flow)/$($_.name)" })
foreach ($d in Run @($paths | ForEach-Object { , @('describe', $m, $_) })) {
  Require ($d.exitCode -eq 0 -and $d.output.element -like 'PathsTest.*') "path $($d.args[2]) did not resolve: $($d.output | ConvertTo-Json -Depth 8 -Compress)"
}

# find lists its matches in one order on every run: this module's, then referenced, then other files' (source), each
# by module, name, kind, then path and file (the model's own lists change order between loads).
$first = $null
foreach ($run in 1..3) {
  $f = Oml @('find', '*', $m, '--in', $prod)
  Require ($f.Code -eq 0) "find '*' failed: $($f.Text)"
  if ($null -eq $first) { $first = $f.Text } else { Require ($f.Text -ceq $first) "find matches changed order between runs ($run)" }
}
$rows = @(($first | ConvertFrom-Json).matches)
$rank = @{ 'this module' = 0; 'referenced' = 1; 'producer file' = 2 }
$sep = [string][char]1
$keys = [string[]]@($rows | ForEach-Object { "$($rank[$_.source])$sep$($_.module.ToUpperInvariant())$sep$($_.name.ToUpperInvariant())$sep$($_.kind)$sep$($_.path)$sep$($_.file)" })
$sortedKeys = [string[]]$keys.Clone(); [Array]::Sort($sortedKeys, [StringComparer]::Ordinal)
Require ($rows.Count -gt 10 -and @($rows.source | Select-Object -Unique).Count -eq 3 -and ($keys -join '|') -ceq ($sortedKeys -join '|')) "find matches are not in the documented order: $(@($rows | ForEach-Object { "$($_.source):$($_.qualified)" }) -join ', ')"
# Two matches equal on module, name, kind and path: one module saved as two files in a folder (a copy kept beside the
# original). They are ordered by file, ordinal (B.oml before a.oml; the folder scan reads files ignoring case, so a.oml
# came first before the file tie-breaker), the same on every run. A screen of one name in two UI flows cannot be built:
# the model keeps screen names unique in the module.
& $Oml new (Join-Path $Tmp 'PathsTie-blank.oml') --name PathsTie --kind CrossDevice | Out-Null
$tieDir = Join-Path $Tmp 'paths-tie'; New-Item -ItemType Directory -Force $tieDir | Out-Null
$r = Apply (Join-Path $Tmp 'PathsTie-blank.oml') '{ "screens": [{ "name": "Twin" }] }' (Join-Path $tieDir 'a.oml')
Require ($r.saved -and !$r.newErrors) "the tie module did not save: $($r | ConvertTo-Json -Depth 4 -Compress)"
Copy-Item -LiteralPath (Join-Path $tieDir 'a.oml') -Destination (Join-Path $tieDir 'B.oml')
$first = $null
foreach ($run in 1..3) {
  $f = Oml @('find', 'Twin', '--in', $tieDir)
  Require ($f.Code -eq 0) "find Twin --in failed: $($f.Text)"
  if ($null -eq $first) { $first = $f.Text } else { Require ($f.Text -ceq $first) "find matches that tie changed order between runs ($run)" }
}
$twins = @(($first | ConvertFrom-Json).matches)
$twinFiles = [string[]]@($twins | ForEach-Object { [IO.Path]::GetFileName($_.file) })
Require ($twins.Count -eq 2 -and @($twins.path | Select-Object -Unique).Count -eq 1 -and ($twinFiles -join ',') -ceq 'B.oml,a.oml') "find matches that tie on module, name, kind and path are not ordered by file (ordinal): $($twinFiles -join ', ')"
Write-Host 'ok   find: matches that tie on module, name, kind and path are ordered by file (ordinal), the same on every run'
# An exact name finds elements at any depth: a block's data action and a screen's client action (find used to say "No match"
# for them while find --text found them), with the whole path, which describe accepts.
& $Oml new (Join-Path $Tmp 'PathsNest-blank.oml') --name PathsNest --kind CrossDevice | Out-Null
$nested = Join-Path $Tmp 'PathsNest.oml'
$r = Apply (Join-Path $Tmp 'PathsNest-blank.oml') '{ "blocks": [{ "name": "Benchmark", "flow": "Common", "dataActions": [{ "name": "GetBenchmarkData", "outputs": [{ "name": "Rows", "type": "Text" }], "flow": [{ "kind": "assign", "name": "Fill", "assign": { "Rows": "\"x\"" } }] }] }], "screens": [{ "name": "Home", "flow": "Main", "actions": [{ "name": "OnClickSavePopup", "flow": [] }] }] }' $nested
Require $r.saved "the nested module did not save: $($r | ConvertTo-Json -Depth 4 -Compress)"
foreach ($case in @(@('GetBenchmarkData', 'Common/Benchmark/GetBenchmarkData', 'DataAction'), @('OnClickSavePopup', 'Main/Home/OnClickSavePopup', 'ScreenAction'))) {
  $f = Oml @('find', $case[0], $nested)
  Require ($f.Code -eq 0 -and @($f.Json.matches).Count -eq 1 -and $f.Json.matches[0].path -ceq $case[1] -and $f.Json.matches[0].kind -ceq $case[2] -and -not $f.Json.unreadable) "exact find of nested $($case[0]): $($f.Text)"
  $d = Oml @('describe', $nested, $f.Json.matches[0].path)
  Require ($d.Code -eq 0) "the path find gave for $($case[0]) does not resolve: $($d.Text)"
}
Write-Host 'ok   find: an exact name resolves elements nested in screens and blocks, with the whole path'
# A wildcard with a literal part matches nested elements too, with the whole path; a bare '*' stays the top-level list.
foreach ($case in @(@('Get*', 'Common/Benchmark/GetBenchmarkData', 'DataAction'), @('*Popup', 'Main/Home/OnClickSavePopup', 'ScreenAction'), @('*SavePop*', 'Main/Home/OnClickSavePopup', 'ScreenAction'))) {
  $f = Oml @('find', $case[0], $nested)
  $hit = @($f.Json.matches | Where-Object { $_.path -ceq $case[1] })
  Require ($f.Code -eq 0 -and $hit.Count -eq 1 -and $hit[0].kind -ceq $case[2] -and $hit[0].qualified -ceq "PathsNest.$($hit[0].name)" -and -not $f.Json.unreadable) "wildcard find '$($case[0])' misses the nested element with its path: $($f.Text)"
  $d = Oml @('describe', $nested, $hit[0].path)
  Require ($d.Code -eq 0) "the path wildcard find gave for $($case[0]) does not resolve: $($d.Text)"
}
$all = Oml @('find', '*', $nested)
Require ($all.Code -eq 0 -and @($all.Json.matches).Count -gt 0 -and -not (@($all.Json.matches | Where-Object { $_.name -in 'GetBenchmarkData', 'OnClickSavePopup', 'Fill' }))) "find '*' must stay the top-level list: $($all.Text)"
Write-Host 'ok   find: Get* and *Popup match nested elements with their paths; * alone is still the top-level list'
# A miss says so in words (2.4.0: compact output drops the empty matches, and a Haiku agent read the bare {"name"} as a hit):
# a free name, a pattern with no match and a name others hold (close names) each get a hint that starts "No match:".
$f = Oml @('find', 'ZzqFreeName', $m)
Require ($f.Code -eq 0 -and -not $f.Json.matches -and $f.Json.hint -ceq 'No match: no element is named ZzqFreeName in what was searched, so the name is free there.') "find of a free name: $($f.Text)"
$f = Oml @('find', 'Zzq*', $m)
Require ($f.Code -eq 0 -and -not $f.Json.matches -and $f.Json.hint -ceq 'No match: no element matches Zzq* in what was searched.') "find of a pattern with no match: $($f.Text)"
$f = Oml @('find', 'Twi', '--in', $tieDir)
Require ($f.Code -eq 0 -and -not $f.Json.matches -and $f.Json.close -and $f.Json.hint -like 'No match: no element is named Twi; * name(s) hold it, first PathsTie.Twin (*') "find of a name others hold: $($f.Text)"
# Close names but a file that could not be read (Find.cs: problems or unreadable): the hint never says "No match:" (the
# name may be in that file), still names the close names, and the file is in problems.
$tieBroken = Join-Path $Tmp 'paths-tie-broken'; New-Item -ItemType Directory -Force $tieBroken | Out-Null
Copy-Item -LiteralPath (Join-Path $tieDir 'a.oml') -Destination $tieBroken
Set-Content -LiteralPath (Join-Path $tieBroken 'Broken.oml') -Value 'not a module'
$f = Oml @('find', 'Twi', '--in', $tieBroken)
Require ($f.Code -eq 0 -and -not $f.Json.matches -and $f.Json.close -and @($f.Json.problems).Count -ge 1 -and $f.Json.hint -like 'No match in what could be read: no element is named Twi; * name(s) hold it, first PathsTie.Twin (*); Twi may be in what could not (problems, unreadable).') "find of a name others hold with an unreadable file: $($f.Text)"
Write-Host 'ok   find: a free name, a pattern with no match and a name others hold each get a hint that starts No match:'
Write-Host 'ok   find: close names with an unreadable file say No match in what could be read, never No match:'

# Index paths name the same element on every load: switch conditions in evaluation order, arguments in parameter order.
$s = Oml @('tree', $m, 'Classify/S')
$conditions = @($s.Json.children | Where-Object kind -match 'Condition')
Require ($conditions.Count -eq 4) "the switch has $($conditions.Count) conditions in tree"
$ci = Oml @('tree', $m, 'Badges/Inst')
$arguments = @($ci.Json.children | Where-Object kind -eq 'Argument')
Require ($arguments.Count -eq 3) "the block instance has $($arguments.Count) arguments in tree"
$first = $null
foreach ($load in 1..4) {
  $text = (Oml @('tree', $m, 'Classify')).Text + (Oml @('tree', $m, 'Badges')).Text
  if ($null -eq $first) { $first = $text } else { Require ($text -eq $first) "tree changed between loads ($load)" }
  $steps = @(0..3 | ForEach-Object { , @('tree', $m, $conditions[$_].path) }) + @(0..2 | ForEach-Object { , @('tree', $m, $arguments[$_].path) })
  $got = @(Run $steps | ForEach-Object { ($_.output | ConvertTo-Json -Depth 20 -Compress) })
  foreach ($k in 0..3) { Require ($got[$k] -match [regex]::Escape(@('N = 1', 'N = 2', 'N = 3', 'N > 0')[$k])) "$($conditions[$k].path) is not condition $k on load $load" }
  # Parameter order (Zed, Alpha, Mid), not name order and not the order the spec passed them.
  foreach ($k in 0..2) { Require ($got[4 + $k] -match ('\\"' + @('z', 'a', 'm')[$k] + '\\"')) "$($arguments[$k].path) is not argument $k on load $load" }
}
# Children the model keeps in unordered collections (entity actions, an aggregate's sources and join, static record
# values) come in one order on every load: by kind, then attribute position, then name.
$first = $null
foreach ($load in 1..3) {
  $text = (Oml @('tree', $m, 'Entity:Sector')).Text + (Oml @('tree', $m, 'Report/Rows')).Text + (Oml @('tree', $m, 'Tier')).Text
  if ($null -eq $first) { $first = $text } else { Require ($text -ceq $first) "tree of entity actions, aggregate sources or static record values changed between loads ($load)" }
}
$entityKinds = [string[]]@((Oml @('tree', $m, 'Entity:Sector')).Json.children | ForEach-Object kind | Where-Object { $_ -like '*Entity' })
$sortedKinds = [string[]]$entityKinds.Clone(); [Array]::Sort($sortedKinds, [StringComparer]::Ordinal)
Require ($entityKinds.Count -ge 5 -and ($entityKinds -join '|') -ceq ($sortedKinds -join '|')) "entity actions are not sorted by kind: $($entityKinds -join ', ')"
$rows = (Oml @('tree', $m, 'Report/Rows')).Json.children | Where-Object kind -in 'AddSource', 'CombineSources'
# A source has no name in tree: its ref is the entity it reads (the source's own name, which it sorts by).
$order = @($rows | ForEach-Object { "$($_.kind):$(if ($_.kind -eq 'AddSource') { $_.ref } else { $_.name })" }) -join '|'
Require ($order -match '^AddSource:Ledger\|AddSource:Sector\|CombineSources') "aggregate sources are not sorted by kind and name: $order"
# inspect lists every section by name, the same on every load (the model's own lists change order between loads).
$first = & $Oml inspect $m; $second = & $Oml inspect $m
Require (($first -join "`n") -eq ($second -join "`n")) 'inspect of the same module differs between two loads'
$i = ($first -join "`n") | ConvertFrom-Json
foreach ($section in 'entities', 'serverActions', 'screens', 'blocks', 'references') {
  $names = [string[]]@($i.$section | ForEach-Object { if ($section -eq 'references') { $_.module } else { $_.name } })
  $sorted = [string[]]$names.Clone(); [Array]::Sort($sorted, [StringComparer]::OrdinalIgnoreCase)
  Require (($section -notin 'screens', 'blocks' -or $names.Count -gt 2) -and ($names -join '|') -ceq ($sorted -join '|')) "inspect $section is not sorted by name: $($names -join ', ')"
}
# Directly under an action, its own input or output parameter wins over a flow node of the same name; the typed form reaches the node.
$same = Join-Path $Tmp 'paths-same.oml'
$r = Apply (Join-Path $Tmp 'PathsTest-blank.oml') '{ "serverActions": [{ "name": "Pick", "inputs": [{ "name": "Seed", "type": "Integer" }], "outputs": [{ "name": "Response", "type": "Text" }], "flow": [{ "kind": "assign", "name": "Response", "assign": { "Response": "\"x\"" }, "next": "Seed" }, { "kind": "assign", "name": "Seed", "assign": { "Response": "\"y\"" } }] }] }' $same
Require $r.saved "same-name fixture: $($r | ConvertTo-Json -Depth 6 -Compress)"
foreach ($name in 'Response', 'Seed') {
  Require ((Oml @('describe', $same, "Pick/$name")).Json.kind -match 'Parameter') "Pick/$name did not mean the parameter"
  Require ((Oml @('tree', $same, "ServerAction:Pick/$name")).Json.kind -match 'Parameter') "ServerAction:Pick/$name did not mean the parameter"
  Require ((Oml @('tree', $same, "Pick/Assign:$name")).Json.kind -eq 'Assign') "Pick/Assign:$name did not reach the node"
}
# Before another part the rest of the path chooses, as it did: the assignment below is the node's, not the parameter's.
foreach ($name in 'Response', 'Seed') { Require ((Oml @('tree', $same, "Pick/$name/Assignment[0]")).Json.kind -eq 'Assignment') "Pick/$name/Assignment[0] did not reach the node's assignment" }
$e = Apply $same '{ "edits": [{ "op": "rename", "element": "Pick/Assign:Response", "to": "SetResponse" }] }' (Join-Path $Tmp 'paths-same-out.oml')
Require $e.saved "rename through the typed form: $($e | ConvertTo-Json -Depth 6 -Compress)"
# A Traditional Web preparation has no name: "Preparation", as describe prints it and oml studio layout names its flow
# (only WebPreparation[0] worked, and the error's list left it out). WebPreparation[0] still works.
& $Oml new (Join-Path $Tmp 'PathsWeb-blank.oml') --name PathsWeb --kind WebResponsive | Out-Null
$web = Join-Path $Tmp 'PathsWeb.oml'
$r = Apply (Join-Path $Tmp 'PathsWeb-blank.oml') (Get-Content -Raw (Join-Path $PSScriptRoot 'web.json')) $web
Require $r.saved "web fixture: $($r | ConvertTo-Json -Depth 6 -Compress)"
foreach ($path in 'MainFlow/WebItems/Preparation', 'WebItems/Preparation', 'MainFlow/WebItems/WebPreparation[0]', 'Common/WebCard/Preparation') {
  $f = Oml @('flow', $web, $path)
  Require ($f.Code -eq 0 -and $f.Text -match 'FetchItems|Initialize') "oml flow $path failed: $($f.Text)"
}
Require ((Oml @('describe', $web, 'MainFlow/WebItems/Preparation/FetchItems')).Code -eq 0) 'describe through Preparation failed'
$miss = Oml @('flow', $web, 'MainFlow/WebItems/Prep')
Require ($miss.Code -ne 0 -and $miss.Text -match 'under it: [^"]*Preparation') "the error does not list the preparation: $($miss.Text)"
$tree = (Oml @('flow', $web, 'MainFlow/WebItems')).Text
Require ($tree -match 'MainFlow/WebItems/Preparation' -and $tree -notmatch 'WebPreparation\[0\]') "oml flow of the screen does not name the preparation Preparation: $tree"
# A sibling really named Preparation keeps that path: it is not ambiguous with the unnamed preparation (printed
# WebPreparation[0] then), and edits reach it alone.
$clash = Join-Path $Tmp 'PathsWeb-clash.oml'
$r = Apply $web '{ "edits": [{ "op": "rename", "element": "MainFlow/WebItems/ItemName", "to": "Preparation" }] }' $clash
Require $r.saved "rename a local to Preparation: $($r | ConvertTo-Json -Depth 6 -Compress)"
$own = Oml @('tree', $clash, 'MainFlow/WebItems/Preparation')
Require ($own.Code -eq 0 -and $own.Json.kind -notmatch 'Preparation') "MainFlow/WebItems/Preparation should reach the local named so: $($own.Text)"
$f = Oml @('flow', $clash, 'MainFlow/WebItems/WebPreparation[0]')
Require ($f.Code -eq 0 -and $f.Text -match 'FetchItems') "WebPreparation[0] beside a local named Preparation: $($f.Text)"
$tree = (Oml @('flow', $clash, 'MainFlow/WebItems')).Text
Require ($tree -match 'WebPreparation\[0\]') "beside a local named Preparation, the preparation should be printed WebPreparation[0]: $tree"
$r = Apply $clash '{ "edits": [{ "op": "rename", "element": "MainFlow/WebItems/Preparation", "to": "ItemName" }] }' (Join-Path $Tmp 'PathsWeb-clash2.oml')
Require $r.saved "an edit through MainFlow/WebItems/Preparation beside the preparation: $($r | ConvertTo-Json -Depth 6 -Compress)"
# A logic folder named like an action: a read takes the action, Folder:Name the folder, a change still needs an exact path.
$fb = Join-Path $Tmp 'PathsFold-blank.oml'; $fm = Join-Path $Tmp 'PathsFold.oml'
& $Oml new $fb --name PathsFold --kind CrossDevice | Out-Null
$r = Apply $fb '{ "serverActions": [{ "name": "CalculateExposure" }, { "name": "Other" }], "folders": [{ "name": "CalculateExposure", "area": "ServerActions", "elements": ["Other"] }] }' $fm
Require $r.saved "folder fixture: $($r | ConvertTo-Json -Depth 6 -Compress)"
$d = Oml @('describe', $fm, 'CalculateExposure')
Require ($d.Code -eq 0 -and $d.Json.kind -eq 'ServerAction') "describe of an action named like a folder should read the action: $($d.Text)"
$d = Oml @('describe', $fm, 'Folder:CalculateExposure')
Require ($d.Code -eq 0 -and $d.Json.kind -eq 'Folder') "Folder:Name should read the folder: $($d.Text)"
$r = Apply $fm '{ "edits": [{ "op": "rename", "element": "CalculateExposure", "to": "Renamed" }] }' (Join-Path $Tmp 'PathsFold-2.oml')
Require (!$r.saved -and ($r.problems -join ' ') -match "ambiguous path 'CalculateExposure'.*Folder:CalculateExposure.*ServerAction:CalculateExposure") "a change through the shared name must stay ambiguous: $($r | ConvertTo-Json -Depth 5 -Compress)"
$r = Apply $fm '{ "edits": [{ "op": "rename", "element": "ServerAction:CalculateExposure", "to": "Renamed" }] }' (Join-Path $Tmp 'PathsFold-3.oml')
Require $r.saved "a change through the exact path: $($r | ConvertTo-Json -Depth 6 -Compress)"
Write-Host 'ok   element paths: top-level wins, no fall-through, no edits of references, ambiguous candidates work everywhere, stable index paths, a preparation is Preparation'
} finally { Remove-TestWorkFolder $Tmp }
