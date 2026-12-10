# The xUnit unit tests of tests/OmlCli.Tests (dev only, never shipped): parsers, validators, the config, the map queries, the
# migrate decisions and the other pure logic, with no oml.exe run and no Service Studio. No network: the packages come from the
# local NuGet cache. Runs alone too: pwsh -NoProfile -File tests\unit-tests-check.ps1   (or: dotnet test tests/OmlCli.Tests -c Release)
# Some tests make their own project folders under TEMP and expect "no profile yet", but every regress folder is below the run
# config at the repository root: TEMP is a scratch folder in the machine-wide ProgramData, removed after.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'OmlCli.Tests'
$outside = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) ('oml-cli-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $outside | Out-Null
$saved = @($env:TEMP, $env:TMP)
$env:TEMP = $outside; $env:TMP = $outside
try {
  $out = & dotnet test $project -c Release --no-progress 2>&1 | Out-String
  if ($LASTEXITCODE -ne 0) { throw "dotnet test failed:`n$out" }
}
finally { $env:TEMP = $saved[0]; $env:TMP = $saved[1]; Remove-Item -LiteralPath $outside -Recurse -Force -ErrorAction SilentlyContinue }
$summary = ($out -split "`r?`n" | Where-Object { $_ -match '^\s*(total|failed|succeeded|skipped):' }) -join ' '
Write-Host "ok   unit tests passed ($($summary -replace '\s+', ' '))"
