# Lists come out in the same order in every process. Each command below runs six times in separate processes on the committed
# golden fixtures, and the six outputs must be equal. Service Studio's model keeps its module collections (entities, structures,
# REST APIs, site properties, a template's references) as sets that it lists in a different order in every process; oml puts
# them in name order. golden-check records one run of each of these commands; this check is what catches the order flipping.
# Usage: pwsh -NoProfile -File tests\order-check.ps1 [-Oml <oml.exe>] [-Tmp <folder>]
param([string]$Oml, [string]$Tmp, [int]$Repeat = 6)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'lib.ps1')
. (Join-Path $PSScriptRoot 'golden-lib.ps1')
if (-not $Oml) { $Oml = Join-Path $repo 'src\bin\Release\net10.0\oml.exe' }
if (-not $Tmp) { $Tmp = Join-Path $repo 'tmp' }
$Oml = [IO.Path]::GetFullPath($Oml)
$libPath = Join-Path $PSScriptRoot 'golden-lib.ps1'
$fx = Join-Path $PSScriptRoot 'golden\fixtures'
$work = New-TestFolder $Tmp 'order'
try {
  foreach ($f in 'a', 'a2', 'rest') { Require-TestFile (Join-Path $fx "$f.oml") "golden fixture $f.oml" }
  $envSet = New-GoldenEnvFolders (Join-Path $work 'env')
  $cwd = Join-Path $work 'cwd'; New-Item -ItemType Directory -Force $cwd | Out-Null
  Write-GoldenConfig $cwd
  # {out} is a folder of its own in every run, and its name is taken out of the answer before the runs are compared.
  $cases = @(
    @{ Name = 'query entities (a)';      Args = @('query', '{fx}/a.oml', 'Root { Entities { Name Attributes { Name } } }') },
    @{ Name = 'query entities (a2)';     Args = @('query', '{fx}/a2.oml', 'Root { Entities { Name } }') },
    @{ Name = 'query module sets (rest)'; Args = @('query', '{fx}/rest.oml', 'Root { Integrations { Name } SiteProperties { Name } Structures { Name } Entities { Name } }') },
    @{ Name = 'openapi, every API';      Args = @('openapi', '{fx}/rest.oml', '--out', '{out}') },
    @{ Name = 'new --templates';         Args = @('new', '--templates') }
  )
  $failures = [System.Collections.Generic.List[string]]::new()
  foreach ($case in $cases) {
    $runs = 1..$Repeat | ForEach-Object -ThrottleLimit $Repeat -Parallel {
      . $using:libPath
      $case = $using:case
      $out = Join-Path $using:work ("out-$_")
      $argv = @($case.Args | ForEach-Object { $_.Replace('{fx}', ($using:fx).Replace('\', '/')).Replace('{out}', $out.Replace('\', '/')) })
      $r = Invoke-GoldenOml -Oml $using:Oml -Arguments $argv -Cwd $using:cwd -EnvSet $using:envSet
      $text = "exit $($r.Exit)`n$($r.Out)`n$($r.Err)"
      $text.Replace($out, '<OUT>').Replace($out.Replace('\', '\\'), '<OUT>').Replace($out.Replace('\', '/'), '<OUT>')
    }
    if ($runs[0] -notmatch '^exit 0') { $failures.Add("$($case.Name): exit is not 0`n$($runs[0])"); continue }
    $distinct = @($runs | Select-Object -Unique)
    if ($distinct.Count -ne 1) { $failures.Add("$($case.Name): $($distinct.Count) different outputs in $Repeat runs`n--- one:`n$($distinct[0])`n--- another:`n$($distinct[1])") }
    else { Write-Host "ok   order: $($case.Name) is the same in $Repeat processes" }
  }
  if ($failures.Count) { throw "order-check: the order of a list changes from process to process:`n$($failures -join "`n`n")" }
}
finally { Remove-TestWorkFolder $work }
