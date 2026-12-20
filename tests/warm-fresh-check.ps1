# Checks that warm workers work on a fresh install, with nothing to set up:
#   (a) a copy of the build without oml.exe (the layout of a dotnet tool install), run as `dotnet <copy>/oml.dll`, gets a
#       worker after the first call, and the second call is served by it (its command counter, and much faster);
#   (b) with an empty state folder (LOCALAPPDATA of the child processes), a batch of launcher-only steps starts a worker
#       that runs the self-test itself, records it and then serves later calls, while the callers run cold meanwhile;
#   (c) oml warm says why no worker can run, with the one thing to do (Service Studio missing, warm off).
# Every child process gets a LOCALAPPDATA of this unit's own (below $Tmp); the person's folder is never touched. Every
# worker is stopped in the finally, and no oml.exe is left under $Tmp.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'warmfresh'
function Require($condition, $message) { if (-not $condition) { throw $message } }
$dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source

# One process: File and Args, in a folder, with its own LOCALAPPDATA (and extra variables; $null removes one).
function Invoke-Proc([string]$File, [string[]]$Arguments, [string]$Cwd, [string]$LocalApp, [hashtable]$Environment = @{}) {
  Remove-Item -LiteralPath (Join-Path $LocalApp 'oml-cli\maps\_store') -Recurse -Force -ErrorAction SilentlyContinue
  $psi = [Diagnostics.ProcessStartInfo]::new($File)
  foreach ($a in $Arguments) { $psi.ArgumentList.Add($a) }
  $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.RedirectStandardInput = $true
  $psi.WorkingDirectory = $Cwd
  $psi.Environment['LOCALAPPDATA'] = $LocalApp
  foreach ($k in $Environment.Keys) { if ($null -eq $Environment[$k]) { [void]$psi.Environment.Remove($k) } else { $psi.Environment[$k] = [string]$Environment[$k] } }
  $watch = [Diagnostics.Stopwatch]::StartNew()
  $p = [Diagnostics.Process]::Start($psi)
  $p.StandardInput.Close()
  $o = $p.StandardOutput.ReadToEndAsync(); $e = $p.StandardError.ReadToEndAsync()
  $p.WaitForExit(); $o.Wait(); $e.Wait()
  [pscustomobject]@{ Code = $p.ExitCode; Out = $o.Result; Err = $e.Result; Ms = $watch.ElapsedMilliseconds }
}
function Median($values) { $s = @($values | Sort-Object); $s[[int][Math]::Floor(($s.Count - 1) / 2)] }

function Copy-ToolLayout($Source, $Destination) {
  # The SDK can leave separate publish and RID builds beside the runtime dependencies.
  New-Item -ItemType Directory -Path $Destination | Out-Null
  foreach ($item in Get-ChildItem -LiteralPath $Source) {
    if ($item.PSIsContainer) {
      if ($item.Name -notin 'runtimes', 'studio') { continue }
    } elseif ($item.Name -eq 'oml.exe') { continue }
    Copy-Item -LiteralPath $item.FullName -Destination $Destination -Recurse
  }
}

$project = Join-Path $Tmp 'project'; $coldProject = Join-Path $Tmp 'cold-project'
Set-TestConfig $project @{ 'performance.warm' = $true }
Set-TestConfig $coldProject @{ 'performance.warm' = $false }
$stateFolders = @()   # every LOCALAPPDATA this unit made, with the command that stops its workers
$stoppers = @()

try {
  $build = Split-Path -Parent ([IO.Path]::GetFullPath($Oml))
  Require (Test-Path (Join-Path $build 'oml.dll')) "warm-fresh: no oml.dll next to $Oml"

  # Exercise a mixed build tree even on a clean checkout.
  $mixed = Join-Path $Tmp 'mixed-build'
  $probe = Join-Path $Tmp 'layout-probe'
  foreach ($folder in 'publish', 'win-x64', 'runtimes/win-x64/native') {
    $dir = New-Item -ItemType Directory -Force -Path (Join-Path $mixed $folder)
    New-Item -ItemType File -Path (Join-Path $dir.FullName 'dependency.dll') | Out-Null
  }
  Copy-ToolLayout $mixed $probe
  Require (Test-Path -LiteralPath (Join-Path $probe 'runtimes/win-x64/native/dependency.dll')) 'warm-fresh: missing runtime dependency'
  Require (@(Get-ChildItem -LiteralPath $probe -Recurse -File).Count -eq 1) 'warm-fresh: copied a nested build into the tool layout'

  $copy = Join-Path $Tmp 'tool-layout'
  Copy-ToolLayout $build $copy
  $dll = Join-Path $copy 'oml.dll'

  # A module for the model commands (made cold, with oml.exe, in a state folder of its own).
  $la0 = Join-Path $Tmp 'la-seed'; New-Item -ItemType Directory -Force $la0 | Out-Null
  $mod = Join-Path $Tmp 'Fresh.oml'
  $made = Invoke-Proc $Oml @('new', $mod, '--name', 'Fresh', '--kind', 'CrossDevice') $coldProject $la0
  Require ($made.Code -eq 0 -and (Test-Path $mod)) "warm-fresh: oml new failed: $($made.Out) $($made.Err)"

  function Status([string]$File, [string[]]$Prefix, [string]$LocalApp, [string]$Dir = $project, [hashtable]$Environment = @{}) {
    (Invoke-Proc $File ($Prefix + @('warm', 'status')) $Dir $LocalApp $Environment).Out | ConvertFrom-Json
  }
  function Wait-Ready([string]$File, [string[]]$Prefix, [string]$LocalApp, [string]$What) {
    # 5 minutes is only the ceiling (the self-test of a fresh state folder runs first; start-up is seconds).
    for ($i = 0; $i -lt 1500; $i++) {
      if (@((Status $File $Prefix $LocalApp).running | Where-Object { $_.thisBuild -and $_.ready }).Count -ge 1) { return }
      Start-Sleep -Milliseconds 200
    }
    throw "warm-fresh: $What : no ready worker after 5 minutes: $(Status $File $Prefix $LocalApp | ConvertTo-Json -Compress -Depth 5)"
  }
  function Commands([string]$File, [string[]]$Prefix, [string]$LocalApp) {
    $n = (Status $File $Prefix $LocalApp).running | Where-Object thisBuild | Measure-Object commands -Sum
    [int]$n.Sum
  }

  # (a) The tool layout. The self-test is recorded first, in this unit's state folder (cold, so no worker starts).
  $laA = Join-Path $Tmp 'la-tool'; New-Item -ItemType Directory -Force $laA | Out-Null
  $stateFolders += $laA; $stoppers += , @($dotnet, @($dll, 'warm', 'stop', '--all'), $project, $laA)
  $seed = Invoke-Proc $Oml @('doctor', '--selftest') $coldProject $laA
  Require (Test-Path (Join-Path $laA 'oml-cli\selftest-passed.txt')) "warm-fresh: the self-test did not record: $($seed.Out) $($seed.Err)"
  $first = Invoke-Proc $dotnet @($dll, 'inspect', $mod, '--own') $project $laA
  Require ($first.Code -eq 0) "warm-fresh: first call of the tool layout failed: $($first.Out) $($first.Err)"
  Wait-Ready $dotnet @($dll) $laA 'tool layout'
  $before = Commands $dotnet @($dll) $laA
  $warmMs = 1..5 | ForEach-Object { (Invoke-Proc $dotnet @($dll, 'inspect', $mod, '--own') $project $laA).Ms }
  $after = Commands $dotnet @($dll) $laA
  Require ($after - $before -ge 5) "warm-fresh: the worker of the tool layout served $($after - $before) of 5 calls"
  $coldMs = 1..5 | ForEach-Object { (Invoke-Proc $dotnet @($dll, 'inspect', $mod, '--own') $coldProject $laA).Ms }
  $w = Median $warmMs; $c = Median $coldMs
  Require ($w -lt $c * 0.6) "warm-fresh: the tool layout is not faster with a worker (warm median $w ms, cold median $c ms)"
  Write-Host "ok   warm-fresh: without oml.exe a worker starts after the first call and serves the next ones (median warm $w ms, cold $c ms, 5 each)"

  # (b) A fresh state folder: launcher-only steps in a batch, then the worker runs the self-test itself.
  $laB = Join-Path $Tmp 'la-fresh'; New-Item -ItemType Directory -Force $laB | Out-Null
  $stateFolders += $laB; $stoppers += , @($Oml, @('warm', 'stop', '--all'), $project, $laB)
  $steps = Join-Path $Tmp 'steps.json'
  [IO.File]::WriteAllText($steps, '{ "steps": [ ["doc"], ["doc", "commands"] ] }', (New-Object Text.UTF8Encoding $false))
  $batch = Invoke-Proc $Oml @('batch', $steps) $project $laB
  Require ($batch.Code -eq 0) "warm-fresh: the batch of launcher-only steps failed: $($batch.Out) $($batch.Err)"
  $early = Invoke-Proc $Oml @('warm', 'status') $project $laB
  $record = Join-Path $laB 'oml-cli\selftest-passed.txt'
  Wait-Ready $Oml @() $laB 'fresh state folder'
  Require (Test-Path $record) 'warm-fresh: a worker is ready but the self-test is not recorded'
  $beforeB = Commands $Oml @() $laB
  $run = Invoke-Proc $Oml @('inspect', $mod, '--own') $project $laB
  Require ($run.Code -eq 0 -and (Commands $Oml @() $laB) -gt $beforeB) 'warm-fresh: the fresh state folder never got a worker that serves'
  Write-Host 'ok   warm-fresh: an empty state folder and a batch of launcher-only steps lead to a worker that ran the self-test and serves'

  # (c) Why no worker runs, with the fix: Service Studio missing (a scratch Program Files), warm off in the config.
  $laC = Join-Path $Tmp 'la-why'; New-Item -ItemType Directory -Force $laC | Out-Null
  $empty = Join-Path $Tmp 'no-programs'; New-Item -ItemType Directory -Force $empty | Out-Null
  $noStudio = @{ ProgramFiles = $empty; ProgramW6432 = $empty; 'ProgramFiles(x86)' = $empty }
  $missing = (Invoke-Proc $Oml @('warm', 'status') $project $laC $noStudio).Out | ConvertFrom-Json
  Require ($missing.why -match 'Service Studio 11 is not found' -and $missing.fix -match 'Install Service Studio') "warm-fresh: no reason for a missing Service Studio: $($missing | ConvertTo-Json -Compress)"
  $off = (Invoke-Proc $Oml @('warm', 'status') $coldProject $laC).Out | ConvertFrom-Json
  Require ($off.why -match 'performance\.warm' -and $off.fix -match 'oml config set performance\.warm true') "warm-fresh: no reason for warm off: $($off | ConvertTo-Json -Compress)"
  # Right after the batch the worker is starting (the self-test runs first) or already ready; never silent.
  Require ($early.Out -match 'self-test|"ready":true') "warm-fresh: a fresh state folder's status says nothing: $($early.Out)"
  Write-Host 'ok   warm-fresh: oml warm says why no worker runs, and the one thing to do'

  # (d) A worker whose self-test failed left selftest-failed.txt (WarmPool.RecordSelfTestFailed: the build, one per line): no
  # worker starts for that build, oml warm names the failed self-test and the fix, a model command runs cold, and once the
  # self-test is recorded (that cold command ran it) and oml doctor --selftest passed, a worker starts again.
  $laD = Join-Path $Tmp 'la-failed'; New-Item -ItemType Directory -Force (Join-Path $laD 'oml-cli\warm') | Out-Null
  $stateFolders += $laD; $stoppers += , @($Oml, @('warm', 'stop', '--all'), $project, $laD)
  $buildName = @(Get-Content -LiteralPath (Join-Path $laA 'oml-cli\selftest-passed.txt'))[0]
  Require ($buildName) 'warm-fresh: no Service Studio build name in the self-test record of the first case'
  $marker = Join-Path $laD 'oml-cli\warm\selftest-failed.txt'
  [IO.File]::WriteAllText($marker, "$buildName`n", (New-Object Text.UTF8Encoding $false))
  $failedWhy = (Invoke-Proc $Oml @('warm', 'status') $project $laD).Out | ConvertFrom-Json
  Require ($failedWhy.why -match 'self-test failed' -and $failedWhy.fix -match 'oml doctor --selftest') "warm-fresh: a failed self-test is not named with its fix: $($failedWhy | ConvertTo-Json -Compress)"
  $coldRun = Invoke-Proc $Oml @('inspect', $mod, '--own') $project $laD
  Require ($coldRun.Code -eq 0) "warm-fresh: the model command failed with a failed self-test marker: $($coldRun.Out) $($coldRun.Err)"
  Require (@(Get-ChildItem -LiteralPath (Join-Path $laD 'oml-cli\warm') -Directory -Filter 'bin-*' -ErrorAction SilentlyContinue).Count -eq 0) 'warm-fresh: a worker copy exists although the self-test failed on this build'
  Require (@((Status $Oml @() $laD).running | Where-Object thisBuild).Count -eq 0) 'warm-fresh: a worker runs although the self-test failed on this build'
  Require (Test-Path -LiteralPath (Join-Path $laD 'oml-cli\selftest-passed.txt')) 'warm-fresh: the cold command did not run and record the self-test'
  Require (Test-Path -LiteralPath $marker) 'warm-fresh: the failure marker was removed by something other than a passing doctor --selftest'
  $fixed = Invoke-Proc $Oml @('doctor', '--selftest') $coldProject $laD
  Require (-not (Test-Path -LiteralPath $marker)) "warm-fresh: oml doctor --selftest passed but left the failure marker: $($fixed.Out) $($fixed.Err)"
  $again = Invoke-Proc $Oml @('inspect', $mod, '--own') $project $laD
  Require ($again.Code -eq 0) "warm-fresh: the model command after the fix failed: $($again.Out) $($again.Err)"
  Wait-Ready $Oml @() $laD 'after the failed self-test was cleared'
  Write-Host 'ok   warm-fresh: a failed worker self-test starts no worker, is named with its fix, and doctor --selftest clears it'
}
finally {
  foreach ($s in $stoppers) { try { Invoke-Proc $s[0] $s[1] $s[2] $s[3] | Out-Null } catch { } }
}
# Nothing of this unit stays: no oml.exe under $Tmp (the tool layout has none, in the copy and in the workers' copies).
$left = @(Get-ChildItem -LiteralPath (Join-Path $Tmp 'tool-layout'), (Join-Path $Tmp 'la-tool') -Recurse -Filter oml.exe -ErrorAction SilentlyContinue)
Require ($left.Count -eq 0) "warm-fresh: an oml.exe is under the tool layout: $($left.FullName -join ', ')"
Remove-TestWorkFolder $Tmp
Write-Host 'ok   warm-fresh: every worker stopped, no oml.exe left'
