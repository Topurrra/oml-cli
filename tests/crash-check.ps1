# An oml process that hits an unhandled exception reports it the oml way and ends, and never starts Service Studio's crash
# handler (src/CrashGuard.cs): Service Studio's own handler lives in ServiceStudio.Presenter.dll and starts
# "ServiceStudio.exe -recoverCrash ..." (a window on the person's desktop, and a crash report to OutSystems).
# `oml crash-test` (hidden, Core side: Service Studio's assemblies are loaded) makes a module with `oml new` in a temporary
# folder, loads it, then throws on a background thread. Checked: exit code 1, one JSON line with the message and the type on
# stderr, and no ServiceStudio.exe with -recoverCrash (or any child of the oml process) started within 10 seconds.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'crash'
try {
function Assert($Condition, $Message) { if (!$Condition) { throw $Message } }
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
Assert ($r.Code -eq 1) "crash-test exit code $($r.Code), expected 1"
$lines = @($r.Err -split "`r?`n" | Where-Object { $_.Trim() })
Assert ($lines.Count -eq 1) "stderr has $($lines.Count) lines, expected one JSON line: $($r.Err)"
$e = $lines[0] | ConvertFrom-Json
Assert ($e.error -like '*unhandled exception on a background thread*') "the error message is missing: $($lines[0])"
Assert ($e.type -eq 'System.InvalidOperationException') "the error type is '$($e.type)', expected System.InvalidOperationException"
Assert ($r.Out -notmatch 'did not end the process') 'the process was still running after the unhandled exception'
Write-Host 'ok   an unhandled exception on a background thread: one JSON line (message, type) on stderr, exit code 1, no Service Studio started'

# The guard is the first subscriber (it runs before anything Service Studio subscribes, and ends the process).
$h = (& $Oml crash-test --handlers | Select-Object -Last 1 | ConvertFrom-Json).handlers
Assert ($h.Count -ge 1 -and $h[0] -like 'UnhandledException: OmlCli.CrashGuard::*') "CrashGuard is not the first UnhandledException subscriber: $($h -join ', ')"
Write-Host 'ok   CrashGuard is the first subscriber of the unhandled exception event'
} finally { Remove-TestWorkFolder $Tmp }
