# The project structure of oml's own assemblies, read from the build (assembly references, no assembly loaded) and the sources:
#   1. oml.dll (the launcher) references OmlCli.Shared and never OmlCli.Core: a Core type named in the launcher would load a
#      second Core into the default load context, outside Service Studio's. The launcher reaches Core only through ICoreEntry.
#   2. OmlCli.Core references OmlCli.Shared and not the launcher.
#   3. OmlCli.Shared references neither, and no Service Studio assembly: the launcher loads it without Service Studio.
#   4. No source file is compiled into two projects (no Compile Include link in src/OmlCli.csproj or src/Core/OmlCli.Core.csproj).
#   5. The launcher names no Core type in a string (GetType("OmlCli....")): its one reflection step is Program.EntryOf.
#   6. A file's namespace is its folder (OmlCli.Core.<Folder>, OmlCli.Shared.<Folder>, OmlCli.<Folder>).
#   7. A Core command runs: ICoreEntry is one type for the launcher and Core, so the cast in Program.EntryOf holds.
#   8. src/Core/Authoring, Checks and Specs are layers in that order: a file of a lower one names no type of a higher one.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$bin = Split-Path $Oml -Parent
$src = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src'))
function Require($condition, $message) { if (-not $condition) { throw "structure: $message" } }

function Get-AssemblyReferences([string]$dll) {
  Require (Test-Path -LiteralPath $dll -PathType Leaf) "$dll is missing (build first: dotnet build src/OmlCli.csproj -c Release)"
  $stream = [IO.File]::OpenRead($dll)
  try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    $md = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    @(foreach ($h in $md.AssemblyReferences) { $md.GetString($md.GetAssemblyReference($h).Name) })
  }
  finally { $stream.Dispose() }
}

$launcher = Get-AssemblyReferences (Join-Path $bin 'oml.dll')
$core = Get-AssemblyReferences (Join-Path $bin 'OmlCli.Core.dll')
$shared = Get-AssemblyReferences (Join-Path $bin 'OmlCli.Shared.dll')
Require ($launcher -contains 'OmlCli.Shared') 'oml.dll does not reference OmlCli.Shared'
Require ($launcher -notcontains 'OmlCli.Core') 'oml.dll references OmlCli.Core: a launcher file names a Core type (move it to src/Shared, or reach it through ICoreEntry)'
Require ($core -contains 'OmlCli.Shared') 'OmlCli.Core.dll does not reference OmlCli.Shared'
Require ($core -notcontains 'oml') 'OmlCli.Core.dll references the launcher (oml)'
$studio = @($shared | Where-Object { $_ -in 'oml', 'OmlCli.Core' -or $_ -like 'OutSystems.*' -or $_ -like 'ServiceStudio*' -or $_ -like '*Skia*' -or $_ -like 'Svg.*' })
Require ($studio.Count -eq 0) "OmlCli.Shared.dll references $($studio -join ', '): it must load without Service Studio and without Core or the launcher"
Write-Host 'ok   structure: oml.dll -> OmlCli.Shared, OmlCli.Core -> OmlCli.Shared; Shared references no Service Studio assembly, Core or the launcher'

foreach ($project in 'OmlCli.csproj', 'Core\OmlCli.Core.csproj') {
  $text = Get-Content -Raw -LiteralPath (Join-Path $src $project)
  Require ($text -notmatch '<Compile\s+Include=') "src\$project compiles a file of another project (Compile Include): put the file in src/Shared"
}
$strings = @(Get-ChildItem -LiteralPath $src -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(bin|obj|Core|Shared|OmlCodeMode|OmlDoc|OmlSearch[^\\]*|OmlMemory[^\\]*)\\' } |
  Select-String -Pattern 'GetType\("OmlCli\.' | ForEach-Object { "$($_.Path.Substring($src.Length + 1)):$($_.LineNumber)" })
Require ($strings.Count -eq 0) "the launcher names a Core type in a string; call it through ICoreEntry instead: $($strings -join ', ')"
Write-Host 'ok   structure: no file is compiled into two projects, and the launcher names no Core type in a string'

# A namespace is its folder: OmlCli.Core.<Folder>, OmlCli.Shared[.<Folder>], OmlCli.<Folder>; the launcher's own files and the
# Dashboard folder (its class Dashboard would be hidden by a namespace of that name) stay in OmlCli. The library projects keep theirs.
$wrong = @(Get-ChildItem -LiteralPath $src -Recurse -Filter *.cs | Where-Object { $_.Name -ne 'GlobalUsings.cs' -and $_.FullName -notmatch '\\(bin|obj|OmlCodeMode|OmlDoc|OmlSearch[^\\]*|OmlMemory[^\\]*)\\' } | ForEach-Object {
  $rel = $_.FullName.Substring($src.Length + 1).Replace('\', '/')
  $parts = $rel.Split('/')
  $folder = if ($parts.Count -gt 1) { $parts[0] } else { '' }
  $expected = if ($folder -eq 'Core') { if ($parts.Count -gt 2) { "OmlCli.Core.$($parts[1])" } else { 'OmlCli.Core' } }
    elseif ($folder -eq 'Shared') { if ($parts.Count -gt 2) { "OmlCli.Shared.$($parts[1])" } else { 'OmlCli.Shared' } }
    elseif ($folder -eq 'Qa' -and $parts.Count -gt 2) { "OmlCli.Qa.$($parts[1])" }
    elseif ($folder -eq '' -or $folder -eq 'Dashboard') { 'OmlCli' }
    else { "OmlCli.$folder" }
  $actual = [regex]::Match([IO.File]::ReadAllText($_.FullName), '(?m)^namespace\s+([\w.]+)\s*;').Groups[1].Value
  if ($actual -ne $expected) { "${rel}: $actual (expected $expected)" }
})
Require ($wrong.Count -eq 0) "a file's namespace is not its folder:`n  $($wrong -join "`n  ")"
Write-Host 'ok   structure: every namespace follows its folder'

# Core layers, lowest first. Namespaces follow folders and none of these is a global using, so a file reaches a higher layer's
# type only through `using OmlCli.Core.<Layer>` or a name qualified with it; each hit is reported with the types it names.
$layers = 'Authoring', 'Checks', 'Specs'
function Get-Code([string]$path) {
  $text = [IO.File]::ReadAllText($path)
  foreach ($pattern in '"""[\s\S]*?"""', '@"(?:[^"]|"")*"', '"(?:\\.|[^"\\\n])*"', '/\*[\s\S]*?\*/', '//[^\n]*') { $text = [regex]::Replace($text, $pattern, { param($m) $m.Value -replace '[^\n]', ' ' }) }
  $text
}
$declared = @{}
foreach ($layer in $layers) {
  $declared[$layer] = @(Get-ChildItem -LiteralPath (Join-Path $src "Core\$layer") -Filter *.cs | ForEach-Object {
    [regex]::Matches((Get-Code $_.FullName), '(?m)^(?:(?:public|internal|static|sealed|abstract|partial|readonly|file)\s+)*(?:class|record|struct|enum|interface)\s+([A-Z]\w*)') | ForEach-Object { $_.Groups[1].Value }
  } | Sort-Object -Unique)
}
$globals = @(Get-ChildItem -LiteralPath (Join-Path $src 'Core') -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
  Select-String -Pattern "global\s+using\s+(static\s+)?OmlCli\.Core\.($($layers -join '|'))\b" | ForEach-Object { "$($_.Path.Substring($src.Length + 1)):$($_.LineNumber)" })
Require ($globals.Count -eq 0) "a global using of a Core layer hides which layer a file uses; write the using in each file instead: $($globals -join ', ')"
$upward = @(for ($i = 0; $i -lt $layers.Count - 1; $i++) {
  $higher = $layers[($i + 1)..($layers.Count - 1)]
  foreach ($file in Get-ChildItem -LiteralPath (Join-Path $src "Core\$($layers[$i])") -Filter *.cs) {
    $code = Get-Code $file.FullName
    $rel = $file.FullName.Substring($src.Length + 1).Replace('\', '/')
    foreach ($hit in [regex]::Matches($code, "OmlCli\.Core\.($($higher -join '|'))\b(\.([A-Z]\w*))?")) {
      $layer = $hit.Groups[1].Value
      $line = $code.Substring(0, $hit.Index).Split("`n").Count
      $types = if ($hit.Groups[3].Success -and $declared[$layer] -contains $hit.Groups[3].Value) { @($hit.Groups[3].Value) }
        else { @($declared[$layer] | Where-Object { $code -cmatch "(?<![\w.])$_\b" }) }
      if ($types.Count -eq 0) { "${rel}:${line}: OmlCli.Core.$layer" } else { foreach ($t in $types) { "${rel}:${line}: $layer.$t" } }
    }
  }
})
Require ($upward.Count -eq 0) "a lower Core layer names a type of a higher one (layers, lowest first: $($layers -join ' -> ')); move the type down or pass in what it needs:`n  $(($upward | Sort-Object -Unique) -join "`n  ")"
Write-Host "ok   structure: Core layers $($layers -join ' -> '): no file names a type of a higher layer"

$work = New-TestFolder $Tmp 'structure'
try {
  Push-Location $work
  try { $out = & $Oml version 2>&1 | Out-String; $code = $LASTEXITCODE } finally { Pop-Location }
  Require ($code -eq 0 -and $out -match '"serviceStudio"') "oml version (a Core command, through ICoreEntry) failed with exit $($code): $out"
  Write-Host 'ok   structure: a Core command runs through ICoreEntry (one OmlCli.Shared for the launcher and Core)'
}
finally { Remove-TestWorkFolder $work }
