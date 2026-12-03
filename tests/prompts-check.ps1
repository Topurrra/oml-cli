# prompts/: the three prompts a person pastes into an agent (FirstPrompt, ContinuePrompt, PromptAfterUpdate).
#   1. the folder holds exactly those three files and no copy is left in the repository root; each has a line `---` and text
#      below it, and is ASCII; ContinuePrompt is within its budget (900 tokens, +15%);
#   2. no stale links: nothing outside CHANGELOG.md names the old root paths, and every relative link in BENCHMARKS.md,
#      README.md, tests/bench/tasks/*.md and prompts/*.md resolves;
#   3. PromptAfterUpdate: its newest section is not older than this oml, each note there starts "Note: oml <that version>:",
#      step 1 holds no `oml 2.` literal, and the regex of step 1 matches the notes of every version (fixtures copied from real
#      memory records, and the records of a memory store when one is at hand: read only);
#   4. release.ps1 packs prompts/ and smoke-checks the three files and the agent sources in the zip.
# Reads files only; starts nothing. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
function Fail($m) { throw "prompts: $m" }
function Require($c, $m) { if (-not $c) { Fail $m } }
function Read-Lf([string]$path) { (Get-Content -Raw -LiteralPath $path -Encoding utf8).Replace("`r`n", "`n") }

# --- 1. The folder. ---
$folder = Join-Path $repo 'prompts'
Require (Test-Path $folder -PathType Container) 'prompts/ is missing'
$names = @(Get-ChildItem $folder -File | ForEach-Object Name | Sort-Object)
Require (($names -join ',') -eq 'ContinuePrompt.md,FirstPrompt.md,PromptAfterUpdate.md') "prompts/ holds: $($names -join ', ')"
Require (@(Get-ChildItem $folder -Directory).Count -eq 0) 'prompts/ has a subfolder'
foreach ($old in 'FirstPrompt.md', 'PromptAfterUpdate.md') { Require (-not (Test-Path (Join-Path $repo $old))) "$old is still in the repository root" }
foreach ($n in $names) {
  $text = Read-Lf (Join-Path $folder $n)
  Require ($text -notmatch '[^\x00-\x7F]') "prompts/$n has a non-ASCII character"
  $m = [regex]::Match($text, '(?m)^---\n([\s\S]*)$')
  Require ($m.Success -and $m.Groups[1].Value.Trim().Length -gt 200) "prompts/$n has no text below its line ---"
  $title = '(?m)^# ' + [regex]::Escape(($n -replace '\.md$', '')) + '$'
  Require ($text -match $title) "prompts/$n has no title"
}
$continue = Read-Lf (Join-Path $folder 'ContinuePrompt.md')
$tokens = [math]::Ceiling($continue.Length / 4)
Require ($tokens -le 900 * 1.15) "ContinuePrompt.md is $tokens tokens; budget 900 (+15%)"
foreach ($must in 'AGENTS.md', 'skill/rules.md', '"memory", "handoff"', 'oml memory recall', '--kind log --tags task', 'skill/architect.md', 'prompts/FirstPrompt.md', 'prompts/PromptAfterUpdate.md', 'Never run install, publish, references, pull, lifetime, server or studio') {
  Require ($continue.Contains($must)) "ContinuePrompt.md lacks: $must"
}
$first = Read-Lf (Join-Path $folder 'FirstPrompt.md')
Require ($first -match '--kind log --tags task' -and $first.Contains('prompts/ContinuePrompt.md')) 'FirstPrompt.md lacks the task record or the pointer to ContinuePrompt.md'
Require ($first -notmatch 'rule, severity, module, element and note') 'FirstPrompt.md teaches note as a field every finding has (module graph findings carry detail instead)'
Require ($first.Contains('architecture.html')) 'FirstPrompt.md writes architecture.html in step 4 but never says to delete it'
Write-Host "ok   prompts: exactly three files, none left in the root, ASCII, each with text below its line; ContinuePrompt $tokens tokens"

# --- 2. Links. ---
$skipDirs = '\\(\.git|bin|obj|tmp|node_modules|\.oml|\.codemode-work)\\'
$files = @(& git -C $repo ls-files --cached --others --exclude-standard 2>$null | Where-Object { $_ -match '\.(md|ps1|html|cs)$' -and $_ -ne 'CHANGELOG.md' -and $_ -ne 'tests/prompts-check.ps1' -and $_ -notmatch '^(src/bin|src/obj|tmp)/' })
Require ($files.Count -gt 50) "git ls-files gave $($files.Count) files"
$stale = '(?<!prompts/)(?<![\w.-])(FirstPrompt|PromptAfterUpdate)\.md'
foreach ($f in $files) {
  $full = Join-Path $repo $f
  if (-not (Test-Path $full -PathType Leaf)) { continue }
  $text = [regex]::Replace((Get-Content -Raw -LiteralPath $full -Encoding utf8), '\[([^\]]*)\]\(([^)]*)\)', '$2')   # a link counts by its target, not its text
  $m = [regex]::Match($text, $stale)
  Require (-not $m.Success) "$f names the old root path of $($m.Value): use prompts/$($m.Value)"
}
$linkFiles = @('BENCHMARKS.md', 'README.md') + @(Get-ChildItem (Join-Path $repo 'tests/bench/tasks') -Filter *.md | ForEach-Object { "tests/bench/tasks/$($_.Name)" }) + @($names | ForEach-Object { "prompts/$_" })
$links = 0
foreach ($f in $linkFiles) {
  $dir = Split-Path (Join-Path $repo $f) -Parent
  foreach ($m in [regex]::Matches((Get-Content -Raw -LiteralPath (Join-Path $repo $f) -Encoding utf8), '(?<!!)\[[^\]]*\]\(([^)\s]+)\)')) {
    $target = $m.Groups[1].Value
    if ($target -match '^(https?:|mailto:|#)') { continue }
    $path = ($target -split '#')[0]
    if (-not $path) { continue }
    $links++
    Require (Test-Path (Join-Path $dir $path)) "$f links to $target, which does not exist"
  }
}
Write-Host "ok   prompts links: nothing names the old root paths ($($files.Count) files read), $links relative links in $($linkFiles.Count) files resolve"

# --- 3. PromptAfterUpdate. ---
$after = Read-Lf (Join-Path $folder 'PromptAfterUpdate.md')
$version = [version][regex]::Match((Get-Content -Raw (Join-Path $repo 'src/Directory.Build.props')), '<Version>([\d.]+)</Version>').Groups[1].Value   # the version the build carries
$sections = @([regex]::Matches($after, '(?m)^## (\d+\.\d+\.\d+)\s*$') | ForEach-Object { [version]$_.Groups[1].Value })
Require ($sections.Count -ge 2) 'PromptAfterUpdate.md has fewer than two version sections'
Require ($sections[0] -ge $version) "the newest section ($($sections[0])) is older than this oml ($version)"
for ($i = 1; $i -lt $sections.Count; $i++) { Require ($sections[$i - 1] -gt $sections[$i]) 'the sections are not newest first' }
$parts = [regex]::Split($after, '(?m)^## (?=\d+\.\d+\.\d+\s*$)')
for ($i = 1; $i -lt $parts.Count; $i++) {
  $ver = ([regex]::Match($parts[$i], '^(\d+\.\d+\.\d+)')).Groups[1].Value
  $notes = [regex]::Matches($parts[$i], '(?m)^- (Note: [^\n]*)')
  Require ($notes.Count -gt 0) "section $ver has no notes"
  foreach ($n in $notes) { Require ($n.Groups[1].Value.StartsWith("Note: oml ${ver}:")) "a note of section $ver does not start with 'Note: oml ${ver}:': $($n.Groups[1].Value.Substring(0, 40))" }
}
$step1 = [regex]::Match($after, '(?s)\n1\. Run `oml version`.*?\n2\. ').Value
Require ($step1.Length -gt 100) 'step 1 not found'
Require ($step1 -notmatch 'oml 2\.') 'step 1 holds an `oml 2.` literal'
$regexes = @([regex]::Matches($step1, 're\.match\(r"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
Require ($regexes.Count -ge 1) 'step 1 holds no re.match pattern'
$should = 'oml 2.2.2: oml never cuts what it returns: every list comes back whole.', 'Note: oml 2.2.2: oml never cuts what it returns.',
          'Note: oml 3.0.0: a spec can be a .py file.', 'oml 3.0.0: a spec can be a .py file.', 'oml 10.12.1: a later version'
$should_not = 'a note about oml 2.2.2: not at the start', 'oml 2.2: no patch number', 'Remember: oml 3.0.0: lowercase prefix only'
foreach ($rx in $regexes) {
  foreach ($s in $should) { Require ([regex]::IsMatch($s, $rx)) "step 1 regex $rx does not match '$s'" }
  foreach ($s in $should_not) { Require (-not [regex]::IsMatch($s, $rx)) "step 1 regex $rx matches '$s'" }
}
# real memory records, read only: a store beside the repository or the one named by OML_PROMPT_CHECK_MEMORY
$stores = @($env:OML_PROMPT_CHECK_MEMORY, (Join-Path $repo '.oml/memory/memory.log')) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) }
$real = 0
foreach ($store in $stores) {
  foreach ($line in Get-Content -LiteralPath $store -Encoding utf8) {
    $r = $null; try { $r = $line | ConvertFrom-Json } catch { continue }
    $text = "$($r.text)"
    if ($text -match '^(Note: )?oml \d+\.\d+\.\d+:') { $real++; foreach ($rx in $regexes) { Require ([regex]::IsMatch($text, $rx)) "step 1 regex $rx misses the stored record: $($text.Substring(0, [math]::Min(60, $text.Length)))" } }
  }
}
Require ($after.Contains('oml agents status') -and $after.Contains('oml agents install --force') -and $after.Contains('oml skill refresh')) 'PromptAfterUpdate.md lacks step 2b (stale and edited agent files)'
Write-Host "ok   prompts update: newest section $($sections[0]) (oml $version), every note starts with its version, step 1 regex matches old and new notes ($real stored records read)"

# --- 4. release.ps1. ---
$release = Get-Content -Raw (Join-Path $repo 'release.ps1')
Require ($release -match "'CHANGELOG\.md',\s*'prompts'") 'release.ps1 does not pack prompts'
foreach ($p in 'prompts/FirstPrompt.md', 'prompts/PromptAfterUpdate.md', 'prompts/ContinuePrompt.md', 'skill/agents/_worker.md', 'skill/agents/oml-data.md', 'skill/agents/oml-logic.md', 'skill/agents/oml-ui.md', 'skill/agents/oml-review.md') {
  Require ($release.Contains("'$p'")) "release.ps1 does not smoke-check $p in the zip"
}
Write-Host 'ok   prompts release: release.ps1 packs prompts/ and checks the three prompts and the agent sources in the zip'
