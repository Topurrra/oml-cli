#requires -Version 7.0
# A test package of oml for another Windows PC (no repo, no build there): dist/oml-<version>-test.zip with
#   oml/                  the published app (framework-dependent win-x64, ReadyToRun), as release.ps1 builds it, with skill, codemode, studio add-on, model, licences
#   plugin/               the plugin for GitHub Copilot and Claude Code (oml plugin export), plus the local marketplace files
#   install.ps1           copies oml/ for the current user, user PATH, checks .NET 10, can register the plugin (-DryRun first)
#   README-install.md     the steps, each one command
# and, unless -SkipTool, dist/oml.<version>.nupkg: oml as a .NET global tool (dotnet tool install --global oml --add-source <folder>).
# This is not release.ps1: it runs no suite, writes no CHANGELOG notes, and never tags, pushes or publishes.
[CmdletBinding()]
param(
    [string]$OutDir = 'dist',
    [switch]$SkipTool
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'tests/lib.ps1')

function Invoke-Checked {
    param([string]$File, [string[]]$Arguments)
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File failed (exit $LASTEXITCODE): $($Arguments -join ' ')" }
}

Push-Location $root
$work = $null
$saved = @{}
foreach ($name in 'LOCALAPPDATA') { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    Get-Command dotnet -ErrorAction Stop | Out-Null
    [xml]$props = Get-Content -Raw src/Directory.Build.props
    $Version = [string]$props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') { throw "Invalid version in src/Directory.Build.props: $Version" }
    $out = [IO.Path]::GetFullPath($OutDir, $root)
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    $work = Join-Path $root ('tmp/pack-test-' + [guid]::NewGuid().ToString('N'))
    $stage = Join-Path $work 'package'
    $bin = Join-Path $stage 'oml'
    New-Item -ItemType Directory -Force -Path $bin | Out-Null

    $ss = Join-Path $env:ProgramFiles 'OutSystems\Service Studio 11\Service Studio'
    $buildArgs = @('-c', 'Release', "-p:SS=$ss", "-p:Version=$Version", "-p:PathMap=$root=/_/oml-cli")

    # The same publish as release.ps1: ReadyToRun, framework-dependent, with an apphost (oml.exe).
    Invoke-Checked dotnet (@('publish', 'src/OmlCli.csproj') + $buildArgs + @('-r', 'win-x64', '--self-contained', 'false', '-p:UseAppHost=true', '-p:PublishReadyToRun=true', '-o', $bin, '--nologo', '-v', 'q'))
    foreach ($required in @('oml.exe', 'oml.dll', 'oml.deps.json', 'oml.runtimeconfig.json', 'OmlCli.Core.dll', 'OmlCli.Shared.dll', 'OmlDoc.dll', 'OpenMcdf.dll', 'System.Text.Encoding.CodePages.dll',
        'potion-base-8M.omlv', 'studio/ServiceStudioBridge.dll', 'studio/ServiceStudioBridge.Hook.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $bin $required) -PathType Leaf)) { throw "Publish output is missing $required." }
    }
    # oml finds skill/, codemode/, prompts/ beside oml.exe or above it: here they sit next to it, so the folder is the whole install.
    New-Item -ItemType Directory -Force -Path (Join-Path $bin 'models') | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'models/NOTICE.md') -Destination (Join-Path $bin 'models')
    & (Join-Path $PSScriptRoot 'copy-guides.ps1') -Destination $bin -Version $Version
    foreach ($item in @('skill', 'THIRD-PARTY-NOTICES.md', 'licenses', 'CHANGELOG.md', 'prompts', 'speckit')) {
        Copy-Item -LiteralPath (Join-Path $root $item) -Destination $bin -Recurse
    }
    Copy-Item -LiteralPath (Join-Path $root 'docs/oml-config.example.jsonc') -Destination $bin
    Copy-Item -LiteralPath (Join-Path $root 'codemode') -Destination $bin -Recurse
    foreach ($extra in @(Get-ChildItem -LiteralPath (Join-Path $bin 'codemode') -Recurse -Directory -Force | Where-Object { $_.Name -in '__pycache__', 'tests' })) {
        if (Test-Path -LiteralPath $extra.FullName) { Remove-Item -LiteralPath $extra.FullName -Recurse -Force }
    }
    Remove-Item -LiteralPath (Join-Path $bin 'codemode/NOTES.md') -ErrorAction SilentlyContinue
    foreach ($required in @('codemode/oml_code.py', 'codemode/codemode_runtime/cli.py', 'codemode/oml_helpers/oml.py', 'codemode/LICENSE', 'skill/SKILL.md', 'skill/AGENTS.md', 'prompts/FirstPrompt.md', 'speckit/extension.yml', 'models/NOTICE.md')) {
        if (-not (Test-Path -LiteralPath (Join-Path $bin $required) -PathType Leaf)) { throw "Package is missing $required." }
    }
    if (Test-Path -LiteralPath (Join-Path $root 'LICENSE') -PathType Leaf) { Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $bin }

    # Nothing of Service Studio may ride along (release.ps1's rule): by name, then by content for equal lengths.
    if (Test-Path -LiteralPath $ss) {
        $studioFiles = @(Get-ChildItem -LiteralPath $ss -File -Recurse -Force)
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($file in $studioFiles) { [void]$names.Add($file.Name) }
        foreach ($file in Get-ChildItem -LiteralPath $bin -File -Recurse -Force) {
            if ($names.Contains($file.Name) -and $file.Name -ne 'System.Text.Encoding.CodePages.dll') { throw "Service Studio file in the package: $($file.FullName)" }
        }
        $packageFiles = @(Get-ChildItem -LiteralPath $bin -File -Recurse -Force)
        $lengths = [Collections.Generic.HashSet[long]]::new()
        foreach ($file in $packageFiles) { [void]$lengths.Add($file.Length) }
        $hashes = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($file in $studioFiles) { if ($lengths.Contains($file.Length)) { [void]$hashes.Add((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) } }
        foreach ($file in $packageFiles) {
            if ($hashes.Contains((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)) { throw "File copied from Service Studio in the package: $($file.FullName)" }
        }
    }

    # The plugin, written by the published oml itself. No team rules and no usage log from this PC: scratch values for both.
    # oml reads settings from the nearest .oml/oml-config.json of its working folder: a scratch folder whose config says no usage log, no warm worker.
    $env:LOCALAPPDATA = Join-Path $work 'no-team-rules'   # company skills are oml-cli\skills below it: none
    $exportHome = Join-Path $work 'export-home'
    New-Item -ItemType Directory -Force -Path (Join-Path $exportHome '.oml') | Out-Null
    Set-Content -LiteralPath (Join-Path $exportHome '.oml/oml-config.json') -Value '{ "usage.log": false, "performance.warm": false }' -Encoding utf8
    $plugin = Join-Path $stage 'plugin'
    Push-Location $exportHome
    try { $export = & (Join-Path $bin 'oml.exe') plugin export --out (Join-Path $plugin 'oml') --marketplace $plugin }
    finally { Pop-Location }
    if ($LASTEXITCODE -ne 0) { throw "oml plugin export failed: $export" }
    [Environment]::SetEnvironmentVariable('LOCALAPPDATA', $saved['LOCALAPPDATA'])

    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.ps1') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README-install.md') -Destination $stage

    $zip = Join-Path $out "oml-$Version-test.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    $candidate = Join-Path $work 'test.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $candidate)
    # Smoke: the extracted app runs.
    $smoke = Join-Path $work 'smoke'
    Expand-Archive -LiteralPath $candidate -DestinationPath $smoke
    Invoke-Checked (Join-Path $smoke 'oml/oml.exe') @('version')
    & (Join-Path $smoke 'oml/oml.exe') --help | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "The extracted oml --help failed (exit $LASTEXITCODE)." }
    foreach ($required in @('install.ps1', 'README-install.md', 'plugin/oml/plugin.json', 'plugin/oml/.claude-plugin/plugin.json', 'plugin/.claude-plugin/marketplace.json')) {
        if (-not (Test-Path -LiteralPath (Join-Path $smoke $required) -PathType Leaf)) { throw "The zip is missing $required." }
    }
    Move-Item -LiteralPath $candidate -Destination $zip -Force
    $result = [ordered]@{ version = $Version; zip = $zip; zipBytes = (Get-Item -LiteralPath $zip).Length }

    if (-not $SkipTool) {
        # The global tool: a property given here only (PackTestTool, see src/OmlCli.csproj), so the normal build is untouched.
        $nupkg = Join-Path $out "oml.$Version.nupkg"
        if (Test-Path -LiteralPath $nupkg) { Remove-Item -LiteralPath $nupkg -Force }
        Invoke-Checked dotnet (@('pack', 'src/OmlCli.csproj') + $buildArgs + @('-p:PackTestTool=true', '-o', $out, '--nologo', '-v', 'q'))
        if (-not (Test-Path -LiteralPath $nupkg -PathType Leaf)) { throw "dotnet pack did not write $nupkg" }
        $result['nupkg'] = $nupkg
        $result['nupkgBytes'] = (Get-Item -LiteralPath $nupkg).Length
    }
    $result | ConvertTo-Json
    Write-Host 'Nothing was tagged, pushed or published.'
}
finally {
    foreach ($name in 'LOCALAPPDATA') { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    if ($work -and (Test-Path -LiteralPath $work)) {
        $tempRoot = [IO.Path]::GetFullPath((Join-Path $root 'tmp')) + [IO.Path]::DirectorySeparatorChar
        if ([IO.Path]::GetFullPath($work).StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) { Remove-TestFolder $work }
    }
    Pop-Location
}
