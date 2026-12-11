#requires -Version 7.0
# The fast PR checks, in order: build the launcher and the studio bridge, unit tests, studio smoke,
# format, structure, affected map. Needs Windows, Service Studio 11 (standard folder, or -SS), the
# .NET 10 SDK (global.json) and PowerShell 7. Core compiles against the installed Service Studio
# assemblies, so a hosted runner without Service Studio cannot run this: use a dev machine or a
# self-hosted Windows runner.
param([string]$Configuration = 'Release', [string]$SS)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Push-Location $repo
try {
  $buildArgs = @('-c', $Configuration, '--nologo', '-v', 'q')
  if ($SS) { $buildArgs += "-p:SS=$SS" }
  function Step([string]$Name, [scriptblock]$Run) {
    & $Run
    if ($LASTEXITCODE -ne 0) { throw "ci-check: $Name failed (exit $LASTEXITCODE)" }
    Write-Host "ok   ci-check: $Name"
  }
  Step 'build launcher' { dotnet build src/OmlCli.csproj @buildArgs }
  Step 'build studio bridge' { dotnet build studio/src/ServiceStudioBridge.csproj @buildArgs }
  Step 'unit tests' { dotnet test tests/OmlCli.Tests -c $Configuration --nologo -v q }
  Step 'studio smoke' { pwsh -NoProfile -File studio/tests/smoke.ps1 }
  Step 'format' { pwsh -NoProfile -File tests/format-check.ps1 }
  Step 'structure' { pwsh -NoProfile -File tests/structure-check.ps1 }
  Step 'affected map' { pwsh -NoProfile -File tests/affected-map-check.ps1 }
  Write-Host 'ok   ci-check: all fast PR checks pass'
}
finally { Pop-Location }
