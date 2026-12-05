# oml browser's agent steps ({"act": ...}) and their recording cache, on tests/fixtures/e2e/pages/todo.html served from 127.0.0.1,
# in a headless browser session of the test's own (OML_BROWSER_SESSION in the test folder):
#   route (a): a run stops at the agent step (exit 3), oml browser do records each action, the next run replays and saves it
#   route (b): the recorder snippet runs in the session's page through browser raw (as an agent's own JavaScript tool would),
#              its recording goes in with oml browser cache save, the next run replays and saves it
#   replay with no agent, also under --strict-cache; secrets never in a cache file; anchors that do not happen fail the step;
#   a renamed target is stale (exit 5 under --strict-cache, nothing written; otherwise the agent is asked and the file set aside);
#   the recorder snippet across a full page load (and --full, with e2e's reader), $unique:<name> slots, end anchors inside an iframe,
#   truncation (a typed text over 4096 characters, over 50 actions); cache list, show and clear;
#   route (c): a browser of the test's own with a DevTools port, attached (only that process tree is killed).
# Needs a DevTools browser; skips on a machine without one.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'browser-cache'
$server = $null
$saved = @{ OML_LOG = $env:OML_LOG; OML_BROWSER_SESSION = $env:OML_BROWSER_SESSION; OML_TEST_PW = $env:OML_TEST_PW; APP_PASSWORD = $env:APP_PASSWORD }
$sessionStarted = $false
try {
  function Require($condition, $message) { if (-not $condition) { throw "browser-cache: $message" } }
  function Call { $text = (& $Oml @args 2>$null) -join "`n"; $code = $LASTEXITCODE; $json = try { $text | ConvertFrom-Json } catch { $null }; [pscustomobject]@{ Code = $code; Json = $json; Text = $text } }
  $env:OML_LOG = '0'
  $env:OML_BROWSER_SESSION = Join-Path $Tmp 'browser-session.json'
  # Values that must never be written to a cache file.
  $env:OML_TEST_PW = 'envSecret-Q7x91'
  $env:APP_PASSWORD = 'appSecret-K3m22'
  $handTyped = 'handTyped-Z5w48'
  # The test folder is the project: its .oml/browser-cache holds the recordings.
  New-Item -ItemType Directory -Force (Join-Path $Tmp '.oml') | Out-Null
  '{}' | Set-Content (Join-Path $Tmp '.oml/oml-config.json')
  $cacheDir = Join-Path $Tmp '.oml/browser-cache'
  $root = Join-Path $PSScriptRoot 'fixtures/e2e'

  # Two ports, each as 127.0.0.1 and localhost: localhost:<port+1> is another site (an iframe of another origin, out of process).
  $started = Start-OnFreePorts 'browser-cache page server' -Count 2 -Start { param($port) Start-Job -ArgumentList $port, $root -ScriptBlock {
    param($port, $root)
    $l = [Net.HttpListener]::new()
    foreach ($p in $port, ($port + 1)) { $l.Prefixes.Add("http://127.0.0.1:$p/"); $l.Prefixes.Add("http://localhost:$p/") }
    $l.Start()
    while ($l.IsListening) {
      $c = $l.GetContext()
      try {
        $rel = [Uri]::UnescapeDataString($c.Request.Url.AbsolutePath).TrimStart('/')
        $file = [IO.Path]::GetFullPath((Join-Path $root $rel))
        if ($file.StartsWith($root) -and (Test-Path -LiteralPath $file -PathType Leaf)) {
          $bytes = [IO.File]::ReadAllBytes($file)
          $c.Response.ContentType = 'text/html; charset=utf-8'
          $c.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        } else { $c.Response.StatusCode = if ($rel -eq 'favicon.ico') { 204 } else { 404 } }
      } catch { $c.Response.StatusCode = 500 }
      $c.Response.Close()
    }
  } }
  $port = $started.Port; $server = $started.Handle
  $base = "http://127.0.0.1:$port/"

  function Script($name, $steps) {
    $path = Join-Path $Tmp "$name.json"
    @{ baseUrl = $base; timeout = 4000; steps = $steps } | ConvertTo-Json -Depth 12 | Set-Content $path
    $path
  }
  $open = @{ open = 'pages/todo.html' }
  $mode = { param($m) @{ raw = 'Runtime.evaluate'; params = @{ expression = "setMode('$m')" } } }

  $probe = Script 'probe' @($open)
  $r = Call browser run $probe --no-session
  if ($r.Json.engine -ne 'cdp') { Write-Host "skip browser cache: no DevTools browser here (engine: $($r.Json.engine))"; return }

  # Strict with nothing recorded: exit 5, and nothing is written.
  $a = Script 'a' @($open, @{ act = 'add a todo called milk'; cache = 'add-milk' }, @{ expect = @{ text = '1 item' } })
  $r = Call browser run $a --no-session --strict-cache
  Require ($r.Code -eq 5 -and $r.Json.agent.reason -eq 'missing') "a strict run with no recording must exit 5 (missing): $($r.Text)"
  Require (-not (Test-Path $cacheDir)) 'a strict run wrote to the cache folder'
  Write-Host 'ok   browser cache: --strict-cache with no recording fails with exit 5 and writes nothing'

  $r = Call browser start
  Require ($r.Code -eq 0) "browser start failed: $($r.Text)"
  $sessionStarted = $true

  # Route (a): the run stops for the agent, browser do records, the next run replays and saves.
  $r = Call browser run $a
  Require ($r.Code -eq 3 -and $r.Json.agent.instruction -eq 'add a todo called milk' -and $r.Json.agent.routes.session -match 'oml browser do' -and $r.Json.agent.routes.ownBrowser -match 'oml browser recorder') "the run must stop at the agent step with exit 3 and the routes: $($r.Text)"
  Require ($r.Json.agent.page.url -match 'todo.html') "the agent's JSON has no page summary: $($r.Text)"
  Require ($r.Json.steps[2].skipped) 'the steps after the agent step must be skipped'
  $d1 = Call browser do fill 'label:Password' '$env:OML_TEST_PW'
  $d2 = Call browser do fill 'label:Password' $handTyped
  $d3 = Call browser do fill 'label:New todo' 'milk'
  $d4 = Call browser do click 'testid:add-todo'
  Require ($d4.Code -eq 0 -and $d4.Json.recorded.actions -eq 4) "browser do did not record 4 actions: $($d1.Text) | $($d2.Text) | $($d3.Text) | $($d4.Text)"
  Require ($d2.Text -notmatch $handTyped) "browser do printed a hand-typed password: $($d2.Text)"
  $r = Call browser run $a
  Require ($r.Code -eq 0 -and $r.Json.steps[2].cache -match '^saved ') "the second run must replay the new recording and save it at the check: $($r.Text)"
  $file = ($r.Json.steps[2].cache -replace '^saved ', '')
  $rec = Get-Content -LiteralPath $file -Raw
  foreach ($secret in @($env:OML_TEST_PW, $env:APP_PASSWORD, $handTyped)) { Require ($rec -notmatch [regex]::Escape($secret)) "the cache file holds a secret value ($file)" }
  Require ($rec -match '\$env:OML_TEST_PW' -and $rec -match '\$env:APP_PASSWORD') "the cache file must keep secrets as references: $rec"
  $json = $rec | ConvertFrom-Json
  Require ($json.source -eq 'do' -and $json.actions.Count -eq 4 -and ($json.anchors.appeared | Where-Object { $_.role -eq 'listitem' -and ($_.name -eq 'milk' -or $_.text -eq 'milk') })) "the recording lacks its actions or the milk anchor: $rec"
  Require (-not (Test-Path (Join-Path $cacheDir 'pending/*.json'))) 'the pending file stayed after the save'
  $r = Call browser run $a
  Require ($r.Code -eq 0 -and $r.Json.steps[1].cache -eq 'replayed') "a saved recording must replay with no agent: $($r.Text)"
  $r = Call browser run $a --no-session --strict-cache
  Require ($r.Code -eq 0 -and $r.Json.steps[1].cache -eq 'replayed') "a saved recording must replay under --strict-cache in a fresh browser: $($r.Text)"
  Write-Host 'ok   browser cache: route (a) browser do records, the next run saves at the check, later runs replay (also --strict-cache); secrets stay references'

  # Anchors that do not happen fail the step (exit 1); the recording stays.
  $n = Script 'noop' @($open, (& $mode 'noop'), @{ act = 'add a todo called milk'; cache = 'add-milk' }, @{ expect = @{ text = '1 item' } })
  $r = Call browser run $n --no-session
  Require ($r.Code -eq 1 -and $r.Json.steps[2].error -match 'did not happen again' -and $r.Json.steps[2].error -match 'milk') "a replay whose effect does not happen must fail: $($r.Text)"
  Require (Test-Path -LiteralPath $file) 'a failed anchor check removed the recording'
  Write-Host 'ok   browser cache: a replay whose end anchors do not hold fails the step'

  # A renamed target is stale: --strict-cache fails with exit 5 and writes nothing; a normal run asks the agent and sets it aside.
  $s = Script 'stale' @($open, (& $mode 'rename'), @{ act = 'add a todo called milk'; cache = 'add-milk' }, @{ expect = @{ text = '1 item' } })
  $before = (Get-FileHash -LiteralPath $file).Hash
  $r = Call browser run $s --no-session --strict-cache
  Require ($r.Code -eq 5 -and $r.Json.agent.reason -match '^stale') "a stale recording under --strict-cache must exit 5: $($r.Text)"
  Require ((Get-FileHash -LiteralPath $file).Hash -eq $before -and @(Get-ChildItem $cacheDir -Recurse -File).Count -eq 1) 'a strict run changed the cache folder'
  $r = Call browser run $s --no-session
  Require ($r.Code -eq 3 -and $r.Json.agent.reason -match '^stale' -and $r.Json.agent.do -match 'part way') "a stale recording must ask the agent: $($r.Text)"
  Require (-not (Test-Path -LiteralPath $file) -and (Test-Path -LiteralPath ($file -replace '\.json$', '.stale.json'))) 'the stale recording was not set aside'
  Write-Host 'ok   browser cache: a renamed target is stale (exit 5 under --strict-cache, nothing written; otherwise the agent is asked)'

  # Route (b): the recorder snippet in the page (run through browser raw, as an agent's JavaScript tool would), cache save, replay.
  $b = Script 'b' @($open, @{ act = 'add a todo called bread'; cache = 'add-bread' }, @{ expect = @{ text = 'bread' } })
  $r = Call browser run $b
  Require ($r.Code -eq 3) "route (b): the run must stop at the agent step: $($r.Text)"
  $snippetFile = Join-Path $Tmp 'recorder.js'
  $r = Call browser recorder --out $snippetFile
  Require ($r.Code -eq 0 -and (Get-Item $snippetFile).Length -lt 20000) "browser recorder --out failed or is not small: $($r.Text)"
  $evalFile = Join-Path $Tmp 'eval.json'
  @{ expression = (Get-Content $snippetFile -Raw); returnByValue = $true } | ConvertTo-Json -Depth 4 | Set-Content $evalFile
  $r = Call browser raw Runtime.evaluate $evalFile
  Require ($r.Json.result.result.value -match 'oml recorder: on') "the snippet did not start: $($r.Text)"
  $null = Call browser do fill 'label:New todo' 'bread'
  $null = Call browser do press Enter 'label:New todo'
  @{ expression = 'JSON.stringify(window.__omlRecording.take())'; returnByValue = $true } | ConvertTo-Json | Set-Content $evalFile
  $r = Call browser raw Runtime.evaluate $evalFile
  $taken = $r.Json.result.result.value
  $recFile = Join-Path $Tmp 'recording.json'
  $taken | Set-Content $recFile
  $t = $taken | ConvertFrom-Json
  Require ($t.actions.Count -eq 2 -and $t.actions[0].do -eq 'fill' -and $t.actions[0].value -eq 'bread' -and $t.actions[0].target.label -eq 'New todo' -and $t.actions[1].do -eq 'press' -and $t.actions[1].key -eq 'Enter') "the snippet recorded other actions: $taken"
  $r = Call browser cache save --script $b --step 2 $recFile
  Require ($r.Code -eq 0 -and $r.Json.saved -eq 'pending' -and $r.Json.actions -eq 2) "cache save failed: $($r.Text)"
  $r = Call browser run $b
  Require ($r.Code -eq 0 -and $r.Json.steps[2].cache -match '^saved ') "route (b): the run must replay the snippet's recording and save it: $($r.Text)"
  $bJson = Get-Content -LiteralPath ($r.Json.steps[2].cache -replace '^saved ', '') -Raw | ConvertFrom-Json
  Require ($bJson.source -eq 'recorder') "route (b): the saved recording is not the snippet's: $($bJson | ConvertTo-Json -Depth 6)"
  $r = Call browser run $b --no-session --strict-cache
  Require ($r.Code -eq 0) "route (b): the recording must replay under --strict-cache: $($r.Text)"
  $full = Call browser recorder --full --out (Join-Path $Tmp 'full.js')
  Require ($full.Json.chars -gt 90000) "browser recorder --full must embed the reader: $($full.Text)"
  Write-Host 'ok   browser cache: route (b) the recorder snippet records in the page, cache save takes it, the next run replays and saves it'

  # The recorder snippet across a full page load: run on page A (plain), a click on a link loads page B, run again on B (the --full snippet,
  # with e2e's reader inside), and the actions of both pages come out in one recording that replays across the load.
  function EvalPage($js) {
    $f = Join-Path $Tmp 'eval-page.json'
    @{ expression = $js; returnByValue = $true } | ConvertTo-Json -Depth 4 | Set-Content $f
    (Call browser raw Runtime.evaluate $f).Json.result.result.value
  }
  $nv = Script 'nav' @(@{ open = 'pages/nav-a.html' }, @{ act = 'give a name, go to the next page and send an email'; cache = 'nav' }, @{ expect = @{ text = 'Sent to ana@example.test' } })
  $r = Call browser run $nv
  Require ($r.Code -eq 3) "recorder across a load: the run must stop at the agent step: $($r.Text)"
  $on = EvalPage (Get-Content (Join-Path $Tmp 'recorder.js') -Raw)
  Require ($on -match 'oml recorder: on, \d+ action' -and $on -match '__omlRecording\.clear\(\)') "recorder across a load: the plain snippet did not start on page A: $on"
  # An earlier step's last actions can still be in sessionStorage (here: the todo page's pagehide after route (b)); clear() starts clean.
  Require ((EvalPage 'window.__omlRecording.clear()') -eq 'cleared') 'recorder across a load: clear() did not answer cleared'
  $null = Call browser do fill 'label:Name' 'Ana'
  $d = Call browser do click 'role:link[name=Next page]'
  Require ($d.Code -eq 0 -and (EvalPage 'location.pathname') -match 'nav-b\.html$') "recorder across a load: the link did not load page B: $($d.Text)"
  $gone = EvalPage 'typeof window.__omlRecording'
  Require ($gone -eq 'undefined') "recorder across a load: the snippet's object should be gone after the load, not $gone"
  $on = EvalPage (Get-Content (Join-Path $Tmp 'full.js') -Raw)
  Require ($on -match 'oml recorder: on, 2 action') "recorder across a load: the --full snippet on page B must find page A's 2 actions in sessionStorage: $on"
  $null = Call browser do fill 'label:Email' 'ana@example.test'
  $null = Call browser do click 'role:button[name=Send]'
  $taken = EvalPage 'JSON.stringify(window.__omlRecording.take())'
  $nvFile = Join-Path $Tmp 'nav-recording.json'
  $taken | Set-Content $nvFile
  $t = $taken | ConvertFrom-Json
  $kinds = ($t.actions | ForEach-Object { $_.do }) -join ','
  Require ($kinds -eq 'fill,click,fill,click') "recorder across a load: the actions are $kinds, expected fill,click,fill,click: $taken"
  Require ($t.actions[0].target.label -eq 'Name' -and $t.actions[0].value -eq 'Ana' -and $t.actions[1].target.role -eq 'link' -and $t.actions[1].target.name -eq 'Next page') "recorder across a load: page A's actions (plain snippet) are wrong: $taken"
  $e = $t.actions[2].target
  Require ($e.role -eq 'textbox' -and $e.name -eq 'Email' -and $e.label -eq 'Email' -and $e.tag -eq 'input' -and $t.actions[2].value -eq 'ana@example.test' -and $t.actions[3].target.role -eq 'button' -and $t.actions[3].target.name -eq 'Send') "recorder across a load: the --full snippet (e2e's reader) described page B's targets differently: $taken"
  $r = Call browser cache save --script $nv --step 2 $nvFile
  Require ($r.Code -eq 0 -and $r.Json.actions -eq 4) "recorder across a load: cache save: $($r.Text)"
  $r = Call browser run $nv
  Require ($r.Code -eq 0 -and $r.Json.steps[2].cache -match '^saved ') "recorder across a load: the recording must replay across the page load and save: $($r.Text)"
  $r = Call browser run $nv --no-session --strict-cache
  Require ($r.Code -eq 0 -and $r.Json.steps[1].cache -eq 'replayed') "recorder across a load: the saved recording must replay under --strict-cache: $($r.Text)"
  Write-Host 'ok   browser cache: the recorder snippet survives a full page load (re-run keeps the earlier actions in sessionStorage); --full runs with e2e''s reader; the 4 actions replay across the load'

  # $unique:<name>: a value new on every run. The agent is told this run's value; the recording keeps a slot, not the value; a replay fills in
  # the next run's value (the expect after it asks for the same $unique, so a replay that typed the old value fails).
  $uq = Script 'unique' @($open, @{ act = 'add a todo called $unique:todo'; cache = 'add-unique' }, @{ expect = @{ text = '$unique:todo' } })
  $r = Call browser run $uq
  Require ($r.Code -eq 3 -and $r.Json.agent.uniques.todo -match '^todo-[a-z0-9]{6}$' -and $r.Json.agent.instruction -match 'called todo-[a-z0-9]{6}$') "unique: the agent must be told this run's value: $($r.Text)"
  $v1 = $r.Json.agent.uniques.todo
  $null = Call browser do fill 'label:New todo' $v1
  $d = Call browser do click 'testid:add-todo'
  Require ($d.Code -eq 0 -and $d.Json.recorded.actions -eq 2) "unique: browser do did not record: $($d.Text)"
  # The pending file keeps this run's values apart ("uniques", to template what the agent does); its actions hold only the slot.
  $pendingJson = Get-Content -LiteralPath $d.Json.recorded.file -Raw | ConvertFrom-Json
  $pendingActions = $pendingJson.actions | ConvertTo-Json -Depth 8
  Require ($pendingJson.uniques.todo -eq $v1 -and $pendingActions -notmatch [regex]::Escape($v1) -and $pendingActions.Contains('{{unique:todo}}')) "unique: the pending actions hold the value, not the slot: $pendingActions"
  $r = Call browser run $uq
  Require ($r.Code -eq 0 -and $r.Json.steps[2].cache -match '^saved ') "unique: the new recording must replay with another value and save: $($r.Text)"
  $uFile = ($r.Json.steps[2].cache -replace '^saved ', '')
  $rec = Get-Content -LiteralPath $uFile -Raw
  Require ($rec -notmatch [regex]::Escape($v1) -and $rec -notmatch 'todo-[a-z0-9]{6}' -and $rec.Contains('{{unique:todo}}') -and $rec -notmatch '"uniques"') "unique: the saved recording must hold only the slot: $rec"
  $uj = $rec | ConvertFrom-Json
  Require ($uj.actions[0].value -eq '{{unique:todo}}' -and ($uj.anchors.appeared | Where-Object { $_.role -eq 'listitem' -and ($_.name -eq '{{unique:todo}}' -or $_.text -eq '{{unique:todo}}') })) "unique: the actions or anchors lack the slot: $rec"
  $r = Call browser run $uq
  Require ($r.Code -eq 0 -and $r.Json.steps[1].cache -eq 'replayed') "unique: a saved recording must replay with the next value: $($r.Text)"
  $r = Call browser run $uq --no-session --strict-cache
  Require ($r.Code -eq 0 -and $r.Json.steps[1].cache -eq 'replayed') "unique: replay under --strict-cache in a fresh browser: $($r.Text)"
  Write-Host 'ok   browser cache: $unique:<name> is told to the agent, recorded as a slot (actions, anchors, never the value) and filled with the next run''s value on every replay'

  # End anchors inside a same-origin iframe: a button of the page changes the frame's status; the anchor says which frame it is in.
  $fr = Script 'frames' @(@{ open = 'pages/frame-anchors.html' }, @{ act = 'load the report'; cache = 'frame-load' },
    @{ expect = @{ text = @{ target = 'frame:#report >> role:status'; equals = 'Report ready' } } },
    @{ act = 'clear the report'; cache = 'frame-clear' }, @{ expect = @{ count = @{ target = 'frame:#report >> role:status'; is = '=0' } } })
  $r = Call browser run $fr
  Require ($r.Code -eq 3) "frame anchors: the run must stop at the first agent step: $($r.Text)"
  $d = Call browser do click 'role:button[name=Load report]'
  Require ($d.Code -eq 0 -and $d.Json.recorded.actions -eq 1) "frame anchors: browser do: $($d.Text)"
  $r = Call browser run $fr
  Require ($r.Code -eq 3 -and $r.Json.steps[2].cache -match '^saved ') "frame anchors: the first recording must replay and save, then stop at the second agent step: $($r.Text)"
  $frFile = ($r.Json.steps[2].cache -replace '^saved ', '')
  $d = Call browser do click 'role:button[name=Clear report]'
  $r = Call browser run $fr
  Require ($r.Code -eq 0 -and $r.Json.steps[4].cache -match '^saved ') "frame anchors: the second recording must replay and save: $($r.Text)"
  $frClear = ($r.Json.steps[4].cache -replace '^saved ', '')
  $a1 = (Get-Content -LiteralPath $frFile -Raw | ConvertFrom-Json).anchors
  Require ($a1.appeared | Where-Object { $_.role -eq 'status' -and ($_.name -eq 'Report ready' -or $_.text -eq 'Report ready') -and $_.frame -eq 'report' }) "frame anchors: 'Report ready' did not appear as an anchor in frame report: $($a1 | ConvertTo-Json -Depth 5)"
  Require ($a1.vanished | Where-Object { $_.role -eq 'status' -and ($_.name -eq 'Waiting' -or $_.text -eq 'Waiting') -and $_.frame -eq 'report' }) "frame anchors: 'Waiting' did not vanish as an anchor in frame report: $($a1 | ConvertTo-Json -Depth 5)"
  $a2 = (Get-Content -LiteralPath $frClear -Raw | ConvertFrom-Json).anchors
  Require ($a2.vanished | Where-Object { $_.role -eq 'status' -and $_.frame -eq 'report' }) "frame anchors: the cleared status did not vanish as an anchor in frame report: $($a2 | ConvertTo-Json -Depth 5)"
  $r = Call browser run $fr --no-session --strict-cache
  Require ($r.Code -eq 0) "frame anchors: both recordings must replay under --strict-cache: $($r.Text)"
  # A click that no longer changes the frame fails the step, naming the frame.
  $fn = Script 'frames-noop' @(@{ open = 'pages/frame-anchors.html' }, @{ raw = 'Runtime.evaluate'; params = @{ expression = "const b = document.getElementById('load'); b.replaceWith(b.cloneNode(true))" } },
    @{ act = 'load the report'; cache = 'frame-load' }, @{ expect = @{ text = 'Reports' } })
  $r = Call browser run $fn --no-session
  Require ($r.Code -eq 1 -and $r.Json.steps[2].error -match 'did not happen again' -and $r.Json.steps[2].error -match 'in frame report') "frame anchors: a replay that does not change the frame must fail naming it: $($r.Text)"
  Write-Host 'ok   browser cache: end anchors inside a same-origin iframe (appeared and vanished, with the frame named), replayed and failing when the frame does not change'

  # A target inside an iframe of another site (out of process): browser do records it with its frame path, the end anchors are read
  # in that frame, the replay finds it by its tiers inside the same frame (also --strict-cache in a fresh browser).
  $xopen = @{ open = "pages/xframe-host.html?src=http://localhost:$($port + 1)/pages/xframe.html" }
  $xs = Script 'xframe' @($xopen, @{ act = 'save the payment'; cache = 'xframe-save' }, @{ expect = @{ text = @{ target = 'frame:#pay >> role:status'; equals = 'saved 1' } } })
  $r = Call browser run $xs
  Require ($r.Code -eq 3) "xframe: the run must stop at the agent step: $($r.Text)"
  $d = Call browser do click 'frame:#pay >> role:button[name=Save]'
  Require ($d.Code -eq 0 -and $d.Json.recorded.actions -eq 1 -and $d.Json.recorded.target.frame -eq 'frame:#pay' -and $d.Json.recorded.target.testId -eq 'save') "xframe: browser do must record the target with its frame: $($d.Text)"
  $r = Call browser run $xs
  Require ($r.Code -eq 0 -and $r.Json.steps[2].cache -match '^saved ') "xframe: the recording must replay and save: $($r.Text)"
  $xj = Get-Content -LiteralPath ($r.Json.steps[2].cache -replace '^saved ', '') -Raw | ConvertFrom-Json
  Require ($xj.actions[0].target.frame -eq 'frame:#pay' -and ($xj.anchors.appeared | Where-Object { $_.role -eq 'status' -and ($_.name -eq 'saved 1' -or $_.text -eq 'saved 1') -and $_.frame -eq 'pay' })) "xframe: the recording lacks the frame path or the anchor inside the frame: $($xj | ConvertTo-Json -Depth 6)"
  $r = Call browser run $xs --no-session --strict-cache
  Require ($r.Code -eq 0 -and $r.Json.steps[1].cache -eq 'replayed') "xframe: the recording must replay under --strict-cache in a fresh browser: $($r.Text)"
  # The recorder snippet sees nothing inside the frame: it says so, and cache save keeps such a recording from ever replaying.
  $xb = Script 'xframe-b' @($xopen, @{ act = 'save the payment twice'; cache = 'xframe-twice' }, @{ expect = @{ text = @{ target = 'frame:#pay >> role:status'; equals = 'saved 2' } } })
  $r = Call browser run $xb
  Require ($r.Code -eq 3) "xframe snippet: the run must stop at the agent step: $($r.Text)"
  @{ expression = (Get-Content $snippetFile -Raw); returnByValue = $true } | ConvertTo-Json -Depth 4 | Set-Content $evalFile
  $r = Call browser raw Runtime.evaluate $evalFile
  Require ($r.Json.result.result.value -match 'oml recorder: on') "xframe snippet: the snippet did not start: $($r.Text)"
  @{ expression = 'window.__omlRecording.clear()'; returnByValue = $true } | ConvertTo-Json | Set-Content $evalFile
  $null = Call browser raw Runtime.evaluate $evalFile
  $null = Call browser do click 'frame:#pay >> role:button[name=Save]'
  @{ expression = 'JSON.stringify(window.__omlRecording.take())'; returnByValue = $true } | ConvertTo-Json | Set-Content $evalFile
  $taken = (Call browser raw Runtime.evaluate $evalFile).Json.result.result.value
  Require (($taken | ConvertFrom-Json).actions | Where-Object { $_.do -eq 'frame' -and $_.frame -eq '#pay' }) "xframe snippet: the recording does not say the keyboard went into frame #pay: $taken"
  $taken | Set-Content $recFile
  $r = Call browser cache save --script $xb --step 2 $recFile
  Require ($r.Code -eq 0 -and $r.Json.truncated -eq $true -and ($r.Json.notes -join ' ') -match 'inside the iframe #pay' -and ($r.Json.notes -join ' ') -match 'oml browser do') "xframe snippet: cache save must truncate the recording and say why: $($r.Text)"
  Write-Host 'ok   browser cache: a target inside an iframe of another site is recorded with its frame path, its anchors read there, replayed (also --strict-cache); the snippet says it saw nothing inside the frame'

  # Truncation: a typed text over 4096 characters, and over 50 actions, never replay.
  $tl = Script 'long' @($open, @{ act = 'type a very long todo'; cache = 'long' }, @{ expect = @{ text = '1 item' } })
  $r = Call browser run $tl
  Require ($r.Code -eq 3) "truncation: the run must stop at the agent step: $($r.Text)"
  $d = Call browser do fill 'label:New todo' ('x' * 5000)
  Require ($d.Json.recorded.truncated -eq $true) "a typed text over 4096 characters must truncate the recording: $($d.Text)"
  $r = Call browser run $tl
  Require ($r.Code -eq 3 -and $r.Json.agent.reason -match 'truncated') "a truncated recording must not replay: $($r.Text)"
  Require ((Get-Content -Raw (Join-Path $cacheDir 'pending/*.json' | Resolve-Path | Select-Object -First 1)) -notmatch 'xxxxxxxxxx') 'the long text was stored'
  $many = @{ start = "${base}pages/todo.html"; actions = @(1..51 | ForEach-Object { @{ do = 'click'; target = @{ role = 'button'; name = 'Add'; testId = 'add-todo' } } }) }
  $manyFile = Join-Path $Tmp 'many.json'
  $many | ConvertTo-Json -Depth 6 | Set-Content $manyFile
  $r = Call browser cache save --script $tl --step 2 $manyFile
  Require ($r.Code -eq 0 -and $r.Json.truncated -eq $true) "over 50 actions must be truncated: $($r.Text)"
  $r = Call browser run $tl --no-session --strict-cache
  Require ($r.Code -eq 5) "a strict run with only a truncated pending recording must exit 5: $($r.Text)"
  Write-Host 'ok   browser cache: a typed text over 4096 characters and over 50 actions truncate a recording, which never replays'

  # list, show, clear (only inside the cache folder; clear with nothing named is refused).
  $r = Call browser cache list --dir $Tmp
  Require ($r.Code -eq 0 -and $r.Json.count -ge 3 -and ($r.Json.recordings | Where-Object state -eq 'stale') -and ($r.Json.recordings | Where-Object state -eq 'truncated')) "cache list: $($r.Text)"
  $id = ($r.Json.recordings | Where-Object { $_.state -eq 'saved' } | Select-Object -First 1).id
  $r = Call browser cache show $id --dir $Tmp
  Require ($r.Code -eq 0 -and $r.Json.key) "cache show: $($r.Text)"
  $r = Call browser cache clear --dir $Tmp
  Require ($r.Code -eq 2) 'cache clear with nothing named must be refused'
  $r = Call browser cache clear --script $tl
  Require ($r.Code -eq 0 -and $r.Json.cleared -ge 1) "cache clear --script: $($r.Text)"
  $r = Call browser cache clear --all --dir $Tmp
  Require ($r.Code -eq 0 -and @(Get-ChildItem $cacheDir -Recurse -File).Count -eq 0) "cache clear --all: $($r.Text)"
  Write-Host 'ok   browser cache: list, show and clear'

  # Route (c): attach. A headless browser of the test's own, started with a DevTools port on 127.0.0.1 and a profile folder of its own (this
  # test kills only that process tree); oml browser start --attach <port>, an agent step recorded with browser do, replayed. The browser runs
  # at a device scale factor of 2: a screenshot is still one pixel per CSS pixel.
  $null = Call browser stop
  $sessionStarted = $false
  # The browser oml itself would start: OML_BROWSER, else the first Edge or Chrome whose policy does not turn DevTools off (RemoteDebuggingAllowed = 0).
  $blocked = { param($p) $key = if ($p -match 'Edge') { 'SOFTWARE\Policies\Microsoft\Edge' } else { 'SOFTWARE\Policies\Google\Chrome' }; foreach ($hive in 'HKLM', 'HKCU') { if ((Get-ItemProperty "${hive}:\$key" -ErrorAction SilentlyContinue).RemoteDebuggingAllowed -eq 0) { return $true } }; $false }
  $exe = if ($env:OML_BROWSER) { $env:OML_BROWSER } else {
    $roots = @(${env:ProgramFiles(x86)}, $env:ProgramFiles, $env:LocalAppData) | Where-Object { $_ }
    $found = foreach ($tail in 'Microsoft\Edge\Application\msedge.exe', 'Google\Chrome\Application\chrome.exe') { foreach ($root in $roots) { $f = Join-Path $root $tail; if (Test-Path -LiteralPath $f) { $f } } }
    $found | Where-Object { -not (& $blocked $_) } | Select-Object -First 1
  }
  if (-not $exe) { Write-Host 'skip browser cache attach: no Edge or Chrome that allows DevTools here' }
  else {
    $l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $l.Start(); $dport = $l.LocalEndpoint.Port; $l.Stop()
    $attachProfile = Join-Path $Tmp 'attach-profile'
    $attachArgs = @('--headless=new', "--remote-debugging-port=$dport", '--remote-debugging-address=127.0.0.1', "--user-data-dir=$attachProfile", '--no-first-run', '--no-default-browser-check', '--force-device-scale-factor=2', '--window-size=900,700', 'about:blank')
    $own = Start-Process -FilePath $exe -ArgumentList $attachArgs -PassThru -WindowStyle Hidden
    try {
      $up = $false
      for ($i = 0; $i -lt 100 -and -not $up; $i++) {
        try { $null = Invoke-RestMethod "http://127.0.0.1:$dport/json/version" -TimeoutSec 2; $up = $true } catch { Start-Sleep -Milliseconds 200 }
      }
      Require $up "attach: the test's own browser did not open its DevTools port $dport"
      $r = Call browser start --attach $dport
      Require ($r.Code -eq 0) "attach: browser start --attach $dport failed: $($r.Text)"
      $sessionStarted = $true
      $att = Script 'attached' @($open, @{ act = 'add a todo called tea'; cache = 'add-tea' }, @{ expect = @{ text = '1 item' } })
      $r = Call browser run $att
      Require ($r.Code -eq 3 -and $r.Json.agent.routes.session -match 'oml browser do') "attach: the run must stop at the agent step (exit 3): $($r.Text)"
      $null = Call browser do fill 'label:New todo' 'tea'
      $d = Call browser do click 'testid:add-todo'
      Require ($d.Code -eq 0 -and $d.Json.recorded.actions -eq 2) "attach: browser do did not record 2 actions in the attached browser: $($d.Text)"
      $r = Call browser run $att
      Require ($r.Code -eq 0 -and $r.Json.steps[2].cache -match '^saved ') "attach: the recording must replay in the attached browser and save: $($r.Text)"
      $r = Call browser run $att
      Require ($r.Code -eq 0 -and $r.Json.steps[1].cache -eq 'replayed') "attach: a saved recording must replay in the attached browser: $($r.Text)"
      $tabs = Invoke-RestMethod "http://127.0.0.1:$dport/json/list"
      Require (@($tabs | Where-Object { $_.type -eq 'page' -and $_.url -match '/pages/todo\.html' }).Count -ge 1) "attach: the todo page is not open in the browser the test started (oml did not use it): $($tabs | ConvertTo-Json -Depth 3 -Compress)"
      $shot = Script 'attached-shot' @($open, @{ expect = @{ screenshot = @{ name = 'dpr' } } })
      $r = Call browser run $shot
      Require ($r.Code -eq 0) "attach: the screenshot step failed: $($r.Text)"
      $png = [IO.File]::ReadAllBytes((Get-ChildItem (Join-Path $Tmp 'attached-shot-snapshots') -Filter 'dpr-*.png' | Select-Object -First 1).FullName)
      $pw = ([int]$png[16] -shl 24) + ([int]$png[17] -shl 16) + ([int]$png[18] -shl 8) + [int]$png[19]
      $ph = ([int]$png[20] -shl 24) + ([int]$png[21] -shl 16) + ([int]$png[22] -shl 8) + [int]$png[23]
      Require ($pw -eq 1366 -and $ph -eq 900) "attach: a browser at device scale factor 2 gave a ${pw}x${ph} screenshot, not one pixel per CSS pixel (1366x900)"
      $r = Call browser stop
      $sessionStarted = $false
      Require ((Invoke-RestMethod "http://127.0.0.1:$dport/json/version").Browser) 'attach: stopping the session closed the user''s browser'
      Write-Host 'ok   browser cache: route (c) attach: a browser with a DevTools port records an agent step through browser do and replays it; oml leaves the browser running; a scale-factor-2 browser still gives 1 pixel per CSS pixel'
    } finally {
      if ($sessionStarted) { $null = & $Oml browser stop 2>$null; $sessionStarted = $false }
      if ($own -and -not $own.HasExited) { & taskkill /PID $own.Id /T /F 2>&1 | Out-Null }
    }
  }
} finally {
  if ($sessionStarted) { $null = & $Oml browser stop 2>$null }
  if ($server -is [Management.Automation.Job]) { Stop-Job $server -ErrorAction SilentlyContinue; Remove-Job $server -Force -ErrorAction SilentlyContinue }
  foreach ($k in $saved.Keys) { Set-Item "env:$k" -Value $saved[$k] -ErrorAction SilentlyContinue; if ($null -eq $saved[$k]) { Remove-Item "env:$k" -ErrorAction SilentlyContinue } }
  Remove-TestWorkFolder $Tmp
}
