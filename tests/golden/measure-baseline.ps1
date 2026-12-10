# Sizes and startup of one or more oml builds, as a Markdown table: the numbers a cleanup phase reports before and after.
# Sizes: oml.exe, oml.dll, OmlCli.Core.dll and every other shipped dll (the folder of the build), and the total of the folder.
# Startup: for `oml version`, `oml doc --search aggregate` and `oml inspect <fixture> --own`, N runs each, one fresh process per run,
# the builds and commands interleaved (build A, build B, next command, ... then the next round), so a busy machine hits all alike;
# one untimed round first (disk cache). The warm pool is off (the project config of the work folder), and the process has its own
# TEMP, APPDATA and LOCALAPPDATA with the self-test record, so nothing of the person's is read. Medians and minimums in ms.
#
# Usage: pwsh -NoProfile -File tests\golden\measure-baseline.ps1 -Build 'R2R=C:\path\r2r\oml.exe','JIT=C:\path\oml.exe' [-Runs 15] [-Out file.md]
# The R2R build: dotnet publish src/OmlCli.csproj -c Release -p:Version=<v> -r win-x64 --self-contained false -p:UseAppHost=true
#   -p:PublishReadyToRun=true -o <folder>   (what release.ps1 publishes).
param([Parameter(Mandatory)][string[]]$Build, [int]$Runs = 15, [string]$Tmp, [string]$Out)
$ErrorActionPreference = 'Stop'
$tests = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $tests 'lib.ps1')
. (Join-Path $tests 'golden-lib.ps1')
if (-not $Tmp) { $Tmp = Join-Path ([IO.Path]::GetFullPath((Join-Path $tests '..'))) 'tmp' }
$builds = foreach ($b in @($Build | ForEach-Object { $_ -split ',(?=[A-Za-z0-9_-]+=)' })) { $label, $path = $b -split '=', 2; [pscustomobject]@{ Label = $label; Exe = [IO.Path]::GetFullPath($path); Dir = Split-Path ([IO.Path]::GetFullPath($path)) -Parent } }
foreach ($b in $builds) { Require-TestFile $b.Exe "oml.exe of build $($b.Label)" }
$fixtures = Join-Path $PSScriptRoot 'fixtures'
$work = New-TestFolder $Tmp 'baseline'
$md = [System.Collections.Generic.List[string]]::new()
try {
  # --- sizes ---
  $md.Add('### Sizes (bytes)'); $md.Add('')
  $files = @('oml.exe', 'oml.dll', 'OmlCli.Core.dll', 'OmlCli.Shared.dll') + @($builds | ForEach-Object { Get-ChildItem -LiteralPath $_.Dir -File | Where-Object { $_.Extension -eq '.dll' } | ForEach-Object Name } | Sort-Object -Unique | Where-Object { $_ -notin 'oml.dll', 'OmlCli.Core.dll', 'OmlCli.Shared.dll' })
  $files = @($files | Select-Object -Unique) + @('studio\ServiceStudioBridge.dll', 'studio\ServiceStudioBridge.Hook.dll')
  $md.Add('| file | ' + (($builds | ForEach-Object Label) -join ' | ') + ' |'); $md.Add('|---|' + (('---:|') * $builds.Count))
  foreach ($f in $files) { $md.Add("| $f | " + (($builds | ForEach-Object { $p = Join-Path $_.Dir $f; if (Test-Path -LiteralPath $p) { '{0:N0}' -f (Get-Item -LiteralPath $p).Length } else { '-' } }) -join ' | ') + ' |') }
  $md.Add('| **all dll and exe files** | ' + (($builds | ForEach-Object { '{0:N0}' -f ((Get-ChildItem -LiteralPath $_.Dir -Recurse -File | Where-Object { $_.Extension -in '.dll', '.exe' } | Measure-Object Length -Sum).Sum) }) -join ' | ') + ' |')
  $md.Add('| **whole folder** | ' + (($builds | ForEach-Object { '{0:N0}' -f ((Get-ChildItem -LiteralPath $_.Dir -Recurse -File | Measure-Object Length -Sum).Sum) }) -join ' | ') + ' |')
  $md.Add('')

  # --- startup ---
  $envSet = New-GoldenEnvFolders (Join-Path $work 'env')
  Initialize-GoldenSetup -Oml $builds[0].Exe -Fixtures $fixtures -Work $work -SetupEnv $envSet   # the self-test record, once
  $a = Join-Path $fixtures 'a.oml'
  $commands = @(
    @{ Name = 'oml version'; Args = @('version') },
    @{ Name = 'oml doc --search aggregate'; Args = @('doc', '--search', 'aggregate') },
    @{ Name = 'oml inspect <fixture> --own'; Args = @('inspect', $a, '--own') }
  )
  $times = @{}
  foreach ($b in $builds) { foreach ($c in $commands) { $times["$($b.Label)|$($c.Name)"] = [System.Collections.Generic.List[double]]::new() } }
  for ($round = 0; $round -le $Runs; $round++) {
    foreach ($c in $commands) {
      foreach ($b in $builds) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $r = Invoke-GoldenOml -Oml $b.Exe -Arguments $c.Args -Cwd $work -EnvSet $envSet
        $sw.Stop()
        if ($r.Exit -ne 0) { throw "measure-baseline: $($b.Label) $($c.Name) exited $($r.Exit): $($r.Err)" }
        if ($round -gt 0) { $times["$($b.Label)|$($c.Name)"].Add($sw.Elapsed.TotalMilliseconds) }
      }
    }
  }
  function Get-Median($v) { $s = @($v | Sort-Object); $n = $s.Count; if ($n % 2) { $s[($n - 1) / 2] } else { ($s[$n / 2 - 1] + $s[$n / 2]) / 2 } }
  $md.Add("### Startup (ms, $Runs interleaved runs each, median / min)"); $md.Add('')
  $md.Add('| command | ' + (($builds | ForEach-Object Label) -join ' | ') + ' |'); $md.Add('|---|' + (('---:|') * $builds.Count))
  foreach ($c in $commands) {
    $md.Add("| $($c.Name) | " + (($builds | ForEach-Object { $v = $times["$($_.Label)|$($c.Name)"]; '{0:N0} / {1:N0}' -f (Get-Median $v), ($v | Measure-Object -Minimum).Minimum }) -join ' | ') + ' |')
  }
  $md.Add('')
  $text = $md -join "`n"
  if ($Out) { Set-Content -LiteralPath $Out -Value $text -Encoding utf8NoBOM }
  $text
}
finally { Remove-TestWorkFolder $work }
