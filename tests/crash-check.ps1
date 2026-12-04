# An oml process that hits an unhandled exception reports it the oml way and ends, and never starts Service Studio's crash
# handler (src/CrashGuard.cs): Service Studio's own handler lives in ServiceStudio.Presenter.dll and starts
# "ServiceStudio.exe -recoverCrash ..." (a window on the person's desktop, and a crash report to OutSystems).
# `oml crash-test` (hidden, Core side: Service Studio's assemblies are loaded) makes a module with `oml new` in a temporary
# folder, loads it, then throws on a background thread. Checked: exit code 4 (oml's crash code; 1 is findings, 2 usage), one
# JSON line with the message and the type on stderr, and no ServiceStudio.exe with -recoverCrash (or any child of the oml process) started within 10 seconds.
# Then the other crash paths, all exit code 4: the command's own thread (Program.Guard, crash-test --main) and a crashed
# oml batch step (crash-test --step); and Service Studio's refusal of a system module, which is no crash: exit code 2 with
# its own next step (--main-system, --step-system, and inspect of Templates.dat when this Service Studio ships it).
# Bug-type exceptions are crashes too (CliUsage.PathProblem): ArgumentOutOfRangeException exits 4 on the command thread and in
# a batch step (--main-range, --step-range), an exact ArgumentException (a bad path) stays 2 (--main-path); a crash inside
# the guard of oml app, oml extension and template creation exits 4 (--app) while oml's own refusal there stays a failed
# item, 1 (--app-item); and when Environment.Exit hangs, the watchdog still ends the process with 4 (--hang-exit).
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'crash'
try {
function Assert($Condition, $Message) { if (!$Condition) { throw $Message } }
# The last JSON line of a command's output, or $null when it printed none.
function Last-Json([string]$Text) { $line = @($Text -split "`r?`n" | Where-Object { $_.TrimStart().StartsWith('{') }) | Select-Object -Last 1; if ($line) { $line | ConvertFrom-Json } }
function Studio-Processes { @(Get-CimInstance Win32_Process -Filter "Name='ServiceStudio.exe' or Name='CrashHandler.exe'" -ErrorAction SilentlyContinue) }

function Invoke-Crash([string[]]$Arguments) {
    $before = @(Studio-Processes | ForEach-Object ProcessId)
    $out = Join-Path $Tmp ('crash-out-' + [guid]::NewGuid().ToString('N') + '.txt')
    $p = Start-Process $Oml -ArgumentList $Arguments -RedirectStandardOutput $out -RedirectStandardError "$out.err" -PassThru -NoNewWindow -WorkingDirectory $Tmp
    $null = $p.Handle
    $started = @{}
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $endedAt = $null
    # Watch until 10 s after the oml process ended (it may be a child of a process that is already gone, so any new one counts).
    while ($true) {
        foreach ($s in (Studio-Processes)) {
            if ($before -notcontains $s.ProcessId -and ($s.CommandLine -match 'recoverCrash' -or $s.ParentProcessId -eq $p.Id)) { $started[$s.ProcessId] = $s }
        }
        if ($p.HasExited -and $null -eq $endedAt) { $endedAt = $watch.Elapsed }
        if ($null -ne $endedAt -and ($watch.Elapsed - $endedAt).TotalSeconds -ge 10) { break }
        if ($null -eq $endedAt -and $watch.Elapsed.TotalSeconds -ge 90) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; throw "oml $($Arguments -join ' ') did not end in 90 s" }
        Start-Sleep -Milliseconds 100
    }
    # Clean up anything this run started (only processes matched above, never another Service Studio).
    foreach ($id in $started.Keys) { Stop-Process -Id $id -Force -ErrorAction SilentlyContinue }
    [pscustomobject]@{ Code = $p.ExitCode; Out = [IO.File]::ReadAllText($out); Err = [IO.File]::ReadAllText("$out.err"); Started = @($started.Values | ForEach-Object { "$($_.ProcessId): $($_.CommandLine)" }) }
}

# The crash itself, with Service Studio's assemblies loaded.
$r = Invoke-Crash @('crash-test')
Assert ($r.Started.Count -eq 0) "an unhandled exception started Service Studio: $($r.Started -join '; ')"
Assert ($r.Code -ne 0) "crash-test ended with exit code 0 after an unhandled exception"
Assert ($r.Code -ne 1 -and $r.Code -ne 2) "crash-test exit code $($r.Code): a crash must not read as findings (1) or a usage error (2)"
Assert ($r.Code -eq 4) "crash-test exit code $($r.Code), expected 4 (CrashGuard.ExitCode)"
$lines = @($r.Err -split "`r?`n" | Where-Object { $_.Trim() })
Assert ($lines.Count -eq 1) "stderr has $($lines.Count) lines, expected one JSON line: $($r.Err)"
$e = $lines[0] | ConvertFrom-Json
Assert ($e.error -like '*unhandled exception on a background thread*') "the error message is missing: $($lines[0])"
Assert ($e.type -eq 'System.InvalidOperationException') "the error type is '$($e.type)', expected System.InvalidOperationException"
Assert ($r.Out -notmatch 'did not end the process') 'the process was still running after the unhandled exception'
Write-Host 'ok   an unhandled exception on a background thread: one JSON line (message, type) on stderr, exit code 4 (not 1 or 2), no Service Studio started'

# The command's own thread: the launcher's guard (Program.Guard) reports it as one JSON error with the bug hint, exit code 4
# (it was 1, so a crash in check --diff or studio check read as findings).
$r = Invoke-Crash @('crash-test', '--main')
Assert ($r.Started.Count -eq 0) "a crash on the command thread started Service Studio: $($r.Started -join '; ')"
Assert ($r.Code -eq 4) "crash-test --main exit code $($r.Code), expected 4 (a crash on the command thread must not read as findings, 1)"
$e = Last-Json $r.Out
Assert ($null -ne $e -and $e.error -like '*unhandled exception on the command thread*' -and $e.hint -like '*bug in oml*') "crash-test --main output: $($r.Out) $($r.Err)"
Write-Host 'ok   an unhandled exception on the command thread: one JSON error with the bug hint, exit code 4'
# Service Studio's refusal of a system module is a known limit, not a crash: its own hint (what to do instead), exit code 2.
$out = & $Oml crash-test --main-system 2>&1 | Out-String; $code = $LASTEXITCODE
$e = Last-Json $out
Assert ($code -eq 2 -and $e.error -like 'System modules cannot be loaded*' -and $e.hint -like '*OutSystems system module*' -and $e.hint -like '*--only references*' -and $e.hint -notlike '*Report the command*') "a system module refusal: exit $code, $out"
Write-Host 'ok   a system module Service Studio will not load: its own message and next step, exit code 2, not the crash hint'
# A crashed oml batch step: exit code 4 with the bug hint (it was 2, a usage error); the system-module refusal is 2 there too.
$s = Last-Json (& $Oml crash-test --step 2>&1 | Out-String)
$o = if ($s) { $s.output | ConvertFrom-Json }
Assert ($null -ne $o -and $s.exitCode -eq 4 -and $o.error -like '*a batch step that throws*' -and $o.hint -like '*bug in oml*') "a crashed batch step: $($s | ConvertTo-Json -Compress)"
$s = Last-Json (& $Oml crash-test --step-system 2>&1 | Out-String)
$o = if ($s) { $s.output | ConvertFrom-Json }
Assert ($null -ne $o -and $s.exitCode -eq 2 -and $o.hint -like '*OutSystems system module*') "a batch step on a system module: $($s | ConvertTo-Json -Compress)"
Write-Host 'ok   oml batch: a crashed step exits 4 with the bug hint; a system module step exits 2 with its own hint'
# An index or null bug (ArgumentOutOfRangeException, a subclass of ArgumentException) is a crash, never "check the path" (2).
$out = & $Oml crash-test --main-range 2>&1 | Out-String; $code = $LASTEXITCODE
$e = Last-Json $out
Assert ($code -eq 4 -and $e.hint -like '*bug in oml*' -and $e.hint -notlike '*Check the path*') "an ArgumentOutOfRangeException on the command thread: exit $code, $out"
$s = Last-Json (& $Oml crash-test --step-range 2>&1 | Out-String)
$o = if ($s) { $s.output | ConvertFrom-Json }
Assert ($null -ne $o -and $s.exitCode -eq 4 -and $o.hint -like '*bug in oml*') "a batch step with an ArgumentOutOfRangeException: $($s | ConvertTo-Json -Compress)"
# A bad path (an ArgumentException of exactly that type, as Path and File throw it) is still the person's to fix: 2.
$out = & $Oml crash-test --main-path 2>&1 | Out-String; $code = $LASTEXITCODE
$e = Last-Json $out
Assert ($code -eq 2 -and $e.hint -like '*Check the path*') "an ArgumentException (a bad path): exit $code, $out"
Write-Host 'ok   an ArgumentOutOfRangeException exits 4 (command thread and batch step); a plain ArgumentException (a bad path) exits 2'
# oml app, oml extension and template creation (Packages.Guard): a crash there exits 4 with the bug hint, not a failed item.
$out = & $Oml crash-test --app 2>&1 | Out-String; $code = $LASTEXITCODE
$e = Last-Json $out
Assert ($code -eq 4 -and $e.hint -like '*bug in oml*' -and $out -notmatch '"saved"\s*:\s*false') "a crash inside oml app's guard: exit $code, $out"
$out = & $Oml crash-test --app-item 2>&1 | Out-String; $code = $LASTEXITCODE
$e = Last-Json $out
Assert ($code -eq 1 -and $e.saved -eq $false -and "$($e.problems)" -like '*package refused*') "oml's own refusal inside oml app's guard: exit $code, $out"
Write-Host 'ok   oml app guard: a crash exits 4 with the bug hint; a refused item is still {saved: false, problems}, exit 1'
# oml font and oml image follow the same rule in their catch-alls (they gave 2 for everything): a crash is 4 with the bug
# hint, while a broken input stays the person's, 2 (a failed item in a batch, 1). A font whose table offset does not fit an
# int threw OverflowException, which that rule would call a crash: it is a broken font. (ImageAssets.ExitCode and the batch
# publish's codes are checked in the self-test, PublishOrderSelfTest; no command makes the font code crash on purpose.)
$fontDir = Join-Path $Tmp 'font-overflow'; New-Item -ItemType Directory $fontDir | Out-Null
$badFont = Join-Path $fontDir 'overflow.ttf'
# sfnt 1.0 with one table record: 'head', checksum 0, offset 0xFFFFFFF0, length 54.
[IO.File]::WriteAllBytes($badFont, [byte[]](0,1,0,0, 0,1, 0,16, 0,0, 0,0, 0x68,0x65,0x61,0x64, 0,0,0,0, 0xFF,0xFF,0xFF,0xF0, 0,0,0,0x36))
$out = & $Oml font woff2 $badFont (Join-Path $Tmp 'overflow.woff2') 2>&1 | Out-String; $code = $LASTEXITCODE
$e = Last-Json $out
Assert ($code -eq 2 -and $e.error -like '*offset or length is out of range*' -and "$($e.hint)" -notlike '*bug in oml*') "font woff2 of a font with an offset past an int: exit $code, $out"
$out = & $Oml font batch $fontDir --out (Join-Path $Tmp 'font-out') 2>&1 | Out-String; $code = $LASTEXITCODE
$e = Last-Json $out
Assert ($code -eq 1 -and $e.failed -eq 1 -and @($e.results)[0].error -like '*out of range*' -and $out -notmatch 'bug in oml') "font batch with that font: exit $code, $out"
Write-Host 'ok   oml font: a broken font (a table offset past an int) is exit 2 (a failed batch item, 1), never the crash code'
# Environment.Exit that hangs (a ProcessExit handler that never returns): the watchdog ends the process after 5 s with 4.
$r = Invoke-Crash @('crash-test', '--hang-exit')
Assert ($r.Started.Count -eq 0) "crash-test --hang-exit started Service Studio: $($r.Started -join '; ')"
Assert ($r.Code -eq 4) "crash-test --hang-exit exit code $($r.Code), expected 4 from the watchdog (Process.Kill gave -1)"
Assert (@($r.Err -split "`r?`n" | Where-Object { $_.Trim() }).Count -eq 1 -and $r.Err -like '*unhandled exception on a background thread*') "crash-test --hang-exit stderr: $($r.Err)"
Write-Host 'ok   a crash whose Environment.Exit hangs still ends with exit code 4 (the watchdog)'
# The real refusal, when this Service Studio ships Templates.dat (a protected system module): read only, never changed.
$ssDir = if ($env:OML_SERVICE_STUDIO) { $env:OML_SERVICE_STUDIO } else { Join-Path ${env:ProgramFiles} 'OutSystems\Service Studio 11\Service Studio' }
$templates = Join-Path $ssDir 'Templates.dat'
if (Test-Path -LiteralPath $templates) {
  $out = & $Oml inspect $templates 2>&1 | Out-String; $code = $LASTEXITCODE
  if ($out -match 'System modules cannot be loaded') {
    Assert ($code -eq 2 -and $out -match 'OutSystems system module' -and $out -notmatch 'Report the command') "inspect Templates.dat: exit $code, $out"
    Write-Host 'ok   inspect of Templates.dat: the system module message and next step, exit code 2'
  } else { Write-Host "skip inspect of Templates.dat: this Service Studio does not refuse it as a system module (exit $code)" }
} else { Write-Host "skip inspect of Templates.dat: not found in $ssDir" }
# The exit codes people and agents read name 4 as a crash: oml --help, help --all and commands.md.
$help = (& $Oml --help 2>&1 | Out-String) + (& $Oml help --all 2>&1 | Out-String)
$reference = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '..\skill\reference\commands.md')
Assert ($help -match '4 oml crashed \(a bug\)' -and $reference -match '4 oml crashed \(a bug\)') 'oml --help, help --all or commands.md does not name exit code 4 (a crash)'
# A warm worker lost in the middle of a command is a crash too (WarmPool): commands.md says exit 4, never 1.
Assert ($reference -match 'reported as a crash \(exit 4' -and $reference -notmatch 'crash \(exit 1') 'commands.md (warm workers) does not say a lost worker exits 4'
Write-Host 'ok   oml --help, help --all and commands.md name exit code 4 as a crash (also a lost warm worker)'

# The guard is the first subscriber (it runs before anything Service Studio subscribes, and ends the process).
$h = (& $Oml crash-test --handlers | Select-Object -Last 1 | ConvertFrom-Json).handlers
Assert ($h.Count -ge 1 -and $h[0] -like 'UnhandledException: OmlCli.CrashGuard::*') "CrashGuard is not the first UnhandledException subscriber: $($h -join ', ')"
Write-Host 'ok   CrashGuard is the first subscriber of the unhandled exception event'
} finally { Remove-TestWorkFolder $Tmp }
