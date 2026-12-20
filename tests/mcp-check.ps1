# Checks `oml mcp`, the MCP server on stdio: initialize (version negotiation), tools/list (read, write, gated), read
# calls in parallel (each id answered once), a write call (apply to a staged file), refusals (a command in the wrong
# tool, an unknown command, bad args, a batch that smuggles a write or gated step through read, batch on stdin), a
# command that exits non-zero (not isError), a child-process command (browser --help), ping, notifications, an
# unknown method, a clean exit when stdin closes, and that 5 inspect calls through one server are much faster than
# 5 oml.exe runs. Then a server with warm workers (from a copy of oml's files, so its workers are its own): reads run
# side by side in workers with the cold server's exact text, and a write stays in order with the reads around it.
# No gated command runs and no server is called.
param([string]$Oml, [string]$Tmp, [ValidateSet('all', 'functional', 'timing')][string]$Parts = 'all', [switch]$UsageOnly)   # functional: no timing assertion; timing: they are enforced (the unit runs whole)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'mcp'
$p = $null
$warmOml = $null
$originalLocal = $env:LOCALAPPDATA
try {
function Require($condition, $message) { if (-not $condition) { throw $message } }

function New-ServerInfo($exe, $dir) {
  $psi = [Diagnostics.ProcessStartInfo]::new($exe)
  $psi.ArgumentList.Add('mcp')
  $psi.UseShellExecute = $false
  $psi.RedirectStandardInput = $true; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardInputEncoding = [Text.UTF8Encoding]::new($false); $psi.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
  $psi.WorkingDirectory = $dir   # relative paths in calls resolve against the server's folder
  return $psi
}
function Send($message) { $p.StandardInput.WriteLine(($message | ConvertTo-Json -Depth 10 -Compress)); $p.StandardInput.Flush() }
function Call($id, $tool, [string[]]$a) { Send @{ jsonrpc = '2.0'; id = $id; method = 'tools/call'; params = @{ name = $tool; arguments = @{ args = $a } } } }
# Every line on stdout must be one JSON-RPC message, and every id is answered once.
function Receive {
  $task = $p.StandardOutput.ReadLineAsync()
  if (-not $task.Wait(180000)) { throw 'no answer from oml mcp in 180 s' }
  $line = $task.Result
  if ($null -eq $line) { throw "oml mcp closed stdout; stderr: $($stderr.Result)" }
  try { $m = $line | ConvertFrom-Json } catch { throw "not JSON on stdout: $line" }
  Require ($m.jsonrpc -eq '2.0') "not a JSON-RPC message: $line"
  Require (-not $seen.ContainsKey("$($m.id)")) "id $($m.id) answered twice"
  $seen["$($m.id)"] = $true
  $m
}
function Body($m) { $m.result.content[0].text | ConvertFrom-Json }
function Ask($id, $tool, [string[]]$a) { Call $id $tool $a; $m = Receive; Require ($m.id -eq $id) "answer to $($m.id), expected $id"; $m }

function Test-UsageRow($row, $reply) {
  $body = Body $reply
  $length = [Text.Encoding]::UTF8.GetByteCount($reply.result.content[0].text)
  Require (-not $reply.result.isError -and $row.exit -eq $body.exit -and $row.bytes -eq $length) "mcp usage: id $($reply.id) returned exit $($body.exit), $length bytes, logged exit $($row.exit), $($row.bytes) bytes"
}

# Exercise the launcher without a module, a Studio installation or the user's usage log.
function Test-CatalogUsage {
  $dir = New-TestFolder $Tmp 'catalog'
  $file = Join-Path $dir 'oml-cli/usage.jsonl'
  Set-TestConfig $dir @{ 'usage.log' = $true; 'mcp.maxAnswerKb' = 0 }
  $info = New-ServerInfo $Oml $dir
  $info.Environment['LOCALAPPDATA'] = $dir
  $p = [Diagnostics.Process]::Start($info)
  try {
    $stderr = $p.StandardError.ReadToEndAsync()
    $seen = @{}
    $answers = @(
      Ask 1 read @('commands')
      Ask 2 read @('commands', '--select', 'commands[?name=check]')
      Ask 3 read @('commands', '--select', 'commands[?name=check].{name,mcp}')
      Ask 4 read @('commands', '--select', 'privateSelector.missing')
      Ask 5 write @('doc', '--search', 'entity', '--out', 'privateSave.json')
      Ask 6 write @('doc', '--search', 'entity', '--out', 'privateSave.json/bad.json')
      Ask 7 write @('memory', 'init', '--force')
      Ask 8 write @('memory', 'add', 'SaveOrder requires validation')
      Ask 9 read @('memory', 'recall', 'SaveOrder', '--select', 'hits[*].id')
    )
    Set-TestConfig $dir @{ 'usage.log' = $true; 'mcp.maxAnswerKb' = 1 }
    $answers += Ask 10 read @('commands')
    $answers += Ask 11 read @('doctor', '--help')
    $refused = Ask 12 read @('memory', 'add', 'refused')
    $unknown = Ask 13 unknown @('commands')
    Require ($refused.result.isError -and $unknown.error.code -eq -32602) 'mcp usage: wrong tool and unknown tool'
    $private = New-TestFolder $dir 'private'
    Set-TestConfig $private @{ 'usage.log' = $false }
    $reply = Ask 14 write @('memory', 'init', '--dir', $private, '--force')
    Require ((Body $reply).exit -eq 0) 'mcp usage: respect the target project opt-out while the server logs'
    Set-TestConfig $dir @{ 'usage.log' = $false }
    $request = 100
    foreach ($verb in 'link','revise','confirm','archive','restore') {
      $reply = Ask ($request++) read @('memory',$verb,'0')
      Require ($reply.result.isError -and (Body $reply).output.useTool -eq 'write') "memory $verb requires write"
    }
    $why = Body (Ask ($request++) read @('memory','why','0'))
    Require ($why.output.status -eq 'unknown' -and $why.output.record.revision) 'MCP evidence lookup'
    $usage = Body (Ask ($request++) write @('memory','confirm','0','--revision',$why.output.record.revision))
    Require ($usage.output.confirmed -eq 1) 'MCP usage confirmation'
    foreach ($cmd in 'doctor', 'commands') {
      $reply = Ask ($seen.Count + 1) read @($cmd, '--help')
      Require ((Body $reply).exit -eq 0) 'mcp usage: usage.log off must not break a command'
    }
    $p.StandardInput.Close()
    Require ($p.WaitForExit(60000) -and $p.ExitCode -eq 0) 'mcp usage: server did not exit cleanly'
    $raw = Get-Content -LiteralPath $file -Raw
    Require ($raw -notmatch 'privateSelector|privateSave|requires validation') 'mcp usage: private data in log'
    $rows = @($raw.Trim() -split '\r?\n' | ForEach-Object { $_ | ConvertFrom-Json })
    Require ($rows.Count -eq $answers.Count) "mcp usage: expected $($answers.Count) command rows, got $($rows.Count)"
    for ($i = 0; $i -lt $answers.Count; $i++) {
      Test-UsageRow $rows[$i] $answers[$i]
      $expected = if ($answers[$i].id -in 4,6) { 2 } else { 0 }
      Require ($rows[$i].exit -eq $expected) "mcp usage: unexpected exit at id $($answers[$i].id)"
    }
    Require ($rows[0].bytes -gt $rows[1].bytes -and $rows[1].bytes -gt $rows[2].bytes) 'mcp usage: selection did not reduce the answer'
    foreach ($i in 4,9) {
      Require (Test-Path -LiteralPath (Body $answers[$i]).output.savedTo -PathType Leaf) 'mcp usage: expected a saved answer'
    }
    Require ($rows[8].proj -and $rows[8].recalled -contains (Body $answers[7]).output.id) 'mcp usage: selected recall lost its evidence'
    Require ($rows[10].cmd -eq 'doctor') 'mcp usage: child command missing'
    Write-Host 'ok   mcp usage: selected, saved and child answers, failures, learning evidence, opt-out and refusals'
  } finally {
    if (-not $p.HasExited) { $p.Kill($true) }
    $p.Dispose()
  }
}
Test-CatalogUsage
if ($UsageOnly) { return }

$module = Join-Path $Tmp 'M.oml'
& $Oml new $module --name McpCheck --kind CrossDevice | Out-Null
Require ($LASTEXITCODE -eq 0) 'oml new failed'
Set-Content (Join-Path $Tmp 'spec.json') '{ "entities": [ { "name": "Widget", "attributes": [ { "name": "Label", "type": "Text" } ] } ] }' -Encoding utf8
Set-Content (Join-Path $Tmp 'reads.json') '{ "steps": [ ["inspect", "M.oml", "--own"], ["inspect", "M.oml", "--stats"] ] }' -Encoding utf8
Set-Content (Join-Path $Tmp 'smuggle-write.json') '{ "steps": [ ["inspect", "M.oml"], ["apply", "M.oml", "spec.json", "Smuggled.oml"] ] }' -Encoding utf8
Set-Content (Join-Path $Tmp 'smuggle-gated.json') '{ "steps": [ ["inspect", "M.oml"], ["install", "Staged.oml", "M.oml"] ] }' -Encoding utf8

$psi = New-ServerInfo $Oml $Tmp
$p = [Diagnostics.Process]::Start($psi)
$stderr = $p.StandardError.ReadToEndAsync()
$seen = @{}

# 1. initialize: a version the server knows is echoed; an unknown one gets the newest it supports.
Send @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2024-11-05'; capabilities = @{}; clientInfo = @{ name = 'mcp-check'; version = '1' } } }
$init = Receive
Require ($init.id -eq 1 -and $init.result.protocolVersion -eq '2024-11-05' -and $init.result.serverInfo.name -eq 'oml' -and $null -ne $init.result.capabilities.tools) "initialize: $($init | ConvertTo-Json -Depth 10 -Compress)"
Send @{ jsonrpc = '2.0'; method = 'notifications/initialized' }
Send @{ jsonrpc = '2.0'; id = 2; method = 'initialize'; params = @{ protocolVersion = '1999-01-01' } }
$init2 = Receive
Require ($init2.id -eq 2 -and $init2.result.protocolVersion -match '^20\d\d-\d\d-\d\d$' -and $init2.result.protocolVersion -ne '1999-01-01') "initialize with an unknown version: $($init2.result.protocolVersion)"
# The notification above got no answer: the next line answers this ping.
Send @{ jsonrpc = '2.0'; id = 3; method = 'ping' }
$ping = Receive
Require ($ping.id -eq 3 -and $null -ne $ping.result) "ping: $($ping | ConvertTo-Json -Depth 10 -Compress)"
Send @{ jsonrpc = '2.0'; id = 4; method = 'resources/list' }
$unknown = Receive
Require ($unknown.id -eq 4 -and $unknown.error.code -eq -32601) "unknown method: $($unknown | ConvertTo-Json -Depth 10 -Compress)"
Write-Host 'ok   mcp: initialize (version echo and fallback), notification ignored, ping, unknown method -32601'

# 2. tools/list: exactly read, write and gated, each with an args list.
Send @{ jsonrpc = '2.0'; id = 5; method = 'tools/list' }
$list = Receive
$names = @($list.result.tools | ForEach-Object name)
Require (($names -join ',') -eq 'read,write,gated') "tools: $($names -join ',')"
foreach ($t in $list.result.tools) {
  Require ($t.inputSchema.properties.args.type -eq 'array' -and @($t.inputSchema.required) -contains 'args') "$($t.name): no args schema"
  $help = $t.inputSchema.properties.args.description
  Require ($help.Length -le 300 -and $help -match '--select' -and $help -match '--out .*write' -and $help.Contains('.oml/out')) "$($t.name): check args size and recovery guidance"
}
Require ($list.result.tools[0].description -match '\binspect\b' -and $list.result.tools[1].description -match '\bapply\b' -and $list.result.tools[2].description -match '\binstall\b') 'tool descriptions do not name their commands'
Write-Host 'ok   mcp: tools/list read, write, gated'

# 3. Four read calls at once: all answered, each once, with the command's JSON.
$calls = @{ 10 = @('inspect', 'M.oml', '--own'); 11 = @('inspect', 'M.oml', '--stats'); 12 = @('validate', 'M.oml'); 13 = @('doc') }
foreach ($id in $calls.Keys) { Call $id 'read' $calls[$id] }
$answers = @{}
foreach ($i in 1..4) { $m = Receive; $answers["$($m.id)"] = $m }
Require ((@($answers.Keys | Sort-Object) -join ',') -eq '10,11,12,13') "parallel reads answered: $(@($answers.Keys) -join ',')"
foreach ($id in $calls.Keys) {
  $b = Body $answers["$id"]
  Require ($answers["$id"].result.isError -eq $false -and $b.exit -eq 0 -and $null -ne $b.output) "read $($calls[$id] -join ' '): $($answers["$id"].result.content[0].text)"
}
Require ((Body $answers['10']).output.name -eq 'McpCheck') 'inspect output is not the parsed JSON'
Write-Host 'ok   mcp: 4 read calls at once (inspect, stats, validate, doc), each answered once'

# 4. A write: apply to a staged file. The same through read is refused with the right tool.
$r = Ask 20 'read' @('apply', 'M.oml', 'spec.json', 'Staged.oml')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'write' -and -not (Test-Path (Join-Path $Tmp 'Staged.oml'))) "apply through read: $($r.result.content[0].text)"
$r = Ask 21 'write' @('apply', 'M.oml', 'spec.json', 'Staged.oml')
$b = Body $r
Require ($r.result.isError -eq $false -and $b.exit -eq 0 -and (Test-Path (Join-Path $Tmp 'Staged.oml'))) "apply through write: $($r.result.content[0].text)"
$r = Ask 22 'read' @('describe', 'Staged.oml', 'Widget')
Require ((Body $r).exit -eq 0) "describe of the staged entity: $($r.result.content[0].text)"
Write-Host 'ok   mcp: write runs apply; apply through read is refused (useTool write)'

# 4b. A module stays open between calls, but a file that changed on disk is read again.
Copy-Item $module (Join-Path $Tmp 'C.oml')
$r = Ask 23 'read' @('inspect', 'C.oml', '--own')
Require (-not ((Body $r).output | ConvertTo-Json -Depth 20 -Compress).Contains('"Widget"')) 'C.oml has Widget before the copy'
Copy-Item (Join-Path $Tmp 'Staged.oml') (Join-Path $Tmp 'C.oml') -Force
(Get-Item (Join-Path $Tmp 'C.oml')).LastWriteTimeUtc = [DateTime]::UtcNow
$r = Ask 24 'read' @('inspect', 'C.oml', '--own')
Require (((Body $r).output | ConvertTo-Json -Depth 20 -Compress).Contains('"Widget"')) 'a changed C.oml was not read again'
Write-Host 'ok   mcp: a module that changed on disk between calls is read again'

# 4c. Other bytes with the same length and the old write time put back: the open module must not be used (SHA-256 on
# every hit). The loader ignores bytes after the module, so both versions are padded with zeros to the same length.
$same = Join-Path $Tmp 'S.oml'
$before = [IO.File]::ReadAllBytes($module); $after = [IO.File]::ReadAllBytes((Join-Path $Tmp 'Staged.oml'))
$length = [Math]::Max($before.Length, $after.Length) + 16
function Padded([byte[]]$bytes) { $out = [byte[]]::new($length); [Array]::Copy($bytes, $out, $bytes.Length); ,$out }
[IO.File]::WriteAllBytes($same, (Padded $before))
$r = Ask 25 'read' @('inspect', 'S.oml', '--own')
Require ((Body $r).exit -eq 0 -and -not ((Body $r).output | ConvertTo-Json -Depth 20 -Compress).Contains('"Widget"')) "S.oml before the swap: $($r.result.content[0].text)"
$stamp = (Get-Item $same).LastWriteTimeUtc
[IO.File]::WriteAllBytes($same, (Padded $after))
(Get-Item $same).LastWriteTimeUtc = $stamp
Require ((Get-Item $same).Length -eq $length -and (Get-Item $same).LastWriteTimeUtc -eq $stamp) 'S.oml: the swap did not keep length and write time'
$r = Ask 26 'read' @('inspect', 'S.oml', '--own')
Require (((Body $r).output | ConvertTo-Json -Depth 20 -Compress).Contains('"Widget"')) 'stale read: S.oml has other bytes with the same length and write time, and the open module was used'
Write-Host 'ok   mcp: other bytes with the same length and write time are read again (no stale read)'

# 5. Refusals: a gated command through read, an unknown command, bad args, memory add through read.
$r = Ask 30 'read' @('install', 'Staged.oml', 'M.oml')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'gated' -and (Body $r).output.error -match 'gated') "install through read: $($r.result.content[0].text)"
$r = Ask 31 'read' @('no-such-command')
Require ($r.result.isError -eq $true -and (Body $r).output.error -match 'not a command of oml mcp') "unknown command: $($r.result.content[0].text)"
Send @{ jsonrpc = '2.0'; id = 32; method = 'tools/call'; params = @{ name = 'read'; arguments = @{ args = 'inspect M.oml' } } }
$r = Receive
Require ($r.id -eq 32 -and $r.result.isError -eq $true) "args as a string: $($r | ConvertTo-Json -Depth 10 -Compress)"
$r = Ask 33 'read' @('memory', 'add', 'a fact')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'write') "memory add through read: $($r.result.content[0].text)"
foreach ($pair in @(@(9034, 'read', 'nosuchcommand', 'apps'), @(9035, 'gated', 'nosuchcommand', 'apps'))) {
  $r = Ask $pair[0] $pair[1] @($pair[2], $pair[3])
  Require ($r.result.isError -eq $true -and (Body $r).output.error -match 'not a command of oml mcp') "$($pair[2]) through $($pair[1]) is not a command: $($r.result.content[0].text)"
}
Send @{ jsonrpc = '2.0'; id = 35; method = 'tools/call'; params = @{ name = 'admin'; arguments = @{ args = @('inspect') } } }
$r = Receive
Require ($r.id -eq 35 -and $r.error.code -eq -32602) "unknown tool: $($r | ConvertTo-Json -Depth 10 -Compress)"
# apply --user-approved saves deletes and data-risk changes: only through gated, so a person says yes.
$r = Ask 36 'write' @('apply', 'M.oml', 'spec.json', 'Staged2.oml', '--user-approved')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'gated') "apply --user-approved through write: $($r.result.content[0].text)"
# studio pull writes .oml files through oml studio: the write tool, not read (refused before any call to it).
$r = Ask 37 'read' @('studio', 'pull', 'M', '--out', 'Pulled.oml')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'write') "studio pull through read: $($r.result.content[0].text)"
# A permit for the person's agent (oml studio permit --until ... --environment ...) is the person's own act: no tool of oml mcp makes or revokes one, gated included (refused before anything runs).
$permitId = 371
foreach ($tool in 'read', 'write', 'gated') {
  foreach ($line in @('studio', 'permit', '--until', '23:00', '--environment', 'mcp-check.example.com'), @('studio', 'permit', '--revoke')) {
    $r = Ask $permitId $tool $line; $permitId++
    Require ($r.result.isError -eq $true -and "$($r.result.content[0].text)" -match "person's own act: no tool of oml mcp runs it") "studio permit $($line[2]) through $tool must be refused: $($r.result.content[0].text)"
  }
}
Write-Host 'ok   mcp: refused: install through read (gated), apply --user-approved through write (gated), memory add and studio pull (write), unknown command, bad args, unknown tool'

# 5b. Whatever writes a file never runs through read (CommandTable.WritesFile): every file option of a read command, check
# and architecture --json <file>, architecture itself (architecture.html), app extract and pack. Refused before anything
# runs, so no file appears. The same options through write run (spec schema --out). A bare --json is still the output flag.
$id = 300
foreach ($w in @(
    @(@('architecture', '--in', 'M.oml'), 'architecture.html'), @(@('architecture', '--in', 'M.oml', '--out', 'a.html'), 'a.html'),
    @(@('architecture', '--in', 'M.oml', '--json', 'a.json', '--publish-order'), 'a.json'),
    @(@('check', 'M.oml', '--out', 'c.html'), 'c.html'), @(@('check', 'M.oml', '--json', 'c.json'), 'c.json'), @(@('check', '--init-rules'), 'oml-rules.json'),
    @(@('describe', 'M.oml', 'Widget', '--code', '--out', 'd.py'), 'd.py'), @(@('review', 'M.oml', 'Staged.oml', '--md', 'r.md'), 'r.md'),
    @(@('review', 'M.oml', 'Staged.oml', '--notes', 'n.md'), 'n.md'), @(@('review', 'M.oml', 'Staged.oml', '--prepare', 'packet'), 'packet'),
    @(@('spec', 'schema', '--out', 's.json'), 's.json'), @(@('spec', 'schema', '--out=s.json'), 's.json'), @(@('openapi', 'M.oml', '--out', 'o.json'), 'o.json'),
    @(@('test', 'scenarios', 'M.oml', 'Staged.oml', '--out', 'scen'), 'scen'), @(@('doc', 'read', 'x.docx', '--out', 'x.md'), 'x.md'),
    @(@('app', 'extract', 'x.oap', 'unpacked'), 'unpacked'), @(@('app', 'pack', 'p.oap', '--name', 'P', 'M.oml'), 'p.oap'),
    @(@('map', 'impact', 'X', '--html', 'i.html'), 'i.html'),
    # Default outputs, no file option (CommandTable.WritesByDefault).
    @(@('openapi', 'M.oml'), 'McpCheck.Api.openapi.json'), @(@('test', 'bdd', 'M.oml', 'Act', '--bdd', 'B.oml'), 'McpCheck_Tests.bdd-spec.json'),
    @(@('test', 'bdd', 'M.oml', 'Act', '--bdd', 'B.oml'), 'McpCheck_Tests.bdd-spec.json'), @(@('test', 'scenarios', 'M.oml', 'Staged.oml'), 'Staged.scenarios'),
    @(@('test', 'data', 'module', 'M.oml', '--entity', 'E:Create=C,Delete=D'), 'McpCheckTestData.spec.json'),
    @(@('memory', 'bench', 'benchstore', '--records', '10'), 'benchstore'))) {
  $r = Ask $id 'read' $w[0]; $id++
  Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'write' -and -not (Test-Path (Join-Path $Tmp $w[1]))) "read must refuse $($w[0] -join ' ') (it writes $($w[1])): $($r.result.content[0].text)"
}
Set-Content (Join-Path $Tmp 'smuggle-out.json') '{ "steps": [ ["inspect", "M.oml"], ["check", "M.oml", "--out", "b.html"] ] }' -Encoding utf8
$r = Ask ($id++) 'read' @('batch', 'smuggle-out.json')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'write' -and -not (Test-Path (Join-Path $Tmp 'b.html'))) "batch with check --out through read: $($r.result.content[0].text)"
foreach ($ok in @(@('architecture', '--in', 'M.oml', '--publish-order'), @('check', 'M.oml', '--json'), @('spec', 'schema'))) {
  $r = Ask ($id++) 'read' $ok
  Require ($r.result.isError -eq $false) "read still runs $($ok -join ' '): $($r.result.content[0].text)"
}
Set-Content (Join-Path $Tmp 'smuggle-default.json') '{ "steps": [ ["inspect", "M.oml"], ["openapi", "M.oml"] ] }' -Encoding utf8
$r = Ask ($id++) 'read' @('batch', 'smuggle-default.json')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'write') "batch with openapi through read: $($r.result.content[0].text)"
# A line that only prints usage writes nothing: read runs it (--help or -h anywhere: the launcher prints the usage of
# every command before anything runs, CommandTable.OnlyHelp), and the tool of the command still does. That holds for the
# launcher's own commands too (memory add): nothing is added.
foreach ($h in @(@('architecture', '--help'), @('architecture', '--in', 'M.oml', '-h'), @('app', 'extract', '--help'), @('app', 'pack', '-h'),
    @('check', '--init-rules', '--help'), @('openapi', 'M.oml', '--help'), @('test', 'bdd', '--help'), @('test', 'scenarios', 'M.oml', 'Staged.oml', '--help'),
    @('test', 'data', 'module', '--help'), @('describe', 'M.oml', 'Widget', '--code', '--out', 'h.py', '--help'), @('migrate', '--help'),
    @('memory', 'add', 'a fact', '--help'), @('map', 'impact', 'X', '--html', 'i.html', '-h'))) {
  $r = Ask ($id++) 'read' $h
  Require ($r.result.isError -eq $false -and (Body $r).exit -eq 0 -and "$((Body $r).output)" -match 'oml ') "read must print the help of $($h -join ' '): $($r.result.content[0].text)"
}
foreach ($f in 'architecture.html', 'h.py', 'oml-rules.json', 'Staged.scenarios', 'i.html') { Require (-not (Test-Path (Join-Path $Tmp $f))) "a help line wrote $f" }
$r = Ask ($id++) 'write' @('architecture', '--help')
Require ($r.result.isError -eq $false -and (Body $r).exit -eq 0) "write still prints the help of architecture: $($r.result.content[0].text)"
$r = Ask ($id++) 'write' @('spec', 'schema', '--out', 's.json')
Require ($r.result.isError -eq $false -and (Body $r).exit -eq 0 -and (Test-Path (Join-Path $Tmp 's.json'))) "spec schema --out through write: $($r.result.content[0].text)"
# Nothing that starts a server or a person's terminal runs through read or write.
foreach ($s in @(@('dashboard'), @('dashboard', '--change', 'x.md'), @('mcp'), @('code', 'serve'), @('menu'), @('warm', 'serve'))) {
  foreach ($tool in 'read', 'write') {
    $r = Ask ($id++) $tool $s
    Require ($r.result.isError -eq $true -and (Body $r).output.error -match 'not a command of oml mcp|starts a server') "$tool must not run $($s -join ' '): $($r.result.content[0].text)"
  }
}
Write-Host 'ok   mcp: file outputs (--out, --html, --md, --notes, --prepare, --init-rules, --json <file>) and default outputs (architecture, app extract/pack, openapi, test bdd/scenarios/data module, memory bench) only through write, also in a batch; help lines through read; servers through neither'

# Merged forms run through read like the plain command (they were refused as unknown commands).
$id = 90
foreach ($form in @(@('spec', 'widget-types'), @('spec', 'model-types', 'OutSystems.Model.Logic.Nodes.IIfNode'), @('doc', 'library', 'status'))) {
  $r = Ask $id 'read' $form; $id++
  Require ($r.result.isError -eq $false) "merged form $($form -join ' ') through read: $($r.result.content[0].text)"
}
Write-Host 'ok   mcp: merged forms (spec model-types, spec widget-types, doc library status) run through read'

# 6. Batch: read-only steps run through read; a write or gated step cannot ride along; no steps on stdin.
$r = Ask 40 'read' @('batch', 'reads.json')
$b = Body $r
Require ($r.result.isError -eq $false -and $b.exit -eq 0 -and @($b.output.results).Count -eq 2) "read batch: $($r.result.content[0].text)"
$r = Ask 41 'read' @('batch', 'smuggle-write.json')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'write' -and -not (Test-Path (Join-Path $Tmp 'Smuggled.oml'))) "batch with apply through read: $($r.result.content[0].text)"
$r = Ask 42 'read' @('batch', 'smuggle-gated.json')
Require ($r.result.isError -eq $true -and (Body $r).output.useTool -eq 'gated') "batch with install through read: $($r.result.content[0].text)"
$r = Ask 43 'write' @('batch', 'smuggle-gated.json')
Require ($r.result.isError -eq $true -and (Body $r).output.error -match 'Step 2') "batch with install through write: $($r.result.content[0].text)"
$r = Ask 44 'read' @('batch', '-')
Require ($r.result.isError -eq $true -and (Body $r).output.error -match 'stdin') "batch -: $($r.result.content[0].text)"
$r = Ask 45 'write' @('batch', 'smuggle-write.json')
Require ($r.result.isError -eq $false -and (Body $r).exit -eq 0 -and (Test-Path (Join-Path $Tmp 'Smuggled.oml'))) "batch with apply through write: $($r.result.content[0].text)"
Write-Host 'ok   mcp: batch: reads through read; apply only through write; install never; no stdin'

# 7. A command that exits non-zero is a result, not a refusal.
$r = Ask 50 'read' @('describe', 'M.oml', 'NoSuchElement')
$b = Body $r
Require ($r.result.isError -eq $false -and $b.exit -ne 0 -and $b.output.error) "non-zero exit: $($r.result.content[0].text)"
Write-Host "ok   mcp: describe of a missing element: exit $($b.exit), isError false"

# 8. A child-process command (browser) while an in-process read runs: both answered.
Call 60 'write' @('browser', '--help')
Call 61 'read' @('inspect', 'M.oml', '--own')
$a = @{}; foreach ($i in 1..2) { $m = Receive; $a["$($m.id)"] = $m }
Require ((Body $a['60']).exit -eq 0 -and "$((Body $a['60']).output)" -match 'oml browser') "browser --help in a child: $($a['60'].result.content[0].text)"
Require ((Body $a['61']).exit -eq 0) "inspect next to a child: $($a['61'].result.content[0].text)"
Write-Host 'ok   mcp: browser --help in a child process next to an in-process inspect'

# 9. Speed: 5 inspect calls through the server against 5 oml.exe runs.
$watch = [Diagnostics.Stopwatch]::StartNew()
foreach ($i in 1..5) { $r = Ask (100 + $i) 'read' @('inspect', 'M.oml', '--own'); Require ((Body $r).exit -eq 0) 'inspect through mcp failed' }
$server = $watch.ElapsedMilliseconds
$watch.Restart()
foreach ($i in 1..4) { Call (200 + $i) 'read' @('inspect', 'M.oml', '--own') }
foreach ($i in 1..4) { $r = Receive; Require ((Body $r).exit -eq 0) 'parallel inspect failed' }
$parallel = $watch.ElapsedMilliseconds
if ($Parts -ne 'functional') {
  $watch.Restart()
  foreach ($i in 1..5) { $text = & $Oml inspect $module --own 2>&1; Require ($LASTEXITCODE -eq 0) "oml inspect failed: exit $LASTEXITCODE, $(($text | Out-String).Trim())" }
  $process = $watch.ElapsedMilliseconds
  Write-Host "     mcp timings: 5 inspect calls through oml mcp $server ms, 4 at once $parallel ms; 5 oml.exe runs $process ms"
  Require ($server * 3 -lt $process) "5 calls through oml mcp ($server ms) are not much faster than 5 oml.exe runs ($process ms)"
  Write-Host 'ok   mcp: one server is at least 3 times faster than one process per call'
}

# 10. stdin closed: the server ends with exit 0.
$p.StandardInput.Close()
Require ($p.WaitForExit(60000)) 'oml mcp did not exit after stdin closed'
Require ($p.ExitCode -eq 0) "oml mcp exit code $($p.ExitCode)"
$rest = $p.StandardOutput.ReadToEnd()
Require ($rest.Trim().Length -eq 0) "unexpected output after the last answer: $rest"
Write-Host 'ok   mcp: exits 0 when stdin closes; nothing but JSON-RPC on stdout'

# 11. Parallel reads in warm workers. The server above ran cold (performance.warm off in the harness's config, as every unit). This one runs from a copy
# of oml's files, so its workers are its own (a worker belongs to one oml folder: WarmPool.Current) and never meet
# warm-check's. Reads a worker may run go to the workers at once; writes still wait for the reads before them, and
# the calls after a write wait for it. Answers keep their ids and the exact text the cold server gave.
$cold = @{}
foreach ($id in 10, 11, 12) { $cold["$($calls[$id] -join ' ')"] = $answers["$id"].result.content[0].text }
$copy = Join-Path $Tmp 'bin-warm'
New-Item -ItemType Directory -Force $copy | Out-Null
Copy-Item (Join-Path (Split-Path ([IO.Path]::GetFullPath($Oml)) -Parent) '*') $copy -Recurse
$warmOml = Join-Path $copy 'oml.exe'
# Use a private log for the first read (worker starting) and a read with a ready worker.
$env:LOCALAPPDATA = New-TestFolder $Tmp 'warm-usage'
Set-TestConfig $Tmp @{ 'performance.warm' = $true; 'usage.log' = $true }
function Warm([string[]]$a) {
  Push-Location $Tmp
  try { (& $warmOml @a | Out-String) } finally { Pop-Location }
}
function Ready-Workers { @(((Warm @('warm', 'status')) | ConvertFrom-Json).running | Where-Object { $_.thisBuild -and $_.ready }) }
function Wait-Ready([int]$Count) {
  for ($i = 0; $i -lt 300 -and (Ready-Workers).Count -lt $Count; $i++) { Start-Sleep -Milliseconds 200 }
  Require ((Ready-Workers).Count -ge $Count) "mcp warm: no $Count ready worker(s) after 60 s: $(Warm @('warm', 'status'))"
}
$psi = New-ServerInfo $warmOml $Tmp
$psi.ArgumentList.Add('--no-save')   # this server answers an 80-step batch whole (over mcp.maxAnswerKb, which out-check.ps1 covers)
$p = [Diagnostics.Process]::Start($psi)
$stderr = $p.StandardError.ReadToEndAsync()
$seen = @{}
Send @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'mcp-check'; version = '1' } } }
Require ((Receive).id -eq 1) 'mcp warm: initialize'
# Two workers (the default pool): the first read finds none and starts one (it runs here); a long read batch then keeps
# that one busy, so the next read starts the second.
$r = Ask 500 'read' @('inspect', 'M.oml', '--own')
Require ((Body $r).exit -eq 0) "mcp warm: first read: $($r.result.content[0].text)"
Wait-Ready 1
$selected = Ask 503 'read' @('inspect', 'M.oml', '--own', '--select', 'privateSelector.missing')
Require ((Body $selected).exit -eq 2 -and -not $selected.result.isError) 'mcp warm: selection failure'
Set-TestConfig $Tmp @{ 'performance.warm' = $true }
Set-Content (Join-Path $Tmp 'long.json') ('{ "steps": [ ' + ((1..80 | ForEach-Object { '["check", "M.oml"]' }) -join ', ') + ' ] }') -Encoding utf8
Call 501 'read' @('batch', 'long.json')
Start-Sleep -Milliseconds 100
Call 502 'read' @('inspect', 'M.oml', '--stats')
$a = @{}; foreach ($i in 1..2) { $m = Receive; $a["$($m.id)"] = $m }
Require ((Body $a['501']).exit -eq 0 -and @((Body $a['501']).output.results).Count -eq 80 -and (Body $a['502']).exit -eq 0) "mcp warm: priming reads: $($a['501'].result.content[0].text.Length) / $($a['502'].result.content[0].text)"
Wait-Ready 2
# A long read and a short one sent together: the short one answers first (they run side by side; one at a time, the
# batch sent first would answer first).
$watch = [Diagnostics.Stopwatch]::StartNew()
Call 510 'read' @('batch', 'long.json')
Call 511 'read' @('inspect', 'M.oml', '--own')
$first = Receive; $firstMs = $watch.ElapsedMilliseconds
$second = Receive; $bothMs = $watch.ElapsedMilliseconds
Require ($first.id -eq 511 -and $second.id -eq 510) "mcp warm: the short read waited for the long one (answers $($first.id) then $($second.id))"
Require ((Body $second).exit -eq 0 -and @((Body $second).output.results).Count -eq 80) "mcp warm: long batch: $($second.result.content[0].text.Length) chars"
Require ($first.result.content[0].text -ceq $cold['inspect M.oml --own']) "mcp warm: inspect in a worker differs from the cold server:`n$($first.result.content[0].text)`n$($cold['inspect M.oml --own'])"
Write-Host "ok   mcp warm: a short read ($firstMs ms) answers before a long read batch sent first ($bothMs ms): reads run side by side in workers"
# The same reads at once give the cold server's exact text, each under its own id.
foreach ($id in 10, 11, 12) { Call (520 + $id) 'read' $calls[$id] }
$w = @{}; foreach ($i in 1..3) { $m = Receive; $w["$($m.id)"] = $m }
foreach ($id in 10, 11, 12) {
  $key = $calls[$id] -join ' '
  Require ($w["$(520 + $id)"].result.content[0].text -ceq $cold[$key]) "mcp warm: $key at once differs from the cold server:`n$($w["$(520 + $id)"].result.content[0].text)`n$($cold[$key])"
}
Write-Host 'ok   mcp warm: inspect, stats and validate at once in workers: the cold server''s exact text, each under its own id'
# Order: a read before a write never sees it, a read after it always does, sent together without waiting.
Call 540 'read' @('inspect', 'Ordered.oml', '--own')
Call 541 'write' @('apply', 'M.oml', 'spec.json', 'Ordered.oml')
Call 542 'read' @('describe', 'Ordered.oml', 'Widget')
Call 543 'read' @('inspect', 'Ordered.oml', '--own')
$o = @{}; $order = [string[]]@(); foreach ($i in 1..4) { $m = Receive; $o["$($m.id)"] = $m; $order += "$($m.id)" }
Require ((Body $o['540']).exit -ne 0) "mcp warm: a read sent before the write saw Ordered.oml: $($o['540'].result.content[0].text)"
Require ((Body $o['541']).exit -eq 0) "mcp warm: the write failed: $($o['541'].result.content[0].text)"
Require ((Body $o['542']).exit -eq 0 -and (Body $o['543']).exit -eq 0 -and ((Body $o['543']).output | ConvertTo-Json -Depth 20 -Compress).Contains('"Widget"')) "mcp warm: a read sent after the write did not see it: $($o['542'].result.content[0].text) / $($o['543'].result.content[0].text)"
Require ([array]::IndexOf($order, '540') -lt [array]::IndexOf($order, '541') -and [array]::IndexOf($order, '541') -lt [array]::IndexOf($order, '542') -and [array]::IndexOf($order, '541') -lt [array]::IndexOf($order, '543')) "mcp warm: answers out of order around the write: $($order -join ', ')"
Write-Host "ok   mcp warm: read, write, read, read sent together: the first read misses the new file, the later ones see it (answers $($order -join ', '))"
$p.StandardInput.Close()
Require ($p.WaitForExit(60000) -and $p.ExitCode -eq 0) 'mcp warm: oml mcp did not exit 0 after stdin closed'
$inspectLog = @(Get-Content -LiteralPath (Join-Path $env:LOCALAPPDATA 'oml-cli/usage.jsonl') |
  ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $_.cmd -eq 'inspect' -and -not $_.run })
Require ($inspectLog.Count -eq 2) "mcp warm: expected two inspect rows, got $($inspectLog.Count)"
Test-UsageRow $inspectLog[0] $r
Test-UsageRow $inspectLog[1] $selected
Require ($p.StandardOutput.ReadToEnd().Trim().Length -eq 0) 'mcp warm: output after the last answer'
# More reads at once than workers, in a fresh server (oml code starts one per program): the reads no worker is free
# for wait for one, instead of loading Service Studio's model in the server (seconds, hundreds of MB, every program).
Wait-Ready 2
$p = [Diagnostics.Process]::Start($psi)
$stderr = $p.StandardError.ReadToEndAsync()
$seen = @{}
Send @{ jsonrpc = '2.0'; id = 1; method = 'initialize'; params = @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'mcp-check'; version = '1' } } }
Require ((Receive).id -eq 1) 'mcp warm: initialize (fresh server)'
# Two long read batches keep both workers busy while the three short reads come in.
Call 558 'read' @('batch', 'long.json')
Call 559 'read' @('batch', 'long.json')
$burst = @{ 560 = $calls[10]; 561 = $calls[11]; 562 = $calls[12] }
foreach ($id in $burst.Keys) { Call $id 'read' $burst[$id] }
$b = @{}; foreach ($i in 1..($burst.Count + 2)) { $m = Receive; $b["$($m.id)"] = $m }
foreach ($id in 558, 559) { Require ((Body $b["$id"]).exit -eq 0 -and @((Body $b["$id"]).output.results).Count -eq 80) "mcp warm: long batch $id in the burst: $($b["$id"].result.content[0].text.Length) chars" }
foreach ($id in $burst.Keys) {
  $key = $burst[$id] -join ' '
  Require ($b["$id"].result.content[0].text -ceq $cold[$key]) "mcp warm: $key in a burst of $($burst.Count) differs from the cold server:`n$($b["$id"].result.content[0].text)`n$($cold[$key])"
}
$p.Refresh()
$loaded = @($p.Modules | Where-Object { $_.ModuleName -in 'OmlCli.Core.dll', 'OutSystems.Model.V1.dll' } | ForEach-Object ModuleName)
Require ($loaded.Count -eq 0) "mcp warm: $($burst.Count + 2) reads at once with 2 workers loaded $($loaded -join ', ') in the server instead of waiting for a worker"
Write-Host "ok   mcp warm: 2 long and $($burst.Count) short reads at once with 2 workers in a fresh server: the short ones wait for a worker (no model load in the server), the cold server's exact text"
$p.StandardInput.Close()
Require ($p.WaitForExit(60000) -and $p.ExitCode -eq 0) 'mcp warm: the fresh oml mcp did not exit 0 after stdin closed'
}
finally {
  if ($p -and -not $p.HasExited) { $p.Kill($true) }
  # Never leave a worker of the copy behind.
  if ($warmOml -and (Test-Path $warmOml)) {
    Warm @('warm', 'stop') | Out-Null
    for ($i = 0; $i -lt 10; $i++) {
      $left = @(Get-CimInstance Win32_Process -Filter "Name = 'oml.exe'" | Where-Object { $_.CommandLine -match ' warm serve ' -and $_.CommandLine.IndexOf($copy, [StringComparison]::OrdinalIgnoreCase) -ge 0 })
      if ($left.Count -eq 0) { break }
      Warm @('warm', 'stop') | Out-Null
      if ($i -ge 5) { $left | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue } }
      Start-Sleep -Milliseconds 500
    }
  }
  $env:LOCALAPPDATA = $originalLocal
  Remove-TestWorkFolder $Tmp
}
