# Checks `oml doctor`: the JSON shape, the checks that must pass on a working machine, the failure and warning cases,
# Run from the repo root after a build.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'))
. (Join-Path $PSScriptRoot 'lib.ps1')
$ErrorActionPreference = 'Stop'
$names = @('ProgramFiles','ProgramW6432','ProgramFiles(x86)','OML_AUTHOR','LOCALAPPDATA')
$saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$errFile = Join-Path ([IO.Path]::GetTempPath()) ('doctor-err-' + [guid]::NewGuid().ToString('N') + '.txt')
# oml's state is in oml-cli under LOCALAPPDATA: every scenario runs with a scratch LOCALAPPDATA of this check. The base one holds no
# studio-canary.json (so the studioCanary line, only written when there is a record, stays out) and no maps (so the map line stays out),
# but a self-test record with the installed Service Studio build, written below, so selfTest is ok without another check's record.
$scratchRoot = Join-Path ([IO.Path]::GetTempPath()) ('doctor-check-' + [guid]::NewGuid().ToString('N'))
$baseLocal = Join-Path $scratchRoot 'local'
New-Item -ItemType Directory -Force (Join-Path $baseLocal 'oml-cli') | Out-Null
function Assert($Condition, $Message) { if (!$Condition) { throw $Message } }
function Set-Env([hashtable]$Values) {
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $null) }
    # A scratch LOCALAPPDATA: no Service Studio Settings.xml either, so the studioSettings line (tests/studio-timeouts-check.ps1) stays out.
    [Environment]::SetEnvironmentVariable('LOCALAPPDATA', $baseLocal)
    foreach ($key in $Values.Keys) { [Environment]::SetEnvironmentVariable($key, [string]$Values[$key]) }
}
function Invoke-Doctor([string[]]$Arguments) {
    $stdout = & $Oml doctor @Arguments 2> $errFile
    $code = $LASTEXITCODE
    [pscustomobject]@{
        Code = $code
        Text = ($stdout -join "`n")
        Error = $(if (Test-Path -LiteralPath $errFile) { [IO.File]::ReadAllText($errFile) } else { '' })
    }
}
function Get-Check($Report, [string]$Name) { $Report.checks | Where-Object { $_.name -eq $Name } }
try {
    # 1. Working machine: the JSON shape, the three core checks, and an exit code that agrees with ok.
    Set-Env @{}
    # The self-test record of this check's own LOCALAPPDATA: the installed build, as oml version names it.
    $build = (& $Oml version | ConvertFrom-Json).serviceStudio
    Assert ([bool]$build) 'oml version names no Service Studio build'
    [IO.File]::WriteAllLines((Join-Path $baseLocal 'oml-cli\selftest-passed.txt'), [string[]]@($build))
    $run = Invoke-Doctor @()
    $report = $run.Text | ConvertFrom-Json
    # studioApproval follows studioMcp only when Service Studio's MCP server answers on this machine.
    $mcpOk = @($report.checks | Where-Object { $_.name -eq 'studioMcp' -and $_.status -eq 'ok' }).Count -gt 0
    $expected = if ($mcpOk) { 'serviceStudio,dotnet,model,selfTest,studioMcp,studioApproval,browser,path' } else { 'serviceStudio,dotnet,model,selfTest,studioMcp,browser,path' }
    $checkCount = $expected.Split(',').Count
    Assert ($report.checks.Count -eq $checkCount) "expected $checkCount checks, got $($report.checks.Count)"
    Assert ((@($report.checks | ForEach-Object { $_.name }) -join ',') -eq $expected) "check names or order differ: $(@($report.checks | ForEach-Object { $_.name }) -join ',')"
    foreach ($check in $report.checks) {
        Assert ($check.status -in 'ok','warn','fail','skip') "$($check.name) has status '$($check.status)'"
        Assert ([bool]$check.detail) "$($check.name) has no detail"
        if ($check.status -in 'warn','fail') { Assert ([bool]$check.fix) "$($check.name) is $($check.status) without a fix" }
    }
    Assert ($report.ok -is [bool]) 'ok is not a boolean'
    Assert ($run.Code -eq $(if ($report.ok) { 0 } else { 1 })) "exit code $($run.Code) does not match ok=$($report.ok)"
    foreach ($name in 'serviceStudio','dotnet','model') { Assert ((Get-Check $report $name).status -eq 'ok') "$name is not ok on this machine" }
    Assert ((Get-Check $report 'selfTest').status -eq 'ok') "selfTest is not ok with $build in the record of this check: $((Get-Check $report 'selfTest').detail)"
    Assert ($report.ok) 'doctor reports a failure on this machine'
    Write-Host 'ok   doctor JSON shape and core checks'

    # 1b. A record of the last Service Studio oml studio checked that found a tool off: one more line, a warning with its fix; a record of
    # an older build than the installed one warns too. Without a problem the line is absent (case 1).
    $canaryFile = Join-Path $baseLocal 'oml-cli\studio-canary.json'
    try {
        Set-Env @{}
        @{ schema = 1; serviceStudio = '11.55.99.1'; installed = $null; checkedAt = '2026-12-01 10:00'; off = @('layoutFlows'); missing = @() } | ConvertTo-Json | Set-Content -LiteralPath $canaryFile
        $r = (Invoke-Doctor @()).Text | ConvertFrom-Json
        $w = Get-Check $r 'studioCanary'
        Assert ($r.checks.Count -eq $checkCount + 1 -and $w.status -eq 'warn' -and $w.detail -match 'layoutFlows' -and $w.fix -match 'oml studio status') "canary record with a tool off: $($r.checks | ConvertTo-Json -Compress)"
        Assert ((@($r.checks | ForEach-Object { $_.name }) -join ',') -eq ($expected -replace 'studioMcp(,studioApproval)?', '$0,studioCanary')) 'the canary line comes after the MCP line'
        @{ schema = 1; serviceStudio = '11.55.99.1'; installed = '1.0.0.1'; checkedAt = '2026-12-01 10:00'; off = @(); missing = @() } | ConvertTo-Json | Set-Content -LiteralPath $canaryFile
        $r = (Invoke-Doctor @()).Text | ConvertFrom-Json
        $installedHere = (Get-Check $r 'serviceStudio').detail
        if ($installedHere -notmatch 'not found') {
            $w = Get-Check $r 'studioCanary'
            Assert ($w.status -eq 'warn' -and $w.detail -match 'Service Studio is .* now; oml studio last checked 1\.0\.0\.1') "canary record of another build: $($r.checks | ConvertTo-Json -Compress)"
        }
        Write-Host 'ok   doctor studioCanary: a tool off, another build; absent without a problem'
    } finally { Remove-Item -LiteralPath $canaryFile -ErrorAction SilentlyContinue }

    # 1c. A project whose map (.oml/map.json) holds a file read with an older map schema (a map of oml 2.2.2): a warning that names
    # the files and the rebuild; once every file has this oml's schema (5) the line is absent.
    $mapProject = Join-Path ([IO.Path]::GetTempPath()) ('doctor-map-' + [guid]::NewGuid().ToString('N'))
    try {
        $mapLocal = Join-Path $mapProject 'local'   # this scenario's LOCALAPPDATA: the map folder is oml-cli\maps in it
        $sources = Join-Path $mapLocal 'oml-cli\maps\shop\sources'
        New-Item -ItemType Directory -Force $sources, (Join-Path $mapProject 'proj\.oml') | Out-Null
        Set-TestConfig (Join-Path $mapProject 'proj') @{}
        '{"project":"shop"}' | Set-Content -LiteralPath (Join-Path $mapProject 'proj\.oml\map.json')
        '{"schema":"2","file":"C:/x/a.oap"}' | Set-Content -LiteralPath (Join-Path $sources 'a.json')
        '{"schema":"5","file":"C:/x/b.oap"}' | Set-Content -LiteralPath (Join-Path $sources 'b.json')
        Set-Env @{ LOCALAPPDATA = $mapLocal }
        $Oml = (Resolve-Path -LiteralPath $Oml).Path   # the runs below start in the project folder
        Push-Location (Join-Path $mapProject 'proj')
        try {
            $r = (Invoke-Doctor @()).Text | ConvertFrom-Json
            $m = Get-Check $r 'map'
            Assert ($m.status -eq 'warn' -and $m.detail -match "'shop' has 1 of 2 input file\(s\) read with map schema 2; this oml reads schema 5" -and $m.fix -match '^Run once: oml map build shop ' -and $m.fix -match 'same|this version') "older map schema: $($r.checks | ConvertTo-Json -Compress)"
            '{"schema":"5","file":"C:/x/a.oap"}' | Set-Content -LiteralPath (Join-Path $sources 'a.json')
            $r = (Invoke-Doctor @()).Text | ConvertFrom-Json
            Assert ($null -eq (Get-Check $r 'map')) "a current map still warns: $($r.checks | ConvertTo-Json -Compress)"
            # A file without a schema is not older, as for the map queries (MapCommand.OtherSchemaThan): map build always writes one.
            '{"file":"C:/x/a.oap"}' | Set-Content -LiteralPath (Join-Path $sources 'a.json')
            $r = (Invoke-Doctor @()).Text | ConvertFrom-Json
            Assert ($null -eq (Get-Check $r 'map')) "a file without a schema is called older: $($r.checks | ConvertTo-Json -Compress)"
            # doctor reads only "schema" and stops there (sources files can be several MB): what follows it is never parsed.
            '{"schema":"3","file":"C:/x/a.oap","facts":[ this is never read' | Set-Content -LiteralPath (Join-Path $sources 'a.json')
            $r = (Invoke-Doctor @()).Text | ConvertFrom-Json
            $m = Get-Check $r 'map'
            Assert ($m.status -eq 'warn' -and $m.detail -match "'shop' has 1 of 2 input file\(s\) read with map schema 3;") "doctor parsed past the schema of a sources file: $($r.checks | ConvertTo-Json -Compress)"
        } finally { Pop-Location }
        Write-Host 'ok   doctor map: an older map schema warns with oml map build <project>; absent when current or without a schema; only the schema is read'
    } finally { Set-Env @{}; Remove-Item -LiteralPath $mapProject -Recurse -Force -ErrorAction SilentlyContinue }

    # 2. --text: one line per check, fix lines indented under them.
    $lines = @((Invoke-Doctor @('--text')).Text -split "\r?\n" | Where-Object { $_.Trim() })
    Assert (@($lines | Where-Object { $_ -match '^\[' }).Count -eq $checkCount) '--text does not print one line per check'
    Assert (@($lines | Where-Object { $_ -notmatch '^\[' -and $_ -notmatch '^ {7}\S' }).Count -eq 0) '--text printed a line that is neither a check nor an indented fix'
    Write-Host 'ok   doctor --text lines'

    # 3. Missing Service Studio folder: serviceStudio fails with the fix, the command still answers, exit 1.
    $noPrograms = New-Item -ItemType Directory -Force -Path (Join-Path $scratchRoot 'no-program-files')
    Set-Env @{ 'ProgramFiles' = $noPrograms.FullName; 'ProgramW6432' = $noPrograms.FullName; 'ProgramFiles(x86)' = $noPrograms.FullName }
    $missing = Invoke-Doctor @()
    $r = $missing.Text | ConvertFrom-Json
    $sc = Get-Check $r 'serviceStudio'
    Assert ($missing.Code -eq 1 -and -not $r.ok) "missing Service Studio: exit $($missing.Code), ok $($r.ok)"
    Assert ($sc.status -eq 'fail' -and $sc.fix -match 'Install Service Studio 11' -and $sc.detail -match [regex]::Escape($noPrograms.FullName)) 'serviceStudio does not fail with the fix'
    Assert ((Get-Check $r 'model').status -eq 'skip') 'model should be skipped without Service Studio'
    Assert (-not $missing.Error.Contains('Unhandled')) 'doctor crashed'
    $textMissing = (Invoke-Doctor @('--text')).Text
    Assert ($textMissing -match '(?m)^\[fail\] Service Studio not found') 'the failure line is not in --text'
    Write-Host 'ok   missing Service Studio folder fails cleanly'

    # 5. Service Studio's MCP server not answering: a warning with the optional fix, not a failure.
    $port = (Start-OnFreePorts 'closed Studio MCP port' -Start { } -Ready { $true }).Port
    # The address comes from the project config (outsystems.mcpServer), read from the folder oml runs in.
    $mcpProject = New-Item -ItemType Directory -Force -Path (Join-Path $scratchRoot 'mcp-project')
    Set-TestConfig $mcpProject.FullName @{ 'outsystems.mcpServer' = "http://127.0.0.1:$port/mcp" }
    Set-Env @{}
    $Oml = (Resolve-Path -LiteralPath $Oml).Path
    Push-Location $mcpProject.FullName
    try { $r = (Invoke-Doctor @()).Text | ConvertFrom-Json } finally { Pop-Location }
    $mcp = Get-Check $r 'studioMcp'
    Assert ($mcp.status -eq 'warn' -and $mcp.fix -match 'Start MCP server') 'a closed MCP port should warn with the fix'
    Assert ($r.ok) 'a closed MCP port should not fail doctor'
    Write-Host 'ok   Service Studio MCP server not running is a warning'

    # 5b. A removed variable that is set is ignored: one warning line names the key to use instead.
    Set-Env @{ OML_AUTHOR = 'Someone Else' }
    $r = (Invoke-Doctor @()).Text | ConvertFrom-Json
    $iv = Get-Check $r 'ignoredVariable'
    Assert ($iv -and $iv.status -eq 'warn' -and $iv.detail -eq 'OML_AUTHOR is set but ignored: use author') "doctor does not name OML_AUTHOR as ignored: $($r.checks | ConvertTo-Json -Compress)"
    Assert ($r.ok) 'an ignored variable should not fail doctor'
    Write-Host 'ok   doctor: a set OML_AUTHOR is ignored and named in an ignoredVariable warning'

    # 6. An unknown option is a usage error.
    Set-Env @{}
    $bogus = Invoke-Doctor @('--bogus')
    Assert ($bogus.Code -eq 2) "unknown option: exit $($bogus.Code), expected 2"
    Write-Host 'ok   doctor rejects unknown options'
}
finally {
    foreach ($name in $names) {
        # A $null value reaches .NET as an empty string; that would leave the variable set to '' for later checks.
        if ($null -eq $saved[$name]) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue } else { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    }
    Remove-Item -LiteralPath $errFile -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $scratchRoot -Recurse -Force -ErrorAction SilentlyContinue
}
