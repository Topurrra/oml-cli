# oml spec: key lookup, shape check and JSON Schema. None of it needs Service Studio. Throws on the first failure.
param([string]$Oml, [string]$Tmp, [ValidateSet('all', 'functional', 'timing')][string]$Parts = 'all')   # functional: no timing assertion; timing: they are enforced (the unit runs whole)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'spec'
try {
$repo = Split-Path $PSScriptRoot -Parent
$work = Join-Path $Tmp 'spec-check'; New-Item -ItemType Directory -Force $work | Out-Null

function Fail($m) { throw "spec: $m" }
function Run([string[]]$a) {
  # A deliberate failure (unknown key) writes to stderr. On Windows PowerShell 5.1 a native stderr line is an error
  # record, so under Stop the script would abort; lower the preference to Continue for the call, merge stderr into
  # Text (as before), then restore.
  $prev = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try { $out = & $Oml @a 2>&1 } finally { $ErrorActionPreference = $prev }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = ($out | ForEach-Object { "$_" }) -join "`n"; Lines = @($out).Count }
}
function SpecFile($name, $json) { $p = Join-Path $work $name; Set-Content -Path $p -Value $json -Encoding utf8; $p }

# 1. one key prints one section
$r = Run 'spec', 'entities'
if ($r.Exit -ne 0) { Fail "entities exit $($r.Exit)" }
if ($r.Text -notmatch '(?m)^### Data model$') { Fail 'entities: Data model heading missing' }
if ($r.Text -match '(?m)^### REST$') { Fail 'entities: unrelated REST section printed' }
if ($r.Lines -ge 80) { Fail "entities prints $($r.Lines) lines" }
if (($r.Text -split "`n")[-1] -ne 'Full reference: skill/reference/spec.md#data-model') { Fail 'entities: last line is not the Full reference line' }

# 2. the keys the task names, and every flow node kind, resolve to a short section
foreach ($key in 'aggregate', 'screens', 'edits', 'sql', 'restClients', 'tidyFlows', 'keepComments', 'serverActions', 'assign', 'if', 'forEach', 'execute', 'javaScript', 'ENTITIES', 'rest', 'removeUnusedDependencies', 'triggerEvent', 'onParametersChanged', 'emails', 'sendEmail') {
  $r = Run 'spec', $key
  if ($r.Exit -ne 0) { Fail "'$key' exit $($r.Exit): $($r.Text)" }
  if ($r.Lines -lt 8 -or $r.Lines -gt 90) { Fail "'$key' prints $($r.Lines) lines" }
  if (($r.Text -split "`n")[-1] -notmatch '^Full reference: skill/reference/spec\.md#[a-z0-9-]+$') { Fail "'$key': no Full reference line" }
}
# targetWidget opens the widget section, whose key table names it.
$r = Run 'spec', 'targetWidget'
if ($r.Exit -ne 0 -or $r.Text -notmatch '(?m)^### Reactive UI and Mobile UI$' -or $r.Text -notmatch '\| Label \| targetWidget \|') { Fail "targetWidget: $($r.Exit) $($r.Text)" }
$tidy = Run 'spec', 'tidyFlows'
# Keys that sit inside a larger section open that section (SpecDocs.cs Aliases).
$lookups = [ordered]@{ dataActions = 'Reactive UI and Mobile UI'; aggregates = 'Queries'; locals = 'Variables'; inputs = 'Variables'; outputs = 'Variables'
  dynamic = 'Queries'; unique = 'Data model'; index = 'Data model' }
foreach ($k in $lookups.Keys) {
  $l = Run 'spec', $k
  if ($l.Exit -ne 0 -or $l.Text -notmatch "(?m)^#{3,4} $([regex]::Escape($lookups[$k]))`$") { Fail "oml spec $k does not open $($lookups[$k]): $(($l.Text -split "`n")[0])" }
}
if ($tidy.Text -notmatch 'Use the root key `tidyFlows`' -or $tidy.Text -match '(?m)^### Reactive') { Fail 'tidyFlows: wrong section' }

# 3. unknown key: exit 2 and the closest names
$r = Run 'spec', 'entitis'
if ($r.Exit -ne 2 -or $r.Text -notmatch 'entities') { Fail "unknown key: exit $($r.Exit), text: $($r.Text)" }

# 4. the key list
$r = Run 'spec'
if ($r.Exit -ne 0 -or $r.Lines -lt 15 -or $r.Lines -gt 40) { Fail "oml spec list: exit $($r.Exit), $($r.Lines) lines" }
foreach ($key in 'entities', 'tidyFlows', 'keepComments', 'restClients', 'edits') { if ($r.Text -notmatch "\b$key\b") { Fail "oml spec list lacks $key" } }

# 5. every key in the spec.md key index and every alias still leads to a heading in spec.md
$r = Run 'spec', '--verify'
if ($r.Exit -ne 0) { Fail "key index out of date: $($r.Text)" }

# 6. no false alarms: every recipe and every fixture spec passes
$good = @(Get-ChildItem (Join-Path $repo 'skill/recipes') -Filter *.jsonc) +
  @(Get-ChildItem (Join-Path $repo 'tests') -Filter *.json | Where-Object { $_.Name -notin 'architecture-sample.json', 'architecture-baseline.json', 'search-bench.json', 'memory-bench.json', 'export-sample.json', 'affected-map.json' -and $_.Name -notlike '*-golden.json' })
foreach ($f in $good) {
  $r = Run 'spec', 'check', $f.FullName
  if ($r.Exit -ne 0 -or ($r.Text | ConvertFrom-Json).ok -ne $true) { Fail "false alarm on $($f.Name): $($r.Text)" }
}
Write-Host "ok   spec check: $($good.Count) recipes and fixtures pass"

# 7. one wrong spec, four faults
$badPath = SpecFile 'bad.json' @'
{
  // comments are allowed
  "entities": [
    { "name": "Customer", "attributes": [ { "name": "A" }, { "name": "B" }, { "name": "Name", "lenght": 100 } ] },
    { "attributes": [ { "name": "X" } ] }
  ],
  "serverActions": [ { "name": "Work", "flow": [
    { "kind": "assign", "name": "Set", "assign": { "A": "1" }, "next": "Nowhere" } ] } ],
  "keepComments": "yes"
}
'@
$r = Run 'spec', 'check', $badPath
$report = $r.Text | ConvertFrom-Json
if ($r.Exit -ne 1 -or $report.ok -ne $false) { Fail "bad spec: exit $($r.Exit)" }
$expected = [ordered]@{
  'entities[0].attributes[2].lenght'  = "did you mean 'length'"
  'entities[1]'                       = "missing required key 'name'"
  'serverActions[0].flow[0].next'     = "no node named 'Nowhere'"
  'keepComments'                      = 'expected true or false'
}
if ($report.problems.Count -ne $expected.Count) { Fail "bad spec: $($report.problems.Count) problems: $($r.Text)" }
foreach ($path in $expected.Keys) {
  $p = $report.problems | Where-Object path -eq $path
  if (-not $p -or $p.message -notlike "*$($expected[$path])*") { Fail "bad spec: no problem at $path with '$($expected[$path])': $($r.Text)" }
}

# trailing commas are refused, as apply refuses them; bad node kind and edit op are named
$r = Run 'spec', 'check', (SpecFile 'comma.json' '{ "exceptions": ["A",], }')
if ($r.Exit -ne 1 -or $r.Text -notmatch 'Invalid spec JSON') { Fail "trailing comma accepted: $($r.Text)" }
$r = Run 'spec', 'check', (SpecFile 'kinds.json' '{ "clientActions": [ { "name": "A", "flow": [ { "kind": "asign" }, { "kind": "if", "condition": "True", "true": "End" } ] } ], "edits": [ { "op": "renam", "element": "A" } ] }')
$paths = ($r.Text | ConvertFrom-Json).problems.path
if ($r.Exit -ne 1 -or $paths -notcontains 'clientActions[0].flow[0].kind' -or $paths -notcontains 'clientActions[0].flow[1]' -or $paths -notcontains 'edits[0].op') {
  Fail "kind/op faults not found: $($r.Text)"
}
if ((Run "spec", "check", "no-such-file.json").Exit -ne 2) { Fail 'missing file should exit 2' }
# an input, output or local has no length in OutSystems: refused with the reason and the fix; an entity attribute keeps its length
$r = Run 'spec', 'check', (SpecFile 'varlength.json' '{ "entities": [ { "name": "E", "attributes": [ { "name": "Name", "length": 50 } ] } ], "serverActions": [ { "name": "A", "inputs": [ { "name": "T", "type": "Text", "length": 50 } ], "outputs": [ { "name": "R", "length": 20 } ], "locals": [ { "name": "L", "maxLength": 5 } ] } ] }')
$report = $r.Text | ConvertFrom-Json
$paths = @($report.problems.path)
if ($r.Exit -ne 1 -or $paths.Count -ne 3 -or $paths -notcontains 'serverActions[0].inputs[0].length' -or $paths -notcontains 'serverActions[0].outputs[0].length' -or $paths -notcontains 'serverActions[0].locals[0].maxLength') { Fail "length on a parameter: $($r.Text)" }
foreach ($p in $report.problems) { if ($p.message -notmatch 'has no length in OutSystems' -or $p.message -notmatch 'entity or structure attribute') { Fail "length message does not say why and what to do: $($p.message)" } }
# block events and emails: a misspelled node kind, a trigger without its event, an email without a subject
$r = Run 'spec', 'check', (SpecFile 'events.json' '{ "blocks": [ { "name": "B", "events": [ { "name": "OnPick", "mandatory": "yes" } ], "actions": [ { "name": "A", "flow": [ { "kind": "triggerEvnt", "event": "OnPick" }, { "kind": "triggerEvent" } ] } ] } ], "emails": [ { "name": "E" } ] }')
$expected = [ordered]@{
  'blocks[0].events[0].mandatory'   = 'expected true or false'
  'blocks[0].actions[0].flow[0].kind' = "did you mean 'triggerEvent'"
  'blocks[0].actions[0].flow[1]'    = "missing required key 'event'"
  'emails[0]'                       = "missing required key 'subject'"
}
$report = $r.Text | ConvertFrom-Json
if ($r.Exit -ne 1 -or $report.problems.Count -ne $expected.Count) { Fail "events spec: $($r.Text)" }
foreach ($path in $expected.Keys) {
  $p = $report.problems | Where-Object path -eq $path
  if (-not $p -or $p.message -notlike "*$($expected[$path])*") { Fail "events spec: no problem at $path with '$($expected[$path])': $($r.Text)" }
}

# a sort in a grouped aggregate: a group's attribute names its group sort, a column that is neither group nor aggregate is refused with the columns
$r = Run 'spec', 'check', (SpecFile 'groupsort.json' '{ "serverActions": [ { "name": "A", "flow": [ { "kind": "aggregate", "name": "Load", "sources": ["Order", "Customer"], "groupBy": [ { "attribute": "Order.Id", "as": "OrderId" }, "Customer.Name" ], "aggregates": [ { "name": "Lines", "function": "Count", "attribute": "Order.Id" } ], "sorts": [ { "attribute": "Order.Id" }, { "attribute": "Order.Total" }, { "attribute": "Lines" }, { "attribute": "Order.Id DESC", "dynamic": true } ] } ] } ] }')
$report = $r.Text | ConvertFrom-Json
$messages = @($report.problems.message)
if ($r.Exit -ne 1 -or $messages.Count -ne 3) { Fail "grouped sort problems: $($r.Text)" }
if (@($messages | Where-Object { $_ -match "^sorts\[0\]: 'Order\.Id' names the column OrderId .*groupSorts" }).Count -ne 1) { Fail "grouped sort not named: $($r.Text)" }
if (@($messages | Where-Object { $_ -match "^sorts\[1\]: 'Order\.Total' is not a column of this grouped aggregate.*\(OrderId, Name, Lines\)" }).Count -ne 1) { Fail "grouped sort column list: $($r.Text)" }
if (@($messages | Where-Object { $_ -match "^sorts\[2\]: 'Lines' names the column Lines" }).Count -ne 1) { Fail "sort on an aggregate column: $($r.Text)" }

# 8. every edit op that src/Core/Authoring/Edits.cs switches on is known to the checker
$edits = Get-Content -Raw (Join-Path $repo 'src/Core/Authoring/Edits.cs')
$block = [regex]::Match($edits, '(?s)switch \(Required\((?:\w+, )?"op"\)\)(.*?)default:').Groups[1].Value
$ops = [regex]::Matches($block, 'case "(\w+)":') | ForEach-Object { $_.Groups[1].Value }
if ($ops.Count -lt 9) { Fail "found only $($ops.Count) edit ops in Edits.cs" }
foreach ($op in $ops) {
  $r = Run 'spec', 'check', (SpecFile "op-$op.json" (@{ edits = @(@{ op = $op }) } | ConvertTo-Json -Compress))
  if ($r.Text -match 'unknown edit op') { Fail "edit op '$op' (src/Core/Authoring/Edits.cs) is unknown to oml spec check" }
}

# 9. the JSON Schema
$schemaPath = Join-Path $work 'spec.schema.json'
Remove-Item $schemaPath -ErrorAction SilentlyContinue
$r = Run 'spec', 'schema', '--out', $schemaPath
if ($r.Exit -ne 0 -or -not (Test-Path $schemaPath)) { Fail "schema --out: $($r.Text)" }
$schema = Get-Content -Raw $schemaPath | ConvertFrom-Json -AsHashtable
if ($schema['$schema'] -ne 'https://json-schema.org/draft/2020-12/schema' -or -not $schema['$defs'] -or -not $schema['properties']['entities']) { Fail 'schema: missing $schema, $defs or entities' }
if ((Run 'spec', 'schema', '--out', $schemaPath).Exit -ne 2) { Fail 'schema --out over an existing file should exit 2' }
if ((Run 'spec', 'schema', '--out', $schemaPath, '--force').Exit -ne 0) { Fail 'schema --force failed' }
$stdout = (Run 'spec', 'schema').Text | ConvertFrom-Json -AsHashtable
if ($stdout['$defs'].Count -ne $schema['$defs'].Count) { Fail 'schema on stdout differs from the file' }

# A small structural validator: type, required, properties, additionalProperties false, items, $ref, oneOf, const.
function Resolve-Ref($ref) { $node = $schema; foreach ($part in $ref.Substring(2) -split '/') { $node = $node[$part] }; $node }
function Test-Schema($value, $s, $path, $problems) {
  if ($s.ContainsKey('$ref')) { $s = Resolve-Ref $s['$ref'] }
  if ($s.ContainsKey('const')) { if ($value -ne $s['const']) { $problems.Add("$path const") }; return }
  if ($s.ContainsKey('oneOf')) {
    $ok = $false
    foreach ($branch in $s['oneOf']) { $sub = [Collections.Generic.List[string]]::new(); Test-Schema $value $branch $path $sub; if ($sub.Count -eq 0) { $ok = $true } }
    if (-not $ok) { $problems.Add("$path oneOf") }
  }
  switch ($s['type']) {
    'string' { if ($value -isnot [string]) { $problems.Add("$path string") } }
    'boolean' { if ($value -isnot [bool]) { $problems.Add("$path boolean") } }
    'integer' { if ($value -isnot [int] -and $value -isnot [long]) { $problems.Add("$path integer") } }
    'array' {
      if ($value -isnot [array]) { $problems.Add("$path array"); return }
      $i = 0; foreach ($item in $value) { if ($s.ContainsKey('items')) { Test-Schema $item $s['items'] "$path[$i]" $problems }; $i++ }
    }
    'object' {
      if ($value -isnot [System.Collections.IDictionary]) { $problems.Add("$path object"); return }
      foreach ($req in $s['required']) { if (-not $value.ContainsKey($req)) { $problems.Add("$path missing $req") } }
      foreach ($key in $value.Keys) {
        $child = if ($path) { "$path.$key" } else { $key }
        if ($s.ContainsKey('properties') -and $s['properties'].ContainsKey($key)) { Test-Schema $value[$key] $s['properties'][$key] $child $problems }
        elseif ($s['additionalProperties'] -is [System.Collections.IDictionary]) { Test-Schema $value[$key] $s['additionalProperties'] $child $problems }
        elseif ($s['additionalProperties'] -eq $false) { $problems.Add("$child unknown") }
      }
    }
  }
}
function Read-Spec($path) {
  # PowerShell 7 reads JSON comments but a trailing comma is an error, as in apply.
  Get-Content -Raw $path | ConvertFrom-Json -AsHashtable
}
foreach ($f in $good) {
  $problems = [Collections.Generic.List[string]]::new()
  Test-Schema (Read-Spec $f.FullName) $schema '' $problems
  if ($problems.Count) { Fail "schema rejects $($f.Name): $($problems -join '; ')" }
}
$problems = [Collections.Generic.List[string]]::new()
Test-Schema (Read-Spec $badPath) $schema '' $problems
foreach ($want in 'entities[0].attributes[2].lenght unknown', 'entities[1] missing name', 'keepComments boolean') {
  if ($problems -notcontains $want) { Fail "schema does not report '$want' for the bad spec: $($problems -join '; ')" }
}
Write-Host 'ok   spec schema: accepts the same good specs and flags the same typed faults as spec check'

# 10. speed: the largest recipe checks in under a second, process start included
$largest = $good | Sort-Object Length -Descending | Select-Object -First 1
if ($Parts -ne 'functional') {
  $best = 1e9
  1..5 | ForEach-Object {
    $t = Measure-Command { & $Oml spec check $largest.FullName | Out-Null }
    $best = [Math]::Min($best, $t.TotalMilliseconds)
  }
  if ($best -ge 1000) { Fail "spec check on $($largest.Name) took $([int]$best) ms" }
  Write-Host "ok   spec check on $($largest.Name) ($($largest.Length) bytes): $([int]$best) ms"
}
# Note keys ("_" or "$" prefix) are allowed by apply, so spec check must allow them too.
$notes = Join-Path $Tmp 'spec-notes.json'
'{ "_note": "x", "$schema": "s.json", "entities": [ { "name": "A", "_why": "y", "attributes": [ { "name": "B" } ] } ] }' | Set-Content $notes
$r = & $Oml spec check $notes | ConvertFrom-Json
if (-not $r.ok) { Fail "spec check refused note keys: $($r.problems | ConvertTo-Json -Compress)" }
# Values the shape accepts but apply refuses: a node named Start, an "id" attribute, an index on a reference alone.
$lint = Join-Path $Tmp 'spec-lint.json'
@'
{ "entities": [{ "name": "OrderLine", "attributes": [{ "name": "OrderId", "type": "Order Identifier" }], "indexes": [{ "attributes": ["OrderId"] }] }],
  "serverActions": [{ "name": "Go", "flow": [{ "kind": "assign", "name": "Start", "assign": {} }] }],
  "screens": [{ "name": "S", "widgets": [{ "type": "Container", "attributes": { "id": "\"x\"" } }] }],
  "edits": [{ "op": "replaceNode", "element": "Go/Step", "node": { "kind": "assign", "name": "Step", "assign": {} } },
            { "op": "insertNodes", "action": "Go", "after": "Start", "ifMissing": true, "flow": [{ "kind": "assign", "name": "Once", "assign": {} }] }] }
'@ | Set-Content $lint
$r = & $Oml spec check $lint | ConvertFrom-Json
$paths = @($r.problems | ForEach-Object path)
foreach ($want in 'serverActions[0].flow[0].name', 'screens[0].widgets[0].attributes.id', 'entities[0].indexes[0]') {
  if ($paths -notcontains $want) { Fail "spec check does not flag $want ($($r.problems | ConvertTo-Json -Compress))" }
}
if ($paths.Count -ne 3) { Fail "spec check flags more than the 3 lint problems (replaceNode, ifMissing must be known): $($r.problems | ConvertTo-Json -Compress)" }
Write-Host 'ok   spec check: Start/End node names, attribute id, index on a reference alone; replaceNode and ifMissing known'

# Outputs of calls the spec can judge without the module: entity actions of its entities and its own actions.
$calls = Join-Path $work 'calls.json'
@'
{ "entities": [{ "name": "Item", "attributes": [{ "name": "Title" }] }],
  "serverActions": [
    { "name": "Make", "outputs": [{ "name": "NewId", "type": "Item Identifier" }], "flow": [] },
    { "name": "Go", "locals": [{ "name": "Rec", "type": "Item" }, { "name": "N", "type": "Item Identifier" }], "flow": [
      { "kind": "execute", "name": "Found", "action": "GetItem", "args": { "Id": "N" } },
      { "kind": "assign", "name": "Set1", "assign": { "Rec": "Found.Item", "Found.Record": "Rec", "Rec.Title": "\"Found.Nope\" + Found.Record.Title" } },
      { "kind": "execute", "name": "Made", "action": "Make" },
      { "kind": "if", "name": "Check", "condition": "Made.Id = N", "true": "Upd", "false": "End" },
      { "kind": "execute", "name": "Upd", "action": "UpdateItem", "args": { "Source": "Rec" } },
      { "kind": "assign", "name": "Set2", "assign": { "N": "Upd.Id" } } ] } ] }
'@ | Set-Content $calls -Encoding utf8
$r = & $Oml spec check $calls | ConvertFrom-Json
$found = @($r.problems | ForEach-Object { "$($_.path) | $($_.message)" })
foreach ($want in 'flow\[1\]\.assign\.Rec \| Found calls GetItem, whose output is Record: write Found\.Record, not Found\.Item',
    'flow\[1\]\.assign\.Found\.Record \| .*read-only', 'flow\[3\]\.condition \| Made calls Make, whose output is NewId', 'flow\[5\]\.assign\.N \| Upd calls UpdateItem, which has no outputs') {
  if (-not ($found -match $want)) { Fail "spec check misses '$want': $($found -join '; ')" }
}
if ($found.Count -ne 4) { Fail "spec check: 4 call-output problems expected (text in quotes is not read): $($found -join '; ')" }
$r = & $Oml spec check (Join-Path $PSScriptRoot 'datamodel.json') | ConvertFrom-Json
if (-not $r.ok -or $r.checked -notmatch '--module <module\.oml>') { Fail "a green check without --module must say it was partial: $($r | ConvertTo-Json -Compress)" }
Write-Host 'ok   spec check: wrong output names and assignments to call outputs; a check without --module says what it covered'

# List and record literals in an expression: the parser reads them, Service Studio 11.55.98 refuses each on apply
# (ParserUnexpectedElement). Keys that take lists (sources, filters) are not expressions; indexing and quoted text pass.
$lit = Join-Path $work 'literals.json'
@'
{ "entities": [{ "name": "Item", "attributes": [{ "name": "Title" }] }],
  "serverActions": [
    { "name": "Take", "inputs": [{ "name": "L", "type": "Integer List" }], "flow": [] },
    { "name": "Go", "locals": [{ "name": "N", "type": "Integer" }, { "name": "T", "type": "Text" }, { "name": "L", "type": "Integer List" }], "flow": [
      { "kind": "assign", "name": "Set1", "assign": { "L": "[1, 2, 3]" } },
      { "kind": "execute", "name": "Call1", "action": "Take", "args": { "L": "{Title: \"x\"}" } },
      { "kind": "if", "name": "Check", "condition": "L[0] = 1 and T <> \"[1, 2]\"", "true": "Find", "false": "End" },
      { "kind": "aggregate", "name": "Find", "sources": ["Item"], "filters": ["Item.Title <> \"\""] } ] } ] }
'@ | Set-Content $lit -Encoding utf8
$r = & $Oml spec check $lit | ConvertFrom-Json
$found = @($r.problems | ForEach-Object { "$($_.path) | $($_.message)" })
foreach ($want in 'flow\[0\]\.assign\.L \| a list literal \(\[\.\.\.\], at character 1\) is refused by Service Studio \(ParserUnexpectedElement\): build a list with ListAppend$',
    'flow\[1\]\.args\.L \| a record literal \(\{\.\.\.\}, at character 1\) is refused by Service Studio \(ParserUnexpectedElement\): build a list with ListAppend, a record by assigning its attributes') {
  if (-not ($found -match $want)) { Fail "spec check misses '$want': $($found -join '; ')" }
}
if ($found.Count -ne 2) { Fail "spec check: 2 literal problems expected (L[0], quoted text, sources and filters pass): $($found -join '; ')" }
Write-Host 'ok   spec check: list and record literals in expressions, not in list keys'
Write-Host 'ok   oml spec: key lookup, check, schema'
} finally { Remove-TestWorkFolder $Tmp }
