#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Version,
    [switch]$Publish,
    [switch]$ReadOnly,
    [ValidateSet('win-x64','osx-x64','osx-arm64')][string]$RuntimeIdentifier = 'win-x64',
    [switch]$NoCorpus,
    [switch]$FullSuite,
    # The owner's explicit choice to release without a full-suite record on this commit (the smoke tier still runs).
    [switch]$SkipFullSuite,
    [string]$OutDir = 'dist'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false

function Invoke-Checked {
    param([string]$File, [string[]]$Arguments)
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File failed (exit $LASTEXITCODE): $($Arguments -join ' ')" }
}

function Assert-CleanTree {
    $changes = @(Invoke-Checked git @('status', '--porcelain=v1', '--untracked-files=all'))
    if ($changes.Count) { throw "Working tree must be clean. Commit or remove these changes first:`n$($changes -join "`n")" }
}

function Assert-TagAbsent {
    $local = @(Invoke-Checked git @('tag', '--list', $tag))
    if ($local.Count) { throw "Local tag $tag already exists." }
    $remote = @(Invoke-Checked git @('ls-remote', '--tags', 'origin', "refs/tags/$tag", "refs/tags/$tag^{}"))
    if ($remote.Count) { throw "Tag $tag already exists on origin." }
}

function Quote-PowerShell([string]$Value) { "'" + $Value.Replace("'", "''") + "'" }

Push-Location $PSScriptRoot
$work = $null
try {
    Get-Command git -ErrorAction Stop | Out-Null
    Assert-CleanTree
    $branch = & git symbolic-ref --quiet --short HEAD
    if ($LASTEXITCODE -ne 0 -or -not $branch) { throw 'Release from a branch; detached HEAD is not supported.' }
    # The version lives in src/Directory.Build.props: a build from source reports it, so a release must match it.
    [xml]$props = Get-Content -Raw src/Directory.Build.props
    # SelectSingleNode: under StrictMode, PropertyGroup.Version fails when a PropertyGroup has no Version (the OmlCodeMode group).
    $sourceVersion = [string]$props.SelectSingleNode('/Project/PropertyGroup/Version').InnerText
    if (-not $Version) { $Version = $sourceVersion }
    if ($Version -ne $sourceVersion) {
        throw "-Version $Version differs from src/Directory.Build.props ($sourceVersion), so a build from source would report the wrong version. Set <Version>$Version</Version> there and commit."
    }
    if ($Version -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$') {
        throw "Invalid release version: $Version (expected major.minor.patch with an optional prerelease suffix)."
    }
    if ($ReadOnly) {
        if ($Publish) { throw 'Attach the separately checked analyst archive to the matching developer release.' }
        $dest = [IO.Path]::GetFullPath($OutDir, $PSScriptRoot)
        Invoke-Checked dotnet @('msbuild','src/OmlCli.csproj','-restore','-t:AnalystZip','-m:1',
            '-p:OmlReadOnly=true','-p:Configuration=Release','-p:SelfContained=false','-p:UseAppHost=true',
            "-p:RuntimeIdentifier=$RuntimeIdentifier","-p:AnalystDist=$dest")
        return
    }
    $tag = "v$Version"
    $origin = & git config --get remote.origin.url
    if ($LASTEXITCODE -ne 0 -or -not $origin) { throw 'No origin remote configured. Configure origin before releasing so remote tags can be checked.' }
    Assert-TagAbsent

    $changelog = Get-Content -Raw CHANGELOG.md
    $section = [regex]::Match($changelog, '(?ms)^## ' + [regex]::Escape($Version) + '[ \t]*\r?\n.*?(?=^## |\z)')
    if (-not $section.Success) { throw "CHANGELOG.md needs a ## $Version section." }
    $ss = Join-Path $env:ProgramFiles 'OutSystems\Service Studio 11\Service Studio'
    if (-not (Test-Path -LiteralPath (Join-Path $ss 'OutSystems.Model.V1.dll') -PathType Leaf)) {
        throw "Service Studio 11 not found at $ss. Install it in its standard folder."
    }
    $ss = (Resolve-Path -LiteralPath $ss).Path
    # The suite's own fixtures are small modules it builds itself; real applications catch what those never hold.
    $hasCorpus = $env:OML_CORPUS -or ((Test-Path -LiteralPath corpus.txt) -and @(Get-Content corpus.txt | Where-Object { $_.Trim() -and -not $_.Trim().StartsWith('#') }).Count)
    if (-not $hasCorpus -and -not $NoCorpus) { throw 'No real applications to test: list folders of .oap/.oml files in corpus.txt (or OML_CORPUS). -NoCorpus releases without them.' }
    Get-Command dotnet -ErrorAction Stop | Out-Null
    Get-Command pwsh -ErrorAction Stop | Out-Null
    if ($Publish) { Get-Command gh -ErrorAction Stop | Out-Null }

    $out = [IO.Path]::GetFullPath($OutDir, $PSScriptRoot)
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    # Keep all temporary writes within this worktree, including extracted smoke-test files.
    $work = Join-Path $PSScriptRoot ('tmp/release-' + [guid]::NewGuid().ToString('N'))
    $stage = Join-Path $work 'package'
    $bin = Join-Path $stage 'bin'
    New-Item -ItemType Directory -Force -Path $bin | Out-Null

    $buildArgs = @('-c', 'Release', "-p:SS=$ss", "-p:Version=$Version", "-p:PathMap=$PSScriptRoot=/_/oml-cli")
    # The full suite (about 12 minutes) runs after each commit, not here: a release needs its pass recorded for this exact
    # commit (tests/regress.ps1 writes the record only for a clean tree). -FullSuite runs it here instead.
    $head = (& git rev-parse HEAD)
    if ($FullSuite -and $SkipFullSuite) { throw '-FullSuite and -SkipFullSuite cannot be combined.' }
    if ($FullSuite) { Invoke-Checked pwsh @('-NoProfile', '-File', 'tests/regress.ps1') }
    $record = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'oml-cli\regress-passed.json'
    $passed = if (Test-Path -LiteralPath $record) { (Get-Content -Raw $record | ConvertFrom-Json).commit } else { $null }
    if ($SkipFullSuite) {
        Write-Warning "Releasing without a full-suite pass on $($head.Substring(0, 7)) (-SkipFullSuite); only the smoke tier runs."
    } elseif ($passed -ne $head) {
        throw "The full suite has not passed on this commit ($($head.Substring(0, 7))). Run: pwsh -NoProfile -File tests/regress.ps1 (about 12 minutes), or release.ps1 -FullSuite, or release.ps1 -SkipFullSuite to release without it."
    } else { Write-Host "Full suite passed on $($head.Substring(0, 7)) ($record)." }
    # The skill ships in the zip: scan it offline with SkillSpector. Skips with a message when it is not installed.
    Invoke-Checked pwsh @('-NoProfile', '-File', 'tests/skill-scan.ps1')
    Invoke-Checked dotnet (@('clean', 'src') + $buildArgs)
    # The quick tier on a fresh build: the real applications, the map, a few apply fixtures, the text tooling.
    Invoke-Checked pwsh @('-NoProfile', '-File', 'tests/regress.ps1', '-Smoke')
    # ReadyToRun: oml's own code is compiled ahead, so a command starts without JIT work (about 10 ms on a short command,
    # 0.1 to 0.2 s on one that loads a module). This release targets Windows x64.
    Invoke-Checked dotnet (@('publish', 'src/OmlCli.csproj') + $buildArgs + @(
        '-r', 'win-x64', '--self-contained', 'false', '-p:UseAppHost=true', '-p:PublishReadyToRun=true', '-o', $bin
    ))
    foreach ($required in @('oml.exe', 'oml-dashboard.cmd', 'oml.dll', 'oml.deps.json', 'oml.runtimeconfig.json', 'OmlCli.Core.dll', 'OmlCli.Shared.dll',
        # oml doc read: the document parser (src/OmlDoc) and its two NuGet packages.
        'OmlDoc.dll', 'OpenMcdf.dll', 'System.Text.Encoding.CodePages.dll',
        # oml doc --search: the bundled Model2Vec model of the semantic search (models/NOTICE.md), next to oml.exe.
        'potion-base-8M.omlv')) {
        if (-not (Test-Path -LiteralPath (Join-Path $bin $required) -PathType Leaf)) {
            throw "Publish output is missing $required."
        }
    }
    # oml studio: oml's part inside Service Studio (studio/), copied into bin/studio by the publish (OmlCli.csproj,
    # PublishStudioAddin); oml studio start takes it from there.
    foreach ($required in @('studio/ServiceStudioBridge.dll', 'studio/ServiceStudioBridge.Hook.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $bin $required) -PathType Leaf)) { throw "Publish output is missing $required." }
    }
    if ((Get-Item -LiteralPath (Join-Path $bin 'studio/ServiceStudioBridge.dll')).VersionInfo.ProductVersion -notlike "$Version*") {
        throw "bin/studio/ServiceStudioBridge.dll does not have oml's version $Version."
    }
    # The model's license notice ships with it; the file in bin/ must be the committed one.
    New-Item -ItemType Directory -Force -Path (Join-Path $stage 'models') | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'models/NOTICE.md') -Destination (Join-Path $stage 'models')
    if ((Get-FileHash -LiteralPath (Join-Path $bin 'potion-base-8M.omlv') -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot 'models/potion-base-8M.omlv') -Algorithm SHA256).Hash) {
        throw 'bin/potion-base-8M.omlv is not models/potion-base-8M.omlv.'
    }
    & (Join-Path $PSScriptRoot 'tools/copy-guides.ps1') -Destination $stage -Version $Version
    foreach ($item in @('skill', 'THIRD-PARTY-NOTICES.md', 'licenses', 'CHANGELOG.md', 'prompts', 'speckit')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $item) -Destination $stage -Recurse
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs/oml-config.example.jsonc') -Destination $stage
    # oml code: the code-mode runtime (Python) beside bin/, without its tests and Python's caches.
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'codemode') -Destination $stage -Recurse
    foreach ($extra in @(Get-ChildItem -LiteralPath (Join-Path $stage 'codemode') -Recurse -Directory -Force | Where-Object { $_.Name -in '__pycache__', 'tests' })) {
        if (Test-Path -LiteralPath $extra.FullName) { Remove-Item -LiteralPath $extra.FullName -Recurse -Force }
    }
    # NOTES.md is the maintainer's local notes (gitignored): never in the package.
    Remove-Item -LiteralPath (Join-Path $stage 'codemode/NOTES.md') -ErrorAction SilentlyContinue
    foreach ($required in @('codemode/oml_code.py', 'codemode/codemode_runtime/cli.py', 'codemode/oml_helpers/oml.py', 'codemode/LICENSE')) {
        if (-not (Test-Path -LiteralPath (Join-Path $stage $required) -PathType Leaf)) { throw "Package is missing $required." }
    }
    if (Test-Path -LiteralPath LICENSE -PathType Leaf) { Copy-Item -LiteralPath LICENSE -Destination $stage }
    else { Write-Warning 'No LICENSE file in this repository; continuing without it.' }

    # Names catch dependency copies even if modified; hashes catch renamed copies anywhere in the package.
    $studioFiles = @(Get-ChildItem -LiteralPath $ss -File -Recurse -Force)
    $studioNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $studioFiles) { [void]$studioNames.Add($file.Name) }
    # oml's own NuGet copy of a library Service Studio also ships (another build, from nuget.org): the name check skips
    # it; the hash check below still refuses Service Studio's copy.
    $ownPackages = @('System.Text.Encoding.CodePages.dll')
    foreach ($file in Get-ChildItem -LiteralPath $bin -File -Recurse -Force) {
        if ($studioNames.Contains($file.Name) -and $file.Name -notin $ownPackages) { throw "Service Studio file in CLI output: $($file.FullName)" }
    }
    $packageFiles = @(Get-ChildItem -LiteralPath $stage -File -Recurse -Force)
    $lengths = [Collections.Generic.HashSet[long]]::new()
    foreach ($file in $packageFiles) { [void]$lengths.Add($file.Length) }
    $studioHashes = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $studioFiles) {
        if ($lengths.Contains($file.Length)) { [void]$studioHashes.Add((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) }
    }
    foreach ($file in $packageFiles) {
        if ($studioHashes.Contains((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash)) {
            throw "File copied from Service Studio in package: $($file.FullName)"
        }
    }

    $zipName = "oml-$Version-win-x64.zip"
    $candidate = Join-Path $work $zipName
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $candidate)
    $smoke = Join-Path $work 'smoke'
    Expand-Archive -LiteralPath $candidate -DestinationPath $smoke
    Push-Location $smoke
    try {
        Invoke-Checked (Join-Path $smoke 'bin/oml.exe') @('version')
        Invoke-Checked (Join-Path $smoke 'bin/oml.exe') @('--help')
        foreach ($required in @('bin/studio/ServiceStudioBridge.dll', 'bin/studio/ServiceStudioBridge.Hook.dll')) {
            if (-not (Test-Path -LiteralPath (Join-Path $smoke $required) -PathType Leaf)) { throw "The zip is missing $required (oml studio start)." }
        }
        foreach ($required in @('bin/potion-base-8M.omlv', 'models/NOTICE.md')) {
            if (-not (Test-Path -LiteralPath (Join-Path $smoke $required) -PathType Leaf)) { throw "The zip is missing $required (the semantic search model)." }
        }
        # The prompts for people and the specialist agents' sources (oml agents install reads skill/agents).
        foreach ($required in @('speckit/extension.yml', 'prompts/FirstPrompt.md','prompts/PromptAfterUpdate.md', 'skill/agents/oml-review.md',
            'skill/domain/oml-data/SKILL.md', 'skill/domain/oml-logic/SKILL.md', 'skill/domain/oml-ui/SKILL.md')) {
            if (-not (Test-Path -LiteralPath (Join-Path $smoke $required) -PathType Leaf)) { throw "The zip is missing $required." }
        }
    }
    finally { Pop-Location }
    Write-Host 'Smoke test passed: extracted bin/oml.exe version and --help (exit 0), bin/studio has oml studio.'

    $zip = Join-Path $out $zipName
    $checksum = "$zip.sha256"
    $notes = Join-Path $out 'release-notes.md'
    Move-Item -LiteralPath $candidate -Destination $zip -Force
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath $checksum -Encoding utf8NoBOM -Value "$hash  $zipName"
    $install = @'
### Install

Requires Windows x64, Service Studio 11 and the .NET 10 runtime.
Unzip the archive and add its `bin` folder to PATH, keeping all CLI files together.

```powershell
oml version
```

Unsigned executables may be blocked by company policy. Teams can build from source instead; see README.md.
'@
    Set-Content -LiteralPath $notes -Encoding utf8NoBOM -Value ($section.Value.Trim() + "`n`n" + $install)
    Write-Host "Created $zip ($((Get-Item -LiteralPath $zip).Length) bytes), $checksum and $notes"
    Write-Host "Next commands (run from $(Quote-PowerShell $PSScriptRoot)):"
    Write-Host "git tag $tag"
    Write-Host "git push origin $tag"
    Write-Host "gh release create $tag $(Quote-PowerShell $zip) $(Quote-PowerShell $checksum) --title `"oml $Version`" --notes-file $(Quote-PowerShell $notes)"

    if ($Publish) {
        $repoJson = Invoke-Checked gh @('repo', 'view', '--json', 'nameWithOwner')
        $repo = ($repoJson | ConvertFrom-Json).nameWithOwner
        $answer = Read-Host "Create and push tag $tag and publish to $repo with files $zip and $checksum, using notes ${notes}? Type $tag to confirm"
        if ($answer -cne $tag) { throw 'Publishing cancelled; local artifacts are ready.' }
        Assert-CleanTree
        Assert-TagAbsent
        Invoke-Checked git @('tag', $tag)
        Invoke-Checked git @('push', 'origin', $tag)
        Invoke-Checked gh @('release', 'create', $tag, $zip, $checksum, '--title', "oml $Version", '--notes-file', $notes)
    }
}
finally {
    if ($work -and (Test-Path -LiteralPath $work)) {
        $tempRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'tmp')) + [IO.Path]::DirectorySeparatorChar
        if (-not ([IO.Path]::GetFullPath($work).StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase))) {
            throw "Refusing to remove temporary folder outside $tempRoot"
        }
        . (Join-Path $PSScriptRoot 'tests/lib.ps1')
        Remove-TestFolder $work
    }
    Pop-Location
}
