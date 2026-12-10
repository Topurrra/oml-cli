# The Spec Kit extension in speckit/: extension.yml has its keys, every command and hook points at a real file, command ids are
# speckit.oml.<name>, every `oml ...` the Markdown names exists in oml help --all, each file is within its token budget, and the
# release and test packages copy the folder. No Spec Kit install and no network: the manifest is read as text.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$repo = Split-Path $PSScriptRoot -Parent
$ext = Join-Path $repo 'speckit'

function Fail($m) { throw "speckit: $m" }
function Tokens([string]$path) { [math]::Ceiling((Get-Content -Raw $path).Replace("`r`n", "`n").Length / 4) } # chars / 4, the same on LF and CRLF

# 1. extension.yml has the required keys
$manifestPath = Join-Path $ext 'extension.yml'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { Fail 'speckit/extension.yml is missing' }
$yml = (Get-Content -Raw $manifestPath).Replace("`r`n", "`n")
if ($yml -notmatch '(?m)^schema_version: "1\.0"\s*$') { Fail 'schema_version "1.0" is missing' }
foreach ($top in 'extension', 'requires', 'provides', 'hooks') { if ($yml -notmatch "(?m)^${top}:\s*$") { Fail "top-level key $top is missing" } }
foreach ($key in 'id', 'name', 'version', 'description') { if ($yml -notmatch "(?m)^  ${key}: \S") { Fail "extension.$key is missing" } }
if ($yml -notmatch '(?m)^  id: oml\s*$') { Fail 'extension.id is not oml' }
if ($yml -notmatch '(?m)^  id: [a-z0-9-]+\s*$') { Fail 'extension.id does not match ^[a-z0-9-]+$' }
if ($yml -notmatch '(?m)^  speckit_version: \S') { Fail 'requires.speckit_version is missing' }
if ($yml -notmatch '(?m)^    - name: oml\s*\n      required: true') { Fail 'requires.tools does not name oml as required' }
$version = ((& $Oml version) | ConvertFrom-Json).oml
if ($yml -notmatch "(?m)^  version: `"$([regex]::Escape($version))`"") { Fail "extension.version is not oml's version $version" }

# 2. provides.commands: ids, files, both ways
$commands = @([regex]::Matches($yml, '(?m)^    - name: (speckit\.[^\s]+)\n      file: (\S+)') | ForEach-Object { [pscustomobject]@{ Name = $_.Groups[1].Value; File = $_.Groups[2].Value } })
if ($commands.Count -ne 5) { Fail "provides.commands lists $($commands.Count) commands, expected 5" }
foreach ($c in $commands) {
  if ($c.Name -notmatch '^speckit\.oml\.[a-z0-9-]+$') { Fail "command id $($c.Name) is not speckit.oml.<name>" }
  if ($c.File -match '^/|\.\.|^[A-Za-z]:') { Fail "command file $($c.File) is not relative to the extension" }
  if (-not (Test-Path -LiteralPath (Join-Path $ext $c.File) -PathType Leaf)) { Fail "$($c.Name): $($c.File) is missing" }
}
$named = @($commands | ForEach-Object { $_.File.Replace('/', '\') })
foreach ($f in Get-ChildItem -LiteralPath (Join-Path $ext 'commands') -File) {
  if ("commands\$($f.Name)" -notin $named) { Fail "commands/$($f.Name) is not named in provides.commands" }
}

# 3. hooks: known events, commands that are provided, ground and verify mandatory
$events = 'specify', 'plan', 'tasks', 'implement', 'analyze', 'checklist', 'clarify', 'constitution'
$hooks = @([regex]::Matches($yml, '(?m)^  ((?:before|after)_[a-z_]+):\n    command: (\S+)\n    optional: (true|false)') | ForEach-Object { [pscustomobject]@{ Event = $_.Groups[1].Value; Command = $_.Groups[2].Value; Optional = $_.Groups[3].Value } })
if ($hooks.Count -ne 5) { Fail "hooks lists $($hooks.Count) hooks, expected 5" }
foreach ($h in $hooks) {
  if (($h.Event -replace '^(before|after)_', '') -notin $events) { Fail "hook event $($h.Event) is not a Spec Kit event" }
  if ($h.Command -notin @($commands | ForEach-Object { $_.Name })) { Fail "hook $($h.Event) names $($h.Command), which provides.commands lacks" }
  if ($h.Optional -eq 'true' -and $yml -notmatch "(?s)$($h.Event):\n    command: $([regex]::Escape($h.Command))\n    optional: true\n    prompt: ") { Fail "optional hook $($h.Event) has no prompt" }
}
foreach ($c in $commands) { if ($c.Name -notin @($hooks | ForEach-Object { $_.Command })) { Fail "$($c.Name) has no hook" } }
foreach ($pair in @(@('speckit.oml.ground', 'before_plan'), @('speckit.oml.verify', 'after_implement'))) {
  $h = $hooks | Where-Object { $_.Command -eq $pair[0] }
  if (-not $h -or $h.Event -ne $pair[1] -or $h.Optional -ne 'false') { Fail "$($pair[0]) must be the mandatory $($pair[1]) hook" }
}

# 4. command files: frontmatter, token budget (600), plain ASCII, no emphasis in capitals
$helpAll = (& $Oml help --all 2>&1 | ForEach-Object { "$_" }) -join "`n"
if ($helpAll -notmatch '(?m)^oml apply ') { Fail 'oml help --all did not print the usage' }
$helpLines = @($helpAll -split "`n")
$md = @(Get-ChildItem -LiteralPath $ext -Recurse -File -Filter *.md)
foreach ($f in $md) {
  $text = (Get-Content -Raw $f.FullName).Replace("`r`n", "`n")
  $rel = $f.FullName.Substring($ext.Length + 1)
  if ($text -match '[^\x00-\x7F]') { Fail "$rel has a non-ASCII character" }
  if ($f.Directory.Name -eq 'commands') {
    if ($text -notmatch '\A---\ndescription: \S[^\n]*\n---\n') { Fail "$rel has no frontmatter with a description" }
    if ($text -notmatch '\$ARGUMENTS') { Fail "$rel does not use `$ARGUMENTS" }
    if ((Tokens $f.FullName) -gt 600) { Fail "$rel is $(Tokens $f.FullName) tokens; budget 600" }
    if ($text -match '(?i)verify (it )?again|double-check|(?-i:\b(NEVER|ALWAYS|MUST|IMPORTANT)\b)') { Fail "$rel has capitals for emphasis or a verify-again step" }
  }
  # 5. every `oml ...` span names a command, a sub word and flags that oml help --all has
  foreach ($m in [regex]::Matches($text, '`(oml [^`]+)`')) {
    $span = $m.Groups[1].Value
    $words = $span -split '\s+'
    $first = $words[1]
    if ($first -notmatch '^[a-z][a-z-]*$') { Fail "$rel`: '$span' has no command word" }
    $own = @($helpLines | Where-Object { $_ -like "oml $first *" -or $_ -eq "oml $first" })
    if (-not $own) { Fail "$rel`: 'oml $first' is not in oml help --all" }
    $ownText = $own -join "`n"
    foreach ($w in $words[2..($words.Count - 1)]) {
      if ($w -notmatch '^[a-z][a-z-]*$') { break }
      if ($ownText -notmatch "(?<![A-Za-z-])$([regex]::Escape($w))(?![A-Za-z-])") { Fail "$rel`: '$span': '$w' is not part of 'oml $first' in oml help --all" }
    }
    foreach ($flag in [regex]::Matches($span, '--[a-z][a-z-]*') | ForEach-Object { $_.Value }) {
      if ($helpAll -notmatch "(?<![A-Za-z-])$([regex]::Escape($flag))(?![A-Za-z-])") { Fail "$rel`: '$span': $flag is not in oml help --all" }
    }
  }
}
$readme = (Get-Content -LiteralPath (Join-Path $ext 'README.md')).Count
if ($readme -gt 40) { Fail "README.md has $readme lines; at most 40" }

# 6. the naming: oml's JSON files are "oml change files"; the extension texts never call them a spec
foreach ($f in $md) {
  $text = Get-Content -Raw $f.FullName
  if ($text -match '(?i)oml spec file|oml specs\b|spec file') { Fail "$($f.Name) calls an oml change file a spec; Spec Kit owns that word" }
}

# 7. the packages copy the folder
foreach ($script in 'release.ps1', 'tools/pack-test.ps1') {
  $s = Get-Content -Raw (Join-Path $repo $script)
  if ($s -notmatch "'prompts', 'speckit'\)\) \{") { Fail "$script does not copy speckit/ into the package" }
  if ($s -notmatch "'speckit/extension\.yml'") { Fail "$script does not require speckit/extension.yml in the package" }
}

# 8. the install line is documented
$doc = (& $Oml doc harnesses 2>&1 | ForEach-Object { "$_" }) -join "`n"
if ($doc -notmatch 'specify extension add --dev <oml folder>/speckit') { Fail 'oml doc harnesses has no Spec Kit install line' }

Write-Host "ok   speckit: manifest, $($commands.Count) commands, $($hooks.Count) hooks, $($md.Count) Markdown files; oml commands exist; token budgets; packages copy the folder; install line in oml doc harnesses"
