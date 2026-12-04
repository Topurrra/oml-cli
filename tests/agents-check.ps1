# oml agents: the specialist agents (skill/agents/*.md) as files for each harness.
#   1. the sources: ASCII, size budgets (each role body 350 tokens, _worker.md 530, a rendered worker 880; +15%), frontmatter
#      keys, the gate line and the report contract in the writing workers, no write tool in oml-review; the brief story
#      (filled text, prose fallback, oml find not grep, Scratch wins, one folder, glossary) and each worker's spec keys;
#   2. oml agents install --agent all in a throwaway project: every file parses (YAML frontmatter; TOML for Codex), has the
#      marker with the right sha, the effort of its tier, no absolute path and no unknown key, and equals tests/agents-golden/
#      (the file without its marker line); a second install is byte-identical; --model lands only in its tier;
#   3. an edited file is kept by install, refresh and remove (and listed); an unmarked user file is never touched; --force
#      replaces an edited file; remove deletes only intact marked files;
#   4. status reports current, stale (an older marker), edited, unmarked and hooks missing; doctor warns;
#   5. oml skill refresh re-renders stale files, keeps edited ones and gives agents only to a harness that has them;
#   6. commands.agents off: install, status, refresh's render step and the gate on every route refuse with one message.
# Manual step, once per harness release (nothing here starts an agent): open each harness in a project with these files,
# confirm that the four agents load and that a Copilot file without model runs on the session's model (no Copilot display
# name is written until one is verified: skill/reference/harnesses.md), and write the date in skill/reference/harnesses.md.
# Uses the built exe and a temp folder only. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'agents'
try {
$repo = Split-Path $PSScriptRoot -Parent
function Fail($m) { throw "agents: $m" }
function Require($c, $m) { if (-not $c) { Fail $m } }
function Tokens([string]$text) { [math]::Ceiling($text.Replace("`r`n", "`n").Length / 4) }
function Call([string[]]$a) {
  $out = & $Oml @a 2>&1
  $text = ($out | ForEach-Object { "$_" }) -join "`n"
  $json = $null; try { $json = $text | ConvertFrom-Json } catch { }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $text; Json = $json }
}
function Fresh([string]$name) { $d = Join-Path $Tmp $name; if (Test-Path $d) { Remove-Item $d -Recurse -Force }; New-Item -ItemType Directory -Force $d | Out-Null; $d }
function Read-Lf([string]$path) { (Get-Content -Raw -LiteralPath $path -Encoding utf8).Replace("`r`n", "`n") }
function Sha([string]$text) { $b = [Text.Encoding]::UTF8.GetBytes($text.Replace("`r`n", "`n")); ([BitConverter]::ToString([Security.Cryptography.SHA256]::HashData($b)) -replace '-', '').ToLowerInvariant() }
function Strip-Marker([string]$text) {
  $m = [regex]::Match($text, '(?m)^(?:<!-- |# )oml-agent (\d+\.\d+\.\d+) role=([\w-]+) sha256=([0-9a-f]{64})[^\n]*\n')
  if (-not $m.Success) { return $null }
  [pscustomobject]@{ Version = $m.Groups[1].Value; Role = $m.Groups[2].Value; Sha = $m.Groups[3].Value; Rest = $text.Remove($m.Index, $m.Length) }
}

# --- 1. The sources. ---
$src = Join-Path $repo 'skill/agents'
$roles = 'oml-data', 'oml-logic', 'oml-ui', 'oml-review'
$writers = 'oml-data', 'oml-logic', 'oml-ui'
$worker = Read-Lf (Join-Path $src '_worker.md')
# 530 and 880 (from 500 and 850): the 2.4.0 Haiku runs' lines (expected Unused*, no inline batch JSON, find's No match, apply's next steps)
Require ((Tokens $worker) -le 530 * 1.15) "_worker.md is $(Tokens $worker) tokens; budget 530 (+15%)"
Require ($worker -notmatch '[^\x00-\x7F]') '_worker.md has a non-ASCII character'
Require ($worker -match 'Never: install, publish, references, pull, lifetime, server or studio') '_worker.md lacks the gate line'
Require ($worker -match 'Rules 3, 4, 7, 8' -and $worker -match 'never Name2 \(rule 4\)' -and $worker -match 'an existing name') '_worker.md lacks the rules line or the name-clash stop'
Require ($worker -match '"status":"done\|blocked\|failed"' -and $worker -match '## Report') '_worker.md lacks the report contract with status'
# the brief story (2.4.0 Haiku run): the brief is the filled text in the task, never a path; a prose task is filled in, blocked
# only on a named gap; oml find, never grep (a module is binary); describe only existing elements; memory recall only for a
# named store; the brief's Scratch wins; part and tries in one folder; a glossary line; no 3.0.0 in any agent text
Require ($worker -match 'filled worker-brief text in your task' -and $worker -notmatch 'skill/reference/worker-brief\.md' -and $worker -notmatch 'brief path') '_worker.md does not say the brief is the filled text in the task'
Require ($worker -match '0\. Prose task: fill those fields' -and $worker -notmatch 'Expected warnings: none' -and $worker -match 'name unnamed parameters after the entity, in doubts' -and $worker -match 'say exactly what in doubts') '_worker.md lacks the prose-task fallback'
# the second Haiku run: Unused* on the lane's own new elements is expected (a prose task once treated it as unexpected), a warning
# elsewhere is reported, never fixed; the Never line keeps elements outside the list; batch steps go in a file (inline JSON fails);
# find's No match hint means free; public only if the brief says so; apply's next steps go to notDone; the conductor copies
# Only the unused-element warnings of a new top-level element nothing calls yet are expected (review round 4): a blanket
# Unused* hid UnusedArgument (an input never passed on) and UnusedScreenData (an aggregate nothing binds), real logic gaps.
Require ($worker -match 'expected newWarnings: the brief''s, and UnusedUserAction/UnusedAction/UnusedEntity on a new element nothing calls yet; other Unused\*: real' -and $worker -notmatch 'Unused\* on your new elements' -and $worker -match 'elsewhere: report, never fix') '_worker.md: only UnusedUserAction, UnusedAction and UnusedEntity on a new element are expected, or a warning elsewhere is fixed'
Require ($worker -match 'Never: [^\n]*change elements outside your Elements list') '_worker.md: the Never line lacks elements outside the Elements list'
Require ($worker -match 'oml batch <steps file>`, no inline JSON' -and $worker -notmatch '\{"steps"') '_worker.md shows inline batch JSON'
Require ($worker -match 'hint No match: free' -and $worker -match 'default private' -and $worker -match "Apply's next steps go to notDone") '_worker.md: find''s No match, the private default or apply''s next steps'
Require ($worker -match "the conductor's copy; a prose task copies it in" -and $worker -notmatch 'copy it in if missing') '_worker.md: who copies the module'
Require ($worker -match 'oml find <Name> <scratch>/<M>\.oml' -and $worker -match 'never grep' -and $worker -notmatch 'grep the module') '_worker.md must check a name with oml find, never grep'
Require ($worker -match 'describe only existing elements') '_worker.md describes elements that do not exist yet'
Require ($worker -match '`oml memory recall` only if the brief names a store' -and $worker -notmatch 'if a memory store exists') '_worker.md runs memory recall without a named store'
Require ($worker -match "<scratch> = the brief's Scratch, else \.oml/work/") "_worker.md: the brief's Scratch does not win over .oml/work"
Require ($worker -match 'part\.json and your tries') '_worker.md: the part and the tries are not in the scratch folder'
Require ($worker -match 'validate = spec check ok and apply saved, no newErrors') '_worker.md lacks the glossary line'
$brief = Read-Lf (Join-Path $repo 'skill/reference/worker-brief.md'); $arch = Read-Lf (Join-Path $repo 'skill/architect.md')
Require ($brief -match 'UnusedUserAction, UnusedAction and UnusedEntity on a new element' -and $brief -match 'other Unused\* \(UnusedArgument, UnusedScreenData\) are real' -and $brief -notmatch 'is always expected') 'worker-brief.md: a blanket Unused* is expected again'
Require ($brief -match 'Never send the worker a path' -and $brief -match '<scratch>/part\.json' -and $brief -notmatch 'specs/<task>' -and $brief -match '"validate" means') 'worker-brief.md: the brief story, the part path or the glossary line'
Require ($arch -match 'never a path to it' -and $arch -match 'its part \(`part\.json`\)' -and $arch -notmatch 'specs/<task>') 'architect.md: the brief story or the part path'
foreach ($t in @($worker, $brief, $arch)) { Require ($t -notmatch '3\.0\.0') 'an agent text names 3.0.0' }
$parsed = @{}
foreach ($r in $roles) {
  $text = Read-Lf (Join-Path $src "$r.md")
  Require ($text -notmatch '[^\x00-\x7F]') "$r.md has a non-ASCII character"
  Require ($text -notmatch '3\.0\.0') "$r.md names 3.0.0"
  $m = [regex]::Match($text, '(?s)^---\n(.*?)\n---\n(.*)$')
  Require $m.Success "$r.md has no frontmatter"
  $fm = @{}; foreach ($line in $m.Groups[1].Value -split "`n") { if ($line -match '^([\w-]+):\s*(.*)$') { $fm[$Matches[1]] = $Matches[2] } }
  foreach ($k in 'name', 'description', 'tier', 'effort', 'tools') { Require ($fm.ContainsKey($k) -and $fm[$k]) "$r.md lacks the frontmatter key $k" }
  Require ($fm.name -eq $r) "$r.md name is $($fm.name)"
  Require ($fm.tier -in 'cheap', 'mid' -and $fm.effort -in 'low', 'medium') "$r.md tier/effort: $($fm.tier)/$($fm.effort)"
  $body = $m.Groups[2].Value
  Require ((Tokens $body) -le 350 * 1.15) "$r.md body is $(Tokens $body) tokens; budget 350 (+15%)"
  foreach ($s in 'Scope', 'Read', 'Must', 'Traps', 'Never') { Require ($body -match "(?m)^## $s\b") "$r.md has no section $s" }
  if ($r -in $writers) {
    Require ($fm.tools -match 'write') "$r has no write tool"
    if ($r -in 'oml-data', 'oml-ui') { Require ($body -match '\(rule 7\)' -and $body -match '\(rule 3\)') "$r.md Never lacks rule 3 or rule 7" }
    Require ($body -match '(?m)^## Recipes') "$r.md has no Recipes section"
    # the spec keys that hold the type names and defaults are named, and each one exists
    $keysLine = [regex]::Match($body, '(?m)^.*Spec keys:.*$').Value
    Require $keysLine "$r.md names no spec keys"
    $sk = @([regex]::Matches($keysLine.Substring($keysLine.IndexOf('Spec keys:')), '`([A-Za-z]+)`') | ForEach-Object { $_.Groups[1].Value })
    foreach ($k in @{ 'oml-data' = @('entities', 'serverActions'); 'oml-logic' = @('serverActions', 'restClients'); 'oml-ui' = @('screens', 'blocks') }[$r]) { Require ($sk -contains $k) "$r.md does not name the spec key $k" }
    if ($r -eq 'oml-data') {
      Require ($keysLine -match 'Email' -and $keysLine -match 'default is an expression') 'oml-data.md does not say where type names and defaults are'
      # describe and inspect show no length or default: the query that does (a Haiku run left a default unverified)
      Require ($body -match 'oml query <try> "Root \{ Entities \{ Name Attributes \{ Name Length IsMandatory DefaultValue \} \} \}"') 'oml-data.md lacks the query for lengths and defaults'
    }
    foreach ($k in $sk) { $s = Call 'spec', $k; Require ($s.Exit -eq 0 -and $s.Text.Length -ge 20) "$r.md names spec key $k, which oml spec does not know" }
    Require ((Tokens ($body + "`n`n" + $worker)) -le 880 * 1.15) "$r rendered body is over 880 tokens (+15%)"
    foreach ($recipe in [regex]::Matches((($body -split '(?m)^## Recipes')[1] -split '(?m)^## ')[0], '[a-z]+(?:-[a-z]+)+')) {
      if ($recipe.Value -in 'form-with-validation' -or (Test-Path (Join-Path $repo "skill/recipes/$($recipe.Value).jsonc"))) { continue }
      Fail "$r.md names recipe $($recipe.Value), which does not exist"
    }
  } else {
    Require ($fm.tools -notmatch 'write') 'oml-review has a write tool'
    Require ($body -match '"role":"oml-review"' -and $body -match '"status":"done\|blocked\|failed"') 'oml-review lacks its report line'
  }
  foreach ($t in [regex]::Matches($body, 'oml doc ([a-z-]+)')) { $d = Call 'doc', $t.Groups[1].Value; Require ($d.Exit -eq 0) "$r.md names oml doc $($t.Groups[1].Value), which fails" }
  $parsed[$r] = [pscustomobject]@{ Fm = $fm; Body = $body }
}
Write-Host "ok   agents sources: 4 roles within budget (bodies, _worker.md, rendered workers), keys, gate line, report contracts, oml-review has no write tool"

# --- 2. Install everywhere. ---
$allAgents = @{
  claude  = @{ Dir = '.claude/agents'; Ext = '.md';       Keys = 'name', 'description', 'model', 'effort', 'tools', 'disallowedTools' }
  copilot = @{ Dir = '.github/agents'; Ext = '.agent.md'; Keys = 'name', 'description', 'tools', 'model' }
  codex   = @{ Dir = '.codex/agents';  Ext = '.toml';     Keys = 'name', 'description', 'model_reasoning_effort', 'model', 'developer_instructions' }
  gemini  = @{ Dir = '.gemini/agents'; Ext = '.md';       Keys = 'name', 'description', 'tools', 'model', 'max_turns' }
  qwen    = @{ Dir = '.qwen/agents';   Ext = '.md';       Keys = 'name', 'description', 'tools', 'model' }
  cursor  = @{ Dir = '.cursor/agents'; Ext = '.md';       Keys = 'name', 'description', 'model', 'readonly' }
}
$p1 = Fresh 'p1'
$r = Call 'agents', 'install', '--agent', 'all', '--dir', $p1
Require ($r.Exit -eq 0 -and $r.Json.written -eq 20) "install --agent all: $($r.Text)"
Require (-not (Test-Path (Join-Path $p1 '.cursor'))) '--agent all wrote the cursor folder (cursor only by name)'
$r = Call 'agents', 'install', '--agent', 'cursor', '--dir', $p1
Require ($r.Exit -eq 0 -and $r.Json.written -eq 4) "install --agent cursor: $($r.Text)"
$golden = Join-Path $PSScriptRoot 'agents-golden'
$checked = 0
foreach ($h in $allAgents.Keys) {
  $spec = $allAgents[$h]
  foreach ($role in $roles) {
    $file = Join-Path $p1 ("$($spec.Dir)/$role$($spec.Ext)")
    Require (Test-Path $file) "$h/$role was not written"
    $text = Read-Lf $file
    $mk = Strip-Marker $text
    Require ($null -ne $mk) "$h/$role has no marker"
    Require ($mk.Role -eq $role) "$h/$role marker names $($mk.Role)"
    Require ($mk.Sha -eq (Sha $mk.Rest)) "$h/$role marker sha is wrong"
    # the marker is the first line (TOML) or right after the frontmatter (Markdown)
    if ($spec.Ext -eq '.toml') { Require ($text.StartsWith('# oml-agent ')) "$h/$role marker is not the first line" } else { Require ($text -match '(?s)^---\n.*?\n---\n<!-- oml-agent ') "$h/$role marker is not right after the frontmatter" }
    Require ($text -notmatch '[A-Za-z]:[\\/]' -and $text -notmatch '\\\\') "$h/$role holds a machine path"
    $head = if ($spec.Ext -eq '.toml') { ($mk.Rest -split "developer_instructions")[0] } else { [regex]::Match($mk.Rest, '(?s)^---\n(.*?)\n---\n').Groups[1].Value }
    $keys = @($head -split "`n" | Where-Object { $_ -match '^([\w-]+)\s*[:=]' } | ForEach-Object { $Matches[1] })
    foreach ($k in $keys) { Require ($k -in $spec.Keys) "$h/$role has the unknown key $k" }
    foreach ($k in 'name', 'description') { Require ($keys -contains $k) "$h/$role lacks $k" }
    Require ($head -match ('(?m)^name\s*[:=]\s*"?' + $role + '"?\s*$')) "$h/$role name"
    # effort follows the role's tier
    $effort = $parsed[$role].Fm.effort
    if ($h -in 'claude', 'codex') { Require ($head -match "(?m)^(?:effort|model_reasoning_effort)\s*[:=]\s*`"?$effort`"?\s*$") "$h/$role effort is not $effort" }
    # read-only review: no write tools anywhere it can be said
    if ($role -eq 'oml-review') {
      if ($h -eq 'claude') { Require ($head -match 'disallowedTools: Write, Edit' -and $head -notmatch '(?m)^tools:.*\bWrite\b') 'claude review is not read only' }
      if ($h -in 'gemini', 'qwen') { Require (([regex]::Match($head, '(?m)^tools:.*$').Value) -notmatch 'write_file|replace|edit')  "$h review has a write tool" }
      if ($h -eq 'copilot') { Require ($head -notmatch "'edit'") 'copilot review has edit' }
      if ($h -eq 'cursor') { Require ($head -match 'readonly: true') 'cursor review is not readonly' }
    } else {
      Require ($mk.Rest -match 'Never: install, publish, references, pull, lifetime, server or studio commands') "$h/$role lacks the worker block"
    }
    # the rendered body is within the 880-token budget for a worker
    if ($role -in $writers) { Require ((Tokens (($mk.Rest -split '(?m)^## Scope', 2)[1])) -le 880 * 1.15) "$h/$role rendered body is over 880 tokens" }
    # golden: the file without its marker line
    $goldFile = Join-Path $golden "$h--$role$($spec.Ext)"
    Require (Test-Path $goldFile) "no golden file $goldFile"
    Require ($mk.Rest -ceq (Read-Lf $goldFile)) "$h/$role differs from tests/agents-golden/$h--$role$($spec.Ext) (regenerate it when the change is intended)"
    $checked++
  }
}
# a verified id only where verified: claude has haiku, grok-style ids are never written by default
Require ((Read-Lf (Join-Path $p1 '.claude/agents/oml-data.md')) -match '(?m)^model: haiku$') 'claude cheap tier lacks model: haiku'
Require ((Read-Lf (Join-Path $p1 '.gemini/agents/oml-data.md')) -notmatch '(?m)^model:') 'gemini got a model id nobody verified'
Require ((Read-Lf (Join-Path $p1 '.codex/agents/oml-data.toml')) -notmatch '(?m)^model = ') 'codex got a model id nobody verified'
foreach ($role in $roles) { Require ((Read-Lf (Join-Path $p1 ".github/agents/$role.agent.md")) -notmatch '(?m)^model:') "copilot/$role got a model nobody verified (it must run on the session's model)" }
Require (($r.Json.notes -join ' ') -match "Copilot's included, runs on the session's model") "install notes do not say Copilot runs on the session's model: $($r.Text)"
# the config text says what an empty agents.models.* means: haiku for claude, the session's model everywhere else
$show = Call 'config', 'show', '--dir', $p1
$about = @{}; foreach ($s in @($show.Json.settings)) { $about[$s.key] = $s.about }
Require ($about['agents.models.claude.cheap'] -match 'empty: haiku, oml''s verified default\)') "config text for agents.models.claude.cheap: $($about['agents.models.claude.cheap'])"
foreach ($k in 'copilot.cheap', 'copilot.mid', 'gemini.mid', 'codex.cheap', 'cursor.mid') {
  Require ($about["agents.models.$k"] -match "empty: the harness's session model\)" -and $about["agents.models.$k"] -notmatch 'verified default') "config text for agents.models.${k}: $($about["agents.models.$k"])"
}
# a profile id for Copilot is still written, in Copilot's list form
$pc = Fresh 'pc'
New-Item -ItemType Directory -Force (Join-Path $pc '.oml') | Out-Null
Set-Content (Join-Path $pc '.oml/oml-config.json') '{ "agents": { "models.copilot.mid": "copilot-test-mid" } }' -Encoding utf8NoBOM
$null = Call 'agents', 'install', '--agent', 'copilot', '--dir', $pc
Require ((Read-Lf (Join-Path $pc '.github/agents/oml-logic.agent.md')) -match "(?m)^model: \['copilot-test-mid'\]$") 'agents.models.copilot.mid was not written for oml-logic'
Require ((Read-Lf (Join-Path $pc '.github/agents/oml-data.agent.md')) -notmatch '(?m)^model:') 'agents.models.copilot.mid reached a cheap-tier file'
# the result warns about missing hooks, names the commit rule and the Codex limit
$r = Call 'agents', 'install', '--agent', 'all', '--dir', $p1
Require ($r.Json.written -eq 0 -and @($r.Json.files | Where-Object result -ne 'unchanged').Count -eq 0) "a second install changed files: $($r.Text)"
Require (($r.Json.warnings -join ' ') -match 'run oml hooks install --agent claude' -and ($r.Json.warnings -join ' ') -match 'Qwen Code') "install does not warn about missing hooks: $($r.Text)"
Require (($r.Json.notes -join ' ') -match 'hold no machine path; commit them' -and ($r.Json.notes -join ' ') -match 'read-only review rests on oml hooks') "install notes: $($r.Text)"
# a second install gives byte-identical files
$before = @{}; foreach ($f in Get-ChildItem $p1 -Recurse -File) { $before[$f.FullName] = (Get-FileHash $f.FullName).Hash }
$null = Call 'agents', 'install', '--agent', 'all', '--dir', $p1
foreach ($f in Get-ChildItem $p1 -Recurse -File) { Require ($before[$f.FullName] -eq (Get-FileHash $f.FullName).Hash) "$($f.Name) changed on the second install" }
# --model lands only in files of its tier
$p2 = Fresh 'p2'
$r = Call 'agents', 'install', '--agent', 'claude', '--dir', $p2, '--model', 'cheap=test-cheap-1'
Require ($r.Exit -eq 0) "install --model: $($r.Text)"
foreach ($role in $roles) {
  $t = Read-Lf (Join-Path $p2 ".claude/agents/$role.md")
  $want = if ($parsed[$role].Fm.tier -eq 'cheap') { 'test-cheap-1' } else { 'haiku' }
  Require ($t -match "(?m)^model: ${want}$") "${role}: --model cheap=... gave $((($t -split "`n") | Where-Object { $_ -like 'model:*' }) -join '')"
}
$bad = Call 'agents', 'install', '--agent', 'claude', '--dir', $p2, '--model', 'cheap=bad;id'
Require ($bad.Exit -eq 2 -and $bad.Text -match 'may hold letters') "a bad model id was accepted: $($bad.Text)"
$bad = Call 'agents', 'install', '--agent', 'claude', '--dir', $p2, '--model', 'big=x'
Require ($bad.Exit -eq 2) '--model with an unknown tier was accepted'
# the profile key (only the person writes it) is read
$p3 = Fresh 'p3'
New-Item -ItemType Directory -Force (Join-Path $p3 '.oml') | Out-Null
Set-Content (Join-Path $p3 '.oml/oml-config.json') '{ "agents": { "models.gemini.mid": "gemini-test-mid" } }' -Encoding utf8NoBOM
$null = Call 'agents', 'install', '--agent', 'gemini', '--dir', $p3
Require ((Read-Lf (Join-Path $p3 '.gemini/agents/oml-logic.md')) -match '(?m)^model: gemini-test-mid$') 'agents.models.gemini.mid was not used for oml-logic'
Require ((Read-Lf (Join-Path $p3 '.gemini/agents/oml-data.md')) -notmatch '(?m)^model:') 'agents.models.gemini.mid reached a cheap-tier file'
# oml config set agents.models.* is refused from an agent route (no person at a terminal)
$refused = Call 'config', 'set', 'agents.models.gemini.cheap', 'x-test', '--dir', $p3
Require ($refused.Exit -eq 2 -and $refused.Text -match 'only the user sets it') "config set agents.models was not refused: $($refused.Text)"
Require ((Get-Content -Raw (Join-Path $p3 '.oml/oml-config.json')) -notmatch 'x-test') 'the refused config set wrote the file'
# no --agent: the harnesses whose folder exists; claude and copilot when none does
$p4 = Fresh 'p4'
$r = Call 'agents', 'install', '--dir', $p4
Require ((@($r.Json.files | ForEach-Object agent | Sort-Object -Unique) -join ',') -eq 'claude,copilot') "install without --agent in an empty folder: $($r.Text)"
$p5 = Fresh 'p5'; New-Item -ItemType Directory -Force (Join-Path $p5 '.codex') | Out-Null
$r = Call 'agents', 'install', '--dir', $p5
Require ((@($r.Json.files | ForEach-Object agent | Sort-Object -Unique) -join ',') -eq 'codex') "install without --agent where only .codex exists: $($r.Text)"
Write-Host "ok   agents install: $checked files (6 harnesses x 4 roles) parse, carry a correct marker, follow their tier, match the golden files; a second install is identical; --model and the profile key reach only their tier; Copilot gets no unverified model and the config text says so"

# --- 3. Edited and unmarked files. ---
$p6 = Fresh 'p6'
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p6
$ui = Join-Path $p6 '.claude/agents/oml-ui.md'
Add-Content $ui "`nteam note: use our brand colors" -Encoding utf8NoBOM
$own = Join-Path $p6 '.claude/agents/my-own.md'; Set-Content $own 'my agent' -Encoding utf8NoBOM
$mine = Join-Path $p6 '.claude/agents/oml-data.md'
$null = Call 'agents', 'remove', '--agent', 'claude', '--dir', $p6   # clean slate for the unmarked case below
Set-Content $mine 'my own oml-data, no marker' -Encoding utf8NoBOM
$r = Call 'agents', 'install', '--agent', 'claude', '--dir', $p6
$res = @{}; foreach ($f in $r.Json.files) { $res[$f.role] = $f.result }
Require ($res['oml-ui'] -eq 'kept-edited') "install replaced an edited file: $($r.Text)"
Require ($res['oml-data'] -eq 'kept-unmarked') "install touched an unmarked file: $($r.Text)"
Require ((Get-Content -Raw $mine).Trim() -eq 'my own oml-data, no marker') 'an unmarked file changed'
Require ((Get-Content -Raw $ui) -match 'team note') 'the edited file changed without --force'
$r = Call 'agents', 'install', '--agent', 'claude', '--dir', $p6, '--force'
$res = @{}; foreach ($f in $r.Json.files) { $res[$f.role] = $f.result }
Require ($res['oml-ui'] -eq 'replaced-edited' -and $res['oml-data'] -eq 'kept-unmarked') "--force: $($r.Text)"
Require ((Get-Content -Raw $ui) -notmatch 'team note') '--force did not replace the edited file'
Require ((Get-Content -Raw $mine).Trim() -eq 'my own oml-data, no marker') '--force touched an unmarked file'
Add-Content $ui "`nteam note again" -Encoding utf8NoBOM
$r = Call 'agents', 'remove', '--agent', 'claude', '--dir', $p6
$res = @{}; foreach ($f in $r.Json.files) { $res[$f.role] = $f.result }
Require ($res['oml-ui'] -eq 'kept-edited' -and $res['oml-data'] -eq 'kept-unmarked' -and $res['oml-logic'] -eq 'removed' -and $res['oml-review'] -eq 'removed') "remove: $($r.Text)"
Require ((Test-Path $ui) -and (Test-Path $own) -and (Test-Path $mine) -and -not (Test-Path (Join-Path $p6 '.claude/agents/oml-logic.md'))) 'remove deleted the wrong files'
Write-Host 'ok   agents edit rules: an edited file is kept (and replaced only with --force), an unmarked file is never touched, remove deletes only intact marked files'

# --- 4. Status and doctor. ---
$p7 = Fresh 'p7'
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p7
$null = Call 'agents', 'install', '--agent', 'codex', '--dir', $p7
# fake an older marker: same content, older version, a correct sha
$data = Join-Path $p7 '.claude/agents/oml-data.md'
$t = Read-Lf $data; $t = [regex]::Replace($t, 'oml-agent \d+\.\d+\.\d+ ', 'oml-agent 1.0.0 ')
[IO.File]::WriteAllText($data, $t, [Text.UTF8Encoding]::new($false))
$logic = Join-Path $p7 '.claude/agents/oml-logic.md'
[IO.File]::WriteAllText($logic, ((Read-Lf $logic) + "edit`n"), [Text.UTF8Encoding]::new($false))
$r = Call 'agents', 'status', '--dir', $p7
Require ($r.Exit -eq 0) "status: $($r.Text)"
$claude = $r.Json.agents | Where-Object agent -eq 'claude'
$st = @{}; foreach ($x in $claude.roles) { $st[$x.role] = $x.state }
Require ($st['oml-data'] -eq 'stale' -and $st['oml-logic'] -eq 'edited' -and $st['oml-ui'] -eq 'current' -and $st['oml-review'] -eq 'current') "status states: $($claude.roles | ConvertTo-Json -Compress)"
Require ($claude.hooks -eq $false -and ($r.Json.agents | Where-Object agent -eq 'qwen').roles[0].state -eq 'missing') 'status hooks / missing'
Require ($r.Json.stale -eq 1 -and $r.Json.edited -eq 1) "status counts: $($r.Text)"
$null = Call 'hooks', 'install', '--agent', 'claude', '--dir', $p7
$r = Call 'agents', 'status', '--dir', $p7
Require (($r.Json.agents | Where-Object agent -eq 'claude').hooks -eq $true) 'status does not see the installed hooks'
Push-Location $p7
try { $d = Call 'doctor' } finally { Pop-Location }
$agentChecks = @($d.Json.checks | Where-Object name -eq 'agents')
Require (($agentChecks.detail -join ' ') -match 'older than this oml' -and ($agentChecks.detail -join ' ') -match 'were edited' -and ($agentChecks.detail -join ' ') -match 'Codex has oml agents but no oml hooks') "doctor agent checks: $($agentChecks | ConvertTo-Json -Compress)"
Write-Host 'ok   agents status and doctor: current, stale (older marker), edited, missing, hooks present or missing'

# --- 5. oml skill refresh. ---
$p8 = Fresh 'p8'
New-Item -ItemType Directory -Force (Join-Path $p8 'skill') | Out-Null
Set-Content (Join-Path $p8 'skill/SKILL.md') 'old skill' -Encoding utf8NoBOM
Set-Content (Join-Path $p8 'skill/.oml-version') '1.0.0' -Encoding utf8NoBOM
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p8
$d1 = Join-Path $p8 '.claude/agents/oml-data.md'
$t = Read-Lf $d1; [IO.File]::WriteAllText($d1, [regex]::Replace($t, 'oml-agent \d+\.\d+\.\d+ ', 'oml-agent 1.0.0 '), [Text.UTF8Encoding]::new($false))
$l1 = Join-Path $p8 '.claude/agents/oml-logic.md'
[IO.File]::WriteAllText($l1, ((Read-Lf $l1) + "edit`n"), [Text.UTF8Encoding]::new($false))
$r = Call 'skill', 'refresh', '--dir', $p8
Require ($r.Exit -eq 0) "skill refresh: $($r.Text)"
$ag = @($r.Json.agents); $res = @{}; foreach ($f in $ag) { $res[$f.role] = $f.result }
Require ($res['oml-data'] -eq 'written' -and $res['oml-logic'] -eq 'kept-edited' -and $ag.Count -eq 2) "refresh agents: $($r.Json.agents | ConvertTo-Json -Compress)"
Require (($ag | Where-Object role -eq 'oml-logic').hint -match 'oml agents install --force') 'refresh does not say how to replace the edited file'
Require ((Strip-Marker (Read-Lf $d1)).Version -ne '1.0.0') 'refresh did not renew the marker'
Require (-not (Test-Path (Join-Path $p8 '.github/agents')) -and -not (Test-Path (Join-Path $p8 '.codex'))) 'refresh gave agents to a harness that had none'
Write-Host 'ok   agents refresh: stale files rendered again, an edited file kept and listed, no agents for a harness that had none'

# --- 6. commands.agents off. ---
$p9 = Fresh 'p9'
New-Item -ItemType Directory -Force (Join-Path $p9 '.oml'), (Join-Path $p9 'skill') | Out-Null
Set-Content (Join-Path $p9 'skill/SKILL.md') 'old skill' -Encoding utf8NoBOM
Set-Content (Join-Path $p9 'skill/.oml-version') '1.0.0' -Encoding utf8NoBOM
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p9
Set-Content (Join-Path $p9 '.oml/oml-config.json') '{ "commands": { "agents": false } }' -Encoding utf8NoBOM
$beforeHash = (Get-FileHash (Join-Path $p9 '.claude/agents/oml-data.md')).Hash
foreach ($a in @(@('agents', 'install', '--agent', 'claude', '--dir', $p9), @('agents', 'status', '--dir', $p9), @('agents', 'remove', '--dir', $p9), @('agents', 'install', '--agent', 'claude', '--dir', $p9, '--force'))) {
  $r = Call $a
  Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'commands.agents' -and $r.Json.error -match 'commands\.agents is off' -and $r.Json.next -match 'Only the user turns it on') "$($a -join ' ') was not refused: $($r.Text)"
}
Require ($beforeHash -eq (Get-FileHash (Join-Path $p9 '.claude/agents/oml-data.md')).Hash -and (Test-Path (Join-Path $p9 '.claude/agents/oml-ui.md'))) 'a refused command changed files'
# --no-profile never passes a gate
$r = Call 'agents', 'status', '--dir', $p9, '--no-profile'
Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'commands.agents') "--no-profile passed the gate: $($r.Text)"
# oml skill refresh: the skill is renewed, the render step is refused with the same message and no agent file changes
$t = Read-Lf (Join-Path $p9 '.claude/agents/oml-data.md'); [IO.File]::WriteAllText((Join-Path $p9 '.claude/agents/oml-data.md'), [regex]::Replace($t, 'oml-agent \d+\.\d+\.\d+ ', 'oml-agent 1.0.0 '), [Text.UTF8Encoding]::new($false))
$staleHash = (Get-FileHash (Join-Path $p9 '.claude/agents/oml-data.md')).Hash
$r = Call 'skill', 'refresh', '--dir', $p9
Require ($r.Exit -eq 0 -and $r.Json.agents.setting -eq 'commands.agents' -and $r.Json.agents.refused -match 'commands\.agents is off') "refresh with commands.agents off: $($r.Text)"
Require ($staleHash -eq (Get-FileHash (Join-Path $p9 '.claude/agents/oml-data.md')).Hash) 'refresh rendered an agent file with commands.agents off'
Write-Host 'ok   agents gate: commands.agents off refuses install, status, remove, --force, --no-profile and the render step of skill refresh, and changes no file'
} finally { Remove-TestWorkFolder $Tmp }
