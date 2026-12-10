# oml doc and oml explain-warning: topic list, one topic, one section, unknown names, warning lookups, size budgets of the
# knowledge files, of the default skill load, of oml --help and of each command reference section, links in skill/, the frontend skills, the warnings.md table shape, and the `hint`
# that apply adds to a known new warning. Throws on the first failure.
param([string]$Oml, [string]$Tmp, [string]$Module)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
Require-TestFile $Module 'module for doc-check'
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'doc'
try {
$repo = Split-Path $PSScriptRoot -Parent
$ref = Join-Path $repo 'skill/reference'
$work = Join-Path $Tmp 'doc-check'; New-Item -ItemType Directory -Force $work | Out-Null

function Fail($m) { throw "doc: $m" }
function Run([string[]]$a) {
  # A deliberate failure (unknown topic) writes to stderr. On Windows PowerShell 5.1 a native stderr line is an error
  # record, so under Stop the script would abort; lower the preference to Continue for the call, merge stderr into
  # Text (as before), then restore.
  $prev = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try { $out = & $Oml @a 2>&1 } finally { $ErrorActionPreference = $prev }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = ($out | ForEach-Object { "$_" }) -join "`n" }
}
function Tokens($path) { [math]::Ceiling((Get-Content -Raw $path).Replace("`r`n", "`n").Length / 4) } # same count on LF and CRLF checkouts

# Size budget per topic in tokens (characters / 4). A file may be at most 15% over its budget. data-rules, rest and
# troubleshooting were raised by 50-100 for the SQL column order, CrossSiteRequests and same-name publish notes; ui-reactive by 50 for the polling-block pattern and by 100 for the JavaScript output, AMD and virtualization notes; troubleshooting by 200 for the strong dependency, client timeout, charset and open-tab notes; traditional-to-reactive by 400 for the UI library map and the exposed-API choice. memory
# traditional-to-reactive was raised from 900 to 1250 for the `oml migrate` flow and what the developer decides, then to 1700 for the screen translation (4-screens.json, client variables, layout, css, other content). memory
# was raised by 200 for "What recall learns" (usefulness, newest wins, stale records, suggested traps, oml learn). warnings was
# raised by 50 because the command is now named `oml explain-warning` (was `oml warn`) and the file names it twice.
# ui-checklist was raised by 50 for the pointer to the frontend skills (skill/frontend).
# traditional-to-reactive was raised by 100 for oml migrate check, the last step of the flow.
# traditional-to-reactive was raised by 100 for the rules taken from the comparison with Service Studio's converter (ServerValues, Radio Group, Download, emails, page-only calls).
# harnesses was raised from 300 to 650 for the agent file formats per harness, the tiers and the hooks rule (3.0.0).
# warnings by 150, logic-rules by 125 and ui-reactive by 75 for the traps checked on Service Studio 11.55.98 (Date vs Date Time, FormatPercent arguments, role checks on the client, chart DataPointList, Dropdown labels and values, theme on every screen).
$budget = [ordered]@{
  'ui-reactive' = 1725; 'osui-patterns' = 2000; 'data-rules' = 1250; 'logic-rules' = 1325; 'security' = 800
  'rest' = 950; 'processes-timers-email' = 1200; 'architecture-rules' = 800; 'warnings' = 2550
  'traditional-to-reactive' = 2300; 'troubleshooting' = 2300; 'ui-checklist' = 750; 'testing' = 2000
  'best-practices' = 1300; 'rules' = 900; 'memory' = 1300; 'dif' = 800; 'harnesses' = 650; 'golden-rules' = 1300
}
# Where a topic's file is: skill/reference/<topic>.md, except rules (skill/rules.md; SKILL.md holds the same 11 rules).
function TopicFile($t) { if ($t -eq 'rules') { Join-Path $repo 'skill/rules.md' } else { Join-Path $ref "$t.md" } }

# 1. the topic list names every topic, one line each
$r = Run 'doc'
if ($r.Exit -ne 0) { Fail "oml doc exit $($r.Exit)" }
$listed = @($r.Text -split "`n" | Where-Object { $_ -match '^(\S+)  -  \S' } | ForEach-Object { $Matches[1] })
if ((($listed | Sort-Object) -join ',') -ne ((@($budget.Keys) | Sort-Object) -join ',')) { Fail "topics listed: $($listed -join ', ')" }
# SKILL.md's "Topics:" line names every topic, so agents know each one exists
$skillTopics = [regex]::Match((Get-Content -Raw (Join-Path $repo 'skill/SKILL.md')), '(?m)^Topics: (.*)$').Groups[1].Value
# rules is not on that line: SKILL.md holds the rules itself. memory is not either: the `write` field of a memory recall points to it, which saves tokens in the default load.
foreach ($t in $budget.Keys) { if ($t -notin 'rules', 'memory' -and -not $skillTopics.Contains("``$t``")) { Fail "SKILL.md Topics line does not name $t" } }

# 2. one topic prints the whole file; topic names are case-insensitive and may end in .md.
#    Topics are plain ASCII, so every console code page shows them unchanged.
foreach ($t in $budget.Keys) {
  if ((Get-Content -Raw (TopicFile $t)) -match '[^\x00-\x7F]') { Fail "$t.md has a non-ASCII character" }
  $r = Run 'doc', $t
  $file = (Get-Content -Raw (TopicFile $t)).Replace("`r`n", "`n").TrimEnd()
  if ($r.Exit -ne 0 -or $r.Text -ne $file) { Fail "oml doc $t does not print the file (exit $($r.Exit))" }
}
$r = Run 'doc', 'UI-Reactive.md'
if ($r.Exit -ne 0 -or $r.Text -notmatch '^# Reactive UI rules') { Fail "case-insensitive topic: exit $($r.Exit)" }

# 3. one section: from its heading to the next heading of the same level
$r = Run 'doc', 'ui-reactive#forms'
if ($r.Exit -ne 0 -or $r.Text -notmatch '^## Forms and validation' -or $r.Text -match '## Tables') { Fail "section forms: exit $($r.Exit): $($r.Text)" }
$r = Run 'doc', 'data-rules#transactions'
if ($r.Exit -ne 0 -or $r.Text -notmatch '^## Transactions' -or $r.Text -notmatch 'CommitTransaction') { Fail "section transactions: $($r.Text)" }

# 4. unknown topic and unknown section: exit 2 with the closest names
$r = Run 'doc', 'ui-reactve'
if ($r.Exit -ne 2 -or $r.Text -notmatch 'Closest: ui-reactive') { Fail "unknown topic: exit $($r.Exit), $($r.Text)" }
$r = Run 'doc', 'ui-reactive#and'
if ($r.Exit -ne 2 -or $r.Text -notmatch 'several sections') { Fail "ambiguous section: exit $($r.Exit), $($r.Text)" }
$r = Run 'doc', 'ui-reactive#nosuchsection'
if ($r.Exit -ne 2 -or $r.Text -notmatch 'forms-and-validation') { Fail "unknown section: exit $($r.Exit), $($r.Text)" }

# 5. oml explain-warning: by id (any case), by title words, unknown
$r = Run 'explain-warning', 'NoErrorHandlingInFlow'
if ($r.Exit -ne 0 -or $r.Text -notmatch '\| `NoErrorHandlingInFlow` \| No Exception Handling \|' -or $r.Text -notmatch '^## Warnings') { Fail "warn by id: $($r.Text)" }
$r = Run 'explain-warning', 'noerrorhandlinginflow'
if ($r.Exit -ne 0 -or $r.Text -notmatch 'NoErrorHandlingInFlow') { Fail "warn by id, lower case: $($r.Text)" }
$r = Run 'explain-warning', 'security', 'warning'
if ($r.Exit -ne 0 -or $r.Text -notmatch 'EntityActionClientSide' -or $r.Text -notmatch 'ServerActionInAnonymousScreen') { Fail "warn by title: $($r.Text)" }
$r = Run 'explain-warning', 'locked module'
if ($r.Exit -ne 0 -or $r.Text -notmatch 'Stop:') { Fail "warn environment row: $($r.Text)" }
# oml's own warning ids (apply raises them in newWarnings) have rows too.
foreach ($id in 'PublicServerAction', 'UniqueIndexOnExistingEntity') { $r = Run 'explain-warning', $id; if ($r.Exit -ne 0 -or $r.Text -notmatch "\| ``$id`` \| \(oml\)") { Fail "warn $id`: $($r.Text)" } }
# An oml check rule id is explained from the check catalog (agents look up a check finding's rule here too).
$r = Run 'explain-warning', 'query-in-loop'
if ($r.Exit -ne 0 -or $r.Text -notmatch '^## query-in-loop \(oml check rule: high, Performance\)' -or $r.Text -notmatch 'Fix: ') { Fail "warn on a check rule: exit $($r.Exit), $($r.Text)" }
$r = Run 'explain-warning', 'NoSuchMessageId'
if ($r.Exit -ne 2 -or $r.Text -notmatch 'none is a close match' -or $r.Text -match 'Closest:') { Fail "warn unknown: exit $($r.Exit), $($r.Text)" }
$r = Run 'explain-warning', 'NoErrorHandlingInFlw'
if ($r.Exit -ne 2 -or $r.Text -notmatch 'Closest: NoErrorHandlingInFlow') { Fail "warn closest by id: $($r.Text)" }
$r = Run 'explain-warning', 'unused zzz'
if ($r.Exit -ne 2 -or $r.Text -notmatch 'Closest: Unused') { Fail "warn closest by words: $($r.Text)" }

# 6. warnings.md: every table row has 4 cells, and an id is in one row only (a hint must not be ambiguous)
$ids = @{}
foreach ($line in (Get-Content (Join-Path $ref 'warnings.md'))) {
  if (-not $line.StartsWith('| ') -or $line.StartsWith('| Id |')) { continue }
  $cells = @(($line.Trim().Trim('|') -split ' \| ') | ForEach-Object { $_.Trim() })
  if ($cells.Count -ne 4) { Fail "warnings.md row has $($cells.Count) cells: $line" }
  foreach ($m in [regex]::Matches($cells[0], '`([A-Za-z0-9_]+)`')) {
    $id = $m.Groups[1].Value
    if ($ids.ContainsKey($id)) { Fail "warnings.md lists $id twice" }
    $ids[$id] = $cells[3]
  }
}
if ($ids.Count -lt 40) { Fail "warnings.md has only $($ids.Count) ids" }

# 7. size budgets, and the default skill load: SKILL.md, which holds the 11 rules, so no second read is needed.
#    Budget 2.7k tokens (+15%); SKILL.md + rules.md was 2.7k before the rules moved in.
foreach ($t in $budget.Keys) {
  $n = Tokens (TopicFile $t)
  if ($n -gt $budget[$t] * 1.15) { Fail "$t.md is $n tokens; budget $($budget[$t]) (+15%)" }
}
$load = Tokens (Join-Path $repo 'skill/SKILL.md')
# 2900: the two golden rules (oml doc golden-rules holds the details).
if ($load -gt 2930 * 1.15) { Fail "SKILL.md is $load tokens; budget 2930 (+15%): 2920 for find --text over modules, 2930 for the oml agents mention (2.4.0)" }

# 7b. AGENTS.md points to the rules and holds none, SKILL.md holds every rule, and every rule on the website, read as in rules.md
$ruleLines = @{}
foreach ($m in [regex]::Matches((Get-Content -Raw (Join-Path $repo 'skill/rules.md')).Replace("`r`n", "`n"), '(?m)^(\d+)\. (.*)$')) { $ruleLines[[int]$m.Groups[1].Value] = $m.Value }
$agents = (Get-Content -Raw (Join-Path $repo 'skill/AGENTS.md')).Replace("`r`n", "`n")
if (-not $agents.Contains('skill/rules.md') -or -not $agents.Contains('skill/SKILL.md') -or $agents -match '(?m)^\d+\. \*\*') { Fail 'AGENTS.md must name skill/rules.md and skill/SKILL.md and hold no numbered rule line' }
# SKILL.md holds every rule word for word, and no longer sends agents to read rules.md.
$skillText = (Get-Content -Raw (Join-Path $repo 'skill/SKILL.md')).Replace("`r`n", "`n")
foreach ($n in $ruleLines.Keys) { if (-not $skillText.Contains($ruleLines[$n] + "`n")) { Fail "SKILL.md rule $n is not word for word rules.md" } }
if ($ruleLines.Count -ne 11 -or $skillText -match '\]\(rules\.md\)') { Fail "SKILL.md must hold the 11 rules and not link rules.md ($($ruleLines.Count) rules)" }
# 7c. the "Writing to the user" block (style of every text an agent writes to the user) is the same in SKILL.md and AGENTS.md
$skill = (Get-Content -Raw (Join-Path $repo 'skill/SKILL.md')).Replace("`r`n", "`n")
$writing = foreach ($text in $skill, $agents) { [regex]::Match($text, '(?ms)^## Writing to the user' + "`n" + '.*?(?=^## )').Value }
if (-not $writing[0] -or $writing[0] -cne $writing[1]) { Fail 'the "## Writing to the user" block differs between SKILL.md and AGENTS.md, or one lacks it' }
function Plain([string]$t) { ([System.Net.WebUtility]::HtmlDecode(($t -replace '<[^>]+>', '')) -replace '\*\*|`', '' -replace ' ?\((enforced|enforced by apply)\)', '').Trim() }
# The site names the newer user-visible options.
$siteText = Get-Content -Raw (Join-Path $repo 'docs/index.html')
foreach ($o in '--timings') { if (-not $siteText.Contains($o)) { Fail "docs/index.html does not mention $o" } }
$site = [regex]::Matches((Get-Content -Raw (Join-Path $repo 'docs/index.html')), '<li><span class="badge[^"]*">([^<]*)</span><div>(.*?)</div></li>')
if ($site.Count -ne $ruleLines.Count) { Fail "docs/index.html lists $($site.Count) rules; rules.md has $($ruleLines.Count)" }
for ($i = 1; $i -le $site.Count; $i++) {
  if ((Plain $site[$i - 1].Groups[2].Value) -ne (Plain ($ruleLines[$i] -replace '^\d+\. ', ''))) { Fail "docs/index.html rule $i differs from rules.md" }
  # The badge says what apply does: "Enforced by apply" exactly for the rules marked (enforced) (2, 3, 5, 6), "Reported by apply" for rule 4.
  $badge = if ($ruleLines[$i].Contains('**(enforced)**')) { 'Enforced by apply' } elseif ($i -eq 4) { 'Reported by apply' } else { 'Agent guidance' }
  if ($site[$i - 1].Groups[1].Value -ne $badge) { Fail "docs/index.html rule $i badge is '$($site[$i - 1].Groups[1].Value)', expected '$badge'" }
}
# The production rules apply enforces: 2 is refused, 3, 5 and 6 stop for the user's yes.
if ((@($ruleLines.Keys | Where-Object { $ruleLines[$_].Contains('**(enforced)**') } | Sort-Object) -join ',') -ne '2,3,5,6') { Fail 'rules.md must mark rules 2, 3, 5 and 6 (enforced)' }

# 7d. the architect skill files (loaded only by an architect, never by default): ASCII, size, and SKILL.md points to them
foreach ($x in @(@('skill/architect.md', 2500), @('skill/reference/worker-brief.md', 700))) {
  $p = Join-Path $repo $x[0]
  if (-not (Test-Path $p)) { Fail "$($x[0]) is missing" }
  if ((Get-Content -Raw $p) -match '[^\x00-\x7F]') { Fail "$($x[0]) has a non-ASCII character" }
  $n = Tokens $p
  if ($n -gt $x[1] * 1.15) { Fail "$($x[0]) is $n tokens; budget $($x[1]) (+15%)" }
}
if (-not $skill.Contains('(architect.md)')) { Fail 'SKILL.md does not point to architect.md' }
if (-not $skill.Contains('oml agents')) { Fail 'SKILL.md does not name oml agents' }
# the specialist agents (3.0.0): sources within budget (tests/agents-check.ps1 checks them whole), named by the conductor guide, the brief has its three lines
$architectText = Get-Content -Raw (Join-Path $repo 'skill/architect.md')
foreach ($a in 'oml-review') {
  if (-not $architectText.Contains("``$a``")) { Fail "architect.md does not name $a" }
  $ap = Join-Path $repo "skill/agents/$a.md"
  if (-not (Test-Path $ap)) { Fail "skill/agents/$a.md is missing" }
  if ((Get-Content -Raw $ap) -match '[^\x00-\x7F]') { Fail "skill/agents/$a.md has a non-ASCII character" }
  $n = Tokens $ap
  if ($n -gt 350 * 1.15 + 80) { Fail "skill/agents/$a.md is $n tokens (frontmatter included); body budget 350 (+15%)" }
}
# the lane agents are skills (skill/domain): frontmatter name = folder and a description that says when to load it, ASCII, short,
# listed in SKILL.md; no lane agent source or common worker block is left; oml doc <name> prints the file without frontmatter
foreach ($a in 'oml-data', 'oml-logic', 'oml-ui') {
  $sp = Join-Path $repo "skill/domain/$a/SKILL.md"
  if (-not (Test-Path $sp)) { Fail "skill/domain/$a/SKILL.md is missing" }
  if (Test-Path (Join-Path $repo "skill/agents/$a.md")) { Fail "skill/agents/$a.md is still there: $a is a skill now" }
  $st = (Get-Content -Raw $sp).Replace("`r`n", "`n")
  if ($st -match '[^\x00-\x7F]') { Fail "skill/domain/$a/SKILL.md has a non-ASCII character" }
  $head = [regex]::Match($st, '(?s)\A---\n(.*?)\n---\n').Groups[1].Value
  if ($head -notmatch "(?m)^name: $a$" -or $head -notmatch '(?m)^description: Load before .{20,}$') { Fail "skill/domain/$a/SKILL.md: frontmatter needs name: $a and a description that starts with 'Load before'" }
  if ($st -match 'conductor|worker brief|hand-?off|lane') { Fail "skill/domain/$a/SKILL.md still has lane plumbing" }
  if ((Tokens $sp) -gt 600) { Fail "skill/domain/$a/SKILL.md is $(Tokens $sp) tokens; budget 600" }
  if (-not $skill.Contains("``$a``")) { Fail "SKILL.md does not tell the agent when to load $a" }
  $r = Run 'doc', $a
  if ($r.Exit -ne 0 -or $r.Text -ne ($st -replace '(?s)\A---\n.*?\n---\n', '').Trim()) { Fail "oml doc $a does not print skill/domain/$a/SKILL.md (exit $($r.Exit))" }
}
if (Test-Path (Join-Path $repo 'skill/agents/_worker.md')) { Fail 'skill/agents/_worker.md is still there: only oml-review is an agent' }
$briefText = Get-Content -Raw (Join-Path $repo 'skill/reference/worker-brief.md')
foreach ($line in 'Agent:', 'Effort:', 'Scratch:') { if (-not $briefText.Contains($line)) { Fail "worker-brief.md has no $line line" } }

# 7e. the command reference (commands.md, about 47k tokens) is read by section only: oml doc commands lists the
# sections, each one prints within its budget (the largest, check with its rule table, is about 5.6k tokens; the usage lines
# went from 5600 to 6200 for the 2.4.0 lines (agents, upskill, afk, watch, studio verbs, map impact): measured 7113 tokens, 7113 / 1.15 rounded up to the next 50; 6250 for the oml studio port: the api and watch usage
# lines and the human view's null fields and indentation, measured 7159; 6600 for 2.7.0, the owner's choice over a split
# (2026-12-08): doc open, docs.folders, plugin export, team-rules sync, doctor --install, the inspect --only names, measured 7566),
# and no skill file sends an agent to the whole file. oml --help is the overview (budget 700 tokens, +15%); oml help --all is the whole usage.
$r = Run 'doc', 'commands'
if ($r.Exit -ne 0 -or $r.Text -notmatch 'Sections: ' -or $r.Text.Length -gt 2500) { Fail "oml doc commands: exit $($r.Exit), $($r.Text.Length) characters" }
$sections = @(($r.Text -split 'Sections: ')[1].Trim() -split ', ')
if ($sections.Count -lt 20) { Fail "oml doc commands lists only $($sections.Count) sections" }
$biggest = 0
foreach ($s in $sections) {
  $t = Run 'doc', "commands#$s"
  if ($t.Exit -ne 0) { Fail "oml doc commands#${s}: exit $($t.Exit), $($t.Text)" }
  $n = [math]::Ceiling($t.Text.Length / 4)
  if ($n -gt 6600 * 1.15) { Fail "oml doc commands#$s is $n tokens; budget 6600 (+15%)" }
  $biggest = [math]::Max($biggest, $n)
}
$r = Run 'doc', 'commands#no-such-section'
if ($r.Exit -ne 2 -or $r.Text -notmatch 'Sections: ') { Fail "unknown commands section: exit $($r.Exit), $($r.Text)" }
foreach ($f in Get-ChildItem (Join-Path $repo 'skill') -Recurse -Include *.md, *.jsonc | Where-Object Name -ne 'commands.md') {
  foreach ($line in Get-Content $f.FullName) {
    if ($line -match 'commands\.md' -and $line -notmatch 'never read `reference/commands\.md` whole') { Fail "$($f.Name) sends agents to the whole command reference: $line" }
  }
}
# 7f. oml check: findings are flat by default and --by-rule is opt-in (by-rule becomes the default only in 3.0.0); the
# reference agents read must not describe by-rule as the default.
$commandsText = Get-Content -Raw (Join-Path $ref 'commands.md')
foreach ($m in [regex]::Matches($commandsText, '(?i)by[- ]rule[^.]{0,60}?\b(is|was|became|as) (now |still )?the default|before it was the default|default is by[- ]rule')) { Fail "commands.md calls --by-rule the default: '$($m.Value)'. Flat is the default; --by-rule is opt-in." }
if (-not $commandsText.Contains('(`--by-rule`, opt-in)') -or -not $commandsText.Contains('The default is flat')) { Fail 'commands.md#check does not say that flat is the default and --by-rule is opt-in' }
$help = [math]::Ceiling((Run '--help').Text.Length / 4)
if ($help -gt 700 * 1.15) { Fail "oml --help is $help tokens; budget 700 (+15%)" }
# oml help --all: every usage line. 2550: raised from 2400 for the three oml learn lines and the qa lines; 2700 for the oml map
# and oml mock lines; 2900 for the longer renamed commands and the test scenarios and test data lines; 2950 for oml skill refresh and browser page --style-conflicts; 3050 for oml config and the create options; 3150 for oml export and the --template and --plan options of oml migrate. Agents read the overview
# (oml --help), not this.
$helpAll = [math]::Ceiling((Run 'help', '--all').Text.Length / 4)
# 3350 for oml browser look, sweep and diff; 3450 for oml browser try and oml migrate check; 3550 for oml browser raw and --attach;
# 3620 for oml mcp; 3690 for the two oml code lines; 3700 for oml studio open; 3750 for find --text over several modules (2.2.0); 3800 for the oml doc read line and documents in doc --search --in; 3850 for oml config presets and preset; 4000 for the oml studio lines of oml studio inside Service Studio; 4050 for oml studio start and setup (2.2.2).
# 4750 for 2.4.0: the agents, upskill, afk, watch, studio status/uses/layout/api/check and map impact lines, the find and flow callers hints
# (measured 5455 tokens, 5455 / 1.15 rounded up to the next 50); 4800 for the oml studio port: api's consumedBy and consumes,
# exit 1 on problems, and watch's --since (measured 5484); 5050 for 2.7.0 with the usage-lines budget the owner raised
# (doc open, docs.folders, plugin export, team-rules sync, doctor --install, the inspect --only names; measured 5766).
if ($helpAll -gt 5050 * 1.15) { Fail "oml help --all is $helpAll tokens; budget 5050 (+15%)" }
# every command word of the full usage is named in the overview (a word is whole: `test` is not `testing`)
$fullUsage = (Run 'help', '--all').Text
$overview = (Run '--help').Text
$commandWords = @([regex]::Matches($fullUsage, '(?m)^oml ([a-z][a-z-]*)') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
if ($commandWords.Count -lt 40) { Fail "oml help --all has only $($commandWords.Count) command words" }
$unnamed = @($commandWords | Where-Object { $overview -notmatch "(?<![\w-])$([regex]::Escape($_))(?![\w-])" })
if ($unnamed.Count -gt 0) { Fail "oml --help does not name: $($unnamed -join ', ')" }
# The reference says what the code does: oml watch copies a replaced file to previous.next/ first (they said previous/).
$cmdText = Get-Content -Raw (Join-Path $ref 'commands.md')
if ($cmdText -notmatch 'first copied to `previous\.next/`') { Fail 'commands.md does not say oml watch copies a replaced file to previous.next/ first' }

# 8. every relative link in skill/ resolves (examples in code fences and code spans, such as the image links of a gallery, are not links)
foreach ($f in Get-ChildItem (Join-Path $repo 'skill') -Recurse -Filter *.md) {
  foreach ($m in [regex]::Matches([regex]::Replace([regex]::Replace((Get-Content -Raw $f.FullName), '(?ms)^```.*?^```', ''), '`[^`\r\n]*`', ''), '\]\(([^)\s#]+)(#[^)\s]*)?\)')) {
    $target = $m.Groups[1].Value
    if ($target -match '^[a-z]+:') { continue }
    if (-not (Test-Path (Join-Path $f.DirectoryName $target))) { Fail "$($f.Name): broken link $target" }
  }
}
# 9. the frontend skills (skill/frontend, adapted from jakubkrehel/skills, MIT): all 16 there, frontmatter name = folder,
#    the user-invoked ones marked, ASCII, 2600 tokens a file (+15%), oml doc <name> and <name>/<file> print the file
#    without frontmatter, oml doc frontend prints the README, the README and ui-checklist point to them, and each name
#    searched alone gives that skill first.
$front = Join-Path $repo 'skill/frontend'
$design = 'better-interface', 'better-accessibility', 'better-layout', 'better-writing', 'better-typography', 'better-colors', 'better-ui', 'better-motion', 'build-design'
$workflows = 'interface-review', 'explain-interface', 'break', 'state-machine', 'variant', 'afk', 'upskill'
function Body([string]$path) { ([regex]::Replace((Get-Content -Raw $path).Replace("`r`n", "`n"), '(?s)\A---\n.*?\n---\n', '')).Trim() }
$readme = (Get-Content -Raw (Join-Path $front 'README.md'))
foreach ($s in $design + $workflows) {
  $file = Join-Path $front "$s/SKILL.md"
  if (-not (Test-Path $file)) { Fail "skill/frontend/$s/SKILL.md is missing" }
  $text = (Get-Content -Raw $file).Replace("`r`n", "`n")
  $head = [regex]::Match($text, '(?s)\A---\n(.*?)\n---\n').Groups[1].Value
  if ($head -notmatch "(?m)^name: $([regex]::Escape($s))$" -or $head -notmatch '(?m)^description: .{20,}$') { Fail "skill/frontend/$s/SKILL.md: frontmatter needs name: $s and a description" }
  $userInvoked = $head -match '(?m)^disable-model-invocation: true$'
  if ($userInvoked -ne ($s -in $workflows)) { Fail "skill/frontend/$s/SKILL.md: disable-model-invocation must be set exactly on the user-invoked workflows" }
  if (-not $readme.Contains("``$s``")) { Fail "skill/frontend/README.md does not name $s" }
  $hits = (Run 'doc', '--search', $s).Text | ConvertFrom-Json
  if ($hits.hits[0].open -ne "oml doc $s") { Fail "oml doc --search $s does not give the skill first: $($hits.hits[0].open)" }
}
foreach ($f in Get-ChildItem $front -Recurse -Filter *.md) {
  if ((Get-Content -Raw $f.FullName) -match '[^\x00-\x7F]') { Fail "$($f.FullName) has a non-ASCII character" }
  if ((Tokens $f.FullName) -gt 2600 * 1.15) { Fail "$($f.FullName) is $(Tokens $f.FullName) tokens; budget 2600 (+15%)" }
  $rel = [IO.Path]::GetRelativePath($front, $f.FullName).Replace('\', '/') -replace '\.md$', ''
  $name = if ($rel -eq 'README') { 'frontend' } elseif ($rel -like '*/SKILL') { $rel -replace '/SKILL$', '' } else { $rel }
  $r = Run 'doc', $name
  if ($r.Exit -ne 0 -or $r.Text -ne (Body $f.FullName)) { Fail "oml doc $name does not print $rel.md (exit $($r.Exit))" }
}
$r = Run 'doc', 'better-motion#press-scales-to-096'
if ($r.Exit -ne 0 -or $r.Text -notmatch '^## Press scales to 0.96' -or $r.Text -match '## Stagger') { Fail "oml doc better-motion#section: $($r.Text)" }
if ((Run 'doc').Text -notmatch 'oml doc frontend') { Fail 'oml doc does not point to oml doc frontend' }
if (-not (Get-Content -Raw (Join-Path $ref 'ui-checklist.md')).Contains('oml doc frontend')) { Fail 'ui-checklist.md does not point to the frontend skills' }

# docs/oml-config.example.jsonc is what oml config example prints: every setting, so people copy a current file.
$example = (& $Oml config example | Out-String).Replace("`r`n", "`n").TrimEnd()
$saved = (Get-Content -Raw (Join-Path $repo 'docs/oml-config.example.jsonc')).Replace("`r`n", "`n").TrimEnd()
if ($example -ne $saved) { Fail "docs/oml-config.example.jsonc differs from oml config example: run oml config example > docs/oml-config.example.jsonc" }
Write-Host "ok   doc: $($budget.Count) topics, sections, unknown names, warn lookups, $($ids.Count) ids, budgets (default load $load tokens, oml --help $help, oml help --all $helpAll, $($commandWords.Count) command words in the overview, largest of $($sections.Count) command sections $biggest), links, $($design.Count + $workflows.Count) frontend skills"

# oml recipes and oml doc recipes: the same list (name, description, path) of every skill/recipes file; a name prints the recipe
$recipeFiles = @(Get-ChildItem -LiteralPath (Join-Path $repo 'skill/recipes') -Filter *.jsonc | Sort-Object { $_.BaseName } )
$listA = @(& $Oml recipes); if ($LASTEXITCODE -ne 0) { Fail 'oml recipes failed' }
$listB = @(& $Oml doc recipes); if ($LASTEXITCODE -ne 0) { Fail 'oml doc recipes failed' }
if (($listA -join "`n") -cne ($listB -join "`n")) { Fail 'oml recipes and oml doc recipes differ' }
foreach ($f in $recipeFiles) {
  $line = @($listA | Where-Object { $_.StartsWith($f.BaseName + '  -  ') })
  if ($line.Count -ne 1 -or $line[0] -notmatch [regex]::Escape("(skill/recipes/$($f.Name))")) { Fail "oml recipes: no line with path for $($f.Name): $($line -join '|')" }
  $first = ((Get-Content -LiteralPath $f.FullName -TotalCount 1) -replace '^//\s*', '')
  if (-not $line[0].Contains($first.Substring(0, [Math]::Min(30, $first.Length)))) { Fail "oml recipes: description of $($f.BaseName) is not its first comment: $($line[0])" }
}
$json = (& $Oml recipes --json | Out-String) | ConvertFrom-Json
if (@($json).Count -ne $recipeFiles.Count -or -not $json[0].path.StartsWith('skill/recipes/')) { Fail 'oml recipes --json: wrong rows' }
$one = (& $Oml recipes send-email | Out-String).Replace("`r`n", "`n").TrimEnd()
$disk = (Get-Content -Raw -LiteralPath (Join-Path $repo 'skill/recipes/send-email.jsonc')).Replace("`r`n", "`n").TrimEnd()
if ($one -cne $disk) { Fail 'oml recipes send-email does not print the recipe file' }
if ((& $Oml doc recipes send-email.jsonc | Out-String).Replace("`r`n", "`n").TrimEnd() -cne $disk) { Fail 'oml doc recipes send-email.jsonc does not print the recipe file' }
$err = & $Oml recipes no-such-recipe 2>&1 | Out-String
if ($LASTEXITCODE -ne 2 -or $err -notmatch 'Closest: ' -or $err -notmatch 'oml recipes') { Fail "unknown recipe: exit $LASTEXITCODE $err" }
Write-Host "ok   recipes: oml recipes and oml doc recipes list $($recipeFiles.Count) recipes with description and path; a name prints one; an unknown name exits 2 with the closest"

# 9. apply adds the warnings.md fix as `hint` to a new warning it covers, and no hint to other ids
$spec = Join-Path $work 'hint.json'
Set-Content $spec -Encoding utf8 @'
{
  "serverActions": [ { "name": "StepOne", "flow": [] }, { "name": "StepTwo", "flow": [] } ],
  "clientActions": [ { "name": "RunBoth", "flow": [
    { "kind": "execute", "action": "StepOne" }, { "kind": "execute", "action": "StepTwo" } ] } ]
}
'@
$report = & $Oml apply $Module $spec (Join-Path $work 'hint.oml') | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not $report.saved) { Fail "hint apply failed: $($report | ConvertTo-Json -Depth 6 -Compress)" }
$w = @($report.newWarnings | Where-Object id -eq 'ConsecutiveServerInteractions')
if ($w.Count -ne 1) { Fail "no ConsecutiveServerInteractions warning: $($report.newWarnings | ConvertTo-Json -Depth 6 -Compress)" }
if ($w[0].hint -ne $ids['ConsecutiveServerInteractions']) { Fail "hint '$($w[0].hint)' is not the warnings.md fix '$($ids['ConsecutiveServerInteractions'])'" }
foreach ($x in @($report.newWarnings)) {
  if ($ids.ContainsKey($x.id) -and $x.hint -ne $ids[$x.id]) { Fail "hint of $($x.id) is '$($x.hint)'" }
  if (-not $ids.ContainsKey($x.id) -and $null -ne $x.hint) { Fail "$($x.id) has a hint but no warnings.md row" }
}
$pretty = (& $Oml apply $Module $spec (Join-Path $work 'hint-pretty.oml') --pretty) -join "`n"
if ($pretty -notmatch '"hint": "Do the work' -or $pretty -match '"hint": null') { Fail "--pretty report: hint missing or null" }
Write-Host "ok   apply hint: ConsecutiveServerInteractions -> '$($w[0].hint)'"
} finally { Remove-TestWorkFolder $Tmp }
