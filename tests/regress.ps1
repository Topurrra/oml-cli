# Regression: every fixture must apply with saved=true and no new errors. Run from the repo root.
# Needs PowerShell 7. Usage: pwsh -NoProfile -File tests\regress.ps1 [-Throttle N] [-Smoke]
#
# How it runs. It builds src first (incremental), so it never tests a stale build. Each check is a "unit". A unit runs in
# its own pwsh process (Start-Job) with its own work folder tmp\<unit> and its own TEMP, so units cannot clash on files or
# on process-wide environment variables.
#   1. Setup (here, one at a time): the blank modules and the producer module that most units start from, in tmp\base.
#   2. Units (up to -Throttle at once; default half the logical processors, 4 to 16), longest first by the times of the
#      last full run (%LOCALAPPDATA%\oml-cli\regress-times.json). Every unit starts from a copy of tmp\base. A unit with
#      -After waits for the units whose outputs it reads; a unit with -Publish moves the out-*.oml files it made into
#      tmp\base. A unit with -Group shares something with the others of its group, which run at most $groupLimit at a time:
#        browser   (3)  headless Edge/Chrome with time windows: style-conflicts, architecture-page, check-page,
#                       review-page, image (also a 5 s trace limit), dashboard (a local port), qa-replay and qa-attach (a local page)
#        hkcu      (1)  setup-check writes a throwaway HKCU key and compares the real HKCU\Software\Classes keys; commands-check reads them
#        launch    (1)  studio-check, studio-addin-check, studio-permit-check and studio-detach-check start fake Service Studios and
#                       launchers: their launches count in the record and take the lock of the unit's own TEMP, never the machine's
#                       (StudioLaunch.IsFakeHost); the run compares the machine's own record, permit and permit log before and after
# Output is printed per unit in the order of the list below, not in finish order.
# A full run that passes on a clean tree records its commit in %LOCALAPPDATA%\oml-cli\regress-passed.json; release.ps1
# releases only a commit with that record. Most of the time is Service Studio's start-up (about 1.5 s per model command).
# To add a check: see CONTRIBUTING.md ("Adding a regression check").
# -Smoke runs only the quick units (see $smokeUnits below), including the real applications of corpus-check.
# -Only <unit>[,<unit>...] runs just those units plus, transitively, the units their -After lists wait for (edits-check also runs
#   logic.json and edits.json). For the edit-test loop while you work on one thing; an unknown name stops with the closest names.
# -Warm is the fast development run: units use warm workers (performance.warm on in the run config; a model command then costs ~0.1 s instead of ~2.4 s)
#   except the units of $coldUnits, which test the behaviour of a fresh process. The pool is the default of 2 workers: a command
#   that finds both busy runs cold. -WarmWorkers N (1 to 8) raises it for the run (see Write-RunConfig; about 14% faster on a
#   warm-heavy subset, but it breaks six units that assume no project config above their folders). Workers of this build are
#   stopped at the end.
# -Only and -Warm are never the release gate: a run with either (or -Smoke) never writes regress-passed.json. Only the default
#   run (every unit, all cold) is recorded for release.ps1.
# -Tier fast  runs the units of $fastUnits (below, a reason each) with their timing assertions off: the run for every change, about
#   3 minutes. -Tier timing runs only the units that have timing assertions ($timingUnits), one at a time, with those assertions
#   on and (where the unit allows) the behaviour parts off: run it alone on a quiet machine. -Tier full (the default) is the whole
#   suite, behaviour and timing, and the only release gate. A unit passes -Parts functional|timing|all to its check script (a
#   parameter, never an environment variable). fast and timing never write regress-passed.json or regress-times.json.
param([int]$Throttle = [math]::Min(16, [math]::Max(4, [int]([Environment]::ProcessorCount / 2))), [switch]$Smoke, [string[]]$Only, [switch]$Warm, [int]$WarmWorkers = 0, [int]$UnitMinutes = 30, [ValidateSet('full', 'fast', 'timing')][string]$Tier = 'full', [switch]$KeepTmp)   # -KeepTmp: keep each unit's work folder under tmp (screenshots, reports) for a look
$ErrorActionPreference = "Stop"
$watch = [Diagnostics.Stopwatch]::StartNew()
$tests = $PSScriptRoot
$oml = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\src\bin\Release\net10.0\oml.exe"))
$tmp = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\tmp"))
. (Join-Path $tests 'lib.ps1')
New-Item -ItemType Directory -Force $tmp | Out-Null
# Start from nothing: a leftover from an earlier or interrupted run (a junction, an old r0.oml) must not matter. Links are
# removed as links. release.ps1 keeps its own tmp\release-* folder while this runs, so that one stays.
# What an interrupted earlier run left is stopped first: oml.exe processes under tmp, and oml.exe processes of this repository
# whose parent is an orphaned Start-Job host (pwsh -s whose own parent is gone): a killed run leaves its unit processes and their
# oml servers running, and they keep starting workers under tmp, which fail the leak check at the end of this run. Nothing else is
# touched: an oml.exe of this repository that a person or another tool started is not this run's to stop.
$repoPrefix = ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd([char]92) + [char]92)
# Exact first: every run records the Start-Job host processes it starts (pid and start time) in .regress-jobs.json at the repository
# root (outside tmp, which is wiped; gitignored) and removes the file when it ends. A file found here is a killed run's: each
# recorded process that still runs, and is really that host (same pid, same start time, pwsh with -s), is stopped with its whole
# child tree (taskkill /T /F: its oml.exe servers and workers), and the file is removed.
$jobsFile = Join-Path $repoPrefix '.regress-jobs.json'
function Save-JobHosts {
  # The hosts are the pwsh -s children of this process; the ones recorded earlier stay in the file until the run ends.
  $now = @(Get-CimInstance Win32_Process -Filter "ParentProcessId = $PID" -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq 'pwsh.exe' -and "$($_.CommandLine)" -match '\s-s(\s|$)' })
  foreach ($h in $now) { $script:jobHosts["$($h.ProcessId)"] = $h.CreationDate.ToUniversalTime().Ticks }
  $rows = @(foreach ($k in $script:jobHosts.Keys) { [ordered]@{ pid = [int]$k; startTicks = [int64]$script:jobHosts[$k] } })
  Set-Content -LiteralPath $jobsFile -Value (ConvertTo-Json -InputObject @($rows) -Compress)
}
$jobHosts = @{}
if (Test-Path -LiteralPath $jobsFile) {
  $recorded = @(try { ConvertFrom-Json (Get-Content -LiteralPath $jobsFile -Raw) } catch { @() })
  $stoppedAny = $false
  foreach ($rec in $recorded) {
    $live = Get-CimInstance Win32_Process -Filter "ProcessId = $([int]$rec.pid)" -ErrorAction SilentlyContinue
    if ($live -and $live.Name -eq 'pwsh.exe' -and "$($live.CommandLine)" -match '\s-s(\s|$)' -and $live.CreationDate.ToUniversalTime().Ticks -eq [int64]$rec.startTicks) {
      & taskkill /T /F /PID $live.ProcessId 2>&1 | Out-Null
      Write-Host "note stopped the job host pid $($live.ProcessId) and its child processes: left by a killed earlier run"
      $stoppedAny = $true
    }
  }
  if (-not $stoppedAny) { Write-Host 'note found the job record of an earlier run; none of its processes still run' }
  Remove-Item -LiteralPath $jobsFile -Force -ErrorAction SilentlyContinue
}
$allProc = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue)
$byId = @{}; foreach ($proc in $allProc) { $byId[[int]$proc.ProcessId] = $proc }
foreach ($orphan in @($allProc | Where-Object { $_.Name -eq 'oml.exe' -and $_.ExecutablePath -and $_.ExecutablePath.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase) -and $_.ExecutablePath -notlike '*\tmp\release-*' })) {
  $parent = $byId[[int]$orphan.ParentProcessId]
  $jobHost = if ($parent -and $parent.Name -eq 'pwsh.exe' -and "$($parent.CommandLine)" -match '\s-s(\s|$)' -and -not $byId[[int]$parent.ParentProcessId]) { $parent } else { $null }
  if (-not ($orphan.ExecutablePath.StartsWith($tmp.TrimEnd([char]92) + [char]92, [StringComparison]::OrdinalIgnoreCase) -or $jobHost)) { continue }
  if ($jobHost) { Stop-Process -Id $jobHost.ProcessId -Force -ErrorAction SilentlyContinue }
  Stop-Process -Id $orphan.ProcessId -Force -ErrorAction SilentlyContinue; Write-Host "note stopped $($orphan.ExecutablePath) (pid $($orphan.ProcessId)): left by an interrupted earlier run"
}
foreach ($child in @(Get-ChildItem -LiteralPath $tmp -Force | Where-Object { $_.Name -notlike 'release-*' })) { Remove-TestFolder $child.FullName }
$base = Join-Path $tmp "base"; New-Item -ItemType Directory -Force $base | Out-Null
$env:TEMP = $tmp; $env:TMP = $tmp
# A developer's own settings must not change a unit: the variables that carry a setting (the profile's approvals and switches,
# author, flow layout, strict expressions, a Service Studio stand-in, hosts and logins, output) are cleared for the whole run, and the units that need one set it themselves. Where the process runs is the
# other way in: a project profile in the repository or any folder above it applies to every unit (they run below tmp), so
# the run stops and names the file. (-Warm writes its own, below, after this check.)
foreach ($name in 'OML_AUTHOR','OML_AUTO_APPROVE_INSTALL','OML_AUTO_APPROVE_DELETES','OML_AUTO_APPROVE_DATA','OML_AUTO_APPROVE_PUBLISH','OML_AUTO_APPROVE_REFERENCES','OML_COMMANDS_OFF','OML_FLOW_LAYOUT','OML_EXPR_STRICT','OML_STUDIO_URL','OML_STUDIO_PORT','OML_OUTPUT','OML_MEMORY_REMINDER','OML_LOG','OML_WARM','OML_SEARCH_SEMANTIC','OML_STORE_MAX_KB','OML_NO_CHAIN','OML_SCREENSHOT_MAX_WIDTH','OML_SCREENSHOT_MAX_HEIGHT','OML_TESTDATA_URL','OML_TESTDATA_KEY','OML_STUDIO_OPEN_WAIT','OML_GATED_APPROVED') {
  [Environment]::SetEnvironmentVariable($name, $null)
}
for ($up = [IO.DirectoryInfo]$tmp; $up; $up = $up.Parent) {
  foreach ($profile in '.oml\oml-config.json', '.oml\config.json') {
    $file = Join-Path $up.FullName $profile
    if (Test-Path -LiteralPath $file) {
      # The run config that Write-RunConfig (below) writes, left behind by a killed run: recognised by its exact content, removed.
      if ((Get-Content -LiteralPath $file -Raw) -match '^\s*\{ "performance\.warm": (true|false), "usage\.log": false(, "performance\.warmWorkers": \d+)? \}\s*$') {
        Remove-Item -LiteralPath $file -Force
        $dirLeft = Split-Path $file -Parent
        if (-not (Get-ChildItem -LiteralPath $dirLeft -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $dirLeft -Force -ErrorAction SilentlyContinue }
        Write-Host "note removed ${file}: the run config of an interrupted earlier run"
        continue
      }
      throw "A project profile applies to every unit: $file. It is not the run config of an earlier run, so it is yours. Move it away for the run: Remove-Item -LiteralPath '$file' (or run from a clone without it); the units must see the defaults."
    }
  }
}
# oml keeps all its state and caches in %LOCALAPPDATA%\oml-cli (maps, the read store, staged records, search and doc caches, the
# library, team rules, recent projects, the self-test record, the setup log, oml studio's folder, the Studio permit and its log,
# the browser session) and reads the old per-user config from %APPDATA%\oml-cli (src/Shared/Locations.cs; no variable moves a folder).
# So the run, and every unit below, has APPDATA, LOCALAPPDATA, TEMP and TMP of its own below tmp: nothing of the person's is read
# or written, and a unit that needs another unit's output makes it itself. The real folders are read with
# [Environment]::GetFolderPath, which a redirected variable does not move (regress-times.json, regress-passed.json, Get-RealLaunchState).
function Set-UnitFolders([string]$Root) {
  foreach ($d in 'appdata', 'localappdata') { New-Item -ItemType Directory -Force (Join-Path $Root $d) | Out-Null }
  $env:APPDATA = Join-Path $Root 'appdata'; $env:LOCALAPPDATA = Join-Path $Root 'localappdata'
}
# Every unit runs its commands cold, as they always did: what a unit checks (timing phases, the self-test record, process
# and file behavior) is the behavior of a fresh oml process, and no unit then depends on which other units keep a warm
# worker busy. warm-check turns warm workers on for its own commands and compares them with cold runs byte for byte.
# How: a run config at the repository root (Write-RunConfig, below) says performance.warm off and usage.log off for every
# command that runs in the repository or below tmp; a unit that makes a project of its own gives that project the same two
# settings (Set-TestConfig in lib.ps1), because only the nearest config counts. It is removed when the run ends.
# The person's Service Studio permit and its log (%LOCALAPPDATA%\oml-cli\studio-permit*) are never read or written by the suite: a unit that
# launches a stand-in gets no permit but its own, in its own LOCALAPPDATA. Together with the unit's own TEMP (a stand-in launch has its
# record and lock there) this keeps every launch of the run away from the machine's launch record, lock, permit and log; the end of
# the run checks it (the real files are read before the folders are redirected).
$realLaunchBefore = @(Get-RealLaunchState)
# The run config: warm workers and the usage log are project settings (performance.warm, usage.log), read from the folder the oml
# command runs in (nearest .oml/oml-config.json upwards from the current folder). Every unit runs from the repository root or from
# tmp\<unit> below it, so one config in the repository root says it for the whole suite: warm off (on with -Warm; -WarmWorkers N
# sets the pool size, src/Warm/WarmPool.cs) and the usage log off. It is written before the setup (the repository has no
# config: checked above) and removed when the run ends, also on an error or an exit. Units that make a project of their own
# give it the same two settings (Set-TestConfig), because only the nearest config counts.
$runConfigFile = $null; $runConfigDirMade = $false
function Write-RunConfig([string]$repoRoot) {
  $dir = Join-Path $repoRoot '.oml'; $file = Join-Path $dir 'oml-config.json'
  if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory $dir | Out-Null; $script:runConfigDirMade = $true }
  $pool = if ($WarmWorkers -ge 1) { ", `"performance.warmWorkers`": $WarmWorkers" } else { '' }
  Set-Content -LiteralPath $file -Value ("{ `"performance.warm`": $(if ($Warm) { 'true' } else { 'false' }), `"usage.log`": false$pool }")
  $script:runConfigFile = $file
}
function Remove-RunConfig {
  if ($script:runConfigFile) { Remove-Item -LiteralPath $script:runConfigFile -Force -ErrorAction SilentlyContinue; $script:runConfigFile = $null }
  if ($script:runConfigDirMade) { $d = Join-Path $repo '.oml'; if (-not (Get-ChildItem -LiteralPath $d -Force -ErrorAction SilentlyContinue)) { Remove-Item -LiteralPath $d -Force -ErrorAction SilentlyContinue }; $script:runConfigDirMade = $false }
}
$null = Register-EngineEvent -SourceIdentifier PowerShell.Exiting -Action { if ($script:runConfigFile) { Remove-Item -LiteralPath $script:runConfigFile -Force -ErrorAction SilentlyContinue } }
# Test what the sources say, never a stale build: an incremental build takes a few seconds when nothing changed.
$repo = Split-Path $tests -Parent
& dotnet build (Join-Path $repo 'src\OmlCli.csproj') -c Release --nologo -v q -clp:ErrorsOnly | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Build failed; nothing was tested.' }
Set-UnitFolders (New-Item -ItemType Directory -Force (Join-Path $tmp 'setup')).FullName   # the setup below, too, stays out of the person's folders
Write-RunConfig $repo
# A full run that passes on a clean tree records its commit; release.ps1 releases only a commit with such a record.
function TreeState { $c = (& git -C $repo rev-parse HEAD 2>$null); $d = @(& git -C $repo status --porcelain --untracked-files=no 2>$null); [pscustomobject]@{ Commit = $c; Clean = ($LASTEXITCODE -eq 0 -and $d.Count -eq 0) } }
$startState = TreeState
$fail = 0
if ($Smoke -and $Only) { throw '-Smoke and -Only cannot be combined: -Only names its own units.' }
if ($Tier -ne 'full' -and ($Smoke -or $Only)) { throw "-Tier $Tier names its own units: it cannot be combined with -Smoke or -Only." }
# What a unit's check script is asked to run: functional (no timing assertion), timing (only those) or all (the full suite).
$parts = switch ($Tier) { 'fast' { 'functional' } 'timing' { 'timing' } default { 'all' } }
# A run that is not the whole suite is never the release gate and leaves the recorded times alone.
$partial = [bool]($Smoke -or $Only -or $Warm -or $Tier -ne 'full')
# Timing assertions need a quiet machine: the timing tier runs one unit at a time unless -Throttle says otherwise.
if ($Tier -eq 'timing' -and -not $PSBoundParameters.ContainsKey('Throttle')) { $Throttle = 1 }

# --- Setup: the blank modules every unit starts from. ---
& $oml new (Join-Path $base "r0.oml") --name Reg --kind CrossDevice | Out-Null
& $oml new (Join-Path $base "s0.oml") --name RegSvc --kind Service | Out-Null
& $oml new (Join-Path $base "w0.oml") --name RegWeb --kind WebResponsive | Out-Null
& $oml new (Join-Path $base "references-producer-blank.oml") --name ReferenceProducer --kind CrossDevice | Out-Null
& $oml apply (Join-Path $base "references-producer-blank.oml") (Join-Path $tests 'references-producer.json') (Join-Path $base "references-producer.oml") | Out-Null
# references.json names this producer as tmp/references-producer.oml, relative to the repo root.
Copy-Item (Join-Path $base "references-producer.oml") $tmp
# Every fixture the units copy must exist now; a failed `oml new` or `apply` stops here with a clear message.
foreach ($fixture in 'r0.oml', 's0.oml', 'w0.oml', 'references-producer-blank.oml', 'references-producer.oml') {
  if (-not (Test-Path -LiteralPath (Join-Path $base $fixture) -PathType Leaf)) { throw "Setup did not build fixture $fixture in $base (oml new / apply failed). Build first: dotnet build src/OmlCli.csproj -c Release" }
}
& $oml --help | Out-Null; if ($LASTEXITCODE -ne 0) { $fail++; Write-Host "FAIL --help exit $LASTEXITCODE" } else { Write-Host "ok   --help" }
# `oml <command> --help` prints that command's usage, not the whole list.
$helpBad = @(foreach ($c in 'check', 'doc', 'apply', 'font', 'doctor', 'menu', 'image', 'dashboard') { $h = (& $oml $c --help) -join "`n"; if ($LASTEXITCODE -ne 0 -or $h -notmatch "oml $c" -or $h -match 'oml new ') { $c } })
if ($helpBad) { $fail++; Write-Host "FAIL command --help prints the global usage: $($helpBad -join ', ')" } else { Write-Host "ok   command --help" }
# A known command with missing arguments prints its own usage on stderr, with exit 2.
$usageBad = @(foreach ($c in 'describe', 'tree', 'apply', 'install', 'find') { $h = (& $oml $c 2>&1) -join "`n"; if ($LASTEXITCODE -ne 2 -or $h -notmatch "oml $c" -or $h -match 'oml new ') { $c } })
if ($usageBad) { $fail++; Write-Host "FAIL command with missing arguments prints the global usage: $($usageBad -join ', ')" } else { Write-Host "ok   command usage on missing arguments" }

# --- Code every unit gets before its body: helpers and the paths of its own work folder. ---
$preamble = @'
$global:TestKeepWork = [bool]$keepWork   # regress.ps1 -KeepTmp: Remove-TestWorkFolder (lib.ps1) leaves the unit's work folder
$reactive = Join-Path $tmp "r0.oml"; $service = Join-Path $tmp "s0.oml"; $web = Join-Path $tmp "w0.oml"
# sql/delete/static fixtures: exit code must be 0 too.
function Check-Fixture($fixture, $source) {
  $r = & $oml apply $source (Join-Path $tests $fixture) (Join-Path $tmp "out-$fixture.oml") | ConvertFrom-Json
  if ($LASTEXITCODE -ne 0 -or -not $r.saved -or $r.reopenNewErrors.Count -gt 0) { $global:fail++; Write-Host "FAIL $fixture"; Write-Host ($r | ConvertTo-Json -Depth 8) } else { Write-Host "ok   $fixture" }
  return $r
}
function Check-Case($fixture, $source) {
  $r = & $oml apply $source (Join-Path $tests $fixture) (Join-Path $tmp "out-$fixture.oml") 2>$null | ConvertFrom-Json
  if (-not $r.saved -or $r.reopenNewErrors.Count -gt 0) { $global:fail++; Write-Host "FAIL $fixture"; Write-Host ($r | ConvertTo-Json -Depth 8) } else { Write-Host "ok   $fixture" }
  return $r
}
'@

# --- What runs in each unit's process. ---
$runner = {
  param($name, $oml, $tests, $base, $work, $preamble, $bodyText, $publish, $warm, $warmRun, $parts, $keepWork)
  $ErrorActionPreference = 'Stop'
  Set-Location (Split-Path $tests -Parent)
  . (Join-Path $tests 'lib.ps1')
  Remove-TestFolder $work
  New-Item -ItemType Directory -Force $work | Out-Null
  Copy-Item (Join-Path $base '*.oml') $work
  $env:TEMP = $work; $env:TMP = $work
  foreach ($d in 'appdata', 'localappdata') { New-Item -ItemType Directory -Force (Join-Path $work $d) | Out-Null }
  $env:APPDATA = Join-Path $work 'appdata'; $env:LOCALAPPDATA = Join-Path $work 'localappdata'
  # In a -Warm run the run config says warm on; a unit that stays cold works in a folder whose own config says warm off.
  if ($warmRun -and -not $warm) { Set-TestConfig $work; Set-Location $work }
  # The self-test record the setup run wrote (its first command), so no unit's first command prints the "not checked on this machine
  # yet" line on stderr; the selftest unit checks the unrecorded case itself.
  $record = Join-Path (Split-Path $work -Parent) 'setup\localappdata\oml-cli\selftest-passed.txt'
  if ($name -ne 'selftest' -and (Test-Path -LiteralPath $record)) {
    New-Item -ItemType Directory -Force (Join-Path $env:LOCALAPPDATA 'oml-cli') | Out-Null
    Copy-Item -LiteralPath $record (Join-Path $env:LOCALAPPDATA 'oml-cli')
  }
  $tmp = $work
  $global:fail = 0
  $before = @(Get-ChildItem $work -Filter 'out-*.oml' | ForEach-Object Name)
  $lines = [System.Collections.Generic.List[object]]::new()
  try {
    . ([scriptblock]::Create($preamble))
    . ([scriptblock]::Create($bodyText)) *>&1 | ForEach-Object { $lines.Add($_) }
  } catch { $global:fail++; $lines.Add("FAIL ${name}: $_") }
  # A -Warm run starts workers by design (the run config says warm on): stop this unit's own, so the leak check at the end of the run stays meaningful.
  if ($warmRun) { Stop-OwnWarmWorkers }
  if ($publish) {
    Get-ChildItem $work -Filter 'out-*.oml' | Where-Object { $before -notcontains $_.Name } |
      ForEach-Object { Move-Item $_.FullName $base -Force }
  }
  [pscustomobject]@{ Name = $name; Fail = $global:fail; Text = ($lines | Out-String).TrimEnd() }
}

# --- The units, in the order their output is printed. ---
$units = [System.Collections.Generic.List[object]]::new()
# -Group: units of one group share something (a browser, the HKCU key, the stand-in Service Studio processes) and run at most
# $groupLimit[group] at a time; all other units run side by side, up to -Throttle at once.
# -Minutes: a unit that is long by design (speccode-check, about 35 min cold alone) gets its own limit, never below -UnitMinutes.
function Unit([string]$Name, [scriptblock]$Body, [string[]]$After = @(), [switch]$Publish, [string]$Group, [int]$Minutes = 0) {
  $units.Add([pscustomobject]@{ Name = $Name; Body = $Body.ToString(); After = $After; Publish = [bool]$Publish; Group = $Group; Job = $null; Started = $false; TimedOut = $false; Minutes = [math]::Max($Minutes, $UnitMinutes) })
}
$groupLimit = @{ browser = 3; hkcu = 1; launch = 1 }

# Real applications (OML_CORPUS or corpus.txt): no module may be skipped and no command may crash on them.
Unit 'corpus-check' {
  try { & (Join-Path $tests 'corpus-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL real applications: $_" }
}
Unit 'logic-check' {
  try { & (Join-Path $tests 'logic-check.ps1') $oml $tmp }
  catch { $global:fail++; Write-Host "FAIL extended logic checks: $_" }
}
Unit 'sql.json' -Publish { Check-Fixture 'sql.json' $reactive | Out-Null }
Unit 'delete.json' -Publish {
  $r = Check-Fixture 'delete.json' $reactive
  if (-not ($r.warnings -join ' ' -match 'public entity')) { $global:fail++; Write-Host 'FAIL public deletion warning' }
}
Unit 'static.json' -Publish { Check-Fixture 'static.json' $reactive | Out-Null }
# rules-check has about 100 applies in a row, the longest check: four units each run every 4th case.
$rulesBody = {
  try { & (Join-Path $tests 'rules-check.ps1') $oml $tmp -Part __PART__ -Parts 4 }
  catch { $global:fail++; Write-Host "FAIL production rules: $_" }
}
foreach ($part in 0..3) { Unit "rules-check-$($part + 1)" ([scriptblock]::Create($rulesBody.ToString().Replace('__PART__', $part))) }
Unit 'sql-delete-check' -After 'sql.json','delete.json' {
  try { & (Join-Path $tests 'sql-delete-check.ps1') $oml $tmp }
  catch { $global:fail++; Write-Host "FAIL SQL/delete checks: $_" }
}
Unit 'names-check' {
  try { & (Join-Path $tests 'names-check.ps1') -Oml $oml -Tmp $tmp; Write-Host 'ok   qualified names, ambiguity, find' }
  catch { $global:fail++; Write-Host "FAIL names checks: $_" }
}
Unit 'references-check' {
  try { & (Join-Path $tests 'references-check.ps1') $oml $tmp $reactive }
  catch { $global:fail++; Write-Host "FAIL references checks: $_" }
}
Unit 'logic.json' -Publish { Check-Case 'logic.json' $reactive | Out-Null }
Unit 'block.json' -Publish { Check-Case 'block.json' $reactive | Out-Null }
Unit 'service.json' -Publish { Check-Case 'service.json' $service | Out-Null }
Unit 'datamodel.json' -Publish { Check-Case 'datamodel.json' $reactive | Out-Null }
Unit 'edits.json' -Publish -After 'logic.json' { Check-Case 'edits.json' (Join-Path $tmp 'out-logic.json.oml') | Out-Null }
Unit 'queries.json' -Publish { Check-Case 'queries.json' $reactive | Out-Null }
Unit 'queries-check' -After 'queries.json' {
  $out = Join-Path $tmp 'out-queries.json.oml'
  if (Test-Path $out) {
    try { & (Join-Path $tests 'queries-check.ps1') $oml $out $reactive }
    catch { $global:fail++; Write-Host "FAIL queries wiring: $_" }
  }
}
Unit 'reapply-check' {
  try { & (Join-Path $tests 'reapply-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL re-apply checks: $_" }
}
Unit 'reuse-check' {
  try { & (Join-Path $tests 'reuse-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL reuse checks: $_" }
}
Unit 'public-check' {
  try { & (Join-Path $tests 'public-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL public setting checks: $_" }
}
Unit 'clash-check' {
  try { & (Join-Path $tests 'clash-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL name clash checks: $_" }
}
Unit 'api-check' {
  try { & (Join-Path $tests 'api-check.ps1') -Oml $oml }
  catch { $global:fail++; Write-Host "FAIL api checks: $_" }
}
Unit 'model-ops-check' {
  try { & (Join-Path $tests 'model-ops-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL generic model operations and official skill use cases: $_" }
}
Unit 'model-coverage-check' {
  try { & (Join-Path $tests 'model-coverage-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL model coverage checks: $_" }
}
Unit 'ui-update-check' {
  try { & (Join-Path $tests 'ui-update-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL ui update checks: $_" }
}
Unit 'data-check' {
  try { & (Join-Path $tests 'data-check.ps1') $oml $tmp }
  catch { $global:fail++; Write-Host "FAIL data checks: $_" }
}
Unit 'scaffold.json' -Publish { Check-Case 'scaffold.json' $reactive | Out-Null }
Unit 'rest.json' -Publish { Check-Case 'rest.json' $reactive | Out-Null }
Unit 'rest-check' -After 'rest.json' {
  $out = Join-Path $tmp 'out-rest.json.oml'
  if (Test-Path $out) {
    try { & (Join-Path $tests 'rest-check.ps1') $oml $out }
    catch { $global:fail++; Write-Host "FAIL REST wiring: $_" }
  }
}
Unit 'openapi-check' -After 'rest.json' {
  $out = Join-Path $tmp 'out-rest.json.oml'
  if (Test-Path $out) {
    try { & (Join-Path $tests 'openapi-check.ps1') $oml $out }
    catch { $global:fail++; Write-Host "FAIL OpenAPI: $_" }
  }
}
Unit 'platform.json' -Publish { Check-Case 'platform.json' $reactive | Out-Null }
Unit 'web.json' -Publish { Check-Case 'web.json' $web | Out-Null }
Unit 'references.json' -Publish { Check-Case 'references.json' $reactive | Out-Null }
Unit 'improvements-check' {
  try { & (Join-Path $tests 'improvements-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL 1.21.1 improvements: $_" }
}
Unit 'edits-check' -After 'logic.json','edits.json' {
  try { & (Join-Path $tests "edits-check.ps1") -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL edits checks: $_" }
}
Unit 'flowlayout-check' -After 'logic.json','service.json','platform.json','web.json' {
  try { & (Join-Path $tests 'flowlayout-check.ps1') $oml $tmp }
  catch { $global:fail++; Write-Host "FAIL flow layout checks: $_" }
}
Unit 'tidy-check' {
  try { & (Join-Path $tests 'tidy-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL tidy checks: $_" }
}
Unit 'inspect-check' {
  try { & (Join-Path $tests "inspect-check.ps1") -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL inspect checks: $_" }
}
# inspect --only equals those keys of a full inspect (two oml batch calls, about 20 s).
Unit 'inspect-only-check' {
  try { & (Join-Path $tests "inspect-only-check.ps1") -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL inspect --only checks: $_" }
}
Unit 'describe-check' {
  try { & (Join-Path $tests "describe-check.ps1") -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL describe checks: $_" }
}
Unit 'export-check' {
  try { & (Join-Path $tests "export-check.ps1") -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL export checks: $_" }
}
Unit 'query-check' {
  try { & (Join-Path $tests "query-check.ps1") -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL query checks: $_" }
}
Unit 'paths-check' {
  try { & (Join-Path $tests "paths-check.ps1") -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL element paths: $_" }
}
Unit 'readers-check' {
  try { & (Join-Path $tests "readers-check.ps1") -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL readers: $_" }
}
# Every fixture output reads without unreadable parts (recipe outputs: in recipes-check).
Unit 'unreadable-check' -After 'sql.json','delete.json','static.json','logic.json','block.json','service.json','datamodel.json','edits.json','queries.json','scaffold.json','rest.json','platform.json','web.json','references.json' {
  try { & (Join-Path $tests "no-unreadable.ps1") -Oml $oml -Modules @(Get-ChildItem $tmp -Filter 'out-*.oml' | ForEach-Object FullName) -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL unreadable parts in fixture outputs: $_" }
}
Unit 'history-check' {
  try { & (Join-Path $tests 'history-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL history checks: $_" }
}
Unit 'turns-check' {
  try { & (Join-Path $tests 'turns-check.ps1') $oml $tmp }
  catch { $global:fail++; Write-Host "FAIL turns checks: $_" }
}
Unit 'run-check' {
  try { & (Join-Path $tests 'run-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL run checks: $_" }
}
Unit 'batch-check' {
  try { & (Join-Path $tests 'batch-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL batch checks: $_" }
}
Unit 'traditional-check' {
  try { & (Join-Path $tests 'traditional-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL Traditional Web checks: $_" }
}
Unit 'inplace-check' {
  try { & (Join-Path $tests 'inplace-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL apply in place checks: $_" }
}
# platform-guard-check: oml never changes a module of an OutSystems application (apply/tidy in place, install, publish, references).
Unit 'platform-guard-check' {
  try { & (Join-Path $tests 'platform-guard-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL platform guard checks: $_" }
}
Unit 'profile-next-check' {
  try { & (Join-Path $tests 'profile-next-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL profile next-step checks: $_" }
}
Unit 'feedback-check' {
  try { & (Join-Path $tests 'feedback-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL feedback fixes checks: $_" }
}
# commands-check reads HKCU (menu explorer --status twice), so it runs apart from setup-check, which writes there.
Unit 'commands-check' -Group hkcu {
  try { & (Join-Path $tests 'commands-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL commands checks: $_" }
}
# crash-check: an unhandled exception ends an oml process with one JSON line on stderr and never starts Service Studio's crash handler.
Unit 'crash-check' {
  try { & (Join-Path $tests 'crash-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL crash checks: $_" }
}
Unit 'mcp-check' {
  try { & (Join-Path $tests 'mcp-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL mcp checks: $_" }
}
# unit-tests: the xUnit project tests/OmlCli.Tests (pure logic; no oml.exe, no Service Studio, no network).
Unit 'unit-tests' {
  try { & (Join-Path $tests 'unit-tests-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL unit tests: $_" }
}
# select-check: --select <path> (unit tests of the parser, then the CLI, batch, mcp and code routes; code skips without Python).
Unit 'select-check' {
  try { & (Join-Path $tests 'select-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL select checks: $_" }
}
# out-check: --out <file> (the CLI, batch and mcp routes) and oml mcp's automatic save of a big answer (mcp.maxAnswerKb).
Unit 'out-check' {
  try { & (Join-Path $tests 'out-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL out checks: $_" }
}
# The Spec Kit extension in speckit/: manifest, command files, hooks, the oml commands they name, token budgets, packaging.
Unit 'speckit-check' {
  try { & (Join-Path $tests 'speckit-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL speckit checks: $_" }
}
Unit 'plugin-check' {
  try { & (Join-Path $tests 'plugin-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL plugin checks: $_" }
}
Unit 'timings-check' {
  try { & (Join-Path $tests 'timings-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL timings checks: $_" }
}
# warm-check starts warm workers of this build for its own commands and stops them at the end (the other units run cold).
Unit 'warm-check' {
  try { & (Join-Path $tests 'warm-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL warm checks: $_" }
}
# warm-fresh-check: workers on a fresh install: the dotnet tool layout (no oml.exe, the worker runs as dotnet oml.dll), an
# empty state folder (the worker runs the self-test itself), and the reason oml warm gives when none can run.
Unit 'warm-fresh-check' {
  try { & (Join-Path $tests 'warm-fresh-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL warm fresh checks: $_" }
}
Unit 'encoding-check' {
  try { & (Join-Path $tests 'encoding-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL encoding checks: $_" }
}
Unit 'content-check' {
  try { & (Join-Path $tests 'content-check.ps1') $oml $tmp $reactive }
  catch { $global:fail++; Write-Host "FAIL content checks: $_" }
}
# code-check runs the code-mode runtime in codemode/ with Python 3.9+ (skips without it); its oml calls go to oml mcp.
Unit 'code-check' {
  try { & (Join-Path $tests 'code-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL code checks: $_" }
}
# qa-replay-check drives a real browser window against a local page; one browser at a time.
Unit 'qa-replay-check' -Group browser {
  try { & (Join-Path $tests 'qa-replay-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL qa replay checks: $_" }
}
# accounts-check logs in by role on a local login page in a real browser.
Unit 'accounts-check' -Group browser {
  try { & (Join-Path $tests 'accounts-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL accounts checks: $_" }
}
# qa-attach-check starts a browser of its own with remote debugging and attaches to it (--attach, handoff, raw).
Unit 'qa-attach-check' -Group browser {
  try { & (Join-Path $tests 'qa-attach-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL qa attach checks: $_" }
}
# browser-e2e-check: oml browser's role, label, testid, text, frame and shadow locators on pages served from 127.0.0.1 (cases ported from e2e and Playwright).
Unit 'browser-e2e-check' -Group browser {
  try { & (Join-Path $tests 'browser-e2e-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL browser e2e checks: $_" }
}
# browser-record-check: oml browser record end to end in a window on a desktop of its own: clicks, text and choices in the page and in iframes of every kind become a script that replays.
Unit 'browser-record-check' -Group browser {
  try { & (Join-Path $tests 'browser-record-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL browser record checks: $_" }
}
# browser-shot-check: expect screenshot (baselines, masks, tolerances, clip, target, --update-snapshots, --strict-cache) and the PNG reader and pixel compare of tests/ShotTests.
Unit 'browser-shot-check' -Group browser {
  try { & (Join-Path $tests 'browser-shot-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL browser shot checks: $_" }
}
# browser-cache-check: agent steps ({"act": ...}) recorded by browser do and by the recorder snippet, replayed with no agent, --strict-cache, secrets, stale, truncation.
Unit 'browser-cache-check' -Group browser {
  try { & (Join-Path $tests 'browser-cache-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL browser cache checks: $_" }
}
Unit 'aliases-check' {
  try { & (Join-Path $tests 'aliases-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL aliases checks: $_" }
}
Unit 'log-check' {
  try { & (Join-Path $tests 'log-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL log checks: $_" }
}
# studio-check starts its own mock of Service Studio's MCP server (an early build and a newer one); no Service Studio needed.
Unit 'studio-check' -Group launch {
  try { & (Join-Path $tests 'studio-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL studio checks: $_" }
}
# studio-addin-check starts its own mock of oml studio (oml's part inside Service Studio); a part builds a map (Service
# Studio's libraries) and one starts a fake ServiceStudio.exe with the real add-on (oml studio start).
Unit 'studio-addin-check' -Group launch {
  try { & (Join-Path $tests 'studio-addin-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL studio-addin checks: $_" }
}
# studio-permit-check: oml studio permit (the person lets their agent start Service Studio and open files in it on one environment until a time):
# the guard without a permit, who may make one, the 24 hour limit, expiry, revoke, a damaged file, the environment match, the log, the 3-in-10-minutes limit.
# A stand-in launcher and a stand-in ServiceStudio.exe (ping.exe under that name); no Service Studio is started.
Unit 'studio-permit-check' -Group launch {
  try { & (Join-Path $tests 'studio-permit-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL studio permit checks: $_ $($_.InvocationInfo.PositionMessage)" }
}
# studio-detach-check: Service Studio started by oml studio start (a fake host) outlives a terminal whose kill-on-close job is closed.
Unit 'studio-detach-check' -Group launch {
  try { & (Join-Path $tests 'studio-detach-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL studio detach checks: $_ $($_.InvocationInfo.PositionMessage)" }
}
# studio-refs-check: oml studio status (the update canary), uses (references and uses in one answer) and layout, against the same mock; the uses
# part builds a map (Service Studio's libraries).
Unit 'studio-refs-check' {
  try { & (Join-Path $tests 'studio-refs-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL studio-refs checks: $_" }
}
# studio-verdict-check: the same mock of oml studio, for Service Studio's own verdict (oml studio check); it loads
# modules (Service Studio's libraries).
Unit 'studio-verdict-check' {
  try { & (Join-Path $tests 'studio-verdict-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL studio-verdict checks: $_" }
}
# watch-check runs oml watch against the same mock of oml studio: the baseline, a changed and a new module, no change, --app, commands.studio off.
Unit 'watch-check' {
  try { & (Join-Path $tests 'watch-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL watch checks: $_" }
}
# studio-addin-smoke builds oml studio (studio/) and checks it with no Service Studio: the hook in a fake process named
# ServiceStudio, the HTTP and MCP surface, argument checks (studio/tests/smoke.ps1); then that the installed Service
# Studio still has the members its tools resolve, without starting it (studio/tests/servicestudio-check.ps1).
Unit 'studio-addin-smoke' {
  try {
    $smoke = & pwsh -NoProfile -File (Join-Path $tests '..\studio\tests\smoke.ps1') -Work (Join-Path $tmp 'studio-addin-smoke') 2>&1
    if ($LASTEXITCODE -ne 0) { $global:fail++; Write-Host "FAIL studio-addin smoke: $(($smoke | Where-Object { "$_" -match '^FAIL' }) -join '; ') $($smoke | Select-Object -Last 3)" }
    else { Write-Host "ok   studio-addin smoke: $(@($smoke | Where-Object { "$_" -match '^ok ' }).Count) checks" }
    $ss = & pwsh -NoProfile -File (Join-Path $tests '..\studio\tests\servicestudio-check.ps1') 2>&1
    if ($LASTEXITCODE -eq 2) { Write-Host "skip studio-addin servicestudio-check: $($ss -join ' ')" }
    elseif ($LASTEXITCODE -ne 0) { $global:fail++; Write-Host "FAIL studio-addin servicestudio-check: $($ss -join ' ')" }
    else { Write-Host 'ok   studio-addin servicestudio-check: every capability resolves in the installed Service Studio' }
  } catch { $global:fail++; Write-Host "FAIL studio-addin smoke: $_" }
}
# studio-traps-check: the same mock with its traps scenario (reference rows, a blocked publish, the live-read snapshot race).
Unit 'studio-traps-check' {
  try { & (Join-Path $tests 'studio-traps-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL studio traps checks: $_" }
}
# studio-timeouts-check: per-call waits from Service Studio's Settings.xml (a fake one under a redirected LOCALAPPDATA), the OML_TOOL_* messages, the doctor lines.
Unit 'studio-timeouts-check' {
  try { & (Join-Path $tests 'studio-timeouts-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts } catch { $global:fail++; Write-Host "FAIL studio timeouts checks: $_" }
}
Unit 'pull-check' {
  try { & (Join-Path $tests "pull-check.ps1") -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL pull checks: $_" }
}
Unit 'validate-check' {
  try { & (Join-Path $tests 'validate-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL validate checks: $_" }
}
Unit 'doctor-check' {
  try { & (Join-Path $tests 'doctor-check.ps1') -Oml $oml } catch { $global:fail++; Write-Host "FAIL doctor checks: $_" }
}
Unit 'recipes-check' {
  try { & (Join-Path $tests 'recipes-check.ps1') -Oml $oml }
  catch { $global:fail++; Write-Host "FAIL recipes checks: $_" }
}
Unit 'multipart-apply-check' {
  try { & (Join-Path $tests 'multipart-apply-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL multipart apply checks: $_" }
}
Unit 'spec-check' {
  try { & (Join-Path $tests 'spec-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL spec checks: $_" }
}
Unit 'doc-check' {
  try { & (Join-Path $tests 'doc-check.ps1') -Oml $oml -Tmp $tmp -Module $reactive }
  catch { $global:fail++; Write-Host "FAIL doc checks: $_" }
}
Unit 'search-check' {
  try { & (Join-Path $tests 'search-check.ps1') -Oml $oml -Tmp $tmp -Module $reactive -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL search checks: $_" }
}
# The read store: describe and find --text from a module's store equal live reading byte for byte; stale and damaged stores.
Unit 'store-check' {
  try { & (Join-Path $tests 'store-check.ps1') -Oml $oml -Tmp $tmp -Module $reactive }
  catch { $global:fail++; Write-Host "FAIL store checks: $_" }
}
Unit 'doc-read-check' {
  try { & (Join-Path $tests 'doc-read-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL doc read checks: $_" }
}
Unit 'migrate-check' {
  try { & (Join-Path $tests 'migrate-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL migrate checks: $_" }
}
Unit 'hooks-check' {
  try { & (Join-Path $tests 'hooks-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL hooks checks: $_" }
}
Unit 'context-check' {
  try { & (Join-Path $tests 'context-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL context checks: $_" }
}
Unit 'agents-check' {
  try { & (Join-Path $tests 'agents-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL agents checks: $_" }
}
Unit 'prompts-check' {
  try { & (Join-Path $tests 'prompts-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL prompts checks: $_" }
}
Unit 'memory-check' {
  if ($parts -ne 'timing') {
    foreach ($check in 'memory-evidence-check', 'memory-retention-check', 'memory-intent') {
      try { & (Join-Path $tests "$check.ps1") -Oml $oml -Tmp $tmp }
      catch { $global:fail++; Write-Host "FAIL ${check}: $_" }
    }
  }
  try { & (Join-Path $tests 'memory-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL memory checks: $_" }
}
Unit 'create-check' {
  try { & (Join-Path $tests 'create-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL create checks: $_" }
}
Unit 'oap-check' {
  try { & (Join-Path $tests 'oap-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL oap checks: $_" }
}
Unit 'config-check' {
  try { & (Join-Path $tests 'config-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL config checks: $_" }
}
Unit 'gate-check' {
  try { & (Join-Path $tests 'gate-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL gate checks: $_" }
}
Unit 'prompt-check' {
  try { & (Join-Path $tests 'prompt-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL prompt checks: $_" }
}
Unit 'testdata-check' {
  try { & (Join-Path $tests 'testdata-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL test data checks: $_" }
}
Unit 'scenarios-check' {
  try { & (Join-Path $tests 'scenarios-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL scenarios checks: $_" }
}
Unit 'map-check' {
  try { & (Join-Path $tests 'map-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL map checks: $_" }
}
Unit 'impact-check' {
  try { & (Join-Path $tests 'impact-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL impact checks: $_" }
}
Unit 'evolve-check' {
  try { & (Join-Path $tests 'evolve-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL evolve checks: $_" }
}
# upskill-check: oml upskill collect on a made-up home folder (five harnesses, another project, patterns, masks, limits, --write, exit codes).
Unit 'upskill-check' {
  try { & (Join-Path $tests 'upskill-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL upskill checks: $_" }
}
Unit 'afk-check' {
  try { & (Join-Path $tests 'afk-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL afk checks: $_" }
}
Unit 'library-check' {
  try { & (Join-Path $tests 'library-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL library checks: $_" }
}
Unit 'skills-check' {
  try { & (Join-Path $tests 'skills-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL skills checks: $_" }
}
Unit 'skills-sync-check' {
  try { & (Join-Path $tests 'skills-sync-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL skills sync checks: $_" }
}
Unit 'doctor-install-check' {
  try { & (Join-Path $tests 'doctor-install-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL doctor --install checks: $_" }
}
Unit 'qa-check' {
  try { & (Join-Path $tests 'qa-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL qa checks: $_" }
}
Unit 'terminal-check' {
  try { & (Join-Path $tests 'terminal-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL terminal checks: $_" }
}
Unit 'menu-check' {
  try { & (Join-Path $tests 'menu-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL menu checks: $_" }
}
Unit 'parsers-check' {
  try { & (Join-Path $tests 'parsers-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL parsers checks: $_" }
}
Unit 'packages-check' {
  try { & (Join-Path $tests "packages-check.ps1") -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL packages checks: $_" }
}
Unit 'assets-check' {
  try { & (Join-Path $tests 'assets-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL assets checks: $_" }
}
Unit 'image-check' -Group browser {
  try { & (Join-Path $tests 'image-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts } catch { $global:fail++; Write-Host "FAIL image checks: $_" }
}
Unit 'architecture-check' {
  try { & (Join-Path $tests 'architecture-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL architecture checks: $_" }
}
Unit 'check-check' {
  try { & (Join-Path $tests 'check-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts } catch { $global:fail++; Write-Host "FAIL check checks: $_" }
}
# check's flat output equals 2.2.2's (tests/check-golden.json) on the fixtures; one oml batch, about 15 s.
Unit 'check-golden-check' {
  try { & (Join-Path $tests 'check-golden-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL check golden checks: $_" }
}
# Every command's --help, one argument error and one success path, byte for byte against tests/golden (stdout, stderr, exit code; the
# normaliser is described in the header of golden-check.ps1). About 1 min. A change that is meant to change an output re-records it:
# pwsh tests/golden-check.ps1 -Update -Only <command>.
Unit 'golden-check' {
  try { & (Join-Path $tests 'golden-check.ps1') -Oml $oml -Tmp $tmp -Throttle 4 } catch { $global:fail++; Write-Host "FAIL golden outputs: $_" }
}
# The lists of query, openapi and new --templates in the same order in six separate processes (the model's sets come in a
# different order in each). About 15 s.
Unit 'order-check' {
  try { & (Join-Path $tests 'order-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL list order: $_" }
}
# Representative commands under tr-TR, de-DE and ar-SA against the invariant culture. Fails only on a difference that is not in
# tests/golden/culture-known.txt, so that the culture fixes can drive the list to zero. About 1 min.
Unit 'culture-check' {
  try { & (Join-Path $tests 'culture-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL culture differences: $_" }
}
Unit 'review-check' {
  try { & (Join-Path $tests 'review-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL review checks: $_" }
}
Unit 'style-conflicts-check' -Group browser {
  try { & (Join-Path $tests 'style-conflicts-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL style conflicts checks: $_" }
}
Unit 'test-scaffold-check' {
  try { & (Join-Path $tests 'test-scaffold-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL test bdd: $_" }
}
Unit 'architecture-page-check' -Group browser {
  try { & (Join-Path $tests 'architecture-page-check.ps1') -Oml $oml -Tmp $tmp -Parts $parts }
  catch { $global:fail++; Write-Host "FAIL architecture page: $_" }
}
Unit 'check-page-check' -Group browser {
  try { & (Join-Path $tests 'check-page-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL check page: $_" }
}
Unit 'review-page-check' -Group browser {
  try { & (Join-Path $tests 'review-check.ps1') -Oml $oml -Tmp $tmp -Page }
  catch { $global:fail++; Write-Host "FAIL review page: $_" }
}
Unit 'badinput-check' { try { & (Join-Path $tests 'badinput-check.ps1') -Oml $oml -Tmp $tmp } catch { $global:fail++; Write-Host "FAIL badinput checks: $_" } }
Unit 'dashboard-check' -Group browser {
  try { & (Join-Path $tests 'dashboard-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL dashboard checks: $_" }
}
Unit 'setup-check' -Group hkcu -After 'rest.json' {
  try { & (Join-Path $tests 'setup-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL setup checks: $_" }
}
Unit 'affected-map-check' {
  try { & (Join-Path $tests 'affected-map-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL affected map: $_" }
}
# structure-check: the launcher, OmlCli.Core and OmlCli.Shared reference each other only as designed; no file is built twice.
Unit 'structure-check' {
  try { & (Join-Path $tests 'structure-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL structure: $_" }
}
Unit 'format-check' {
  try { & (Join-Path $tests 'format-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL format check: $_" }
}
Unit 'selftest' {
  try { & (Join-Path $tests 'selftest-check.ps1') -Oml $oml -Tmp $tmp }
  catch { $global:fail++; Write-Host "FAIL self-test on an unrecorded build: $_" }
  & $oml doctor --selftest --show | ConvertFrom-Json | ForEach-Object { if (-not $_.passed) { $global:fail++; Write-Host "FAIL selftest"; Write-Host ($_ | ConvertTo-Json -Depth 8) } else { Write-Host "ok   selftest" } }
}

# --- -Warm: units that stay cold because they test a fresh process (found by running every unit warm: see the reasons). ---
$coldUnits = @(
  'timings-check'   # reports the phases of a fresh process (startup, serviceStudioInit, load); a warm worker has no such phases
)
# --- Smoke tier: -Smoke keeps only the quick units. The fixtures (tmp\base) are built once above, as for the full run. ---
# Chosen for speed and breadth: text and parser checks, the spec and doc tooling, hooks, the usage log, encoding, and a few apply fixtures.
$smokeUnits = 'improvements-check', 'corpus-check', 'map-check', 'scenarios-check', 'logic.json', 'service.json', 'web.json', 'datamodel.json', 'edits.json', 'edits-check', 'names-check', 'validate-check', 'parsers-check', 'encoding-check',
  'hooks-check', 'agents-check', 'prompts-check', 'migrate-check', 'spec-check', 'doc-check', 'evolve-check', 'upskill-check', 'inspect-check', 'inspect-only-check', 'check-golden-check', 'turns-check', 'log-check', 'aliases-check'
# Every unit, before -Smoke (or a tier) narrows $units: the tier lists are checked against all of them.
$allUnits = @($units)
if ($Smoke) {
  $unknown = @($smokeUnits | Where-Object { $n = $_; -not ($units | Where-Object { $_.Name -eq $n }) })
  if ($unknown) { throw "-Smoke names units that do not exist: $($unknown -join ', ')" }
  $units = [System.Collections.Generic.List[object]]@($units | Where-Object { $smokeUnits -contains $_.Name })
  $missing = @($units | ForEach-Object { $_.After } | Where-Object { $_ } | Where-Object { $a = $_; -not ($units | Where-Object { $_.Name -eq $a }) } | Select-Object -Unique)
  if ($missing) { throw "-Smoke units wait for units that are not in the smoke tier: $($missing -join ', ')" }
  Write-Host ("smoke tier: {0} of the units" -f $units.Count)
}
# --- -Tier fast: the units for every change (about 3 minutes on a 32-thread machine, behaviour only, no timing assertion). ---
# One place, one reason each. Chosen by what a change to src can break first: the apply engine on every fixture, every command's
# recorded output, the unit tests, the structure and format rules, and the text, spec and config checks that take seconds. Left out:
# units over about 60 s with the fast tier running beside them (check-check, paths-check, recipes-check, model-ops-check and
# reapply-check each take 5 to 8 minutes; browsers, Service Studio stand-ins, rules-check, memory, store, review, edits-check
# and the like), which the full run keeps. A unit's -After units are added by the selection.
$fastUnits = [ordered]@{
  'unit-tests'            = 'xUnit logic: parsers, validators, config, map queries, migrate decisions'
  'golden-check'          = 'every command: --help, one argument error and one success path, byte for byte'
  'structure-check'       = 'project references, namespaces and the Core seam (2 s)'
  'format-check'          = 'whitespace and style as .editorconfig says'
  'affected-map-check'    = 'affected-map.json still covers every tracked file and unit'
  'sql.json'              = 'apply fixture: SQL nodes'
  'delete.json'           = 'apply fixture: deletions and the public-entity warning'
  'static.json'           = 'apply fixture: static entities'
  'logic.json'            = 'apply fixture: flows and expressions'
  'block.json'            = 'apply fixture: blocks'
  'service.json'          = 'apply fixture: service actions'
  'datamodel.json'        = 'apply fixture: the data model'
  'edits.json'            = 'apply fixture: edit operations on an existing module'
  'queries.json'          = 'apply fixture: aggregates and queries'
  'scaffold.json'         = 'apply fixture: scaffolded screens'
  'rest.json'             = 'apply fixture: REST'
  'platform.json'         = 'apply fixture: platform elements'
  'web.json'              = 'apply fixture: Traditional web'
  'references.json'       = 'apply fixture: references to a producer'
  'rest-check'            = 'REST consumers and producers on the rest.json output'
  'openapi-check'         = 'OpenAPI export and import on the rest.json output'
  'queries-check'         = 'group sort and mapped columns on the queries.json output'
  'validate-check'        = 'validate: summary first, every sample names its module and owner'
  'spec-check'            = 'spec keys, shape check and JSON Schema (no timing)'
  'doc-check'             = 'oml doc and explain-warning: topics, sections, warning lookups, size budgets of the skill files (6 fixes)'
  'search-check'          = 'doc, spec and find --text search: benchmark against baselines, edge cases (no timing)'
  'config-check'          = 'work-style presets, the plain summary, settings'
  'gate-check'            = 'a commands.* switch that is off stays off on every route'
  'create-check'          = 'oml create: layout, memory, skill, .gitignore, PROJECT.md'
  'doctor-check'          = 'oml doctor: JSON shape, checks that must pass, failure and warning cases'
  'doctor-install-check'  = 'oml doctor --install: shape and the simulated missing-thing cases (no timing)'
  'api-check'             = 'oml model-types: usage, useful types, matches on this build'
  'prompt-check'          = 'questions for a person: hooks install, config set, skills add'
  'prompts-check'         = 'the three prompts a person pastes into an agent'
  'speckit-check'         = 'the Spec Kit extension files and their keys'
  'menu-check'            = 'oml menu: terminal only, changes nothing for agents'
  'pull-check'            = 'oml pull: what runs before connecting to Service Studio'
  'migrate-check'         = 'oml migrate: the refusals that need no module'
  'qa-check'              = 'oml browser: usage and every refusal before a browser starts'
  'plugin-check'          = 'oml plugin export and the pack and install scripts'
  'upskill-check'         = 'upskill collect: the mechanical half, on a made-up home folder'
  'evolve-check'          = 'the learning loop: usage-log fields, recall by usefulness, traps'
  'model-coverage-check'  = 'the Model API coverage map matches this oml and this Service Studio build'
  'skills-check'          = 'company skills: add, list, doc, search with company hits first'
  'impact-check'          = 'oml map impact: the plain report for people, on a hand-written map'
  'library-check'         = 'oml outsystems-docs and doc --search --library, offline'
  'doc-read-check'        = 'oml doc read and documents in doc --search --in (the parser)'
  'agents-check'          = 'oml agents: the review agent as files for each harness'
  'scenarios-check'       = 'oml test scenarios on a source module and a staged copy'
  'check-golden-check'    = 'oml check output equals 2.2.2 on the fixtures'
  'hooks-check'           = 'oml hooks: the pre-tool decisions'
  'aliases-check'         = 'removed legacy command names are gone'
  'log-check'             = 'the usage log and oml log summary'
  'commands-check'        = 'canonical commands and the grouped help'
  'parsers-check'         = 'oml header, expression, explain-warning --catalog, app check'
  'context-check'         = 'oml context and the context that rides along'
  'oap-check'             = 'an application package where a module is expected'
  'mcp-check'             = 'oml mcp on stdio: protocol, refusals, parallel reads, warm workers (no timing)'
  'map-check'             = 'oml map on two modules: links, who writes and reads what (4 fixes)'
  'studio-traps-check'    = 'the Service Studio MCP client on three traps, against the mock'
  'studio-verdict-check'  = 'Service Studio''s own verdict, against the stand-in'
}
# -Tier timing: the units whose check script takes -Parts and has timing assertions, with what is timed. Each runs alone.
$timingUnits = [ordered]@{
  'run-check'              = 'five processes against one oml batch run; a cached describe is faster'
  'mcp-check'              = 'five calls through oml mcp are 3 times faster than five processes'
  'warm-check'             = 'a second warm call is 3 times faster than a cold one'
  'memory-check'           = 'recall speed at 1k and 10k records (a kept index opens faster than a rebuild)'
  'search-check'           = 'index build and query time, a 400-word query, end to end doc --search'
  'spec-check'             = 'oml spec check on the largest recipe under 1 s'
  'image-check'            = 'a 1024 px trace and a huge ICO claim under 5 s'
  'doctor-install-check'   = 'oml doctor --install in under 8 s'
  'check-check'            = 'oml check of one module in under 10 s'
  'architecture-page-check' = 'a 100 and a 300 module architecture page render in under 10 s'
  'browser-e2e-check'      = 'cases that must fail within maxMs'
  'studio-timeouts-check'  = 'a hung Service Studio is waited for read timeout plus 30 s'
}
# A unit takes -Parts exactly when it is in $timingUnits: the two must not drift apart.
$partsUnits = @($allUnits | Where-Object { $_.Body -match '-Parts \$parts' } | ForEach-Object Name)
$drift = @(@($partsUnits | Where-Object { $_ -notin $timingUnits.Keys }) + @($timingUnits.Keys | Where-Object { $_ -notin $partsUnits }))
if ($drift) { throw "`$timingUnits and the units that pass -Parts differ: $($drift -join ', ')" }
foreach ($list in $fastUnits, $timingUnits) {
  $unknownTier = @($list.Keys | Where-Object { $n = $_; -not ($allUnits | Where-Object { $_.Name -eq $n }) })
  if ($unknownTier) { throw "A tier names units that do not exist: $($unknownTier -join ', ')" }
}
# --- -Only (and the tiers): the named units and, transitively, the units their -After lists wait for. ---
function Get-Distance([string]$a, [string]$b) {
  $d = New-Object 'int[,]' ($a.Length + 1), ($b.Length + 1)
  for ($i = 0; $i -le $a.Length; $i++) { $d[$i, 0] = $i }; for ($j = 0; $j -le $b.Length; $j++) { $d[0, $j] = $j }
  for ($i = 1; $i -le $a.Length; $i++) { for ($j = 1; $j -le $b.Length; $j++) {
    $d[$i, $j] = [math]::Min([math]::Min($d[($i - 1), $j] + 1, $d[$i, ($j - 1)] + 1), $d[($i - 1), ($j - 1)] + $(if ($a[$i - 1] -eq $b[$j - 1]) { 0 } else { 1 })) } }
  return $d[$a.Length, $b.Length]
}
if ($Tier -eq 'fast') { $Only = @($fastUnits.Keys) } elseif ($Tier -eq 'timing') { $Only = @($timingUnits.Keys) }
if ($Only) {
  $names = @($Only | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
  $bad = @($names | Where-Object { $n = $_; -not ($units | Where-Object { $_.Name -eq $n }) })
  if ($bad) {
    foreach ($b in $bad) {
      $near = @($units | ForEach-Object Name | Sort-Object { $n = $_; if ($n -like "*$b*" -or $b -like "*$n*") { -1 } else { Get-Distance $b $n } } | Select-Object -First 4)
      Write-Host "unknown unit '$b'. Closest: $($near -join ', ')"
    }
    exit 2
  }
  $want = [System.Collections.Generic.HashSet[string]]::new([string[]]$names); $queue = [System.Collections.Generic.Queue[string]]::new([string[]]$names)
  while ($queue.Count) { $n = $queue.Dequeue(); foreach ($a in @($units | Where-Object { $_.Name -eq $n } | ForEach-Object { $_.After })) { if ($a -and $want.Add($a)) { $queue.Enqueue($a) } } }
  $units = [System.Collections.Generic.List[object]]@($units | Where-Object { $want.Contains($_.Name) })
  if ($Tier -eq 'full') { Write-Host ("only: {0} ({1} units with what they wait for)" -f ($names -join ', '), $units.Count) }
  else { Write-Host ("{0} tier: {1} units (with what they wait for); timing assertions {2}" -f $Tier, $units.Count, $(if ($Tier -eq 'fast') { 'off' } else { 'on, one unit at a time' })) }
}
# --- Scheduler. ---
$done = @{}
$nextPrint = 0
function Flush-Output {
  while ($script:nextPrint -lt $units.Count -and $done.ContainsKey($units[$script:nextPrint].Name)) {
    $r = $done[$units[$script:nextPrint].Name]
    Write-Host ("-- {0} ({1:N1}s)" -f $r.Name, $r.Seconds)
    if ($r.Text) { Write-Host $r.Text }
    $script:nextPrint++
  }
}
# Longest units first (times of the last run on this machine), so the long ones do not start last and set the total.
$timesFile = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'oml-cli\regress-times.json'
$lastTimes = @{}
try { (Get-Content -Raw $timesFile | ConvertFrom-Json).PSObject.Properties | ForEach-Object { $lastTimes[$_.Name] = [double]$_.Value } } catch { }
if ($Warm) { Write-Host "warm run: units use warm workers except $($coldUnits.Count) cold ones; this run is never recorded for a release" }
$order = @($units | Sort-Object @{ Expression = { if ($lastTimes.ContainsKey($_.Name)) { $lastTimes[$_.Name] } else { 1000 } }; Descending = $true })
$running = @{}
try {
while ($true) {
  while ($running.Count -lt $Throttle) {
    $busy = @{}; foreach ($r in $running.Values) { if ($r.Group) { $busy[$r.Group] = 1 + [int]$busy[$r.Group] } }
    $u = $order | Where-Object { -not $_.Started -and @($_.After | Where-Object { -not $done.ContainsKey($_) }).Count -eq 0 -and
      (-not $_.Group -or [int]$busy[$_.Group] -lt $groupLimit[$_.Group]) } | Select-Object -First 1
    if (-not $u) { break }
    $u.Started = $true
    $u.Job = Start-Job -ScriptBlock $runner -ArgumentList $u.Name, $oml, $tests, $base, (Join-Path $tmp $u.Name), $preamble, $u.Body, $u.Publish, ($Warm -and $coldUnits -notcontains $u.Name), ([bool]$Warm), $parts, ([bool]$KeepTmp)
    Save-JobHosts
    $running[$u.Job.Id] = $u
  }
  if ($running.Count -eq 0) { break }
  $finished = Wait-Job -Job @($running.Values | ForEach-Object Job) -Any -Timeout 5
  # A unit past -UnitMinutes (default 30; most take under 15 under load) or its own -Minutes is stopped and fails with what it printed:
  # one hung unit never holds the run, and the release gate still sees a failure.
  foreach ($r in @($running.Values)) {
    if (-not $r.TimedOut -and $r.Job.PSBeginTime -and ([DateTime]::Now - $r.Job.PSBeginTime).TotalMinutes -gt $r.Minutes) {
      $r.TimedOut = $true; Stop-Job $r.Job; $finished = @(@($finished) + $r.Job | Where-Object { $_ })
    }
  }
  foreach ($job in @($finished)) {
    $u = $running[$job.Id]; $running.Remove($job.Id)
    $res = Receive-Job $job -ErrorAction SilentlyContinue | Where-Object { $_ -is [pscustomobject] -and $_.PSObject.Properties['Fail'] } | Select-Object -Last 1
    if ($u.TimedOut) { $res = [pscustomobject]@{ Name = $u.Name; Fail = 1; Text = "FAIL $($u.Name): stopped after $($u.Minutes) minutes without a result (hung?)" } }
    if (-not $res) { $res = [pscustomobject]@{ Name = $u.Name; Fail = 1; Text = "FAIL $($u.Name): unit process ended without a result ($($job.State)) $($job.ChildJobs[0].JobStateInfo.Reason)" } }
    $res | Add-Member Seconds (($job.PSEndTime - $job.PSBeginTime).TotalSeconds) -Force
    $script:fail += $res.Fail
    $done[$u.Name] = $res
    Remove-Job $job -Force
  }
  Flush-Output
}
} finally { Remove-RunConfig; Remove-Item -LiteralPath $jobsFile -Force -ErrorAction SilentlyContinue }
# Safety net, before anything else stops workers (oml warm stop ends every worker of this build, which would hide a leak): no
# oml.exe may still run from below this run's tmp folder (a warm worker a unit started and did not stop). Each one is
# stopped and fails the run, naming the unit folder, so a new leak cannot hide.
$tmpPrefix = $tmp.TrimEnd([char]92) + [char]92
foreach ($leak in @(Get-Process -Name oml -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($tmpPrefix, [StringComparison]::OrdinalIgnoreCase) -and $_.Path.Substring($tmpPrefix.Length) -notlike 'release-*' })) {
  $leakUnit = $leak.Path.Substring($tmpPrefix.Length).Split([char]92)[0]
  Stop-Process -Id $leak.Id -Force -ErrorAction SilentlyContinue
  $fail++; Write-Host "FAIL ${leakUnit}: left an oml.exe running after the unit ended (pid $($leak.Id), $($leak.Path)); the unit must stop its warm workers in a finally (oml warm stop)"
}
# No warm worker of this build may outlive the suite (the units stop their own; this covers an interrupted unit).
& $oml warm stop | Out-Null
foreach ($u in @($units | Where-Object { -not $_.Started })) {
  $fail++
  $done[$u.Name] = [pscustomobject]@{ Name = $u.Name; Fail = 1; Text = "FAIL $($u.Name): never started, waiting for $($u.After -join ', ')"; Seconds = 0 }
}
# No launch of the run may have reached the machine's own launch record, permit or permit log (a run that launches nothing passes too).
try { Assert-RealLaunchUnchanged $realLaunchBefore 'the regress run' } catch { $fail++; Write-Host "FAIL launch isolation: $_" }
if (-not $partial -and $fail -eq 0) {
  $endState = TreeState
  $record = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'oml-cli\regress-passed.json'
  if ($startState.Clean -and $endState.Clean -and $startState.Commit -eq $endState.Commit) {
    try { New-Item -ItemType Directory -Force (Split-Path $record) | Out-Null; [ordered]@{ commit = $endState.Commit; at = (Get-Date).ToString('o'); seconds = [int]$watch.Elapsed.TotalSeconds } | ConvertTo-Json | Set-Content $record; Write-Host "full suite passed on $($endState.Commit.Substring(0, 7)): recorded for release.ps1" } catch { }
  } else { Write-Host 'full suite passed, but the tree had uncommitted changes (or the commit changed): not recorded for a release' }
}
if (-not $partial) {
  try { New-Item -ItemType Directory -Force (Split-Path $timesFile) | Out-Null; $t = [ordered]@{}; foreach ($k in $done.Keys) { $t[$k] = [math]::Round($done[$k].Seconds, 1) }; $t | ConvertTo-Json | Set-Content $timesFile } catch { }
}Flush-Output
Write-Host ("{0}total {1:N0}s ({2:N1} min), {3} failures" -f $(if ($Smoke) { 'smoke tier: ' } elseif ($Tier -ne 'full') { "$Tier tier: " } elseif ($Only) { 'only: ' } elseif ($Warm) { 'warm: ' } else { '' }), $watch.Elapsed.TotalSeconds, $watch.Elapsed.TotalMinutes, $fail)
exit $fail
