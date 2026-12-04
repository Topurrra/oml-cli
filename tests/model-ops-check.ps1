# Generic model operations (edits add, remove, move, typed set) and the official skill's use cases as specs.
#   tests/model-ops/seed.json + ops-positive.json   add, remove, move, typed set on existing elements: saves, order as asked
#   tests/model-ops/refusals.json                   each refusal (rule 2, unknown type or member, bad value) or stop for the user's yes, with its message
#   tests/model-ops/examples-seed.json + examples.json   one spec per use case of the official skill's examples/*.cs: it applies ("says": a
#     text the report must hold), is refused ("expect"), or asks for the user's yes ("asks"; "approve": --user-approved then saves)
# -WriteTable rewrites tests/model-ops/examples.md (the example -> spec table) from examples.json.
param([string]$Oml, [string]$Tmp, [switch]$WriteTable)
$ErrorActionPreference = 'Stop'
function Require($condition, $message) { if (-not $condition) { throw "model-ops: $message" } }
$dir = Join-Path $PSScriptRoot 'model-ops'
$work = Join-Path $Tmp 'model-ops'
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory -Force $work | Out-Null
function Apply($source, $spec, $name) {
  $out = Join-Path $work "out-$name.oml"
  $text = (& $Oml apply $source $spec $out 2>$null) -join "`n"
  return [pscustomobject]@{ Report = ($text | ConvertFrom-Json); Text = $text; Out = $out }
}
function Attributes($module, $entity) {
  @((& $Oml tree $module $entity --depth 1 | ConvertFrom-Json).children | Where-Object kind -eq 'EntityAttribute' | ForEach-Object name) -join ','
}

# 1. Generic operations on existing elements.
& $Oml new (Join-Path $work 'blank.oml') --name Ops --kind CrossDevice | Out-Null
$seeded = Join-Path $work 'seeded.oml'
$r = (& $Oml apply (Join-Path $work 'blank.oml') (Join-Path $dir 'seed.json') $seeded) | ConvertFrom-Json
Require ($r.saved) "seed did not save: $($r | ConvertTo-Json -Depth 6 -Compress)"
$p = Apply $seeded (Join-Path $dir 'ops-positive.json') 'positive'
Require ($p.Report.saved -and $p.Report.summary.newErrors -eq 0) "ops-positive: $($p.Text)"
$order = Attributes $p.Out 'Customer'
Require ($order -eq 'Phone,Id,Score,Name,Email,Discount') "attribute order after add first/after and move before: $order"
$check = (& $Oml spec check (Join-Path $dir 'ops-positive.json')) | ConvertFrom-Json
Require ($check.ok) "spec check of ops-positive: $($check | ConvertTo-Json -Compress)"

# 2. Refusals and stops for the user's yes: each with the message that tells the agent what to do.
$bad = @()
foreach ($case in (Get-Content -Raw (Join-Path $dir 'refusals.json') | ConvertFrom-Json)) {
  $file = Join-Path $work "$($case.name).json"
  $case.spec | ConvertTo-Json -Depth 20 | Set-Content -Encoding utf8 $file
  if ($case.where -eq 'check') { $text = (& $Oml spec check $file) -join "`n"; $ok = $LASTEXITCODE -eq 1 }
  else { $a = Apply $seeded $file $case.name; $text = $a.Text; $ok = -not $a.Report.saved }
  if (-not ($ok -and $text.Contains($case.expect))) { $bad += "$($case.name): $text" }
}
Require ($bad.Count -eq 0) "refusals: $($bad -join ' | ')"

# 3. The official skill's use cases.
& $Oml new (Join-Path $work 'shop0.oml') --name Shop --kind CrossDevice | Out-Null
& $Oml new (Join-Path $work 'web.oml') --name ShopWeb --kind WebResponsive | Out-Null
$shop = Join-Path $work 'shop.oml'
$r = (& $Oml apply (Join-Path $work 'shop0.oml') (Join-Path $dir 'examples-seed.json') $shop) | ConvertFrom-Json
Require ($r.saved) "examples seed did not save"
$bases = @{ seed = $shop; web = (Join-Path $work 'web.oml') }
$cases = Get-Content -Raw (Join-Path $dir 'examples.json') | ConvertFrom-Json
$failed = @()
foreach ($case in $cases) {
  $file = Join-Path $work "case-$($case.id).json"
  ($case.spec | ConvertTo-Json -Depth 30).Replace('{seed}', $shop.Replace('\', '/')) | Set-Content -Encoding utf8 $file
  $a = Apply $bases[$case.base] $file $case.id
  $ok = if ($case.PSObject.Properties['expect']) { -not $a.Report.saved -and $a.Text.Contains($case.expect) } else { $a.Report.saved -and $a.Report.summary.newErrors -eq 0 }
  if ($ok -and $case.PSObject.Properties['asks']) { $ok = @($a.Report.needsApproval).Count -gt 0 -and -not $a.Text.Contains('refused') }
  if ($ok -and $case.PSObject.Properties['says']) { $ok = $a.Text.Contains($case.says) }
  if ($ok -and $case.PSObject.Properties['approve']) {
    $out = Join-Path $work "out-$($case.id)-approved.oml"
    $approved = (& $Oml apply $bases[$case.base] $file $out --user-approved 2>$null) -join "`n"
    $ok = $LASTEXITCODE -eq 0 -and ($approved | ConvertFrom-Json).saved
    if (-not $ok) { $a = [pscustomobject]@{ Text = "--user-approved: $approved" } }
  }
  if (-not $ok) { $failed += "$($case.id): $($a.Text.Substring(0, [Math]::Min(600, $a.Text.Length)))" }
}
Require ($failed.Count -eq 0) "examples: $($failed -join ' | ')"
Require ((Attributes (Join-Path $work 'out-attribute-reorder.oml') 'Customer') -eq 'Id,IsActive,Name,Email') "move in attribute-reorder"
$link = (& $Oml describe (Join-Path $work 'out-link-destination.oml') Orders --depth 3) -join "`n"
Require ($link.Contains('NewOrderLink onClick=NewOrder')) "set onClick on an existing link"

# 4. Two forms agents write unprompted (the jsonreplay corpus): move a widget by "index" among its siblings, and set one exact
#    part of a text with {"find", "replace"}: the find must match once, else the edit is refused with the count.
$specFile = { param($name, $text) $f = Join-Path $work "$name.json"; Set-Content -Encoding utf8 -LiteralPath $f -Value $text; $f }
$mv = & $specFile 'move-index' '{ "edits": [{ "op": "move", "element": "Orders/NewOrderLink", "index": 0 }] }'
Require ((& $Oml spec check $mv | ConvertFrom-Json).ok) "spec check of move with index"
$a = Apply $shop $mv 'move-index'
Require ($a.Report.saved) "move a widget by index: $($a.Text)"
$order = @((& $Oml tree $a.Out Orders --depth 1 | ConvertFrom-Json).widgetOrder)
Require ($order[0] -eq 'NewOrderLink' -and $order[1] -eq 'Header') "move index 0 puts the link first: $($order -join ',')"
$described = Apply $shop (& $specFile 'describe-customer' '{ "edits": [{ "op": "set", "element": "Customer", "properties": { "Description": "People who buy" } }] }') 'describe-customer'
Require ($described.Report.saved) "set a description: $($described.Text)"
$findOnce = & $specFile 'find-once' '{ "edits": [{ "op": "set", "element": "Customer", "type": "IEntity", "properties": { "Description": { "find": "buy", "replace": "buy things" } } }] }'
Require ((& $Oml spec check $findOnce | ConvertFrom-Json).ok) "spec check of a typed set with find and replace"
$a = Apply $described.Out $findOnce 'find-once'
$text = @(((& $Oml inspect $a.Out --only entities) -join "`n" | ConvertFrom-Json).entities | Where-Object name -eq 'Customer')[0].description
Require ($a.Report.saved -and $text -eq 'People who buy things') "find matched once: saved, the part replaced: $text $($a.Text)"
foreach ($case in @(@{ find = 'sells'; count = 0 }, @{ find = 'e'; count = 2 })) {
  $a = Apply $described.Out (& $specFile "find-$($case.count)" "{ `"edits`": [{ `"op`": `"set`", `"element`": `"Customer`", `"properties`": { `"Description`": { `"find`": `"$($case.find)`", `"replace`": `"x`" } } }] }") "find-$($case.count)"
  Require (-not $a.Report.saved -and $a.Text.Contains("Description: find matches $($case.count) times in its text (it must match once)")) "find that matches $($case.count) times: $($a.Text)"
}
# Overlapping matches count: "aa" is in "aaa" twice (it counted 1 and was accepted).
$a = Apply $shop (& $specFile 'find-overlap' '{ "edits": [{ "op": "set", "element": "Customer", "properties": { "Description": "aaa" } }, { "op": "set", "element": "Customer", "properties": { "Description": { "find": "aa", "replace": "b" } } }] }') 'find-overlap'
Require (-not $a.Report.saved -and $a.Text.Contains('Description: find matches 2 times in its text (it must match once)')) "an overlapping find: $($a.Text)"
# find and replace is for text and expressions: a typed set on an element reference is refused by spec check (it passed, and
# apply then said "find matches 0 times" against the reference's ToString).
$refFind = & $specFile 'find-reference' '{ "edits": [{ "op": "set", "element": "Customer", "type": "IEntity", "properties": { "OrderByAttribute": { "find": "Name", "replace": "Email" } } }] }'
$c = (& $Oml spec check $refFind) -join "`n"
Require (-not ($c | ConvertFrom-Json).ok -and $c -match "'OrderByAttribute' takes .+, not an object") "spec check of find and replace on an element reference (the find-and-replace refusal, not another): $c"

if ($WriteTable) {
  $lines = @('# The official skill''s examples as specs', '',
    'Generated by `tests/model-ops-check.ps1 -WriteTable` from examples.json; do not edit by hand. Each row is tested: the spec',
    'applies to the module of examples-seed.json (or a blank Traditional Web module) with no new errors, is refused, or stops',
    'for the user''s yes with the message shown. The examples are the official OutSystems skill''s examples/*.cs and integration-examples/*.md.', '',
    '| Example | Spec (examples.json id) | Spec keys | Result |', '|---|---|---|---|')
  foreach ($case in $cases) {
    $keys = if ($case.PSObject.Properties['key']) { $case.key } else {
      (@($case.spec.PSObject.Properties.Name | Where-Object { $_ -ne 'edits' }) + @($case.spec.edits | ForEach-Object { "edits $($_.op)" })) -join ', ' }
    $result = if ($case.PSObject.Properties['asks']) { "asks the user: ""$($case.expect)""$(if ($case.PSObject.Properties['approve']) { '; saves with --user-approved' })" }
      elseif ($case.PSObject.Properties['expect']) { "refused: ""$($case.expect)""" } elseif ($case.PSObject.Properties['says']) { "applies; reports ""$($case.says)""" } else { 'applies' }
    $lines += "| $($case.examples -join ', ') | ``$($case.id)`` | $keys | $result |"
  }
  ($lines -join "`n") + "`n" | Set-Content -Encoding utf8 -NoNewline (Join-Path $dir 'examples.md')
}
Write-Host "ok   model-ops: add/remove/move/typed set, $(@((Get-Content -Raw (Join-Path $dir 'refusals.json') | ConvertFrom-Json)).Count) refusals and stops, $($cases.Count) use cases of the official skill"
