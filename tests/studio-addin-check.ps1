# oml studio (bare), apps, modules, versions, consumers, search, deps, pull: the environment through oml's part inside
# Service Studio, against a local mock (tests/studio-addin-mock.ps1), never a real Service Studio. oml finds the mock as it
# finds the real one: %LOCALAPPDATA%\oml-cli\studio (LOCALAPPDATA is a scratch root here) with the token and config.json's port. Checks every command and
# its paging (--limit, total, next, --refresh and cacheAgeSeconds), oml studio absent (no token, no answer, wrong token),
# Service Studio not signed in, an older oml studio (a missing tool, the next step to restart Studio, pull and consumers
# one call per module), consumers of several modules and elements in one call, pull of one module (refusals, no partial file), pull --app and --all into <folder>/<App>/<Module>.oml
# (safe folder names: characters Windows refuses, a trailing dot, CON, two names on one folder; a module in no
# application; the manifest; a second run downloads nothing; a new version downloads one module; a module that moved
# to another application moves with it; a file oml did not write is never overwritten), OutSystems applications (pull --all
# skips them, a named one is pulled and marked protected, an apply in place on it is refused), commands.studio off, and the
# applications file reaching oml map build (that last part loads modules, so it needs Service Studio's libraries); then
# oml studio start (a fake ServiceStudio.exe that loads the real add-on through the startup hook), the add-on's own code
# on stand-ins of Service Studio's types in that fake (its self-test), and oml studio setup (a Start-menu shortcut in a
# temp folder).
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'studio-addin'
$names = @('ProgramFiles', 'ProgramW6432', 'ProgramFiles(x86)')
$saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$savedLocalAppData = $env:LOCALAPPDATA; $savedAppData = $env:APPDATA
# The agent and CI variables (Prompt.AgentVariables): cleared only where a person is played (--ask counts only without them).
$agentNames = @('CLAUDE_SESSION_ID', 'CLAUDE_CODE_SESSION_ID', 'CODEX_SESSION_ID', 'CLAUDECODE', 'QWEN_CODE', 'GEMINI_CLI', 'CI', 'GITHUB_ACTIONS')
$agentSaved = @{}; foreach ($name in $agentNames) { $agentSaved[$name] = [Environment]::GetEnvironmentVariable($name) }
$job = $null; $launchRecord = $null
$cwd = Get-Location
$problems = Join-Path $Tmp 'mock-problems.txt'
$stderr = Join-Path $Tmp 'stderr.txt'
function Assert($Condition, $Message) { if (!$Condition) { throw "studio-addin: $Message" } }
function Studio([string[]]$Arguments, [int]$Exit = 0) {
    $output = & $Oml studio @Arguments 2> $stderr
    $code = $LASTEXITCODE
    $text = $output -join "`n"
    if (Test-Path -LiteralPath $problems) { throw "studio-addin: the mock saw a wrong request: $(Get-Content -LiteralPath $problems -Raw)" }
    Assert ($code -eq $Exit) "expected exit $Exit, got $code for studio $($Arguments -join ' '): $text"
    return ($text | ConvertFrom-Json)
}
# A data folder like oml studio's own: <root>\oml-cli\studio with token and config.json (the port); LOCALAPPDATA is set to <root>.
function Get-StudioFolder([string]$Root) { Join-Path $Root 'oml-cli\studio' }
function Set-StudioHome([string]$Root, [string]$Token, [int]$Port) {
    $Folder = Get-StudioFolder $Root
    New-Item -ItemType Directory -Force $Folder | Out-Null
    if ($Token) { Set-Content -LiteralPath (Join-Path $Folder 'token') -Value $Token -NoNewline }
    if ($Port) { Set-Content -LiteralPath (Join-Path $Folder 'config.json') -Value "{`"port`": $Port}" }
    $env:LOCALAPPDATA = $Root
}
try {
    foreach ($name in $names) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
    # oml studio writes what it saw of Service Studio to its local record (oml-cli\studio-canary.json under LOCALAPPDATA): each scenario's root keeps this run's mock out of the real one.
    # No project profile above the test folder decides for these commands.
    Set-Location $Tmp
    # Service Studio's own MCP server (what bare oml studio and oml doctor ask) is outsystems.mcpServer of the project config of the
    # folder oml runs in: $deadMcp's says a port with nothing listening; $consoleDir's runs a person's console (usage log on, json).
    $deadMcp = Join-Path $Tmp 'dead-mcp'; Set-TestConfig $deadMcp @{ 'outsystems.mcpServer' = 'http://127.0.0.1:9/mcp' }
    $consoleDir = Join-Path $Tmp 'console'; Set-TestConfig $consoleDir @{ 'usage.log' = $true; 'output.format' = 'json' }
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
        [ordered]@{ Name = 'Twin'; Key = 'k-twin'; App = 'Shop_ Main__'; Version = 1; Published = 1; Fixture = '' })
    Set-State $mods

    # 1. No oml studio: no token, nothing listening. Exit 2 with what to do.
    Set-StudioHome (Join-Path $Tmp 'empty-home') $null 0
    $r = Studio @('apps') 2
    Assert ($r.error -match 'not running in Service Studio: no token' -and $r.error -match 'oml studio start' -and $r.next -eq 'oml studio start') "no token: $($r | ConvertTo-Json -Compress)"
    Set-StudioHome (Join-Path $Tmp 'dead-home') 'abc123' 9
    $r = Studio @('modules') 2
    Assert ($r.error -match 'does not answer on http://127\.0\.0\.1:9/mcp' -and $r.error -match 'Start Service Studio with oml studio start') "no answer: $($r.error)"
    # Bad input is refused before any call (no oml studio needed for that either).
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
    $r = Studio @('pull', '--all', '--out', 'f', '--refresh') 2
    Assert ($r.error -match 'Unknown option --refresh\.') "pull takes no --refresh (it always reads fresh): $($r.error)"
    $r = Studio @('start', '--now') 2
    Assert ($r.error -match 'oml studio start takes no options') "start with an option: $($r.error)"
    $r = Studio @('setup', '--all') 2
    Assert ($r.error -match 'oml studio setup takes --remove or nothing') "setup with an option: $($r.error)"
    Write-Host 'ok   studio-addin: no token, no answer, bad input before any call'

    # The mock: three servers on three ports (this oml's version; an older one; not signed in).
    $omlVersion = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $started = Start-OnFreePorts 'mock oml studio' -Count 3 -Start { param($port)
        Remove-Item -LiteralPath $readyFile -ErrorAction SilentlyContinue
        Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-addin-mock.ps1') -ArgumentList $port, $token, $readyFile, $problems, $state, $Fixtures, $downloads, $omlVersion
    } -Ready { Test-Path -LiteralPath $readyFile }
    $port = $started.Port; $job = $started.Handle
    $studioHome = Join-Path $Tmp 'studio-home'

    # 2. A wrong token, then Service Studio not signed in, then oml studio itself (bare oml studio: Service Studio's own MCP
    #    server, unreachable here, and oml studio under omlStudio).
    Set-StudioHome $studioHome 'wrong-token' $port
    $r = Studio @('apps') 2
    Assert ($r.error -match 'refused the token' -and $r.error -match 'start it again with oml studio start') "wrong token: $($r.error)"
    Set-StudioHome $studioHome $token ($port + 2)
    $r = Studio @('modules') 2
    Assert ($r.error -match 'not signed in' -and $r.next -eq 'oml studio') "not signed in: $($r | ConvertTo-Json -Compress)"
    Set-StudioHome $studioHome $token $port
    Push-Location $deadMcp   # Service Studio's own MCP server: nothing there
    try { $r = Studio @() 2 } finally { Pop-Location }
    $s = $r.omlStudio
    Assert ($s.version -eq $omlVersion -and $s.oml -eq $omlVersion -and $s.environment -eq 'mock-env.example.com' -and $s.user -eq 'dev@example.com' -and $s.ready -and $s.tools -eq 31 -and $null -eq $s.missingTools -and $s.url -eq "http://127.0.0.1:$port/mcp" -and $s.next -match '^oml studio apps') "oml studio: $($r | ConvertTo-Json -Compress)"
    Set-StudioHome $studioHome $token ($port + 2)
    Push-Location $deadMcp
    try { $r = Studio @() 2 } finally { Pop-Location }
    Assert ($r.omlStudio.ready -eq $false -and $r.omlStudio.error -match 'not signed in') "oml studio, not signed in: $($r | ConvertTo-Json -Compress)"
    Set-StudioHome (Join-Path $Tmp 'empty-home') $null 0
    Push-Location $deadMcp
    try { $r = Studio @() 2 } finally { Pop-Location }
    Assert ($r.omlStudio.ready -eq $false -and $r.omlStudio.next -eq 'oml studio start') "oml studio, none running: $($r | ConvertTo-Json -Compress)"
    Set-StudioHome $studioHome $token $port
    Write-Host 'ok   studio-addin: wrong token, not signed in, bare oml studio (version, environment, user, tools; not signed in; none running)'

    # 3. The lists: compact rows, total and returned, and next (more to see: leave out --limit or narrow).
    $r = Studio @('apps')
    Assert ($r.environment -eq 'mock-env.example.com' -and $r.total -eq 4 -and $r.returned -eq 4 -and (($r.applications.name | Sort-Object) -join ',') -eq (@('CON', 'Orders', 'Shop: Main*.', 'Shop_ Main__') | Sort-Object) -join ',' -and (($r.applications | Where-Object name -eq 'Orders').modules -join ',') -eq 'Reg') "apps: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Assert ($r.next -match '^oml studio modules --app' -and $null -ne $r.seconds -and $null -eq $r.studioVersion -and $r.cacheAgeSeconds -eq 42) "apps next: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('apps', '--refresh')
    Assert ($r.cacheAgeSeconds -eq 0) "apps --refresh: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('apps', '--filter', 'Shop', '--limit', '1')
    Assert ($r.total -eq 2 -and $r.returned -eq 1 -and $r.next -match '^1 more: leave out --limit for every row, or narrow with --filter') "apps paging: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('modules')
    Assert ($r.total -eq 5 -and ($r.modules.name -join ',') -eq 'ConMod,Reg,RegSvc,RegWeb,Twin') "modules (the mock answers this one as server-sent events): $($r | ConvertTo-Json -Depth 5 -Compress)"
    $reg = $r.modules | Where-Object name -eq 'Reg'
    Assert ($reg.application -eq 'Orders' -and $reg.version -eq 3 -and $reg.kind -eq 'CrossDevice' -and $reg.uploadedBy -eq 'dev@example.com' -and $null -eq $reg.NewField) "module row (extra fields dropped): $($reg | ConvertTo-Json -Compress)"
    Assert ($null -eq ($r.modules | Where-Object name -eq 'RegWeb').application) 'a module in no application has no application field'
    $r = Studio @('modules', '--app', 'Orders')
    Assert ($r.total -eq 1 -and $r.modules[0].name -eq 'Reg') "modules --app: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('modules', '--limit', '2')
    Assert ($r.returned -eq 2 -and $r.next -match '^3 more: leave out --limit for every row' -and $r.next -match 'narrow with --app <Name> or --filter') "modules paging: $($r.next)"
    $r = Studio @('modules', '--app', 'Ordrs') 2
    # next is the corrected command, as deps and api give it (it was oml studio apps): modules, changes and pull --app.
    Assert ($r.error -match "No application 'Ordrs'" -and $r.error -match 'Closest: Orders\.' -and $r.next -eq 'oml studio modules --app Orders') "unknown application: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('modules', '--app', 'Ordrs', '--filter', 'Re') 2
    Assert ($r.next -eq 'oml studio modules --app Orders --filter Re') "modules --app typo keeps --filter: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('changes', '--app', 'Ordrs', '--since', '2026-11-01') 2
    Assert ($r.error -match 'Closest: Orders\.' -and $r.next -eq 'oml studio changes --app Orders --since 2026-11-01') "changes --app typo: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('pull', '--app', 'CON,Ordrs', '--out', (Join-Path $Tmp 'typo-pull')) 2
    Assert ($r.error -match 'Closest: Orders\.' -and $r.next -match '^oml studio pull --app CON,Orders --out ') "pull --app typo: $($r | ConvertTo-Json -Compress)"
    # Service Center's own module, which the server's module list never has: versions and consumers say why and point to api
    # (they said "No module named ServiceCenter" and sent to the module list), and modules --filter ServiceCenter has the note.
    foreach ($verb in 'versions', 'consumers') {
        $r = Studio @($verb, 'ServiceCenter') 2
        Assert ($r.error -match 'without Service Center''s own ServiceCenter module' -and $r.next -eq 'oml studio api "Service Center"') "$verb ServiceCenter: $($r | ConvertTo-Json -Compress)"
    }
    $r = Studio @('modules', '--filter', 'servicecenter')
    Assert ($r.total -eq 0 -and $r.serviceCenterNote -match 'ServiceCenter module') "modules --filter ServiceCenter: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('modules', '--filter', 'viceCen')
    Assert ($r.serviceCenterNote -match 'ServiceCenter module') "modules --filter viceCen (a piece of ServiceCenter): $($r | ConvertTo-Json -Compress)"
    # A short or one-word filter matches many names: no Service Center note on a list that has nothing to do with it.
    foreach ($f in 'e', 'er', 'C', 'Service', 'Center') {
        $r = Studio @('modules', '--filter', $f)
        Assert ($null -eq $r.serviceCenterNote) "modules --filter ${f}: no Service Center note: $($r | ConvertTo-Json -Compress)"
    }
    $r = Studio @('versions', 'Reg')
    Assert ($r.module -eq 'Reg' -and $r.publishedVersion -eq 2 -and $r.total -eq 3 -and ($r.versions.version -join ',') -eq '3,2,1' -and ($r.versions | Where-Object published).version -eq 2 -and $r.versions[0].comment -eq 'v3') "versions: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Assert ($r.next -eq 'oml studio pull Reg --version <version> --out <file.oml>') "versions next: $($r.next)"
    # The age is the versions list's own (beside the page in the add-on's answer): it read 0 on a kept, stale list.
    Assert ($r.cacheAgeSeconds -eq 42 -and $r.cacheNote -match 'from 42 s ago' -and $r.cacheNote -match '--refresh') "versions from a kept list say its age: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('versions', 'Reg', '--refresh')
    Assert ($r.cacheAgeSeconds -eq 0 -and $null -eq $r.cacheNote) "versions --refresh: $($r | ConvertTo-Json -Compress)"
    # A version published in Service Studio after the versions list was kept: the module list's higher version reads it again.
    $kept = $mods | ConvertTo-Json -Depth 5 | ConvertFrom-Json
    $kept | Where-Object Name -eq 'Reg' | Add-Member -NotePropertyName KeptVersion -NotePropertyValue 2
    Set-State $kept
    $r = Studio @('versions', 'Reg')
    Assert (($r.versions.version -join ',') -eq '3,2,1' -and $r.cacheAgeSeconds -eq 0) "a kept versions list older than the module list is read again: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # A publish by oml (published.json in oml studio's data folder, StudioPublishRecord): oml studio drops what it kept from
    # before it (forgetKept, once per run) and oml sends no refresh: true, so what was read since stays kept (a partial
    # answer's "ask again" gets further). A kept list younger than the publish stays.
    $record = Join-Path (Get-StudioFolder $studioHome) 'published.json'
    $calls = "$state.calls"; $forget = "$state.forget"
    function Calls { @(Get-Content -LiteralPath $calls | Where-Object { $_ -and $_ -notmatch '^status ' }) }
    $published = (Get-Date).ToUniversalTime().AddSeconds(-30)
    Set-Content -LiteralPath $record -Value (@{ Reg = $published.ToString('o') } | ConvertTo-Json)
    foreach ($a in @(@('versions', 'Reg'), @('apps'), @('modules'), @('deps', 'Orders'), @('api', 'Orders'))) {
        Set-Content -LiteralPath $calls -Value $null
        $r = Studio $a
        Assert (@(Calls)[0] -eq 'forgetKept refresh=' -and @(Calls | Where-Object { $_ -match 'refresh=True' }).Count -eq 0) "after a publish by oml, $($a -join ' ') has oml studio drop what it kept before it and sends no refresh: true: $(Calls)"
        Assert (($null -eq $r.cacheAgeSeconds -or $r.cacheAgeSeconds -eq 0) -and $null -eq $r.cacheNote -and ($a[0] -ne 'versions' -or ($r.versions.version -join ',') -eq '3,2,1')) "after a publish by oml, $($a -join ' ') reads fresh: $($r | ConvertTo-Json -Depth 5 -Compress)"
    }
    $sent = [datetime]::Parse((Get-Content -LiteralPath $forget -Raw).Trim(), [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
    Assert ([math]::Abs(($sent - $published).TotalSeconds) -lt 1) "forgetKept gets the publish time: $sent, published $published"
    Set-Content -LiteralPath $record -Value (@{ Reg = (Get-Date).ToUniversalTime().AddSeconds(-400).ToString('o') } | ConvertTo-Json)
    $r = Studio @('apps')
    Assert ($r.cacheAgeSeconds -eq 42 -and $r.cacheNote -match 'from 42 s ago') "a list kept after the publish (400 s ago) stays: $($r | ConvertTo-Json -Compress)"
    # An oml studio older than forgetKept: an answer older than the publish is read again with refresh: true, a younger one stays.
    Remove-Item -LiteralPath $forget
    Set-Content -LiteralPath $state -Value (@{ modules = @($mods); noForget = $true } | ConvertTo-Json -Depth 5)
    $r = Studio @('apps')
    Assert ($r.cacheAgeSeconds -eq 42) "without forgetKept, a list kept after the publish stays: $($r | ConvertTo-Json -Compress)"
    Set-Content -LiteralPath $record -Value (@{ Reg = (Get-Date).ToUniversalTime().AddSeconds(-20).ToString('o') } | ConvertTo-Json)
    Set-Content -LiteralPath $calls -Value $null
    $r = Studio @('apps')
    Assert ($r.cacheAgeSeconds -eq 0 -and ((Calls) -join ';') -eq 'listApplications refresh=;listApplications refresh=True') "without forgetKept, a list kept from before the publish is read again: $(Calls) $($r | ConvertTo-Json -Compress)"
    Remove-Item -LiteralPath $calls, $record
    # The consumers of several elements: a row answered from a kept list says its age (it read 0: no cacheNote on a stale list).
    $helper = [ordered]@{ Name = 'Helper'; Producer = 'Reg'; Consumers = @([ordered]@{ Name = 'RegSvc'; App = 'Shop: Main*.' }); KeptConsumers = @() }
    Set-Content -LiteralPath $state -Value (@{ modules = @($mods); elements = @($helper) } | ConvertTo-Json -Depth 6)
    $r = Studio @('consumers', 'Reg', '--element', 'Helper,GetOrders')
    Assert ($r.cacheAgeSeconds -eq 42 -and $r.cacheNote -match 'from 42 s ago' -and $r.elements[0].total -eq 0 -and $r.elements[1].consumers[0].name -eq 'RegSvc') "kept element consumers say their age: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('consumers', 'Reg', '--element', 'Helper,GetOrders', '--refresh')
    Assert ($r.cacheAgeSeconds -eq 0 -and $null -eq $r.cacheNote -and $r.elements[0].consumers[0].name -eq 'RegSvc') "element consumers --refresh: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Set-Content -LiteralPath $record -Value (@{ Reg = (Get-Date).ToUniversalTime().AddSeconds(-20).ToString('o') } | ConvertTo-Json)
    $r = Studio @('consumers', 'Reg', '--element', 'Helper,GetOrders')
    Assert ($r.elements[0].consumers[0].name -eq 'RegSvc' -and $null -eq $r.cacheNote) "after a publish by oml, element consumers kept from before it are read again: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Remove-Item -LiteralPath $record, $forget
    Set-State $mods
    $r = Studio @('versions', 'Nope') 2
    Assert ($r.error -match '^No module named Nope\.' -and $r.next -match '^oml studio modules lists every module') "unknown module: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('consumers', 'Reg')
    Assert ($r.total -eq 4 -and $r.consumers[0].name -eq 'ConMod' -and $r.note -match 'not uses: oml map uses') "consumers: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('consumers', 'Reg', '--element', 'GetOrders', '--kind', 'Action')
    Assert ($r.element -eq 'GetOrders' -and $r.total -eq 1 -and $r.consumers[0].name -eq 'RegSvc' -and $r.consumers[0].application -eq 'Shop: Main*.') "element consumers: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('consumers', 'Reg', '--element', 'Nope') 2
    Assert ($r.error -match 'No module exposes a public element named Nope' -and $r.next -eq 'oml studio search Nope --producer Reg') "unknown element: $($r | ConvertTo-Json -Compress)"
    # Several modules, several elements: one call each; a name that fails is a row with its reason (exit 1).
    $r = Studio @('consumers', 'Reg,RegSvc', '--limit', '2')
    Assert ($r.total -eq 2 -and $r.failed -eq 0 -and ($r.modules.module -join ',') -eq 'Reg,RegSvc' -and $r.modules[0].total -eq 4 -and $r.modules[0].returned -eq 2 -and $r.modules[0].application -eq 'Orders' -and $r.modules[1].consumers[0].name -eq 'ConMod' -and $r.cacheAgeSeconds -eq 42) "consumers of two modules: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('consumers', 'Reg,Nope') 1
    Assert ($r.failed -eq 1 -and $r.modules[1].module -eq 'Nope' -and $r.modules[1].status -eq 'failed' -and $r.modules[1].reason -match 'No module named Nope' -and $r.modules[0].total -eq 4) "consumers with an unknown module: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('consumers', 'Reg', '--element', 'GetOrders,Nope') 1
    Assert ($r.module -eq 'Reg' -and $r.elements[0].element -eq 'GetOrders' -and $r.elements[0].kind -eq 'Action' -and $r.elements[0].consumers[0].name -eq 'RegSvc' -and $r.elements[1].status -eq 'failed') "consumers of two elements: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('consumers', 'Reg,RegSvc', '--element', 'GetOrders,Order') 2
    Assert ($r.error -match 'With --element, name one producer module') "several producers with --element: $($r.error)"
    $r = Studio @('search', 'Get')
    Assert ($r.total -eq 2 -and ($r.elements.name -join ',') -eq 'GetOrders,GetShop' -and $r.elements[0].producer -eq 'Reg' -and $r.elements[0].description -eq 'Lists orders.') "search: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('search', '--producer', 'Reg', '--kind', 'Entity')
    Assert ($r.total -eq 1 -and $r.elements[0].name -eq 'Order') "search by producer and kind, no text: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # search returns every row without --limit (it sent limit 2000, and an environment with more public elements was cut there);
    # the unknown-kind error lists the kinds of every row (Timer is only past row 2000); --limit N says how many more and how
    # to narrow, never by a filter the search already has.
    Set-Content -LiteralPath $state -Value (@{ modules = @($mods); manyElements = 2500 } | ConvertTo-Json -Depth 5)
    $r = Studio @('search', '--kind', 'Action')
    Assert ($r.total -eq 2002 -and $r.returned -eq 2002 -and @($r.elements).Count -eq 2002 -and $r.next -notmatch 'more') "search returns every row: total $($r.total), returned $($r.returned), next $($r.next)"
    $r = Studio @('search', 'Gen', '--kind', 'Bogus') 2
    Assert ($r.error -match 'Kinds the public elements have: Action, Entity, Timer\.' -and $r.error -notmatch 'first') "the unknown-kind error lists every row's kinds: $($r.error)"
    $r = Studio @('search', '--kind', 'Action', '--limit', '5')
    Assert ($r.returned -eq 5 -and $r.next -match '^1997 more: leave out --limit for every row, or narrow with --producer <Module> or a text\.' -and $r.next -notmatch '--kind') "search --limit: $($r.next)"
    Set-State $mods
    $r = Studio @('deps', 'Orders')
    Assert ($r.application -eq 'Orders' -and $r.total -eq 1 -and $r.dependsOn[0].name -eq 'OutSystems UI' -and $r.next -eq 'oml studio pull --app "Orders,OutSystems UI" --out <folder>') "deps: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # api and changes: the contract of an application and what was published lately.
    $r = Studio @('api', 'Orders')
    Assert ($r.application -eq 'Orders' -and $r.url -eq 'https://mock-env.example.com/Orders/' -and $r.details.kind -eq 'CrossDevice' -and $r.details.modules[0].name -eq 'Reg' `
        -and $r.exposes.apiHash -eq 'h1' -and $r.exposes.modules[0].module -eq 'Reg' -and $r.exposes.modules[0].elements[0].name -eq 'GetOrders' -and @($r.consumes).Count -eq 0 -and $null -eq $r.problems `
        -and $r.exposes.modules[0].key -eq 'u1' -and $r.urlSource -eq 'GetApplicationUrl' -and $r.consumedBy[0].consumer -eq 'Shop: Main*.' -and $r.consumedBy[0].modules[0].module -eq 'Reg' -and $r.consumedBy[0].modules[0].elements[0].kind -eq 'Action') "api: $($r | ConvertTo-Json -Depth 8 -Compress)"
    # A consumer only the dependency graph names (the server's answer leaves it out) reaches the answer, with the note naming it.
    # It has fromDependencies and elementDetail, no modules key (an empty list would read as "uses nothing"); consumedBySource,
    # consumingModules and a consumer not in the application list (listed false) reach the CLI too.
    Assert (@($r.consumedBy).Count -eq 3 -and $r.consumedBy[1].consumer -eq 'Reports' -and $r.consumedBy[1].fromDependencies -eq $true `
        -and $r.consumedBy[1].elementDetail -match '^Not available: getApplicationDependencies of Reports' -and -not ($r.consumedBy[1].PSObject.Properties.Name -contains 'modules') `
        -and $r.consumedBySource -eq 'mock' -and $r.consumedBy[0].modules[0].consumingModules -eq 1 -and $null -eq $r.consumedBy[0].listed -and $null -eq $r.consumedBy[0].fromDependencies `
        -and $r.consumedBy[2].consumer -eq 'CloudConnectAgent' -and $r.consumedBy[2].listed -eq $false `
        -and @($r.notes | Where-Object { $_ -match 'from the dependency graph' -and $_ -match 'Reports' }).Count -eq 1) "api: the graph-only consumer: $($r | ConvertTo-Json -Depth 8 -Compress)"
    # A system application (Service Center): a consumer from Studio's module consumers (fromModuleConsumers, no modules key); a
    # problem on a part that is here (consumedBy) says it may lack something, never "not answered" or "the other parts are complete".
    # apps and modules say Service Studio's module list has no ServiceCenter module.
    Set-State ($mods + @([ordered]@{ Name = 'SCLib'; Key = 'k-sclib'; App = 'Service Center'; Version = 1; Published = 1; Fixture = ''; AppFlag = 'IsSystemApplication' }))
    $r = Studio @('api', 'Service Center') 1
    Assert ($r.consumedBy[0].consumer -eq 'Reports' -and $r.consumedBy[0].fromModuleConsumers -eq $true -and -not ($r.consumedBy[0].PSObject.Properties.Name -contains 'modules') `
        -and $r.problems[0].part -eq 'ConsumedBy' -and $r.next -match 'consumedBy is here but may lack what the reason names' -and $r.next -notmatch 'not answered|the other parts are complete') "api of a system application: $($r | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('apps')
    Assert ($r.serviceCenterNote -match 'without Service Center''s own ServiceCenter module' -and $r.serviceCenterNote -match 'oml studio api "Service Center"') "apps with Service Center: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('modules', '--app', 'Service Center')
    Assert ($r.total -eq 1 -and $r.modules[0].name -eq 'SCLib' -and $r.serviceCenterNote -match 'ServiceCenter module') "modules of Service Center: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Set-State $mods
    $r = Studio @('apps')
    Assert ($null -eq $r.serviceCenterNote) "apps without Service Center have no note: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('api', 'Nope') 2
    Assert ($r.error -match 'No application named Nope') "api of an unknown application: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('api') 2
    Assert ($r.error -match 'api needs the application') "api without a name: $($r.error)"
    $r = Studio @('changes', '--since', '2026-11-01')
    Assert ($r.total -eq 5 -and $r.returned -eq 5 -and $r.source -eq 'ListCommits' -and $r.changes[0].by -eq 'dev@example.com' -and $r.changes[0].comment -like 'mock commit *' -and $r.operations[0].module -eq 'Reg') "changes: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('changes', '--since', '2026-11-01', '--app', 'Orders')
    Assert ($r.total -eq 1 -and $r.changes[0].module -eq 'Reg' -and $r.changes[0].application -eq 'Orders') "changes of one application: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('changes', '--since', '2026-11-01', '--limit', '2')
    Assert ($r.total -eq 5 -and $r.returned -eq 2 -and $r.note -match 'The newest 2 of 5') "changes --limit says what it left out: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @('changes', '--since', '2099-01-01')
    Assert ($r.total -eq 0 -and $r.next -match 'Nothing was published') "changes of an empty time: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('changes', '--since', 'last week') 2
    Assert ($r.error -match '--since takes a date') "changes with a bad date: $($r.error)"
    # A module and application created after oml studio's kept list (Fresh: listed only with refresh: true): the list is
    # read again, fetched now, before either is called missing.
    Set-State ($mods + @([ordered]@{ Name = 'OldNew'; Key = 'k-oldnew'; App = 'NewApp'; Version = 1; Published = 1; Fixture = ''; Fresh = $true }))
    $r = Studio @('check', 'OldNew') 2
    Assert ($r.error -match "isn't open" -and $r.error -notmatch 'no module named' -and $r.next -match 'oml studio open OldNew') "check of a module newer than the kept list: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('changes', '--since', '2026-11-01', '--app', 'NewApp')
    Assert ($r.application -eq 'NewApp' -and $r.total -eq 1 -and $r.changes[0].module -eq 'OldNew') "changes of an application newer than the kept list: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Set-State $mods
    # check and layout of a module the environment does not have: said so, and the next step is not to open it (a person
    # would approve an open that cannot succeed); a module that exists but is closed is not open, with the open step.
    foreach ($verb in 'check', 'layout') {
        # The add-on's own "No module named ... nothing to open", and an older add-on's "not open" (OldGoneXyz) that oml's
        # look-up in the module list tells apart.
        $r = Studio @($verb, 'NoSuchModuleXyz') 2
        Assert ($r.error -cmatch '^No module named NoSuchModuleXyz on mock-env\.example\.com' -and $r.next -match 'oml studio modules --filter NoSuchModuleXyz' -and $r.next -notmatch 'oml studio open') "$verb of a module that does not exist: $($r | ConvertTo-Json -Compress)"
        $r = Studio @($verb, 'OldGoneXyz') 2
        Assert ($r.error -match 'has no module named OldGoneXyz' -and $r.next -match 'oml studio modules --filter OldGoneXyz' -and $r.next -notmatch 'oml studio open') "$verb of a module that does not exist, older add-on: $($r | ConvertTo-Json -Compress)"
        $r = Studio @($verb, 'RegSvc') 2
        Assert ($r.error -match "(n't|not) open" -and $r.error -notmatch 'no module named' -and $r.next -match 'oml studio open RegSvc') "$verb of a module that exists but is not open: $($r | ConvertTo-Json -Compress)"
    }
    Write-Host 'ok   studio-addin: apps, modules, versions, consumers (of one element, of several modules and elements), search, deps, api, changes; paging, next, --refresh; unknown names; check and layout of a module that does not exist'

    # 4. An older oml studio (0.18.0): a missing tool is named (exit 2) with oml studio start; every answer says to restart
    #    Service Studio with oml studio start; consumers of several and pull --app go one call per module; no --refresh sent.
    Set-StudioHome $studioHome $token ($port + 1)
    $r = Studio @('deps', 'Orders') 2
    Assert ($r.missingTool -eq 'getApplicationDependencies' -and $r.error -match 'has no tool getApplicationDependencies, which oml studio deps needs' -and $r.next -eq 'oml studio start') "missing tool: $($r | ConvertTo-Json -Compress)"
    Push-Location $deadMcp
    try { $r = Studio @() 2 } finally { Pop-Location }
    Assert ((($r.omlStudio.missingTools | Sort-Object) -join ',') -eq 'downloadApplication,downloadModules,getApplicationApi,getApplicationDependencies,listChanges' -and $r.omlStudio.version -eq '0.18.0-mock' -and $r.omlStudio.next -match 'older than this oml.*oml studio start') "oml studio lists what an older one lacks: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('apps', '--refresh')
    Assert ($r.studioVersion -eq '0.18.0-mock' -and $r.next -match '^Service Studio runs oml studio 0\.18\.0-mock, older than this oml .*oml studio start\. Then: oml studio modules') "an older one: next says to restart Studio: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('consumers', 'Reg,RegSvc')
    Assert ($r.total -eq 2 -and $r.modules[0].total -eq 4 -and $r.modules[1].module -eq 'RegSvc') "consumers of several, one call each: $($r | ConvertTo-Json -Depth 6 -Compress)"
    $old = Join-Path $Tmp 'old'
    $r = Studio @('pull', '--app', 'Orders', '--out', $old)
    Assert ($r.downloaded -eq 1 -and (Test-Path -LiteralPath (Join-Path $old 'Orders/Reg.oml'))) "pull --app through an older one (downloadModule per module): $($r | ConvertTo-Json -Depth 5 -Compress)"
    Set-StudioHome $studioHome $token $port
    Write-Host 'ok   studio-addin: an older oml studio: a missing tool named, restart with oml studio start, consumers and pull one call per module'

    # 4b. An application with only an extension: pull --app brings the .xif out of the application's package; again: unchanged.
    Set-State (@($mods) + [ordered]@{ Name = 'BinData'; Key = 'k-bindata'; App = 'Ext Lib'; Kind = 'Extension'; Version = 1; Published = 1; Fixture = '' })
    $ext = Join-Path $Tmp 'ext'
    $r = Studio @('pull', '--app', 'Ext Lib', '--out', $ext)
    Assert ($r.downloaded -eq 1 -and (Test-Path -LiteralPath (Join-Path $ext 'Ext Lib/BinData.xif'))) "pull --app of an extension-only application: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('pull', '--app', 'Ext Lib', '--out', $ext)
    Assert ($r.downloaded -eq 0 -and $r.unchanged -eq 1) "the extension again: unchanged: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Set-State $mods
    Write-Host 'ok   studio-addin: an extension-only application: its .xif out of the package, unchanged the second time'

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
    Write-Host 'ok   studio-addin: pull one module (published, latest, a number; refusals; no partial file, no staging left)'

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
    Assert (@(Get-ChildItem -LiteralPath $all -Force | Where-Object Name -like '.oml-studio-download*').Count -eq 0 -and $manifest.modules['k-reg'].versionId -eq 102) "staging gone (with oml studio's own copy of the manifest), versionId kept: $($manifest.modules['k-reg'] | ConvertTo-Json -Compress)"
    $apps = (Get-Content -LiteralPath (Join-Path $all 'oml-applications.json') -Raw | ConvertFrom-Json -AsHashtable).files
    Assert ($apps['Orders/Reg.oml'] -eq 'Orders' -and $apps['Shop_ Main__/RegSvc.oml'] -eq 'Shop: Main*.' -and $apps['(no application)/RegWeb.oml'] -eq '(no application)' -and $apps.Count -eq 5) "applications file: $($apps | ConvertTo-Json -Compress)"
    Write-Host 'ok   studio-addin: pull --all: one folder per application, safe names (refused characters, trailing dot, CON, two names on one folder), no application, manifest'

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
    Write-Host 'ok   studio-addin: second run downloads nothing; a new version downloads one module; an unpublished upload keeps the file'

    # Successful file publish after an in-place edit. Simulate the receipt from Core and
    # different server serialization, then verify the next edit is protected again.
    $syncRoot = Join-Path $Tmp 'published-file'
    $syncArgs = @('pull', '--app', 'Orders', '--out', $syncRoot)
    $r = Studio $syncArgs
    $localFile = Join-Path $syncRoot 'Orders/Reg.oml'
    [IO.File]::WriteAllText($localFile, 'local published input')
    $receiptDir = Join-Path (Get-StudioFolder $env:LOCALAPPDATA) 'published-files'
    [IO.Directory]::CreateDirectory($receiptDir) | Out-Null
    $id = [Text.Encoding]::UTF8.GetBytes($localFile.ToUpperInvariant() + "`nReg")
    $receipt = Join-Path $receiptDir ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($id)) + '.sha256')
    [IO.File]::WriteAllText($receipt, (Get-FileHash -LiteralPath $localFile).Hash.ToLowerInvariant())
    $mods[0].Version = 5; $mods[0].Published = 5; Set-State $mods
    $r = Studio $syncArgs
    Assert ($r.downloaded -eq 1 -and $r.files[0].version -eq 5 -and !$r.skipped) "refresh published file: $($r | ConvertTo-Json -Depth 5)"
    Assert ([IO.File]::ReadAllText((Join-Path $syncRoot $r.files[0].backup)) -eq 'local published input') 'published input backed up'
    $r = Studio $syncArgs
    Assert ($r.unchanged -eq 1 -and !$r.downloaded) 'refreshed manifest is current'
    [IO.File]::WriteAllText($localFile, 'next edit')
    $mods[0].Version = 6; $mods[0].Published = 6; Set-State $mods
    $r = Studio $syncArgs 1
    Assert ($r.skipped[0].name -eq 'Reg' -and [IO.File]::ReadAllText($localFile) -eq 'next edit') 'later edit kept'
    $mods[0].Version = 4; $mods[0].Published = 4; Set-State $mods

    # 7b. The metadata fast path: a file whose size and modified time are the ones in the manifest is not read again (its stored
    #     SHA-256 stands); a different time means it is hashed; an older manifest entry (no mtimeTicks) is hashed once and gains it.
    $fast = Join-Path $Tmp 'fast'
    $r = Studio @('pull', '--app', 'Orders', '--out', $fast)
    $regFile = Join-Path $fast 'Orders/Reg.oml'
    $read = { (Get-Content -LiteralPath (Join-Path $fast 'oml-studio.json') -Raw | ConvertFrom-Json -AsHashtable).modules['k-reg'] }
    $e = & $read
    $info = Get-Item -LiteralPath $regFile
    Assert ($e.bytes -eq $info.Length -and $e.mtimeTicks -eq $info.LastWriteTimeUtc.Ticks) "the manifest keeps size and modified time: $($e | ConvertTo-Json -Compress)"
    $r = Studio @('pull', '--app', 'Orders', '--out', $fast)
    Assert ($r.downloaded -eq 0 -and $r.unchanged -eq 1 -and $null -eq $r.skipped) "metadata equal: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # Same size, same time, other content: the stored hash is trusted, so the file counts as the one pulled (nothing was read).
    $bytes = [IO.File]::ReadAllBytes($regFile); $bytes[$bytes.Length - 1] = $bytes[$bytes.Length - 1] -bxor 1
    [IO.File]::WriteAllBytes($regFile, $bytes); $info.LastWriteTimeUtc = [DateTime]::new([long]$e.mtimeTicks, [DateTimeKind]::Utc)
    $r = Studio @('pull', '--app', 'Orders', '--out', $fast)
    Assert ($r.unchanged -eq 1 -and $null -eq $r.skipped) "same size and time: not hashed, trusted: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # ... but never overwritten: a newer version of that module reads the file before replacing it, and the edit is refused.
    $edited = [IO.File]::ReadAllBytes($regFile)
    $mods[0].Version = 6; $mods[0].Published = 6; Set-State $mods
    $r = Studio @('pull', '--app', 'Orders', '--out', $fast) 1
    Assert (@($r.skipped).Count -eq 1 -and $r.skipped[0].name -eq 'Reg' -and $r.skipped[0].reason -eq 'Local and remote changes detected' -and $r.skipped[0].baselineVersion -eq 4 -and $r.skipped[0].remoteVersion -eq 6 -and $r.skipped[0].locallyModified -eq $true -and $r.downloaded -eq 0 -and [IO.File]::ReadAllBytes($regFile).Length -eq $edited.Length -and [IO.File]::ReadAllBytes($regFile)[$edited.Length - 1] -eq $edited[$edited.Length - 1]) "same size and time, newer version: refused, file kept: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $mods[0].Version = 4; $mods[0].Published = 4; Set-State $mods
    # Same size, other time: hashed, and it is not the file oml pulled.
    $info.LastWriteTimeUtc = [DateTime]::new([long]$e.mtimeTicks, [DateTimeKind]::Utc).AddSeconds(5)
    $r = Studio @('pull', '--app', 'Orders', '--out', $fast) 1
    Assert (@($r.skipped).Count -eq 1 -and $r.skipped[0].name -eq 'Reg' -and $r.skipped[0].reason -eq 'Local changes detected' -and $r.skipped[0].baselineVersion -eq 4 -and $r.skipped[0].remoteVersion -eq 4 -and $r.skipped[0].locallyModified -eq $true) "same size, other time: hashed, refused: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # A manifest from an older oml (no size or time): hashed as before, and the entry gains them.
    Remove-Item -LiteralPath $fast -Recurse -Force
    $r = Studio @('pull', '--app', 'Orders', '--out', $fast)
    $path = Join-Path $fast 'oml-studio.json'
    $doc = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    $doc.modules['k-reg'].Remove('mtimeTicks'); $doc.modules['k-reg'].Remove('bytes')
    Set-Content -LiteralPath $path -Value ($doc | ConvertTo-Json -Depth 10)
    $r = Studio @('pull', '--app', 'Orders', '--out', $fast)
    $e = & $read
    $info = Get-Item -LiteralPath $regFile
    Assert ($r.unchanged -eq 1 -and $null -eq $r.skipped -and $e.bytes -eq $info.Length -and $e.mtimeTicks -eq $info.LastWriteTimeUtc.Ticks) "legacy entry upgrades: $($r | ConvertTo-Json -Depth 5 -Compress) $($e | ConvertTo-Json -Compress)"
    $doc.modules['k-reg'].Remove('mtimeTicks'); $doc.modules['k-reg'].Remove('bytes')
    Set-Content -LiteralPath $path -Value ($doc | ConvertTo-Json -Depth 10)
    $bytes = [IO.File]::ReadAllBytes($regFile); $bytes[$bytes.Length - 1] = $bytes[$bytes.Length - 1] -bxor 1; [IO.File]::WriteAllBytes($regFile, $bytes)
    $r = Studio @('pull', '--app', 'Orders', '--out', $fast) 1
    Assert (@($r.skipped).Count -eq 1 -and $r.skipped[0].reason -eq 'Local changes detected' -and $r.skipped[0].baselineVersion -eq 4 -and $r.skipped[0].remoteVersion -eq 4 -and $r.skipped[0].locallyModified -eq $true) "legacy entry, edited file: still hashed and refused: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Write-Host 'ok   studio-addin: pull metadata fast path (size and time equal: stored hash trusted; time differs: hashed; older entry hashed once and upgraded)'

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
    Write-Host 'ok   studio-addin: a module that moved to another application is moved (and a moved, changed one downloaded there), never in two places'

    # 9. A file oml did not write, or that changed since, is never overwritten: skipped with the reason, exit 1.
    Set-Content -LiteralPath (Join-Path $all 'Orders/Reg.oml') -Value 'my own edit'
    $mods[0].Version = 5; $mods[0].Published = 5; Set-State $mods
    $r = Studio @('pull', '--all', '--out', $all) 1
    Assert ($r.skipped.Count -eq 1 -and $r.skipped[0].name -eq 'Reg' -and $r.skipped[0].reason -eq 'Local and remote changes detected' -and $r.skipped[0].baselineVersion -eq 4 -and $r.skipped[0].remoteVersion -eq 5 -and $r.skipped[0].locallyModified -eq $true -and (Get-Content -LiteralPath (Join-Path $all 'Orders/Reg.oml') -Raw).Trim() -eq 'my own edit') "a changed file: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('pull', '--app', 'Nope', '--out', $all) 2
    Assert ($r.error -match "No application 'Nope'") "pull an unknown application: $($r.error)"
    Write-Host 'ok   studio-addin: a file oml did not write is not overwritten (exit 1); unknown application refused'

    # 9b. The manifest is written rarely and survives a handle on it: 10 modules, few replaces; a reader that holds oml-studio.json
    #     open (FileShare.Read) for a while is waited out; one that holds it for good fails the write only (exit 1, the reason named,
    #     every file in place); a file in the way with the pulled bytes is adopted, with other bytes skipped; an old .tmp is removed.
    $many = @(1..10 | ForEach-Object { [ordered]@{ Name = "Many$_"; Key = "k-many$_"; App = 'Many'; Version = 1; Published = 1; Fixture = '' } })
    Set-State $many
    $wf = Join-Path $Tmp 'write-count'; New-Item -ItemType Directory -Force $wf | Out-Null
    $watcher = [IO.FileSystemWatcher]::new($wf, 'oml-studio.json'); $watcher.NotifyFilter = 'FileName'; $watcher.EnableRaisingEvents = $true
    $sub = Register-ObjectEvent $watcher Renamed -SourceIdentifier 'manifest-renames'
    $r = Studio @('pull', '--all', '--out', $wf)
    Start-Sleep -Milliseconds 300
    $renames = @(Get-Event -SourceIdentifier 'manifest-renames' -ErrorAction SilentlyContinue).Count
    Unregister-Event 'manifest-renames'; $watcher.Dispose()
    Write-Host "     studio-addin: manifest replaces for a 10-module pull: $renames"
    Assert ($r.downloaded -eq 10 -and $renames -ge 1 -and $renames -le 2) "10 modules, manifest written $renames times: $($r | ConvertTo-Json -Depth 4 -Compress)"
    $manyManifest = Join-Path $wf 'oml-studio.json'
    # (a) a reader holds the manifest for 1.5 s while a pull of changed modules runs: waited out, every module recorded.
    foreach ($m in $many) { $m.Version = 2; $m.Published = 2 }; Set-State $many
    $holdReady = Join-Path $Tmp 'hold-ready'; Remove-Item -LiteralPath $holdReady -ErrorAction SilentlyContinue
    $holder = Start-Job { param($file, $ready) $h = [IO.File]::Open($file, 'Open', 'Read', 'Read'); Set-Content $ready 'x'; Start-Sleep -Milliseconds 1500; $h.Dispose() } -ArgumentList $manyManifest, $holdReady
    try {
        for ($i = 0; $i -lt 100 -and -not (Test-Path -LiteralPath $holdReady); $i++) { Start-Sleep -Milliseconds 100 }
        Assert (Test-Path -LiteralPath $holdReady) 'the reader job did not start'
        $r = Studio @('pull', '--all', '--out', $wf)
    } finally { Wait-Job $holder -Timeout 10 | Out-Null; Remove-Job $holder -Force }
    $doc = Get-Content -LiteralPath $manyManifest -Raw | ConvertFrom-Json -AsHashtable
    Assert ($r.downloaded -eq 10 -and $doc.modules.Count -eq 10 -and $doc.modules['k-many3'].version -eq 2) "a reader held oml-studio.json open (released): $($r | ConvertTo-Json -Depth 4 -Compress)"
    # (b) a handle held for the whole run: the files are in place, the manifest problem is reported, exit 1.
    foreach ($m in $many) { $m.Version = 3; $m.Published = 3 }; Set-State $many
    $hold = [IO.File]::Open($manyManifest, 'Open', 'Read', 'Read')
    try { $r = Studio @('pull', '--all', '--out', $wf) 1 } finally { $hold.Dispose() }
    Assert ($r.downloaded -eq 10 -and $r.manifestProblem -match 'Could not write' -and $r.manifestProblem -match 'oml-studio\.json' -and $r.manifestProblem -match 'Close the program that holds' -and $r.manifestProblem -match 'used by another process|being used|denied' -and $r.note -match 'continues where it stopped') "a handle held for the whole run: $($r | ConvertTo-Json -Depth 4 -Compress)"
    Assert ((Get-Content -LiteralPath (Join-Path $wf 'Many/Many3.oml') -Raw) -match 'version 3' -and @(Get-ChildItem -LiteralPath $wf -Force | Where-Object Name -like 'oml-studio.json.tmp*').Count -eq 0) 'every downloaded file is in place and no temp file is left'
    # The same pull again records them: the files hold the pulled bytes but the manifest says version 2 (the files are not the ones it knows), so they are adopted.
    $r = Studio @('pull', '--all', '--out', $wf)
    $doc = Get-Content -LiteralPath $manyManifest -Raw | ConvertFrom-Json -AsHashtable
    Assert ($doc.modules['k-many3'].version -eq 3 -and $r.manifestProblem -eq $null) "the manifest is written once the handle is gone: $($r | ConvertTo-Json -Depth 4 -Compress)"
    # (c) adopt: the manifest is gone, a file with the pulled bytes is in the way (adopted), one with other bytes is kept (skipped).
    $adopt = Join-Path $Tmp 'adopt'
    $r = Studio @('pull', '--all', '--out', $adopt)
    Remove-Item -LiteralPath (Join-Path $adopt 'oml-studio.json')
    Set-Content -LiteralPath (Join-Path $adopt 'Many/Many2.oml') -Value 'my own edit'
    Set-Content -LiteralPath (Join-Path $adopt 'oml-studio.json.tmp') -Value 'stale'   # (d) an old temp file
    $r = Studio @('pull', '--all', '--out', $adopt) 1
    $doc = Get-Content -LiteralPath (Join-Path $adopt 'oml-studio.json') -Raw | ConvertFrom-Json -AsHashtable
    Assert ($r.downloaded -eq 0 -and $r.unchanged -eq 9 -and @($r.adopted).Count -eq 9 -and @($r.skipped).Count -eq 1 -and $r.skipped[0].name -eq 'Many2' -and $r.skipped[0].reason -match 'oml did not pull it' -and $doc.modules.Count -eq 9 -and -not $doc.modules.ContainsKey('k-many2') -and (Get-Content -LiteralPath (Join-Path $adopt 'Many/Many2.oml') -Raw).Trim() -eq 'my own edit') "adopt and skip: $($r | ConvertTo-Json -Depth 4 -Compress)"
    Assert (-not (Test-Path -LiteralPath (Join-Path $adopt 'oml-studio.json.tmp'))) 'the stale oml-studio.json.tmp is removed'
    Set-State $mods
    Write-Host 'ok   studio-addin: the manifest is written once per pull and waits out a reader; a handle held for good fails only the manifest (exit 1, reason named, files kept); identical files are adopted, others skipped; a stale .tmp is removed'

    # 10. commands.studio off in the project profile: refused before any call.
    $project = Join-Path $Tmp 'project'
    Set-TestConfig $project @{ 'commands.studio' = $false }   # warm and the usage log off as in every test project
    Set-Location $project
    $r = Studio @('modules') 2
    Assert ($r.setting -eq 'commands.studio' -and $r.error -match 'commands.studio is off') "commands.studio off: $($r | ConvertTo-Json -Compress)"
    Set-Location $Tmp
    Write-Host 'ok   studio-addin: commands.studio off refuses the oml studio commands'

    # 12. OutSystems applications (src/Data/platform-apps.json): pull --all leaves them out (skipped, with the reason,
    #     exit 0), --app names one and pulls it, marked protected in the manifest and the applications file; pull <Module>
    #     of one says so; an apply in place on the pulled file is refused. Independent Modules is the user's: pulled,
    #     also when oml studio flags it.
    $guarded = @($mods) + @(
        [ordered]@{ Name = 'OutSystemsUI'; Key = '8be17f2a-431c-4958-b894-c77b988a7271'; App = 'OutSystems UI'; AppKey = '992ce6c4-c3c4-4021-930a-ecd2a103cead'; Version = 2; Published = 2; Fixture = '' },
        [ordered]@{ Name = 'VendorCore'; Key = 'k-vendor'; App = 'Vendor Kit'; AppFlag = 'IsSystemApplication'; Version = 1; Published = 1; Fixture = '' },
        [ordered]@{ Name = 'MyLoose'; Key = 'k-loose'; App = 'Independent Modules'; AppKey = '00000000-0000-0000-0000-006f74686572'; AppFlag = 'IsSystemApplication'; Version = 1; Published = 1; Fixture = '' })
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
    # Extensions come out of the application package as .xif; a module never published is skipped with no problem (exit 0).
    Set-State (@($mods) + @([ordered]@{ Name = 'ExtLib'; Key = 'k-ext'; App = 'Orders'; Kind = 'Extension'; Version = 1; Published = 1; Fixture = '' },
                           [ordered]@{ Name = 'Draft'; Key = 'k-draft'; App = 'Orders'; Version = 1; Published = 0; Fixture = '' }))
    $r = Studio @('pull', '--app', 'Orders', '--out', (Join-Path $Tmp 'noml'))
    $why = @{}; foreach ($x in @($r.skipped)) { $why[$x.name] = $x.reason }
    Assert ($r.downloaded -ge 2 -and (Test-Path -LiteralPath (Join-Path $Tmp 'noml/Orders/ExtLib.xif')) -and @($r.skipped).Count -eq 1 -and $null -eq $r.failed -and $why['Draft'] -match 'no published version') "nothing to pull: $($r | ConvertTo-Json -Depth 5 -Compress)"
    Set-State $mods
    Write-Host 'ok   studio-addin: OutSystems applications: --all skips them (exit 0), --app and pull <Module> pull them marked protected, apply in place refuses; Independent Modules pulled'

    # 12b. project.prefix: pull --all pulls only the applications whose name starts with it (not case sensitive, a comma list);
    #      --all --no-prefix pulls every one; --app is never filtered; the modules of the other applications are not "notListed";
    #      a prefix nothing matches exits 1 with the fix; unset is the old behaviour; oml studio apps marks the project's ones.
    $pfx = @(
        [ordered]@{ Name = 'CibCore'; Key = 'k-cib-a'; App = 'CIB_A'; Version = 1; Published = 1; Fixture = '' },
        [ordered]@{ Name = 'CibWeb'; Key = 'k-cib-b'; App = 'cib_B'; Version = 1; Published = 1; Fixture = '' },
        [ordered]@{ Name = 'OtherMod'; Key = 'k-other'; App = 'Other'; Version = 1; Published = 1; Fixture = '' })
    Set-State $pfx
    $pfxProject = Join-Path $Tmp 'prefix-project'
    Set-TestConfig $pfxProject @{ 'output.format' = 'json' }
    # (c) unset: today's behaviour, no prefix fields.
    $all3 = Join-Path $Tmp 'pfx-all'
    $r = Studio @('pull', '--all', '--out', $all3)
    Assert ($r.modules -eq 3 -and $r.downloaded -eq 3 -and $null -eq $r.prefix -and $null -eq $r.applicationsSkippedByPrefix -and $null -eq $r.note) "prefix unset: pull --all as before: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $o = & $Oml config set project.prefix CIB --dir $pfxProject 2> $stderr
    Assert ($LASTEXITCODE -eq 0 -and (($o -join "`n") | ConvertFrom-Json).value -eq 'CIB') "config set project.prefix CIB: $o"
    Set-Location $pfxProject
    # (a) prefix CIB: only the CIB applications, the prefix fields, Other not notListed (its module is in the manifest of $all3).
    $r = Studio @('pull', '--all', '--out', $all3)
    Assert ($r.modules -eq 2 -and $r.downloaded -eq 0 -and $r.unchanged -eq 2 -and $r.prefix -eq 'CIB' -and $r.applicationsSkippedByPrefix -eq 1 -and $r.note -match '--all --no-prefix pulls every application$' -and $null -eq $r.notListed) "prefix CIB: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $only = Join-Path $Tmp 'pfx-only'
    $r = Studio @('pull', '--all', '--out', $only)
    Assert ($r.modules -eq 2 -and $r.downloaded -eq 2 -and (($r.applications.name | Sort-Object) -join ',') -eq 'CIB_A,cib_B' -and (Test-Path -LiteralPath (Join-Path $only 'CIB_A/CibCore.oml')) -and -not (Test-Path -LiteralPath (Join-Path $only 'Other'))) "prefix CIB pulls only the CIB applications: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('apps')
    $rows = @{}; foreach ($x in @($r.applications)) { $rows[$x.name] = $x.project }
    Assert ($rows['CIB_A'] -eq $true -and $rows['cib_B'] -eq $true -and $null -eq $rows['Other']) "studio apps marks the project's applications: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # (b) --no-prefix: every application.
    $r = Studio @('pull', '--all', '--no-prefix', '--out', (Join-Path $Tmp 'pfx-no'))
    Assert ($r.modules -eq 3 -and $r.downloaded -eq 3 -and $null -eq $r.prefix) "--all --no-prefix pulls all three: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $r = Studio @('pull', '--no-prefix', '--app', 'Other', '--out', (Join-Path $Tmp 'pfx-bad')) 2
    Assert ($r.error -match '--no-prefix goes with --all') "--no-prefix needs --all: $($r | ConvertTo-Json -Compress)"
    # (e) --app is never filtered.
    $r = Studio @('pull', '--app', 'Other', '--out', (Join-Path $Tmp 'pfx-app'))
    Assert ($r.modules -eq 1 -and $r.downloaded -eq 1 -and $r.applications[0].name -eq 'Other' -and $null -eq $r.prefix) "--app Other with the prefix set: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # A comma list, not case sensitive.
    $o = & $Oml config set project.prefix "cbs, other" --dir $pfxProject 2> $stderr
    $r = Studio @('pull', '--all', '--out', (Join-Path $Tmp 'pfx-list'))
    Assert ($r.modules -eq 1 -and $r.prefix -eq 'cbs,other' -and $r.applicationsSkippedByPrefix -eq 2) "prefix list: $($r | ConvertTo-Json -Depth 5 -Compress)"
    # (d) a prefix nothing matches: exit 1 with the fix, nothing pulled.
    $o = & $Oml config set project.prefix ZZZ --dir $pfxProject 2> $stderr
    $noMatch = Join-Path $Tmp 'pfx-none'
    $r = Studio @('pull', '--all', '--out', $noMatch) 1
    Assert ($r.error -match 'No application starts with the project prefix ZZZ' -and $r.error -match 'CIB_A' -and $r.error -match 'oml config set project.prefix <prefix>' -and $r.error -match '--all --no-prefix' -and -not (Test-Path -LiteralPath $noMatch)) "no match: $($r | ConvertTo-Json -Compress)"
    # (f) the setting refuses an empty value and an empty entry, with the fix.
    foreach ($bad in @('', '  ', 'CIB,,CBS')) {
        $o = & $Oml config set project.prefix $bad --dir $pfxProject 2> $stderr
        Assert ($LASTEXITCODE -eq 2 -and ($o -join "`n") -match 'project.prefix' -and ($o -join "`n") -match 'prefix|empty entry') "config set project.prefix '$bad' is refused: $o"
    }
    $o = & $Oml config --dir $pfxProject 2> $stderr
    Assert (($o -join "`n") -match 'Project prefix: ZZZ') "the profile names the prefix: $o"
    Set-Location $Tmp
    Set-State $mods
    Write-Host 'ok   studio-addin: project.prefix: --all pulls only the matching applications (prefix fields, other modules not notListed), --no-prefix all, --app never filtered, no match exits 1 with the fix, empty refused, apps marks them'

    # 11. The applications file reaches oml map build: modules grouped by application (this part loads modules).
    $pulled = Join-Path $Tmp 'map-pull'
    $mods = @($mods | Where-Object { $_.Fixture }); $mods[1].App = 'Shop: Main*.'; Set-State $mods
    $r = Studio @('pull', '--all', '--out', $pulled)
    Assert ($r.downloaded -eq 3) "pull for the map: $($r | ConvertTo-Json -Depth 5 -Compress)"
    $out = & $Oml map build addin-check --in $pulled 2> $stderr
    Assert ($LASTEXITCODE -eq 0) "map build: $out $(Get-Content $stderr -Raw)"
    $b = $out | ConvertFrom-Json
    Assert ($b.read -eq 3) "map build read: $out"
    $o = (& $Oml map overview --project addin-check) | ConvertFrom-Json
    $groups = @{}; foreach ($a in $o.applications) { $groups[$a.application] = @($a.modules | ForEach-Object { if ($_ -is [string]) { $_ } else { $_.name } }) -join ',' }
    Assert ($groups['Orders'] -eq 'Reg' -and $groups['Shop: Main*.'] -eq 'RegSvc' -and $groups['(no application)'] -eq 'RegWeb') "map overview by application: $($o.applications | ConvertTo-Json -Depth 5 -Compress)"
    # A module that moves: the next build reads that file again, in its new application.
    $mods[1].App = 'Orders'; Set-State $mods
    Studio @('pull', '--all', '--out', $pulled) | Out-Null
    $b = (& $Oml map build addin-check --in $pulled 2> $stderr) | ConvertFrom-Json
    $o = (& $Oml map overview --project addin-check) | ConvertFrom-Json
    $groups = @{}; foreach ($a in $o.applications) { $groups[$a.application] = @($a.modules | ForEach-Object { if ($_ -is [string]) { $_ } else { $_.name } }) -join ',' }
    Assert ($b.read -eq 1 -and $b.reused -eq 2 -and $groups['Orders'] -eq 'Reg,RegSvc' -and -not $groups.ContainsKey('Shop: Main*.')) "map after a move: read $($b.read), reused $($b.reused), $($o.applications | ConvertTo-Json -Depth 5 -Compress)"
    Write-Host 'ok   studio-addin: oml map build takes the application from the applications file; a move is read again'

    # 13. oml studio start with a fake ServiceStudio.exe (studio/tests/fake-host, a process named ServiceStudio): oml's part
    #     loads into it through the startup hook and serves on the data folder's port; a second start finds it running;
    #     no user or machine variable is set. Then oml studio setup and --remove in a temp Start menu.
    $hooksBefore = [Environment]::GetEnvironmentVariable('DOTNET_STARTUP_HOOKS', 'User')
    # oml finds the fake where it finds the real one: under Program Files (Program Files is a scratch folder here).
    $fakePf = Join-Path $Tmp 'fake-program-files'
    $fake = Join-Path $fakePf 'OutSystems\Service Studio 11\Service Studio'
    $noPf = Join-Path $Tmp 'no-program-files'; New-Item -ItemType Directory -Force $noPf | Out-Null
    Set-ProgramFilesRoot $noPf
    $r = Studio @('start') 2
    Assert ($r.error -match 'does not start Service Studio without a person') "start without a person: $($r.error)"
    $env:CLAUDECODE = '1'   # --ask in an agent's session is no person
    $r = Studio @('start', '--ask') 2
    Assert ($r.error -match 'does not start Service Studio without a person' -and $r.error -notmatch '--ask') "start with --ask and an agent variable: $($r.error)"
    # --ask without an agent variable is no person either (StudioLaunch: an agent can add it): refused, nothing starts.
    foreach ($name in $agentNames) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
    $r = Studio @('start', '--ask') 2
    Assert ($r.error -match 'does not start Service Studio without a person') "start with --ask and no agent variable: $($r.error)"
    # A person: oml studio start in a console of its own (a hidden window: stdin and stdout not redirected), no agent or CI
    # variable. Its output stays in that window, so the exit code and the error come from its usage log line, and the start's
    # effects are checked directly. The fake host's start counts in the launch record of this test's own temp folder (a stand-in host
    # never counts in the machine's record: StudioLaunch.IsFakeHost):
    # the record is saved and cleared here and put back at the end (lib.ps1; regress runs this unit and studio-check one at a time, group launch).
    $launchRecord = Save-LaunchRecord
    $realLaunchBefore = @(Get-RealLaunchState)   # the machine's own record, permit and permit log: the fake host's start must not reach them
    function Console-Studio([string[]]$a) {
        # $consoleDir's config says usage.log on and json output; the log is this unit's $env:LOCALAPPDATA\oml-cli\usage.jsonl (emptied before each start).
        $log = Join-Path $env:LOCALAPPDATA 'oml-cli\usage.jsonl'
        Remove-Item -LiteralPath $log, "$log.1" -Force -ErrorAction SilentlyContinue
        $p = Start-Process -FilePath $Oml -ArgumentList (@('studio') + $a | ForEach-Object { "`"$_`"" }) -WindowStyle Hidden -PassThru -WorkingDirectory $consoleDir
        $null = $p.Handle
        if (-not $p.WaitForExit(90000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; throw "studio-addin: a console oml studio $($a -join ' ') did not end in 90 s" }
        $line = if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log | Select-Object -Last 1 | ConvertFrom-Json } else { $null }
        [pscustomobject]@{ Exit = $p.ExitCode; Error = "$($line.error)" }
    }
    function Fake-Studios { @(Get-Process -Name ServiceStudio -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($fake, [StringComparison]::OrdinalIgnoreCase) }) }
    $r = Console-Studio @('start')
    Assert ($r.Exit -eq 2 -and $r.Error -match 'no ServiceStudio.exe in') "start without Service Studio: exit $($r.Exit), $($r.Error)"
    Set-ProgramFilesEnv $saved   # the build runs with the real Program Files
    & dotnet build (Join-Path $PSScriptRoot '..\studio\tests\fake-host\FakeHost.csproj') -c Release -f net10.0 --nologo -v q -o $fake 2>&1 | Out-Null
    Assert (Test-Path -LiteralPath (Join-Path $fake 'ServiceStudio.exe')) 'the fake Service Studio builds'
    Set-ProgramFilesRoot $fakePf
    $startRoot = Join-Path $Tmp 'start-home'; $startHome = Get-StudioFolder $startRoot
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $probe.Start(); $freePort = $probe.LocalEndpoint.Port; $probe.Stop()
    Set-StudioHome $startRoot $null $freePort
    $r = Console-Studio @('start')
    $fakePid = @(Fake-Studios | ForEach-Object { $_.Id })
    try {
        $addin = Join-Path $startHome "bin\$omlVersion"
        Assert ($r.Exit -eq 0 -and $fakePid.Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $addin 'ServiceStudioBridge.Hook.dll'))) "start: exit $($r.Exit), $($r.Error), fake Service Studio processes $($fakePid.Count)"
        Assert (@(Get-LaunchRecordLines).Count -eq 1) "the fake host's start counts once in the record of this test's own temp folder: $(Get-LaunchRecordLines)"
        Assert-RealLaunchUnchanged $realLaunchBefore 'the fake host start'
        $deadline = (Get-Date).AddSeconds(30)
        while (-not (Test-Path -LiteralPath (Join-Path $startHome 'token')) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
        $r = Studio @('apps') 2
        Assert ($r.error -match 'runs with oml studio, but it is not signed in') "the add-on answers inside the fake Service Studio: $($r | ConvertTo-Json -Compress)"
        Assert ((Get-Content -LiteralPath (Join-Path $startHome 'studio.log') -Raw) -match "Starting $omlVersion") 'studio.log in the data folder names the version'
        $r = Console-Studio @('start')
        Assert ($r.Exit -eq 0 -and @(Fake-Studios).Count -eq 1) "start while it runs with oml studio: exit $($r.Exit), $($r.Error), fake Service Studio processes $(@(Fake-Studios).Count)"
        # Finding it running starts nothing, so it is no start in the launch record (rule 3 counts starts only).
        Assert (@(Get-LaunchRecordLines).Count -eq 1) "start while it runs counted in the launch record: $(Get-LaunchRecordLines)"
    } finally { if ($fakePid) { Stop-Process -Id $fakePid -Force -ErrorAction SilentlyContinue } }
    Assert ([Environment]::GetEnvironmentVariable('DOTNET_STARTUP_HOOKS', 'User') -eq $hooksBefore) 'start sets no user variable'

    # 13b. The add-on's own code on stand-ins of Service Studio 11.55.99's types (studio/tests/fake-host/SelfTest.cs, run in
    #      the fake ServiceStudio with the hook oml studio start installed; its own data folder and port): api and changes ask
    #      the provider, not the ServiceCenter services whose members only throw NotImplementedException; the canary checks
    #      the members called, in the class they reach only (the connection's provider, else by name), and reports a stub; an
    #      unknown element's step suits uses (the entity) and getElementConsumers (part); the checker's syntaxError {lineNumber, column, message} is read (-1 is none)
    #      and the answer names the ECMAScript edition; a module the environment lacks is "No module named", not "isn't open".
    $selfRoot = Join-Path $Tmp 'selftest-home'; $selfHome = Get-StudioFolder $selfRoot
    $probe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $probe.Start(); $selfPort = $probe.LocalEndpoint.Port; $probe.Stop()
    New-Item -ItemType Directory -Force $selfHome | Out-Null
    Set-Content -LiteralPath (Join-Path $selfHome 'config.json') -Value "{`"port`": $selfPort}"
    $selfOut = Join-Path $Tmp 'selftest.txt'
    $psi = [Diagnostics.ProcessStartInfo]::new((Join-Path $fake 'ServiceStudio.exe'))
    $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
    $psi.Environment['DOTNET_STARTUP_HOOKS'] = (Join-Path $addin 'ServiceStudioBridge.Hook.dll')
    $psi.Environment['LOCALAPPDATA'] = $selfRoot   # the add-on's home is <root>\oml-cli\studio
    $psi.Environment['FAKE_HOST_SELFTEST'] = $selfOut
    $self = [Diagnostics.Process]::Start($psi)
    if (-not $self.WaitForExit(60000)) { Stop-Process -Id $self.Id -Force -ErrorAction SilentlyContinue; throw 'studio-addin: the add-on self-test did not finish within 60 s' }
    $lines = @(if (Test-Path -LiteralPath $selfOut) { Get-Content -LiteralPath $selfOut })
    $failedChecks = @($lines | Where-Object { $_ -like 'FAIL*' })
    Assert ($self.ExitCode -eq 0 -and $lines.Count -ge 30 -and $failedChecks.Count -eq 0) "the add-on's self-test (exit $($self.ExitCode)):`n$($lines -join "`n")"
    Write-Host "ok   studio-addin: the add-on's own code on stand-ins ($($lines.Count) checks: api and changes ask the provider, the canary reports stubs in the class the calls reach, an unknown element's step, the checker's position, a module that does not exist)"
    $env:APPDATA = Join-Path $Tmp 'appdata-menu'   # an empty Start menu of its own
    $menu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'
    $r = Studio @('setup')
    $link = Join-Path $menu 'Service Studio (oml).lnk'
    Assert ($r.created -and $r.shortcut -eq $link -and (Test-Path -LiteralPath $link)) "setup: $($r | ConvertTo-Json -Compress)"
    $lnk = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
    Assert ($lnk.TargetPath -eq $Oml -and $lnk.Arguments -eq 'studio start' -and $lnk.IconLocation -like "*ServiceStudio.exe,0") "the shortcut runs oml studio start: $($lnk.TargetPath) $($lnk.Arguments) $($lnk.IconLocation)"
    $r = Studio @('setup', '--remove')
    Assert ($r.removed -and -not (Test-Path -LiteralPath $link)) "setup --remove: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('setup', '--remove')
    Assert ($r.removed -eq $false) "setup --remove again: $($r | ConvertTo-Json -Compress)"
    Write-Host 'ok   studio-addin: oml studio start loads oml studio into a (fake) Service Studio, finds it running, sets no user variable; setup and --remove'
} finally {
    Set-Location $cwd
    if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    foreach ($name in $agentNames) { [Environment]::SetEnvironmentVariable($name, $agentSaved[$name]) }
    $env:LOCALAPPDATA = $savedLocalAppData; $env:APPDATA = $savedAppData
    Restore-LaunchRecord $launchRecord
    Remove-TestWorkFolder $Tmp
}
