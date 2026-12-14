# oml browser's locators (role, label, placeholder, testid, shown text, xpath, css, frame, shadow roots, filters, nth), run in
# headless Edge or Chrome against pages served from tests/fixtures/e2e on 127.0.0.1. The cases are in tests/fixtures/e2e/cases/*.json:
# each file names one page and lists cases (steps, and, for a case that must fail, the text its error must have), ported from
# Playwright's and e2e's locator tests (the "from" of each case says which). One browser run per file, with --continue, then
# every case is judged from the report of its own steps. Needs a DevTools browser; the check skips on a machine without one.
# Also checks that the generated reader is current when Node is installed. (The UI Automation refusal of these forms needs a
# real window, so it is not run here.)
param([string]$Oml, [string]$Tmp, [ValidateSet('all', 'functional', 'timing')][string]$Parts = 'all',   # functional: no timing assertion; timing: they are enforced, on the case files that have one
  [string]$Cases = '', [switch]$Features)   # -Cases <wildcard on the file name without .json> runs only those files; -Features runs the features part also when -Cases narrows them
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'browser-e2e'
$server = $null
$never = $null
try {
  function Require($condition, $message) { if (-not $condition) { throw "browser-e2e: $message" } }
  $root = Join-Path $PSScriptRoot 'fixtures/e2e'
  # -Cases <wildcard on the file name without .json> runs only those files (while writing cases).
  # A file named *-pending.json holds cases oml does not pass yet (a known difference from e2e); it is not run.
  $caseFiles = @(Get-ChildItem (Join-Path $root 'cases') -Filter *.json | Where-Object { $_.BaseName -notlike '*-pending' -and (-not $Cases -or $_.BaseName -like $Cases) } | Sort-Object Name)
  Require ($caseFiles.Count -ge 1) 'no case files in tests/fixtures/e2e/cases'

  # 0. The committed reader is what the vendored .ts gives (only where Node is installed; oml's build never needs it).
  $node = Get-Command node -ErrorAction SilentlyContinue
  if ($node) {
    $repo = Split-Path $PSScriptRoot -Parent
    $out = & node --no-warnings (Join-Path $repo 'tools/e2e-reader.mjs') --check 2>&1
    Require ($LASTEXITCODE -eq 0) "the generated reader is out of date: $out"
    Write-Host 'ok   browser e2e: src/Qa/E2e/read-semantics.js is what read-semantics.ts gives'
  }

  # A static server for the fixtures: files under tests/fixtures/e2e, /favicon.ico empty. It answers on two ports, each as 127.0.0.1 and
  # as localhost, so a page has iframes of another origin of the same site (127.0.0.1:<port+1> in 127.0.0.1:<port>, in the page's
  # process) and of another site (localhost:<port+1>, a process of its own). The third port accepts connections and never answers
  # (a frame that never loads). In a case, {origin1} {site1} {origin2} {site2} {never} are those addresses.
  $started = Start-OnFreePorts 'browser-e2e page server' -Count 3 -Start { param($port) Start-Job -ArgumentList $port, $root -ScriptBlock {
    param($port, $root)
    $types = @{ '.html' = 'text/html; charset=utf-8'; '.js' = 'text/javascript; charset=utf-8'; '.css' = 'text/css; charset=utf-8'; '.json' = 'application/json'; '.txt' = 'text/plain; charset=utf-8' }
    $l = [Net.HttpListener]::new()
    foreach ($p in $port, ($port + 1)) { $l.Prefixes.Add("http://127.0.0.1:$p/"); $l.Prefixes.Add("http://localhost:$p/") }
    $l.Start()
    $hits = @{}
    while ($l.IsListening) {
      $c = $l.GetContext()
      try {
        $rel = [Uri]::UnescapeDataString($c.Request.Url.AbsolutePath).TrimStart('/')
        $file = [IO.Path]::GetFullPath((Join-Path $root $rel))
        if ($rel -eq 'favicon.ico') { $c.Response.StatusCode = 204 }
        elseif ($rel -like 'flaky/*') {
          # A page that is wrong the first time it is asked for and right after (a test that needs a retry to pass).
          $hits[$rel] = 1 + [int]$hits[$rel]
          $bytes = [Text.Encoding]::UTF8.GetBytes($(if ($hits[$rel] -eq 1) { '<!doctype html><title>t</title><h1>Loading</h1>' } else { '<!doctype html><title>t</title><h1>Ready</h1>' }))
          $c.Response.ContentType = 'text/html; charset=utf-8'
          $c.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        }
        elseif ($rel -eq 'content') {
          # Playwright's page.setContent: /content?html=<base64url of the body's HTML>
          $b64 = ($c.Request.QueryString['html'] -replace '-', '+' -replace '_', '/'); $b64 += '=' * ((4 - $b64.Length % 4) % 4)
          $html = '<!doctype html><html><head><meta charset="utf-8"></head><body>' + [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64)) + '</body></html>'
          $bytes = [Text.Encoding]::UTF8.GetBytes($html)
          $c.Response.ContentType = 'text/html; charset=utf-8'
          $c.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        }
        elseif ($file.StartsWith($root) -and (Test-Path -LiteralPath $file -PathType Leaf)) {
          $bytes = [IO.File]::ReadAllBytes($file)
          $type = $types[[IO.Path]::GetExtension($file).ToLowerInvariant()]
          $c.Response.ContentType = if ($type) { $type } else { 'application/octet-stream' }
          $c.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        } else { $c.Response.StatusCode = 404 }
      } catch { $c.Response.StatusCode = 500 }
      $c.Response.Close()
    }
  } }
  $port = $started.Port; $server = $started.Handle
  $base = "http://127.0.0.1:$port/"
  $never = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port + 2); $never.Start()
  $addresses = [ordered]@{ '{origin1}' = $base; '{site1}' = "http://localhost:$port/"; '{origin2}' = "http://127.0.0.1:$($port + 1)/"; '{site2}' = "http://localhost:$($port + 1)/"; '{never}' = "http://127.0.0.1:$($port + 2)/" }
  $fill = { param([string]$text) foreach ($k in $addresses.Keys) { $text = $text.Replace($k, $addresses[$k]) }; $text }

  $probe = Join-Path $Tmp 'probe.json'
  ('{ "baseUrl": "' + $base + '", "steps": [ { "open": "pages/probe.html" } ] }') | Set-Content $probe
  $r = (& $Oml browser run $probe --no-session --out (Join-Path $Tmp 'probe') 2>&1) -join "`n" | ConvertFrom-Json
  if ($r.engine -ne 'cdp') { Write-Host "skip browser e2e: no DevTools browser here (engine: $($r.engine))"; return }

  $total = 0; $failures = [System.Collections.Generic.List[string]]::new()
  foreach ($file in $caseFiles) {
    $def = & $fill (Get-Content -LiteralPath $file.FullName -Raw) | ConvertFrom-Json
    if ($Parts -eq 'timing' -and -not @($def.cases | Where-Object { $_.maxMs }).Count) { continue }   # only the files with a maxMs case are timing parts
    $steps =[System.Collections.Generic.List[object]]::new(); $spans = @()
    foreach ($case in $def.cases) {
      $first = $steps.Count + 1
      # The page of a case: its own "html" (served as Playwright's setContent), its own "page", or the file's "page".
      $target = if ($case.html) { 'content?html=' + ([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$case.html)).TrimEnd('=').Replace('+', '-').Replace('/', '_')) } elseif ($case.page) { $case.page } else { $def.page }
      if ($case.reopen -ne $false -or $steps.Count -eq 0) { $steps.Add([ordered]@{ open = $target; allowErrors = $true }) }
      foreach ($s in $case.steps) { $steps.Add($s) }
      $spans += , @($first, $steps.Count, $case)
    }
    $script = Join-Path $Tmp ($file.BaseName + '.run.json')
    # {fixtures} in a step is the folder tests/fixtures/e2e (files to upload are there), in forward slashes.
    (@{ baseUrl = $base; timeout = 1500; steps = $steps } | ConvertTo-Json -Depth 30).Replace('{fixtures}', ($root -replace '\\', '/')) | Set-Content $script
    $text = (& $Oml browser run $script --continue --no-session --out (Join-Path $Tmp $file.BaseName) 2>&1) -join "`n"
    $report = try { $text | ConvertFrom-Json } catch { $null }
    Require ($report -and $report.steps) "$($file.Name): oml browser run gave no report: $text"
    Require ($report.steps.Count -eq $steps.Count) "$($file.Name): $($report.steps.Count) steps reported for $($steps.Count)"
    foreach ($span in $spans) {
      $first, $last, $case = $span
      $got = @($report.steps[($first - 1)..($last - 1)])
      $opens = if ($case.reopen -ne $false -or $first -eq 1) { 1 } else { 0 }
      $mine = @($got | Select-Object -Skip $opens)
      $total++
      $name = "$($file.BaseName): $($case.name)"
      if ($case.fail) {
        # "failAt": the 1-based step of the case that must fail (default: the last); "maxMs": how long that step may take.
        $bad = @($mine | Where-Object { -not $_.ok })
        $at = if ($case.failAt) { [int]$case.failAt - 1 } else { $mine.Count - 1 }
        if ($mine.Count -eq 0 -or $mine[$at].ok -or $bad.Count -ne 1) { $failures.Add("$name did not fail at step $($at + 1) alone (it must): $(($mine | ConvertTo-Json -Depth 6 -Compress))"); continue }
        if ($mine[$at].error -notmatch $case.fail) { $failures.Add("$name failed with another message than /$($case.fail)/: $($mine[$at].error)") }
        elseif ($Parts -ne 'functional' -and $case.maxMs -and $mine[$at].ms -gt [int]$case.maxMs) { $failures.Add("$name took $($mine[$at].ms) ms to fail, more than $($case.maxMs)") }
      } else {
        $bad = @($mine | Where-Object { -not $_.ok })
        if ($bad.Count) { $failures.Add("$name failed: $($bad[0].do): $($bad[0].error)") }
      }
    }
    Write-Host ("ok   browser e2e {0}: {1} cases run" -f $file.BaseName, $def.cases.Count)
  }
  Require ($failures.Count -eq 0) ("$($failures.Count) of $total cases failed:`n  " + ($failures -join "`n  "))

  # The run features: soft checks, trace.md, --retries, --junit. Each runs a small script against this server's pages.
  # (-Features runs this part also when -Cases narrows the case files.)
  if ($Parts -ne 'timing' -and (-not $Cases -or $Features)) {
    $page = { param($html) 'content?html=' + ([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$html)).TrimEnd('=').Replace('+', '-').Replace('/', '_')) }
    $run = {
      param($name, $steps, [string[]]$more = @(), [int]$timeout = 1000)
      $file = Join-Path $Tmp "$name.run.json"
      (@{ baseUrl = $base; timeout = $timeout; steps = $steps } | ConvertTo-Json -Depth 30) | Set-Content $file
      $text = (& $Oml browser run $file --no-session @more 2>&1) -join "`n"
      $code = $LASTEXITCODE
      $json = try { $text | ConvertFrom-Json } catch { $null }
      [pscustomobject]@{ Code = $code; Text = $text; Json = $json; File = $file }
    }

    # Soft checks: failures are collected, the steps after them run, and the list ends with one failure that names them all.
    $soft = & $run 'soft' @(
      @{ open = (& $page '<button disabled>Off</button><h1>Title</h1>') },
      @{ expect = @{ enabled = 'role:button[name=Off]' }; soft = $true },
      @{ expect = @{ text = 'Title'; soft = @{ role = @{ target = 'role:heading'; is = 'link' } } } },
      @{ expect = @{ text = 'Title' } },
      @{ expect = @{ not = @{ disabled = 'role:button[name=Off]' } }; soft = $true }
    ) @('--out', (Join-Path $Tmp 'soft'), '--timeout', '300')
    Require ($soft.Code -eq 1) "soft: exit code $($soft.Code), expected 1: $($soft.Text)"
    $s = $soft.Json.steps
    Require ($s.Count -eq 6) "soft: $($s.Count) steps reported, expected the 5 steps and the one soft failure"
    Require (@($s[1..4] | Where-Object { -not $_.ok }).Count -eq 0) 'soft: a step with only soft failures failed itself'
    Require ($s[1].soft.Count -eq 1 -and $s[2].soft.Count -eq 1 -and -not $s[3].soft -and $s[4].soft.Count -eq 1) "soft: wrong steps carry soft failures: $($soft.Text)"
    Require ((-not $s[5].ok) -and $s[5].error -match '^3 soft checks failed:' -and $s[5].error -match '1\. step 2 ' -and $s[5].error -match '2\. step 3 ' -and $s[5].error -match '3\. step 5 ' -and $s[5].error -match 'expected not disabled') "soft: the last step does not list the soft failures: $($s[5].error)"
    Require ($soft.Json.failed -eq 1 -and $soft.Json.passed -eq 5) "soft: counts $($soft.Json.passed) passed, $($soft.Json.failed) failed"
    Write-Host 'ok   browser e2e: soft checks are collected (step flag, nested, per key), the run goes on, one failure lists them all, exit 1'

    # trace.md: the failing step with the node it landed on, what changed on the screen, the app log, a screenshot and the screen as a tree.
    $secret = 'pw-' + [guid]::NewGuid().ToString('N')
    $env:E2E_TRACE_SECRET = $secret
    $form = '<h1>Form</h1><label>Password <input type=password id=p></label><button id=save>Save</button><div id=out></div>' +
      '<script>console.warn("careful now"); console.log("page ready");' +
      'save.onclick = () => { console.log("typed " + p.value); console.error("save failed hard"); fetch("/missing-api").then(() => {}); out.innerHTML = "<p role=alert>Saved?</p>"; };</script>'
    $traced = & $run 'trace' @(
      @{ open = (& $page $form) },
      @{ fill = @{ 'label:Password' = '$env:E2E_TRACE_SECRET' } },
      @{ click = 'role:button[name=Save]' }
    ) @('--out', (Join-Path $Tmp 'trace'), '--timeout', '1500')
    Require ($traced.Code -eq 1 -and $traced.Json.trace) "trace: exit $($traced.Code), no trace in the report: $($traced.Text)"
    Require ($traced.Json.trace -eq (Join-Path (Join-Path $Tmp 'trace') 'trace.md')) "trace: trace.md is not next to --out: $($traced.Json.trace)"
    $md = Get-Content -LiteralPath $traced.Json.trace -Raw
    foreach ($want in @('# Browser trace: trace.run.json', '- result: failed', '3. click role:button[name=Save] - FAILED', 'landed on: button "Save"', 'landed on: textbox "Password"',
        'appeared: alert "Saved?"', '[error] save failed hard', '[warning] careful now', '[log] page ready', '[request] GET', '/missing-api HTTP 404', '## The failure, at step 3',
        '- button "Save"', '- alert "Saved?"', '(secret field)', 'request failed')) {
      Require ($md.Contains($want)) "trace: trace.md has no '$want':`n$md"
    }
    Require (-not $md.Contains($secret)) 'trace: the typed secret is in trace.md'
    Require ($md.Contains('typed ***')) 'trace: the secret in an app log line was not replaced'
    $shot = Get-ChildItem (Join-Path $Tmp 'trace') -Filter 'step-3-failed.png' -ErrorAction SilentlyContinue
    Require ($shot -and $md.Contains('step-3-failed.png')) 'trace: the failing step has no screenshot next to trace.md'
    Require (-not $traced.Text.Contains($secret)) 'trace: the secret is in the report'
    $env:E2E_TRACE_SECRET = $null
    Write-Host 'ok   browser e2e: trace.md has the steps, the node each landed on, what appeared, the app log, a screenshot and the tree, and never the typed secret'

    # --trace: retain-on-failure (the default) writes nothing for a run that passed, `on` writes one, `off` writes none even on failure;
    # with no --out the trace goes to <project>/.oml/browser-runs/<time>.
    $okSteps = @(@{ open = (& $page '<h1>Fine</h1>') }, @{ expect = @{ text = 'Fine' } })
    $quiet = & $run 'quiet' $okSteps @('--out', (Join-Path $Tmp 'quiet'))
    Require ($quiet.Code -eq 0 -and -not $quiet.Json.trace -and -not (Test-Path (Join-Path $Tmp 'quiet/trace.md'))) 'trace: a passing run wrote a trace by default'
    $on = & $run 'ton' $okSteps @('--out', (Join-Path $Tmp 'ton'), '--trace', 'on')
    Require ($on.Code -eq 0 -and $on.Json.trace -and (Get-Content $on.Json.trace -Raw).Contains('- result: passed')) 'trace: --trace on did not write a trace of a passing run'
    $off = & $run 'toff' @(@{ open = (& $page '<h1>x</h1>') }, @{ expect = @{ text = 'nope' } }) @('--out', (Join-Path $Tmp 'toff'), '--trace', 'off')
    Require ($off.Code -eq 1 -and -not $off.Json.trace -and -not (Test-Path (Join-Path $Tmp 'toff/trace.md'))) 'trace: --trace off wrote a trace'
    Set-TestConfig $Tmp   # the unit's folder is the project (the run's own config sits above tmp)
    $inProject = & $run 'tproject' @(@{ open = (& $page '<h1>x</h1>') }, @{ expect = @{ text = 'nope' } }) @('--timeout', '300')
    Require ($inProject.Code -eq 1 -and $inProject.Json.trace -and $inProject.Json.trace.StartsWith((Join-Path $Tmp '.oml/browser-runs').Replace('/', '\'), 'OrdinalIgnoreCase') -and (Test-Path $inProject.Json.trace)) "trace: the default place is not <project>/.oml/browser-runs/<time>: $($inProject.Json.trace)"
    $folder = Split-Path $inProject.Json.trace -Parent
    Require ((Test-Path (Join-Path $folder 'step-2-failed.png')) -and (Get-Content -LiteralPath $inProject.Json.trace -Raw).Contains('step-2-failed.png')) "trace: the failing step's screenshot is not next to trace.md in the default folder ($folder)"
    $bad = & $run 'tbad' $okSteps @('--trace', 'sometimes')
    Require ($bad.Code -eq 2 -and $bad.Text -match '--trace takes on, off or retain-on-failure') "trace: a bad --trace value gave: $($bad.Text)"
    Write-Host 'ok   browser e2e: --trace on | off | retain-on-failure, and the default folder'

    # --retries: a failed script runs again from the start in a fresh page; a pass after a failure is "flaky". Usage errors and a strict-cache miss are not retried.
    $flakySteps = { param($n) @(@{ open = "flaky/$n" }, @{ expect = @{ text = 'Ready' } }) }
    $none = & $run 'noretry' (& $flakySteps 'none') @('--timeout', '400')
    Require ($none.Code -eq 1 -and -not $none.Json.attempts) "retries: without --retries the first failure is final (exit $($none.Code))"
    $flaky = & $run 'flaky' (& $flakySteps 'a') @('--retries', '2', '--timeout', '400', '--out', (Join-Path $Tmp 'flaky'), '--junit', (Join-Path $Tmp 'flaky.xml'))
    Require ($flaky.Code -eq 0 -and $flaky.Json.flaky -eq $true -and $flaky.Json.attempts -eq 2 -and $flaky.Json.earlierAttempts[0].failed -match 'step 2') "retries: a pass on the second attempt is not reported flaky: exit $($flaky.Code) $($flaky.Text)"
    Require ($flaky.Json.trace -and (Get-Content $flaky.Json.trace -Raw) -match 'result: flaky' -and (Get-Content $flaky.Json.trace -Raw) -match 'earlier attempt: attempt 1 failed') 'retries: a flaky run keeps a trace that says so'
    $stays = & $run 'stays' @(@{ open = (& $page '<h1>x</h1>') }, @{ expect = @{ text = 'nope' } }) @('--retries', '2', '--timeout', '300')
    Require ($stays.Code -eq 1 -and $stays.Json.attempts -eq 3 -and -not $stays.Json.flaky -and $stays.Json.earlierAttempts.Count -eq 2) "retries: a failure that stays is retried twice and fails: $($stays.Text)"
    $usage = & $run 'usage' @(@{ open = (& $page '<h1>x</h1>') }, @{ bogus = 1 }) @('--retries', '3')
    Require ($usage.Code -eq 2 -and $usage.Text -match 'no action') "retries: a usage error is not retried: $($usage.Text)"
    $tooMany = & $run 'toomany' $okSteps @('--retries', '11')
    Require ($tooMany.Code -eq 2 -and $tooMany.Text -match '--retries takes a number from 0 to 10') "retries: 11 retries are refused: $($tooMany.Text)"
    $strict = & $run 'strict' @(@{ open = (& $page '<h1>x</h1>') }, @{ act = 'do something nobody recorded' }) @('--retries', '2', '--strict-cache')
    Require ($strict.Code -eq 5 -and $strict.Json.attempts -eq 1) "retries: a strict-cache miss was retried or had another exit code: exit $($strict.Code) $($strict.Text)"
    Write-Host 'ok   browser e2e: --retries reruns from the start, reports flaky, and never retries a usage error or a strict-cache miss'

    # --junit: a testsuite with one testcase per step, failures, skipped steps, and a flaky mark.
    $junitFile = Join-Path $Tmp 'run.xml'
    $j = & $run 'junit' @(@{ open = (& $page '<h1>Title</h1><p>a &amp; b</p>') }, @{ expect = @{ text = 'Title' } }, @{ expect = @{ text = 'missing <thing>' } }, @{ click = 'nowhere' }) @('--junit', $junitFile, '--timeout', '300')
    Require ($j.Code -eq 1 -and $j.Json.junit -eq $junitFile -and (Test-Path $junitFile)) "junit: no file: $($j.Text)"
    $xml = [xml](Get-Content -LiteralPath $junitFile -Raw)
    $suite = $xml.testsuites.testsuite
    Require ($suite.tests -eq '4' -and $suite.failures -eq '1' -and $suite.skipped -eq '1') "junit: counts $($suite.tests)/$($suite.failures)/$($suite.skipped) are not 4/1/1"
    $testcases = @($suite.testcase)   # not $cases: that is the -Cases parameter (PowerShell names ignore case)
    Require ($testcases[0].classname -eq 'junit.run' -and $testcases[0].name -like '1. open *' -and -not $testcases[0].failure) 'junit: first testcase'
    Require ($testcases[2].failure.message -match 'not on the screen: "missing' -and $testcases[2].failure.'#text' -match 'after 300 ms' -and $testcases[2].failure.type -eq 'step') "junit: the failed step has no failure with its message: $($testcases[2].failure.message)"
    Require ($testcases[3].skipped) 'junit: the step after the failure is not skipped'
    $fx = [xml](Get-Content -LiteralPath (Join-Path $Tmp 'flaky.xml') -Raw)
    Require (($fx.testsuites.testsuite.properties.property | Where-Object name -eq 'flaky').value -eq 'true' -and @($fx.testsuites.testsuite.testcase)[1].flakyFailure) 'junit: a flaky run has no flaky property or flakyFailure'
    Write-Host 'ok   browser e2e: --junit writes one testcase per step with failures, skips and the flaky mark'

    # The new checks refuse what they do not know: an unknown option, and "not" on a check that has no inverse.
    $u1 = & $run 'u1' @(@{ open = (& $page '<button>x</button>') }, @{ expect = @{ enabled = @{ target = 'role:button'; bogus = 1 } } })
    Require ($u1.Code -eq 2 -and $u1.Text -match 'unknown option bogus') "expect: an unknown option gave: $($u1.Text)"
    $u2 = & $run 'u2' @(@{ open = (& $page '<button>x</button>') }, @{ expect = @{ not = @{ visible = 'role:button' } } })
    Require ($u2.Code -eq 2 -and $u2.Json.error -match '"not" takes') "expect: not on visible gave: $($u2.Text)"
    Write-Host 'ok   browser e2e: unknown options and a "not" with no inverse are usage errors'

    # The grammar of has:(...), has-not:(...), and:(...) and or:(...) is strict: a locator in parentheses, no frame inside, a closed parenthesis.
    foreach ($case in @(
        @{ t = 'css:li >> has:role:button'; m = 'takes a locator in parentheses' },
        @{ t = 'css:li >> has:(role:button'; m = 'a \( is not closed' },
        @{ t = 'css:li >> has:()'; m = 'the parentheses are empty' },
        @{ t = 'css:li >> or:(frame:#f >> role:button)'; m = 'a frame step cannot be inside the parentheses' },
        @{ t = 'css:li >> and:(nonsense:x)'; m = 'unknown step' })) {
      $g = & $run 'grammar' @(@{ open = (& $page '<ul><li>x</li></ul>') }, @{ expect = @{ count = @{ target = $case.t; is = '=1' } } })
      Require ($g.Code -eq 2 -and $g.Text -match $case.m) "grammar: $($case.t) gave exit $($g.Code): $($g.Text)"
    }
    Write-Host 'ok   browser e2e: has, has-not, and and or are strict (parentheses, no frame, no empty locator) and name the problem'

    # Nothing is sent after a step's deadline: every mouse move keeps this page busy for 200 ms, so each input of a drag answers in time but
    # the step's 500 ms run out between inputs. The moves after that are not sent (a full drag is 4 moves); the button is still released.
    $slow = & $run 'slow' @(@{ open = 'pages/slow-input.html' }, @{ drag = @{ from = 'css:#src'; to = 'css:#dst' } }, @{ expect = @{ text = @{ target = 'css:#log'; matches = '^moves=[123] up$' } } }) @('--continue', '--timeout', '500')
    Require ($slow.Json.steps[1].ok -eq $false -and $slow.Json.steps[1].error -match 'Nothing (more )?was sent to the page') "deadline: the drag must stop sending input and fail saying so: $($slow.Text)"
    Require ($slow.Json.steps[2].ok -eq $true) "deadline: the page got every move of the drag, or no release: $($slow.Json.steps[2].error)"
    Write-Host 'ok   browser e2e: a deadline that passes between a step''s inputs stops the rest of them (fewer moves reach the page), and the button is still released'

    # oml browser page reads each iframe (another origin of the site, another site with a frame of the page's origin in it, an inline
    # one), each with the frame locator that reaches it; look refuses an element inside an iframe of another origin, saying why.
    $hostPage = $base + (& $page ("<h1>Host</h1><iframe id=a src='" + $addresses['{origin2}'] + "pages/xframe.html'></iframe><iframe name=b src='" + $addresses['{site2}'] + "pages/xframe.html?inner=" + $base + "'></iframe><iframe id=c srcdoc='<h2>Inline</h2><button>Go</button>'></iframe>"))
    $pgText = (& $Oml browser page $hostPage --no-session 2>&1) -join "`n"
    $pg = try { $pgText | ConvertFrom-Json } catch { $null }
    $fa = @($pg.frames | Where-Object frame -eq 'frame:#a'); $fb = @($pg.frames | Where-Object frame -eq 'frame:iframe[name="b"]')
    $fi = @($pg.frames | Where-Object frame -eq 'frame:iframe[name="b"] >> frame:#inner'); $fcc = @($pg.frames | Where-Object frame -eq 'frame:#c')
    Require ($pg -and $pg.headings -contains 'Host' -and $fa.Count -eq 1 -and $fa[0].otherOrigin -and $fa[0].headings -contains 'Payment' -and ($fa[0].actions | Where-Object text -eq 'Save')) "page: frame #a (another origin of the site) is not read: $pgText"
    Require ($fb.Count -eq 1 -and $fb[0].otherOrigin -and $fb[0].url -like 'http://localhost:*' -and $fi.Count -eq 1 -and $fi[0].otherOrigin -and $fi[0].url -like "$($base)pages/xframe.html") "page: frame b (another site) or its inner frame is not read: $pgText"
    Require ($fcc.Count -eq 1 -and -not $fcc[0].otherOrigin -and $fcc[0].headings -contains 'Inline') "page: the inline frame is not read: $pgText"
    $lk = (& $Oml browser look $hostPage 'frame:#a >> role:button[name=Save]' --no-session 2>&1) -join "`n"
    Require ($LASTEXITCODE -eq 2 -and $lk -match 'inside an iframe of another origin') "look: an element in an iframe of another origin must be refused with the reason: $lk"
    Write-Host 'ok   browser e2e: page reads every iframe (other origin, other site, nested, inline) with its frame locator; look refuses one of another origin'

    # The UI Automation engine refuses what needs DevTools, with a usage error (exit 2) that says what to do; no page is opened for it.
    foreach ($case in @(
        @{ n = 'act'; s = @{ act = 'add a todo' }; m = 'an agent step needs the DevTools engine' },
        @{ n = 'enabled'; s = @{ expect = @{ enabled = 'role:button' } }; m = 'expect enabled: needs the DevTools engine' },
        @{ n = 'screenshot'; s = @{ expect = @{ screenshot = @{ name = 'x' } } }; m = 'expect screenshot: needs the DevTools engine' },
        @{ n = 'check'; s = @{ check = 'role:checkbox' }; m = 'check: needs the DevTools engine' })) {
      $u = & $run "uia-$($case.n)" @($case.s) @('--engine', 'uia')
      Require ($u.Code -eq 2 -and $u.Text -match [regex]::Escape($case.m) -and $u.Text -match '--engine cdp|Use click|DevTools') "uia: $($case.n) must be refused with exit 2, got $($u.Code): $($u.Text)"
    }
    Write-Host 'ok   browser e2e: the UI Automation engine refuses act steps, element checks, screenshot checks and check with a usage error'
  }
  # The UI Automation engine opens its browser window on a desktop of its own: it works there (open, read, click, screenshot), and no
  # new browser window shows up on the user's desktop while it runs. MainWindowHandle is the window of a process on this desktop.
  $uiaRun = Join-Path $Tmp 'uia.run.json'
  # Then an iframe of another site: UI Automation reads the browser's accessibility tree, which holds the frame's content too.
  @{ baseUrl = $base; timeout = 8000; steps = @(@{ open = 'pages/uia.html' }, @{ expect = @{ text = 'Hello hidden desktop' } }, @{ click = 'Go' }, @{ expect = @{ text = 'clicked' } }, @{ screenshot = 'uia' },
    @{ open = "pages/xframe-host.html?src=$($addresses['{site2}'])pages/xframe.html" }, @{ expect = @{ text = 'Payment' } }, @{ click = 'Save' }, @{ expect = @{ text = 'saved 1' } }) } | ConvertTo-Json -Depth 8 | Set-Content $uiaRun
  $desktopWindows = { Get-Process msedge, chrome -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | ForEach-Object { $_.Id } }
  $known = @(& $desktopWindows)
  $uia = Start-Job -ArgumentList $Oml, $uiaRun, (Join-Path $Tmp 'uia') -ScriptBlock { param($oml, $run, $out) (& $oml browser run $run --engine uia --no-session --out $out 2>&1) -join "`n" }
  $appeared = [System.Collections.Generic.HashSet[int]]::new()
  while ($uia.State -eq 'Running') { foreach ($id in @(& $desktopWindows)) { if ($known -notcontains $id) { [void]$appeared.Add($id) } }; Start-Sleep -Milliseconds 100 }
  $uiaText = Receive-Job $uia -Wait; Remove-Job $uia -Force
  $uiaReport = try { $uiaText | ConvertFrom-Json } catch { $null }
  if ($uiaReport -and $uiaReport.error -match 'desktop of its own') { Write-Host "skip browser e2e uia: $($uiaReport.error)" }
  else {
    Require ($uiaReport -and $uiaReport.engine -eq 'uia' -and $uiaReport.ok) "the UI Automation run on the hidden desktop failed: $uiaText"
    Require ($appeared.Count -eq 0) "a browser window appeared on the user's desktop during the UI Automation run (process $($appeared -join ', '))"
    Require (Test-Path -LiteralPath $uiaReport.steps[4].screenshot) 'the UI Automation screenshot of the hidden window was not written'
    Write-Host 'ok   browser e2e: the UI Automation engine opens, reads, clicks and takes a screenshot on a desktop of its own, with no window on this one; it reads and clicks inside an iframe of another site'
  }
  Write-Host "ok   browser e2e: $total cases from $($caseFiles.Count) files (role names and states, label, placeholder, testid, text, strictness, visibility, shadow DOM, frames, nth and filters)"
} finally {
  if ($server -is [Management.Automation.Job]) { Stop-Job $server -ErrorAction SilentlyContinue; Remove-Job $server -Force -ErrorAction SilentlyContinue }
  if ($never) { $never.Stop() }
  Remove-TestWorkFolder $Tmp
}
