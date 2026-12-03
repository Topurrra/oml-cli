# oml watch: what changed in the environment since the last run, against the mock of oml's part inside Service Studio
# (tests/studio-addin-mock.ps1), never a real Service Studio. Checks the baseline run (downloads, compares nothing), a run after a
# module changed (reviewed against the copy it replaced: previous/, a review file, the report in .oml/watch), a new module
# (checked), a run with nothing new, the report files (report.json, report.md, latest.json, state.json), the change feed in the
# report, --app, bad input, no oml studio running, and commands.studio off. It needs Service Studio's libraries (review, check and
# inspect load the modules), like the other checks of modules.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'watch'
$names = @('OML_ASK', 'OML_STUDIO_HOME', 'OML_SERVICE_STUDIO', 'OML_STUDIO_URL', 'OML_SERVER_USER_VARIABLES')
$saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$job = $null
$cwd = Get-Location
$problems = Join-Path $Tmp 'mock-problems.txt'
$stderr = Join-Path $Tmp 'stderr.txt'
function Assert($Condition, $Message) { if (!$Condition) { throw "watch: $Message" } }
function Watch([string[]]$Arguments, [int]$Exit = 0) {
    $output = & $Oml watch @Arguments 2> $stderr
    $code = $LASTEXITCODE
    $text = $output -join "`n"
    if (Test-Path -LiteralPath $problems) { throw "watch: the mock saw a wrong request: $(Get-Content -LiteralPath $problems -Raw)" }
    Assert ($code -eq $Exit) "expected exit $Exit, got $code for watch $($Arguments -join ' '): $text"
    return ($text | ConvertFrom-Json)
}
function Set-StudioHome([string]$Folder, [string]$Token, [int]$Port) {
    New-Item -ItemType Directory -Force $Folder | Out-Null
    if ($Token) { Set-Content -LiteralPath (Join-Path $Folder 'token') -Value $Token -NoNewline }
    if ($Port) { Set-Content -LiteralPath (Join-Path $Folder 'config.json') -Value "{`"port`": $Port}" }
    $env:OML_STUDIO_HOME = $Folder
}
try {
    foreach ($name in $names) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
    $env:OML_SERVER_USER_VARIABLES = '0'
    Set-Location $Tmp
    foreach ($f in 'r0.oml', 's0.oml', 'w0.oml') { Require-TestFile (Join-Path $Fixtures $f) }
    $state = Join-Path $Tmp 'mock-state.json'
    $downloads = Join-Path $Tmp 'downloads.txt'
    $readyFile = Join-Path $Tmp 'mock-ready'
    $token = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    function Set-State($Modules) { Set-Content -LiteralPath $state -Value (@{ modules = @($Modules) } | ConvertTo-Json -Depth 5) }
    function Downloads { if (Test-Path -LiteralPath $downloads) { @(Get-Content -LiteralPath $downloads) } else { @() } }
    $reg = [ordered]@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 3; Published = 3; Fixture = 'r0.oml' }
    $svc = [ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; App = 'Shop'; Version = 2; Published = 2; Fixture = 's0.oml' }
    Set-State @($reg, $svc)
    $project = Join-Path $Tmp 'project'
    New-Item -ItemType Directory -Force $project | Out-Null

    # 1. No oml studio: refused with what to do; bad input before any call.
    Set-StudioHome (Join-Path $Tmp 'empty-home') $null 0
    $r = Watch @('--dir', $project) 2
    Assert ($r.error -match 'not running in Service Studio: no token' -and $r.next -eq 'oml studio start') "no token: $($r | ConvertTo-Json -Compress)"
    $r = Watch @('--since', 'last week', '--dir', $project) 2
    Assert ($r.error -match '--since takes a date') "bad date: $($r.error)"
    $r = Watch @('--now') 2
    Assert ($r.error -match 'Unknown option --now') "unknown option: $($r.error)"
    $r = Watch @('--dir', (Join-Path $Tmp 'nowhere')) 2
    Assert ($r.error -match 'is not a folder') "missing folder: $($r.error)"
    Write-Host 'ok   watch: no oml studio, bad input'

    # The mock (three ports, as studio-addin-check starts it); the current one answers.
    $omlVersion = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version
    $started = Start-OnFreePorts 'mock oml studio' -Count 3 -Start { param($port)
        Remove-Item -LiteralPath $readyFile -ErrorAction SilentlyContinue
        Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-addin-mock.ps1') -ArgumentList $port, $token, $readyFile, $problems, $state, $Fixtures, $downloads, $omlVersion
    } -Ready { Test-Path -LiteralPath $readyFile }
    $port = $started.Port; $job = $started.Handle
    Set-StudioHome (Join-Path $Tmp 'studio-home') $token $port
    $watchHome = Join-Path $project '.oml/watch/mock-env.example.com'

    # 2. The first run is the baseline: every module downloaded, nothing compared, files written.
    $r = Watch @('--dir', $project)
    Assert ($r.run.baseline -eq $true -and $r.summary.downloaded -eq 2 -and $r.baseline -match 'baseline' -and $null -eq $r.changed -and $r.run.environment -eq 'mock-env.example.com') "baseline: $($r | ConvertTo-Json -Depth 6 -Compress)"
    foreach ($f in 'modules/Orders/Reg.oml', 'modules/Shop/RegSvc.oml', 'state.json') { Assert (Test-Path -LiteralPath (Join-Path $watchHome $f)) "baseline: $f missing in $watchHome" }
    Assert ((Test-Path -LiteralPath (Join-Path $project '.oml/watch/latest.json')) -and (Test-Path -LiteralPath $r.files.report) -and (Test-Path -LiteralPath $r.files.markdown)) 'baseline: report files'
    Assert ($r.feed.total -eq 2 -and $r.feed.changes[0].by -eq 'dev@example.com') "baseline: the change feed: $($r.feed | ConvertTo-Json -Depth 5 -Compress)"
    $first = @(Downloads).Count
    Write-Host 'ok   watch: the first run is the baseline (downloads, no comparison, report files, change feed)'

    # 3. Nothing changed: nothing downloaded, nothing reported.
    $r = Watch @('--dir', $project)
    Assert ($r.run.previousRun -and $null -eq $r.run.baseline -and $r.summary.downloaded -eq 0 -and $null -eq $r.changed -and $r.next -match 'Nothing changed') "no change: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Assert (@(Downloads).Count -eq $first) 'no change: nothing downloaded'
    Write-Host 'ok   watch: a run with nothing new downloads nothing'

    # 4. Reg has a new version and a module is new: Reg is reviewed against the copy it replaced, RegWeb is checked.
    $reg2 = [ordered]@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 4; Published = 4; Fixture = 'r0.oml' }
    $web = [ordered]@{ Name = 'RegWeb'; Key = 'k-regweb'; App = 'Web'; Version = 1; Published = 1; Fixture = 'w0.oml' }
    Set-State @($reg2, $svc, $web)
    $r = Watch @('--dir', $project)
    $changed = @($r.changed)
    Assert ($changed.Count -eq 2 -and $r.summary.changed -eq 1 -and $r.summary.new -eq 1 -and $r.summary.downloaded -eq 2) "changed: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $regRow = $changed | Where-Object module -eq 'Reg'; $webRow = $changed | Where-Object module -eq 'RegWeb'
    Assert ($regRow.change -eq 'changed' -and $regRow.version -eq 4 -and $regRow.by -eq 'dev@example.com' -and (Test-Path -LiteralPath $regRow.review) -and -not $regRow.error) "Reg reviewed: $($regRow | ConvertTo-Json -Depth 5 -Compress)"
    Assert ($webRow.change -eq 'new' -and (Test-Path -LiteralPath $webRow.check) -and -not $webRow.error) "RegWeb checked: $($webRow | ConvertTo-Json -Depth 5 -Compress)"
    Assert (Test-Path -LiteralPath (Join-Path $watchHome 'previous/Orders/Reg.oml')) 'the copy Reg replaced is in previous/'
    Assert (@($regRow.usedBy).Count -ge 1) "usedBy comes from the consumers call: $($regRow | ConvertTo-Json -Compress)"
    Assert ($r.feed.total -eq 3) "the change feed in the report: $($r.feed | ConvertTo-Json -Depth 5 -Compress)"
    $md = Get-Content -LiteralPath $r.files.markdown -Raw
    Assert ($md -match '## What changed' -and $md -match 'Reg' -and $md -match '## Change feed') 'report.md lists what changed and the feed'
    Write-Host 'ok   watch: a changed module is reviewed against the copy it replaced, a new one is checked; usedBy, feed, report.md'

    # 5. --app limits the download to those applications; a module outside it is left alone.
    $reg3 = [ordered]@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 5; Published = 5; Fixture = 'r0.oml' }
    $svc3 = [ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; App = 'Shop'; Version = 3; Published = 3; Fixture = 's0.oml' }
    Set-State @($reg3, $svc3, $web)
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert ($r.summary.downloaded -eq 1 -and @($r.changed).Count -eq 1 -and $r.changed[0].module -eq 'RegSvc' -and $r.feed.total -eq 1) "--app Shop: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Watch @('--dir', $project, '--app', 'Nope') 2
    Assert ($r.error -match "No application 'Nope'") "an unknown application: $($r.error)"
    Write-Host 'ok   watch: --app limits what is downloaded and reviewed'

    # 5a. A module left pending by a run that stopped, outside this run's --app, is reviewed again but was never counted by this
    #     pull: summary.unchanged must not subtract it (RegSvc is the one unchanged module of Shop).
    $pendingFile = Join-Path $watchHome 'pending.json'
    Set-Content -LiteralPath $pendingFile -Value (@(@{ module = 'Reg'; application = 'Orders'; version = 4; file = 'Orders/Reg.oml'; before = $null }) | ConvertTo-Json -AsArray)
    $r = Watch @('--dir', $project, '--app', 'Shop')
    Assert ($r.summary.resumedFromLastRun -eq 1 -and $r.summary.unchanged -eq 1 -and $r.summary.downloaded -eq 0) "a pending module outside --app: $($r.summary | ConvertTo-Json -Compress)"
    Assert (-not (Test-Path -LiteralPath $pendingFile)) 'pending.json is deleted after the run'
    Write-Host 'ok   watch: a resumed module outside --app is not subtracted from unchanged'

    # 5b. The gate fails closed (ProjectConfig.GateFolders), in the launcher too: run from a folder whose profile has
    # commands.studio off, for a --dir project that has it on (the default), it is refused, nothing downloaded: the current
    # folder's project counts as well as the --dir one (this used to read only the --dir project and run).
    $other = Join-Path $Tmp 'other-folder'
    New-Item -ItemType Directory -Force $other | Out-Null
    & $Oml config init --dir $other | Out-Null
    & $Oml config set commands.studio off --dir $other | Out-Null
    Set-Location $other
    $before = @(Downloads).Count
    $r = Watch @('--dir', $project) 2
    Assert ($r.setting -eq 'commands.studio' -and $r.error -match [regex]::Escape($other) -and @(Downloads).Count -eq $before) "--dir project has commands.studio on, the current folder off: $($r | ConvertTo-Json -Compress)"
    Set-Location $cwd
    Write-Host 'ok   watch: the commands.studio gate fails closed: the current folder off refuses a --dir project that has it on'

    # 6. commands.studio off: refused, nothing downloaded.
    & $Oml config init --dir $project | Out-Null
    & $Oml config set commands.studio off --dir $project | Out-Null
    $before = @(Downloads).Count
    $r = Watch @('--dir', $project) 2
    Assert ($r.setting -eq 'commands.studio' -and $r.error -match 'commands.studio is off' -and @(Downloads).Count -eq $before) "commands.studio off: $($r | ConvertTo-Json -Compress)"
    Write-Host 'ok   watch: commands.studio off refuses it'
} finally {
    Set-Location $cwd
    if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-TestWorkFolder $Tmp
}
