# oml upskill collect: the mechanical half of the upskill skill. A made-up home folder holds session histories of one project
# in the formats of Claude Code, Qwen Code, GitHub Copilot CLI, Codex and Cursor (and of other projects that must not count);
# a made-up usage log holds oml's side. Checks: every harness found and counted, the other project and a session of another
# folder left out, the counts per pattern (failed, repeated, retried, refused, long outputs, corrections and their streak,
# the same prompt again, interruptions, slash commands), the same question asked again found whatever its length and however
# common its words (no word or candidate cap), secrets, addresses and the user folder masked in the report and in
# the working files, --examples and --top limits that say how many exist, --write (prompt files of at most 90,000 characters,
# collect.json, .git/info/exclude), the usage-log part, the exit codes (usage error 2, no history 1), and the help text.
# Local only: it reads nothing outside the folders below, and it starts no server, Service Studio or network call.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Tmp = New-TestFolder $Tmp 'upskill'
$saved = @{}; foreach ($n in 'LOCALAPPDATA', 'CLAUDE_SESSION_ID', 'CLAUDE_CODE_SESSION_ID') { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
try {
function Require($condition, $message) { if (-not $condition) { throw "upskill: $message" } }
function Line($o) { $o | ConvertTo-Json -Compress -Depth 12 }
function Write-Lines([string]$path, [string[]]$lines) {
  New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
  [IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
}
function Collect([string[]]$more) {
  $all = & $Oml upskill collect @more 2>&1; $exit = $LASTEXITCODE
  $text = (@($all | Where-Object { $_ -isnot [Management.Automation.ErrorRecord] }) | Out-String)
  [pscustomobject]@{ Exit = $exit; Text = $text; Json = try { $text | ConvertFrom-Json } catch { $null } }
}
foreach ($n in 'CLAUDE_SESSION_ID', 'CLAUDE_CODE_SESSION_ID') { [Environment]::SetEnvironmentVariable($n, $null) }

# ---- the made-up machine ----
$proj = Join-Path $Tmp 'proj\Orders'
New-Item -ItemType Directory -Force (Join-Path $proj '.git') | Out-Null
$home1 = Join-Path $Tmp 'home'
$cwd = 'C:\proj\Orders'
$secretPrompt = 'you forgot the login: password=Sup3rS3cret!x token ghp_1234567890abcdefghijklmnopqrstuvwxyzAB at https://prod.example.com mail me@example.com from C:\Users\jdoe\work'

function ClaudeUser($ts, $content, $extra = @{}) {
  $o = [ordered]@{ type = 'user'; timestamp = $ts; sessionId = 'sess-claude-1'; cwd = $cwd; message = [ordered]@{ role = 'user'; content = $content } }
  foreach ($k in $extra.Keys) { $o[$k] = $extra[$k] }
  Line $o
}
function ClaudeUse($ts, $id, $command) { Line ([ordered]@{ type = 'assistant'; timestamp = $ts; sessionId = 'sess-claude-1'; cwd = $cwd; message = [ordered]@{ role = 'assistant'; content = @(@{ type = 'tool_use'; id = $id; name = 'Bash'; input = @{ command = $command } }) } }) }
function ClaudeResult($ts, $id, $text, [bool]$err) { ClaudeUser $ts @(@{ type = 'tool_result'; tool_use_id = $id; content = $text; is_error = $err }) }

$claude = @(
  (ClaudeUser '2026-11-01T09:00:00Z' $secretPrompt),
  (ClaudeUser '2026-11-01T10:00:00Z' 'please add a customer screen'),
  (ClaudeUse '2026-11-01T10:01:00Z' 't1' 'oml spec check a.json'),
  (ClaudeResult '2026-11-01T10:01:05Z' 't1' 'Error: unknown key bogus' $true),
  (ClaudeUse '2026-11-01T10:02:00Z' 't2' 'oml spec check a.json'),
  (ClaudeResult '2026-11-01T10:02:05Z' 't2' 'Error: unknown key bogus' $true),
  (ClaudeUse '2026-11-01T10:03:00Z' 't3' 'oml spec check a.json'),
  (ClaudeResult '2026-11-01T10:03:05Z' 't3' 'ok' $false),
  (ClaudeUse '2026-11-01T10:04:00Z' 't4' 'oml apply x.json'),
  (ClaudeResult '2026-11-01T10:04:05Z' 't4' "The user doesn't want to proceed with this tool use." $true),
  (ClaudeUse '2026-11-01T10:05:00Z' 't5' 'oml inspect big.oml'),
  (ClaudeResult '2026-11-01T10:05:05Z' 't5' ('x' * 30000) $false),
  (ClaudeUser '2026-11-01T10:10:00Z' 'still broken, the screen does not show the name'),
  (ClaudeUser '2026-11-01T10:12:00Z' 'still broken again, same error'),
  (ClaudeUser '2026-11-02T09:00:00Z' 'run the checks and show me'),
  (ClaudeUser '2026-11-03T09:00:00Z' 'Run the checks and show me.'),
  (ClaudeUser '2026-11-04T09:00:00Z' 'run the  checks and show me'),
  (ClaudeUser '2026-11-04T09:30:00Z' '<command-name>/clear</command-name>'),
  (ClaudeUser '2026-11-04T09:31:00Z' @(@{ type = 'text'; text = '[Request interrupted by user]' })),
  (ClaudeUser '2026-11-04T09:32:00Z' 'ignore me, a subagent prompt' @{ isSidechain = $true }),
  (ClaudeUser '2026-11-04T09:33:00Z' 'meta text of the harness' @{ isMeta = $true })
)
Write-Lines (Join-Path $home1 '.claude\projects\C--proj-Orders\sess-claude-1.jsonl') $claude
# Another project whose folder name only contains ours, and a folder named like ours whose sessions ran somewhere else.
Write-Lines (Join-Path $home1 '.claude\projects\C--other-Orders2\x.jsonl') @((Line ([ordered]@{ type = 'user'; timestamp = '2026-11-01T09:00:00Z'; sessionId = 'x'; cwd = 'C:\other\Orders2'; message = @{ role = 'user'; content = 'other project, must not count' } })))
Write-Lines (Join-Path $home1 '.claude\projects\C--elsewhere-Orders\y.jsonl') @((Line ([ordered]@{ type = 'user'; timestamp = '2026-11-01T09:00:00Z'; sessionId = 'y'; cwd = 'C:\elsewhere\Billing'; message = @{ role = 'user'; content = 'wrong folder, must not count' } })))

Write-Lines (Join-Path $home1 '.qwen\projects\c--proj-orders\chats\q1.jsonl') @(
  (Line ([ordered]@{ type = 'user'; provenance = 'real_user'; timestamp = '2026-11-05T09:00:00Z'; sessionId = 'sess-qwen-1'; cwd = $cwd; message = @{ role = 'user'; parts = @(@{ text = 'qwen prompt here' }) } })),
  (Line ([ordered]@{ type = 'assistant'; timestamp = '2026-11-05T09:01:00Z'; sessionId = 'sess-qwen-1'; cwd = $cwd; message = @{ role = 'model'; parts = @(@{ functionCall = @{ id = 'c1'; name = 'run_shell_command'; args = @{ command = 'dotnet build' } } }) } })),
  (Line ([ordered]@{ type = 'tool_result'; timestamp = '2026-11-05T09:01:30Z'; sessionId = 'sess-qwen-1'; cwd = $cwd; message = @{ role = 'user'; parts = @(@{ functionResponse = @{ id = 'c1'; name = 'run_shell_command'; response = @{ output = "Command: dotnet build`nExit Code: 1`nerror CS1002" } } }) } })),
  (Line ([ordered]@{ type = 'user'; provenance = 'system'; subtype = 'notification'; timestamp = '2026-11-05T09:02:00Z'; sessionId = 'sess-qwen-1'; cwd = $cwd; message = @{ role = 'user'; parts = @(@{ text = 'background task done' }) } }))
)

Write-Lines (Join-Path $home1 '.copilot\session-state\c1\events.jsonl') @(
  (Line ([ordered]@{ type = 'session.start'; timestamp = '2026-11-06T09:00:00Z'; data = @{ sessionId = 'c1'; context = @{ cwd = $cwd } } })),
  (Line ([ordered]@{ type = 'user.message'; timestamp = '2026-11-06T09:00:10Z'; data = @{ content = 'copilot prompt here' } })),
  (Line ([ordered]@{ type = 'tool.execution_start'; timestamp = '2026-11-06T09:00:20Z'; data = @{ toolCallId = 'k1'; toolName = 'powershell'; arguments = @{ command = 'oml publish M.oml' } } })),
  (Line ([ordered]@{ type = 'tool.execution_complete'; timestamp = '2026-11-06T09:00:21Z'; data = @{ toolCallId = 'k1'; success = $false; error = @{ message = 'Denied by preToolUse hook'; code = 'denied' } } }))
)
Set-Content (Join-Path $home1 '.copilot\session-state\c1\workspace.yaml') "cwd: $cwd`n"

Write-Lines (Join-Path $home1 '.codex\sessions\2026\11\07\rollout-1.jsonl') @(
  (Line ([ordered]@{ timestamp = '2026-11-07T09:00:00Z'; type = 'session_meta'; payload = @{ id = 'sess-codex-1'; cwd = $cwd } })),
  (Line ([ordered]@{ timestamp = '2026-11-07T09:00:05Z'; type = 'event_msg'; payload = @{ type = 'user_message'; message = 'codex prompt here' } })),
  (Line ([ordered]@{ timestamp = '2026-11-07T09:00:10Z'; type = 'response_item'; payload = @{ type = 'function_call'; name = 'shell'; call_id = 'x1'; arguments = '{"command":["oml","apply","s.json"]}' } })),
  (Line ([ordered]@{ timestamp = '2026-11-07T09:00:11Z'; type = 'response_item'; payload = @{ type = 'function_call_output'; call_id = 'x1'; output = '{"output":"bad spec","metadata":{"exit_code":1}}' } }))
)

Write-Lines (Join-Path $home1 '.cursor\projects\c-proj-Orders\agent-transcripts\a1\a1.jsonl') @(
  (Line ([ordered]@{ role = 'user'; message = @{ content = @(@{ type = 'text'; text = "<user_query>`ncursor prompt here`n</user_query>" }) } }))
)

# Cursor's transcripts hold no dates: the file time is used, so set it.
$cursorFile = Join-Path $home1 '.cursor\projects\c-proj-Orders\agent-transcripts\a1\a1.jsonl'
(Get-Item $cursorFile).LastWriteTimeUtc = [datetime]::Parse('2026-11-07T12:00:00Z').ToUniversalTime()

$usage = Join-Path $Tmp 'usage.jsonl'
Write-Lines $usage @(
  '{"ts":"2026-11-01T10:00:00.000Z","cmd":"spec check","exit":1,"ms":5,"session":"aaaa","error":"Unknown key bogus"}',
  '{"ts":"2026-11-01T10:01:00.000Z","cmd":"spec check","exit":1,"ms":5,"session":"aaaa","error":"Unknown key bogus"}',
  '{"ts":"2026-11-02T10:00:00.000Z","cmd":"spec check","exit":1,"ms":5,"session":"bbbb","error":"Unknown key bogus"}',
  '{"ts":"2026-11-02T10:01:00.000Z","cmd":"inspect","exit":0,"ms":9,"session":"bbbb"}'
)

# ---- 1. what is found: every harness, the right project only ----
$r = Collect @('--dir', $proj, '--home', $home1, '--file', $usage)
Require ($r.Exit -eq 0 -and $r.Json) "collect: exit $($r.Exit) $($r.Text)"
$j = $r.Json
$found = @($j.sources | ForEach-Object { $_.harness } | Sort-Object)
Require (($found -join ',') -eq 'claude,codex,copilot,cursor,qwen') "sources: $($found -join ',')"
Require ((@($j.missing | ForEach-Object { $_.harness } | Sort-Object) -join ',') -eq 'gemini,vscode') "missing: $(($j.missing | ConvertTo-Json -Compress))"
Require ($j.prompts.total -eq 11) "prompts.total $($j.prompts.total), wanted 11 (7 Claude, 1 each Qwen, Copilot, Codex, Cursor)"
Require ($r.Text -notmatch 'must not count|ignore me|meta text|background task') 'a prompt of another project, a sidechain, a meta line or a system notification was counted'
Require ($j.prompts.byHarness.claude -eq 7 -and $j.prompts.byHarness.qwen -eq 1 -and $j.prompts.byHarness.cursor -eq 1) "byHarness $($j.prompts.byHarness | ConvertTo-Json -Compress)"
Require ($j.prompts.from -eq '2026-11-01' -and $j.prompts.to -eq '2026-11-07') "range $($j.prompts.from) $($j.prompts.to)"
Require ($j.prompts.interrupted -eq 1) "interrupted $($j.prompts.interrupted)"
Require (@($j.prompts.slashCommands.items | Where-Object { $_.name -eq 'clear' -and $_.count -eq 1 }).Count -eq 1) 'slash command /clear not counted'
Require ($j.prompts.weighted.basis -match 'third') "a young history weights its last third: $($j.prompts.weighted | ConvertTo-Json -Compress)"
Write-Host 'ok   upskill: five harnesses found, the other project, a foreign folder, a sidechain and meta lines left out, range, interruptions, slash commands'

# ---- 2. the counts per pattern ----
$p = $j.patterns
Require ($p.failedCommands.count -eq 4 -and $p.failedCommands.ofCalls -eq 8) "failedCommands $($p.failedCommands.count) of $($p.failedCommands.ofCalls)"
Require ($p.failedCommands.repeated.of -eq 1 -and $p.failedCommands.repeated.items[0].command -eq 'oml spec check' -and $p.failedCommands.repeated.items[0].count -eq 2) "repeated $($p.failedCommands.repeated | ConvertTo-Json -Compress -Depth 5)"
Require ($p.retries.count -eq 1 -and $p.retries.passedAfter -eq 1) "retries $($p.retries | ConvertTo-Json -Compress -Depth 4)"
Require ($p.refusals.count -eq 2) "refusals $($p.refusals.count)"
Require ($p.longOutputs.count -eq 1 -and $p.longOutputs.totalChars -eq 30000) "longOutputs $($p.longOutputs.count) $($p.longOutputs.totalChars)"
Require ($p.corrections.count -eq 3 -and $p.corrections.kinds.stillBroken -eq 2 -and $p.corrections.kinds.toldYou -eq 1) "corrections $($p.corrections | ConvertTo-Json -Compress -Depth 4)"
Require ($p.corrections.streaks -eq 1 -and $p.corrections.longestStreak -eq 2) "streaks $($p.corrections.streaks) longest $($p.corrections.longestStreak)"
Require ($p.repeatedPrompts.count -eq 2 -and $p.repeatedPrompts.groups.of -eq 1 -and $p.repeatedPrompts.groups.items[0].times -eq 3) "repeatedPrompts $($p.repeatedPrompts | ConvertTo-Json -Compress -Depth 5)"
Require ($p.askedAgain.count -eq 0) "askedAgain $($p.askedAgain.count)"
Require ($j.oml.runs -eq 4 -and $j.oml.failures -eq 3 -and $j.oml.repeatedFailures.of -eq 1 -and $j.oml.repeatedFailures.items[0].count -eq 3) "oml part $($j.oml | ConvertTo-Json -Compress -Depth 5)"
Write-Host 'ok   upskill: failed, repeated, retried, refused, long outputs, corrections and streak, the same prompt again, the usage log'

# ---- 3. secrets stay out of the report ----
foreach ($secret in 'Sup3rS3cret', 'ghp_1234567890', 'prod.example.com', 'me@example.com', 'jdoe') {
  Require (-not $r.Text.Contains($secret)) "the report holds '$secret'"
}
Require ($r.Text.Contains('[REDACTED]') -and $r.Text.Contains('[host]') -and $r.Text.Contains('[email]') -and $r.Text.Contains('[user]')) 'the masks are missing from the example'
Write-Host 'ok   upskill: password, token, host, email and user folder masked in the examples'

# ---- 4. limits say how many there are ----
$r1 = Collect @('--dir', $proj, '--home', $home1, '--file', $usage, '--examples', '1', '--top', '1', '--example-chars', '10')
Require ($r1.Exit -eq 0) "limits: exit $($r1.Exit)"
$c = $r1.Json.patterns.corrections
Require (@($c.examples).Count -eq 1 -and $c.examplesOf -eq 3 -and $c.count -eq 3) "examples limit: $($c | ConvertTo-Json -Compress -Depth 4)"
Require ($c.examples[0].cut -eq $true -and $c.examples[0].text.Length -eq 10 -and $c.examples[0].chars -gt 10) 'a cut example does not say it was cut'
Require ($r1.Json.patterns.failedCommands.repeated.shown -eq 1 -and $r1.Json.limits.examples -eq 1) 'limits not reported'
$r0 = Collect @('--dir', $proj, '--home', $home1, '--file', $usage, '--examples', '0')
Require (@($r0.Json.patterns.corrections.examples).Count -eq 0 -and $r0.Json.patterns.corrections.count -eq 3) 'counts only: --examples 0'
Write-Host 'ok   upskill: --examples, --top and --example-chars limit the lists and say how many exist'

# ---- 5. --write: the working files ----
$w = Collect @('--dir', $proj, '--home', $home1, '--file', $usage, '--write')
Require ($w.Exit -eq 0 -and $w.Json.written.prompts -eq 11) "write: exit $($w.Exit) $($w.Text)"
$dir = Join-Path $proj '.upskill'
$file = Join-Path $dir 'prompts-001.txt'
Require ((Test-Path $file) -and (Test-Path (Join-Path $dir 'collect.json'))) 'the working files are missing'
$text = Get-Content $file -Raw
Require ($text.Contains('please add a customer screen') -and $text.Contains('=== 2026-11-01 09:00 claude') -and -not $text.Contains('Sup3rS3cret') -and -not $text.Contains('jdoe') -and -not $text.Contains('prod.example.com')) 'prompts-001.txt: missing prompt or an unmasked secret'
Require ($text.IndexOf('2026-11-01 09:00') -lt $text.IndexOf('2026-11-07 09:00')) 'prompts are not oldest first'
Require ((Get-Content (Join-Path $proj '.git\info\exclude') -Raw) -match '(?m)^/\.upskill/$') '.upskill is not in .git/info/exclude'
$again = Collect @('--dir', $proj, '--home', $home1, '--file', $usage, '--write')
Require ($again.Json.written.gitExclude -match 'already') 'a second --write added the exclude line again'
Require (@((Get-Content (Join-Path $proj '.git\info\exclude')) | Where-Object { $_ -eq '/.upskill/' }).Count -eq 1) 'the exclude line is there twice'
# A long history splits into files of at most 90,000 characters; a prompt is never split.
$big = @(); for ($i = 0; $i -lt 400; $i++) { $big += (ClaudeUser ('2026-12-01T{0:00}:{1:00}:00Z' -f [int][math]::Floor($i / 60), ($i % 60)) ("long prompt number $i " + ('word ' * 100))) }
$home2 = Join-Path $Tmp 'home2'
Write-Lines (Join-Path $home2 '.claude\projects\C--proj-Orders\big.jsonl') $big
$b = Collect @('--dir', $proj, '--home', $home2, '--file', $usage, '--out', (Join-Path $Tmp 'out'))
Require ($b.Exit -eq 0 -and @($b.Json.written.promptFiles).Count -ge 2 -and $b.Json.written.prompts -eq 400) "split: $($b.Text)"
foreach ($f in @($b.Json.written.promptFiles)) { Require ($f.chars -le 90000) "$($f.file) has $($f.chars) characters" }
Write-Host 'ok   upskill: --write: oldest first, secrets masked, files of at most 90,000 characters, git exclude added once'

# ---- 5b. credentials in shell forms, keys of commands without a program, files of a shared folder ----
$home3 = Join-Path $Tmp 'home3'
$sh = @(
  (ClaudeUser '2026-11-03T09:00:00Z' 'run some commands'),
  (ClaudeUse '2026-11-03T09:01:00Z' 'u1' 'curl -u admin:S3cretPass http://localhost:8080/api/items'),
  (ClaudeResult '2026-11-03T09:01:05Z' 'u1' 'Error: 401' $true),
  (ClaudeUse '2026-11-03T09:02:00Z' 'u2' 'mysql -u root -pHunter22 app'),
  (ClaudeResult '2026-11-03T09:02:05Z' 'u2' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:03:00Z' 'u3' 'net use Z: \srv\share Passw0rd /user:dom\bob'),
  (ClaudeResult '2026-11-03T09:03:05Z' 'u3' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:10:00Z' 'u10' 'net use \\srv\share Passw0rdA /user:dom\bob'),
  (ClaudeResult '2026-11-03T09:10:05Z' 'u10' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:11:00Z' 'u11' 'net use Y: \\srv\share /user:bob Passw0rdB'),
  (ClaudeResult '2026-11-03T09:11:05Z' 'u11' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:12:00Z' 'u12' 'net use * \\srv\share Passw0rdC'),
  (ClaudeResult '2026-11-03T09:12:05Z' 'u12' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:13:00Z' 'u13' 'curl -u "admin:QuotedPw1" http://localhost:8080/q'),
  (ClaudeResult '2026-11-03T09:13:05Z' 'u13' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:14:00Z' 'u14' 'curl --user ''svc:SingleQ22'' http://localhost:8080/s'),
  (ClaudeResult '2026-11-03T09:14:05Z' 'u14' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:15:00Z' 'u15' 'curl -uadmin:Attach33 http://localhost:8080/a'),
  (ClaudeResult '2026-11-03T09:15:05Z' 'u15' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:16:00Z' 'u16' 'mysql -h db -P3306 -u root -pHunter23 app'),
  (ClaudeResult '2026-11-03T09:16:05Z' 'u16' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:17:00Z' 'u17' 'Get-ChildItem -Path src -Recurse; Select-String -Pattern foo x.txt'),
  (ClaudeResult '2026-11-03T09:17:05Z' 'u17' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:18:00Z' 'u18' 'ssh -p2222 build-host; gcc -pthread x.c'),
  (ClaudeResult '2026-11-03T09:18:05Z' 'u18' 'Error: denied' $true),
  (ClaudeUse '2026-11-03T09:04:00Z' 'u4' '$r = Invoke-RestMethod http://localhost:5000/a; $r.items'),
  (ClaudeResult '2026-11-03T09:04:05Z' 'u4' 'Error: refused' $true),
  (ClaudeUse '2026-11-03T09:05:00Z' 'u5' '$cfg = Get-Content x.json | ConvertFrom-Json'),
  (ClaudeResult '2026-11-03T09:05:05Z' 'u5' 'ok' $false)
)
Write-Lines (Join-Path $home3 '.claude\projects\C--proj-Orders\shell.jsonl') $sh
$s3 = Collect @('--dir', $proj, '--home', $home3, '--file', $usage)
Require ($s3.Exit -eq 0 -and $s3.Json) "shell forms: exit $($s3.Exit) $($s3.Text)"
foreach ($secret in 'S3cretPass', 'Hunter22', 'Passw0rd', 'Passw0rdA', 'Passw0rdB', 'Passw0rdC', 'QuotedPw1', 'SingleQ22', 'Attach33', 'Hunter23') { Require (-not $s3.Text.Contains($secret)) "the report holds '$secret'" }
# Options that only start with p, and -p of other programs, are not passwords and stay as they were; the mysql -P (port) too.
foreach ($keep in '-Path src', '-Pattern foo', 'ssh -p2222', 'gcc -pthread', '-P3306') { Require ($s3.Text.Contains($keep)) "the report lost '$keep': $($s3.Text)" }
Require (@($s3.Json.patterns.retries.byCommand.items | Where-Object { $_.command -notin 'curl', 'net', 'mysql', 'Get-ChildItem', 'ssh' }).Count -eq 0) "unrelated commands without a program count as retries: $($s3.Json.patterns.retries | ConvertTo-Json -Compress -Depth 4)"
Require ($s3.Json.sources[0].files -eq 1) "sources[0].files $($s3.Json.sources[0].files)"
Write-Host 'ok   upskill: -u, -pSECRET and net use passwords masked, $-commands keep separate keys, files counted per project'

# ---- 5c. askedAgain is exact: words found in more than 300 prompts and prompts of more than 400 words still count ----
# 320 prompts share change, module and screen (each in 322 prompts); a question asked again whose only long words are those
# three, and a 450-word prompt sent again with one word changed. Each pair is in two sessions, a day apart.
$home4 = Join-Path $Tmp 'home4'
$asked = @(); for ($i = 0; $i -lt 320; $i++) { $asked += (ClaudeUser ('2026-11-09T{0:00}:{1:00}:00Z' -f [int][math]::Floor($i / 60), ($i % 60)) ("change module screen q${i}a q${i}b q${i}c q${i}d q${i}e q${i}f") @{ sessionId = 'sess-fill' }) }
$long = @(1..450 | ForEach-Object { "w$_" })
$asked += (ClaudeUser '2026-11-10T09:00:00Z' 'change the module screen for top now' @{ sessionId = 'sess-a' })
$asked += (ClaudeUser '2026-11-11T09:00:00Z' 'change the module screen for top now ok' @{ sessionId = 'sess-b' })
$asked += (ClaudeUser '2026-11-12T09:00:00Z' ($long -join ' ') @{ sessionId = 'sess-c' })
$asked += (ClaudeUser '2026-11-13T09:00:00Z' ((@($long[0..448]) + 'zz') -join ' ') @{ sessionId = 'sess-d' })
Write-Lines (Join-Path $home4 '.claude\projects\C--proj-Orders\asked.jsonl') $asked
$a4 = Collect @('--dir', $proj, '--home', $home4, '--file', $usage)
$aa = $a4.Json.patterns.askedAgain
Require ($a4.Exit -eq 0 -and $aa.count -eq 2 -and $aa.compared -eq 324) "askedAgain counts every pair (2 of 324 prompts): $($aa | ConvertTo-Json -Compress -Depth 4)"
Require (@($aa.examples | Where-Object { $_.detail -eq 'asked before on 2026-11-10' }).Count -eq 1 -and @($aa.examples | Where-Object { $_.detail -eq 'asked before on 2026-11-12' }).Count -eq 1) "askedAgain names the earlier prompt: $($aa.examples | ForEach-Object detail)"
Write-Host 'ok   upskill: askedAgain is exact (common words and 450-word prompts count; every prompt of six words or more compared)'

# ---- 6. exit codes and the rest ----
$bad = Collect @('--bogus')
Require ($bad.Exit -eq 2 -and $bad.Json.error -match 'Unknown option') "bad option: exit $($bad.Exit) $($bad.Text)"
$none = & $Oml upskill nothing 2>&1; Require ($LASTEXITCODE -eq 2) 'an unknown subcommand did not exit 2'
$empty = Join-Path $Tmp 'empty\Nothing'; New-Item -ItemType Directory -Force $empty | Out-Null
# No usage log either: the default log lives under LOCALAPPDATA, which is an empty scratch folder here.
$env:LOCALAPPDATA = Join-Path $Tmp 'no-such-localappdata'
try { $n = Collect @('--dir', $empty, '--home', (Join-Path $Tmp 'empty-home')) } finally { $env:LOCALAPPDATA = $saved['LOCALAPPDATA'] }
Require ($n.Exit -eq 1 -and $n.Json.error -match 'No agent history' -and $n.Json.hint -match '--match') "no history: exit $($n.Exit) $($n.Text)"
$help = (& $Oml upskill --help 2>&1 | Out-String)
Require ($LASTEXITCODE -eq 0 -and $help -match 'oml upskill collect' -and $help -match '--write') 'upskill --help'
$cmds = & $Oml commands --check | ConvertFrom-Json
Require ($cmds.ok) "commands --check: $($cmds.problems -join '; ')"
Write-Host 'ok   upskill: usage errors exit 2, no history exits 1 and names --match, help, commands --check'
}
finally {
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
}
