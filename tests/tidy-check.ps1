param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'tidy'
try {
$work = Join-Path $Tmp ('tidy-' + [guid]::NewGuid().ToString('N'))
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
# Two flows with three nodes each; node B of both is moved away from the drawing oml makes.
$nodes = '[{"kind":"javaScript","name":"A","javaScript":"void 0;"},{"kind":"javaScript","name":"B","javaScript":"void 1;"},{"kind":"javaScript","name":"C","javaScript":"void 2;"}]'
$blank = Join-Path $work 'blank.oml'; $built = Join-Path $work 'built.oml'; $messy = Join-Path $work 'messy.oml'
$spec = Join-Path $work 'spec.json'
RunJson @('new',$blank,'--name','TidyCheck','--kind','CrossDevice') | Out-Null
Set-Content $spec "{`"clientActions`":[{`"name`":`"FxOne`",`"flow`":$nodes},{`"name`":`"Keep`",`"flow`":$nodes}]}"
RunJson @('apply',$blank,$spec,$built) | Out-Null
$neat = Positions $built 'FxOne'; $neatKeep = Positions $built 'Keep'
Set-Content $spec '{"edits":[{"op":"set","element":"FxOne/B","properties":{"horizontalPosition":1500,"verticalPosition":100}},{"op":"set","element":"Keep/B","properties":{"horizontalPosition":1500,"verticalPosition":100}}]}'
RunJson @('apply',$built,$spec,$messy) | Out-Null
$keepMessy = Positions $messy 'Keep'
Require ((Positions $messy 'FxOne') -ne $neat) 'the fixture flow was not moved'

# --flows names one flow: it is redrawn, the other keeps its positions; the report counts it.
$one = Join-Path $work 'one.oml'
$r = RunJson @('tidy',$messy,$one,'--flows','FxOne')
Require ($r.saved -and $r.summary.newErrors -eq 0 -and $r.summary.problems -eq 0) 'tidy --flows did not save cleanly'
Require ($r.tidied -eq 1) "tidied is $($r.tidied), expected 1"
Require ((Positions $one 'FxOne') -eq $neat) 'tidy did not redraw the named flow'
Require ((Positions $one 'Keep') -eq $keepMessy) 'tidy moved a flow that --flows did not name'

# No --flows: every flow.
$all = Join-Path $work 'all.oml'
$r = RunJson @('tidy',$messy,$all)
Require ($r.saved -and $r.tidied -eq 2) "tidy without --flows: tidied is $($r.tidied), expected 2"
Require ((Positions $all 'Keep') -eq $neatKeep) 'tidy without --flows left a flow as it was'

# The same as apply with the spec: same positions.
Set-Content $spec '{"tidyFlows":["*"]}'
$viaApply = Join-Path $work 'via-apply.oml'
RunJson @('apply',$messy,$spec,$viaApply) | Out-Null
Require ((Positions $viaApply 'FxOne') -eq (Positions $all 'FxOne')) 'tidy and apply with tidyFlows differ'

# A pattern that matches nothing is refused as tidyFlows refuses it; nothing is written.
$bad = Join-Path $work 'bad.oml'
$r = & $Oml tidy $messy $bad --flows 'NoSuch*' | ConvertFrom-Json
Require ($LASTEXITCODE -eq 1 -and -not $r.saved -and -not (Test-Path $bad)) 'an unmatched --flows pattern was accepted'

# Usage: exit 2 and the usage line on an unknown option, a missing module, or too many paths.
foreach ($badArgs in @(@('tidy',$messy,$bad,'--bogus'), @('tidy'), @('tidy',$messy,$bad,$bad), @('tidy',$messy,$bad,'--flows'))) {
  $err = & $Oml @badArgs 2>&1 | Out-String
  Require ($LASTEXITCODE -eq 2 -and $err -match 'oml tidy <module.oml>') "usage expected for: $($badArgs -join ' ')"
}
$help = (& $Oml tidy --help | Out-String)
Require ($LASTEXITCODE -eq 0 -and $help -match '--flows') 'oml tidy --help did not print the usage'
Require (-not (Test-Path $bad)) 'a refused tidy wrote a file'
Require (@(Get-ChildItem ([IO.Path]::GetTempPath()) -Filter 'oml-tidy-*.json' -ErrorAction SilentlyContinue).Count -eq 0) 'a temporary spec was left behind'
Write-Host 'ok   tidy: --flows, no --flows, same as apply, refusal, usage'
} finally { Remove-TestWorkFolder $Tmp }
