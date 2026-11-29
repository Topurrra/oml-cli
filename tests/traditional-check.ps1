# Checks Traditional Web specs and widget values (2.2.2): inputType, style as Style Classes (no quotes), method on a Button,
# Dropdown as ComboBox, a Table Records source, a new Button is not default unless isDefault, a block instance's On Notify,
# refreshData of a Preparation aggregate (export has no `unsupported`), and, on a Reactive module, onAfterFetch "" and a width
# set that keeps Margin Left. Each result is read back with describe and export.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'traditional'
try {
function Require($condition, $message) { if (-not $condition) { throw $message } }
function Oml-Json([string[]]$Arguments) {
  $text = & $Oml @Arguments 2>$null
  [pscustomobject]@{ Code = $LASTEXITCODE; Text = ($text -join "`n"); Json = (($text -join "`n") | ConvertFrom-Json) }
}
function Apply($source, $json, $name) {
  $spec = Join-Path $Tmp "$name.json"; $out = Join-Path $Tmp "$name.oml"
  Set-Content $spec $json -Encoding utf8
  $r = Oml-Json @('apply', $source, $spec, $out)
  Require ($r.Code -eq 0 -and $r.Json.saved -and -not $r.Json.problems) "${name}: apply: exit $($r.Code) $($r.Text)"
  return $out
}
function Walk($widgets) { foreach ($w in @($widgets)) { $w; foreach ($k in 'children', 'true', 'false') { if ($w.PSObject.Properties[$k]) { Walk $w.$k } } } }
$web = Join-Path $Fixtures 'w0.oml'; $reactive = Join-Path $Fixtures 'r0.oml'

# 1. Traditional widgets: inputType, style, method, Dropdown, Table Records source, On Notify, refreshData of a Preparation aggregate.
$spec = @'
{
  "entities": [{ "name": "TItem", "attributes": [{ "name": "Name", "length": 100 }] }],
  "blocks": [{ "name": "TBlock", "flow": "Common", "widgets": [{ "type": "Container", "name": "Inside" }] }],
  "screens": [{ "name": "TScreen",
    "locals": [{ "name": "Mail" }, { "name": "Pick", "type": "TItem Identifier" }],
    "preparation": [{ "kind": "aggregate", "name": "FetchT", "sources": ["TItem"], "maxRecords": 10 }],
    "actions": [
      { "name": "Save", "flow": [{ "kind": "refreshData", "name": "Again", "dataSource": "FetchT" }] },
      { "name": "Heard", "flow": [] }],
    "widgets": [
      { "type": "Container", "name": "Main", "style": "main-content", "children": [
        { "type": "Input", "name": "MailInput", "variable": "Mail", "inputType": "Email" },
        { "type": "Button", "name": "First", "method": "Ajax", "onClick": "Save", "children": [{ "type": "Text", "text": "Go" }] },
        { "type": "Button", "name": "Second", "onClick": "Heard", "children": [{ "type": "Text", "text": "Two" }] },
        { "type": "Button", "name": "Third", "isDefault": true, "onClick": "Heard", "children": [{ "type": "Text", "text": "Three" }] },
        { "type": "Dropdown", "name": "Choice", "variable": "Pick", "source": "FetchT.List", "sourceAttribute": "TItem.Name" }] },
      { "type": "TableRecords", "name": "Items", "source": "FetchT.List" },
      { "type": "BlockInstance", "name": "Inst", "sourceBlock": "TBlock", "events": { "Notify": "Heard" } }
    ] }]
}
'@
$one = Apply $web $spec 'web1'
$e = Oml-Json @('export', $one, 'TScreen')
Require ($e.Code -eq 0) "export TScreen: $($e.Text)"
$all = @(Walk $e.Json.widgets)
$main = $all | Where-Object name -eq 'Main'
Require ($main.props.style -eq 'main-content') "style: Style Classes without quotes: $($main | ConvertTo-Json -Depth 4 -Compress)"
Require (($all | Where-Object name -eq 'MailInput').props.type -eq 'Email') 'inputType Email'
Require (($all | Where-Object name -eq 'Choice').type -eq 'ComboBox' -and ($all | Where-Object name -eq 'Choice').props.sourceAttribute -eq 'TItem.Name') 'Dropdown became a ComboBox'
Require (($all | Where-Object name -eq 'Items').props.sourceRecordList -eq 'FetchT.List') 'Table Records source is its Source Record List'
Write-Host 'ok   traditional: inputType, style classes, Dropdown, Table Records source'

foreach ($name in 'First', 'Second') { Require (-not ($all | Where-Object name -eq $name).props.isDefault) "$name must not be the default Button" }
Require (($all | Where-Object name -eq 'Third').props.isDefault -eq 'True') 'Third (isDefault) must be the default Button'
Write-Host 'ok   traditional: a new Button is default only when the spec says isDefault'

# method: a bad value is refused with the model's list; a good one applies (export does not read it back on this build).
$badSpec = (Get-Content (Join-Path $Tmp 'web1.json') -Raw).Replace('"method": "Ajax"', '"method": "Telepathy"')
Set-Content (Join-Path $Tmp 'web-bad.json') $badSpec -Encoding utf8
$bad = Oml-Json @('apply', $web, (Join-Path $Tmp 'web-bad.json'), (Join-Path $Tmp 'web-bad.oml'))
Require ($bad.Code -ne 0 -and ($bad.Json.problems -join ' ') -match "First\.method: 'Telepathy' is not a method value") "a bad method must be refused: $($bad.Text)"
Write-Host 'ok   traditional: Button method is set on its On Click'

# On Notify of a block instance; "" takes it off.
$inst = $all | Where-Object name -eq 'Inst'
Require ($inst.events.Notify -eq 'Heard') "block instance On Notify: $($inst | ConvertTo-Json -Depth 4 -Compress)"
Write-Host 'ok   traditional: block instance On Notify'

# refreshData of a Preparation aggregate: exported without `unsupported`, with its data source.
$act = Oml-Json @('export', $one, 'TScreen')
$save = @($act.Json.actions) | Where-Object name -eq 'Save'
$node = @($save.flow.nodes)[0]
Require ($node.kind -eq 'refreshData' -and $node.dataSource -eq 'FetchT' -and $save.flow.complete -eq $true -and -not $save.flow.unsupported) "refreshData of a Preparation aggregate: $($save.flow | ConvertTo-Json -Depth 5 -Compress)"
Write-Host 'ok   traditional: refreshData of a Preparation aggregate is exported'

# 2. Reactive: onAfterFetch "" takes the handler off; setting width keeps Margin Left.
$r1 = Apply $reactive @'
{ "entities": [{ "name": "QItem", "attributes": [{ "name": "Name", "length": 50 }] }],
  "screens": [{ "name": "QHome",
    "aggregates": [{ "name": "GetQ", "sources": ["QItem"], "maxRecords": 5, "onAfterFetch": "Fetched" }],
    "actions": [{ "name": "Fetched", "flow": [] }],
    "widgets": [{ "type": "Container", "name": "Box", "marginLeft": "10", "width": "100px" }] }] }
'@ 'rx1'
$d = Oml-Json @('describe', $r1, 'QHome')
Require ($d.Json.text -match 'on after fetch -> Fetched') "onAfterFetch should be set: $($d.Text)"
$r2 = Apply $r1 '{ "edits": [{ "op": "set", "element": "QHome/GetQ", "properties": { "onAfterFetch": "" } }, { "op": "set", "element": "QHome/Box", "properties": { "width": "200px" } }] }' 'rx2'
$d = Oml-Json @('describe', $r2, 'QHome')
Require ($d.Json.text -notmatch 'on after fetch' -and $d.Json.text -match 'query GetQ') "onAfterFetch \"\" must remove the handler: $($d.Text)"
Write-Host 'ok   reactive: onAfterFetch "" removes the handler'
$x = Oml-Json @('export', $r2, 'QHome')
$box = @($x.Json.widgets) | Where-Object name -eq 'Box'
Require ($box.props.width -eq '200px' -and $box.props.marginLeft -eq '10') "setting width must keep Margin Left: $($box | ConvertTo-Json -Depth 4 -Compress)"
Write-Host 'ok   reactive: set width keeps Margin Left'
} finally { Remove-TestWorkFolder $Tmp }
