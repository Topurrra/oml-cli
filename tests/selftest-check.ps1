# Checks the first model command on a Service Studio build that is not recorded as checked yet: the automatic
# self-test runs once and ends (1.2.0 to 1.3.0 started it again inside itself, without end), and a self-test
# that does not finish in time stops with exit 2 and a clear error (oml dashboard reports it and keeps serving).
# It runs with its own LOCALAPPDATA (a scratch folder), so its self-test record is oml-cli\selftest-passed.txt there and the
# machine's record in the real %LOCALAPPDATA%\oml-cli is only read, to assert it is unchanged; it runs in the alone lane because
# the self-test is long and CPU heavy.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'selftest'
try {
function Assert($Condition, $Message) { if (!$Condition) { throw $Message } }
$machine = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'oml-cli\selftest-passed.txt'
$build = (& $Oml version | ConvertFrom-Json).serviceStudio
$machineBefore = if (Test-Path -LiteralPath $machine) { [IO.File]::ReadAllText($machine) } else { $null }
# The record is oml-cli\selftest-passed.txt of a scratch LOCALAPPDATA; the real one is never written.
$localSaved = $env:LOCALAPPDATA
$env:LOCALAPPDATA = Join-Path $Tmp 'localappdata'
$record = Join-Path $env:LOCALAPPDATA 'oml-cli\selftest-passed.txt'

function Forget-Build {
    if (Test-Path -LiteralPath $record) { [IO.File]::WriteAllLines($record, [string[]]@([IO.File]::ReadAllLines($record) | Where-Object { $_ -ne $build })) }
}
function Recorded { (Test-Path -LiteralPath $record) -and ([IO.File]::ReadAllLines($record) -contains $build) }
# Runs oml with a time limit; a process still running at the limit is killed and counts as a failure.
function Invoke-Limited([string[]]$Arguments, [int]$Seconds) {
    $out = Join-Path $Tmp ('selftest-out-' + [guid]::NewGuid().ToString('N') + '.txt')
    $p = Start-Process $Oml -ArgumentList ($Arguments | ForEach-Object { '"' + $_ + '"' }) -RedirectStandardOutput $out -RedirectStandardError "$out.err" -PassThru -NoNewWindow -WorkingDirectory $Tmp
    if (!$p.WaitForExit($Seconds * 1000)) { Stop-Process -Id $p.Id -Force; throw "oml $($Arguments -join ' ') did not end in $Seconds s" }
    [pscustomobject]@{ Code = $p.ExitCode; Text = [IO.File]::ReadAllText($out) }
}

try {
    # 1. An unrecorded build: the self-test runs once, passes, records the build, and the command goes on.
    Forget-Build
    $first = Join-Path $Tmp 'selftest-first.oml'
    $run = Invoke-Limited @('new', $first, '--name', 'SelfTestFirst') 300
    Assert ($run.Code -eq 0) "oml new on an unrecorded build: exit $($run.Code): $($run.Text)"
    Assert (Test-Path -LiteralPath $first) 'oml new on an unrecorded build did not write the module'
    Assert (Recorded) "the self-test did not record Service Studio $build in its record ($record)"
    Write-Host 'ok   first model command on an unrecorded build runs the self-test once'

    # 2. A self-test over its time limit stops the process with exit 2 and an error, not a hang.
    Forget-Build
    $late = Join-Path $Tmp 'selftest-late.oml'
    $run = Invoke-Limited @('new', $late, '--name', 'SelfTestLate', '--selftest-limit', '1') 120
    Assert ($run.Code -eq 2) "self-test over its limit: exit $($run.Code), expected 2: $($run.Text)"
    Assert ((($run.Text | ConvertFrom-Json).error) -match 'did not finish in 1 s') "self-test over its limit: no clear error: $($run.Text)"
    Assert (!(Test-Path -LiteralPath $late)) 'self-test over its limit: the command still wrote its module'
    Assert (!(Recorded)) 'self-test over its limit: the build was recorded as checked'
    Write-Host 'ok   a self-test over its time limit stops with exit 2'
    # 3. In oml dashboard the same limit must not end the server: the command fails with the error, later commands are
    #    refused with it, and the dashboard keeps serving.
    Forget-Build
    $out = Join-Path $Tmp 'selftest-dashboard.txt'
    $dash = Start-Process -FilePath $Oml -ArgumentList 'dashboard', '--no-open', '--selftest-limit', '1' -WorkingDirectory $Tmp -RedirectStandardOutput $out -RedirectStandardError "$out.err" -PassThru -WindowStyle Hidden
    try {
        $address = $null
        for ($i = 0; $i -lt 100 -and -not $address; $i++) {
            Start-Sleep -Milliseconds 200
            if (Test-Path $out) { $line = Get-Content $out -TotalCount 1 -ErrorAction SilentlyContinue; if ($line) { $address = [uri]($line | ConvertFrom-Json).url } }
            Assert (-not $dash.HasExited) "oml dashboard ended early: $(Get-Content "$out.err" -Raw -ErrorAction SilentlyContinue)"
        }
        Assert $address 'oml dashboard printed no address'
        $api = "http://127.0.0.1:$($address.Port)/api"
        $headers = @{ 'X-Oml-Key' = [Web.HttpUtility]::ParseQueryString($address.Query)['key'] }
        $body = @{ path = $first } | ConvertTo-Json -Compress
        $inspect = Invoke-RestMethod "$api/inspect" -Method Post -Headers $headers -ContentType 'application/json' -Body $body -TimeoutSec 120
        Assert ($inspect.code -eq 2 -and $inspect.output.error -match 'did not finish in 1 s' -and $inspect.output.error -match 'restart oml dashboard') "dashboard inspect past the limit: $($inspect | ConvertTo-Json -Depth 5 -Compress)"
        Assert (-not $dash.HasExited) 'the self-test limit ended oml dashboard'
        $again = Invoke-RestMethod "$api/inspect" -Method Post -Headers $headers -ContentType 'application/json' -Body $body -TimeoutSec 60
        Assert ($again.code -eq 2 -and $again.output.error -match 'did not finish in 1 s') "a later dashboard command was not refused: $($again | ConvertTo-Json -Depth 5 -Compress)"
        $doctor = Invoke-RestMethod "$api/doctor" -Headers $headers -TimeoutSec 60
        Assert ($doctor.code -eq 2 -and $doctor.output.error -match 'did not finish in 1 s') "a launcher command (doctor) was not refused: $($doctor | ConvertTo-Json -Depth 5 -Compress)"
        Assert ((Invoke-WebRequest "$api/info" -Headers $headers -UseBasicParsing -TimeoutSec 30).StatusCode -eq 200) 'the dashboard stopped serving'
        Write-Host 'ok   a self-test over its time limit in oml dashboard fails the command and the dashboard keeps serving'
    }
    finally { if (-not $dash.HasExited) { Stop-Process -Id $dash.Id -Force } }

    # 4. The self-test checks oml's engine, so it runs on defaults: neither a project's settings (deletes and data deletion
    #    on, each work style), nor the variables that carry a setting, nor the working folder change it. It failed once
    #    on "events: delete of an existing event not refused" when autoApprove.deletes was on. Its own record is kept.
    function Invoke-SelfTestIn([string]$Folder, [hashtable]$Vars = @{}) {
        $saved = @{}; foreach ($k in $Vars.Keys) { $saved[$k] = [Environment]::GetEnvironmentVariable($k); [Environment]::SetEnvironmentVariable($k, [string]$Vars[$k]) }
        Push-Location -LiteralPath $Folder
        try {
            $text = & $Oml doctor --selftest --json 2>$null
            $code = $LASTEXITCODE
            $report = ($text -join "`n") | ConvertFrom-Json
            $check = $report.checks | Where-Object { $_.name -eq 'selfTest' }
            Assert ($code -eq 0 -and $check.status -eq 'ok') "self-test in $Folder ($(($Vars.Keys | Sort-Object) -join ',')): exit $code, $($check.status): $($check.detail)"
        }
        finally { Pop-Location; foreach ($k in $saved.Keys) { [Environment]::SetEnvironmentVariable($k, $saved[$k]) } }
    }
    $loose = New-Item -ItemType Directory -Force (Join-Path $Tmp 'selftest-loose')
    New-Item -ItemType Directory -Force (Join-Path $loose '.oml') | Out-Null
    Set-TestConfig $loose @{ 'autoApprove.deletes' = $true; 'autoApprove.dataDeletion' = $true; 'autoApprove.install' = $true; 'apply.autoLayout' = $false; 'author' = 'Someone' }
    Invoke-SelfTestIn $loose
    foreach ($preset in 'careful', 'solo', 'devfast', 'readonly') {
        $folder = New-Item -ItemType Directory -Force (Join-Path $Tmp "selftest-$preset")
        Set-TestConfig "$folder"   # its own project: the preset is written here, not into the run config above
        $null = Invoke-OmlAsPerson $Oml @('config', 'preset', $preset, '--dir', "$folder")   # solo and devfast lower an approval: a person's act
        Assert (Test-Path -LiteralPath (Join-Path $folder '.oml\oml-config.json')) "oml config preset $preset wrote no profile"
        Push-Location -LiteralPath $folder
        try { $null = & $Oml config set performance.warm off; $null = & $Oml config set usage.log off } finally { Pop-Location }
        Invoke-SelfTestIn $folder
    }
    Invoke-SelfTestIn $Tmp   # a folder with no project
    # The settings that change what oml does, written in a project config (install and studio off, strict expressions, no auto layout, the two approvals on).
    $strict = New-Item -ItemType Directory -Force (Join-Path $Tmp 'selftest-strict')
    Set-TestConfig $strict @{ 'author' = 'Someone Else'; 'apply.autoLayout' = $false; 'autoApprove.deletes' = $true; 'autoApprove.dataDeletion' = $true; 'commands.install' = $false; 'commands.studio' = $false; 'apply.strictExpressions' = $true }
    Invoke-SelfTestIn $strict
    # The removed variables, set by hand, are ignored: the self-test passes the same.
    Invoke-SelfTestIn $loose @{ OML_AUTHOR = 'Someone Else'; OML_FLOW_LAYOUT = 'keep'; OML_AUTO_APPROVE_DELETES = '1'; OML_AUTO_APPROVE_DATA = '1'; OML_COMMANDS_OFF = 'install,studio'; OML_EXPR_STRICT = '1' }
    Write-Host 'ok   the self-test passes in a project with deletes and data deletion on, with each work style, with no project, with the behavior settings in the config, and with removed variables set (ignored)'
}
finally {
    if (Test-Path -LiteralPath $record) { Remove-Item -LiteralPath $record }
}
# oml doctor reads the record of the unit's LOCALAPPDATA: without the build in it the self-test is a warning, with it ok.
function SelfTestStatus { ((& $Oml doctor | ConvertFrom-Json).checks | Where-Object { $_.name -eq 'selfTest' }).status }
$own = SelfTestStatus
Assert ($own -eq 'warn') "oml doctor with an empty self-test record: selfTest $own, expected warn"
New-Item -ItemType Directory -Force (Split-Path $record) | Out-Null
[IO.File]::WriteAllLines($record, [string[]]@($build))
$normal = SelfTestStatus
Assert ($normal -eq 'ok') "oml doctor with $build in the record: selfTest $normal, expected ok"
# The machine's own record (the known folder, which a redirected LOCALAPPDATA does not move) was only read.
$machineAfter = if (Test-Path -LiteralPath $machine) { [IO.File]::ReadAllText($machine) } else { $null }
Assert ($machineBefore -ceq $machineAfter) "the machine's self-test record ($machine) changed during the check"
Write-Host 'ok   the check used its own self-test record in oml-cli of its LOCALAPPDATA; oml doctor reads it (warn when empty, ok with the build); the machine record is untouched'
} finally { $env:LOCALAPPDATA = $localSaved; Remove-TestWorkFolder $Tmp }
