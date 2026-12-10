# Does oml print the same under another culture? Runs a representative set of commands (inspect, describe, find, check, query,
# spec check, apply to a staged copy, map build and brief, doc search, config show) four times: with the invariant culture
# (the reference), then tr-TR (the dotless I: "TITLE".ToLower() is "tıtle"), de-DE (decimal comma, day.month.year) and ar-SA
# (Arabic digits, the Hijri calendar), and compares each culture's stdout, stderr and exit code with the reference, after the
# normaliser of golden-check.ps1.
#
# How the culture is set: .NET reads CurrentCulture from the Windows user profile, and no environment variable changes it. The
# child process gets DOTNET_STARTUP_HOOKS=<CultureHook.dll> (built here from tests/golden/culture-hook, about 10 s) and
# CULTURE_CHECK_NAME; the hook sets CultureInfo.DefaultThreadCurrentCulture, DefaultThreadCurrentUICulture, CurrentCulture and
# CurrentUICulture before Main. Only that child process is affected; no setting of the system or the user changes.
#
# The known differences are listed in tests/golden/culture-known.txt (case, culture, hash of the difference, what differs, where in
# the source). This unit fails only on a difference that is not in the list, so that the culture work (CA1305 / CA1310: ordinal or
# invariant comparison and formatting) can drive the list to zero; a listed difference that no longer shows is reported, to be
# removed from the file. -Update rewrites the file from the current run and keeps the "where" notes of the entries that stay.
#
# Usage: pwsh -NoProfile -File tests\culture-check.ps1 [-Oml <oml.exe>] [-Tmp <folder>] [-Update] [-Verbose]
param([string]$Oml, [string]$Tmp, [switch]$Update)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'lib.ps1')
. (Join-Path $PSScriptRoot 'golden-lib.ps1')
if (-not $Oml) { $Oml = Join-Path $repo 'src\bin\Release\net10.0\oml.exe' }
if (-not $Tmp) { $Tmp = Join-Path $repo 'tmp' }
$Oml = [IO.Path]::GetFullPath($Oml)
$tests = $PSScriptRoot
$libPath = Join-Path $tests 'golden-lib.ps1'
$knownFile = Join-Path $tests 'golden\culture-known.txt'
$fx = Join-Path $tests 'golden\fixtures'
$work = New-TestFolder $Tmp 'culture'
$watch = [Diagnostics.Stopwatch]::StartNew()

# The case list: id, the command line ({a} {a2} {blank} {mods} {out} {tests} as in golden-check.ps1), and whether the culture of a
# case is the one of its run or the invariant one (a step that reads what an earlier step wrote: the difference is the writer's).
$cases = @(
  @{ id = 'inspect'; line = 'inspect {a} --own' },
  @{ id = 'describe'; line = 'describe {a} SumCustomerOrders' },
  @{ id = 'describe-lowercase-name'; line = 'describe {a} order' },
  @{ id = 'inspect-only-upper'; line = 'inspect {a} --only UIFLOWS,ENTITIES,SITEPROPERTIES' },
  @{ id = 'find'; line = 'find ID* {a}' },
  @{ id = 'find-lowercase-id'; line = 'find id {a}' },
  @{ id = 'find-upper-i-pattern'; line = 'find *INPUT* {a}' },
  @{ id = 'describe-lowercase-i'; line = 'describe {a} captioninput' },
  @{ id = 'check-fail-on-upper'; line = 'check {a} --fail-on HIGH' },
  @{ id = 'new-kind-upper'; line = 'new {out}/n.oml --name N --kind WEBRESPONSIVE' },
  @{ id = 'spec-key-upper'; line = 'spec ENTITIES' },
  @{ id = 'find-wildcard-lower-i'; line = 'find *i* {a}' },
  @{ id = 'find-text-lower-i'; line = 'find {a} --text "input id"' },
  @{ id = 'find-text'; line = 'find {a} --text "Invoice ID items orders"' },
  @{ id = 'check'; line = 'check {a}' },
  @{ id = 'check-sql'; line = 'check {sql}' },
  @{ id = 'validate-sql'; line = 'validate {sql} --warnings' },
  @{ id = 'inspect-sql'; line = 'inspect {sql} --own --only actions' },
  @{ id = 'describe-sql'; line = 'describe {sql} SearchCustomers --sql' },
  @{ id = 'export-sql'; line = 'export {sql} SummarizeCustomers' },
  @{ id = 'query'; line = 'query {a} "Root { Name }"' },
  @{ id = 'spec-check'; line = 'spec check {tests}/logic.json --module {blank}' },
  @{ id = 'apply-staged'; line = 'apply {blank} {tests}/logic.json {out}/applied.oml' },
  @{ id = 'apply-staged-read'; line = 'inspect {out}/applied.oml --own'; readAs = 'invariant' },
  @{ id = 'map-build'; line = 'map build golden --in {mods}' },
  @{ id = 'map-brief'; line = 'map brief --project golden' },
  @{ id = 'doc-search'; line = 'doc --search "aggregate id index" --top 5' },
  @{ id = 'doc-search-upper-i'; line = 'doc --search "INDEX ID INPUT" --top 5' },
  @{ id = 'doc-read-xlsx'; line = 'doc read {tests}/fixtures/docs/sheet.xlsx' },
  @{ id = 'doc-read-xls'; line = 'doc read {tests}/fixtures/docs/sheet.xls' },
  @{ id = 'tree-lowercase-i'; line = 'tree {a} customerid' },
  @{ id = 'spec-expr-upper'; line = 'spec expr "IF(TRUE, 1, 2)"' },
  @{ id = 'query-upper'; line = 'query {a} "Root { NAME KIND }"' },
  @{ id = 'inspect-changed-since'; line = 'inspect {a} --changed-since 2026-12-01 --only entities' },
  @{ id = 'learn-usage'; line = 'learn usage --file {tests}/evolve-sample.jsonl' },
  @{ id = 'memory-init'; line = 'memory init --dir {job}' },
  @{ id = 'memory-add-valid-from'; line = 'memory add "culture fact" --kind fact --valid-from 2026-01-02' },
  @{ id = 'memory-recall'; line = 'memory recall "culture fact ID"' },
  @{ id = 'config-show'; line = 'config show' }
)
$cultures = @('invariant', 'tr-TR', 'de-DE', 'ar-SA')

try {
  # The hook, built in a scratch folder with its own empty Directory.Build.props, so no file above it changes the build.
  $hookSrc = Join-Path $work 'hook-src'; $hookOut = Join-Path $work 'hook'
  New-Item -ItemType Directory -Force $hookSrc | Out-Null
  Copy-Item (Join-Path $tests 'golden\culture-hook\*') $hookSrc -Include '*.cs', '*.csproj'
  Set-Content (Join-Path $hookSrc 'Directory.Build.props') '<Project />' -Encoding utf8NoBOM
  $build = & dotnet build (Join-Path $hookSrc 'CultureHook.csproj') -c Release -o $hookOut --nologo -v q 2>&1
  $hookDll = Join-Path $hookOut 'CultureHook.dll'
  if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $hookDll)) { throw "culture-check: the culture hook did not build:`n$($build -join "`n")" }

  $setupRoot = Join-Path $work 'setup'
  $setupEnv = New-GoldenEnvFolders $setupRoot
  $version = (Invoke-GoldenOml -Oml $Oml -Arguments @('version') -Cwd $work -EnvSet $setupEnv).Out | ConvertFrom-Json | ForEach-Object oml
  foreach ($f in $script:GoldenFixtureNames) { Require-TestFile (Join-Path $fx "$f.oml") "golden fixture $f.oml (pwsh tests/golden-check.ps1 -RebuildFixtures makes them)" }
  Initialize-GoldenSetup -Oml $Oml -Fixtures $fx -Work $work -SetupEnv $setupEnv

  $jobsRoot = Join-Path $work 'jobs'
  $runs = $cultures | ForEach-Object -ThrottleLimit 4 -Parallel {
    . $using:libPath
    $culture = $_
    $job = New-GoldenJob -Root $using:jobsRoot -Name $culture -Fixtures $using:fx -SetupRoot $using:setupRoot -ExtraEnv @{ DOTNET_STARTUP_HOOKS = $using:hookDll; CULTURE_CHECK_NAME = $culture }
    $paths = @{}
    $paths[$job.Path] = '<JOB>'; $paths[$using:tests] = '<TESTS>'; $paths[$using:repo] = '<REPO>'; $paths[$using:work] = '<TMP>'
    $paths[[Environment]::GetFolderPath('UserProfile')] = '<HOME>'
    $rules = New-GoldenRules -Paths $paths -OmlVersion $using:version
    $out = [ordered]@{}
    foreach ($c in $using:cases) {
      $argv = @(Split-GoldenArgs (Expand-GoldenTokens $c.line $job $using:tests $using:repo))
      $envSet = $job.Env
      if ($c.readAs -eq 'invariant') { $envSet = $job.Env.Clone(); $envSet['CULTURE_CHECK_NAME'] = 'invariant' }
      $r = Invoke-GoldenOml -Oml $using:Oml -Arguments $argv -Cwd $job.Path -EnvSet $envSet
      $out[$c.id] = [pscustomobject]@{ Exit = $r.Exit; Out = (ConvertTo-GoldenNormal $r.Out $rules); Err = (ConvertTo-GoldenNormal $r.Err $rules) }
    }
    [pscustomobject]@{ Culture = $culture; Results = $out }
  }
  $byCulture = @{}; foreach ($r in $runs) { $byCulture[$r.Culture] = $r.Results }
  $reference = $byCulture['invariant']

  # Every difference: case, culture, a hash of the differing text, a short description.
  $found = [System.Collections.Generic.List[object]]::new()
  foreach ($culture in $cultures | Where-Object { $_ -ne 'invariant' }) {
    foreach ($c in $cases) {
      $ref = $reference[$c.id]; $cur = $byCulture[$culture][$c.id]
      foreach ($part in @(@('exit', "$($ref.Exit)", "$($cur.Exit)"), @('stdout', $ref.Out, $cur.Out), @('stderr', $ref.Err, $cur.Err))) {
        if ($part[1] -ceq $part[2]) { continue }
        $diffText = if ($part[0] -eq 'exit') { "exit $($part[1]) -> $($part[2])" } else {
          $a = @($part[1] -split "`n"); $b = @($part[2] -split "`n")
          (0..([math]::Max($a.Count, $b.Count) - 1) | Where-Object { $a[$_] -cne $b[$_] } | ForEach-Object { "- $($a[$_])`n+ $($b[$_])" }) -join "`n"
        }
        $sha = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("$($c.id)|$culture|$($part[0])|$diffText"))
        $hash = ([BitConverter]::ToString($sha) -replace '-', '').Substring(0, 12).ToLowerInvariant()
        $what = if ($part[0] -eq 'exit') { $diffText } else { "$($part[0]) " + (Get-GoldenDiff $part[1] $part[2]) }
        if ($what.Length -gt 260) { $what = $what.Substring(0, 260) + '...' }
        $found.Add([pscustomobject]@{ Case = $c.id; Culture = $culture; Part = $part[0]; Hash = $hash; What = $what })
      }
    }
  }

  # The known list: case, culture, hash, what differs, where in the source (the last column is kept by hand).
  $known = [ordered]@{}
  if (Test-Path -LiteralPath $knownFile) {
    foreach ($line in Get-Content -LiteralPath $knownFile -Encoding utf8) {
      if (-not $line.Trim() -or $line.StartsWith('#')) { continue }
      $cols = $line -split "`t"
      $known["$($cols[0])|$($cols[1])|$($cols[2])"] = if ($cols.Count -gt 4) { $cols[4] } else { '' }
    }
  }
  $foundKeys = @($found | ForEach-Object { "$($_.Case)|$($_.Culture)|$($_.Hash)" })
  $new = @($found | Where-Object { -not $known.Contains("$($_.Case)|$($_.Culture)|$($_.Hash)") })
  $gone = @($known.Keys | Where-Object { $foundKeys -notcontains $_ })

  if ($Update) {
    $header = @(
      '# Differences between oml run under the invariant culture and under tr-TR, de-DE and ar-SA (tests/culture-check.ps1). Phase 7 of the',
      '# cleanup drives this list to zero. Columns (tab-separated): case, culture, hash of the difference, what differs, where in the source.',
      '# Written by culture-check.ps1 -Update; only the last column is kept from the old file, so edit it by hand.'
    )
    $rows = foreach ($f in $found | Sort-Object Case, Culture, Part) {
      $key = "$($f.Case)|$($f.Culture)|$($f.Hash)"
      "$($f.Case)`t$($f.Culture)`t$($f.Hash)`t$($f.What -replace "`t", ' ')`t$(if ($known.Contains($key)) { $known[$key] } else { '' })"
    }
    [IO.File]::WriteAllText($knownFile, (($header + $rows) -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
    Write-Host "ok   culture: $($found.Count) differences written to tests/golden/culture-known.txt ($([int]$watch.Elapsed.TotalSeconds) s)"
    return
  }
  foreach ($g in $gone) { Write-Host "note culture: no longer differs, remove from tests/golden/culture-known.txt: $g" }
  if ($new.Count) {
    foreach ($n in $new) { Write-Host "FAIL culture $($n.Culture) $($n.Case) ($($n.Part)): $($n.What)  [hash $($n.Hash)]" }
    throw "culture-check: $($new.Count) new differences under another culture (known: $($known.Count)). Fix the code; or, if it is a known one, record it: pwsh tests/culture-check.ps1 -Update"
  }
  Write-Host "ok   culture: $($cases.Count) commands under $($cultures.Count - 1) cultures, $($found.Count) known differences, 0 new ($([int]$watch.Elapsed.TotalSeconds) s)"
}
finally { Remove-TestWorkFolder $work }

