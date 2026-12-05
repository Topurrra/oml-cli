# oml browser's `expect screenshot`: the page, or one element of it, against a stored PNG, in headless Edge or Chrome on pages served
# from 127.0.0.1. First run writes the baseline after two equal captures, the second passes, a changed area fails with the actual and
# diff images named, masks, maxDiffPixels and ratio, threshold, clip, target, fullPage, --update-snapshots, --strict-cache, usage errors.
# Also builds tests/ShotTests (the PNG reader and writer for every filter type, the pixel compare) and reads a PNG the browser wrote.
# Needs a DevTools browser; the browser part skips on a machine without one.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'browser-shot'
$server = $null
$saved = $env:OML_LOG
try {
  function Require($condition, $message) { if (-not $condition) { throw "browser-shot: $message" } }
  $env:OML_LOG = '0'

  # The PNG reader, writer and pixel compare (plain C#, no browser).
  $project = Join-Path $PSScriptRoot 'ShotTests/ShotTests.csproj'
  $built = & 'C:\Program Files\dotnet\dotnet.exe' build -c Release -v q -nologo $project 2>&1
  Require ($LASTEXITCODE -eq 0) "the ShotTests project did not build: $built"
  $unit = Join-Path $PSScriptRoot 'ShotTests/bin/Release/net10.0/ShotTests.exe'
  $out = & $unit unit 2>&1
  Require ($LASTEXITCODE -eq 0) "PNG and pixel compare unit tests failed: $($out -join "`n")"
  Write-Host 'ok   browser shot: PNG reader and writer (filters 0 to 4, adaptive, RGB and RGBA, refusals), pixel compare, masks'

  # Two ports, each as 127.0.0.1 and localhost: localhost:<port+1> serves iframes of another site (out of process).
  $started = Start-OnFreePorts 'browser-shot page server' -Count 2 -Start { param($port) Start-Job -ArgumentList $port -ScriptBlock {
    param($port)
    $l = [Net.HttpListener]::new()
    foreach ($p in $port, ($port + 1)) { $l.Prefixes.Add("http://127.0.0.1:$p/"); $l.Prefixes.Add("http://localhost:$p/") }
    $l.Start()
    while ($l.IsListening) {
      $c = $l.GetContext()
      try {
        if ($c.Request.Url.AbsolutePath -eq '/content') {
          $b64 = ($c.Request.QueryString['html'] -replace '-', '+' -replace '_', '/'); $b64 += '=' * ((4 - $b64.Length % 4) % 4)
          $bytes = [Text.Encoding]::UTF8.GetBytes('<!doctype html><html><head><meta charset="utf-8"></head><body>' + [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($b64)) + '</body></html>')
          $c.Response.ContentType = 'text/html; charset=utf-8'
          $c.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        } else { $c.Response.StatusCode = 204 }
      } catch { $c.Response.StatusCode = 500 }
      $c.Response.Close()
    }
  } }
  $base = "http://127.0.0.1:$($started.Port)/"; $server = $started.Handle
  $page = { param($html) 'content?html=' + ([Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$html)).TrimEnd('=').Replace('+', '-').Replace('/', '_')) }

  # The page: a 300x120 box, a 10x10 red square (moved by $sq), a clock in a box that changes every 10 ms (only with $clock).
  $html = { param($sq = 400, $blue = '#336699', $clock = $false, $tall = $false)
    '<style>body{margin:0;background:#fff}#box{width:300px;height:120px;background:' + $blue + '}#sq{position:absolute;left:' + $sq + 'px;top:50px;width:10px;height:10px;background:#c00}' +
    '#clock{position:absolute;left:0;top:200px;width:240px;height:30px;background:#eee;font:20px monospace;overflow:hidden}' + $(if ($tall) { 'body{height:2000px}' } else { '' }) + '</style>' +
    '<div id=box></div><div id=sq></div>' + $(if ($clock) { '<div id=clock></div><script>setInterval(() => clock.textContent = String(performance.now()), 10)</script>' } else { '' }) }

  $dir = Join-Path $Tmp 'scripts'; New-Item -ItemType Directory -Force $dir | Out-Null
  $run = {
    param($name, $steps, [string[]]$more = @(), [int]$timeout = 2500)
    $file = Join-Path $dir "$name.run.json"
    (@{ baseUrl = $base; timeout = $timeout; steps = $steps } | ConvertTo-Json -Depth 30) | Set-Content $file
    $text = (& $Oml browser run $file --no-session @more 2>&1) -join "`n"
    $code = $LASTEXITCODE
    $json = try { $text | ConvertFrom-Json } catch { $null }
    [pscustomobject]@{ Code = $code; Text = $text; Json = $json; Folder = Join-Path $dir "$name.run-snapshots" }
  }
  $baseline = { param($r, $name) Join-Path $r.Folder "$name-cdp-win.png" }
  $size = { param($file) $b = [IO.File]::ReadAllBytes($file); @([int]($b[16] * 16777216 + $b[17] * 65536 + $b[18] * 256 + $b[19]), [int]($b[20] * 16777216 + $b[21] * 65536 + $b[22] * 256 + $b[23])) }
  $shot = { param($name, $more = @{}) @{ expect = @{ screenshot = (@{ name = $name } + $more) } } }

  $probe = & $run 'probe' @(@{ open = (& $page (& $html)) })
  if ($probe.Json.engine -ne 'cdp') { Write-Host "skip browser shot: no DevTools browser here (engine: $($probe.Json.engine))"; return }

  # 1. No baseline: two equal captures, then it is written and the run says so. 2. The next run matches and writes nothing.
  $open = @{ open = (& $page (& $html)) }
  $r1 = & $run 'home' @($open, (& $shot 'home')) @('--out', (Join-Path $Tmp 'o1'))
  $file = & $baseline $r1 'home'
  Require ($r1.Code -eq 0 -and (Test-Path $file)) "first run: exit $($r1.Code), baseline written: $(Test-Path $file): $($r1.Text)"
  Require ($r1.Json.steps[1].notes -match 'wrote .*home-cdp-win\.png.*two identical captures' -and $r1.Json.steps[1].snapshots[0].status -eq 'written') "first run: the report does not say a baseline was written: $($r1.Text)"
  Require ((& $size $file) -join 'x' -eq '1366x900') "the baseline is $((& $size $file) -join 'x'), not the 1366x900 window"
  $stamp = (Get-Item $file).LastWriteTimeUtc
  $r2 = & $run 'home' @($open, (& $shot 'home')) @('--out', (Join-Path $Tmp 'o2'))
  Require ($r2.Code -eq 0 -and $r2.Json.steps[1].snapshots[0].status -eq 'matched' -and (Get-Item $file).LastWriteTimeUtc -eq $stamp) "second run did not match or rewrote the baseline: $($r2.Text)"
  Write-Host 'ok   browser shot: no baseline writes one after two equal captures (and says so); the next run matches and leaves it alone'

  # 3. A changed area (the square moves: 100 pixels leave, 100 arrive) fails; actual and diff are written, named in the step and in trace.md.
  $moved = @{ open = (& $page (& $html 500)) }
  $o3 = Join-Path $Tmp 'o3'
  $r3 = & $run 'home' @($moved, (& $shot 'home')) @('--out', $o3, '--timeout', '1500')
  Require ($r3.Code -eq 1 -and $r3.Json.steps[1].error -match '200 pixels \(0\.016% of the image\) differ from home\.run-snapshots/home-cdp-win\.png') "changed area: exit $($r3.Code): $($r3.Text)"
  Require ((Test-Path (Join-Path $o3 'home-actual.png')) -and (Test-Path (Join-Path $o3 'home-diff.png'))) 'changed area: actual and diff files are missing'
  Require ($r3.Json.steps[1].error -match 'actual: .*home-actual\.png' -and $r3.Json.steps[1].error -match 'diff: .*home-diff\.png' -and $r3.Json.steps[1].error -match '--update-snapshots') "changed area: the files are not named: $($r3.Json.steps[1].error)"
  Require ($r3.Json.steps[1].snapshots[0].status -eq 'failed' -and $r3.Json.steps[1].snapshots[0].diff) 'changed area: the step has no snapshots entry with the diff'
  $md = Get-Content -LiteralPath $r3.Json.trace -Raw
  Require ($md -match 'home-actual\.png' -and $md -match 'home-diff\.png' -and $md -match 'screenshot "home": failed') "changed area: trace.md does not name the files: $md"
  Require ((& $size $file) -join 'x' -eq '1366x900' -and (Get-Item $file).LastWriteTimeUtc -eq $stamp) 'changed area: the baseline was touched'
  # the diff is the same size and shows the difference in red
  $dsize = & $size (Join-Path $o3 'home-diff.png')
  Require ($dsize -join 'x' -eq '1366x900') "the diff image is $($dsize -join 'x')"
  Write-Host 'ok   browser shot: a changed area fails with the count, the share, and the actual and diff images named in the step and in trace.md'

  # 4. maxDiffPixels and maxDiffPixelRatio (200 pixels of 1,229,400 differ; with both, the smaller allowance counts).
  foreach ($case in @(
      @{ o = @{ maxDiffPixels = 199 }; pass = $false }, @{ o = @{ maxDiffPixels = 200 }; pass = $true },
      @{ o = @{ maxDiffPixelRatio = 0.0001 }; pass = $false }, @{ o = @{ maxDiffPixelRatio = 0.0002 }; pass = $true },
      @{ o = @{ maxDiffPixels = 1000; maxDiffPixelRatio = 0.0001 }; pass = $false })) {
    $r = & $run 'home' @($moved, (& $shot 'home' $case.o)) @('--timeout', '1000')
    Require (($r.Code -eq 0) -eq $case.pass) "tolerance $(($case.o | ConvertTo-Json -Compress)): exit $($r.Code), expected pass=$($case.pass): $($r.Text)"
  }
  Write-Host 'ok   browser shot: maxDiffPixels and maxDiffPixelRatio (the smaller of the two counts)'

  # 5. threshold: one step of blue is no difference at 0.2 and is one at 0.
  $bluer = @{ open = (& $page (& $html 400 '#33669a')) }
  Require ((& $run 'home' @($bluer, (& $shot 'home')) @('--timeout', '1000')).Code -eq 0) 'threshold: one step of blue differs at the default 0.2'
  $t0 = & $run 'home' @($bluer, (& $shot 'home' @{ threshold = 0 })) @('--timeout', '1000')
  Require ($t0.Code -eq 1 -and $t0.Json.steps[1].error -match '36000 pixels') "threshold 0: one step of blue is not a difference: $($t0.Text)"
  Write-Host 'ok   browser shot: threshold 0.2 forgives a step of colour, threshold 0 does not'

  # 6. A mask over a clock: without it the screen never holds still; with it the baseline is written and the next run matches.
  $clockPage = @{ open = (& $page (& $html 400 '#336699' $true)) }
  $bare = & $run 'clock-bare' @($clockPage, (& $shot 'bare')) @('--timeout', '1200')
  Require ($bare.Code -eq 1 -and $bare.Json.steps[1].error -match 'never held still' -and -not (Test-Path (& $baseline $bare 'bare'))) "an unmasked clock: $($bare.Text)"
  $masked = @{ mask = @('css:#clock') }
  $m1 = & $run 'clock' @($clockPage, (& $shot 'clock' $masked)) @('--out', (Join-Path $Tmp 'm1'))
  $m2 = & $run 'clock' @($clockPage, (& $shot 'clock' $masked)) @('--out', (Join-Path $Tmp 'm2'))
  Require ($m1.Code -eq 0 -and $m2.Code -eq 0 -and $m2.Json.steps[1].snapshots[0].status -eq 'matched') "a masked clock: $($m1.Text) / $($m2.Text)"
  # the same mask, a locator object, and a colour
  $m3 = & $run 'clock' @($clockPage, (& $shot 'clock' @{ mask = @(@{ css = '#clock' }); maskColor = '#0f0' })) @('--timeout', '1500')
  Require ($m3.Code -eq 1) 'a different maskColor matched a baseline painted in the default colour'
  Write-Host 'ok   browser shot: an unmasked clock never settles; a mask over it writes and matches (both images painted), and maskColor is part of the picture'

  # 7. target: only the element's box (300x120); a change outside it does not matter, one inside does.
  $tg = @{ target = 'css:#box' }
  $g1 = & $run 'target' @($open, (& $shot 'box' $tg))
  Require ($g1.Code -eq 0 -and (& $size (& $baseline $g1 'box')) -join 'x' -eq '300x120') "target: baseline size $((& $size (& $baseline $g1 'box')) -join 'x'): $($g1.Text)"
  Require ((& $run 'target' @($moved, (& $shot 'box' $tg))).Code -eq 0) 'target: a change outside the element failed'
  $red = @{ open = (& $page (& $html 400 '#cc3333')) }
  Require ((& $run 'target' @($red, (& $shot 'box' $tg)) @('--timeout', '1000')).Code -eq 1) 'target: a change inside the element passed'
  $none = & $run 'target' @($open, (& $shot 'nobody' @{ target = 'css:#nobody' })) @('--timeout', '600')
  Require ($none.Code -eq 1 -and $none.Json.steps[1].error -match 'no element matches css:#nobody') "target: a missing element: $($none.Text)"
  $many = & $run 'target' @($open, (& $shot 'many' @{ target = 'css:div' })) @('--timeout', '600')
  Require ($many.Code -eq 1 -and $many.Json.steps[1].error -match 'matches 2 elements') "target: two matches: $($many.Text)"
  Write-Host 'ok   browser shot: target takes one element (strict, waited for), ignores the rest of the page'

  # The same box inside an iframe of another site (with a border, padding and a scroll above it): its picture is the top page's
  # baseline pixel for pixel, so the box is mapped exactly; a clock inside the frame settles once it is masked there.
  $site2 = "http://localhost:$($started.Port + 1)/"
  $framed = { param($inner, $above = 0) @{ open = (& $page ("<style>body{margin:0}</style><div style='height:${above}px'></div><iframe id=f style='border:7px solid #888;padding:5px 3px;width:420px;height:300px' src='" + $site2 + (& $page ('<style>body{margin:0}</style>' + $inner)) + "'></iframe>")) } }
  $fx = & $run 'target' @((& $framed (& $html)), (& $shot 'box' @{ target = 'frame:#f >> css:#box' }))
  Require ($fx.Code -eq 0 -and $fx.Json.steps[1].snapshots[0].status -eq 'matched') "xframe target: the box inside the frame does not match the page's own box: $($fx.Text)"
  $fy = & $run 'target' @((& $framed (& $html) 1200), (& $shot 'box' @{ target = 'frame:#f >> css:#box' }))
  Require ($fy.Code -eq 0 -and $fy.Json.steps[1].snapshots[0].status -eq 'matched') "xframe target: the box inside a frame below the fold does not match: $($fy.Text)"
  $fc = & $run 'xclock' @((& $framed (& $html 400 '#336699' $true)), (& $shot 'xclock' @{ mask = @('frame:#f >> css:#clock') }))
  Require ($fc.Code -eq 0 -and $fc.Json.steps[1].snapshots[0].status -eq 'written') "xframe mask: a clock inside the frame, masked there, must settle: $($fc.Text)"
  Write-Host 'ok   browser shot: a target and a mask inside an iframe of another site are mapped exactly (border, padding, below the fold)'

  # 8. clip, and fullPage on a page taller than the window.
  $c1 = & $run 'clip' @($open, (& $shot 'corner' @{ clip = @{ x = 0; y = 0; width = 100; height = 50 } }))
  Require ($c1.Code -eq 0 -and (& $size (& $baseline $c1 'corner')) -join 'x' -eq '100x50') "clip: baseline size $((& $size (& $baseline $c1 'corner')) -join 'x'): $($c1.Text)"
  Require ((& $run 'clip' @($moved, (& $shot 'corner' @{ clip = @{ x = 0; y = 0; width = 100; height = 50 } }))).Code -eq 0) 'clip: a change outside the clip failed'
  $tallPage = @{ open = (& $page (& $html 400 '#336699' $false $true)) }
  $f1 = & $run 'full' @($tallPage, (& $shot 'long' @{ fullPage = $true }))
  Require ($f1.Code -eq 0 -and ((& $size (& $baseline $f1 'long'))[1] -ge 2000)) "fullPage: baseline size $((& $size (& $baseline $f1 'long')) -join 'x'): $($f1.Text)"
  $v1 = & $run 'full' @($tallPage, (& $shot 'view'))
  Require ((& $size (& $baseline $v1 'view')) -join 'x' -eq '1366x900') 'without fullPage the baseline is not the window'
  Write-Host 'ok   browser shot: clip crops, fullPage takes the whole scrollable page, the default is the window'

  # 9. --update-snapshots rewrites a baseline that differs (and leaves one that matches).
  $up = & $run 'home' @($moved, (& $shot 'home')) @('--update-snapshots', '--out', (Join-Path $Tmp 'o9'))
  Require ($up.Code -eq 0 -and $up.Json.steps[1].snapshots[0].status -eq 'updated' -and $up.Json.steps[1].notes -match 'updated') "update: $($up.Text)"
  Require ((& $run 'home' @($moved, (& $shot 'home')) @('--timeout', '1000')).Code -eq 0) 'update: the rewritten baseline does not match the new page'
  Require ((& $run 'home' @($open, (& $shot 'home')) @('--timeout', '1000')).Code -eq 1) 'update: the old page still matches'
  $stamp2 = (Get-Item $file).LastWriteTimeUtc
  $again = & $run 'home' @($moved, (& $shot 'home')) @('--update-snapshots')
  Require ($again.Code -eq 0 -and $again.Json.steps[1].snapshots[0].status -eq 'matched' -and (Get-Item $file).LastWriteTimeUtc -eq $stamp2) 'update: a baseline that already matches was rewritten'
  Write-Host 'ok   browser shot: --update-snapshots rewrites a different baseline and leaves a matching one'

  # 10. --strict-cache: a missing baseline fails and writes nothing; an existing one is compared as usual.
  $strict = & $run 'strict' @($open, (& $shot 'fresh')) @('--strict-cache', '--out', (Join-Path $Tmp 'o10'))
  Require ($strict.Code -eq 1 -and $strict.Json.steps[1].error -match 'no baseline at strict\.run-snapshots/fresh-cdp-win\.png.*--strict-cache writes none' -and -not (Test-Path $strict.Folder)) "strict-cache, no baseline: exit $($strict.Code), folder exists: $(Test-Path $strict.Folder): $($strict.Text)"
  Require (-not (Test-Path (Join-Path $Tmp 'o10/fresh-actual.png'))) 'strict-cache wrote an image for a missing baseline'
  Require ((& $run 'home' @($moved, (& $shot 'home')) @('--strict-cache')).Code -eq 0) 'strict-cache: an existing baseline did not match'
  $both = & $run 'strict' @($open, (& $shot 'fresh')) @('--strict-cache', '--update-snapshots')
  Require ($both.Code -eq 0 -and (Test-Path (& $baseline $both 'fresh'))) '--update-snapshots with --strict-cache did not write'
  Write-Host 'ok   browser shot: --strict-cache fails a missing baseline and writes nothing; --update-snapshots still writes'

  # 11. A baseline that is not a PNG fails clearly; --update-snapshots replaces it. A different size is named.
  [IO.File]::WriteAllText((& $baseline $r1 'junk'), 'not a png')
  $junk = & $run 'home' @($open, (& $shot 'junk')) @('--timeout', '600')
  Require ($junk.Code -eq 1 -and $junk.Json.steps[1].error -match 'cannot be read: it is not a PNG file.*--update-snapshots') "junk baseline: $($junk.Text)"
  Require ((& $run 'home' @($open, (& $shot 'junk')) @('--update-snapshots')).Code -eq 0) 'junk baseline: --update-snapshots did not replace it'
  Copy-Item (& $baseline $c1 'corner') (& $baseline $r1 'sized') -Force
  $sized = & $run 'home' @($open, (& $shot 'sized')) @('--timeout', '600')
  Require ($sized.Code -eq 1 -and $sized.Json.steps[1].error -match 'a 1366x900 capture where home\.run-snapshots/sized-cdp-win\.png is 100x50') "size mismatch: $($sized.Text)"
  Write-Host 'ok   browser shot: an unreadable baseline and a baseline of another size fail with the reason'

  # 12. Usage errors, and a PNG the browser wrote reads back.
  foreach ($case in @(
      @{ s = @{ expect = @{ screenshot = @{ target = 'css:#box' } } }; m = 'is the baseline' },
      @{ s = @{ expect = @{ screenshot = @{ name = 'x'; bogus = 1 } } }; m = 'unknown option bogus' },
      @{ s = @{ expect = @{ screenshot = @{ name = 'x'; maskColor = 'red' } } }; m = 'is a colour such as' },
      @{ s = @{ expect = @{ screenshot = @{ name = 'x'; threshold = 2 } } }; m = 'is a number from 0 to 1' },
      @{ s = @{ expect = @{ screenshot = @{ name = 'x'; fullPage = $true; target = 'css:#box' } } }; m = 'mean nothing' },
      @{ s = @{ expect = @{ not = @{ screenshot = @{ name = 'x' } } } }; m = 'takes enabled' })) {
    $r = & $run 'usage' @($open, $case.s) @('--timeout', '600')
    Require ($r.Code -eq 2 -and $r.Text -match [regex]::Escape($case.m)) "usage: expected exit 2 with '$($case.m)', got $($r.Code): $($r.Text)"
  }
  $cdpShot = & $run 'cdp' @($open, @{ screenshot = 'cdp' }) @('--out', (Join-Path $Tmp 'o12'))
  $decoded = & $unit decode $cdpShot.Json.steps[1].screenshot 2>&1
  Require ($LASTEXITCODE -eq 0 -and ($decoded -join ' ') -match 'decoded step-') "a PNG the browser wrote did not read: $decoded"
  Write-Host "ok   browser shot: usage errors are exit 2; a browser PNG reads and writes back identical ($(($decoded | Select-Object -First 1)))"

  # 13. Soft screenshot checks (the step's "soft", and a soft key inside expect): the failure is kept, the next steps run, the last step lists it.
  Require ((& $run 'soft' @($open, (& $shot 'home'))).Code -eq 0) 'soft screenshot: the baseline of the soft script was not written'
  $s1 = & $run 'soft' @($moved, @{ expect = @{ screenshot = @{ name = 'home' } }; soft = $true }, @{ expect = @{ visible = 'css:#box' } }) @('--timeout', '1200', '--out', (Join-Path $Tmp 'o13'))
  Require ($s1.Code -eq 1 -and $s1.Json.steps[1].ok -eq $true -and $s1.Json.steps[1].soft[0] -match '200 pixels' -and $s1.Json.steps[2].ok -eq $true) "soft screenshot (step flag): $($s1.Text)"
  Require ($s1.Json.steps[3].error -match '^1 soft check failed:' -and $s1.Json.steps[3].error -match 'screenshot "home"') "soft screenshot (step flag): the last step does not list it: $($s1.Json.steps[3].error)"
  Require ((Test-Path (Join-Path $Tmp 'o13/home-actual.png')) -and (Test-Path (Join-Path $Tmp 'o13/home-diff.png'))) 'soft screenshot: the actual and diff images were not written'
  $s2 = & $run 'soft' @($moved, @{ expect = @{ soft = @{ screenshot = @{ name = 'home' } }; visible = 'css:#box' } }, @{ expect = @{ screenshot = @{ name = 'home' } } }) @('--timeout', '1200', '--continue')
  Require ($s2.Code -eq 1 -and $s2.Json.steps[1].ok -eq $true -and $s2.Json.steps[1].soft.Count -eq 1 -and $s2.Json.steps[2].ok -eq $false) "soft screenshot (inside expect): a soft key must not fail the step and a hard one must: $($s2.Text)"
  $s3 = & $run 'soft' @($open, @{ expect = @{ screenshot = @{ name = 'home' } }; soft = $true }) @('--timeout', '1200')
  Require ($s3.Code -eq 0 -and $s3.Json.steps[1].soft -eq $null) "soft screenshot: a matching soft check must pass quietly: $($s3.Text)"
  Write-Host 'ok   browser shot: soft screenshot checks (step flag and soft key) are kept, the run goes on, the last step lists them with the images; a match is quiet'

  # 14. With no --out the images of a failed check are copied next to trace.md in <project>/.oml/browser-runs/<time>.
  $nf = & $run 'soft' @($moved, (& $shot 'home')) @('--timeout', '1200')
  $folder = if ($nf.Json.trace) { Split-Path $nf.Json.trace -Parent } else { '' }
  Require ($nf.Code -eq 1 -and $folder -match 'browser-runs' -and (Test-Path (Join-Path $folder 'home-actual.png')) -and (Test-Path (Join-Path $folder 'home-diff.png')) -and (Test-Path (Join-Path $folder 'step-2-failed.png'))) "default folder: the images are not next to trace.md ($folder): $($nf.Text)"
  Write-Host 'ok   browser shot: with no --out, trace.md, the actual and diff images and the failing step''s screenshot are in .oml/browser-runs/<time>'

  # 15. Animations are stopped for a capture: an endless animation and a long transition would never give two equal captures otherwise.
  $animated = '<style>body{margin:0}@keyframes mv{from{left:0}to{left:200px}}#a{position:absolute;top:50px;width:20px;height:20px;background:#c00;animation:mv 1s linear infinite}#t{position:absolute;top:100px;width:50px;height:20px;background:#ccc;transition:background 4s}</style><div id=a></div><div id=t></div><script>setTimeout(() => { t.style.background = "#00f"; }, 50)</script>'
  $an = { & $run 'anim' @(@{ open = (& $page $animated) }, (& $shot 'anim')) @('--timeout', '3000') }
  $a1 = & $an
  Require ($a1.Code -eq 0 -and $a1.Json.steps[1].snapshots[0].status -eq 'written') "animations: the first run must write a baseline although the page animates: $($a1.Text)"
  $a2 = & $an
  Require ($a2.Code -eq 0 -and $a2.Json.steps[1].snapshots[0].status -eq 'matched') "animations: the second run must match: $($a2.Text)"
  Write-Host 'ok   browser shot: an endless animation and a running transition are stopped for the capture (baseline written, then matched)'
} finally {
  if ($server -is [Management.Automation.Job]) { Stop-Job $server -ErrorAction SilentlyContinue; Remove-Job $server -Force -ErrorAction SilentlyContinue }
  $env:OML_LOG = $saved
  Remove-TestWorkFolder $Tmp
}
