# oml agents: the review agent (skill/agents/oml-review.md) as files for each harness. The lane agents oml-data, oml-logic and
# oml-ui are skills now (skill/domain); their old files are reported as retired.
#   1. the source: ASCII, size budget (body 350 tokens, +15%), frontmatter keys, the report contract, no write tool in oml-review;
#      the brief story of worker-brief.md and architect.md; no lane agent source and no common worker block is left;
#   2. oml agents install --agent all in a throwaway project: every file parses (YAML frontmatter; TOML for Codex), has the
#      marker with the right sha, the effort of its tier, no absolute path and no unknown key, and equals tests/agents-golden/
#      (the file without its marker line); a second install is byte-identical; --model lands only in its tier;
#   3. an edited file is kept by install, refresh and remove (and listed); an unmarked user file is never touched; --force
#      replaces an edited file; remove deletes only intact marked files;
#   4. status reports current, stale (an older marker), edited, unmarked and hooks missing; doctor warns;
#   5. oml project refresh re-renders stale files, keeps edited ones and gives agents only to a harness that has them;
#   6. commands.agents off: install, status, remove, refresh's render step and the gate on every route refuse with one message;
#   7. retired lane agents: status, install and doctor report an old marked file with the exact remove command, only
#      `oml agents remove --retired` (or remove) deletes it, an edited or unmarked one stays, nothing else is touched.
# Manual step, once per harness release (nothing here starts an agent): open each harness in a project with these files,
# confirm that the agent loads and that a Copilot file without model runs on the session's model (no Copilot display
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
function Write-Utf8([string]$path, [string]$text) { New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null; [IO.File]::WriteAllText($path, $text, [Text.UTF8Encoding]::new($false)) }
# A lane agent file as an older oml wrote it: frontmatter, the marker with a correct sha, a body.
function Write-OldLane([string]$path, [string]$role, [switch]$Edited) {
  $head = "---`nname: $role`ndescription: `"old lane agent`"`n---`n"; $body = "old body`n"
  $marker = "<!-- oml-agent 2.7.0 role=$role sha256=$(Sha ($head + $body)); oml agents install rewrites this file -->`n"
  Write-Utf8 $path ($head + $marker + $body + $(if ($Edited) { "my team note`n" } else { '' }))
}

# --- 1. The source. ---
$src = Join-Path $repo 'skill/agents'
$roles = 'oml-review'
Require (-not (Test-Path (Join-Path $src '_worker.md'))) 'skill/agents/_worker.md is still there: only oml-review is an agent'
foreach ($gone in 'oml-data', 'oml-logic', 'oml-ui') { Require (-not (Test-Path (Join-Path $src "$gone.md"))) "skill/agents/$gone.md is still there: $gone is a skill (skill/domain)" }
Require ((@(Get-ChildItem $src -File | ForEach-Object Name) -join ',') -eq 'oml-review.md') 'skill/agents holds more than oml-review.md'
# the brief story of the files the main agent still reads (worker-brief.md, architect.md); no 3.0.0 in any agent text
$brief = Read-Lf (Join-Path $repo 'skill/reference/worker-brief.md'); $arch = Read-Lf (Join-Path $repo 'skill/architect.md')
Require ($brief -match 'UnusedUserAction, UnusedAction and UnusedEntity on a new element' -and $brief -match 'other Unused\* \(UnusedArgument, UnusedScreenData\) are real' -and $brief -notmatch 'is always expected') 'worker-brief.md: a blanket Unused* is expected again'
Require ($brief -match 'Never send the worker a path' -and $brief -match '<scratch>/part\.json' -and $brief -notmatch 'specs/<task>' -and $brief -match '"validate" means') 'worker-brief.md: the brief story, the part path or the glossary line'
Require ($arch -match 'never a path to it' -and $arch -match 'its part \(`part\.json`\)' -and $arch -notmatch 'specs/<task>') 'architect.md: the brief story or the part path'
foreach ($t in @($brief, $arch)) { Require ($t -notmatch '3\.0\.0') 'an agent text names 3.0.0' }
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
  Require ($fm.tools -notmatch 'write') 'oml-review has a write tool'
  Require ($body -match '"role":"oml-review"' -and $body -match '"status":"done\|blocked\|failed"') 'oml-review lacks its report line'
  foreach ($t in [regex]::Matches($body, 'oml doc ([a-z-]+)')) { $d = Call 'doc', $t.Groups[1].Value; Require ($d.Exit -eq 0) "$r.md names oml doc $($t.Groups[1].Value), which fails" }
  $parsed[$r] = [pscustomobject]@{ Fm = $fm; Body = $body }
}
Write-Host "ok   agents source: oml-review within budget, keys, report contract, no write tool; no lane agent source or worker block is left"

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
Require ($r.Exit -eq 0 -and $r.Json.written -eq 5) "install --agent all: $($r.Text)"
Require (-not (Test-Path (Join-Path $p1 '.cursor'))) '--agent all wrote the cursor folder (cursor only by name)'
foreach ($gone in 'oml-data', 'oml-logic', 'oml-ui') { Require (@(Get-ChildItem $p1 -Recurse -File | Where-Object { $_.Name -like "$gone.*" }).Count -eq 0) "install wrote a file for the retired agent $gone" }
Require ($null -eq $r.Json.retired -and $r.Json.next -match 'loads oml-data, oml-logic or oml-ui as skills') "install next: $($r.Text)"
$r = Call 'agents', 'install', '--agent', 'cursor', '--dir', $p1
Require ($r.Exit -eq 0 -and $r.Json.written -eq 1) "install --agent cursor: $($r.Text)"
$golden = Join-Path $PSScriptRoot 'agents-golden'
Require ((@(Get-ChildItem $golden -File).Count) -eq 6) 'tests/agents-golden holds files other than the six oml-review ones'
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
    if ($h -eq 'claude') { Require ($head -match 'disallowedTools: Write, Edit' -and $head -notmatch '(?m)^tools:.*\bWrite\b') 'claude review is not read only' }
    if ($h -in 'gemini', 'qwen') { Require (([regex]::Match($head, '(?m)^tools:.*$').Value) -notmatch 'write_file|replace|edit')  "$h review has a write tool" }
    if ($h -eq 'copilot') { Require ($head -notmatch "'edit'") 'copilot review has edit' }
    if ($h -eq 'cursor') { Require ($head -match 'readonly: true') 'cursor review is not readonly' }
    # golden: the file without its marker line
    $goldFile = Join-Path $golden "$h--$role$($spec.Ext)"
    Require (Test-Path $goldFile) "no golden file $goldFile"
    Require ($mk.Rest -ceq (Read-Lf $goldFile)) "$h/$role differs from tests/agents-golden/$h--$role$($spec.Ext) (regenerate it when the change is intended)"
    $checked++
  }
}
# a verified id only where verified: claude has haiku, grok-style ids are never written by default
Require ((Read-Lf (Join-Path $p1 '.claude/agents/oml-review.md')) -match '(?m)^model: haiku$') 'claude lacks model: haiku'
Require ((Read-Lf (Join-Path $p1 '.gemini/agents/oml-review.md')) -notmatch '(?m)^model:') 'gemini got a model id nobody verified'
Require ((Read-Lf (Join-Path $p1 '.codex/agents/oml-review.toml')) -notmatch '(?m)^model = ') 'codex got a model id nobody verified'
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
Require ((Read-Lf (Join-Path $pc '.github/agents/oml-review.agent.md')) -match "(?m)^model: \['copilot-test-mid'\]$") 'agents.models.copilot.mid was not written for oml-review'
# the result warns about missing hooks, names the commit rule and the Codex limit
$r = Call 'agents', 'install', '--agent', 'all', '--dir', $p1
Require ($r.Json.written -eq 0 -and @($r.Json.files | Where-Object result -ne 'unchanged').Count -eq 0) "a second install changed files: $($r.Text)"
Require (($r.Json.warnings -join ' ') -match 'run oml hooks install --agent claude' -and ($r.Json.warnings -join ' ') -match 'Qwen Code') "install does not warn about missing hooks: $($r.Text)"
Require (($r.Json.notes -join ' ') -match 'hold no machine path; commit them' -and ($r.Json.notes -join ' ') -match 'read-only review rests on oml hooks') "install notes: $($r.Text)"
# a second install gives byte-identical files
$before = @{}; foreach ($f in Get-ChildItem $p1 -Recurse -File) { $before[$f.FullName] = (Get-FileHash $f.FullName).Hash }
$null = Call 'agents', 'install', '--agent', 'all', '--dir', $p1
foreach ($f in Get-ChildItem $p1 -Recurse -File) { Require ($before[$f.FullName] -eq (Get-FileHash $f.FullName).Hash) "$($f.Name) changed on the second install" }
# --model lands only in files of its tier (oml-review is mid)
$p2 = Fresh 'p2'
$r = Call 'agents', 'install', '--agent', 'claude', '--dir', $p2, '--model', 'cheap=test-cheap-1'
Require ($r.Exit -eq 0 -and (Read-Lf (Join-Path $p2 '.claude/agents/oml-review.md')) -match '(?m)^model: haiku$') "install --model cheap reached the mid tier: $($r.Text)"
$r = Call 'agents', 'install', '--agent', 'claude', '--dir', $p2, '--model', 'mid=test-mid-1'
Require ($r.Exit -eq 0 -and (Read-Lf (Join-Path $p2 '.claude/agents/oml-review.md')) -match '(?m)^model: test-mid-1$') "install --model mid: $($r.Text)"
$bad = Call 'agents', 'install', '--agent', 'claude', '--dir', $p2, '--model', 'cheap=bad;id'
Require ($bad.Exit -eq 2 -and $bad.Text -match 'may hold letters') "a bad model id was accepted: $($bad.Text)"
$bad = Call 'agents', 'install', '--agent', 'claude', '--dir', $p2, '--model', 'big=x'
Require ($bad.Exit -eq 2) '--model with an unknown tier was accepted'
# the profile key (only the person writes it) is read
$p3 = Fresh 'p3'
New-Item -ItemType Directory -Force (Join-Path $p3 '.oml') | Out-Null
Set-Content (Join-Path $p3 '.oml/oml-config.json') '{ "agents": { "models.gemini.mid": "gemini-test-mid" } }' -Encoding utf8NoBOM
$null = Call 'agents', 'install', '--agent', 'gemini', '--dir', $p3
Require ((Read-Lf (Join-Path $p3 '.gemini/agents/oml-review.md')) -match '(?m)^model: gemini-test-mid$') 'agents.models.gemini.mid was not used for oml-review'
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
Write-Host "ok   agents install: $checked files (6 harnesses x 1 role) parse, carry a correct marker, follow their tier, match the golden files; a second install is identical; --model and the profile key reach only their tier; Copilot gets no unverified model and the config text says so"

# --- 3. Edited and unmarked files. ---
$p6 = Fresh 'p6'
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p6
$rev = Join-Path $p6 '.claude/agents/oml-review.md'
Add-Content $rev "`nteam note: use our brand colors" -Encoding utf8NoBOM
$own = Join-Path $p6 '.claude/agents/my-own.md'; Set-Content $own 'my agent' -Encoding utf8NoBOM
$r = Call 'agents', 'install', '--agent', 'claude', '--dir', $p6
Require ($r.Json.files[0].result -eq 'kept-edited') "install replaced an edited file: $($r.Text)"
Require ((Get-Content -Raw $rev) -match 'team note') 'the edited file changed without --force'
$r = Call 'agents', 'install', '--agent', 'claude', '--dir', $p6, '--force'
Require ($r.Json.files[0].result -eq 'replaced-edited') "--force: $($r.Text)"
Require ((Get-Content -Raw $rev) -notmatch 'team note') '--force did not replace the edited file'
Add-Content $rev "`nteam note again" -Encoding utf8NoBOM
$r = Call 'agents', 'remove', '--agent', 'claude', '--dir', $p6
Require ($r.Json.files[0].result -eq 'kept-edited' -and $r.Json.removed -eq 0 -and (Test-Path $rev) -and (Test-Path $own)) "remove kept-edited: $($r.Text)"
# an unmarked file under oml's name is the person's own: install, --force and remove leave it
Set-Content $rev 'my own oml-review, no marker' -Encoding utf8NoBOM
foreach ($a in @(@('install'), @('install', '--force'), @('remove'))) {
  $r = Call (@('agents') + $a + @('--agent', 'claude', '--dir', $p6))
  Require ($r.Json.files[0].result -eq 'kept-unmarked' -and (Get-Content -Raw $rev).Trim() -eq 'my own oml-review, no marker') "agents $($a -join ' ') touched an unmarked file: $($r.Text)"
}
Remove-Item $rev
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p6
$r = Call 'agents', 'remove', '--agent', 'claude', '--dir', $p6
Require ($r.Json.files[0].result -eq 'removed' -and -not (Test-Path $rev) -and (Test-Path $own)) "remove of an intact file: $($r.Text)"
Write-Host 'ok   agents edit rules: an edited file is kept (and replaced only with --force), an unmarked file is never touched, remove deletes only intact marked files'

# --- 4. Status and doctor. ---
$p7 = Fresh 'p7'
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p7
$null = Call 'agents', 'install', '--agent', 'codex', '--dir', $p7
# fake an older marker: same content, older version, a correct sha
$old = Join-Path $p7 '.claude/agents/oml-review.md'
$t = Read-Lf $old; $t = [regex]::Replace($t, 'oml-agent \d+\.\d+\.\d+ ', 'oml-agent 1.0.0 ')
[IO.File]::WriteAllText($old, $t, [Text.UTF8Encoding]::new($false))
$edited = Join-Path $p7 '.codex/agents/oml-review.toml'
[IO.File]::WriteAllText($edited, ((Read-Lf $edited) + "edit`n"), [Text.UTF8Encoding]::new($false))
$r = Call 'agents', 'status', '--dir', $p7
Require ($r.Exit -eq 0) "status: $($r.Text)"
$claude = $r.Json.agents | Where-Object agent -eq 'claude'
$codex = $r.Json.agents | Where-Object agent -eq 'codex'
Require (@($claude.roles).Count -eq 1 -and $claude.roles[0].role -eq 'oml-review' -and $claude.roles[0].state -eq 'stale' -and $codex.roles[0].state -eq 'edited') "status states: $($r.Text)"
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

# --- 5. oml project refresh. ---
$p8 = Fresh 'p8'
New-Item -ItemType Directory -Force (Join-Path $p8 'skill') | Out-Null
Set-Content (Join-Path $p8 'skill/SKILL.md') 'old skill' -Encoding utf8NoBOM
Set-Content (Join-Path $p8 'skill/.oml-version') '1.0.0' -Encoding utf8NoBOM
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p8
$null = Call 'agents', 'install', '--agent', 'gemini', '--dir', $p8
$d1 = Join-Path $p8 '.claude/agents/oml-review.md'
$t = Read-Lf $d1; [IO.File]::WriteAllText($d1, [regex]::Replace($t, 'oml-agent \d+\.\d+\.\d+ ', 'oml-agent 1.0.0 '), [Text.UTF8Encoding]::new($false))
$l1 = Join-Path $p8 '.gemini/agents/oml-review.md'
[IO.File]::WriteAllText($l1, ((Read-Lf $l1) + "edit`n"), [Text.UTF8Encoding]::new($false))
$r = Call 'project', 'refresh', '--dir', $p8
Require ($r.Exit -eq 0) "project refresh: $($r.Text)"
$ag = @($r.Json.agents); $res = @{}; foreach ($f in $ag) { $res[$f.agent] = $f.result }
Require ($res['claude'] -eq 'written' -and $res['gemini'] -eq 'kept-edited' -and $ag.Count -eq 2) "refresh agents: $($r.Json.agents | ConvertTo-Json -Compress)"
Require (($ag | Where-Object agent -eq 'gemini').hint -match 'oml agents install --force') 'refresh does not say how to replace the edited file'
Require ((Strip-Marker (Read-Lf $d1)).Version -ne '1.0.0') 'refresh did not renew the marker'
Require (-not (Test-Path (Join-Path $p8 '.github/agents')) -and -not (Test-Path (Join-Path $p8 '.codex'))) 'refresh gave agents to a harness that had none'
Write-Host 'ok   agents refresh: stale files rendered again, an edited file kept and listed, no agents for a harness that had none'

# --- 6. commands.agents off. ---
$p9 = Fresh 'p9'
New-Item -ItemType Directory -Force (Join-Path $p9 '.oml'), (Join-Path $p9 'skill') | Out-Null
Set-Content (Join-Path $p9 'skill/SKILL.md') 'old skill' -Encoding utf8NoBOM
Set-Content (Join-Path $p9 'skill/.oml-version') '1.0.0' -Encoding utf8NoBOM
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p9
Write-OldLane (Join-Path $p9 '.claude/agents/oml-data.md') 'oml-data'
Set-Content (Join-Path $p9 '.oml/oml-config.json') '{ "commands": { "agents": false } }' -Encoding utf8NoBOM
$beforeHash = (Get-FileHash (Join-Path $p9 '.claude/agents/oml-review.md')).Hash
foreach ($a in @(@('agents', 'install', '--agent', 'claude', '--dir', $p9), @('agents', 'status', '--dir', $p9), @('agents', 'remove', '--dir', $p9), @('agents', 'remove', '--retired', '--dir', $p9), @('agents', 'install', '--agent', 'claude', '--dir', $p9, '--force'))) {
  $r = Call $a
  Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'commands.agents' -and $r.Json.error -match 'commands\.agents is off' -and $r.Json.next -match 'Only the user turns it on') "$($a -join ' ') was not refused: $($r.Text)"
}
Require ($beforeHash -eq (Get-FileHash (Join-Path $p9 '.claude/agents/oml-review.md')).Hash -and (Test-Path (Join-Path $p9 '.claude/agents/oml-data.md'))) 'a refused command changed files'
# --no-profile never passes a gate
$r = Call 'agents', 'status', '--dir', $p9, '--no-profile'
Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'commands.agents') "--no-profile passed the gate: $($r.Text)"
# oml project refresh: the skill is renewed, the render step is refused with the same message and no agent file changes
$t = Read-Lf (Join-Path $p9 '.claude/agents/oml-review.md'); [IO.File]::WriteAllText((Join-Path $p9 '.claude/agents/oml-review.md'), [regex]::Replace($t, 'oml-agent \d+\.\d+\.\d+ ', 'oml-agent 1.0.0 '), [Text.UTF8Encoding]::new($false))
$staleHash = (Get-FileHash (Join-Path $p9 '.claude/agents/oml-review.md')).Hash
$r = Call 'project', 'refresh', '--dir', $p9
Require ($r.Exit -eq 0 -and $r.Json.agents.setting -eq 'commands.agents' -and $r.Json.agents.refused -match 'commands\.agents is off') "refresh with commands.agents off: $($r.Text)"
Require ($staleHash -eq (Get-FileHash (Join-Path $p9 '.claude/agents/oml-review.md')).Hash) 'refresh rendered an agent file with commands.agents off'
Write-Host 'ok   agents gate: commands.agents off refuses install, status, remove, remove --retired, --force, --no-profile and the render step of project refresh, and changes no file'

# --- 7. Retired lane agents. ---
$p10 = Fresh 'p10'
$cdir = Join-Path $p10 '.claude/agents'; $gdir = Join-Path $p10 '.gemini/agents'
Write-OldLane (Join-Path $cdir 'oml-data.md') 'oml-data'
Write-OldLane (Join-Path $cdir 'oml-logic.md') 'oml-logic' -Edited
Write-Utf8 (Join-Path $cdir 'oml-ui.md') "my own oml-ui agent, no marker`n"
Write-OldLane (Join-Path $gdir 'oml-data.md') 'oml-data'
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p10
$r = Call 'agents', 'status', '--dir', $p10
$cl = $r.Json.agents | Where-Object agent -eq 'claude'
$rs = @{}; foreach ($x in $cl.retired) { $rs[$x.role] = $x.state }
Require ($rs.Count -eq 2 -and $rs['oml-data'] -eq 'retired' -and $rs['oml-logic'] -eq 'retired-edited') "status retired: $($cl.retired | ConvertTo-Json -Compress)"
Require (-not $rs.ContainsKey('oml-ui')) 'status lists a file without the marker as retired (it is the person''s own)'
Require (@($cl.roles).Count -eq 1 -and $cl.roles[0].state -eq 'current') "status roles: $($r.Text)"
Require ($r.Json.next -match 'oml agents remove --retired') "status next does not give the remove command: $($r.Json.next)"
$r = Call 'agents', 'install', '--agent', 'claude', '--dir', $p10
Require (@($r.Json.retired).Count -eq 2 -and $r.Json.next -match 'oml agents remove --retired' -and $r.Json.written -eq 0) "install with retired files: $($r.Text)"
Require ((Test-Path (Join-Path $cdir 'oml-data.md')) -and (Test-Path (Join-Path $cdir 'oml-logic.md'))) 'install deleted a retired file'
Push-Location $p10
try { $d = Call 'doctor' } finally { Pop-Location }
$rc = @($d.Json.checks | Where-Object { $_.name -eq 'agents' -and $_.detail -match 'retired' })
Require ($rc.Count -eq 1 -and $rc[0].fix -match 'oml agents remove --retired' -and $rc[0].status -eq 'warn') "doctor retired check: $($d.Json.checks | ConvertTo-Json -Compress -Depth 4)"
$bad = Call 'agents', 'install', '--retired', '--dir', $p10
Require ($bad.Exit -eq 2 -and $bad.Text -match '--retired belongs to remove') "install --retired: $($bad.Text)"
$r = Call 'agents', 'remove', '--retired', '--agent', 'claude', '--dir', $p10
$rr = @{}; foreach ($f in $r.Json.files) { $rr[$f.role] = $f.result }
Require ($rr['oml-data'] -eq 'removed' -and $rr['oml-logic'] -eq 'kept-edited' -and $rr['oml-ui'] -eq 'kept-unmarked' -and -not $rr.ContainsKey('oml-review')) "remove --retired: $($r.Text)"
Require (-not (Test-Path (Join-Path $cdir 'oml-data.md')) -and (Test-Path (Join-Path $cdir 'oml-logic.md')) -and (Test-Path (Join-Path $cdir 'oml-ui.md')) -and (Test-Path (Join-Path $cdir 'oml-review.md'))) 'remove --retired deleted the wrong files'
Require ((Test-Path (Join-Path $gdir 'oml-data.md'))) 'remove --retired --agent claude touched another harness'
$r = Call 'agents', 'remove', '--retired', '--dir', $p10
Require (-not (Test-Path (Join-Path $gdir 'oml-data.md')) -and (Test-Path (Join-Path $cdir 'oml-review.md'))) "remove --retired for every harness: $($r.Text)"
# a plain remove takes the retired files out with the current ones
$p11 = Fresh 'p11'
Write-OldLane (Join-Path $p11 '.claude/agents/oml-ui.md') 'oml-ui'
$null = Call 'agents', 'install', '--agent', 'claude', '--dir', $p11
$r = Call 'agents', 'remove', '--agent', 'claude', '--dir', $p11
Require ($r.Json.removed -eq 2 -and -not (Test-Path (Join-Path $p11 '.claude/agents/oml-ui.md')) -and -not (Test-Path (Join-Path $p11 '.claude/agents/oml-review.md'))) "plain remove: $($r.Text)"
Write-Host 'ok   agents retired: old marked lane files are listed by status, install and doctor with oml agents remove --retired; only that (or remove) deletes an intact one; edited and unmarked files stay'
} finally { Remove-TestWorkFolder $Tmp }
