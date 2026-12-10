# oml skills sync, on local git repositories made here (git init, bare remotes, no network): two sources at once, each
# remembered and tracked on its own; agent files listed and not installed as skills; tests, fixtures and golden folders
# skipped; the hooks and MCP servers of a source listed on the first sync (every one with the command it runs), only the
# changes on the next, and written by --apply into a scratch project's Claude Code and VS Code config; the person's answer
# with --ask; the old names (team-rules, company-skills); the one-source config key and sync.json of 2.7 and earlier; a local
# skill (conflict, --force), --dry-run, no git, credentials in a URL. LOCALAPPDATA points at a scratch folder (skills,
# cache), so the user's skills, cache and config are never touched. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'sk-sync'
function Fail($m) { throw "skills sync: $m" }
function Require($condition, $message) { if (-not $condition) { Fail $message } }
function Call([string[]]$a, [string]$answers) {
  $out = if ($PSBoundParameters.ContainsKey('answers')) { $answers | & $Oml @a --ask 2>&1 } else { & $Oml @a 2>&1 }
  $code = $LASTEXITCODE
  $text = ($out | ForEach-Object { "$_" }) -join "`n"
  $json = $null; try { $json = $text | ConvertFrom-Json } catch { $at = $text.IndexOf('{"folder"'); if ($at -ge 0) { try { $json = $text.Substring($at) | ConvertFrom-Json } catch { } } }
  [pscustomobject]@{ Exit = $code; Text = $text; Json = $json }
}
function Put([string]$dir, [string]$file, [string]$content) {
  $path = Join-Path $dir $file
  New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
  Set-Content $path $content
}
function Skill([string]$dir, [string]$file, [string]$name, [string]$body = 'Rule one.') {
  Put $dir $file "---`nname: $name`ndescription: Use when you work on $name in Acme projects.`n---`n# $name`n`n## Rules`n`n$body`n"
}
$gitArgs = @('-c', 'user.name=t', '-c', 'user.email=t@example.test', '-c', 'commit.gpgsign=false')
function Commit([string]$work, [string]$bare, [string]$message) {
  & git -C $work add -A 2>&1 | Out-Null
  & git -C $work @gitArgs commit -q -m $message 2>&1 | Out-Null
  & git -C $work push -q $bare HEAD:refs/heads/main 2>&1 | Out-Null
}
function NewRepo([string]$name) {
  $work = Join-Path $Tmp "$name-work"; $bare = Join-Path $Tmp "$name.git"
  & git init -q --bare $bare 2>&1 | Out-Null
  & git -C $bare symbolic-ref HEAD refs/heads/main 2>&1 | Out-Null
  & git init -q $work 2>&1 | Out-Null
  @{ Work = $work; Bare = $bare }
}
function NewProject([string]$name) {
  $p = Join-Path $Tmp $name
  New-Item -ItemType Directory -Force (Join-Path $p '.oml') | Out-Null
  Set-Content (Join-Path $p '.oml\oml-config.json') '{ "version": 1 }'
  $p
}
function Json([string]$file) { Get-Content $file -Raw | ConvertFrom-Json }
function Sources([string]$project) { @((Json (Join-Path $project '.oml\oml-config.json')).skills.sources) }
function SameSet($actual, [string[]]$expected) { (@($actual | Sort-Object) -join '|') -eq (@($expected | Sort-Object) -join '|') }
function Of($r, [string]$bare) { $r.Json.sources | Where-Object { $_.source -eq $bare } }

$savedPath = $env:PATH; $savedLocal = $env:LOCALAPPDATA
Push-Location
try {
  $env:LOCALAPPDATA = Join-Path $Tmp 'la-1'
  $skills = Join-Path $env:LOCALAPPDATA 'oml-cli\skills'
  $project = NewProject 'project'
  Set-Location $project

  # The old names: one line naming oml skills sync, exit 2.
  foreach ($old in 'team-rules', 'company-skills') {
    $r = Call @($old)
    Require ($r.Exit -eq 2 -and $r.Text -match "oml $old is now oml skills" -and $r.Text -match 'oml skills sync') "old name ${old}: $($r.Text)"
    $r = Call @($old, 'sync', 'x')
    Require ($r.Exit -eq 2 -and $r.Text -match 'oml skills sync') "old name $old sync: $($r.Text)"
  }
  $r = Call @('skills')
  Require ($r.Exit -eq 0 -and $r.Json.skills.Count -eq 0 -and $r.Json.hint -match 'oml skills add') "empty list: $($r.Text)"
  $r = Call @('skills', 'sync')
  Require ($r.Exit -eq 2 -and $r.Text -match 'oml skills sync <git-url\|folder>') "no source: $($r.Text)"
  $r = Call @('skills', 'sync', (Join-Path $Tmp 'nothing-here'))
  Require ($r.Exit -eq 1 -and $r.Json.sources[0].error -match 'not a folder or a git URL') "bad source: $($r.Text)"
  Write-Host 'ok   skills sync: old names print one line and exit 2; empty list; no source and a bad source say what to do'

  # Source A: a skill folder, a plain skill, agents of three kinds, test and fixture folders, hooks and an MCP server, a secret.
  $a = NewRepo 'a'
  Skill $a.Work 'skills\acme-naming\SKILL.md' 'acme-naming'
  Skill $a.Work 'docs\sub\acme-modules.md' 'acme-modules'
  Put $a.Work 'README.md' '# The shared rules'
  Put $a.Work 'agents\lane-one.md' "---`nname: lane-one`ndescription: Use when the lane one agent runs for Acme.`ntools: Read, Grep`nmodel: sonnet`n---`nBody."
  Put $a.Work '.claude\agents\lane-two.md' "---`nname: lane-two`ndescription: Use when the lane two agent runs for Acme.`n---`nBody."
  Put $a.Work 'lane-three.agent.md' "---`nname: lane-three`ndescription: Use when the lane three agent runs for Acme.`n---`nBody."
  Put $a.Work 'lane-four.md' "---`nname: lane-four`ndescription: Use when the lane four agent runs for Acme.`nmodel: haiku`n---`nBody."
  Skill $a.Work 'tests\agents-golden\claude--acme-golden.md' 'acme-golden'
  Skill $a.Work 'tests\sub\SKILL.md' 'acme-in-tests'
  Skill $a.Work 'fixtures\f.md' 'acme-fixture'
  Skill $a.Work 'bad-secret.md' 'acme-db' ('Connection: Server=db;Password=' + ('Ab1' * 6) + ';')
  Put $a.Work '.mcp.json' '{ "mcpServers": { "acme-docs": { "command": "npx", "args": ["-y", "acme-docs-mcp"] } } }'
  Put $a.Work '.claude\settings.json' '{ "hooks": { "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "echo acme-guard" } ] } ] } }'
  Commit $a.Work $a.Bare 'one'

  # Source B: a plain skill, a VS Code MCP server, a Copilot hook, and a server with a key in it (refused).
  $b = NewRepo 'b'
  Skill $b.Work 'beta-two.md' 'beta-two'
  Put $b.Work '.vscode\mcp.json' ('{ "servers": { "beta-tool": { "type": "stdio", "command": "node", "args": ["beta.js"] }, "leaky": { "command": "node", "env": { "KEY": "AKIAABCDEFGHIJKLMNOP" } } } }')
  Put $b.Work '.github\hooks\beta.json' '{ "version": 1, "hooks": { "preToolUse": [ { "type": "command", "command": "echo beta-guard" } ] } }'
  Commit $b.Work $b.Bare 'one'

  $r = Call @('skills', 'sync', $a.Bare, $b.Bare)
  Require ($r.Exit -eq 1 -and $r.Json.sources.Count -eq 2) "two sources: $($r.Text)"
  $ra = Of $r $a.Bare; $rb = Of $r $b.Bare
  Require ($ra.kind -eq 'git' -and (($ra.added | Sort-Object) -join ',') -eq 'acme-modules,acme-naming') "A added: $($ra | ConvertTo-Json -Depth 5 -Compress)"
  Require ($rb.added -join ',' -eq 'beta-two') "B added: $($rb | ConvertTo-Json -Depth 5 -Compress)"
  Require ((($ra.agents | Sort-Object) -join ',') -eq '.claude/agents/lane-two.md,agents/lane-one.md,lane-four.md,lane-three.agent.md' -and $ra.agentsNote -match 'not installed as skills') "agents: $($ra.agents -join ',')"
  Require ((($ra.skippedFolders | Sort-Object) -join ',') -eq 'fixtures,tests') "skipped folders: $($ra.skippedFolders -join ',')"
  Require ($ra.refused.Count -eq 1 -and $ra.refused[0].file -eq 'bad-secret.md') "secret: $($ra.refused | ConvertTo-Json -Compress)"
  foreach ($n in 'lane-one', 'lane-two', 'lane-three', 'lane-four', 'acme-golden', 'acme-in-tests', 'acme-fixture', 'acme-db') { Require (-not (Test-Path (Join-Path $skills "$n.md"))) "$n was installed as a skill" }
  foreach ($n in 'acme-naming', 'acme-modules', 'beta-two') { Require (Test-Path (Join-Path $skills "$n.md")) "$n not installed" }
  Require ((Get-Content (Join-Path $skills 'acme-naming.md') -Raw) -match '# acme-naming') 'a SKILL.md folder is installed under its name'
  Require ($r.Json.remembered.saved -and (Sources $project).Count -eq 2) "both sources remembered: $((Sources $project) -join ';')"
  Write-Host 'ok   skills sync: two git sources in one call, both remembered; agents listed and not installed; tests, fixtures skipped; secret refused'

  # The first sync lists everything that would be installed, with the command each one runs; nothing is written.
  $ta = $ra.hooksAndMcp; $tb = $rb.hooksAndMcp
  Require ($ta.firstSync -and $ta.pending.Count -eq 2 -and (SameSet $ta.pending.runs 'PreToolUse (Bash): echo acme-guard', 'acme-docs: npx -y acme-docs-mcp')) "A hooks and MCP: $($ta | ConvertTo-Json -Depth 5 -Compress)"
  Require ($tb.firstSync -and $tb.pending.Count -eq 2 -and (SameSet $tb.pending.runs 'PreToolUse: echo beta-guard', 'beta-tool: node beta.js')) "B hooks and MCP: $($tb | ConvertTo-Json -Depth 5 -Compress)"
  Require ($tb.refused.Count -eq 1 -and $tb.refused[0].reason -match 'secret|key') "B leaky server not refused: $($tb.refused | ConvertTo-Json -Compress)"
  Require (($r.Json.next -join ' ') -match '--apply --agent claude' -and $r.Json.hooksAndMcpNote -match 'Nothing was written') "no terminal: the command to apply: $($r.Text)"
  foreach ($f in '.mcp.json', '.claude', '.vscode', '.github') { Require (-not (Test-Path (Join-Path $project $f))) "$f written without --apply" }
  Require (-not (Test-Path (Join-Path $skills 'acme-docs-mcp.md'))) 'an MCP server in the skills folder'
  Write-Host 'ok   skills sync: first sync lists each hook and MCP server with its command, writes nothing, prints the apply command'

  # Each source on its own: a change in A does not touch B's record. (The secret file leaves A.)
  Remove-Item (Join-Path $a.Work 'bad-secret.md')
  Skill $a.Work 'skills\acme-naming\SKILL.md' 'acme-naming' 'Rule two, changed.'
  Remove-Item (Join-Path $a.Work 'docs\sub\acme-modules.md')
  Commit $a.Work $a.Bare 'two'
  $r = Call @('skills', 'sync')
  Require ($r.Exit -eq 0 -and $r.Json.sources.Count -eq 2) "repeat with no argument: $($r.Text)"
  $ra = Of $r $a.Bare; $rb = Of $r $b.Bare
  Require ($ra.updated -join ',' -eq 'acme-naming' -and $ra.stale -join ',' -eq 'acme-modules') "A update and stale: $($ra | ConvertTo-Json -Depth 5 -Compress)"
  Require ($rb.updated.Count -eq 0 -and $rb.stale.Count -eq 0 -and $rb.unchanged -eq 1) "B untouched by a change in A: $($rb | ConvertTo-Json -Depth 5 -Compress)"
  Require (Test-Path (Join-Path $skills 'acme-modules.md')) 'a stale skill was deleted'
  Require ((Get-Content (Join-Path $skills 'acme-naming.md') -Raw) -match 'changed') 'update not written'
  $r = Call @('skills', 'sync')
  Require ((Of $r $a.Bare).stale -contains 'acme-modules' -and (Of $r $b.Bare).stale.Count -eq 0) "stale again: $($r.Text)"
  Require ((Sources $project).Count -eq 2) 'sources changed by a repeat'
  Write-Host 'ok   skills sync: a change in one source updates and marks stale only that source; the other is unchanged; stale kept'

  # --apply writes into Claude Code's own files, never into the skills folder.
  $r = Call @('skills', 'sync', '--apply', '--agent', 'claude')
  Require ($r.Exit -eq 0 -and $r.Json.agent -eq 'claude' -and $r.Json.applied.Count -eq 4) "apply claude: $($r.Text)"
  $settings = Json (Join-Path $project '.claude\settings.local.json')
  $hooks = @($settings.hooks.PreToolUse)
  Require ($hooks.Count -eq 2 -and (($hooks.hooks.command | Sort-Object) -join '|') -eq 'echo acme-guard|echo beta-guard' -and ($hooks | Where-Object { $_.matcher -eq 'Bash' }).hooks[0].command -eq 'echo acme-guard') "claude hooks: $($settings | ConvertTo-Json -Depth 6 -Compress)"
  $mcp = Json (Join-Path $project '.mcp.json')
  Require ($mcp.mcpServers.'acme-docs'.command -eq 'npx' -and $mcp.mcpServers.'beta-tool'.command -eq 'node' -and -not $mcp.mcpServers.leaky) ".mcp.json: $($mcp | ConvertTo-Json -Depth 6 -Compress)"
  Require (-not (Test-Path (Join-Path $project '.vscode')) -and -not (Test-Path (Join-Path $project '.github'))) 'claude apply wrote VS Code files'
  Require (-not (@(Get-ChildItem $skills -File).Name -match 'mcp|hook|settings')) 'something landed in the skills folder'
  Write-Host 'ok   skills sync --apply --agent claude: hooks into .claude/settings.local.json, servers into .mcp.json'

  # Later syncs show only what changed: nothing now; then a changed server and a new hook in A.
  $r = Call @('skills', 'sync')
  Require ($r.Exit -eq 0 -and (Of $r $a.Bare).hooksAndMcp.pending.Count -eq 0 -and (Of $r $b.Bare).hooksAndMcp.pending.Count -eq 0 -and -not (Of $r $a.Bare).hooksAndMcp.firstSync -and -not $r.Json.next) "second sync lists nothing: $($r.Text)"
  Put $a.Work '.mcp.json' '{ "mcpServers": { "acme-docs": { "command": "npx", "args": ["-y", "acme-docs-mcp", "--v2"] } } }'
  Put $a.Work '.claude\settings.json' '{ "hooks": { "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "echo acme-guard" } ] } ], "SessionStart": [ { "hooks": [ { "type": "command", "command": "echo acme-start" } ] } ] } }'
  Commit $a.Work $a.Bare 'three'
  $r = Call @('skills', 'sync')
  $p = @((Of $r $a.Bare).hooksAndMcp.pending)
  Require ($p.Count -eq 2 -and (SameSet ($p | ForEach-Object { "$($_.status) $($_.runs)" }) 'changed acme-docs: npx -y acme-docs-mcp --v2', 'new SessionStart: echo acme-start')) "only the changes: $($p | ConvertTo-Json -Compress)"
  Require ((Of $r $b.Bare).hooksAndMcp.pending.Count -eq 0 -and (Of $r $a.Bare).hooksAndMcp.unchanged -eq 1) "B has no change: $($r.Text)"
  Write-Host 'ok   skills sync: the second sync lists nothing; after a change only the changed server and the new hook'

  # Apply to VS Code / Copilot: their files, and what was applied for Claude is written there too.
  $r = Call @('skills', 'sync', '--apply', '--agent', 'vscode')
  Require ($r.Exit -eq 0 -and $r.Json.agent -eq 'vscode' -and $r.Json.applied.Count -eq 5) "apply vscode: $($r.Text)"
  $vs = Json (Join-Path $project '.vscode\mcp.json')
  Require ($vs.servers.'acme-docs'.args -contains '--v2' -and $vs.servers.'acme-docs'.type -eq 'stdio' -and $vs.servers.'beta-tool'.command -eq 'node' -and -not $vs.servers.leaky) ".vscode/mcp.json: $($vs | ConvertTo-Json -Depth 6 -Compress)"
  $gh = Json (Join-Path $project '.github\hooks\oml-skills.json')
  Require ($gh.version -eq 1 -and $gh.hooks.preToolUse.Count -eq 2 -and $gh.hooks.sessionStart[0].command -eq 'echo acme-start') "copilot hooks file: $($gh | ConvertTo-Json -Depth 6 -Compress)"
  Require (-not (Test-Path (Join-Path $project '.github\hooks\oml.json'))) "wrote oml's own hook file"
  $mcp = Json (Join-Path $project '.mcp.json')
  Require ($mcp.mcpServers.'acme-docs'.args.Count -eq 2) 'the Claude file changed by a VS Code apply'
  $r = Call @('skills', 'sync', '--apply', '--agent', 'claude')
  Require ($r.Exit -eq 0 -and $r.Json.applied.Count -eq 2 -and (Json (Join-Path $project '.mcp.json')).mcpServers.'acme-docs'.args -contains '--v2' -and @((Json (Join-Path $project '.claude\settings.local.json')).hooks.SessionStart).Count -eq 1) "claude gets the changed server and the new hook: $($r.Text)"
  Write-Host 'ok   skills sync --apply --agent vscode: servers into .vscode/mcp.json, hooks into .github/hooks/oml-skills.json; the changed server reaches Claude Code on request'

  # A server of the same name with other settings is never overwritten; a broken file changes nothing.
  $p2 = NewProject 'project2'; Set-Location $p2
  Set-Content (Join-Path $p2 '.mcp.json') '{ "mcpServers": { "acme-docs": { "command": "mine" } } }'
  $r = Call @('skills', 'sync', $b.Bare, '--apply', '--agent', 'claude')
  Require ($r.Exit -eq 0 -and $r.Json.hooksAndMcpNote -match 'Held' -and -not (Test-Path (Join-Path $p2 '.claude'))) "a source named just now is not applied in the same call: $($r.Text)"
  $r = Call @('skills', 'sync', $a.Bare, '--apply', '--agent', 'claude')
  Require ($r.Exit -eq 0 -and $r.Json.hooksAndMcpNote -match 'Held') "A held: $($r.Text)"
  $r = Call @('skills', 'sync', '--apply', '--agent', 'claude')
  Require ($r.Exit -eq 1 -and ($r.Json.applied | Where-Object notInstalled).notInstalled -match 'already has a server named .acme-docs.' -and (Json (Join-Path $p2 '.mcp.json')).mcpServers.'acme-docs'.command -eq 'mine') "an existing server is kept: $($r.Text)"
  Require ((Json (Join-Path $p2 '.mcp.json')).mcpServers.'beta-tool'.command -eq 'node') 'the other servers were written'
  $p3 = NewProject 'project3'; Set-Location $p3
  Put $p3 '.claude\settings.local.json' '{ not json'
  $r = Call @('skills', 'sync', $b.Bare)
  $r = Call @('skills', 'sync', '--apply', '--agent', 'claude')
  Require ($r.Exit -eq 2 -and $r.Json.hooksAndMcpError -match 'not valid JSON' -and -not (Test-Path (Join-Path $p3 '.mcp.json'))) "a broken file changes nothing: $($r.Text)"
  $r = Call @('skills', 'sync', '--apply')
  Require ($r.Exit -eq 2 -and $r.Json.hooksAndMcpError -match '--apply needs the agent tool: oml skills sync --apply --agent claude') "--apply without an agent: $($r.Text)"
  Write-Host 'ok   skills sync: a source named in this call is held until the next; an existing server is kept; a broken config changes nothing; --apply names the missing --agent'

  # A person at the keyboard (--ask): the list, then the agent tool; skip declines until the source changes it.
  $p4 = NewProject 'project4'; Set-Location $p4
  $r = Call @('skills', 'sync', $b.Bare) "2`n"
  Require ($r.Exit -eq 0 -and $r.Text -match 'First sync of' -and $r.Text -match 'echo beta-guard' -and $r.Text -match 'The same as: oml skills sync --apply --agent copilot') "asked: $($r.Text)"
  Require ((Json (Join-Path $p4 '.github\hooks\oml-skills.json')).hooks.preToolUse[0].command -eq 'echo beta-guard' -and (Json (Join-Path $p4 '.vscode\mcp.json')).servers.'beta-tool'.command -eq 'node') 'the answer was not applied'
  $p5 = NewProject 'project5'; Set-Location $p5
  $r = Call @('skills', 'sync', $b.Bare) "4`n"
  Require ($r.Exit -eq 0 -and $r.Json.hooksAndMcpNote -match 'Nothing installed' -and -not (Test-Path (Join-Path $p5 '.vscode')) -and -not (Test-Path (Join-Path $p5 '.mcp.json'))) "skip: $($r.Text)"
  $r = Call @('skills', 'sync')
  Require ((Of $r $b.Bare).hooksAndMcp.pending.Count -eq 0 -and -not $r.Json.next) "declined entries are not listed again: $($r.Text)"
  Write-Host 'ok   skills sync --ask: lists the entries, asks for the agent tool, writes into its files; skip is remembered'

  # 2.7 and earlier: one source in teamRules.source, and sync.json with one source.
  $env:LOCALAPPDATA = Join-Path $Tmp 'la-2'
  $skills = Join-Path $env:LOCALAPPDATA 'oml-cli\skills'
  $old = Join-Path $Tmp 'old-source'
  Skill $old 'acme-old.md' 'acme-old'
  $text = (Get-Content (Join-Path $old 'acme-old.md') -Raw)
  New-Item -ItemType Directory -Force $skills | Out-Null
  Set-Content (Join-Path $skills 'acme-old.md') $text -NoNewline
  $hash = ([BitConverter]::ToString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($text -replace "`r`n", "`n")))) -replace '-', '')
  Set-Content (Join-Path $skills 'sync.json') (@{ source = (Resolve-Path $old).Path; files = @{ 'acme-old' = $hash } } | ConvertTo-Json)
  $p6 = NewProject 'project6'; Set-Location $p6
  Set-Content (Join-Path $p6 '.oml\oml-config.json') ('{ "version": 1, "teamRules": { "source": ' + (ConvertTo-Json (Resolve-Path $old).Path) + ' } }')
  $r = Call @('skills', 'sync')
  Require ($r.Exit -eq 0 -and $r.Json.sources.Count -eq 1 -and $r.Json.sources[0].unchanged -eq 1 -and $r.Json.sources[0].conflicts.Count -eq 0) "the old config key and sync.json: $($r.Text)"
  Require ((Json (Join-Path $skills 'sync.json')).sources) 'sync.json not written in the new form'
  Write-Host 'ok   skills sync: teamRules.source and the one-source sync.json of 2.7 still work'

  # A folder source: --dry-run, a local skill (conflict, --force), a missing git, credentials in a URL.
  $env:LOCALAPPDATA = Join-Path $Tmp 'la-3'
  $skills = Join-Path $env:LOCALAPPDATA 'oml-cli\skills'
  $p7 = NewProject 'project7'; Set-Location $p7
  $src = Join-Path $Tmp 'shared'
  Skill $src 'acme-own.md' 'acme-own' 'The source rule.'
  Skill $src 'acme-new.md' 'acme-new'
  Skill (Join-Path $Tmp 'local') 'mine.md' 'acme-own' 'My own rule.'
  $null = Call @('skills', 'add', (Join-Path $Tmp 'local\mine.md'))
  $r = Call @('skills', 'sync', $src, '--dry-run')
  Require ($r.Exit -eq 1 -and $r.Json.dryRun -and $r.Json.sources[0].added -contains 'acme-new' -and $r.Json.sources[0].conflicts[0].name -eq 'acme-own' -and $r.Json.sources[0].conflicts[0].reason -match '--force') "dry run: $($r.Text)"
  Require (-not (Test-Path (Join-Path $skills 'acme-new.md')) -and -not ((Get-Content (Join-Path $p7 '.oml\oml-config.json') -Raw) -match 'skills')) 'a dry run installed or remembered something'
  $r = Call @('skills', 'sync', $src)
  Require ($r.Exit -eq 1 -and (Get-Content (Join-Path $skills 'acme-own.md') -Raw) -match 'My own rule') 'a local skill was replaced without --force'
  $r = Call @('skills', 'sync', '--force')
  Require ($r.Exit -eq 0 -and $r.Json.sources[0].updated -contains 'acme-own' -and (Get-Content (Join-Path $skills 'acme-own.md') -Raw) -match 'The source rule') "--force: $($r.Text)"
  $env:PATH = (Join-Path $Tmp 'empty-path'); New-Item -ItemType Directory -Force $env:PATH | Out-Null
  $r = Call @('skills', 'sync', 'https://git.example.test/team/skills.git')
  $env:PATH = $savedPath
  Require ($r.Exit -eq 2 -and $r.Json.sources[0].error -match 'git is not installed' -and $r.Json.sources[0].error -match 'sync <folder>') "no git: $($r.Text)"
  $r = Call @('skills', 'sync', 'https://user:hunter2@git.example.test/team/skills.git')
  Require ($r.Exit -eq 2 -and $r.Text -match 'credentials') "credentials in URL: $($r.Text)"
  Require ((Sources $p7).Count -eq 1) 'a failed source was remembered'
  Write-Host 'ok   skills sync (folder): --dry-run, local skill conflict and --force, no git gives the fix, credentials in a URL refused, a failed source not remembered'
}
finally {
  $env:PATH = $savedPath; $env:LOCALAPPDATA = $savedLocal
  Pop-Location
  Remove-TestWorkFolder $Tmp
}
