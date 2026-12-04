# Which regress units does a change need? Reads tests/affected-map.json and the units of tests/regress.ps1.
#   pwsh -NoProfile -File tests/affected.ps1                  units for the change since the upstream (or main) merge-base, plus uncommitted work
#   pwsh -NoProfile -File tests/affected.ps1 -Base <rev>      since that revision (a commit, tag or branch)
#   pwsh -NoProfile -File tests/affected.ps1 -Base A -Head B  only the commits A..B (no working tree)
#   pwsh -NoProfile -File tests/affected.ps1 -Run             then run them: regress.ps1 -Only <units> (the full suite when a file needs it)
#   -Json prints the plan as JSON: base, changed files, units with the file and rule behind each, full, fullBecause, command.
# A changed file that matches no rule (and that no unit runs or reads) selects the full suite and the output names the file:
# a file is never skipped without a rule that says so. -Only and a partial run never write the release record; release.ps1
# still needs the full suite, so run it (regress.ps1 with no switch) before a release.
param([string]$Base, [string]$Head, [string[]]$Files, [switch]$Json, [switch]$Run, [int]$Throttle = 0, [switch]$Warm)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'affected-lib.ps1')
function Invoke-Git { & git -C $repo @args 2>$null }

if (-not $Base -and -not $Files) {
  foreach ($cand in '@{upstream}', 'origin/main', 'main') {
    $mb = Invoke-Git merge-base HEAD $cand
    if ($LASTEXITCODE -eq 0 -and $mb) { $Base = $mb; $baseName = "merge-base with $cand"; break }
  }
  if (-not $Base) { $Base = (Invoke-Git rev-parse HEAD); $baseName = 'HEAD (no upstream or main found: uncommitted changes only)' }
} elseif ($Base) { $baseName = $Base }

$changed = [System.Collections.Generic.List[string]]::new()
if ($Files) { foreach ($f in @($Files | ForEach-Object { $_ -split "," })) { $changed.Add(($f -replace '\\', '/')) }; $baseName = 'explicit -Files' }
else {
  if ($Head) { $lines = @(Invoke-Git diff --name-only --no-renames "$Base" "$Head") }
  else {
    $lines = @(Invoke-Git diff --name-only --no-renames $Base) + @(Invoke-Git ls-files --others --exclude-standard)
  }
  foreach ($l in ($lines | Where-Object { $_ } | Select-Object -Unique)) { $changed.Add(($l -replace '\\', '/')) }
}

$map = Read-AffectedMap (Join-Path $PSScriptRoot 'affected-map.json')
$regressText = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'regress.ps1')
$units = @(Get-RegressUnits $regressText)
$names = @($units | ForEach-Object Name)
$tracked = @(Get-TrackedFiles $repo) + @($changed | Where-Object { $_ -notin $null }) | Select-Object -Unique
$owners = Get-UnitOwners $repo $units $tracked

$regressChange = $null
if ($changed -contains 'tests/regress.ps1') {
  $baseText = if ($Files) { $null } else { (Invoke-Git show "${Base}:tests/regress.ps1") -join "`n" }
  $curText = if ($Head) { (Invoke-Git show "${Head}:tests/regress.ps1") -join "`n" } else { $regressText }
  $regressChange = Get-RegressChange $baseText $curText
}
$sel = Select-Affected $map $names $owners @($changed) $regressChange

$unitList = if ($sel.Full) { $names } else { @($names | Where-Object { $sel.Units.Contains($_) }) }
$cmd = if ($sel.Full) { 'pwsh -NoProfile -File tests/regress.ps1' } else { 'pwsh -NoProfile -File tests/regress.ps1 -Only ' + ($unitList -join ',') }

if ($Json) {
  [ordered]@{
    base = $baseName; changed = @($changed); full = $sel.Full; fullBecause = $sel.FullBecause; uncovered = $sel.Uncovered
    units = @($unitList | ForEach-Object { [ordered]@{ unit = $_; reasons = @($(if ($sel.Units.Contains($_)) { $sel.Units[$_] } else { [pscustomobject]@{ file = '(full suite)'; because = 'a changed file needs every unit' } })) } })
    command = $cmd
  } | ConvertTo-Json -Depth 6
} else {
  Write-Host "base: $baseName; $($changed.Count) changed file(s)"
  if ($sel.Full) {
    Write-Host "FULL SUITE ($($names.Count) units), because:"; foreach ($b in $sel.FullBecause) { Write-Host "  $b" }
  } else {
    Write-Host "$($unitList.Count) of $($names.Count) units:"
    foreach ($u in $unitList) {
      $r = @($sel.Units[$u]); $files = @($r | Group-Object file | ForEach-Object { if ($_.Name -eq '(always)') { 'always' } else { "$($_.Name) [$(($_.Group | ForEach-Object because | Select-Object -Unique) -join ', ')]" } })
      Write-Host ("  {0,-26} <- {1}" -f $u, ($files -join '; '))
    }
  }
  foreach ($u in $sel.Uncovered) { Write-Host "  no unit covers: $u" }
  Write-Host "run: $cmd"
}
if ($Run) {
  $args2 = @('-NoProfile', '-File', (Join-Path $PSScriptRoot 'regress.ps1'))
  if (-not $sel.Full) { $args2 += @('-Only', ($unitList -join ',')) }
  if ($Throttle -gt 0) { $args2 += @('-Throttle', $Throttle) }
  if ($Warm) { $args2 += '-Warm' }
  & pwsh @args2
  exit $LASTEXITCODE
}
