# prompts/: the four prompts a person pastes into an agent (FirstPrompt, PromptAfterUpdate, ContinuePrompt, CompactPrompt).
#   1. the folder holds exactly those three files and no copy is left in the repository root; each has a line `---` and
#      text below it, and is ASCII; the task records wait for 3.0.0 (unmeasured): no prompt, AGENTS.md or release.ps1
#      names them;
#   2. no stale links: nothing outside CHANGELOG.md names the old root paths, and every relative link in docs/BENCHMARKS.md,
#      README.md, tests/bench/tasks/*.md and prompts/*.md resolves;
#   3. PromptAfterUpdate: its newest section is not older than this oml, each note there starts "Note: oml <that version>:",
#      step 1 holds no `oml 2.` literal, and the regex of step 1 matches the notes of every version (fixtures copied from real
#      memory records, and the records of a memory store when one is at hand: read only); the 2.4.0 section tells what
#      2.2.2 users lose (map rebuild, check --flat and that 2.2.2 refuses it, oml.write for file output, the approval pin),
#      the crash note names exit code 4, every 2.4.0 note fits one memory record (300 bytes), and step 2b is gone;
#   4. release.ps1 packs prompts/ and smoke-checks the two files and the agent sources in the zip.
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
Require (($names -join ',') -eq 'CompactPrompt.md,ContinuePrompt.md,FirstPrompt.md,PromptAfterUpdate.md') "prompts/ holds: $($names -join ', ')"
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
# The task record per task is 3.0.0 work, not measured on 2.4.0: nothing that ships names it. ContinuePrompt.md is the
# third prompt (the dashboard's Ready prompts list the three).
foreach ($f in @($names | ForEach-Object { "prompts/$_" }) + 'skill/AGENTS.md', 'release.ps1') {
  $text = Read-Lf (Join-Path $repo $f)
  Require ($text -notmatch '--tags task|## Memory and sessions') "$f names the task record (it waits for 3.0.0)"
}
$first = Read-Lf (Join-Path $folder 'FirstPrompt.md')
Require ($first -notmatch 'rule, severity, module, element and note') 'FirstPrompt.md teaches note as a field every finding has (module graph findings carry detail instead)'
Require ($first.Contains('architecture.html')) 'FirstPrompt.md writes architecture.html in step 4 but never says to delete it'
Write-Host 'ok   prompts: exactly three files, none left in the root, ASCII, each with text below its line; no task record'

# --- 2. Links. ---
$skipDirs = '\\(\.git|bin|obj|tmp|node_modules|\.oml|\.codemode-work)\\'
$files = @(& git -C $repo ls-files --cached --others --exclude-standard 2>$null | Where-Object { $_ -match '\.(md|ps1|html|cs)$' -and $_ -ne 'CHANGELOG.md' -and $_ -ne 'tests/prompts-check.ps1' -and $_ -notmatch '^(src/bin|src/obj|tmp)/' })
Require ($files.Count -gt 50) "git ls-files gave $($files.Count) files"
$stale = '(?<!prompts/)(?<![\w.-])(FirstPrompt|PromptAfterUpdate)\.md'
foreach ($f in $files) {
  $full = Join-Path $repo $f
  if (-not (Test-Path $full -PathType Leaf)) { continue }
  $raw = Get-Content -Raw -LiteralPath $full -Encoding utf8
  if ($null -eq $raw) { continue }   # an empty file (a test page such as tests/fixtures/e2e/assets/empty.html) names nothing
  $text = [regex]::Replace($raw, '\[([^\]]*)\]\(([^)]*)\)', '$2')   # a link counts by its target, not its text
  $m = [regex]::Match($text, $stale)
  Require (-not $m.Success) "$f names the old root path of $($m.Value): use prompts/$($m.Value)"
}
$linkFiles = @('docs/BENCHMARKS.md', 'README.md') + @(Get-ChildItem (Join-Path $repo 'tests/bench/tasks') -Filter *.md | ForEach-Object { "tests/bench/tasks/$($_.Name)" }) + @($names | ForEach-Object { "prompts/$_" })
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
Require ($after.Contains('oml project refresh') -and $after -notmatch '(?m)^2b\.' -and -not $after.Contains('oml agents status')) 'PromptAfterUpdate.md still has step 2b (agent files), or lacks oml project refresh'
# What 2.2.2 users lose or must do once, in the 2.4.0 section (and the map rebuild in the text for people too).
$s240 = [regex]::Match($after, '(?s)\n## 2\.4\.0\n(.*?)(\n## |$)').Groups[1].Value
foreach ($must in 'oml map build', 'schema 5', 'team together', '--flat', '`oml.write`', 'architecture', 'openapi', 'approval.require_terminal false', 'code.requireTerminal') {
  Require ($s240.Contains($must)) "the 2.4.0 section of PromptAfterUpdate.md lacks: $must"
}
# The crash note names its exit code (scripts branch on 1 and 2), and the --flat note says 2.2.2 refuses --flat (a shared
# script breaks on a 2.2.2 seat or CI). Each note is one oml memory record: 300 bytes at most once its lines are joined.
Require ($s240 -match 'crash[^`]*?exit code 4') 'the 2.4.0 crash note does not name exit code 4'
Require ($s240 -match '2\.2\.2 refuses `--flat`') 'the 2.4.0 --flat note does not say that 2.2.2 refuses --flat'
foreach ($note in [regex]::Matches($s240, '(?s)- Note: (.*?)(?=\n- |\s*$)')) {
  $text = ($note.Groups[1].Value -split '\r?\n' | ForEach-Object { $_.Trim() }) -join ' '
  Require ([Text.Encoding]::UTF8.GetByteCount($text) -le 300) "a 2.4.0 note is over 300 bytes, too long for one memory record: $text"
}
Require ($after.Substring(0, $after.IndexOf("`n---`n")).Contains('oml map build')) 'PromptAfterUpdate.md does not tell the person to rebuild an older map once'
Write-Host "ok   prompts update: newest section $($sections[0]) (oml $version), every note starts with its version, step 1 regex matches old and new notes ($real stored records read)"

# --- 4. release.ps1. ---
$release = Get-Content -Raw (Join-Path $repo 'release.ps1')
Require ($release -match "'CHANGELOG\.md',\s*'prompts'") 'release.ps1 does not pack prompts'
foreach ($p in 'prompts/FirstPrompt.md', 'prompts/PromptAfterUpdate.md', 'skill/agents/oml-review.md', 'skill/domain/oml-data/SKILL.md', 'skill/domain/oml-logic/SKILL.md', 'skill/domain/oml-ui/SKILL.md') {
  Require ($release.Contains("'$p'")) "release.ps1 does not smoke-check $p in the zip"
}
Write-Host 'ok   prompts release: release.ps1 packs prompts/ and checks the two prompts and the agent sources in the zip'
