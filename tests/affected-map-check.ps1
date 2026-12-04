# tests/affected-map.json stays complete (it is what tests/affected.ps1 uses to pick the regress units for a change):
#   1. every tracked file of the repository matches a rule, or is run or read by a unit (tests/); a file nothing covers fails here
#      and would send affected.ps1 to the full suite;
#   2. every unit named by the map (always, sets, rules) exists in regress.ps1, every set a rule names exists, rule ids are unique;
#   3. no rule is dead: every rule matches at least one tracked file (a renamed or deleted path leaves a stale rule);
#   4. a unit's own script selects the unit, and a path no rule covers selects the full suite.
# Reads git ls-files; builds and runs nothing. Throws on the first group of failures.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'affected-lib.ps1')
function Fail($m) { throw "affected-map: $m" }

$map = Read-AffectedMap (Join-Path $PSScriptRoot 'affected-map.json')
$units = @(Get-RegressUnits (Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'regress.ps1')))
$names = @($units | ForEach-Object Name)
if ($names.Count -lt 100) { Fail "read only $($names.Count) units from regress.ps1" }
$tracked = @(Get-TrackedFiles $repo)
if ($tracked.Count -lt 100) { Fail "git ls-files gave $($tracked.Count) files" }

# 2. names
$bad = [System.Collections.Generic.List[string]]::new()
foreach ($n in $map.Always) { if ($names -notcontains $n) { $bad.Add("always: unknown unit '$n'") } }
foreach ($s in $map.Sets.Keys) { foreach ($n in $map.Sets[$s]) { if ($names -notcontains $n) { $bad.Add("set '$s': unknown unit '$n'") } } }
foreach ($r in $map.Rules) {
  foreach ($n in $r.Units) { if ($n -eq '*') { continue }; if ($n -like 'set:*') { $bad.Add("rule $($r.Id): unknown set '$($n.Substring(4))'") } elseif ($names -notcontains $n) { $bad.Add("rule $($r.Id): unknown unit '$n'") } }
  if (-not $r.Paths.Count) { $bad.Add("rule $($r.Id): no paths") }
}
$dupe = @($map.Rules | Group-Object Id | Where-Object Count -gt 1 | ForEach-Object Name)
if ($dupe) { $bad.Add("duplicate rule ids: $($dupe -join ', ')") }
if ($bad) { Fail ("the map names things that do not exist:`n  " + ($bad -join "`n  ")) }

# 1. coverage
$owners = Get-UnitOwners $repo $units $tracked
$ownedAny = [System.Collections.Generic.HashSet[string]]::new(); foreach ($u in $owners.Keys) { foreach ($f in $owners[$u]) { [void]$ownedAny.Add($f) } }
$unmapped = @($tracked | Where-Object { -not (Find-AffectedRule $map $_) -and -not $ownedAny.Contains($_) })
if ($unmapped) { Fail ("$($unmapped.Count) tracked file(s) match no rule and no unit runs or reads them (add a rule to tests/affected-map.json; an empty units list says on purpose that nothing covers it):`n  " + ($unmapped -join "`n  ")) }

# 3. dead rules
$dead = @($map.Rules | Where-Object { $r = $_; -not ($tracked | Where-Object { $p = $_; $r.Regexes | Where-Object { $_.IsMatch($p) } } | Select-Object -First 1) } | ForEach-Object Id)
if ($dead) { Fail "rule(s) match no tracked file (stale path?): $($dead -join ', ')" }

# 4. own script selects the unit; an unknown path selects everything
foreach ($u in $units) {
  $script = @($owners[$u.Name] | Where-Object { $_ -like 'tests/*-check.ps1' -and $u.Body -match [regex]::Escape([IO.Path]::GetFileName($_)) }) | Select-Object -First 1
  if (-not $script) { continue }
  $sel = Select-Affected $map $names $owners @($script) $null
  if (-not $sel.Units.Contains($u.Name) -and -not $sel.Full) { Fail "$script does not select its unit $($u.Name)" }
}
$sel = Select-Affected $map $names $owners @('zz-unmapped/new-file.txt') $null
if (-not $sel.Full -or $sel.FullBecause -notmatch 'zz-unmapped') { Fail 'an unmapped path did not select the full suite and name itself' }

Write-Host ("ok   affected map: {0} rules, {1} units, {2} tracked files all covered, no dead rule" -f $map.Rules.Count, $names.Count, $tracked.Count)
