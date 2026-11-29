param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'flowlayout'
try {
$work = Join-Path $Tmp ('flowlayout-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $work | Out-Null
function RunJson([string[]]$CliArgs) {
  $result = & $Oml @CliArgs | ConvertFrom-Json
  if ($LASTEXITCODE -ne 0) { throw ($result | ConvertTo-Json -Depth 12) }
  return $result
}
function Require($condition, [string]$message) { if (-not $condition) { throw $message } }
function Positions([string]$file, [string]$path) {
  $tree = RunJson @('tree',$file,$path)
  return @($tree.children | Where-Object { $null -ne $_.horizontalPosition } | Sort-Object path |
    Select-Object path,horizontalPosition,verticalPosition) | ConvertTo-Json -Depth 8 -Compress
}
function CheckFlow([string]$file, [string]$path) {
  $tree = RunJson @('tree', $file, $path)
  $nodes = @($tree.children | Where-Object { $null -ne $_.horizontalPosition -and $_.kind -ne 'Comment' })
  Require ($nodes.Count -ge 2) "No flow nodes: $path"
  for ($i = 0; $i -lt $nodes.Count; $i++) {
    for ($j = $i + 1; $j -lt $nodes.Count; $j++) {
      Require ([Math]::Abs($nodes[$i].horizontalPosition - $nodes[$j].horizontalPosition) -ge 914 -or
               [Math]::Abs($nodes[$i].verticalPosition - $nodes[$j].verticalPosition) -ge 928) "Overlapping nodes: $path"
    }
  }
  $start = @($nodes | Where-Object kind -eq 'Start')
  if ($start.Count -eq 1) {
    Require (@($nodes | Where-Object { $_.kind -ne 'Start' -and $_.verticalPosition -le $start[0].verticalPosition }).Count -eq 0) "Start is not on top: $path"
  }
  # Studio's snap grid is 1600/7 units from 0: every node but Start (at y 800, half a step off) on whole steps.
  $grid = 1600.0 / 7
  $off = @($nodes | Where-Object { $_.kind -ne 'Start' -and $_.verticalPosition -ne [int][Math]::Round([Math]::Round($_.verticalPosition / $grid) * $grid) })
  Require ($off.Count -eq 0) "Off the grid in ${path}: $(($off | ForEach-Object { "$($_.path) y $($_.verticalPosition)" }) -join ', ')"
}
# Reuse the full regression fixtures when available; also support a standalone run.
foreach ($case in @(
  @{fixture='logic.json'; kind='CrossDevice'; paths=@('CreateOrderFor','SumCustomerOrders','FormatTotal')},
  @{fixture='service.json'; kind='Service'; paths=@('AddItem')},
  @{fixture='platform.json'; kind='CrossDevice'; paths=@('ApproveOrder','ApproveOrder/RecordReview')},
  @{fixture='web.json'; kind='WebResponsive'; paths=@('MainFlow/WebItems/WebPreparation[0]','MainFlow/WebItems/Save','Common/WebCard/WebPreparation[0]')}
)) {
  $built = Join-Path $Tmp ('out-' + $case.fixture + '.oml')
  if (-not (Test-Path $built)) {
    $blank = Join-Path $work ($case.fixture + '-blank.oml')
    $built = Join-Path $work ($case.fixture + '.oml')
    RunJson @('new',$blank,'--name','LayoutCheck','--kind',$case.kind) | Out-Null
    RunJson @('apply',$blank,(Join-Path $PSScriptRoot $case.fixture),$built) | Out-Null
  }
  foreach ($path in $case.paths) { CheckFlow $built $path }
}
$blank = Join-Path $work 'blank.oml'; $built = Join-Path $work 'built.oml'
$spec = Join-Path $work 'spec.json'; $tidy = Join-Path $work 'tidy.oml'
RunJson @('new',$blank,'--name','LayoutSelection','--kind','CrossDevice') | Out-Null
Set-Content $spec '{"clientActions":[{"name":"FxOne","flow":[{"kind":"javaScript","javaScript":"void 0;"}]},{"name":"Keep"}]}'
RunJson @('apply',$blank,$spec,$built) | Out-Null
$keep = Positions $built 'Keep'
Set-Content $spec '{"tidyFlows":["Fx*"]}'
Require ((RunJson @('apply',$built,$spec,$tidy)).saved) 'tidyFlows did not save'
CheckFlow $tidy 'FxOne'
Require ((Positions $tidy 'Keep') -eq $keep) 'tidyFlows moved an unmatched flow'
# An insert right below Start keeps the flow on the grid.
$inserted = Join-Path $work 'inserted.oml'
Set-Content $spec '{"edits":[{"op":"insertNodes","action":"FxOne","after":"Start","flow":[{"kind":"javaScript","name":"First","javaScript":"void 1;"}]}]}'
Require ((RunJson @('apply',$tidy,$spec,$inserted)).saved) 'insertNodes did not save'
CheckFlow $inserted 'FxOne'
# Unnamed Assigns get a developer's label, a comment goes left of the node after it on that node's row, and checks that
# fail into one Raise run straight down with the Raise right of the middle check.
$drawn = Join-Path $work 'drawn.oml'
Set-Content $spec @'
{"exceptions":["Refused"],"serverActions":[{"name":"FxDraw","inputs":[{"name":"A","type":"Text"},{"name":"B","type":"Text"},{"name":"C","type":"Text"}],
 "locals":[{"name":"Total","type":"Integer"},{"name":"Count","type":"Integer"}],"flow":[
  {"kind":"assign","assign":{"Total":"0"}},
  {"kind":"assign","assign":{"Total":"0","Count":"0"}},
  {"kind":"comment","text":"Each input is required"},
  {"kind":"if","name":"HasA","condition":"A <> \"\"","true":"HasB","false":"Refuse"},
  {"kind":"if","name":"HasB","condition":"B <> \"\"","true":"HasC","false":"Refuse"},
  {"kind":"if","name":"HasC","condition":"C <> \"\"","true":"Count1","false":"Refuse"},
  {"kind":"assign","name":"Count1","assign":{"Count":"1"},"next":"End"},
  {"kind":"raiseException","name":"Refuse","exception":"Refused","message":"\"missing input\""}]}]}
'@
Require ((RunJson @('apply',$blank,$spec,$drawn)).saved) 'the drawing fixture did not save'
CheckFlow $drawn 'FxDraw'
$tree = RunJson @('tree',$drawn,'FxDraw')
$at = @{}; foreach ($n in @($tree.children | Where-Object { $null -ne $_.horizontalPosition -and $_.name })) { $at[$n.name] = $n }
Require ($at.ContainsKey('Set Total') -and $at.ContainsKey('Set Total, Count')) "Unnamed Assigns are not labelled: $(($at.Keys | Sort-Object) -join ', ')"
$note = @($tree.children | Where-Object kind -eq 'Comment')[0]
Require ($note.verticalPosition -eq $at['HasA'].verticalPosition -and $note.horizontalPosition -lt $at['HasA'].horizontalPosition) 'The comment is not left of HasA on its row'
$raise = @($tree.children | Where-Object kind -eq 'RaiseError')[0]
Require ($at['HasB'].horizontalPosition -eq $at['HasA'].horizontalPosition -and $at['HasC'].horizontalPosition -eq $at['HasA'].horizontalPosition -and
  $at['HasA'].verticalPosition -lt $at['HasB'].verticalPosition -and $at['HasB'].verticalPosition -lt $at['HasC'].verticalPosition) 'The checks do not run straight down'
Require ($raise.horizontalPosition -gt $at['HasA'].horizontalPosition -and $raise.verticalPosition -eq $at['HasB'].verticalPosition) 'The shared Raise is not right of the middle check'
# Nodes without a name never clash: two unnamed Ifs, For Each and calls of one action in one flow build and save.
$unnamed = Join-Path $work 'unnamed.oml'
Set-Content $spec @'
{"serverActions":[{"name":"Helper"},{"name":"FxUnnamed","locals":[{"name":"Rows","type":"List of Integer"},{"name":"N","type":"Integer"}],"flow":[
  {"kind":"if","condition":"N > 0","true":"A","false":"End"},
  {"kind":"assign","name":"A","assign":{"N":"1"}},
  {"kind":"if","condition":"N > 1","true":"B","false":"End"},
  {"kind":"assign","name":"B","assign":{"N":"2"}},
  {"kind":"execute","action":"Helper"},
  {"kind":"execute","action":"Helper"},
  {"kind":"forEach","recordList":"Rows","cycle":"C","next":"Between"},
  {"kind":"assign","name":"C","assign":{"N":"N + 1"},"next":"ForEach[0]"},
  {"kind":"assign","name":"Between","assign":{"N":"0"}},
  {"kind":"forEach","recordList":"Rows","cycle":"D","next":"End"},
  {"kind":"assign","name":"D","assign":{"N":"N + 2"},"next":"ForEach[1]"}]}]}
'@
$r = RunJson @('apply',$blank,$spec,$unnamed)
Require ($r.saved -and -not $r.newErrors) "Unnamed nodes did not build: $($r | ConvertTo-Json -Depth 8 -Compress)"
$kinds = @((RunJson @('tree',$unnamed,'FxUnnamed')).children | Where-Object { $null -ne $_.horizontalPosition } | ForEach-Object kind)
Require (@($kinds | Where-Object { $_ -eq 'If' }).Count -eq 2 -and @($kinds | Where-Object { $_ -eq 'ForEach' }).Count -eq 2 -and
  @($kinds | Where-Object { $_ -eq 'ExecuteAction' }).Count -eq 2) "Unnamed nodes are missing: $($kinds -join ', ')"
# The owner's picks: an early exit that shares a far End gets its own End (reported as endsAdded), and a loop body's short
# path to an End runs along the For Each's row.
$taste = Join-Path $work 'taste.oml'
Set-Content $spec @'
{"serverActions":[{"name":"FxEnds","locals":[{"name":"N","type":"Integer"}],"flow":[
  {"kind":"if","name":"Have","condition":"N > 0","true":"End","false":"S1"},
  {"kind":"assign","name":"S1","assign":{"N":"1"}},
  {"kind":"assign","name":"S2","assign":{"N":"2"}},
  {"kind":"assign","name":"S3","assign":{"N":"3"}},
  {"kind":"assign","name":"S4","assign":{"N":"4"},"next":"End"}]},
 {"name":"FxExitRow","locals":[{"name":"Rows","type":"List of Integer"},{"name":"N","type":"Integer"}],"flow":[
  {"kind":"forEach","name":"Loop","recordList":"Rows","cycle":"Match","next":"End"},
  {"kind":"if","name":"Match","condition":"N > 0","true":"Pick","false":"Loop"},
  {"kind":"assign","name":"Pick","assign":{"N":"1"},"next":"Found"},
  {"kind":"end","name":"Found"}]}]}
'@
$r = RunJson @('apply',$blank,$spec,$taste)
Require ($r.saved -and $r.endsAdded -eq 1) "A far shared End was not split once: endsAdded $($r.endsAdded)"
CheckFlow $taste 'FxEnds'; CheckFlow $taste 'FxExitRow'
$t = @((RunJson @('tree',$taste,'FxEnds')).children | Where-Object { $null -ne $_.horizontalPosition })
$have = @($t | Where-Object name -eq 'Have')[0]
$ends = @($t | Where-Object kind -eq 'End')
Require ($ends.Count -eq 2 -and @($ends | Where-Object { $_.verticalPosition -eq $have.verticalPosition -and $_.horizontalPosition -gt $have.horizontalPosition }).Count -eq 1) 'Have has no End of its own right of it'
$t = @((RunJson @('tree',$taste,'FxExitRow')).children | Where-Object { $null -ne $_.horizontalPosition })
$loop = @($t | Where-Object kind -eq 'ForEach')[0]
Require (@($t | Where-Object { $_.name -in @('Match','Pick') -or ($_.kind -eq 'End' -and $_.horizontalPosition -gt $loop.horizontalPosition) } |
  Where-Object { $_.verticalPosition -eq $loop.verticalPosition }).Count -eq 3) 'The loop body''s exit path does not run along the For Each''s row'
# A second tidy adds no End and keeps the drawing.
$again = Join-Path $work 'taste-again.oml'
Set-Content $spec '{"tidyFlows":["FxEnds","FxExitRow"]}'
$r = RunJson @('apply',$taste,$spec,$again)
Require ($r.saved -and -not $r.endsAdded) "A second tidy added Ends: $($r.endsAdded)"
Require ((Positions $again 'FxEnds') -eq (Positions $taste 'FxEnds')) 'A second tidy moved FxEnds'
Set-Content $spec '{"tidyFlows":["NoSuchFlow*"]}'
$bad = Join-Path $work 'bad.oml'
$r = & $Oml apply $built $spec $bad | ConvertFrom-Json
Require ($LASTEXITCODE -eq 1 -and -not $r.saved -and -not (Test-Path $bad)) 'Unmatched tidyFlows pattern was accepted'
Write-Host 'ok   flow layout: action kinds, preparation, BPT and nested flows, sizes, selection, grid after layout, tidy and insert, Assign labels, comments beside their node, checks sharing a Raise, unnamed nodes, an End per far path, a loop exit along the row'
} finally { Remove-TestWorkFolder $Tmp }
