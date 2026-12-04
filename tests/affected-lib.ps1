# Shared by tests/affected.ps1 and tests/affected-map-check.ps1: read the regress units, own files and map rules.
# Dot-source it: . (Join-Path $PSScriptRoot 'affected-lib.ps1')

# The units of regress.ps1 text: name, body text, -After list. Parsed from the text, so nothing has to be built or run.
function Get-RegressBlocks([string]$text) {
  $blocks = [ordered]@{}; $rest = [System.Collections.Generic.List[string]]::new()
  $lines = $text -split "`r?`n"
  $i = 0
  while ($i -lt $lines.Count) {
    if ($lines[$i] -match "^Unit ['""]([^'""]+)['""]") {
      $name = $Matches[1]; $depth = 0; $started = $false; $buf = [System.Collections.Generic.List[string]]::new()
      while ($i -lt $lines.Count) {
        $l = $lines[$i]; $buf.Add($l)
        $depth += ([regex]::Matches($l, '\{')).Count - ([regex]::Matches($l, '\}')).Count
        if ($l -match '\{') { $started = $true }
        $i++
        if ($started -and $depth -le 0) { break }
      }
      $blocks[$name] = ($buf -join "`n")
    } else { $rest.Add($lines[$i]); $i++ }
  }
  [pscustomobject]@{ Blocks = $blocks; Rest = $rest }
}

function Get-RegressUnits([string]$text) {
  $parsed = Get-RegressBlocks $text
  $units = [System.Collections.Generic.List[object]]::new()
  foreach ($name in $parsed.Blocks.Keys) {
    $body = $parsed.Blocks[$name]
    if ($name -match '\$\(') { continue }   # generated names (the rules-check loop) are added below
    $after = @(); if ($body -match "-After\s+((?:'[^']+'\s*,?\s*)+)") { $after = @([regex]::Matches($Matches[1], "'([^']+)'") | ForEach-Object { $_.Groups[1].Value }) }
    $units.Add([pscustomobject]@{ Name = $name; Body = $body; After = $after })
  }
  # foreach ($part in 0..3) { Unit "rules-check-$($part + 1)" ... } with the $rulesBody script block
  if ($text -match 'foreach \(\$part in 0\.\.(\d+)\) \{ Unit "([\w-]+)-\$\(\$part \+ 1\)"') {
    $max = [int]$Matches[1]; $prefix = $Matches[2]
    $rulesBody = if ($text -match '(?s)\$rulesBody = \{(.*?)\n\}') { $Matches[1] } else { '' }
    foreach ($p in 0..$max) { $units.Add([pscustomobject]@{ Name = "$prefix-$($p + 1)"; Body = $rulesBody; After = @() }) }
  }
  $units
}

# The unit text of regress.ps1 without comment and blank lines, for the diff-aware read of a regress.ps1 change.
function Get-RegressRest($parsed) { (@($parsed.Rest | Where-Object { $_.Trim() -and $_.Trim() -notmatch '^#' } | ForEach-Object { $_.TrimEnd() }) -join "`n") }

# A path glob (forward slashes): ** any depth, * inside one folder, ? one character.
function Convert-GlobToRegex([string]$glob) {
  $sb = [System.Text.StringBuilder]::new('^'); $i = 0
  while ($i -lt $glob.Length) {
    $c = $glob[$i]
    if ($c -eq '*') {
      if ($i + 1 -lt $glob.Length -and $glob[$i + 1] -eq '*') {
        if ($i + 2 -lt $glob.Length -and $glob[$i + 2] -eq '/') { [void]$sb.Append('(?:.*/)?'); $i += 3; continue }
        [void]$sb.Append('.*'); $i += 2; continue
      }
      [void]$sb.Append('[^/]*')
    } elseif ($c -eq '?') { [void]$sb.Append('[^/]') }
    else { [void]$sb.Append([regex]::Escape([string]$c)) }
    $i++
  }
  [void]$sb.Append('$'); [regex]::new($sb.ToString(), 'IgnoreCase')
}

function Read-AffectedMap([string]$path) {
  $map = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
  $sets = @{}; if ($map.sets) { foreach ($p in $map.sets.PSObject.Properties) { $sets[$p.Name] = @($p.Value) } }
  $rules = foreach ($r in $map.rules) {
    $units = [System.Collections.Generic.List[string]]::new()
    foreach ($u in @($r.units)) { if ($u) { $units.Add([string]$u) } }
    foreach ($s in @($r.sets)) { if ($s) { if ($sets.ContainsKey($s)) { foreach ($u in $sets[$s]) { $units.Add($u) } } else { $units.Add("set:$s") } } }
    [pscustomobject]@{ Id = [string]$r.id; Paths = @($r.paths); Regexes = @($r.paths | ForEach-Object { Convert-GlobToRegex $_ }); Units = @($units | Select-Object -Unique); Why = [string]$r.why }
  }
  [pscustomobject]@{ Always = @($map.always); Sets = $sets; Rules = @($rules); Raw = $map }
}

# Files each unit owns: the scripts and fixtures its body names, found by the file names in the text of those scripts
# (two levels deep, so a check that runs a mock owns the mock's files). A unit that owns a file runs when it changes.
function Get-UnitOwners([string]$repo, $units, [string[]]$tracked) {
  $testFiles = @($tracked | Where-Object { $_ -like 'tests/*' -or $_ -like 'studio/tests/*' } | Where-Object { $_ -notin 'tests/lib.ps1', 'tests/regress.ps1' })
  $byName = @{}   # lower-case file name -> files
  foreach ($f in $testFiles) { $n = [IO.Path]::GetFileName($f).ToLowerInvariant(); if (-not $byName.ContainsKey($n)) { $byName[$n] = [System.Collections.Generic.List[string]]::new() }; $byName[$n].Add($f) }
  $byDir = @{}    # lower-case folder name (tests/<x>/..., studio/tests/<x>/...) -> files
  foreach ($f in $testFiles) {
    $parts = $f -split '/'; $i = if ($f -like 'studio/tests/*') { 2 } else { 1 }
    if ($parts.Count -gt $i + 1 -and $parts[$i] -match '^[\w]+-[\w-]+$') { $d = $parts[$i].ToLowerInvariant(); if (-not $byDir.ContainsKey($d)) { $byDir[$d] = [System.Collections.Generic.List[string]]::new() }; $byDir[$d].Add($f) }
  }
  $tokenCache = @{}
  function Tokens([string]$text) {
    $set = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($m in [regex]::Matches($text, '[\w][\w.-]*')) { [void]$set.Add($m.Value.TrimEnd('.', '-')) }
    , $set
  }
  $owners = @{}
  foreach ($u in $units) {
    $owned = [System.Collections.Generic.HashSet[string]]::new(); $queue = [System.Collections.Generic.Queue[object]]::new()
    $queue.Enqueue(@($u.Body, 0, ''))
    while ($queue.Count) {
      $item = $queue.Dequeue(); $text = $item[0]; $depth = $item[1]; $key = if ($item[2]) { $item[2] } else { $u.Name }
      if (-not $tokenCache.ContainsKey($key)) { $tokenCache[$key] = Tokens $text }
      $tokens = $tokenCache[$key]
      $hits = [System.Collections.Generic.List[string]]::new()
      foreach ($tk in $tokens) {
        $l = $tk.ToLowerInvariant()
        if ($byName.ContainsKey($l)) { foreach ($f in $byName[$l]) { $hits.Add($f) } }
        if ($byDir.ContainsKey($l)) { foreach ($f in $byDir[$l]) { $hits.Add($f) } }
      }
      foreach ($f in $hits) {
        if ($owned.Add($f) -and $depth -lt 2 -and $f -like '*.ps1') {
          $content = try { Get-Content -Raw -LiteralPath (Join-Path $repo $f) } catch { '' }
          $queue.Enqueue(@($content, ($depth + 1), $f))
        }
      }
    }
    $owners[$u.Name] = @($owned)
  }
  $owners
}

function Get-TrackedFiles([string]$repo) { @(& git -C $repo ls-files) | ForEach-Object { $_ -replace '\\', '/' } }

# First rule whose glob matches the path (forward slashes), or $null.
function Find-AffectedRule($map, [string]$path) {
  foreach ($r in $map.Rules) { foreach ($rx in $r.Regexes) { if ($rx.IsMatch($path)) { return $r } } }
  $null
}

# Select the units for a list of changed paths. $regressChange (from Get-RegressChange) says which units a regress.ps1 edit touched.
# Returns Units (name -> list of reasons), Full (bool), FullBecause (reasons), Uncovered (paths a rule says no unit covers).
function Select-Affected($map, $unitNames, $owners, [string[]]$changed, $regressChange) {
  $units = [ordered]@{}; $fullBecause = [System.Collections.Generic.List[string]]::new(); $uncovered = [System.Collections.Generic.List[string]]::new()
  function Add-Reason($name, $file, $why) { if (-not $units.Contains($name)) { $units[$name] = [System.Collections.Generic.List[object]]::new() }; $units[$name].Add([pscustomobject]@{ file = $file; because = $why }) }
  foreach ($f in $changed) {
    $hit = $false
    if ($f -eq 'tests/regress.ps1' -and $regressChange) {
      if ($regressChange.Other) { $fullBecause.Add("$f changed outside a Unit block ($($regressChange.OtherWhy))"); $hit = $true }
      foreach ($n in $regressChange.Units) { if ($unitNames -contains $n) { Add-Reason $n $f 'its Unit block in regress.ps1 changed' } }
      if ($regressChange.Units.Count) { $hit = $true }
      if ($hit) { continue }
    }
    foreach ($u in $unitNames) { if ($owners[$u] -contains $f) { Add-Reason $u $f "the unit runs or reads $f"; $hit = $true } }
    $rule = Find-AffectedRule $map $f
    if ($rule) {
      $hit = $true
      if ($rule.Units -contains '*') { $fullBecause.Add("$f (rule $($rule.Id): full suite)") }
      elseif ($rule.Units.Count -eq 0) { $uncovered.Add("$f (rule $($rule.Id))") }
      else { foreach ($n in $rule.Units) { if ($unitNames -contains $n) { Add-Reason $n $f "rule $($rule.Id)" } } }
    }
    if (-not $hit) { $fullBecause.Add("$f matches no rule and no unit reads it") }
  }
  foreach ($n in $map.Always) { if ($unitNames -contains $n) { Add-Reason $n '(always)' 'always list' } }
  [pscustomobject]@{ Units = $units; Full = ($fullBecause.Count -gt 0); FullBecause = @($fullBecause); Uncovered = @($uncovered) }
}

# What a change to regress.ps1 touched: the Unit blocks whose text differs from the base, and whether anything else
# (outside the blocks, comments and blank lines aside) differs. $baseText $null (a new file) counts as Other.
function Get-RegressChange([string]$baseText, [string]$curText) {
  if (-not $baseText) { return [pscustomobject]@{ Units = @(); Other = $true; OtherWhy = 'no base version' } }
  $a = Get-RegressBlocks $baseText; $b = Get-RegressBlocks $curText
  $changedUnits = [System.Collections.Generic.List[string]]::new()
  foreach ($k in $b.Blocks.Keys) { if (-not $a.Blocks.Contains($k) -or ($a.Blocks[$k] -replace '\s+', ' ') -ne ($b.Blocks[$k] -replace '\s+', ' ')) { $changedUnits.Add($k) } }
  foreach ($k in $a.Blocks.Keys) { if (-not $b.Blocks.Contains($k)) { $changedUnits.Add("removed:$k") } }
  $restA = Get-RegressRest $a; $restB = Get-RegressRest $b
  # the generated rules-check units live in the loop and the $rulesBody block, which are outside the Unit blocks
  $other = $restA -ne $restB
  $why = ''
  if ($other) {
    $la = $restA -split "`n"; $lb = $restB -split "`n"
    $diff = @(Compare-Object $la $lb | Select-Object -First 1 | ForEach-Object { $_.InputObject.Trim() })
    $why = if ($diff) { $diff[0] } else { 'text moved' }
    if ($why.Length -gt 80) { $why = $why.Substring(0, 80) + '...' }
  }
  $removed = @($changedUnits | Where-Object { $_ -like 'removed:*' })
  [pscustomobject]@{ Units = @($changedUnits | Where-Object { $_ -notlike 'removed:*' }); Other = ($other -or $removed.Count -gt 0); OtherWhy = $(if ($removed.Count) { "unit removed: $($removed -join ', ')" } else { $why }) }
}
