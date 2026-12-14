# Shared helpers for the check scripts. Dot-source it: . (Join-Path $PSScriptRoot 'lib.ps1')

# Removes a folder tree without ever following a link out of it. A directory junction or symlink is deleted as a link
# (its target stays); Remove-Item -Recurse fails on a junction ("cannot be removed because it is not empty") or
# deletes into the target. Safe on a path that does not exist, on a file, and on a link itself.
function Remove-TestFolder([string]$Path) {
  if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return }
  $item = Get-Item -LiteralPath $Path -Force
  if ($item.LinkType -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    # The link itself: a directory link needs Directory.Delete (non-recursive); a file link File.Delete.
    try { if ($item.PSIsContainer) { [IO.Directory]::Delete($item.FullName) } else { [IO.File]::Delete($item.FullName) } }
    catch { & cmd /c rmdir "`"$($item.FullName)`"" 2>&1 | Out-Null }
    return
  }
  if (-not $item.PSIsContainer) { Remove-Item -LiteralPath $item.FullName -Force -ErrorAction SilentlyContinue; return }
  # Links first, deepest first, so the tree below holds none when it is removed.
  foreach ($link in @(Get-ChildItem -LiteralPath $item.FullName -Recurse -Force -Attributes ReparsePoint -ErrorAction SilentlyContinue | Sort-Object { $_.FullName.Length } -Descending)) {
    Remove-TestFolder $link.FullName
  }
  for ($i = 0; $i -lt 3 -and (Test-Path -LiteralPath $item.FullName); $i++) {
    Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $item.FullName) { Start-Sleep -Milliseconds 300 }
  }
}

# Empties a folder (keeps the folder itself), treating links the same way.
function Clear-TestFolder([string]$Path) {
  if (-not (Test-Path -LiteralPath $Path)) { return }
  foreach ($child in @(Get-ChildItem -LiteralPath $Path -Force)) { Remove-TestFolder $child.FullName }
}

# A fresh, empty subfolder of $Parent for one check run, named with a GUID. Returns its full path.
function New-TestFolder([string]$Parent, [string]$Name = 'check') {
  New-Item -ItemType Directory -Force ([IO.Path]::GetFullPath($Parent)) | Out-Null
  $path = Join-Path ([IO.Path]::GetFullPath($Parent)) ("$Name-" + [guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Force $path | Out-Null
  return $path
}

# Ends the warm workers that run from the current LOCALAPPDATA (a check that sets its own LOCALAPPDATA, or that regress gives one,
# calls this in its finally). Not oml warm stop: that ends every worker of the build, also those of checks running at the same time.
function Stop-OwnWarmWorkers {
  $warm = (Join-Path $env:LOCALAPPDATA 'oml-cli\warm').TrimEnd([char]92) + [char]92
  for ($i = 0; $i -lt 5; $i++) {
    $own = @(Get-Process -Name oml -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($warm, [StringComparison]::OrdinalIgnoreCase) })
    if (-not $own.Count) { return }
    $own | ForEach-Object { Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue }
    Start-Sleep -Milliseconds 300   # a worker started a moment ago may not have shown up yet
  }
}

# Removes the folder a check worked in. Keeps it (screenshots, reports) for a look when $global:TestKeepWork is true: regress.ps1
# -KeepTmp sets it in each unit's preamble; a check run by hand sets it from its own -KeepTmp switch. Not an environment variable.
# Read through Get-Variable: a caller under Set-StrictMode (release.ps1) refuses a global that was never set.
if (-not (Get-Variable -Name TestKeepWork -Scope Global -ErrorAction SilentlyContinue)) { $global:TestKeepWork = $false }
function Remove-TestWorkFolder([string]$Path) {
  if ((Get-Variable -Name TestKeepWork -Scope Global -ErrorAction SilentlyContinue).Value) { return }
  Remove-TestFolder $Path
}

# A file a check needs (a fixture module such as r0.oml) must exist: fail with a plain message, not an apply error.
function Require-TestFile([string]$Path, [string]$What = 'fixture file') {
  if (-not $Path -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
    throw "Missing $What '$Path'. Run it through tests\regress.ps1, which builds the fixture modules, or build it with 'oml new'."
  }
}

# The launch record of a stand-in Service Studio (src/Shared/Studio/StudioLaunch.cs IsFakeHost: a test's fake ServiceStudio.exe or launcher).
# oml keeps it in %TEMP%\oml-cli, with a launch lock of its own, and never in the machine's record (%ProgramData%\oml-cli) that the
# person's own launches count in: a test run once filled that one and the person's `oml studio start` was refused for 10 minutes.
# regress gives every unit its own TEMP, so a unit's launches count only in its own record; a check that launches still saves and
# clears it (Save-LaunchRecord) and puts it back in its finally (Restore-LaunchRecord), for a run outside regress, where TEMP is shared.
# regress runs those checks one at a time (group launch).
# Program Files as oml reads it: ProgramFiles, ProgramW6432 (Windows gives a 64-bit child its ProgramFiles from it, so redirecting
# ProgramFiles alone changes nothing) and ProgramFiles(x86). Get-ProgramFilesEnv saves the three, Set-ProgramFilesEnv puts them
# back, Set-ProgramFilesRoot points all three at one scratch folder (a check puts them back in its finally).
$script:ProgramFilesNames = 'ProgramFiles', 'ProgramW6432', 'ProgramFiles(x86)'
function Get-ProgramFilesEnv { $v = @{}; foreach ($k in $script:ProgramFilesNames) { $v[$k] = [Environment]::GetEnvironmentVariable($k) }; $v }
function Set-ProgramFilesEnv($Values) { foreach ($k in $script:ProgramFilesNames) { [Environment]::SetEnvironmentVariable($k, $Values[$k]) } }
function Set-ProgramFilesRoot([string]$Root) { foreach ($k in $script:ProgramFilesNames) { [Environment]::SetEnvironmentVariable($k, $Root) } }

# A scratch Program Files folder holding Service Studio 11 where oml looks for it (OutSystems\Service Studio 11\Service Studio), made
# of file symbolic links and folder junctions to the installed one (nothing is copied; hard links are refused in Program Files),
# without one file ($Without, relative to the Service Studio folder), so a check can run oml against an install that lacks it:
# Set-ProgramFilesRoot $Root. Throws when this account may not make symbolic links (the caller skips its case).
function New-ServiceStudioCopy([string]$Root, [string]$Without = '') {
  $real = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'OutSystems\Service Studio 11\Service Studio'
  $copy = Join-Path $Root 'OutSystems\Service Studio 11\Service Studio'
  function Link-Tree([string]$From, [string]$To, [string]$Prefix) {
    New-Item -ItemType Directory -Force -Path $To | Out-Null
    foreach ($item in Get-ChildItem -LiteralPath $From -Force) {
      $rel = $Prefix + $item.Name
      $target = Join-Path $To $item.Name
      if ($item.PSIsContainer) {
        if ($Without -and $Without.StartsWith($rel + '\', [StringComparison]::OrdinalIgnoreCase)) { Link-Tree $item.FullName $target ($rel + '\') }
        else { New-Item -ItemType Junction -Path $target -Target $item.FullName | Out-Null }
      } elseif ($rel -ne $Without) { New-Item -ItemType SymbolicLink -Path $target -Target $item.FullName -ErrorAction Stop | Out-Null }
    }
  }
  Link-Tree $real $copy ''
  $copy
}
function Get-LaunchRecordFiles { @((Join-Path ([IO.Path]::GetTempPath()) 'oml-cli\oml-studio-launch.txt')) }
function Clear-LaunchRecord { foreach ($f in Get-LaunchRecordFiles) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue } }
# The machine's own launch record (both places oml may keep it), the person's permit and its log: one line each (path, size, hash,
# or "absent"). A test run must leave these as they were (Assert-RealLaunchUnchanged; regress checks it for the whole run).
function Get-RealLocalAppData { [Environment]::GetFolderPath('LocalApplicationData') }   # the known folder: a test's redirected LOCALAPPDATA does not move it
function Get-RealLaunchState {
  $real = Get-RealLocalAppData
  $files = @((Join-Path $env:ProgramData 'oml-cli\oml-studio-launch.txt'), (Join-Path $real 'oml-cli\oml-studio-launch.txt'),
    (Join-Path $real 'oml-cli\studio-permit.json'), (Join-Path $real 'oml-cli\studio-permit-log.txt'))
  foreach ($f in $files) {
    if (Test-Path -LiteralPath $f) { try { $h = (Get-FileHash -LiteralPath $f -Algorithm SHA256).Hash; "$f $((Get-Item -LiteralPath $f).Length) bytes $h" } catch { "$f unreadable" } } else { "$f absent" }
  }
}
function Assert-RealLaunchUnchanged($Before, [string]$What) {
  $after = @(Get-RealLaunchState)
  $diff = @(Compare-Object @($Before) $after | ForEach-Object { "$($_.SideIndicator) $($_.InputObject)" })
  if ($diff.Count) {
    # Another build's oml (a second checkout's test run, an older release that still counts its stand-ins in the machine's record) may
    # have written it meanwhile: with such a process running, the change cannot be blamed on this run, and the check only warns.
    $repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd([char]92) + [char]92
    $warm = Join-Path (Get-RealLocalAppData) 'oml-cli\warm'
    $others = @(Get-Process -Name oml -ErrorAction SilentlyContinue | Where-Object { $_.Path -and -not $_.Path.StartsWith($repoRoot, [StringComparison]::OrdinalIgnoreCase) -and -not $_.Path.StartsWith($warm, [StringComparison]::OrdinalIgnoreCase) })
    if ($others.Count) { Write-Host "warn $What left the machine's launch record, permit or permit log changed ($($diff -join '; ')), but $($others.Count) oml process(es) of another build run: not blamed on this run"; return }
  }
  if ($diff.Count) { throw "$What changed the machine's own Service Studio launch record, permit or permit log (a stand-in launch must never count there; or the person launched Service Studio meanwhile): $($diff -join '; ')" }
}
function Save-LaunchRecord {
  $saved = @{}
  foreach ($f in Get-LaunchRecordFiles) { $saved[$f] = if (Test-Path -LiteralPath $f) { [IO.File]::ReadAllBytes($f) } else { $null } }
  Clear-LaunchRecord
  $saved
}
function Restore-LaunchRecord($Saved) {
  if ($null -eq $Saved) { return }
  foreach ($f in $Saved.Keys) {
    try { if ($null -eq $Saved[$f]) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue } else { [IO.File]::WriteAllBytes($f, $Saved[$f]) } }
    catch { Write-Host "warn could not put back the launch record $f ($_): Service Studio launches may be refused for up to 10 minutes" }
  }
}
# The launch times in the record oml wrote last (the newer of the two files), one per line.
function Get-LaunchRecordLines {
  $f = Get-LaunchRecordFiles | Where-Object { Test-Path -LiteralPath $_ } | Sort-Object { (Get-Item -LiteralPath $_).LastWriteTimeUtc } -Descending | Select-Object -First 1
  if ($f) { @(Get-Content -LiteralPath $f | Where-Object { $_.Trim() }) } else { @() }
}

# Starts a local mock on free ports. A port picked and released can be taken before the mock binds it (the suite runs
# many units at once, real services run on this machine, Windows reserves ranges), so: pick a random base port, check
# that all $Count ports from it bind now, run -Start { param($port) } (it returns the job or process it made), and wait
# until -Ready { param($port) } is true (default: the base port accepts a connection). If that fails or the job or
# process ended, the handle is stopped and other ports are tried; after $Tries tries one error names $Name and the last
# cause. Returns Port (the base) and Handle. -Start must also reset anything -Ready reads (a ready file). The blocks
# run under this function's parameters, so a caller variable named $Ready, $Start, $Name or $Count is hidden from them.
function Start-OnFreePorts([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][scriptblock]$Start, [int]$Count = 1, [scriptblock]$Ready, [int]$Tries = 10, [int]$Seconds = 15) {
  $why = 'no free ports'
  for ($try = 1; $try -le $Tries; $try++) {
    $port = Get-Random -Minimum 20000 -Maximum 48000; $handle = $null
    $held = [Collections.Generic.List[Net.Sockets.TcpListener]]::new()
    try {
      foreach ($i in 0..($Count - 1)) { $l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port + $i); $l.Start(); $held.Add($l) }
      $busy = $null
    } catch { $busy = "ports $port+$Count busy: $($_.Exception.Message)" }
    $held | ForEach-Object { $_.Stop() }
    if ($busy) { $why = $busy; continue }
    try {
      $handle = @(& $Start $port) | Select-Object -Last 1
      $deadline = [DateTime]::UtcNow.AddSeconds($Seconds); $up = $false
      $alive = { -not (($handle -is [Management.Automation.Job] -and $handle.State -ne 'Running') -or ($handle -is [Diagnostics.Process] -and $handle.HasExited)) }
      while (-not $up) {
        if (-not (& $alive)) { throw 'it stopped before it was ready' }
        if ([DateTime]::UtcNow -gt $deadline) { throw "not ready in $Seconds seconds" }
        $up = if ($Ready) { [bool](& $Ready $port) } else { try { [Net.Sockets.TcpClient]::new('127.0.0.1', $port).Dispose(); $true } catch { $false } }
        if ($up -and $handle) { Start-Sleep -Milliseconds 200; if (-not (& $alive)) { throw 'it stopped right after it was ready' } }
        if (-not $up) { Start-Sleep -Milliseconds 100 }
      }
      return [pscustomobject]@{ Port = $port; Handle = $handle }
    } catch {
      $why = "port $port`: $($_.Exception.Message)"
      if ($handle -is [Management.Automation.Job]) { $why += ' ' + (Receive-Job $handle -ErrorAction SilentlyContinue 2>&1 | Out-String).Trim(); Remove-Job $handle -Force -ErrorAction SilentlyContinue }
      elseif ($handle -is [Diagnostics.Process]) { Stop-Process -Id $handle.Id -Force -ErrorAction SilentlyContinue }
    }
  }
  throw "The $Name did not start in $Tries tries ($why)"
}

# oml run by a person: in a hidden console of its own (stdin and stdout not redirected) and with no agent or CI variable
# (Prompt.AgentVariables), the same way tests/studio-permit-check.ps1 plays the person; a plain `& $Oml ...` in a check is the
# agent. The console shows nothing to the test: only the exit code comes back (Error stays empty).
# Returns Exit and Error.
function Invoke-OmlAsPerson([string]$Oml, [string[]]$OmlArgs, [string]$WorkDir = (Get-Location).Path) {
  $agent = 'CLAUDE_SESSION_ID', 'CLAUDE_CODE_SESSION_ID', 'CODEX_SESSION_ID', 'CLAUDECODE', 'QWEN_CODE', 'GEMINI_CLI', 'CI', 'GITHUB_ACTIONS'
  $keep = @{}
  foreach ($k in $agent) { $keep[$k] = [Environment]::GetEnvironmentVariable($k); [Environment]::SetEnvironmentVariable($k, $null) }
  try { $p = Start-Process -FilePath $Oml -ArgumentList ($OmlArgs | ForEach-Object { "`"$_`"" }) -WindowStyle Hidden -PassThru -WorkingDirectory $WorkDir }
  finally { foreach ($k in $keep.Keys) { [Environment]::SetEnvironmentVariable($k, $keep[$k]) } }
  $null = $p.Handle
  if (-not $p.WaitForExit(60000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; throw 'a console oml did not end in 60 s' }
  [pscustomobject]@{ Exit = $p.ExitCode; Error = '' }
}

# The project configuration of a test folder: <Dir>\.oml\oml-config.json with these settings (dotted keys, which oml reads
# like the nested form). The folder's file REPLACES the harness's (tests/regress.ps1 writes one at the repository root with
# performance.warm and usage.log off): only the nearest file counts, so a file made here says warm and log itself.
# Defaults: warm off, usage log off; pass 'usage.log' = $true or 'performance.warm' = $true to test them.
function Set-TestConfig([string]$Dir, [hashtable]$Settings = @{}) {
  $folder = Join-Path $Dir '.oml'
  New-Item -ItemType Directory -Force $folder | Out-Null
  $all = [ordered]@{ 'performance.warm' = $false; 'usage.log' = $false }
  foreach ($key in $Settings.Keys) { $all[$key] = $Settings[$key] }
  [IO.File]::WriteAllText((Join-Path $folder 'oml-config.json'), ($all | ConvertTo-Json -Depth 5), (New-Object Text.UTF8Encoding $false))
}
