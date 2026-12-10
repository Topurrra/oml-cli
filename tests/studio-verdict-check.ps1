# Service Studio's own verdict, against the local stand-in for oml studio (tests/studio-addin-mock.ps1), never a real
# Service Studio: oml studio check <Module> (getTrueChange: every message, --keys, --cached, a module not open, an older
# oml studio without the tool) and commands.studio off. apply --studio and the JavaScript check through Studio's checker
# wait for 3.0.0 (not in 2.4.0).
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'studio-verdict'
$names = @()
$saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$savedLocalAppData = $env:LOCALAPPDATA
$job = $null
$cwd = Get-Location
$problems = Join-Path $Tmp 'mock-problems.txt'
function Assert($Condition, $Message) { if (!$Condition) { throw "studio-verdict: $Message" } }
function NoProblems { if (Test-Path -LiteralPath $problems) { throw "studio-verdict: the mock saw a wrong request: $(Get-Content -LiteralPath $problems -Raw)" } }
function Studio([string[]]$Arguments, [int]$Exit = 0) {
    $text = (& $Oml studio @Arguments 2>$null) -join "`n"
    $code = $LASTEXITCODE
    NoProblems
    Assert ($code -eq $Exit) "expected exit $Exit, got $code for studio $($Arguments -join ' '): $text"
    return ($text | ConvertFrom-Json)
}
function Apply([string[]]$Arguments) {
    $text = (& $Oml apply @Arguments 2>$null) -join "`n"
    $script:applyExit = $LASTEXITCODE
    NoProblems
    return ($text | ConvertFrom-Json)
}
try {
    foreach ($name in $names) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
    Set-Location $Tmp
    $readyFile = Join-Path $Tmp 'mock-ready'
    $state = Join-Path $Tmp 'mock-state.json'
    Set-Content -LiteralPath $state -Value '{"modules": [{"Name": "Shop", "Key": "k-shop", "App": "Shop", "Version": 1, "Published": 1, "Fixture": ""}, {"Name": "Closed", "Key": "k-closed", "App": "Shop", "Version": 1, "Published": 1, "Fixture": ""}]}'
    $token = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    $omlVersion = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $started = Start-OnFreePorts 'mock oml studio' -Count 3 -Start { param($port)
        Remove-Item -LiteralPath $readyFile -ErrorAction SilentlyContinue
        Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-addin-mock.ps1') -ArgumentList $port, $token, $readyFile, $problems, $state, $Fixtures, (Join-Path $Tmp 'downloads.txt'), $omlVersion
    } -Ready { Test-Path -LiteralPath $readyFile }
    $port = $started.Port; $job = $started.Handle
    function Set-StudioHome([int]$Port) {
        $root = Join-Path $Tmp "home-$Port"   # LOCALAPPDATA for this scenario; the data folder is <root>\oml-cli\studio
        $folder = Join-Path $root 'oml-cli\studio'
        New-Item -ItemType Directory -Force $folder | Out-Null
        Set-Content -LiteralPath (Join-Path $folder 'token') -Value $token -NoNewline
        Set-Content -LiteralPath (Join-Path $folder 'config.json') -Value "{`"port`": $Port}"
        $env:LOCALAPPDATA = $root
    }
    Set-StudioHome $port

    # 1. oml studio check: every message whole, the hidden one marked, exit 1 for the error.
    $r = Studio @('check', 'Shop') 1
    Assert ($r.module -eq 'Shop' -and $r.source -eq 'verified' -and $r.errors -eq 1 -and $r.warnings -eq 0 -and $r.hidden -eq 1 -and $r.total -eq 2 -and @($r.messages).Count -eq 2) "check: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $m = $r.messages[0]
    Assert ($m.id -eq 'ExpressionUnknownObject' -and $m.isError -and $m.elementKey -eq 'shop*k-a' -and $m.path -eq '/A/Assign1' -and $m.helpRef -eq 30117 -and $m.detail -eq "Unknown object 'X'." -and $m.properties[0] -eq 'Value') "the error row: $($m | ConvertTo-Json -Compress)"
    Assert ($r.messages[1].hidden -eq $true -and $null -eq $r.messages[1].detail -and $null -eq $r.messages[0].hidden) "hidden only when true, empty fields left out: $($r.messages | ConvertTo-Json -Compress)"
    Assert ($r.next -match '^Fix each error') "next after errors: $($r.next)"
    # --keys keeps the messages on those elements or inside them, and names the keys the open copy lacks.
    # A key of this module (the part before '*' is the found keys' part) that the open copy lacks: another version is open.
    $r = Studio @('check', 'Shop', '--keys', 'shop*k-b,shop*k-new') 1
    Assert ($r.returned -eq 1 -and $r.messages[0].elementKey -eq 'shop*k-b' -and $r.keysAsked -eq 2 -and $r.keysFound -eq 1 -and $r.keysMissing[0] -eq 'shop*k-new' -and $r.note -match 'not the version it was made in' -and $r.next -match '^Open the changed module file') "--keys: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('check', 'Shop', '--keys', 'shop*k-a1') 1
    Assert ($r.returned -eq 1 -and $r.messages[0].elementKey -eq 'shop*k-a') "a key inside the element: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('check', 'Shop', '--cached') 1
    Assert ($r.source -eq 'cached') "--cached: $($r.source)"
    # A module the environment has that is not open: open it first. One it does not have: no "open" step (nothing to open).
    $r = Studio @('check', 'Closed') 2
    Assert ($r.error -match "isn't open in Service Studio" -and $r.next -match 'oml studio open Closed') "a module not open: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('check', 'Other') 2
    Assert ($r.error -match '^No module named Other on mock-env\.example\.com' -and $r.next -match 'oml studio modules --filter Other' -and $r.next -notmatch 'oml studio open') "a module that does not exist: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('check', 'OldOther') 2
    Assert ($r.error -match 'has no module named OldOther' -and $r.next -match 'oml studio modules --filter OldOther' -and $r.next -notmatch 'oml studio open') "a module that does not exist, older add-on: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('check') 2
    Assert ($r.error -match 'check needs the module') "no module: $($r.error)"
    Write-Host 'ok   studio-verdict: oml studio check (every message, hidden marked, --keys and keysMissing, --cached, a module not open, a module that does not exist)'

    # 2. An older oml studio without getTrueChange: named, with the restart.
    Set-StudioHome ($port + 1)
    $r = Studio @('check', 'Shop') 2
    Assert ($r.missingTool -eq 'getTrueChange' -and $r.next -eq 'oml studio start') "older oml studio: $($r | ConvertTo-Json -Compress)"
    Write-Host 'ok   studio-verdict: an older oml studio names the missing tool'

    # 5. commands.studio off: nothing asks Service Studio; the reason is in the output.
    $project = Join-Path $Tmp 'project'
    Set-TestConfig $project @{ 'commands.studio' = $false }   # warm and the usage log off as in every test project
    Set-Location $project
    $r = Studio @('check', 'Shop') 2
    Assert ($r.setting -eq 'commands.studio') "oml studio check with commands.studio off: $($r | ConvertTo-Json -Compress)"
    Write-Host 'ok   studio-verdict: commands.studio off (check refused)'
} finally {
    Set-Location $cwd
    if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    $env:LOCALAPPDATA = $savedLocalAppData
    Remove-TestWorkFolder $Tmp
}
