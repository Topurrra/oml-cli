# The xUnit unit tests of tests/OmlCli.Tests (dev only, never shipped): parsers, validators, the config, the map queries, the
# migrate decisions and the other pure logic with no oml.exe run, and (WithStudio) oml's engine on the installed Service Studio's
# model. No network: the packages come from the local NuGet cache. Runs alone too: pwsh -NoProfile -File tests\unit-tests-check.ps1
# (or: dotnet test tests/OmlCli.Tests -c Release)
# Some tests make their own project folders under TEMP and expect "no profile yet", but every regress folder is below the run
# config at the repository root: TEMP is a scratch folder in the machine-wide ProgramData, removed after.
# Then the WithStudio tests once more with the Program Files folders pointing nowhere: every one must skip with "Service Studio 11
# not installed: <folder>", none may fail, so a machine without Service Studio runs the suite green.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'OmlCli.Tests'
$outside = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ('oml-cli-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $outside | Out-Null
$saved = @($env:TEMP, $env:TMP)
$env:TEMP = $outside; $env:TMP = $outside
try {
  # Under regress (-Oml given) oml is already built and other units are running it: building the product again would rewrite
  # src/bin (oml.deps.json) under their feet, so only the test project is built.
  if ($Oml) {
    $build = & dotnet build $project -c Release -p:BuildProjectReferences=false 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0) { throw "building the test project failed:`n$build" }
    $out = & dotnet test $project -c Release --no-progress --no-build 2>&1 | Out-String
  }
  else { $out = & dotnet test $project -c Release --no-progress 2>&1 | Out-String }
  if ($LASTEXITCODE -ne 0) { throw "dotnet test failed:`n$out" }
  $summary = ($out -split "`r?`n" | Where-Object { $_ -match '^\s*(total|failed|succeeded|skipped):' }) -join ' '
  Write-Host "ok   unit tests passed ($($summary -replace '\s+', ' '))"

  # Without Service Studio. Windows sets ProgramFiles of a 64-bit process from ProgramW6432, so both point nowhere.
  $exe = Join-Path $project 'bin\Release\net10.0\OmlCli.Tests.exe'
  $psi = [Diagnostics.ProcessStartInfo]::new($exe, '-namespace OmlCli.Tests.WithStudio')
  $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $nowhere = Join-Path $outside 'no-program-files'
  foreach ($k in @($psi.Environment.Keys | Where-Object { $_ -like 'ProgramFiles*' -or $_ -eq 'ProgramW6432' })) { $psi.Environment[$k] = $nowhere }
  $p = [Diagnostics.Process]::Start($psi)
  $err = $p.StandardError.ReadToEndAsync()
  $text = $p.StandardOutput.ReadToEnd(); $p.WaitForExit()
  $line = ($text -split "`r?`n" | Where-Object { $_ -match 'Total: \d+' } | Select-Object -Last 1)
  if ($p.ExitCode -ne 0 -or $line -notmatch 'Total: (\d+), Errors: 0, Failed: 0, Skipped: (\d+)' -or $Matches[1] -ne $Matches[2] -or [int]$Matches[1] -eq 0) {
    throw "the Service Studio tests without Service Studio did not all skip (exit $($p.ExitCode)):`n$text`n$($err.Result)"
  }
  $reason = "Service Studio 11 not installed: $nowhere\OutSystems\Service Studio 11\Service Studio"
  if (-not $text.Contains($reason)) { throw "the skipped tests do not say '$reason':`n$text" }
  Write-Host "ok   without Service Studio the $($Matches[1]) Service Studio tests skip with '$reason' and none fails"
}
finally { $env:TEMP = $saved[0]; $env:TMP = $saved[1]; Remove-Item -LiteralPath $outside -Recurse -Force -ErrorAction SilentlyContinue }
