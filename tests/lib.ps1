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

# Removes the folder a check worked in. Set OML_KEEP_TEST_TMP=1 to keep it (screenshots, reports) for a look.
function Remove-TestWorkFolder([string]$Path) {
  if ($env:OML_KEEP_TEST_TMP) { return }
  Remove-TestFolder $Path
}

# A file a check needs (a fixture module such as r0.oml) must exist: fail with a plain message, not an apply error.
function Require-TestFile([string]$Path, [string]$What = 'fixture file') {
  if (-not $Path -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) {
    throw "Missing $What '$Path'. Run it through tests\regress.ps1, which builds the fixture modules, or build it with 'oml new'."
  }
}

# The machine's Service Studio launch record (src/StudioLaunch.cs: %ProgramData%\oml-cli, else %LOCALAPPDATA%\oml-cli when
# this user cannot write that one). Every launch counts there, a test's fake one too, and no variable moves it, so a check
# that launches saves it (Save-LaunchRecord, which also clears it) and puts it back in its finally (Restore-LaunchRecord).
# regress runs those checks one at a time (group launch).
function Get-LaunchRecordFiles { @((Join-Path $env:ProgramData 'oml-cli\oml-studio-launch.txt'), (Join-Path $env:LOCALAPPDATA 'oml-cli\oml-studio-launch.txt')) }
function Clear-LaunchRecord { foreach ($f in Get-LaunchRecordFiles) { Remove-Item -LiteralPath $f -Force -ErrorAction SilentlyContinue } }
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
