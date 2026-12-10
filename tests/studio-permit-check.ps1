param([string]$Oml, [string]$Tmp)
# oml studio permit (src/Shared/Studio/StudioPermit.cs): the person lets their own agent start Service Studio and open files in it on one
# environment until a set time (at most 24 hours), and the launch guard (StudioLaunch) is unchanged without one. Never a real
# Service Studio: the launcher for a file is a fake (the hidden option --open-with, a .cmd that writes the file it was given), the
# "Service Studio" oml studio start launches is a copy of Windows' ping.exe named ServiceStudio.exe in a temp folder
# (under a scratch Program Files), and Service Studio's MCP server and oml's part inside it are the mocks of studio-check and
# studio-addin-check. The person is oml in a hidden console of its own (no agent variable, stdin and stdout not redirected);
# the agent is this script's pipe. The permit file and its log are %LOCALAPPDATA%\oml-cli\studio-permit.json and
# studio-permit-log.txt of the unit's own scratch profile (the script throws if LOCALAPPDATA is the real one); the machine's
# launch record is saved, cleared and put back (group launch).
# Cases: an agent is refused without a permit (file open and start, the refusal ends with the command for the person); a person
# makes the permit and an agent cannot make or revoke one, nor through an agent variable, oml mcp's gated approval or a
# redirected console; more than 24 hours, a past time and a bad time are refused; the permit is shown; an agent is refused for
# another environment, an unknown environment, after expiry (the file is removed), after a revoke and with a damaged file;
# an agent is allowed for the matching environment (start with the stand-in, publish, references), each launch is a line in
# the log and is counted by oml studio permit; the 3-in-10-minutes limit still applies under a permit; the environment of a
# file open is asked live from oml studio (a stale record does not decide) and oml studio's status keeps the last one seen.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'studio-permit'
function Assert($ok, $what) { if (-not $ok) { throw "studio-permit: $what" } }
$realPf = Get-ProgramFilesEnv
$launchNames = 'OML_GATED_APPROVED',
  'CLAUDE_SESSION_ID', 'CLAUDE_CODE_SESSION_ID', 'CODEX_SESSION_ID', 'CLAUDECODE', 'QWEN_CODE', 'GEMINI_CLI', 'CI', 'GITHUB_ACTIONS'
$launchSaved = @{}; foreach ($n in $launchNames) { $launchSaved[$n] = [Environment]::GetEnvironmentVariable($n) }
$job = $null; $addinJob = $null; $launchRecord = $null; $cwd = Get-Location
try {
  # The permit and its log live under LOCALAPPDATA: never the person's own (regress gives each unit a scratch one).
  if ("$env:LOCALAPPDATA" -eq '' -or [string]::Equals($env:LOCALAPPDATA, [Environment]::GetFolderPath('LocalApplicationData'), [StringComparison]::OrdinalIgnoreCase)) { throw 'studio-permit: LOCALAPPDATA is the real one; run this check through tests/regress.ps1 (a scratch profile per unit)' }
  $launchRecord = Save-LaunchRecord
  $realLaunchBefore = @(Get-RealLaunchState)   # the machine's own record, permit and permit log: this check must leave them as they are
  $omlFile = Join-Path $Fixtures 'r0.oml'
  Require-TestFile $omlFile
  foreach ($n in $launchNames) { Remove-Item -LiteralPath "Env:$n" -ErrorAction SilentlyContinue }

  # Service Studio's own MCP server (the mock of studio-check): publish and references need a server to connect to.
  $readyFile = Join-Path $Tmp 'ready.txt'; $problems = Join-Path $Tmp 'problems.txt'; $calls = Join-Path $Tmp 'calls.txt'; $openedNames = Join-Path $Tmp 'opened-names.txt'
  $started = Start-OnFreePorts 'Studio mock' -Count 2 -Start { param($port)
    Set-Content $calls ''
    Remove-Item $readyFile -ErrorAction SilentlyContinue
    Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-mock.ps1') -ArgumentList $port, $readyFile, $problems, $calls, '', $openedNames
  } -Ready { Test-Path $readyFile }
  $port = $started.Port; $job = $started.Handle

  $launcher = Join-Path $Tmp 'fake-open.cmd'; $launched = Join-Path $Tmp 'launched.txt'
  Set-Content -LiteralPath $launcher -Value "@echo %~1>>`"$launched`"" -Encoding ascii
  function Launches { if (Test-Path -LiteralPath $launched) { @(Get-Content -LiteralPath $launched | ForEach-Object { $_.Trim() } | Where-Object { $_ }) } else { @() } }
  # The stand-in Service Studio: ping.exe under another name. It prints its usage and ends.
  # oml finds it where it finds the real one: under a scratch Program Files (Run points ProgramFiles at it for oml studio start only).
  $fakePf = Join-Path $Tmp 'fake-program-files'
  $fakeStudio = Join-Path $fakePf 'OutSystems\Service Studio 11\Service Studio'; New-Item -ItemType Directory -Force $fakeStudio | Out-Null
  Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32\PING.EXE') -Destination (Join-Path $fakeStudio 'ServiceStudio.exe')
  $omlData = Join-Path $env:LOCALAPPDATA 'oml-cli'
  $home1 = Join-Path $omlData 'studio'; New-Item -ItemType Directory -Force $home1 | Out-Null
  $permitFile = Join-Path $omlData 'studio-permit.json'; $permitLog = Join-Path $omlData 'studio-permit-log.txt'
  Remove-Item -LiteralPath $permitFile, $permitLog -Force -ErrorAction SilentlyContinue
  $envRecord = Join-Path $home1 'environment.json'

  # The mock's address, the open wait (4 s), json output, warm off and the usage log are keys of the project config of the folder
  # oml runs in: $runDir for the agent's piped runs (usage log off), $consoleDir for the person's console runs (usage log on:
  # the answer is read from the line in this unit's $env:LOCALAPPDATA\oml-cli\usage.jsonl).
  $runDir = Join-Path $Tmp 'run'; $consoleDir = Join-Path $Tmp 'console'
  function Set-RunConfig([string]$Dir, [int]$offset, [bool]$log) {
    Set-TestConfig $Dir @{ 'outsystems.mcpServer' = "http://127.0.0.1:$($port + $offset)/mcp"; 'outsystems.openWaitSeconds' = 4; 'output.format' = 'json'; 'usage.log' = $log }
  }
  function Run([string[]]$a, [int]$offset = 1) {
    Set-RunConfig $runDir $offset $false
    # oml studio start only ever gets the stand-in (a real Service Studio is never started); publish and references need the real install's libraries.
    if ($a.Count -ge 2 -and $a[0] -eq 'studio' -and $a[1] -eq 'start') { Set-ProgramFilesRoot $fakePf } else { Set-ProgramFilesEnv $realPf }
    # --open-with is the hidden test option that names the program that opens a .oml file (the fake launcher).
    Push-Location $runDir
    try { $out = & $Oml @a '--open-with' $launcher 2>&1 | Out-String; $code = $LASTEXITCODE } finally { Pop-Location }
    $json = $null; try { $json = ($out -split "`n" | Where-Object { $_.TrimStart().StartsWith('{') } | Select-Object -Last 1) | ConvertFrom-Json } catch { }
    [pscustomobject]@{ Exit = $code; Out = $out; Json = $json }
  }
  # A person: oml in a hidden console of its own, no agent or CI variable. The answer is read from the usage log line it writes.
  function Console-Run([string[]]$a, [hashtable]$extra = @{}) {
    $log = Join-Path $env:LOCALAPPDATA 'oml-cli\usage.jsonl'
    Remove-Item -LiteralPath $log, "$log.1" -Force -ErrorAction SilentlyContinue
    Set-RunConfig $consoleDir 1 $true
    $keep = @{}; foreach ($k in @($extra.Keys)) { $keep[$k] = [Environment]::GetEnvironmentVariable($k) }
    foreach ($k in $extra.Keys) { [Environment]::SetEnvironmentVariable($k, $extra[$k]) }
    try { $p = Start-Process -FilePath $Oml -ArgumentList ($a | ForEach-Object { "`"$_`"" }) -WindowStyle Hidden -PassThru -WorkingDirectory $consoleDir }
    finally { foreach ($k in $keep.Keys) { [Environment]::SetEnvironmentVariable($k, $keep[$k]) } }
    $null = $p.Handle
    if (-not $p.WaitForExit(60000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; throw 'a console oml did not end in 60 s' }
    $line = if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log | Select-Object -Last 1 | ConvertFrom-Json } else { $null }
    [pscustomobject]@{ Exit = $p.ExitCode; Error = "$($line.error)" }
  }
  function Clock([double]$hours) { (Get-Date).AddHours($hours).ToString('HH:mm') }
  function Write-Env([string]$hostName) { if ($hostName) { Set-Content -LiteralPath $envRecord -Value (@{ environment = $hostName; seenUtc = [datetime]::UtcNow.ToString('o') } | ConvertTo-Json) } else { Remove-Item -LiteralPath $envRecord -Force -ErrorAction SilentlyContinue } }
  function Write-Permit([string]$hostName, [double]$untilHours, [double]$createdHours = -0.1) {
    New-Item -ItemType Directory -Force (Split-Path $permitFile) | Out-Null
    @{ schema = 1; environment = $hostName; untilUtc = [datetime]::UtcNow.AddHours($untilHours).ToString('o'); createdUtc = [datetime]::UtcNow.AddHours($createdHours).ToString('o'); user = 'test'; machine = 'test' } |
      ConvertTo-Json | Set-Content -LiteralPath $permitFile -Encoding utf8NoBOM
  }
  function Make-Permit([string]$hostName, [double]$hours = 2) {
    $r = Console-Run @('studio', 'permit', '--until', (Clock $hours), '--environment', $hostName)
    Assert ($r.Exit -eq 0 -and (Test-Path -LiteralPath $permitFile)) "a person makes a permit: exit $($r.Exit), $($r.Error)"
  }
  $hint = 'oml studio permit --until <HH:mm | date-time> --environment <host>'
  Set-Location $Tmp

  # 1. No permit: an agent is refused (publish and references of a file, oml studio start), each refusal ends with the command for the person; nothing is launched.
  $r = Run @('studio', 'permit')
  Assert ($r.Exit -eq 0 -and $r.Json.permit -eq $false -and $r.Json.note -match 'There is no permit' -and $r.Json.next -match [regex]::Escape($hint)) "no permit shown: $($r.Out)"
  foreach ($line in @('publish', $omlFile), @('references', $omlFile), @('studio', 'start')) {
    $r = Run $line
    Assert ($r.Exit -eq 2 -and "$($r.Json.error)".TrimEnd().EndsWith("The person can allow it with ``$hint`` in their own terminal.") -and $r.Json.error -match 'without a person') "$($line -join ' ') without a permit: $($r.Out)"
  }
  Assert (@(Launches).Count -eq 0 -and -not (Test-Path -LiteralPath $permitLog)) "an agent without a permit launched: $(Launches)"
  Write-Host 'ok   studio permit: without one an agent is refused (file open and start), the refusal ends with the command for the person, nothing is launched'

  # 2. Only a person makes or revokes a permit: not an agent, not an agent variable or CI around a console, not oml mcp's gated approval, not a redirected console.
  foreach ($line in @('studio', 'permit', '--until', '23:59', '--environment', 'env-a.example.com'), @('studio', 'permit', '--revoke')) {
    $r = Run $line
    Assert ($r.Exit -eq 2 -and $r.Json.error -match "person's own act" -and $r.Json.error -match 'no person at a console') "an agent: $($line -join ' '): $($r.Out)"
  }
  foreach ($variable in 'CLAUDECODE', 'CI') {
    $r = Console-Run @('studio', 'permit', '--until', (Clock 1), '--environment', 'env-a.example.com') @{ $variable = '1' }
    Assert ($r.Exit -eq 2 -and $r.Error -match "person's own act") "a console with $variable set: exit $($r.Exit), $($r.Error)"
  }
  # A hand-set OML_GATED_APPROVED, of any shape (the old "1", the shape oml mcp gives its child, <pid>.<start filetime>.<nonce>), is no approval.
  $handSetShapes = '1', '123.456.00000000000000000000000000000000'
  foreach ($handSet in $handSetShapes) {
    $r = Console-Run @('studio', 'permit', '--until', (Clock 1), '--environment', 'env-a.example.com') @{ OML_GATED_APPROVED = $handSet }
    Assert ($r.Exit -eq 2 -and $r.Error -match "oml mcp's gated tool is not one") "a console with a hand-set gated approval '$handSet': exit $($r.Exit), $($r.Error)"
  }
  Assert (-not (Test-Path -LiteralPath $permitFile)) 'a refused caller made a permit'
  Write-Permit 'env-keep.example.com' 1
  foreach ($variable in 'CLAUDECODE', 'CI') {
    $r = Console-Run @('studio', 'permit', '--revoke') @{ $variable = '1' }
    Assert ($r.Exit -eq 2 -and $r.Error -match "person's own act") "revoke from a console with $variable set: exit $($r.Exit), $($r.Error)"
  }
  foreach ($handSet in $handSetShapes) {
    $r = Console-Run @('studio', 'permit', '--revoke') @{ OML_GATED_APPROVED = $handSet }
    Assert ($r.Exit -eq 2 -and (Test-Path -LiteralPath $permitFile)) "revoke with a hand-set gated approval '$handSet': exit $($r.Exit), $($r.Error)"
  }
  Remove-Item -LiteralPath $permitFile -Force
  Write-Host 'ok   studio permit: an agent, an agent or CI variable, oml mcp''s gated approval and a redirected console cannot make or revoke a permit'

  # 3. The limits of a permit and bad input (a person asks): nothing is written.
  $tomorrow = (Get-Date).AddHours(25).ToString('yyyy-MM-ddTHH:mm')
  $yesterday = (Get-Date).AddHours(-2).ToString('yyyy-MM-ddTHH:mm')
  foreach ($case in @(@($tomorrow, 'at most 24 hours'), @($yesterday, 'in the past'), @('tomorrow', 'HH:mm'), @('25:00', 'HH:mm'))) {
    $r = Console-Run @('studio', 'permit', '--until', $case[0], '--environment', 'env-a.example.com')
    Assert ($r.Exit -eq 2 -and $r.Error -match $case[1]) "--until $($case[0]): exit $($r.Exit), $($r.Error)"
  }
  $r = Console-Run @('studio', 'permit', '--until', (Clock 1))
  Assert ($r.Exit -eq 2 -and $r.Error -match 'needs both --until and --environment') "no --environment: exit $($r.Exit), $($r.Error)"
  $r = Console-Run @('studio', 'permit', '--environment', 'x.example.com')
  Assert ($r.Exit -eq 2 -and $r.Error -match 'needs both') "no --until: exit $($r.Exit), $($r.Error)"
  $r = Console-Run @('studio', 'permit', '--until', (Clock 1), '--environment', 'x.example.com', '--now')
  Assert ($r.Exit -eq 2 -and $r.Error -match 'Unknown option --now|needs a value') "an unknown option: exit $($r.Exit), $($r.Error)"
  Assert (-not (Test-Path -LiteralPath $permitFile)) 'a refused permit wrote a file'
  Write-Host 'ok   studio permit: more than 24 hours, a past time, a bad time, a missing option and an unknown option are refused; nothing is written'

  # 4. A person makes the permit; anyone shows it. The file holds environment, until (UTC and local), created, user and machine.
  Make-Permit 'HTTPS://Env-A.Example.com/' 1.5
  $file = Get-Content -LiteralPath $permitFile -Raw | ConvertFrom-Json
  Assert ($file.environment -eq 'env-a.example.com' -and $file.untilUtc -and $file.untilLocal -and $file.createdUtc -and $file.user -and $file.machine) "the permit file: $($file | ConvertTo-Json -Compress)"
  $left = ([datetime]$file.untilUtc).ToUniversalTime() - [datetime]::UtcNow
  Assert ($left.TotalMinutes -gt 60 -and $left.TotalMinutes -le 91) "until is the next HH:mm 1.5 hours ahead: $($left.TotalMinutes) minutes"
  $r = Run @('studio', 'permit')
  Assert ($r.Exit -eq 0 -and $r.Json.permit -eq $true -and $r.Json.environment -eq 'env-a.example.com' -and $r.Json.minutesLeft -gt 60 -and $r.Json.minutesLeft -le 91 -and $r.Json.launches -eq 0 -and $r.Json.until -and $r.Json.untilLocal -and $r.Json.created -and $r.Json.user -and $r.Json.machine) "the permit shown: $($r.Out)"
  Write-Host 'ok   studio permit: a person makes it (host normalized, until the next HH:mm), an agent reads it with environment, until, created, minutes left and launches'

  # 5. Not covered: another environment, an unknown one, an unreadable record. Nothing is launched (the start's stand-in too).
  Write-Env 'env-b.example.com'
  foreach ($line in @('publish', $omlFile), @('references', $omlFile), @('studio', 'start')) {
    $r = Run $line
    Assert ($r.Exit -eq 2 -and $r.Json.error -match 'A permit for env-a\.example\.com runs until' -and $r.Json.error -match 'signed in to env-b\.example\.com, not env-a\.example\.com' -and "$($r.Json.error)".TrimEnd().EndsWith("in their own terminal.")) "$($line -join ' '), another environment: $($r.Out)"
  }
  Write-Env $null
  foreach ($line in @('publish', $omlFile), @('studio', 'start')) {
    $r = Run $line
    Assert ($r.Exit -eq 2 -and $r.Json.error -match 'oml does not know which environment Service Studio is signed in to' -and $r.Json.error -match 'unknown environment is no match') "$($line -join ' '), an unknown environment: $($r.Out)"
  }
  Set-Content -LiteralPath $envRecord -Value 'not json'
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'cannot be read') "an unreadable environment record: $($r.Out)"
  Assert (@(Launches).Count -eq 0 -and -not (Test-Path -LiteralPath $permitLog)) "a refused launch was logged or made: $(Launches)"
  Write-Host 'ok   studio permit: another environment, an unknown environment and an unreadable record are refused with the reason (file open and start); nothing is launched'

  # 6. Expired, damaged, revoked: no permit (fail closed). An expired file is removed on the next read.
  Write-Env 'env-a.example.com'
  Write-Permit 'env-a.example.com' -0.01 -1
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'The permit for env-a\.example\.com ended at' -and $r.Json.error -match 'was removed') "an expired permit: $($r.Out)"
  Assert (-not (Test-Path -LiteralPath $permitFile)) 'an expired permit file stays'
  Set-Content -LiteralPath $permitFile -Value '{ this is not json'
  foreach ($line in @('publish', $omlFile), @('studio', 'start')) {
    $r = Run $line
    Assert ($r.Exit -eq 2 -and $r.Json.error -match 'is damaged' -and $r.Json.error -match 'there is no permit') "$($line -join ' '), a damaged permit file: $($r.Out)"
  }
  $r = Run @('studio', 'permit')
  Assert ($r.Exit -eq 0 -and $r.Json.permit -eq $false -and $r.Json.note -match 'is damaged') "a damaged permit shown: $($r.Out)"
  # A hand-written file past a person's 24 hours, one with no environment and one with a missing time are damaged too.
  Write-Permit 'env-a.example.com' 47 -1
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'is damaged') "a permit longer than 24 hours: $($r.Out)"
  Write-Permit '' 2
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'is damaged') "a permit with no environment: $($r.Out)"
  Set-Content -LiteralPath $permitFile -Value (@{ environment = 'env-a.example.com' } | ConvertTo-Json)
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'is damaged') "a permit with no times: $($r.Out)"
  Make-Permit 'env-a.example.com'
  $r = Console-Run @('studio', 'permit', '--revoke')
  Assert ($r.Exit -eq 0 -and -not (Test-Path -LiteralPath $permitFile)) "a person revokes: exit $($r.Exit), $($r.Error)"
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'without a person' -and $r.Json.error -notmatch 'A permit for') "after a revoke: $($r.Out)"
  Assert (@(Launches).Count -eq 0 -and -not (Test-Path -LiteralPath $permitLog)) "an expired, damaged or revoked permit launched: $(Launches)"
  Write-Host 'ok   studio permit: expired (file removed), damaged (garbage, more than 24 h, no environment, no times) and revoked all mean no permit; nothing is launched'

  # 7. Allowed: the matching environment. A start (the stand-in), a file open (publish) and references are launches under the permit:
  #    each is a line in the log and counts in oml studio permit; one launch at a time and the limit of 3 starts in 10 minutes still apply.
  Make-Permit 'env-a.example.com'
  $r = Run @('studio', 'start')
  Assert ($r.Exit -eq 0 -and $r.Json.started -eq $true -and $r.Json.pid -gt 0) "oml studio start under a permit (the stand-in): $($r.Out)"
  Assert (@(Get-Content -LiteralPath $permitLog).Count -eq 1 -and @(Get-Content -LiteralPath $permitLog)[0] -match "^\d{4}-\d\d-\d\dT[^\t]+\toml studio start\tenv-a\.example\.com\tpid $($r.Json.pid)$") "the start's log line: $(Get-Content -LiteralPath $permitLog)"
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match "did not open 'Reg'") "publish of a file under a permit reaches the launcher: $($r.Out)"
  Assert (@(Launches).Count -eq 1 -and @(Launches)[0] -eq $omlFile) "the launcher got the file: $(Launches)"
  $lines = @(Get-Content -LiteralPath $permitLog)
  Assert ($lines.Count -eq 2 -and $lines[1] -match "\topen $([regex]::Escape($omlFile))\tenv-a\.example\.com\tpid \d+$") "the open's log line: $lines"
  $r = Run @('references', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match "did not open 'Reg'" -and @(Launches).Count -eq 2) "references of a file under a permit: $($r.Out); launches $(Launches)"
  $r = Run @('studio', 'permit')
  Assert ($r.Json.permit -eq $true -and $r.Json.launches -eq 3) "oml studio permit counts the launches: $($r.Out)"
  # The limit: 3 new Service Studio starts in 10 minutes (the start and two file opens above). The permit does not lift it.
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'Service Studio was launched 3 times on this machine in the last 10 minutes' -and @(Launches).Count -eq 2) "the limit under a permit (file open): $($r.Out)"
  Assert ($null -eq $r.Json.error -or $r.Json.error -notmatch 'A permit for') 'the limit text names a permit that did not fail'
  $r = Run @('studio', 'start')
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'Service Studio was launched 3 times') "the limit under a permit (start): $($r.Out)"
  Assert (@(Get-Content -LiteralPath $permitLog).Count -eq 3) "a refused launch was logged: $(Get-Content -LiteralPath $permitLog)"
  Write-Host 'ok   studio permit: under a permit an agent starts (stand-in) and opens files for the matching environment, each launch is logged and counted, and the limit of 3 starts in 10 minutes still refuses the next'

  # 8. The environment of a file open is asked live from oml studio (a stale record never decides), and oml studio's status keeps the last one it saw.
  $omlVersion = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
  $addinReady = Join-Path $Tmp 'addin-ready'; $addinProblems = Join-Path $Tmp 'addin-problems.txt'; $addinState = Join-Path $Tmp 'addin-state.json'
  Set-Content -LiteralPath $addinState -Value (@{ modules = @(@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 3; Published = 2; Fixture = 'r0.oml' }) } | ConvertTo-Json -Depth 5)
  $addinToken = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
  $startedAddin = Start-OnFreePorts 'mock oml studio' -Count 3 -Start { param($p)
    Remove-Item -LiteralPath $addinReady -ErrorAction SilentlyContinue
    Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-addin-mock.ps1') -ArgumentList $p, $addinToken, $addinReady, $addinProblems, $addinState, $Fixtures, (Join-Path $Tmp 'downloads.txt'), $omlVersion
  } -Ready { Test-Path -LiteralPath $addinReady }
  $addinJob = $startedAddin.Handle
  Set-Content -LiteralPath (Join-Path $home1 'token') -Value $addinToken -NoNewline
  Set-Content -LiteralPath (Join-Path $home1 'config.json') -Value "{`"port`": $($startedAddin.Port)}"
  Write-Env 'env-a.example.com'   # stale: the Service Studio that answers is signed in to mock-env.example.com
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'Service Studio is signed in to mock-env\.example\.com, not env-a\.example\.com') "a stale record does not decide: $($r.Out)"
  Assert ((Get-Content -LiteralPath $envRecord -Raw | ConvertFrom-Json).environment -eq 'mock-env.example.com') 'the live answer is kept as the last environment seen'
  Make-Permit 'mock-env.example.com'
  $r = Run @('publish', $omlFile)
  Assert ($r.Exit -eq 2 -and $r.Json.error -match 'Service Studio was launched 3 times' -and $r.Json.error -notmatch 'A permit for') "the live environment matches the permit (rule 1 passes, rule 3 still refuses): $($r.Out)"
  # oml studio status keeps the last environment seen: the next start is checked against it.
  Write-Env 'env-stale.example.com'
  $r = Run @('studio', 'status')
  Assert ($r.Json.ready -eq $true -and $r.Json.environment -eq 'mock-env.example.com' -and (Get-Content -LiteralPath $envRecord -Raw | ConvertFrom-Json).environment -eq 'mock-env.example.com') "oml studio status records the environment: $($r.Out)"
  if (Test-Path -LiteralPath $addinProblems) { throw "studio-permit: the add-on mock saw a wrong request: $(Get-Content -LiteralPath $addinProblems -Raw)" }
  Write-Host 'ok   studio permit: a file open asks oml studio which environment Service Studio is signed in to (a stale record does not decide), and oml studio status keeps it for the next start'

  if (Test-Path $problems) { throw "the Studio mock saw a bad call: $(Get-Content -Raw $problems)" }
  Assert-RealLaunchUnchanged $realLaunchBefore 'the permit checks'
} finally {
  Set-Location $cwd
  foreach ($n in $launchNames) { [Environment]::SetEnvironmentVariable($n, $launchSaved[$n]) }
  Set-ProgramFilesEnv $realPf
  if ($addinJob) { Stop-Job $addinJob -ErrorAction SilentlyContinue; Remove-Job $addinJob -Force -ErrorAction SilentlyContinue }
  if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
  Restore-LaunchRecord $launchRecord
  Remove-TestWorkFolder $Tmp
}
