# Golden outputs of every oml command: stdout, stderr and exit code for --help, one typical argument error and one success path
# (where it can run here), recorded in tests/golden/<command>.json and compared byte for byte (after the normaliser below).
# A cleanup, a refactor or a dependency change that is meant to change no output runs this unit and gets a diff when it does.
#
# Usage: pwsh -NoProfile -File tests\golden-check.ps1 [-Oml <oml.exe>] [-Tmp <folder>] [-Only cmd,cmd] [-Throttle N]
#        pwsh -NoProfile -File tests\golden-check.ps1 -Update [-Only cmd,cmd]   (re-records: only on purpose, after a change that is
#        meant to change the output; read the git diff of tests/golden before committing it)
# regress.ps1 runs it as the unit golden-check (the work folder is the unit's own).
#
# How a case runs: each golden file is one job with its own folder: a project (config: warm pool off, usage log off), mods\ with the
# fixture modules (built from tests\logic.json, edits.json, rest.json and service.json by oml itself, about 8 s), out\ for what a case
# writes, and its own TEMP, APPDATA and LOCALAPPDATA (nothing of the person's is read or written; no OML_* variable). The cases of one
# file run one after the other in that folder (a later case may read what an earlier one made: memory init, then add, then recall);
# the files run side by side. Args may use {job} {mods} {out} {a} {a2} {blank} {svc} {rest} {tests} {repo} (paths with forward slashes).
# A case may also carry "stdin" and "files" / "filesBase64" (path below the job folder -> text / base 64), written before it runs.
# "skipped" lists what has no success case here and why.
#
# The normaliser (tests/golden-lib.ps1, New-GoldenRules) changes only what truly varies. Each rule, in this order:
#   1. paths: the job folder -> <JOB>, tests\ -> <TESTS>, the repository -> <REPO>, the run's work folder -> <TMP>, the user profile
#      -> <HOME>; any mix of \, \\ (JSON) and / between the parts, any case;
#   2. the Service Studio folder (C:\Program Files\OutSystems\Service Studio 11\Service Studio) -> <SS-DIR>;
#   3. the oml version of the build (whole word) -> <OML-VERSION>, so a version bump alone changes no golden;
#   4. a Service Studio build number 11.x.y.z -> <SS-VERSION> (it is in the modules oml makes and in `oml version`);
#   5. "runtime":"..." -> "runtime":"<RUNTIME>" (the .NET patch version of the machine);
#   6. a date with a time (2026-12-10T12:57:42.42+00:00) -> <TIME>, and the day of the run on its own -> <TODAY>;
#   7. the timing numbers "ms", "seconds" and "elapsedSeconds" -> <N> (the value only);
#   8. "size":<digits> -> "size":<N> and "sha256":"<64 hex>" -> "sha256":"<SHA256>" (a module saved twice differs by a few bytes);
#   9. a stamp in a file name or id (20261210-170503, 20261210T130502Z) -> <STAMP>;
#  10. a GUID -> <GUID>;
#  11. a key that every `oml new` makes anew, "key":"<22 characters>" -> "key":"<KEY>";
#  12. the machine name -> <MACHINE>.
# Nothing else is changed: no sorting, no trimming, no line-ending change.
# The fixture modules are committed (tests/golden/fixtures): a module made by `oml new` has a random key, and the order of some of
# oml's output depends on it (a rebuilt module gave `query` and `review` a different order on every run). -RebuildFixtures remakes them
# (after a Service Studio update, say), then -Update re-records every golden. Lists that the model keeps as sets (entities,
# structures, REST APIs, a template's references) are put in name order by oml; tests/order-check.ps1 runs them in six processes.
# `new --templates` lists this machine's templates, so it is not recorded here.
param([string]$Oml, [string]$Tmp, [switch]$Update, [switch]$RebuildFixtures, [string[]]$Only, [int]$Throttle = 8)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'lib.ps1')
. (Join-Path $PSScriptRoot 'golden-lib.ps1')
if (-not $Oml) { $Oml = Join-Path $repo 'src\bin\Release\net10.0\oml.exe' }
if (-not $Tmp) { $Tmp = Join-Path $repo 'tmp' }
$Oml = [IO.Path]::GetFullPath($Oml)
$tests = $PSScriptRoot
$goldenDir = Join-Path $tests 'golden'
$libPath = Join-Path $tests 'golden-lib.ps1'
$work = New-TestFolder $Tmp 'golden'
$watch = [Diagnostics.Stopwatch]::StartNew()
try {
  $setupRoot = Join-Path $work 'setup'
  $setupEnv = New-GoldenEnvFolders $setupRoot
  $version = (Invoke-GoldenOml -Oml $Oml -Arguments @('version') -Cwd $work -EnvSet $setupEnv).Out | ConvertFrom-Json | ForEach-Object oml
  $fx = Join-Path $tests 'golden\fixtures'
  if ($RebuildFixtures) {
    $build = Join-Path $work 'fxbuild'
    Build-GoldenFixtures -Oml $Oml -Tests $tests -Dir $build -SetupEnv $setupEnv
    New-Item -ItemType Directory -Force $fx | Out-Null
    foreach ($f in $script:GoldenFixtureNames) { Copy-Item -LiteralPath (Join-Path $build "$f.oml") $fx -Force }
    Write-Host "ok   golden: fixtures rebuilt in tests/golden/fixtures; now re-record: pwsh tests/golden-check.ps1 -Update"
    return
  }
  foreach ($f in $script:GoldenFixtureNames) { Require-TestFile (Join-Path $fx "$f.oml") "golden fixture $f.oml (pwsh tests/golden-check.ps1 -RebuildFixtures makes them)" }
  Initialize-GoldenSetup -Oml $Oml -Fixtures $fx -Work $work -SetupEnv $setupEnv
  $setupSeconds = [int]$watch.Elapsed.TotalSeconds

  $files = @(Get-ChildItem -LiteralPath $goldenDir -Filter '*.json' | Where-Object { -not $Only -or $Only -contains $_.BaseName })
  if ($Only) { $missing = @($Only | Where-Object { $files.BaseName -notcontains $_ }); if ($missing) { throw "golden-check: no golden file for $($missing -join ', ') in $goldenDir" } }
  if (-not $files.Count) { throw "golden-check: no golden files in $goldenDir" }
  $jobsRoot = Join-Path $work 'jobs'
  $results = $files | ForEach-Object -ThrottleLimit $Throttle -Parallel {
    . $using:libPath
    $spec = Read-GoldenFile $_.FullName
    $name = $_.BaseName
    $job = New-GoldenJob -Root $using:jobsRoot -Name $name -Fixtures $using:fx -SetupRoot $using:setupRoot
    $paths = @{}
    $paths[$job.Path] = '<JOB>'; $paths[$using:tests] = '<TESTS>'; $paths[$using:repo] = '<REPO>'; $paths[$using:work] = '<TMP>'
    $paths[[Environment]::GetFolderPath('UserProfile')] = '<HOME>'
    $rules = New-GoldenRules -Paths $paths -OmlVersion $using:version
    $recorded = [System.Collections.Generic.List[object]]::new(); $failures = [System.Collections.Generic.List[string]]::new()
    $sw = [Diagnostics.Stopwatch]::StartNew()
    foreach ($c in $spec.cases) {
      foreach ($group in @(@($c.files, $false), @($c.filesBase64, $true))) {
        if (-not $group[0]) { continue }
        foreach ($p in $group[0].PSObject.Properties) {
          $target = Join-Path $job.Path $p.Name
          New-Item -ItemType Directory -Force (Split-Path $target -Parent) | Out-Null
          if ($group[1]) { [IO.File]::WriteAllBytes($target, [Convert]::FromBase64String($p.Value)) }
          else { [IO.File]::WriteAllText($target, (Expand-GoldenTokens $p.Value $job $using:tests $using:repo), [Text.UTF8Encoding]::new($false)) }
        }
      }
      $argv = @($c.args | ForEach-Object { Expand-GoldenTokens $_ $job $using:tests $using:repo })
      $stdin = if ($c.stdin) { Expand-GoldenTokens $c.stdin $job $using:tests $using:repo } else { $null }
      $r = Invoke-GoldenOml -Oml $using:Oml -Arguments $argv -Cwd $job.Path -EnvSet $job.Env -Stdin $stdin
      $out = ConvertTo-GoldenNormal $r.Out $rules; $err = ConvertTo-GoldenNormal $r.Err $rules
      $rec = [pscustomobject]@{ id = $c.id; args = @($c.args); stdin = $c.stdin; files = $c.files; filesBase64 = $c.filesBase64; exit = $r.Exit; stdout = $out; stderr = $err }
      $recorded.Add($rec)
      if (-not $using:Update) {
        $want = ($c.stdout -join ''); $wantErr = ($c.stderr -join '')
        if ($r.Exit -ne $c.exit) { $failures.Add("$name/$($c.id): exit $($r.Exit), expected $($c.exit)") }
        if ($out -cne $want) { $failures.Add("$name/$($c.id): stdout " + (Get-GoldenDiff $want $out)) }
        if ($err -cne $wantErr) { $failures.Add("$name/$($c.id): stderr " + (Get-GoldenDiff $wantErr $err)) }
      }
    }
    [pscustomobject]@{ Name = $name; Command = $spec.command; Cases = $recorded; Skipped = @($spec.skipped); Failures = $failures; Seconds = [math]::Round($sw.Elapsed.TotalSeconds, 1) }
  }

  $caseCount = ($results | ForEach-Object { $_.Cases.Count } | Measure-Object -Sum).Sum
  $skippedCount = ($results | ForEach-Object { @($_.Skipped | Where-Object { $_ }).Count } | Measure-Object -Sum).Sum
  if ($Update) {
    foreach ($res in $results) { Write-GoldenFile -Path (Join-Path $goldenDir "$($res.Name).json") -Command $res.Command -Cases $res.Cases -Skipped @($res.Skipped | Where-Object { $_ }) }
    Write-Host "ok   golden: re-recorded $caseCount cases of $($results.Count) files in tests/golden ($([int]$watch.Elapsed.TotalSeconds) s)"
    return
  }
  $failures = @($results | ForEach-Object { $_.Failures })
  if ($failures.Count) {
    foreach ($f in $failures) { Write-Host "FAIL golden $f" }
    throw "golden-check: $($failures.Count) differences in $($results.Where({ $_.Failures.Count }).Count) commands. Re-record only on purpose: pwsh tests/golden-check.ps1 -Update -Only <command>"
  }
  Write-Host "ok   golden: $caseCount cases, $($results.Count) command files, $skippedCount success paths skipped (setup $setupSeconds s, total $([int]$watch.Elapsed.TotalSeconds) s)"
}
finally { Remove-TestWorkFolder $work }

