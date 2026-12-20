# oml code: the code-mode runtime in codemode/ (Python 3.9+). Checks the missing-Python message (a PATH with no
# python on it), then, with Python: doctor, a program from a file (parallel oml.read calls, an oml.write apply,
# a backslash that survives), a program on stdin, the helpers' list form, a top-level return, --arg text and numbers, a 2 MB value
# and a failure that holds 20 MB, a gated call that pauses (exit 3) and is approved together with its
# neighbour, get, approve refused without a terminal (a pipe and NUL), reject, a missing program file, the merge of
# .oml/codemode.json (rules added, the limits and approval keys win, a bad file refused), prompt and instructions, and the runtime's own unit
# cases, and the python programs of prompts/*.md run against a small project (they must return what the prompt promises). The oml calls go to this oml's `oml mcp`, as the default config says. No Service Studio window, nothing is
# published, installed or pulled: the gated calls are only paused and rejected. Skips the Python part with a message when no Python 3.9+ is found.
# -RuntimeOnly runs the host checks that need Python but no Service Studio assemblies.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'), [switch]$RuntimeOnly)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$repo = Split-Path $PSScriptRoot -Parent
$Oml = [IO.Path]::GetFullPath($Oml)
$work = New-TestFolder $Tmp 'code'
$savedPath = $env:PATH
# A PATH with no Python on it (an empty folder): oml finds none (py -3, python and python3 are looked for on PATH).
$noPythonPath = (New-Item -ItemType Directory -Force -Path (Join-Path $work 'no-python-path')).FullName
function Assert($Condition, $Message) { if (!$Condition) { throw "code: $Message" } }

# Start-Code leaves the process running for concurrent checks. Invoke-Code collects its exit code and both streams.
$PythonHost = $false   # true: Start-Code adds the hidden option --host python
function Start-Code([string[]]$Arguments, [string]$InputText = $null) {
  $info = [Diagnostics.ProcessStartInfo]::new($Oml)
  foreach ($a in @('code') + $(if ($script:PythonHost) { @('--host', 'python') } else { @() }) + $Arguments) { $info.ArgumentList.Add($a) }
  $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true; $info.RedirectStandardInput = $true
  $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.WorkingDirectory = $work
  $process = [Diagnostics.Process]::Start($info)
  if ($InputText) { $process.StandardInput.Write($InputText) }
  $process.StandardInput.Close()
  return $process
}
function Invoke-Code([string[]]$Arguments, [string]$InputText = $null) {
  $process = Start-Code $Arguments $InputText
  $out = $process.StandardOutput.ReadToEndAsync(); $err = $process.StandardError.ReadToEndAsync()
  if (-not $process.WaitForExit(240000)) { try { $process.Kill($true) } catch { }; throw "code: oml code $($Arguments -join ' ') did not end in 240 s" }
  $process.WaitForExit()
  $json = $null
  try { $json = $out.Result | ConvertFrom-Json -Depth 30 } catch { }
  return [pscustomobject]@{ Exit = $process.ExitCode; Out = $out.Result; Err = $err.Result; Json = $json }
}

function Test-CodeRuntime([string]$ParentFolder) {
  $work = New-TestFolder $ParentFolder 'runtime'
  Set-TestConfig $work
  $own = Join-Path $work '.oml\codemode.json'
  Set-Content -LiteralPath $own -Value '{}' -Encoding utf8NoBOM
  try {
    # A native run has a pass pid but no Python worker lock. Neither reader may mark it interrupted.
    $runner = Start-Code @('run', '--json', '-') 'while True: pass'
    $waiter = $null
    try {
      $records = Join-Path $work '.oml/codemode/executions'
      $timer = [Diagnostics.Stopwatch]::StartNew()
      do {
        Start-Sleep -Milliseconds 50
        $file = Get-ChildItem -LiteralPath $records -Filter 'ex_*.jsonl' -ErrorAction SilentlyContinue | Select-Object -First 1
        $started = $file -and (Select-String -LiteralPath $file.FullName -Pattern 'pass_start' -Quiet)
      } until ($started -or $runner.HasExited -or $timer.Elapsed.TotalSeconds -gt 15)
      Assert ($started -and !$runner.HasExited) 'native run did not start'
      $id = $file.BaseName
      foreach ($script:PythonHost in @($true, $false)) {
        $r = Invoke-Code @('wait', $id, '--timeout', '0', '--select', 'result', '--json')
        Assert ($r.Exit -eq 6 -and $r.Json.status -eq 'running' -and $r.Json.progress) "wait timeout: $($r.Exit) $($r.Out) $($r.Err)"
      }
      $waiter = Start-Code @('wait', $id, '--until-done', '--every', '0.1', '--json')
      $beat = $waiter.StandardError.ReadLineAsync()
      Assert ($beat.Wait(15000) -and $beat.Result -match '^waiting:' -and !$waiter.HasExited) 'wait did not report progress on stderr'
      $r = Invoke-Code @('cancel', $id, '--json')
      Assert ($r.Json.error.type -eq 'Cancelled') "cancel: $($r.Out) $($r.Err)"
      Assert ($waiter.WaitForExit(15000) -and $runner.WaitForExit(15000)) 'wait or run did not exit after cancellation'
      $answer = $waiter.StandardOutput.ReadToEnd() | ConvertFrom-Json
      Assert ($waiter.ExitCode -eq 1 -and $answer.error.type -eq 'Cancelled') 'wait lost the cancellation'
    } finally {
      foreach ($p in @($waiter, $runner)) {
        if (!$p) { continue }
        if (!$p.HasExited) { $p.Kill($true) }
        $p.Dispose()
      }
      $script:PythonHost = $false
    }

    $done = Invoke-Code @('run', '--json', '42')
    foreach ($script:PythonHost in @($true, $false)) {
      $r = Invoke-Code @('wait', $done.Json.executionId, '--until-done', '--json', '--select', 'result')
      Assert ($r.Exit -eq 0 -and $r.Json.status -eq 'completed' -and $r.Json.value -eq 42) "wait completed: $($r.Out) $($r.Err)"
      $r = Invoke-Code @('wait', $done.Json.executionId, '--until-done', '--every', '0', '--json')
      Assert ($r.Exit -eq 2) 'wait accepted an invalid heartbeat'
      $r = Invoke-Code @('wait', $done.Json.executionId, '--until-done', '--timeout', '1', '--json')
      Assert ($r.Exit -eq 2) 'wait accepted incompatible limits'
    }
    Set-Content -LiteralPath $own -Encoding utf8NoBOM -Value '{"limits":{"max_value_bytes":8192,"max_result_chars":500,"max_log_chars":60}}'
    $emoji = [char]::ConvertFromUtf32(0x1F600)
    foreach ($engine in 'csharp', 'python') {
      $script:PythonHost = $engine -eq 'python'
      foreach ($count in 40, 80) {
        $r = Invoke-Code @('run', '--json', '-') "print(chr(128512)*$count)"
        Assert ($r.Exit -eq 0) "$engine print $count emoji: $($r.Out) $($r.Err)"
        $saved = Invoke-Code @('get', $r.Json.executionId, '--json')
        $expected = if ($count -eq 40) { $emoji * 40 + "`n" } else { $emoji * 15 + "`n[... 21 chars dropped ...]`n" + $emoji * 44 + "`n" }
        foreach ($reply in $r, $saved) {
          Assert ($reply.Exit -eq 0 -and $reply.Json.logs -ceq $expected) "$engine live or saved log ($count emoji): $($reply.Out)"
        }
      }

      # The canonical JSON wrapper {"detail":""} adds 13 bytes. Test the last saved byte and the first omitted one.
      $r = Invoke-Code @('run', '--json', '-') 'return {"detail":"x"*8179}'
      Assert ($r.Exit -eq 0 -and $r.Json.resultTruncated -and !$r.Json.resultOmitted) "$engine preview at 8192 bytes: $($r.Out)"
      $saved = Invoke-Code @('get', $r.Json.executionId, '--select', 'result.detail', '--full', '--json')
      Assert ($saved.Exit -eq 0 -and $saved.Json.value -ceq ('x' * 8179)) "$engine full value at 8192 bytes"
      $part = Invoke-Code @('get', $r.Json.executionId, '--select', 'result.detail', '--slice', '0:4096', '--json')
      Assert ($part.Exit -eq 0 -and $part.Json.content.Length -eq 500 -and $part.Json.hasMore -and $part.Json.total -eq 8179) "$engine slice respects the preview budget: $($part.Out)"

      $r = Invoke-Code @('run', '--json', '-') 'return {"detail":"x"*8180}'
      $id = $r.Json.executionId
      Assert ($r.Exit -eq 0 -and $r.Json.resultTruncated -and $r.Json.resultOmitted -and $r.Json.hint -notmatch 'whole value is kept|code get') "$engine omitted preview: $($r.Out)"
      $saved = Invoke-Code @('get', $id, '--full', '--json')
      Assert ($saved.Exit -eq 0 -and $saved.Json.resultOmitted -and $null -eq $saved.Json.result) "$engine omitted get: $($saved.Out)"
      $part = Invoke-Code @('get', $id, '--slice', '0:20', '--json')
      Assert ($part.Exit -eq 5 -and !$part.Json.content) "$engine cannot slice omitted data"
      foreach ($path in 'result', 'result.detail') {
        $missing = Invoke-Code @('get', $id, '--select', $path, '--json')
        Assert ($missing.Exit -eq 5 -and $missing.Json.error.type -eq 'NotFound' -and $missing.Json.error.message -match 'max_value_bytes') "$engine omitted $path lookup: $($missing.Out)"
      }

      $r = Invoke-Code @('run', '--select', 'result.count', '--json', '-') 'return {"count":42,"detail":"x"*10000}'
      Assert ($r.Exit -eq 0 -and $r.Json.value -eq 42 -and $r.Json.resultOmitted) "$engine live selection: $($r.Out)"

      $r = Invoke-Code @('run', '--json', '-') 'return None'
      Assert ($r.Exit -eq 0 -and !$r.Json.resultOmitted) "$engine null result: $($r.Out)"
      $saved = Invoke-Code @('get', $r.Json.executionId, '--select', 'result', '--json')
      Assert ($saved.Exit -eq 0 -and $saved.Json.PSObject.Properties['value'] -and $null -eq $saved.Json.value -and !$saved.Json.resultOmitted) "$engine saved null: $($saved.Out)"
      Write-Host "ok   code: $engine Unicode logs, saved and omitted results, and JSON null"
    }

    # A preview must not expand a 12 x 12 x 12 result into 1,728 type descriptions.
    $tree = @'
x = "a" * 80
for i in range(3):
    x = {"k"+str(j): x for j in range(12)}
return x
'@
    foreach ($engine in 'csharp', 'python') {
      $script:PythonHost = $engine -eq 'python'
      Set-Content -LiteralPath $own -Encoding utf8NoBOM -Value '{"limits":{"max_value_bytes":1000000,"max_result_chars":500}}'
      $r = Invoke-Code @('run', '--json', '-') $tree
      $id = $r.Json.executionId
      $shape = $r.Json.resultShape
      Assert ($r.Exit -eq 0 -and $r.Json.resultTruncated -and $shape.k0.k0 -eq 'dict[12 keys]' -and $shape.'...' -eq '+4 keys' -and $r.Out.Length -lt 4000) "$engine result shape"
      $part = Invoke-Code @('get', $id, '--select', 'result.k0', '--json')
      Assert ($part.Exit -eq 0 -and $part.Json.valueShape.k0.k0 -eq 'str[80]' -and $part.Json.valueShape.k0.'...' -eq '+4 keys') "$engine subtree shape"
      $leaf = Invoke-Code @('get', $id, '--select', 'result.k9.k9.k9', '--json')
      Assert ($leaf.Exit -eq 0 -and $leaf.Json.value -ceq ('a' * 80)) "$engine saved leaf outside preview"
      $full = Invoke-Code @('get', $id, '--full', '--json')
      Assert ($full.Exit -eq 0 -and $full.Json.result.k9.k9.k9 -ceq ('a' * 80) -and !$full.Json.resultShape) "$engine full result"
      Set-Content -LiteralPath $own -Encoding utf8NoBOM -Value '{"limits":{"max_value_bytes":1000000,"max_result_chars":0}}'
      $all = Invoke-Code @('get', $id, '--json')
      Assert ($all.Exit -eq 0 -and $all.Out -ceq $full.Out) "$engine unlimited result"
      Write-Host "ok   code: $engine compact previews, subtree, saved leaf, full and unlimited output"
    }
  } finally { $script:PythonHost = $false }
}

try {
  # 1. No Python: PATH holds no python. The message says what to install; no Python is started.
  $env:PATH = $noPythonPath
  try { $r = Invoke-Code @('doctor', '--json') } finally { $env:PATH = $savedPath }
  Assert ($r.Exit -eq 2 -and $r.Json.error.type -eq 'PythonNotFound' -and $r.Json.error.message -match 'py -3' -and $r.Json.error.hint -match 'Install Python 3\.9') "missing Python: exit $($r.Exit) $($r.Out)"

  # Python 3.9+ the way oml looks for it (py -3, python, python3), for the unit cases.
  $python = $null
  $candidates = @(@('py', '-3'), @('python'), @('python3'))
  foreach ($c in $candidates) {
    try {
      $exe = $c[0]; $rest = @($c | Select-Object -Skip 1)
      $answer = & $exe @rest -I -c "import sys; print(sys.version_info >= (3, 9)); print(sys.executable)" 2>$null
      if ($LASTEXITCODE -eq 0 -and $answer[0] -eq 'True') { $python = $answer[1].Trim(); break }
    } catch { }
  }
  if (-not $python) { Write-Host 'skip code: no Python 3.9 or newer (py -3, python, python3); only the missing-Python message was checked'; return }

  Test-CodeRuntime $work
  & (Join-Path $PSScriptRoot 'code-contracts.ps1') -Oml $Oml -Tmp $work
  if ($RuntimeOnly) { return }

  New-Item -ItemType Directory -Force (Join-Path $work '.oml\code') | Out-Null
  & $Oml new (Join-Path $work 'M.oml') --kind CrossDevice --name M | Out-Null
  Assert ($LASTEXITCODE -eq 0) 'oml new failed'
  $own = Join-Path $work '.oml\codemode.json'
  # An empty .oml/codemode.json marks the work folder as the project root, even inside another project (the repo's own tmp/).
  Set-Content -LiteralPath $own -Value '{}' -Encoding utf8NoBOM
  # The folder is a project of its own, so its config says warm off and usage log off (the nearest config counts alone).
  Set-TestConfig $work

  # 2. doctor with oml's default config only: Python, the config, the sandbox, this oml's `oml mcp` with its three
  #    tools, the helpers.
  $r = Invoke-Code @('doctor', '--json')
  Assert ($r.Exit -eq 0 -and $r.Json.ok) "doctor: exit $($r.Exit) $($r.Out) $($r.Err)"
  Assert (@($r.Json.checks | Where-Object { $_.check -eq 'connector oml' -and $_.detail -match '3 tools' }).Count -eq 1) "doctor: connector oml $($r.Out)"
  $r = Invoke-Code @('config', '--json')
  Assert (($r.Json.connectors.oml.command -join ' ') -eq (($Oml -replace '\\', '/') + ' mcp --no-save')) "default connector: $($r.Out)"
  # The help an agent reads from a shell shows what the main reads return (the same file as the code-mode guide).
  $help = (& $Oml code --help) -join "`n"
  Assert ($help -match 'What the main reads return' -and $help -match 'inspect --in <folder>' -and $help -match 'many\(\) takes commands with or without the tool') "code --help: $help"

  # 4. A program from a file: an apply (oml.write), five reads in parallel (helpers.oml.many and parallel itself), a
  #    backslash in a string. -f reads the file as it is, so no shell changes the text.
  $spec = (Join-Path $PSScriptRoot 'datamodel.json') -replace '\\', '/'
  Set-Content -LiteralPath (Join-Path $work '.oml\code\reads.py') -Encoding utf8NoBOM -Value @'
oml = helpers.oml
made = oml.write("apply", "M.oml", args["spec"], "S.oml")
info, stats, header = oml.many([("read", ["inspect", "S.oml", "--only", "entities", "--own"]), ("read", ["inspect", "S.oml", "--stats"]), ("read", ["inspect", "--header", "S.oml"])])
raw = parallel([("oml.read", {"args": ["validate", "S.oml"]}), ("oml.read", {"args": ["find", "Customer", "S.oml"]})])
{"saved": made["saved"], "entities": sorted(e["name"] for e in info["entities"]), "name": header["info"]["Name"],
 "exits": [r["exit"] for r in raw], "found": oml.J(raw[1]["output"]) is not None, "text": "a\\b"}
'@
  $r = Invoke-Code @('run', '--json', '-f', '.oml/code/reads.py', '--arg', "spec=$spec")
  Assert ($r.Exit -eq 0 -and $r.Json.status -eq 'completed') "run reads.py: exit $($r.Exit) $($r.Out) $($r.Err)"
  $x = $r.Json.result
  Assert ($x.saved -and ($x.entities -join ',') -eq 'Customer,Order,OrderLine' -and $x.name -eq 'M' -and ($x.exits -join ',') -eq '0,0' -and $x.found) "run reads.py result: $($r.Out)"
  Assert ($x.text -eq 'a\b' -and $r.Json.stats.toolCalls -eq 6) "run reads.py text or calls: $($r.Out)"

  # 4b. The guide's tree and check shapes hold: a program that reads the keys the guide promises gets no KeyError.
  #     tree prints type on every node; check prints every field in every finding (as 2.2.2; --flat is the same), and
  #     --by-rule puts title and fix in rules.
  $guide = Get-Content -LiteralPath (Join-Path $repo 'codemode\oml_reads.txt') -Raw
  Assert ($guide.Contains('"type", the model class, is on every node') -and $guide.Contains('--by-rule') -and $guide.Contains('"title", "fix"')) "guide: tree type and the check shapes not described: $guide"
  Set-Content -LiteralPath (Join-Path $work '.oml\code\shapes.py') -Encoding utf8NoBOM -Value @'
oml = helpers.oml
tree, plain, by, old = oml.many([("read", ["tree", "S.oml", "FetchOrder"]), ("read", ["check", "S.oml"]), ("read", ["check", "S.oml", "--by-rule"]), ("read", ["check", "S.oml", "--flat"])])
def walk(n):
    yield n
    for c in n.get("children", []):
        yield from walk(c)
nodes = list(walk(tree))
{"nodes": len(nodes), "types": [n["type"] for n in nodes], "paths": all("path" in n for n in nodes),
 "typeEverywhere": all("type" in n for n in nodes),
 "plain": [f["rule"] + "|" + f["severity"] + "|" + f["module"] + "|" + f["element"] + "|" + f["title"] + "|" + f["fix"] for f in plain["findings"]],
 "byRule": [f["rule"] + "|" + f["severity"] + "|" + f["module"] + "|" + f["element"] + "|" + by["rules"][f["rule"]]["title"] + "|" + by["rules"][f["rule"]]["fix"] for f in by["findings"]],
 "moved": all("title" not in f and "fix" not in f for f in by["findings"]),
 "alias": old["findings"] == plain["findings"]}
'@
  $r = Invoke-Code @('run', '--json', '-f', '.oml/code/shapes.py')
  Assert ($r.Exit -eq 0 -and $r.Json.status -eq 'completed') "run shapes.py: exit $($r.Exit) $($r.Out) $($r.Err)"
  $x = $r.Json.result
  Assert ($x.nodes -gt 1 -and @($x.types).Count -eq $x.nodes -and $x.paths -and $x.typeEverywhere) "shapes.py tree: $($r.Out)"
  Assert (@($x.plain).Count -gt 0 -and (($x.plain | Sort-Object) -join "`n") -ceq (($x.byRule | Sort-Object) -join "`n") -and $x.moved -and $x.alias) "shapes.py check, --flat and --by-rule: $($r.Out)"

  # 5. A program on stdin (run -), with --json before the subcommand.
  $r = Invoke-Code @('--json', 'run', '-') 'len(parallel([("oml.read", {"args": ["inspect", "--header", "M.oml"]}), ("oml.read", {"args": ["inspect", "--header", "S.oml"]})]))'
  Assert ($r.Exit -eq 0 -and $r.Json.result -eq 2) "run - : exit $($r.Exit) $($r.Out) $($r.Err)"

  # 5b. The helpers take one list as well as separate arguments (many() too, and many() without the tool: a read, and a
  #     write that the read tool sends on to write); a top-level return ends the program;
  #     --arg keeps a path and a |-joined list as text and reads a number as JSON; a 2 MB value inside the program
  #     (over the runtime's own 1 MB default; oml ships 64 MB), and a failed program that holds 20 MB keeps its own
  #     error (the sandbox frame cap follows limits.max_value_bytes).
  Set-Content -LiteralPath (Join-Path $work '.oml\code\forms.py') -Encoding utf8NoBOM -Value @'
oml = helpers.oml
a = oml.read("inspect", "--header", "M.oml")
b = oml.read(["inspect", "--header", "M.oml"])
c, d = oml.many([("read", ["inspect", "--header", "M.oml"]), ("read", ("inspect", "--header", "M.oml"))])
e, f = oml.many([["inspect", "--header", "M.oml"], ("inspect", ["--header", "M.oml"])])
g = oml.many([("new", ["ManyNew.oml", "--name", "ManyNew", "--kind", "CrossDevice"])])[0]
big = "x" * 2_000_000
if a == b == c == d == e == f and g.get("name") == "ManyNew":
    return {"same": True, "big": len(big + "y"), "file": args["file"], "mods": args["mods"].split("|"), "n": args["n"] + 1}
return {"same": False}
'@
  $r = Invoke-Code @('run', '--json', '-f', '.oml/code/forms.py', '--arg', 'file=modules/A.oml', '--arg', 'mods=A|B', '--arg', 'n=40')
  $x = $r.Json.result
  Assert ($r.Exit -eq 0 -and $x.same -and $x.big -eq 2000001 -and $x.file -eq 'modules/A.oml' -and ($x.mods -join ',') -eq 'A,B' -and $x.n -eq 41) "list forms, return, --arg: exit $($r.Exit) $($r.Out) $($r.Err)"
  # A failed read raises ToolError whose text is "OmlFailed: " and oml's own message, nothing else in front (programs
  # often keep only the first ~100 characters of str(e)); the exit code is e.exit.
  $r = Invoke-Code @('run', '--json', '-') 'try:
    helpers.oml.read("inspect", "NoSuchModule.oml")
except ToolError as e:
    return {"text": str(e), "exit": e.exit}'
  Assert ($r.Exit -eq 0 -and $r.Json.result.text -like 'OmlFailed: *NoSuchModule.oml*' -and $r.Json.result.text -notmatch 'oml exited' -and $r.Json.result.exit -eq 2) "a caught failure: exit $($r.Exit) $($r.Out) $($r.Err)"
  $r = Invoke-Code @('run', '--json', '-') 'held = "x" * 20_000_000
raise ValueError("own error")'
  Assert ($r.Exit -eq 1 -and $r.Json.error.message -eq 'own error' -and $r.Json.variables.held -eq 'str[20000000]') "20 MB of variables at a failure: exit $($r.Exit) $($r.Out.Substring(0, [Math]::Min(600, $r.Out.Length)))"

  # 6. Gated calls pause before they run: two in one many() wait together, so one approve would cover both.
  Set-Content -LiteralPath (Join-Path $work '.oml\code\gated.py') -Encoding utf8NoBOM -Value @'
before = helpers.oml.read("inspect", "--header", "M.oml")["info"]["Name"]
helpers.oml.many([("gated", ["references", "--help"]), ("gated", ["pull", "--help"])])
before
'@
  $r = Invoke-Code @('run', '--json', '-f', '.oml/code/gated.py')
  Assert ($r.Exit -eq 3 -and $r.Json.status -eq 'paused' -and @($r.Json.pending).Count -eq 2 -and $r.Json.pending[0].tool -eq 'oml.gated') "gated: exit $($r.Exit) $($r.Out)"
  Assert ($r.Json.hint -match 'code approve') "gated hint: $($r.Json.hint)"
  $id = $r.Json.executionId
  $r = Invoke-Code @('get', $id, '--json')
  Assert ($r.Exit -eq 3 -and $r.Json.status -eq 'paused') "get: exit $($r.Exit) $($r.Out)"
  # approve needs a person at a console: a pipe and the NUL device (isatty() is true for NUL on Windows) are refused.
  $r = Invoke-Code @('approve', $id, '--json')
  Assert ($r.Exit -eq 2 -and $r.Json.error.type -eq 'TerminalRequired' -and $r.Json.error.hint -match '\.oml/codemode\.json') "approve from a pipe: exit $($r.Exit) $($r.Out)"
  Push-Location $work
  try { $nul = & cmd /c "`"$Oml`" code approve $id --json < NUL" | ConvertFrom-Json } finally { Pop-Location }
  Assert ($nul.error.type -eq 'TerminalRequired') "approve with NUL as stdin: $($nul | ConvertTo-Json -Compress)"
  $r = Invoke-Code @('reject', $id, '--reason', 'code-check', '--json')
  Assert ($r.Exit -eq 1 -and $r.Json.status -eq 'rejected') "reject: exit $($r.Exit) $($r.Out)"

  # 6a. The runs above went to the C# host (OmlCodeMode in oml.exe, src/CodeHost): its record is in the Python host's
  #     format with the runtime's own hash-chained log beside it. --host python gives the same answer. A pending
  #     call shows its whole arguments (5,000 characters), and a policy rule on an argument decides as before.
  $r = Invoke-Code @('run', '--json', '-f', '.oml/code/reads.py', '--arg', "spec=$spec")
  $id = $r.Json.executionId
  $start = Get-Content (Join-Path $work ".oml/codemode/executions/$id.jsonl") -TotalCount 1 | ConvertFrom-Json
  Assert ($r.Exit -eq 0 -and $start.host -like 'OmlCodeMode *' -and (Test-Path (Join-Path $work ".oml/codemode/host/executions/$id.jsonl"))) "C# host record: exit $($r.Exit) $($start | ConvertTo-Json -Compress)"
  $PythonHost = $true
  try { $p = Invoke-Code @('run', '--json', '-f', '.oml/code/reads.py', '--arg', "spec=$spec") } finally { $PythonHost = $false }
  $pstart = Get-Content (Join-Path $work ".oml/codemode/executions/$($p.Json.executionId).jsonl") -TotalCount 1 | ConvertFrom-Json
  Assert ($p.Exit -eq 0 -and -not $pstart.host -and ($p.Json.result | ConvertTo-Json -Compress -Depth 9) -eq ($r.Json.result | ConvertTo-Json -Compress -Depth 9) -and $p.Json.stats.toolCalls -eq $r.Json.stats.toolCalls) "--host python differs: $($p.Out) vs $($r.Out)"
  #     verify, show and executions of that execution on the C# host give what the Python host gives (show and executions
  #     need no Python at all there).
  $v = Invoke-Code @('verify', $id, '--json')
  $PythonHost = $true
  try { $pv = Invoke-Code @('verify', $id, '--json'); $ps = Invoke-Code @('show', $id, '--json'); $pe = Invoke-Code @('executions', '--limit', '3', '--json') } finally { $PythonHost = $false }
  Assert ($v.Exit -eq 0 -and $v.Json.verified -and $v.Out -eq $pv.Out) "verify on the C# host: $($v.Out) vs $($pv.Out)"
  $env:PATH = $noPythonPath
  try { $s = Invoke-Code @('show', $id, '--json'); $e = Invoke-Code @('executions', '--limit', '3', '--json') } finally { $env:PATH = $savedPath }
  Assert ($s.Exit -eq 0 -and $s.Out -eq $ps.Out -and $e.Exit -eq 0 -and $e.Out -eq $pe.Out -and $e.Json[1].verification -eq 'replay-ok') "show/executions on the C# host: $($s.Exit) $($e.Out) vs $($pe.Out)"
  $r = Invoke-Code @('run', '--json', '-') ('helpers.oml.gated("references", "' + ('x' * 5000) + '")')
  Assert ($r.Exit -eq 3 -and $r.Json.pending[0].args.args[1].Length -eq 5000) "pending arguments not whole: exit $($r.Exit)"
  $r = Invoke-Code @('reject', $r.Json.executionId, '--json')
  Assert ($r.Exit -eq 1 -and $r.Json.status -eq 'rejected') "reject on the C# host: $($r.Out)"

  # 6a2. A call the runtime times out (limits.call_timeouts) and a call that fails are recorded (the runtime's
  #      call_failed): approved, the resumed pass replays both as the same failures and never calls them again. A slow
  #      MCP server (tests/code/slow_mcp.py) writes a line per call it gets. code.requireTerminal is off in this
  #      folder's profile for the approval only (on again after).
  $slowLog = Join-Path $work 'slow-calls.log'
  @{ connectors = @{ slow = @{ type = 'mcp-stdio'; command = @($python, (Join-Path $PSScriptRoot 'code\slow_mcp.py'), $slowLog) } }
     policy = @{ allow = @('slow.sleep', 'slow.fail'); ask = @('slow.mark') }; limits = @{ call_timeouts = @{ 'slow.sleep' = 0.5 } }
     approval = @{ require_terminal = $false } } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $own -Encoding utf8NoBOM
  Push-Location $work
  try { $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'code.requireTerminal', 'off') } finally { Pop-Location }   # lowers an approval: a person's act
  try {
    $r = Invoke-Code @('run', '--json', '-') "r = call('slow.sleep', {'s': 3}, on_error='return')`nf = call('slow.fail', {}, on_error='return')`nm = call('slow.mark', {})`nreturn {'sleep': str(r), 'fail': str(f), 'mark': m}"
    Assert ($r.Exit -eq 3 -and $r.Json.pending[0].tool -eq 'slow.mark' -and ((Get-Content -LiteralPath $slowLog) -join ',') -eq 'sleep,fail') "timeout then pause: exit $($r.Exit) $($r.Out)"
    $id = $r.Json.executionId
    $a = Invoke-Code @('approve', $id, '--json')
    $kinds = @(Get-Content (Join-Path $work ".oml/codemode/host/executions/$id.jsonl") | ForEach-Object { ($_ | ConvertFrom-Json).kind })
    Assert ($a.Exit -eq 0 -and $a.Json.result.sleep -eq 'ToolTimeout: slow.sleep did not answer within 0.5s; it may still be running' -and $a.Json.result.fail -eq 'ToolError: it failed' -and $a.Json.result.mark -eq 'marked' -and $a.Json.stats.replayed -eq 2) "approve after a timeout: exit $($a.Exit) $($a.Out) $($a.Err)"
    Assert (((Get-Content -LiteralPath $slowLog) -join ',') -eq 'sleep,fail,mark' -and @($kinds | Where-Object { $_ -eq 'call_failed' }).Count -eq 2) "a timed-out or failed call ran again on resume: $((Get-Content -LiteralPath $slowLog) -join ',') log $($kinds -join ',')"
    # Item 36 (OmlCodeMode 3c88a60): the log records the bare message, so a failure replayed on two resumed passes
    # (two approvals) still reads one "ToolError: " prefix, never "ToolError: ToolError: it failed".
    Remove-Item -LiteralPath $slowLog -ErrorAction SilentlyContinue
    $r = Invoke-Code @('run', '--json', '-') "f = call('slow.fail', {}, on_error='return')`nm1 = call('slow.mark', {'n': 1})`nm2 = call('slow.mark', {'n': 2})`nreturn {'fail': str(f), 'm': [m1, m2]}"
    Assert ($r.Exit -eq 3) "two approvals, first pause: exit $($r.Exit) $($r.Out)"
    $id2 = $r.Json.executionId
    $a = Invoke-Code @('approve', $id2, '--json')
    Assert ($a.Exit -eq 3) "two approvals, second pause: exit $($a.Exit) $($a.Out)"
    $a = Invoke-Code @('approve', $id2, '--json')
    Assert ($a.Exit -eq 0 -and $a.Json.result.fail -eq 'ToolError: it failed') "a failure replayed twice must read one prefix: exit $($a.Exit) $($a.Out)"
    $failedLines = @(Get-Content (Join-Path $work ".oml/codemode/host/executions/$id2.jsonl") | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $_.kind -eq 'call_failed' })
    Assert ($failedLines.Count -eq 1 -and ((Get-Content -LiteralPath $slowLog) -join ',') -eq 'fail,mark,mark') "call_failed recorded once, fail called once: $((Get-Content -LiteralPath $slowLog) -join ',')"
  } finally {
    Push-Location $work
    try { & $Oml config set code.requireTerminal on *> $null } finally { Pop-Location }
    Set-Content -LiteralPath $own -Value '{}' -Encoding utf8NoBOM
  }

  # 6a3. The policy table: oml code's policy (OmlPolicy on the PolicyEngine) decides every case of
  #      tests/code/policy-cases.py as the Python runtime's policy.py does: action, rule and observe mode.
  $cases = Join-Path $work 'policy-cases.json'
  & $python (Join-Path $PSScriptRoot 'code\policy-cases.py') (Join-Path $repo 'codemode') $cases | Out-Null
  Assert ($LASTEXITCODE -eq 0) 'policy-cases.py failed'
  & 'C:\Program Files\dotnet\dotnet.exe' build -c Release -v q -nologo (Join-Path $PSScriptRoot 'CodeHostTests\CodeHostTests.csproj') | Out-Null
  Assert ($LASTEXITCODE -eq 0) 'CodeHostTests build failed'
  $table = & (Join-Path $PSScriptRoot 'CodeHostTests\bin\Release\net10.0\CodeHostTests.exe') $cases | Out-String
  Assert ($LASTEXITCODE -eq 0) "policy table: $table"
  Write-Host ('ok   code: ' + ($table -split "`n")[0].Trim())

  # 6b. The code daemon is retired (2.6.x): the C# host with the engine's warm sandbox answers faster. With code.daemon
  #     on, a run still goes to the C# host in its own process and no daemon starts; --daemon runs here and says so, and
  #     oml code daemon start refuses. (oml config set writes a project profile here.)
  Assert (-not (Test-Path (Join-Path $work '.oml/codemode/daemon.json'))) 'a daemon started with code.daemon at its default (off)'
  $profile = Join-Path $work '.oml/oml-config.json'
  $hadProfile = Test-Path $profile
  Push-Location $work
  try { $set = & $Oml config set code.daemon on --json 2>&1 | Out-String; $setExit = $LASTEXITCODE } finally { Pop-Location }
  Assert ($setExit -eq 0) "config set code.daemon on: $set"
  $r = Invoke-Code @('run', '--json', '1 + 1')
  $first = Get-Content (Join-Path $work ".oml/codemode/executions/$($r.Json.executionId).jsonl") -TotalCount 1 | ConvertFrom-Json
  Assert ($r.Exit -eq 0 -and $r.Json.result -eq 2 -and $first.host -like 'OmlCodeMode *' -and $first.sandbox -eq 'OmlCodeMode NDJSON v1') "run with code.daemon on: exit $($r.Exit) $($r.Out) $($r.Err) $($first | ConvertTo-Json -Compress)"
  Assert (-not (Test-Path (Join-Path $work '.oml/codemode/daemon.json'))) 'a daemon started with code.daemon on (retired)'
  $r = Invoke-Code @('run', '--json', '--daemon', '3')
  Assert ($r.Exit -eq 0 -and $r.Json.result -eq 3 -and $r.Err -match 'code\.daemon is off' -and $r.Err -match 'no longer runs a code daemon') "run --daemon: exit $($r.Exit) $($r.Out) $($r.Err)"
  $r = Invoke-Code @('daemon', 'start', '--json')
  Assert ($r.Exit -eq 2 -and $r.Json.error.type -eq 'UsageError' -and $r.Json.error.message -match 'no longer runs a code daemon' -and $r.Json.error.hint -notmatch 'config set code\.daemon on') "daemon start: exit $($r.Exit) $($r.Out)"
  Assert (-not (Test-Path (Join-Path $work '.oml/codemode/daemon.json'))) 'daemon start wrote daemon.json'
  # Only the daemon switch stays in the profile (and commands.server on, its default being off), so the policy checks
  # below see the rules of .oml/codemode.json alone.
  Set-Content -LiteralPath $profile '{ "version": 1, "code": { "daemon": true }, "commands": { "server": true }, "performance": { "warm": false }, "usage": { "log": false } }' -Encoding utf8NoBOM

  # 7. A missing program file is a usage error.
  $r = Invoke-Code @('run', '--json', '-f', '.oml/code/no-such-program.py')
  Assert ($r.Exit -eq 2 -and $r.Json.error.type -eq 'UsageError') "missing program: exit $($r.Exit) $($r.Out)"

  # 8. The project's .oml/codemode.json adds to oml's rules; oml's come first. A file that is not JSON is refused.
  $merged = if (Test-Path $own) { Get-Content -Raw $own | ConvertFrom-Json -AsHashtable } else { @{} }
  $merged.policy = @{ deny = @('oml.write'); allow = @('oml.read') }
  $merged.limits = @{ max_calls = 50 }
  $merged | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $own -Encoding utf8NoBOM
  # oml's own settings reach oml mcp (the runtime starts servers with a short list of host variables), as
  # ${NAME} references: nothing is written into the generated config as a value.
  $r = Invoke-Code @('config', '--json')
  Assert ($r.Json.connectors.oml.env.OML_EXE -eq '${OML_EXE}') "config env: $($r.Out)"
  $p = $r.Json.policy
  Assert ($r.Exit -eq 0 -and ($p.allow -join ',') -eq 'oml.read,oml.write' -and ($p.ask -join ',') -eq 'oml.gated' -and ($p.deny -join ',') -eq 'oml.write' -and $r.Json.limits.max_calls -eq 50 -and $r.Json.limits.timeout_s -eq 1800) "config merge: $($r.Out)"
  Assert ($r.Json.connectors.oml.cwd -eq ($work -replace '\\', '/') -and $r.Json.approval.require_terminal -eq $true) "config: cwd or approval $($r.Out)"
  Assert ($r.Json.limits.max_value_bytes -eq 67108864 -and $r.Json.limits.max_result_chars -eq 67108864 -and $r.Json.limits.max_log_chars -eq 67108864) "config: oml's limits (nothing cut by default) $($r.Json.limits | ConvertTo-Json -Compress)"
  # oml never cuts what reaches the agent: a result and printed output far over the old 24,000 characters come back whole.
  $r = Invoke-Code @('run', '--json', '-') 'print("p" * 40000); return "x" * 60000'
  Assert ($r.Exit -eq 0 -and -not $r.Json.resultTruncated -and $r.Json.result.Length -eq 60000 -and ($r.Json.logs -replace '\s', '').Length -ge 40000) "a 60,000-character result and 40,000 printed characters, whole: resultTruncated=$($r.Json.resultTruncated) result=$($r.Json.result.Length) logs=$("$($r.Json.logs)".Length)"
  # json is in the program's globals without an import, on the engine host and on the Python host.
  $r = Invoke-Code @('run', '--json', '-') 'print(json.dumps({"a":1}))'
  Assert ($r.Exit -eq 0 -and "$($r.Json.logs)".Contains('{"a": 1}')) "json without import (engine host): exit=$($r.Exit) $($r.Out)"
  $PythonHost = $true
  try { $r = Invoke-Code @('run', '--json', '-') 'print(json.dumps({"a":1}))' } finally { $PythonHost = $false }
  Assert ($r.Exit -eq 0 -and "$($r.Json.logs)".Contains('{"a": 1}')) "json without import (python host): exit=$($r.Exit) $($r.Out)"
  # The three keys a person sets in .oml/codemode.json win over oml's: a result over max_result_chars is cut, with the
  # command that reads the rest.
  $saved = Get-Content -Raw $own
  $tight = $merged.Clone(); $tight.limits = @{ max_calls = 50; max_result_chars = 500; max_value_bytes = 3000000 }; $tight.approval = @{ require_terminal = $false }
  $tight | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $own -Encoding utf8NoBOM
  try {
    $r = Invoke-Code @('config', '--json')
    # approval.require_terminal false in the file is ignored while code.requireTerminal is on (a person's setting): it can only tighten.
    Assert ($r.Json.limits.max_result_chars -eq 500 -and $r.Json.limits.max_value_bytes -eq 3000000 -and $r.Json.approval.require_terminal -eq $true -and $r.Err -match 'lowers approval') "override of the limits, approval pinned: $($r.Out) $($r.Err)"
    $r = Invoke-Code @('run', '--json', '-') 'return "y" * 3000'
    Assert ($r.Exit -eq 0 -and $r.Json.resultTruncated -and $r.Json.resultChars -ge 3000 -and $r.Json.result.Length -lt 1000 -and $r.Json.hint -match 'code get \S+ --select result') "max_result_chars from .oml/codemode.json: $($r.Out)"
    # The file cannot replace oml's rules, switch the policy off or let an allow default reach oml.gated either.
    @{ approval = @{ require_terminal = $false }; policy = @{ replace = $true; mode = 'observe'; default = 'allow' } } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $own -Encoding utf8NoBOM
    $r = Invoke-Code @('config', '--json')
    Assert ($r.Exit -eq 0 -and ($r.Json.policy.ask -join ',') -eq 'oml.gated' -and ($r.Json.policy.allow -join ',') -eq 'oml.read,oml.write' -and $r.Json.policy.mode -eq 'enforce' -and $r.Json.policy.default -eq 'ask' -and $r.Json.approval.require_terminal -eq $true -and $r.Err -match 'policy\.replace') "the file lowered approval: $($r.Out) $($r.Err)"
  } finally { Set-Content -LiteralPath $own -Value $saved -NoNewline -Encoding utf8NoBOM }
  $r = Invoke-Code @('run', '--json', 'helpers.oml.write("new", "W.oml", "--name", "W")')
  Assert ($r.Exit -eq 1 -and $r.Json.error.type -eq 'PolicyDenied') "deny rule from .oml/codemode.json: exit $($r.Exit) $($r.Out)"
  Copy-Item $own "$own.good"
  Set-Content -LiteralPath $own -Value '{"connectors": ' -Encoding utf8NoBOM
  $r = Invoke-Code @('doctor', '--json')
  Assert ($r.Exit -eq 2 -and $r.Json.error.type -eq 'ConfigError' -and $r.Json.error.message -match 'codemode\.json') "bad .oml/codemode.json: exit $($r.Exit) $($r.Out)"
  Move-Item -Force "$own.good" $own

  # 9. What agents read: the execute tool's description and the instructions block name the oml tools and helpers.
  $r = Invoke-Code @('prompt')
  Assert ($r.Exit -eq 0 -and $r.Out -match 'oml\.read' -and $r.Out -match 'oml\.gated' -and $r.Out -match 'helpers\.oml' -and $r.Out -match 'pauses until the user approves') "prompt: $($r.Out)"
  $r = Invoke-Code @('instructions')
  Assert ($r.Exit -eq 0 -and $r.Out -match '\.oml/code/' -and $r.Out -match 'code run --json -f' -and $r.Out -match 'Never approve it yourself') "instructions: $($r.Out)"

  # 9b. A failed program logs its error in the usage log, not "(no message)": the runtime prints through its own streams,
  #     which oml relays (byte for byte, the answer above is unchanged) and keeps the start of for the log.
  #     usage.log is turned on in this folder's config for the run, and LOCALAPPDATA is a scratch folder so the file is this check's.
  $savedLocalApp9b = $env:LOCALAPPDATA
  $env:LOCALAPPDATA = Join-Path $work 'localappdata-log'
  $usage = Join-Path $env:LOCALAPPDATA 'oml-cli\usage.jsonl'
  Push-Location $work
  try { & $Oml config set usage.log on | Out-Null } finally { Pop-Location }
  Assert ($LASTEXITCODE -eq 0) 'config set usage.log on failed'
  try {
    Set-Content -LiteralPath (Join-Path $work '.oml\code\boom.py') -Encoding utf8NoBOM -Value 'raise ValueError("boom in the program")'
    $r = Invoke-Code @('run', '--json', '-f', '.oml/code/boom.py')
    Assert ($r.Exit -eq 1 -and $r.Json.status -eq 'error' -and $r.Json.error.message -eq 'boom in the program') "failed program answer: exit $($r.Exit) $($r.Out) $($r.Err)"
    $line = Get-Content -LiteralPath $usage | ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $_.cmd -eq 'code' -and $_.exit -eq 1 } | Select-Object -Last 1
    Assert ($line -and $line.error -eq 'boom in the program') "the usage log of a failed oml code run: $($line | ConvertTo-Json -Compress)"
  } finally {
    $env:LOCALAPPDATA = $savedLocalApp9b
    Push-Location $work
    try { & $Oml config set usage.log off | Out-Null } finally { Pop-Location }
  }

  # 9c. The programs the prompts and the guide teach run against a small project and return what they promise. Every
  #     python program in prompts/*.md (a ```python fence, and the one-line `import re; return ...` of PromptAfterUpdate)
  #     and the example of skill/reference/commands.md: placeholders filled, run with oml code run, and each fails the
  #     test when it errors or returns None or an empty value. FirstPrompt's risks.py must return a rule, title, module
  #     and element for every high finding (a title is in rules[rule], not in the finding: the step once read f["title"]).
  $pp = Join-Path $work 'modules\App'
  New-Item -ItemType Directory -Force $pp | Out-Null
  $savedLocalAppData = $env:LOCALAPPDATA
  $env:LOCALAPPDATA = Join-Path $work 'localappdata'
  Push-Location $work
  try {
    & $Oml new (Join-Path $pp 'Bad0.oml') --name Bad --kind CrossDevice | Out-Null
    $a = (& $Oml apply (Join-Path $pp 'Bad0.oml') (Join-Path $PSScriptRoot 'check-bad.json') (Join-Path $pp 'Bad.oml') | Out-String | ConvertFrom-Json)
    Assert ($a.saved) "prompt programs: the Bad module did not save: $a"
    Remove-Item (Join-Path $pp 'Bad0.oml')
    & $Oml new (Join-Path $pp 'Orders0.oml') --name Orders | Out-Null
    $a = (& $Oml apply (Join-Path $pp 'Orders0.oml') (Join-Path $PSScriptRoot 'datamodel.json') (Join-Path $pp 'Orders.oml') | Out-String | ConvertFrom-Json)
    Assert ($a.saved) "prompt programs: the Orders module did not save: $a"
    Remove-Item (Join-Path $pp 'Orders0.oml')
    & $Oml map build prompts --in modules | Out-Null
    & $Oml memory init | Out-Null
    & $Oml memory add 'oml 2.0.0: a note for the update program' --kind fact | Out-Null
    Assert ($LASTEXITCODE -eq 0) 'prompt programs: memory add failed'
    $memory = Invoke-Code @('run','--json','-') 'helpers.oml.read("memory","why","0")["status"]'
    Assert ($memory.Exit -eq 0 -and $memory.Json.result -eq 'unknown') "Code Mode evidence lookup: $($memory.Out)"

    # The prompt programs run on the default host (code.daemon off: the C# host), as agents run them.
    $profileText = Get-Content -Raw $profile
    Set-Content -LiteralPath $profile '{ "version": 1, "code": { "daemon": false }, "commands": { "server": true }, "performance": { "warm": false }, "usage": { "log": false } }' -Encoding utf8NoBOM
    if (Test-Path (Join-Path $work '.oml/codemode/daemon.json')) { & $Oml code daemon stop --json 2>&1 | Out-Null }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $programs = New-Object System.Collections.Generic.List[object]
    $fill = { param($s) $s.Replace('<App>', 'App').Replace('<Module>', 'Orders').Replace('<flow path>', 'FetchOrder').Replace('<Entity>', 'Order') }
    foreach ($f in Get-ChildItem (Join-Path $repo 'prompts') -Filter *.md) {
      $text = (Get-Content -Raw -LiteralPath $f.FullName -Encoding utf8).Replace("`r`n", "`n")
      $i = 0
      foreach ($m in [regex]::Matches($text, '(?ms)^( *)```python\n(.*?)^\1```')) {
        $indent = $m.Groups[1].Value.Length
        $code = (($m.Groups[2].Value -split "`n" | ForEach-Object { if ($_.Length -ge $indent) { $_.Substring($indent) } else { $_ } }) -join "`n")
        $i++; $programs.Add([pscustomobject]@{ Name = "prompts/$($f.Name) program $i"; Code = (& $fill $code) })
      }
      foreach ($m in [regex]::Matches($text, '`(import re; return [^`\n]+)`')) { $i++; $programs.Add([pscustomobject]@{ Name = "prompts/$($f.Name) program $i"; Code = $m.Groups[1].Value.Replace('; return', "`nreturn", 1) }) }
    }
    $guideText = (Get-Content -Raw -LiteralPath (Join-Path $repo 'skill\reference\commands.md') -Encoding utf8).Replace("`r`n", "`n")
    $g = [regex]::Match($guideText, '(?ms)^```python\n(oml = helpers\.oml\nfiles = .*?)^```')
    Assert $g.Success 'prompt programs: the code mode example of commands.md is gone'
    $programs.Add([pscustomobject]@{ Name = 'commands.md code mode example'; Code = $g.Groups[1].Value.Replace('modules/Orders.oml', 'modules/App/Orders.oml').Replace('modules/Customers.oml', 'modules/App/Bad.oml') })
    Assert ($programs.Count -ge 4 -and ($programs | Where-Object Name -like 'prompts/FirstPrompt.md*').Count -ge 2 -and ($programs | Where-Object Name -like 'prompts/PromptAfterUpdate.md*').Count -ge 1) "prompt programs: found only $(($programs | ForEach-Object Name) -join ', ')"
    $n = 0
    foreach ($p in $programs) {
      $n++
      $file = ".oml/code/prompt-$n.py"
      Set-Content -LiteralPath (Join-Path $work $file) -Encoding utf8NoBOM -Value $p.Code
      $r = Invoke-Code @('run', '--json', '-f', $file)
      Assert ($r.Exit -eq 0 -and $r.Json.status -eq 'completed') "$($p.Name) did not run: exit $($r.Exit) $($r.Out) $($r.Err)`n$($p.Code)"
      $v = $r.Json.result
      Assert ($null -ne $v -and "$v" -ne '' -and -not ($v -is [array] -and $v.Count -eq 0)) "$($p.Name) returned nothing: $($r.Out)`n$($p.Code)"
      if ($p.Code -match '"high"') {
        $high = @($v.high)
        Assert ($high.Count -ge 5 -and $v.summary.high -eq $high.Count) "$($p.Name): $($high.Count) high findings listed, the summary says $($v.summary.high)"
        foreach ($h in $high) { foreach ($k in 'rule', 'title', 'module', 'element') { Assert ($h.PSObject.Properties.Name -contains $k -and $null -ne $h.$k) "$($p.Name): a high finding has no $k`: $($h | ConvertTo-Json -Compress)" } }
        Assert (-not @($high | Where-Object { -not $_.rule -or -not $_.title -or -not $_.module }).Count) "$($p.Name): a high finding has an empty rule, title or module: $($high | ConvertTo-Json -Compress)"
      }
    }
    $flowsProgram = $programs | Where-Object { $_.Code -match 'flows = oml\.many' } | Select-Object -First 1
    Assert $flowsProgram 'prompt programs: FirstPrompt has no flows program'
    $update = $programs | Where-Object { $_.Name -like 'prompts/PromptAfterUpdate.md*' } | Select-Object -First 1
    $r = Invoke-Code @('run', '--json', '-f', ".oml/code/prompt-$($programs.IndexOf($update) + 1).py")
    Assert (($r.Json.result -join ',') -eq 'oml 2.0.0') "PromptAfterUpdate step 1 did not find the saved note: $($r.Out)"
    Write-Host "ok   code: $($programs.Count) programs of prompts/*.md and commands.md run against a small project and return what they promise ($([math]::Round($sw.Elapsed.TotalSeconds, 1)) s)"
    Set-Content -LiteralPath $profile $profileText -NoNewline -Encoding utf8NoBOM
  } finally {
    Pop-Location
    $env:LOCALAPPDATA = $savedLocalAppData
  }

  # 9b. Parallel calls in one fresh folder write .oml/codemode/config.json together: none may fail on the file (Windows
  # refused a replace while another oml read or replaced it: "Access to the path is denied", seen in badinput-check).
  $race = Join-Path $work 'race'
  $raceFails = @(foreach ($round in 1..3) {
      Remove-Item -LiteralPath $race -Recurse -Force -ErrorAction SilentlyContinue
      New-Item -ItemType Directory -Force (Join-Path $race '.oml') | Out-Null
      Set-Content -LiteralPath (Join-Path $race '.oml\codemode.json') -Value '{}' -Encoding utf8NoBOM
      1..12 | ForEach-Object -ThrottleLimit 12 -Parallel {
        Set-Location $using:race
        $text = (& $using:Oml code run --help 2>&1 | Out-String)
        if ($LASTEXITCODE -ne 0 -or $text -notmatch 'usage:') { "round $($using:round) call ${_}: exit $LASTEXITCODE $text" }
      }
    })
  Assert ($raceFails.Count -eq 0) "parallel oml code calls in one folder: $($raceFails -join '; ')"
  Write-Host 'ok   code: 3 rounds of 12 parallel oml code calls in one fresh folder all write the config and print the usage'

  # 10. The runtime's own unit cases (pure logic, isolated states): a few seconds.
  Push-Location (Join-Path $repo 'codemode\tests')
  try { $unit = & $python -m unittest test_pure_logic test_isolated test_oml_patches 2>&1 | Out-String; $unitExit = $LASTEXITCODE } finally { Pop-Location }
  Assert ($unitExit -eq 0 -and $unit -match '(?m)^OK') "codemode unit cases: $unit"
  Write-Host "ok   code: missing Python, doctor, parallel reads and a write, stdin, list forms, top-level return, 2 MB and 20 MB values, gated pause and reject, approve refused (pipe, NUL), the C# host (its record, --host python the same, verify, show and executions, whole pending arguments, a timed-out and a failed call replayed on approve, never run again), the daemon retired (code.daemon on starts none, --daemon and daemon start say so), merge and limit overrides, prompt, instructions, $([regex]::Match($unit, 'Ran \d+ tests').Value) of the runtime"
}
finally {
  $env:PATH = $savedPath
  # The daemon holds this oml.exe (its oml mcp server) and the work folder until it idles out: stop it first.
  if (Test-Path (Join-Path $work '.oml/codemode/daemon.json')) { Push-Location $work; try { & $Oml code daemon stop --json 2>&1 | Out-Null } finally { Pop-Location } }
  Remove-TestWorkFolder $work
}
