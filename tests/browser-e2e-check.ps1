# oml browser's locators (role, label, placeholder, testid, shown text, xpath, css, frame, shadow roots, filters, nth), run in
# headless Edge or Chrome against pages served from tests/fixtures/e2e on 127.0.0.1. The cases are in tests/fixtures/e2e/cases/*.json:
# each file names one page and lists cases (steps, and, for a case that must fail, the text its error must have), ported from
# Playwright's and e2e's locator tests (the "from" of each case says which). One browser run per file, with --continue, then
# every case is judged from the report of its own steps. Needs a DevTools browser; the check skips on a machine without one.
# Also checks that the generated reader is current when Node is installed. (The UI Automation refusal of these forms needs a
# real window, so it is not run here.)
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'browser-e2e'
$server = $null
$saved = $env:OML_LOG
try {
  function Require($condition, $message) { if (-not $condition) { throw "browser-e2e: $message" } }
  $env:OML_LOG = '0'
  $root = Join-Path $PSScriptRoot 'fixtures/e2e'
  # OML_E2E_CASES=<wildcard on the file name without .json> runs only those files (while writing cases).
  # A file named *-pending.json holds cases oml does not pass yet (a known difference from e2e); it is not run.
  $caseFiles = @(Get-ChildItem (Join-Path $root 'cases') -Filter *.json | Where-Object { $_.BaseName -notlike '*-pending' -and (-not $env:OML_E2E_CASES -or $_.BaseName -like $env:OML_E2E_CASES) } | Sort-Object Name)
  Require ($caseFiles.Count -ge 1) 'no case files in tests/fixtures/e2e/cases'

  # 0. The committed reader is what the vendored .ts gives (only where Node is installed; oml's build never needs it).
  $node = Get-Command node -ErrorAction SilentlyContinue
  if ($node) {
    $repo = Split-Path $PSScriptRoot -Parent
    $out = & node --no-warnings (Join-Path $repo 'tools/e2e-reader.mjs') --check 2>&1
    Require ($LASTEXITCODE -eq 0) "the generated reader is out of date: $out"
    Write-Host 'ok   browser e2e: src/Qa/E2e/read-semantics.js is what read-semantics.ts gives'
  }

  # A static server for the fixtures: files under tests/fixtures/e2e, /favicon.ico empty.
  $started = Start-OnFreePorts 'browser-e2e page server' -Start { param($port) Start-Job -ArgumentList $port, $root -ScriptBlock {
    param($port, $root)
    $types = @{ '.html' = 'text/html; charset=utf-8'; '.js' = 'text/javascript; charset=utf-8'; '.css' = 'text/css; charset=utf-8'; '.json' = 'application/json'; '.txt' = 'text/plain; charset=utf-8' }
    $l = [Net.HttpListener]::new(); $l.Prefixes.Add("http://127.0.0.1:$port/"); $l.Start()
    while ($l.IsListening) {
      $c = $l.GetContext()
      try {
        $rel = [Uri]::UnescapeDataString($c.Request.Url.AbsolutePath).TrimStart('/')
        $file = [IO.Path]::GetFullPath((Join-Path $root $rel))
        if ($rel -eq 'favicon.ico') { $c.Response.StatusCode = 204 }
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

  $probe = Join-Path $Tmp 'probe.json'
  ('{ "baseUrl": "' + $base + '", "steps": [ { "open": "pages/probe.html" } ] }') | Set-Content $probe
  $r = (& $Oml browser run $probe --no-session --out (Join-Path $Tmp 'probe') 2>&1) -join "`n" | ConvertFrom-Json
  if ($r.engine -ne 'cdp') { Write-Host "skip browser e2e: no DevTools browser here (engine: $($r.engine))"; return }

  $total = 0; $failures = [System.Collections.Generic.List[string]]::new()
  foreach ($file in $caseFiles) {
    $def = Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json
    $steps = [System.Collections.Generic.List[object]]::new(); $spans = @()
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
        elseif ($case.maxMs -and $mine[$at].ms -gt [int]$case.maxMs) { $failures.Add("$name took $($mine[$at].ms) ms to fail, more than $($case.maxMs)") }
      } else {
        $bad = @($mine | Where-Object { -not $_.ok })
        if ($bad.Count) { $failures.Add("$name failed: $($bad[0].do): $($bad[0].error)") }
      }
    }
    Write-Host ("ok   browser e2e {0}: {1} cases run" -f $file.BaseName, $def.cases.Count)
  }
  Require ($failures.Count -eq 0) ("$($failures.Count) of $total cases failed:`n  " + ($failures -join "`n  "))
  # The UI Automation engine opens its browser window on a desktop of its own: it works there (open, read, click, screenshot), and no
  # new browser window shows up on the user's desktop while it runs. MainWindowHandle is the window of a process on this desktop.
  $uiaRun = Join-Path $Tmp 'uia.run.json'
  @{ baseUrl = $base; timeout = 8000; steps = @(@{ open = 'pages/uia.html' }, @{ expect = @{ text = 'Hello hidden desktop' } }, @{ click = 'Go' }, @{ expect = @{ text = 'clicked' } }, @{ screenshot = 'uia' }) } | ConvertTo-Json -Depth 8 | Set-Content $uiaRun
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
    Require (Test-Path -LiteralPath $uiaReport.steps[-1].screenshot) 'the UI Automation screenshot of the hidden window was not written'
    Write-Host 'ok   browser e2e: the UI Automation engine opens, reads, clicks and takes a screenshot on a desktop of its own, with no window on this one'
  }
  Write-Host "ok   browser e2e: $total cases from $($caseFiles.Count) files (role names and states, label, placeholder, testid, text, strictness, visibility, shadow DOM, frames, nth and filters)"
} finally {
  if ($server -is [Management.Automation.Job]) { Stop-Job $server -ErrorAction SilentlyContinue; Remove-Job $server -Force -ErrorAction SilentlyContinue }
  $env:OML_LOG = $saved
  Remove-TestWorkFolder $Tmp
}
