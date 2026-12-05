# oml browser's agent steps ({"act": ...}) and their recording cache, on tests/fixtures/e2e/pages/todo.html served from 127.0.0.1,
# in a headless browser session of the test's own (OML_BROWSER_SESSION in the test folder):
#   route (a): a run stops at the agent step (exit 3), oml browser do records each action, the next run replays and saves it
#   route (b): the recorder snippet runs in the session's page through browser raw (as an agent's own JavaScript tool would),
#              its recording goes in with oml browser cache save, the next run replays and saves it
#   replay with no agent, also under --strict-cache; secrets never in a cache file; anchors that do not happen fail the step;
#   a renamed target is stale (exit 5 under --strict-cache, nothing written; otherwise the agent is asked and the file set aside);
#   truncation (a typed text over 4096 characters, over 50 actions); cache list, show and clear.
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

  $started = Start-OnFreePorts 'browser-cache page server' -Start { param($port) Start-Job -ArgumentList $port, $root -ScriptBlock {
    param($port, $root)
    $l = [Net.HttpListener]::new(); $l.Prefixes.Add("http://127.0.0.1:$port/"); $l.Start()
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
} finally {
  if ($sessionStarted) { $null = & $Oml browser stop 2>$null }
  if ($server -is [Management.Automation.Job]) { Stop-Job $server -ErrorAction SilentlyContinue; Remove-Job $server -Force -ErrorAction SilentlyContinue }
  foreach ($k in $saved.Keys) { Set-Item "env:$k" -Value $saved[$k] -ErrorAction SilentlyContinue; if ($null -eq $saved[$k]) { Remove-Item "env:$k" -ErrorAction SilentlyContinue } }
  Remove-TestWorkFolder $Tmp
}
