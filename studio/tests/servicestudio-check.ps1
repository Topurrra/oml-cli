# Checks that the installed Service Studio still has every member oml studio's tools that drive Service Studio resolve
# (openModule, addDependency, the dialogs, ownership flags, ...), without starting Service Studio: it loads Service
# Studio's assemblies next to the add-on's and prints the add-on's status Capabilities. Run it after a Service Studio update.
# Usage: pwsh -NoProfile -File studio/tests/servicestudio-check.ps1 [-Studio <Service Studio's folder>]
# Needs the .NET SDK. Touches nothing outside a temporary folder.
param([string]$Studio = (Join-Path $env:ProgramFiles 'OutSystems\Service Studio 11\Service Studio'))
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not (Test-Path -LiteralPath (Join-Path $Studio 'ServiceStudio.Presenter.dll'))) { Write-Host "No Service Studio assemblies in ${Studio}: pass the folder that has ServiceStudio.Presenter.dll."; exit 2 }
$work = Join-Path ([IO.Path]::GetTempPath()) ('oml-studio-sscheck-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$saved = $env:LOCALAPPDATA
try {
    foreach ($b in @(@('src/ServiceStudioBridge.csproj', 'addin'), @('tests/servicestudio-check/ServiceStudioCheck.csproj', 'check'))) {
        $log = & dotnet build (Join-Path $repo $b[0]) -c Release --nologo -v q -o (Join-Path $work $b[1]) 2>&1
        if ($LASTEXITCODE -ne 0) { throw "build of $($b[0]) failed: $($log -join "`n")" }
    }
    $version = (Get-Item -LiteralPath (Join-Path $Studio 'ServiceStudio.exe') -ErrorAction SilentlyContinue).VersionInfo.ProductVersion
    Write-Host "Service Studio $version"
    $env:LOCALAPPDATA = Join-Path $work 'localappdata'   # the add-on's home is %LOCALAPPDATA%\oml-cli\studio: its log and config stay in the temporary folder
    New-Item -ItemType Directory -Force (Join-Path $env:LOCALAPPDATA 'oml-cli\studio') | Out-Null
    & dotnet (Join-Path $work 'check/ServiceStudioCheck.dll') (Join-Path $work 'addin') $Studio
    if ($LASTEXITCODE -eq 0) { Write-Host 'All capabilities resolve.' }
    else { Write-Host "Some capabilities don't resolve in this Service Studio build: see above."; exit 1 }
} finally {
    $env:LOCALAPPDATA = $saved
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
