# oml studio apps, modules, versions, consumers, search, deps, pull, bridge: the environment through the Service Studio
# MCP Bridge, against a local mock (tests/studio-bridge-mock.ps1), never a real Service Studio. oml finds the mock as it
# finds the bridge: SSBRIDGE_HOME (a temp folder here) with the token and config.json's port. Checks every command and its
# paging (--limit, total, next), the bridge absent (no token, no answer, wrong token), Service Studio not signed in, a
# missing tool, pull of one module (refusals, no partial file), pull --app and --all into <folder>/<App>/<Module>.oml
# (safe folder names: characters Windows refuses, a trailing dot, CON, two names on one folder; a module in no
# application; the manifest; a second run downloads nothing; a new version downloads one module; a module that moved
# to another application moves with it; a file oml did not write is never overwritten), OutSystems applications (pull --all
# skips them, a named one is pulled and marked protected, an apply in place on it is refused), commands.studio off, and the
# applications file reaching oml map build (that last part loads modules, so it needs Service Studio's libraries).
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'studio-bridge'
$names = @('SSBRIDGE_HOME', 'OML_MAPS', 'OML_SERVER_HOST', 'OML_SERVER_USER', 'OML_SERVER_PASSWORD', 'OML_SERVER_USER_VARIABLES')
$saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$job = $null
$cwd = Get-Location
$problems = Join-Path $Tmp 'mock-problems.txt'
$stderr = Join-Path $Tmp 'stderr.txt'
function Assert($Condition, $Message) { if (!$Condition) { throw "studio-bridge: $Message" } }
function Studio([string[]]$Arguments, [int]$Exit = 0) {
    $output = & $Oml studio @Arguments 2> $stderr
    $code = $LASTEXITCODE
    $text = $output -join "`n"
    if (Test-Path -LiteralPath $problems) { throw "studio-bridge: the mock saw a wrong request: $(Get-Content -LiteralPath $problems -Raw)" }
    Assert ($code -eq $Exit) "expected exit $Exit, got $code for studio $($Arguments -join ' '): $text"
    return ($text | ConvertFrom-Json)
}
# A folder like the bridge's own: token and config.json with the port.
function Set-Bridge([string]$Folder, [string]$Token, [int]$Port) {
    New-Item -ItemType Directory -Force $Folder | Out-Null
    if ($Token) { Set-Content -LiteralPath (Join-Path $Folder 'token') -Value $Token -NoNewline }
    if ($Port) { Set-Content -LiteralPath (Join-Path $Folder 'config.json') -Value "{`"port`": $Port}" }
    $env:SSBRIDGE_HOME = $Folder
}
try {
    foreach ($name in $names) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
    $env:OML_SERVER_USER_VARIABLES = '0'
    # No project profile above the test folder decides for these commands.
    Set-Location $Tmp
    $readyFile = Join-Path $Tmp 'mock-ready'
    $state = Join-Path $Tmp 'mock-state.json'
    $downloads = Join-Path $Tmp 'downloads.txt'
    $token = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    foreach ($f in 'r0.oml', 's0.oml', 'w0.oml') { Require-TestFile (Join-Path $Fixtures $f) }
    function Downloads { if (Test-Path -LiteralPath $downloads) { @(Get-Content -LiteralPath $downloads) } else { @() } }
    # The environment: Reg (r0.oml, module Reg) and RegSvc (s0.oml) in applications whose names are no folder names,
    # RegWeb (w0.oml) in no application, ConMod in CON, Twin in an application whose safe name is RegSvc's folder's.
    function Set-State($Modules) { Set-Content -LiteralPath $state -Value (@{ modules = @($Modules) } | ConvertTo-Json -Depth 5) }
    $mods = @(
        [ordered]@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 3; Published = 2; Fixture = 'r0.oml' },
        [ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; App = 'Shop: Main*.'; Version = 2; Published = 2; Fixture = 's0.oml' },
        [ordered]@{ Name = 'RegWeb'; Key = 'k-regweb'; App = ''; Version = 1; Published = 1; Fixture = 'w0.oml' },
        [ordered]@{ Name = 'ConMod'; Key = 'k-con'; App = 'CON'; Version = 1; Published = 1; Fixture = '' },
        [ordered]@{ Name = 'Twin'; Key = 'k-twin'; App = 'Shop_ Main__'; Version = 1; Published = 0; Fixture = '' })
    Set-State $mods

    # 1. No bridge: no token, nothing listening. Exit 2 with what to do, and the oml server command when it could run.
    Set-Bridge (Join-Path $Tmp 'empty-home') $null 0
    $r = Studio @('apps') 2
    Assert ($r.error -match 'not set up: no token' -and $r.error -match 'start-studio-with-bridge') "no token: $($r.error)"
    Set-Bridge (Join-Path $Tmp 'dead-home') 'abc123' 9
    $r = Studio @('modules') 2
    Assert ($r.error -match 'does not answer on http://127\.0\.0\.1:9/mcp' -and $r.error -match 'Start Service Studio with the bridge') "no answer: $($r.error)"
    Assert ($null -eq $r.server) 'no oml server hint without its settings'
    $env:OML_SERVER_HOST = 'dev.example.com'; $env:OML_SERVER_USER = 'u'; $env:OML_SERVER_PASSWORD = 'secret-pw'
    $r = Studio @('modules', '--app', 'Orders') 2
    Assert ($r.server -eq 'oml server modules --app Orders') "the matching oml server command when its settings exist: $($r | ConvertTo-Json -Compress)"
    foreach ($n in 'OML_SERVER_HOST', 'OML_SERVER_USER', 'OML_SERVER_PASSWORD') { Remove-Item -LiteralPath "Env:$n" }
    # Bad input is refused before any call (no bridge needed for that either).
    $r = Studio @('pull', 'Reg', '--out', 'x.txt') 2
    Assert ($r.error -match '^--out must be an .oml file') "pull to a non-.oml file: $($r.error)"
    $r = Studio @('pull', '--app', 'A', '--all', '--out', 'f') 2
    Assert ($r.error -match 'a module name, --app <Name>\[,<Name>\.\.\.\] or --all') "--app and --all together: $($r.error)"
    $r = Studio @('modules', '--limit', '0') 2
    Assert ($r.error -match '--limit takes a number from 1 to 2000') "bad --limit: $($r.error)"
    $r = Studio @('search') 2
    Assert ($r.error -match 'search needs the text') "search without text: $($r.error)"
    $r = Studio @('consumers', 'Reg', '--kind', 'Action') 2
    Assert ($r.error -match '--kind goes with --element') "--kind without --element: $($r.error)"
    Write-Host 'ok   studio-bridge: no token, no answer (with the oml server command), bad input before any call'

    # The mock: three bridges on three ports (full; without getApplicationDependencies; not signed in).
    $started = Start-OnFreePorts 'mock bridge' -Count 3 -Start { param($port)
        Remove-Item -LiteralPath $readyFile -ErrorAction SilentlyContinue
        Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-bridge-mock.ps1') -ArgumentList $port, $token, $readyFile, $problems, $state, $Fixtures, $downloads
    } -Ready { Test-Path -LiteralPath $readyFile }
    $port = $started.Port; $job = $started.Handle
    $bridgeHome = Join-Path $Tmp 'bridge-home'

    # 2. A wrong token, then Service Studio not signed in, then the bridge itself.
    Set-Bridge $bridgeHome 'wrong-token' $port
    $r = Studio @('apps') 2
    Assert ($r.error -match 'refused the token' -and $r.error -match 'Restart Service Studio with the bridge') "wrong token: $($r.error)"
    Set-Bridge $bridgeHome $token ($port + 2)
    $r = Studio @('modules') 2
    Assert ($r.error -match 'not signed in' -and $r.next -eq 'oml studio bridge') "not signed in: $($r | ConvertTo-Json -Compress)"
    Set-Bridge $bridgeHome $token $port
    $r = Studio @('bridge')
    Assert ($r.bridge -eq '0.18.0-mock' -and $r.environment -eq 'mock-env.example.com' -and $r.user -eq 'dev@example.com' -and $r.ready -and $r.tools -eq 23 -and $null -eq $r.missingTools -and $r.url -eq "http://127.0.0.1:$port/mcp") "bridge: $($r | ConvertTo-Json -Compress)"
    Write-Host 'ok   studio-bridge: wrong token, not signed in, bridge status (version, environment, user, tools)'

    # 3. The lists: compact rows, total and returned, and next (more to see: raise --limit or narrow).
    $r = Studio @('apps')
    Assert ($r.environment -eq 'mock-env.example.com' -and $r.total -eq 4 -and $r.returned -eq 4 -and (($r.applications.name | Sort-Object) -join ',') -eq (@('CON', 'Orders', 'Shop: Main*.', 'Shop_ Main__') | Sort-Object) -join ',' -and (($r.applications | Where-Object name -eq 'Orders').modules -join ',') -eq 'Reg') "apps: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Assert ($r.next -match '^oml studio modules --app' -and $null -ne $r.seconds) "apps next: $($r.next)"
    $r = Studio @('apps', '--filter', 'Shop', '--limit', '1')
    Assert ($r.total -eq 2 -and $r.returned -eq 1 -and $r.next -match '^1 more: raise --limit \(up to 2000\), or narrow with --filter') "apps paging: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('modules')
    Assert ($r.total -eq 5 -and ($r.modules.name -join ',') -eq 'ConMod,Reg,RegSvc,RegWeb,Twin') "modules (the mock answers this one as server-sent events): $($r | ConvertTo-Json -Depth 5 -Compress)"
    $reg = $r.modules | Where-Object name -eq 'Reg'
    Assert ($reg.application -eq 'Orders' -and $reg.version -eq 3 -and $reg.kind -eq 'CrossDevice' -and $reg.uploadedBy -eq 'dev@example.com' -and $null -eq $reg.NewField) "module row (extra fields dropped): $($reg | ConvertTo-Json -Compress)"
    Assert ($null -eq ($r.modules | Where-Object name -eq 'RegWeb').application) 'a module in no application has no application field'
    $r = Studio @('modules', '--app', 'Orders')
    Assert ($r.total -eq 1 -and $r.modules[0].name -eq 'Reg') "modules --app: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('modules', '--limit', '2')
    Assert ($r.returned -eq 2 -and $r.next -match '^3 more: raise --limit' -and $r.next -match 'narrow with --app <Name> or --filter') "modules paging: $($r.next)"
    $r = Studio @('modules', '--app', 'Ordrs') 2
    Assert ($r.error -match "No application 'Ordrs'" -and $r.error -match 'Closest: Orders\.' -and $r.next -eq 'oml studio apps') "unknown application: $($r.error)"
    $r = Studio @('versions', 'Reg')
    Assert ($r.module -eq 'Reg' -and $r.publishedVersion -eq 2 -and $r.total -eq 3 -and ($r.versions.version -join ',') -eq '3,2,1' -and ($r.versions | Where-Object published).version -eq 2 -and $r.versions[0].comment -eq 'v3') "versions: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Assert ($r.next -eq 'oml studio pull Reg --version <version> --out <file.oml>') "versions next: $($r.next)"
    $r = Studio @('versions', 'Nope') 2
    Assert ($r.error -eq 'No module named Nope.' -and $r.next -eq 'oml studio modules --filter Nope') "unknown module: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('consumers', 'Reg')
    Assert ($r.total -eq 4 -and $r.consumers[0].name -eq 'ConMod' -and $r.note -match 'not uses: oml map uses') "consumers: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('consumers', 'Reg', '--element', 'GetOrders', '--kind', 'Action')
    Assert ($r.element -eq 'GetOrders' -and $r.total -eq 1 -and $r.consumers[0].name -eq 'RegSvc' -and $r.consumers[0].application -eq 'Shop: Main*.') "element consumers: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('consumers', 'Reg', '--element', 'Nope') 2
    Assert ($r.error -match 'No module exposes a public element named Nope' -and $r.next -eq 'oml studio search Nope --producer Reg') "unknown element: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('search', 'Get')
    Assert ($r.total -eq 2 -and ($r.elements.name -join ',') -eq 'GetOrders,GetShop' -and $r.elements[0].producer -eq 'Reg' -and $r.elements[0].description -eq 'Lists orders.') "search: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('search', '--producer', 'Reg', '--kind', 'Entity')
    Assert ($r.total -eq 1 -and $r.elements[0].name -eq 'Order') "search by producer and kind, no text: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('deps', 'Orders')
    Assert ($r.application -eq 'Orders' -and $r.total -eq 1 -and $r.dependsOn[0].name -eq 'OutSystems UI' -and $r.next -eq 'oml studio pull --app "Orders,OutSystems UI" --out <folder>') "deps: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Write-Host 'ok   studio-bridge: apps, modules, versions, consumers (and of one element), search, deps; paging and next; unknown names'

    # 4. A missing tool (an older bridge): named, with exit 2; bridge lists it.
    Set-Bridge $bridgeHome $token ($port + 1)
    $r = Studio @('deps', 'Orders') 2
    Assert ($r.missingTool -eq 'getApplicationDependencies' -and $r.error -match 'has no tool getApplicationDependencies, which oml studio deps needs') "missing tool: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('bridge') 1
    Assert (($r.missingTools -join ',') -eq 'getApplicationDependencies') "bridge lists the missing tool: $($r | ConvertTo-Json -Compress)"
    Set-Bridge $bridgeHome $token $port
    Write-Host 'ok   studio-bridge: a missing tool is named (deps exit 2, bridge exit 1)'

    # 5. pull <Module>: the published version by default, a number, latest; an existing file and a bad version refused.
    $one = Join-Path $Tmp 'one'
    $r = Studio @('pull', 'Reg', '--out', (Join-Path $one 'Reg.oml'))
    Assert ($r.module -eq 'Reg' -and $r.version -eq 2 -and $r.published -eq $true -and (Test-Path (Join-Path $one 'Reg.oml')) -and $r.sha256 -eq (Get-FileHash (Join-Path $one 'Reg.oml')).Hash.ToLowerInvariant()) "pull published: $($r | ConvertTo-Json -Compress)"
    Assert ($r.next -match 'oml inspect --header' -and $r.publish -match 'do not build it on this file') "pull next and publish note: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('pull', 'Reg', '--version', 'latest', '--out', (Join-Path $one 'Reg-latest.oml'))
    Assert ($r.version -eq 3 -and -not $r.published) "pull latest: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('pull', 'Reg', '--version', '1', '--out', (Join-Path $one 'Reg-1.oml'))
    Assert ($r.version -eq 1) "pull a number: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('pull', 'Reg', '--out', (Join-Path $one 'Reg.oml')) 2
    Assert ($r.error -match 'Output already exists') "existing output: $($r.error)"
    $r = Studio @('pull', 'Reg', '--version', '9', '--out', (Join-Path $one 'Reg-9.oml')) 2
    Assert ($r.error -match 'has no version 9' -and -not (Test-Path (Join-Path $one 'Reg-9.oml'))) "a version that does not exist: $($r.error)"
    $r = Studio @('pull', 'Reg', '--version', 'v2', '--out', (Join-Path $one 'Reg-v2.oml')) 2
    Assert ($r.error -match '--version takes a version number') "bad --version: $($r.error)"
    Assert (@(Get-ChildItem -LiteralPath $one -Force | Where-Object Name -like '.oml-studio-download*').Count -eq 0) 'no staging folder is left behind'
    Write-Host 'ok   studio-bridge: pull one module (published, latest, a number; refusals; no partial file, no staging left)'

    # 6. pull --all: <folder>/<App>/<Module>.oml with safe folder names; the manifest; the applications file.
    $all = Join-Path $Tmp 'all'
    Remove-Item -LiteralPath $downloads -ErrorAction SilentlyContinue
    $r = Studio @('pull', '--all', '--out', $all)
    Assert ($r.modules -eq 5 -and $r.downloaded -eq 5 -and $r.unchanged -eq 0 -and $r.version -eq 'published') "pull --all: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $twinFolder = 'Shop_ Main__~' + ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('Shop_ Main__'))).ToLowerInvariant().Substring(0, 8))
    $want = [ordered]@{ 'CON' = 'CON_'; 'Orders' = 'Orders'; 'Shop: Main*.' = 'Shop_ Main__'; 'Shop_ Main__' = $twinFolder; '(no application)' = '(no application)' }
    $manifest = Get-Content -LiteralPath (Join-Path $all 'oml-studio.json') -Raw | ConvertFrom-Json -AsHashtable
    foreach ($app in $want.Keys) { Assert ($manifest.applications[$app] -eq $want[$app]) "folder of $app is $($manifest.applications[$app]), not $($want[$app])" }
    $files = @{ 'Reg' = 'Orders/Reg.oml'; 'RegSvc' = 'Shop_ Main__/RegSvc.oml'; 'RegWeb' = '(no application)/RegWeb.oml'; 'ConMod' = 'CON_/ConMod.oml'; 'Twin' = "$twinFolder/Twin.oml" }
    foreach ($m in $files.Keys) {
        $entry = $manifest.modules.Values | Where-Object name -eq $m
        Assert ($entry.file -eq $files[$m] -and (Test-Path -LiteralPath (Join-Path $all $files[$m]))) "file of $m is $($entry.file), not $($files[$m])"
        Assert ($entry.sha256 -eq (Get-FileHash -LiteralPath (Join-Path $all $entry.file)).Hash.ToLowerInvariant() -and $entry.key -and $entry.version) "manifest entry of ${m}: $($entry | ConvertTo-Json -Compress)"
    }
    Assert ($manifest.environment -eq 'mock-env.example.com' -and $manifest.modules['k-reg'].version -eq 2 -and $manifest.modules['k-reg'].latestSeen -eq 3 -and $manifest.modules['k-twin'].version -eq 1) "manifest versions: $($manifest.modules['k-reg'] | ConvertTo-Json -Compress)"
    Assert (@(Get-ChildItem -LiteralPath $all -File).Count -eq 2) 'no module file at the root of the folder (only the manifest and the applications file)'
    $apps = (Get-Content -LiteralPath (Join-Path $all 'oml-applications.json') -Raw | ConvertFrom-Json -AsHashtable).files
    Assert ($apps['Orders/Reg.oml'] -eq 'Orders' -and $apps['Shop_ Main__/RegSvc.oml'] -eq 'Shop: Main*.' -and $apps['(no application)/RegWeb.oml'] -eq '(no application)' -and $apps.Count -eq 5) "applications file: $($apps | ConvertTo-Json -Compress)"
    Write-Host 'ok   studio-bridge: pull --all: one folder per application, safe names (refused characters, trailing dot, CON, two names on one folder), no application, manifest'

    # 7. A second run downloads nothing; a new version downloads that module only.
    $before = (Downloads).Count
    $r = Studio @('pull', '--all', '--out', $all)
    Assert ($r.downloaded -eq 0 -and $r.unchanged -eq 5 -and (Downloads).Count -eq $before) "second run: $($r | ConvertTo-Json -Depth 5 -Compress); downloads $((Downloads) -join '; ')"
    $mods[0].Version = 4; $mods[0].Published = 4; Set-State $mods
    $r = Studio @('pull', '--all', '--out', $all)
    Assert ($r.downloaded -eq 1 -and $r.unchanged -eq 4 -and $r.files[0].name -eq 'Reg' -and $r.files[0].version -eq 4 -and ((Downloads) | Select-Object -Last 1) -eq 'Reg 4') "a new version: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # An upload that is not published: the published version did not change, so the file stays (one download to see that).
    $mods[1].Version = 3; Set-State $mods
    $r = Studio @('pull', '--app', 'Shop: Main*.', '--out', $all)
    Assert ($r.downloaded -eq 0 -and $r.unchanged -eq 1 -and $r.modules -eq 1) "a new upload, same published version: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('pull', '--app', 'Shop: Main*.', '--out', $all)
    Assert ((Downloads | Where-Object { $_ -like 'RegSvc *' }).Count -eq 2) 'the latest upload seen is remembered: no download on the next run'
    Write-Host 'ok   studio-bridge: second run downloads nothing; a new version downloads one module; an unpublished upload keeps the file'

    # 8. A module that moved to another application moves with it: the old file goes, the result says so.
    $mods[1].App = 'Orders'; Set-State $mods
    $r = Studio @('pull', '--all', '--out', $all)
    Assert ($r.downloaded -eq 0 -and $r.moved.Count -eq 1 -and $r.moved[0].name -eq 'RegSvc' -and $r.moved[0].from -eq 'Shop_ Main__/RegSvc.oml' -and $r.moved[0].to -eq 'Orders/RegSvc.oml') "moved: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Assert ((Test-Path -LiteralPath (Join-Path $all 'Orders/RegSvc.oml')) -and -not (Test-Path -LiteralPath (Join-Path $all 'Shop_ Main__'))) 'the old file and its empty folder are gone'
    $apps = (Get-Content -LiteralPath (Join-Path $all 'oml-applications.json') -Raw | ConvertFrom-Json -AsHashtable).files
    Assert ($apps['Orders/RegSvc.oml'] -eq 'Orders' -and -not $apps.ContainsKey('Shop_ Main__/RegSvc.oml')) "applications file after the move: $($apps | ConvertTo-Json -Compress)"
    # Moved and changed in one step: downloaded into the new folder, the old file removed.
    $mods[3].App = 'Orders'; $mods[3].Version = 2; $mods[3].Published = 2; Set-State $mods
    $r = Studio @('pull', '--all', '--out', $all)
    Assert ($r.downloaded -eq 1 -and $r.moved[0].name -eq 'ConMod' -and (Test-Path -LiteralPath (Join-Path $all 'Orders/ConMod.oml')) -and -not (Test-Path -LiteralPath (Join-Path $all 'CON_'))) "moved and changed: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Write-Host 'ok   studio-bridge: a module that moved to another application is moved (and a moved, changed one downloaded there), never in two places'

    # 9. A file oml did not write, or that changed since, is never overwritten: skipped with the reason, exit 1.
    Set-Content -LiteralPath (Join-Path $all 'Orders/Reg.oml') -Value 'my own edit'
    $mods[0].Version = 5; $mods[0].Published = 5; Set-State $mods
    $r = Studio @('pull', '--all', '--out', $all) 1
    Assert ($r.skipped.Count -eq 1 -and $r.skipped[0].name -eq 'Reg' -and $r.skipped[0].reason -match 'oml did not pull it' -and (Get-Content -LiteralPath (Join-Path $all 'Orders/Reg.oml') -Raw).Trim() -eq 'my own edit') "a changed file: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('pull', '--app', 'Nope', '--out', $all) 2
    Assert ($r.error -match "No application 'Nope'") "pull an unknown application: $($r.error)"
    Write-Host 'ok   studio-bridge: a file oml did not write is not overwritten (exit 1); unknown application refused'

    # 10. commands.studio off in the project profile: refused before any call.
    $project = Join-Path $Tmp 'project'
    New-Item -ItemType Directory -Force (Join-Path $project '.oml') | Out-Null
    Set-Content -LiteralPath (Join-Path $project '.oml/oml-config.json') -Value '{"commands": {"studio": false}}'
    Set-Location $project
    $r = Studio @('modules') 2
    Assert ($r.setting -eq 'commands.studio' -and $r.error -match 'commands.studio is off') "commands.studio off: $($r | ConvertTo-Json -Compress)"
    # commands.server is off by default in a project with a profile; its refusal names the oml studio command.
    Set-Content -LiteralPath (Join-Path $project '.oml/oml-config.json') -Value '{"version": 1}'
    $r = (& $Oml server modules --app Orders) | ConvertFrom-Json
    Assert ($LASTEXITCODE -eq 2 -and $r.setting -eq 'commands.server' -and $r.next -match 'Service Studio bridge.*: oml studio modules --app Orders\.') "oml server by default: $($r | ConvertTo-Json -Compress)"
    $r = (& $Oml server pull Reg --version 3 --out x.oml) | ConvertFrom-Json
    Assert ($r.next -match ': oml studio pull Reg --version 3 --out x\.oml\.') "oml server pull names oml studio pull: $($r.next)"
    $r = (& $Oml review --server Reg 1 2) | ConvertFrom-Json
    Assert ($r.setting -eq 'commands.server' -and $r.next -match 'oml studio pull Reg --version <v1> --out before\.oml') "review --server names oml studio pull: $($r.next)"
    Set-Location $Tmp
    Write-Host 'ok   studio-bridge: commands.studio off refuses the bridge commands; commands.server is off by default and names oml studio'

    # 12. OutSystems applications (src/Data/platform-apps.json): pull --all leaves them out (skipped, with the reason,
    #     exit 0), --app names one and pulls it, marked protected in the manifest and the applications file; pull <Module>
    #     of one says so; an apply in place on the pulled file is refused. Independent Modules is the user's: pulled,
    #     also when the bridge flags it.
    $guarded = @($mods) + @(
        [ordered]@{ Name = 'OutSystemsUI'; Key = '8be17f2a-431c-4958-b894-c77b988a7271'; App = 'OutSystems UI'; AppKey = '992ce6c4-c3c4-4021-930a-ecd2a103cead'; Version = 2; Published = 2; Fixture = '' },
        [ordered]@{ Name = 'VendorCore'; Key = 'k-vendor'; App = 'Vendor Kit'; AppFlag = 'IsSystem'; Version = 1; Published = 1; Fixture = '' },
        [ordered]@{ Name = 'MyLoose'; Key = 'k-loose'; App = 'Independent Modules'; AppKey = '00000000-0000-0000-0000-006f74686572'; AppFlag = 'IsSystem'; Version = 1; Published = 1; Fixture = '' })
    Set-State $guarded
    $plat = Join-Path $Tmp 'platform'
    $r = Studio @('pull', '--all', '--out', $plat)
    $skips = @($r.skipped)
    Assert ($r.modules -eq 6 -and $r.downloaded -eq 6 -and $skips.Count -eq 2 -and (($skips.application | Sort-Object) -join ',') -eq 'OutSystems UI,Vendor Kit' -and $skips[0].modules -eq 1 -and $skips[0].reason -match 'OutSystems application: oml never changes it, and pull --all leaves it out' -and $skips[0].reason -match 'oml studio pull --app') "pull --all skips the OutSystems applications: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Assert (-not (Test-Path -LiteralPath (Join-Path $plat 'OutSystems UI')) -and (Test-Path -LiteralPath (Join-Path $plat 'Independent Modules/MyLoose.oml'))) 'pull --all: no OutSystems UI folder; Independent Modules pulled'
    $r = Studio @('pull', '--app', 'OutSystems UI', '--out', $plat)
    Assert ($r.downloaded -eq 1 -and $r.applications[0].name -eq 'OutSystems UI' -and $r.applications[0].protected -eq $true -and $null -eq $r.skipped) "pull --app names an OutSystems application: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $manifest = Get-Content -LiteralPath (Join-Path $plat 'oml-studio.json') -Raw | ConvertFrom-Json -AsHashtable
    $appsFile = Get-Content -LiteralPath (Join-Path $plat 'oml-applications.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($manifest.modules['8be17f2a-431c-4958-b894-c77b988a7271'].protected -eq $true -and -not $manifest.modules['k-loose'].ContainsKey('protected')) "manifest marks the protected module only: $($manifest.modules | ConvertTo-Json -Depth 5 -Compress)"
    Assert ($appsFile.files['OutSystems UI/OutSystemsUI.oml'] -eq 'OutSystems UI' -and $appsFile.protected['OutSystems UI/OutSystemsUI.oml'] -eq $true -and $appsFile.protected.Count -eq 1) "applications file marks it: $($appsFile | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('pull', '--all', '--out', $plat)
    Assert ($r.downloaded -eq 0 -and @($r.skipped).Count -eq 2 -and $null -eq $r.notListed -and (Test-Path -LiteralPath (Join-Path $plat 'OutSystems UI/OutSystemsUI.oml'))) "pull --all again: the named one stays, not notListed: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('pull', 'OutSystemsUI', '--out', (Join-Path $plat 'one/OutSystemsUI.oml'))
    Assert ($r.protected -eq $true -and $r.application -eq 'OutSystems UI' -and $r.note -match 'oml never changes it') "pull <Module> of an OutSystems module: $($r | ConvertTo-Json -Compress)"
    Set-Content -LiteralPath (Join-Path $Tmp 'guard-spec.json') -Value '{ "entities": [ { "name": "X" } ] }'
    $out = & $Oml apply (Join-Path $plat 'OutSystems UI/OutSystemsUI.oml') (Join-Path $Tmp 'guard-spec.json') 2> $stderr
    Assert ($LASTEXITCODE -eq 2 -and ($out -join "`n") -match 'OutSystemsUI belongs to OutSystems UI, an OutSystems application: oml never changes it\. Put a copy of what you need in your own application or a new one\.') "apply in place on a pulled protected module: $out"
    Set-State $mods
    Write-Host 'ok   studio-bridge: OutSystems applications: --all skips them (exit 0), --app and pull <Module> pull them marked protected, apply in place refuses; Independent Modules pulled'

    # 11. The applications file reaches oml map build: modules grouped by application (this part loads modules).
    $pulled = Join-Path $Tmp 'map-pull'
    $mods = @($mods | Where-Object { $_.Fixture }); $mods[1].App = 'Shop: Main*.'; Set-State $mods
    $r = Studio @('pull', '--all', '--out', $pulled)
    Assert ($r.downloaded -eq 3) "pull for the map: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $env:OML_MAPS = Join-Path $Tmp 'maps'
    $out = & $Oml map build bridge-check --in $pulled 2> $stderr
    Assert ($LASTEXITCODE -eq 0) "map build: $out $(Get-Content $stderr -Raw)"
    $b = $out | ConvertFrom-Json
    Assert ($b.read -eq 3) "map build read: $out"
    $o = (& $Oml map overview --project bridge-check) | ConvertFrom-Json
    $groups = @{}; foreach ($a in $o.applications) { $groups[$a.application] = @($a.modules | ForEach-Object { if ($_ -is [string]) { $_ } else { $_.name } }) -join ',' }
    Assert ($groups['Orders'] -eq 'Reg' -and $groups['Shop: Main*.'] -eq 'RegSvc' -and $groups['(no application)'] -eq 'RegWeb') "map overview by application: $($o.applications | ConvertTo-Json -Depth 5 -Compress)"
    # A module that moves: the next build reads that file again, in its new application.
    $mods[1].App = 'Orders'; Set-State $mods
    Studio @('pull', '--all', '--out', $pulled) | Out-Null
    $b = (& $Oml map build bridge-check --in $pulled 2> $stderr) | ConvertFrom-Json
    $o = (& $Oml map overview --project bridge-check) | ConvertFrom-Json
    $groups = @{}; foreach ($a in $o.applications) { $groups[$a.application] = @($a.modules | ForEach-Object { if ($_ -is [string]) { $_ } else { $_.name } }) -join ',' }
    Assert ($b.read -eq 1 -and $b.reused -eq 2 -and $groups['Orders'] -eq 'Reg,RegSvc' -and -not $groups.ContainsKey('Shop: Main*.')) "map after a move: read $($b.read), reused $($b.reused), $($o.applications | ConvertTo-Json -Depth 5 -Compress)"
    Write-Host 'ok   studio-bridge: oml map build takes the application from the applications file; a move is read again'
} finally {
    Set-Location $cwd
    if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-TestWorkFolder $Tmp
}
