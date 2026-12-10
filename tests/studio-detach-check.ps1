param([string]$Oml, [string]$Tmp)
# Service Studio started by oml studio start outlives the terminal that started it. A terminal can put its tree in a job object
# with kill-on-close (closing the terminal then ends every process in it, Service Studio too), and a program that shares the
# terminal's console is closed with it. StudioLaunch.StartDetached starts Service Studio outside both. Here a stand-in terminal
# (a hidden cmd, assigned to a kill-on-close job like a terminal's) runs oml studio start against a FAKE ServiceStudio.exe
# (studio/tests/fake-host, never the real one); closing the job must leave the fake host running and outside the job. Two jobs:
# one that lets its processes break away (CREATE_BREAKAWAY_FROM_JOB works), and one that does not: there oml starts it plainly
# (never with a spoofed parent) and its output says closing the terminal may close Service Studio.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'detach'
function Assert($ok, $what) { if (-not $ok) { throw $what } }
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class DetachJob {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr a, string n);
  [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr j, int c, IntPtr i, int l);
  [DllImport("kernel32.dll")] public static extern bool AssignProcessToJobObject(IntPtr j, IntPtr p);
  [DllImport("kernel32.dll")] static extern bool IsProcessInJob(IntPtr p, IntPtr j, out bool r);
  [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
  [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int a, bool i, int pid);
  // A job that kills its processes when its last handle closes (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, 0x2000), and lets them
  // break away when asked (JOB_OBJECT_LIMIT_BREAKAWAY_OK, 0x800).
  public static IntPtr Make(bool breakawayOk) {
    var j = CreateJobObjectW(IntPtr.Zero, null);
    var buf = Marshal.AllocHGlobal(144);   // JOBOBJECT_EXTENDED_LIMIT_INFORMATION (x64): LimitFlags at offset 16
    for (int i = 0; i < 144; i++) Marshal.WriteByte(buf, i, 0);
    Marshal.WriteInt32(buf, 16, breakawayOk ? 0x2800 : 0x2000);
    if (!SetInformationJobObject(j, 9, buf, 144)) throw new Exception("SetInformationJobObject " + Marshal.GetLastWin32Error());
    return j;
  }
  public static bool InJob(int pid, IntPtr job) { var h = OpenProcess(0x1000, false, pid); bool r; IsProcessInJob(h, job, out r); CloseHandle(h); return r; }
}
'@
$agentNames = 'CLAUDE_SESSION_ID', 'CLAUDE_CODE_SESSION_ID', 'CODEX_SESSION_ID', 'CLAUDECODE', 'QWEN_CODE', 'GEMINI_CLI', 'CI', 'GITHUB_ACTIONS', 'OML_GATED_APPROVED'
$names = $agentNames + 'ProgramFiles', 'ProgramW6432', 'ProgramFiles(x86)'
$saved = @{}; foreach ($n in $names) { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
$savedLocalAppData = $env:LOCALAPPDATA
# oml finds the fake Service Studio where it finds the real one: under Program Files (a scratch one here, set below).
$fakePf = Join-Path $Tmp 'fake-program-files'
$launchRecord = $null; $fake = Join-Path $fakePf 'OutSystems\Service Studio 11\Service Studio'
function Fake-Studios { @(Get-Process -Name ServiceStudio -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($fake, [StringComparison]::OrdinalIgnoreCase) }) }
try {
  $launchRecord = Save-LaunchRecord
  $realBefore = @(Get-RealLaunchState)
  & dotnet build (Join-Path $PSScriptRoot '..\studio\tests\fake-host\FakeHost.csproj') -c Release -f net10.0 --nologo -v q -o $fake 2>&1 | Out-Null
  Assert (Test-Path -LiteralPath (Join-Path $fake 'ServiceStudio.exe')) 'the fake Service Studio builds'
  Assert (@(Fake-Studios).Count -eq 0) 'no fake Service Studio runs before the check'
  foreach ($n in $agentNames) { Remove-Item -LiteralPath "Env:$n" -ErrorAction SilentlyContinue }   # a console counts as a person only without them
  Set-ProgramFilesRoot $fakePf
  # The stand-in terminal runs in this folder: its config says warm off, usage.log on and json output (the answer's size is read from the usage log line).
  $termDir = Join-Path $Tmp 'terminal'; Set-TestConfig $termDir @{ 'usage.log' = $true; 'output.format' = 'json' }
  foreach ($breakawayOk in $true, $false) {
    $label = if ($breakawayOk) { 'a job that allows breakaway' } else { 'a job that does not allow breakaway' }
    Clear-LaunchRecord
    $root1 = Join-Path $Tmp "home-$breakawayOk"; $home1 = Join-Path $root1 'oml-cli\studio'; New-Item -ItemType Directory -Force $home1 | Out-Null
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $probe.Start(); $port = $probe.LocalEndpoint.Port; $probe.Stop()
    Set-Content -LiteralPath (Join-Path $home1 'config.json') -Value "{`"port`": $port}"
    $env:LOCALAPPDATA = $root1   # the data folder is %LOCALAPPDATA%\oml-cli\studio
    $job = [DetachJob]::Make($breakawayOk)
    $log = Join-Path $env:LOCALAPPDATA 'oml-cli\usage.jsonl'   # this iteration's own root
    $fakePid = $null
    try {
      # The stand-in terminal: a hidden console cmd, in the job at once; it waits 3 s so oml studio start runs inside the job.
      $terminal = Start-Process -FilePath cmd.exe -ArgumentList '/c', "ping -n 4 127.0.0.1 >nul & `"$Oml`" studio start" -WindowStyle Hidden -PassThru -WorkingDirectory $termDir
      $null = $terminal.Handle
      Assert ([DetachJob]::AssignProcessToJobObject($job, $terminal.Handle)) "the stand-in terminal joins the job ($label)"
      $deadline = (Get-Date).AddSeconds(90)
      while (@(Fake-Studios).Count -eq 0 -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
      $found = @(Fake-Studios)
      Assert ($found.Count -eq 1) "oml studio start started the fake Service Studio ($label): $(if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Raw })"
      $fakePid = $found[0].Id
      if (-not $breakawayOk) {
        Assert ([DetachJob]::InJob($fakePid, $job)) "without breakaway the fake Service Studio stays in the terminal's job (no spoofed parent)"
        # The answer is not captured here (a redirected oml is no person); the usage log keeps its size: the note adds ~250 bytes.
        $deadline = (Get-Date).AddSeconds(30)
        while (-not ((Test-Path -LiteralPath $log) -and (Get-Content -LiteralPath $log -Raw) -match '"bytes"') -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
        $bytesInJob = [int]((Get-Content -LiteralPath $log -Raw | ConvertFrom-Json).bytes)
        Assert ($bytesInJob -gt $bytesOut + 150) "without breakaway oml studio start adds the note that closing the terminal may close Service Studio (answer $bytesInJob bytes, with breakaway $bytesOut)"
        Write-Host "ok   studio start: in a job that forbids breakaway it starts plainly and says so ($label)"
        continue
      }
      Assert (-not [DetachJob]::InJob($fakePid, $job)) "the fake Service Studio is outside the terminal's job ($label)"
      $bytesOut = [int]((Get-Content -LiteralPath $log -Raw | ConvertFrom-Json).bytes)
      Start-Sleep -Milliseconds 500
      [void][DetachJob]::CloseHandle($job); $job = [IntPtr]::Zero   # the terminal is closed: the job kills what is in it
      $terminal.WaitForExit(10000) | Out-Null
      Start-Sleep -Seconds 2
      Assert ([bool](Get-Process -Id $fakePid -ErrorAction SilentlyContinue)) "the fake Service Studio still runs after the terminal's job closed ($label)"
      Write-Host "ok   studio start: the fake Service Studio outlives the terminal's kill-on-close job ($label)"
    } finally {
      if ($job -ne [IntPtr]::Zero) { [void][DetachJob]::CloseHandle($job) }
      foreach ($p in @(Fake-Studios)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
  }
  Assert-RealLaunchUnchanged $realBefore 'the detached start checks'
} finally {
  foreach ($p in @(Fake-Studios)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
  foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  $env:LOCALAPPDATA = $savedLocalAppData
  Restore-LaunchRecord $launchRecord
  Remove-TestWorkFolder $Tmp
}
