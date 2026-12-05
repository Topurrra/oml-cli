# oml browser record, end to end: a person's clicks, typing and choices in a page and in iframes of every kind (the same origin; another
# origin of the same site, in the page's process; another site, in a process of its own; one of those nested in another) become a
# script that oml browser run replays. The recording window is a real (headed) Edge or Chrome window, opened on a desktop of its own
# that nobody sees (OML_TEST_HIDDEN_DESKTOP=1, which can only hide a window); the "person" is DevTools input events sent to that
# browser, which reach the page as real mouse and key events. Pages are tests/fixtures/e2e/pages/rec-top.html and rec-frame.html on
# 127.0.0.1 and localhost. Needs Windows, a DevTools browser and a desktop of its own; skips where there is none.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'browser-record'$servers = $null
$process = $null
$saved = @{ TEMP = $env:TEMP; TMP = $env:TMP; Hidden = $env:OML_TEST_HIDDEN_DESKTOP; Log = $env:OML_LOG; Password = $env:APP_PASSWORD }
function Require($condition, $message) { if (-not $condition) { throw "browser-record: $message" } }

# ---- a small DevTools client: one request at a time, events ignored ----
function Connect-Cdp([string]$url) {
  $ws = [Net.WebSockets.ClientWebSocket]::new()
  $null = $ws.ConnectAsync([Uri]$url, [Threading.CancellationToken]::None).GetAwaiter().GetResult()
  [pscustomobject]@{ Ws = $ws; Id = 0; Session = $null }
}
function Invoke-Cdp($c, [string]$method, $params = @{}, [int]$ms = 15000) {
  $c.Id++
  $msg = @{ id = $c.Id; method = $method; params = $params }
  if ($c.Session) { $msg.sessionId = $c.Session }
  $bytes = [Text.Encoding]::UTF8.GetBytes(($msg | ConvertTo-Json -Depth 20 -Compress))
  $cts = [Threading.CancellationTokenSource]::new($ms)
  $c.Ws.SendAsync([ArraySegment[byte]]::new($bytes), 'Text', $true, $cts.Token).GetAwaiter().GetResult()
  $buffer = [byte[]]::new(65536)
  while ($true) {
    $text = [Text.StringBuilder]::new()
    do {
      $r = $c.Ws.ReceiveAsync([ArraySegment[byte]]::new($buffer), $cts.Token).GetAwaiter().GetResult()
      if ($r.MessageType -eq 'Close') { return $null }
      [void]$text.Append([Text.Encoding]::UTF8.GetString($buffer, 0, $r.Count))
    } until ($r.EndOfMessage)
    $m = $text.ToString() | ConvertFrom-Json
    if ($m.id -eq $c.Id) { if ($m.error) { throw "$method failed: $($m.error.message)" }; return $m.result }
  }
}
function Send-Click($c, [double]$x, [double]$y) {
  foreach ($t in 'mouseMoved', 'mousePressed', 'mouseReleased') {
    Invoke-Cdp $c 'Input.dispatchMouseEvent' @{ type = $t; x = $x; y = $y; button = $(if ($t -eq 'mouseMoved') { 'none' } else { 'left' }); buttons = $(if ($t -eq 'mousePressed') { 1 } else { 0 }); clickCount = 1 } | Out-Null
  }
}
function Send-Key($c, [string]$key, [int]$code) {
  foreach ($t in 'rawKeyDown', 'keyUp') { Invoke-Cdp $c 'Input.dispatchKeyEvent' @{ type = $t; key = $key; code = $key; windowsVirtualKeyCode = $code } | Out-Null }
}

try {
  $env:OML_LOG = '0'
  $root = Join-Path $PSScriptRoot 'fixtures/e2e'
  $started = Start-OnFreePorts 'browser-record page server' -Count 2 -Start { param($port) Start-Job -ArgumentList $port, $root -ScriptBlock {
    param($port, $root)
    $l = [Net.HttpListener]::new()
    foreach ($p in $port, ($port + 1)) { $l.Prefixes.Add("http://127.0.0.1:$p/"); $l.Prefixes.Add("http://localhost:$p/") }
    $l.Start()
    while ($l.IsListening) {
      $c = $l.GetContext()
      try {
        $rel = [Uri]::UnescapeDataString($c.Request.Url.AbsolutePath).TrimStart('/')
        $file = [IO.Path]::GetFullPath((Join-Path $root $rel))
        if ($rel -eq 'favicon.ico') { $c.Response.StatusCode = 204 }
        elseif ($rel -eq '__quit') { $c.Response.Close(); $l.Stop(); break }   # a job blocked in GetContext takes minutes to stop otherwise
        elseif ($file.StartsWith($root) -and (Test-Path -LiteralPath $file -PathType Leaf)) {
          $bytes = [IO.File]::ReadAllBytes($file)
          $c.Response.ContentType = 'text/html; charset=utf-8'
          $c.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        } else { $c.Response.StatusCode = 404 }
      } catch { $c.Response.StatusCode = 500 }
      $c.Response.Close()
    }
  } }
  $port = $started.Port; $servers = $started.Handle
  # o1: the page's own origin; o2: another origin of the same site (same process); s2: another site (a process of its own).
  $o1 = "http://127.0.0.1:$port/"; $o2 = "http://127.0.0.1:$($port + 1)/"; $s2 = "http://localhost:$($port + 1)/"
  $url = "${o1}pages/rec-top.html?o1=$([Uri]::EscapeDataString($o1))&o2=$([Uri]::EscapeDataString($o2))&s2=$([Uri]::EscapeDataString($s2))"

  # The recording browser's profile goes under this check's own TEMP, so its DevToolsActivePort is found here.
  $scratch = Join-Path $Tmp 'temp'
  New-Item -ItemType Directory -Force $scratch | Out-Null
  $out = Join-Path $Tmp 'recorded.jsonc'
  $err = Join-Path $Tmp 'record.err'
  $env:TEMP = $scratch; $env:TMP = $scratch
  $env:OML_TEST_HIDDEN_DESKTOP = '1'
  $process = Start-Process -FilePath $Oml -ArgumentList @('browser', 'record', $url, '--engine', 'cdp', '--out', $out) -PassThru -NoNewWindow -RedirectStandardError $err -RedirectStandardOutput (Join-Path $Tmp 'record.out')
  $env:TEMP = $saved.TEMP; $env:TMP = $saved.TMP

  $clock = [Diagnostics.Stopwatch]::StartNew()
  $portFile = $null
  while (-not $portFile) {
    if ($process.HasExited) { $e = if (Test-Path $err) { Get-Content $err -Raw } else { '' }; if ($e -match 'desktop') { Write-Host "skip browser record: no desktop of its own here ($e)"; return }; throw "browser-record: oml browser record exited early ($($process.ExitCode)): $e" }
    if ($clock.Elapsed.TotalSeconds -gt 30) { throw 'browser-record: the recording browser opened no DevTools port in 30 s' }
    $portFile = Get-ChildItem -Path $scratch -Filter DevToolsActivePort -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $portFile -or -not (Get-Content $portFile.FullName -ErrorAction SilentlyContinue)) { $portFile = $null; Start-Sleep -Milliseconds 100 }
  }
  $lines = Get-Content $portFile.FullName
  $devtools = "http://127.0.0.1:$($lines[0])"
  # The page, once oml has opened it and is recording.
  $page = $null
  while (-not $page) {
    if ($clock.Elapsed.TotalSeconds -gt 60) { throw "browser-record: the page did not open for recording: $(Get-Content $err -Raw)" }
    $page = (Invoke-RestMethod "$devtools/json/list") | ForEach-Object { $_ } | Where-Object { $_.type -eq 'page' -and $_.url -like '*rec-top.html*' } | Select-Object -First 1
    if (-not $page) { Start-Sleep -Milliseconds 200 }
  }
  # A second client on the page (DevTools allows several), next to oml's own.
  $c = Connect-Cdp $page.webSocketDebuggerUrl
  while ($true) {
    if ($clock.Elapsed.TotalSeconds -gt 60) { throw "browser-record: the recorder did not start: $(Get-Content $err -Raw)" }
    $on = (Invoke-Cdp $c 'Runtime.evaluate' @{ expression = 'window.__omlqaRecording === true && document.querySelectorAll("iframe").length === 4 && [...document.querySelectorAll("iframe")].every(f => f.src)'; returnByValue = $true }).result.value
    if ($on -and (Get-Content $err -Raw) -match 'Recording') { break }
    Start-Sleep -Milliseconds 200
  }
  Start-Sleep -Seconds 3   # the frames load and the recorder reaches them

  # The person: each control is at a known place (rec-top.html, rec-frame.html). A pause after each click lets the recorder look at the
  # screen, as a person's own pace would.
  $pace = { Start-Sleep -Milliseconds 900 }
  $press = { param($x, $y) Send-Click $c $x $y; & $pace }
  $type = { param($text) Invoke-Cdp $c 'Input.insertText' @{ text = $text } | Out-Null; & $pace }
  $controls = { param($ox, $oy, $name, $pass)
    & $press ($ox + 60) ($oy + 25)                      # the button
    & $press ($ox + 80) ($oy + 62); & $type $name        # the text field
    & $press ($ox + 60) ($oy + 102); Send-Key $c 'Escape' 27; Send-Key $c 'ArrowDown' 40; & $pace   # the dropdown: Pro
    & $press ($ox + 80) ($oy + 142); & $type $pass       # the password field
  }
  & $controls 0 0 'Top Ana' 'top-secret'
  & $controls 0 210 'Same Ana' 'same-secret'
  & $controls 450 210 'Site Ana' 'site-secret'
  & $controls 0 390 'Apart Ana' 'apart-secret'
  & $controls 450 390 'Nest Ana' 'nest-secret'
  & $controls 680 395 'Deep Ana' 'deep-secret'
  # Frames that come later: two that the page inserts at a click (another site; the same site), and the document of a frame replaced.
  & $press 470 25; Start-Sleep -Seconds 2
  & $controls 900 210 'Late Ana' 'late-secret'
  & $controls 900 390 'Later Ana' 'later-secret'
  & $press 590 25; Start-Sleep -Seconds 2
  & $controls 0 390 'Again Ana' 'again-secret'
  & $press 350 25                                       # Done: the last click, which reads what was typed before it
  Start-Sleep -Milliseconds 800
  $b = Connect-Cdp (Invoke-RestMethod "$devtools/json/version").webSocketDebuggerUrl
  try { Invoke-Cdp $b 'Browser.close' @{} 3000 | Out-Null } catch { }
  Require ($process.WaitForExit(40000)) 'oml browser record did not end after the window closed'
  Require ($process.ExitCode -eq 0) "oml browser record exited $($process.ExitCode): $(Get-Content $err -Raw)"
  Require (Test-Path $out) "no script written: $(Get-Content $err -Raw)"
  $text = Get-Content $out -Raw
  Require ($text -notmatch 'secret') 'a password value was written to the script'
  $script = ($text -split "`n" | Where-Object { $_ -notmatch '^\s*//' }) -join "`n" | ConvertFrom-Json

  # What the script says: the page's own steps as before (widget Names), then for each frame the click, the text, the choice and the
  # password with the frame path in front.
  $json = { param($o) $o | ConvertTo-Json -Depth 8 -Compress }
  $expected = [System.Collections.Generic.List[object]]::new()
  $values = @()   # the text steps, to check on replay
  $expected.Add([ordered]@{ click = 'TopSave' })
  $expected.Add([ordered]@{ fill = [ordered]@{ TopName = 'Top Ana' } }); $values += , @('TopName', 'Top Ana')
  $expected.Add([ordered]@{ select = [ordered]@{ TopPlan = 'Pro' } }); $values += , @('TopPlan', 'Pro')
  $expected.Add([ordered]@{ fill = [ordered]@{ TopPass = '$env:APP_PASSWORD' } })
  $group = {
    param($p, $name, $check)
    $expected.Add([ordered]@{ click = "$p >> role:button[name=`"Save card`"]" })
    $expected.Add([ordered]@{ fill = [ordered]@{ "$p >> role:textbox[name=`"Card name`"]" = $name } })
    $expected.Add([ordered]@{ select = [ordered]@{ "$p >> role:combobox[name=`"Card plan`"]" = 'Pro' } })
    $expected.Add([ordered]@{ fill = [ordered]@{ "$p >> role:textbox[name=`"Card password`"]" = '$env:APP_PASSWORD' } })
    if ($check) { $script:values += , @("$p >> role:textbox[name=`"Card name`"]", $name); $script:values += , @("$p >> role:combobox[name=`"Card plan`"]", 'Pro') }
  }
  & $group 'frame:#same' 'Same Ana' $true
  & $group 'frame:#site' 'Site Ana' $true
  & $group 'frame:#apart' 'Apart Ana' $false     # its document is replaced later: the last text is checked
  & $group 'frame:#nest' 'Nest Ana' $true
  & $group 'frame:#nest >> frame:#deep' 'Deep Ana' $true
  $expected.Add([ordered]@{ click = 'AddFrames' })
  & $group 'frame:#late' 'Late Ana' $true
  & $group 'frame:#later' 'Later Ana' $true
  $expected.Add([ordered]@{ click = 'Renew' })
  & $group 'frame:#apart' 'Again Ana' $true
  $expected.Add([ordered]@{ click = 'Done' })
  $got = @($script.steps | Select-Object -Skip 1)
  for ($i = 0; $i -lt [Math]::Max($got.Count, $expected.Count); $i++) {
    $g = if ($i -lt $got.Count) { & $json $got[$i] } else { '(none)' }
    $e = if ($i -lt $expected.Count) { & $json $expected[$i] } else { '(none)' }
    Require ($g -eq $e) "recorded step $($i + 1) is $g, expected $e`nstderr: $(Get-Content $err -Raw)"
  }
  Write-Host "ok   browser record: $($got.Count) steps recorded in the page and in iframes (same origin, same site, another site, nested, added later, replaced)"

  # The script replays, and what was typed and chosen is in the right frame afterwards.
  $env:APP_PASSWORD = 'replay-only'
  $run = (& $Oml browser run $out --no-session 2>&1) -join "`n"
  Require ($LASTEXITCODE -eq 0) "oml browser run of the recorded script failed: $run"
  $verify =Join-Path $Tmp 'verify.json'
  $all = [System.Collections.Generic.List[object]]::new()
  foreach ($s in $script.steps) { $all.Add($s) }
  foreach ($v in $values) { $all.Add([ordered]@{ expect = [ordered]@{ value = [ordered]@{ $v[0] = $v[1] } } }) }
  [ordered]@{ baseUrl = $script.baseUrl; steps = $all } | ConvertTo-Json -Depth 12 | Set-Content $verify
  $run = (& $Oml browser run $verify --no-session 2>&1) -join "`n"
  Require ($LASTEXITCODE -eq 0) "the recorded script, checked for the values it typed, failed: $run"
  Write-Host 'ok   browser record: the script replays and every text and choice landed in its own frame'
}
catch { Write-Host $_.ScriptStackTrace; throw }
finally {
  $env:TEMP = $saved.TEMP; $env:TMP = $saved.TMP
  $env:OML_TEST_HIDDEN_DESKTOP = $saved.Hidden; $env:OML_LOG = $saved.Log; $env:APP_PASSWORD = $saved.Password
  if ($process -and -not $process.HasExited) { $process.Kill($true) }
  if ($servers) { try { Invoke-WebRequest "${o1}__quit" -TimeoutSec 3 | Out-Null } catch { }; Stop-Job $servers -ErrorAction SilentlyContinue; Remove-Job $servers -Force -ErrorAction SilentlyContinue }
  Remove-TestWorkFolder $Tmp
}
