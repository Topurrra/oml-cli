# oml studio status (the update canary), uses (references and uses in one answer) and layout (positions of an open
# module's flow nodes and comments), against the local mock of oml studio (tests/studio-addin-mock.ps1), never a real
# Service Studio. Checks the canary (first check, an unchanged build, an update that switches a tool off, oml studio not
# running: what oml saw last, the oml doctor warning), uses with both halves (a map of two modules from oml map build, so
# this part loads modules and needs Service Studio's libraries), with the map half alone (oml studio not running), with the
# consumer half alone (no map), an extension element, an ambiguous name, --no-count, an unused element; and layout.
# Throws on the first failure.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Fixtures = [IO.Path]::GetFullPath($Tmp)
$Tmp = New-TestFolder $Tmp 'studio-refs'
$savedLocalAppData = $env:LOCALAPPDATA
# oml's state is %LOCALAPPDATA%\oml-cli (studio\ with the token and config.json, studio-canary.json, maps\): a scenario that needs
# another studio home or other maps switches LOCALAPPDATA to another scratch root; $mainRoot is the one with the map 'crm' and the canary.
$mainRoot = Join-Path $Tmp 'la'
$job = $null
$cwd = Get-Location
$problems = Join-Path $Tmp 'mock-problems.txt'
$stderr = Join-Path $Tmp 'stderr.txt'
function Assert($Condition, $Message) { if (!$Condition) { throw "studio-refs: $Message" } }
function Studio([string[]]$Arguments, [int]$Exit = 0) {
    $output = & $Oml studio @Arguments 2> $stderr
    $code = $LASTEXITCODE
    $text = $output -join "`n"
    if (Test-Path -LiteralPath $problems) { throw "studio-refs: the mock saw a wrong request: $(Get-Content -LiteralPath $problems -Raw)" }
    Assert ($code -eq $Exit) "expected exit $Exit, got $code for studio $($Arguments -join ' '): $text"
    return ($text | ConvertFrom-Json)
}
# Makes <Root>\oml-cli\studio hold exactly this token and port (none: the file is removed) and points LOCALAPPDATA at <Root>.
function Set-StudioHome([string]$Root, [string]$Token, [int]$Port) {
    $Folder = Join-Path $Root 'oml-cli\studio'
    New-Item -ItemType Directory -Force $Folder | Out-Null
    if ($Token) { Set-Content -LiteralPath (Join-Path $Folder 'token') -Value $Token -NoNewline } else { Remove-Item -LiteralPath (Join-Path $Folder 'token') -Force -ErrorAction SilentlyContinue }
    if ($Port) { Set-Content -LiteralPath (Join-Path $Folder 'config.json') -Value "{`"port`": $Port}" } else { Remove-Item -LiteralPath (Join-Path $Folder 'config.json') -Force -ErrorAction SilentlyContinue }
    $env:LOCALAPPDATA = $Root
}
function Get-MapsDir { Join-Path $env:LOCALAPPDATA 'oml-cli\maps' }
try {
    $env:LOCALAPPDATA = $mainRoot   # the canary record and the maps are in its oml-cli folder

    # The map of two modules: CrmIS (public wrappers GetClientInfo and GetCredits) and CrmCore, which calls them.
    $in = Join-Path $Tmp 'in'; New-Item -ItemType Directory $in | Out-Null
    $work = Join-Path $Tmp 'project'; New-Item -ItemType Directory $work | Out-Null
    # Service Studio's own MCP server (oml doctor and bare oml studio ask it) is outsystems.mcpServer of the project config of
    # the folder oml runs in: nothing listens there. Warm and the usage log are off (Set-TestConfig).
    Set-TestConfig $work @{ 'outsystems.mcpServer' = 'http://127.0.0.1:9/mcp' }
    function Json { param([Parameter(ValueFromRemainingArguments)]$a) $out = & $Oml @a; ($out -join "`n") | ConvertFrom-Json }
    & $Oml new (Join-Path $Tmp 'is-blank.oml') --name CrmIS --kind CrossDevice | Out-Null
    # CrmIS also has the actions the uses below ask about with nothing calling them (OldHelper, Idle, Unsearched): the
    # map's copy of a producer must hold an element for its own uses to be known. AddedLater is not in it (a copy older
    # than the action).
    $isSpec = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'map-is.json') -Raw | ConvertFrom-Json
    foreach ($n in 'OldHelper', 'Idle', 'Unsearched') {
        $isSpec.serverActions += [pscustomobject]@{ name = $n; public = $true; outputs = @([ordered]@{ name = 'Done'; type = 'Boolean' }); flow = @([ordered]@{ kind = 'assign'; name = 'Mark'; assign = [ordered]@{ Done = 'True' } }) }
    }
    # Private actions (not public, so Service Studio's consumer search cannot find them): PrivateIdle nothing calls, PrivateUsed
    # CallsPrivate calls inside CrmIS.
    foreach ($n in 'PrivateIdle', 'PrivateUsed') {
        $isSpec.serverActions += [pscustomobject]@{ name = $n; outputs = @([ordered]@{ name = 'Done'; type = 'Boolean' }); flow = @([ordered]@{ kind = 'assign'; name = 'Mark'; assign = [ordered]@{ Done = 'True' } }) }
    }
    $isSpec.serverActions += [pscustomobject]@{ name = 'CallsPrivate'; flow = @([ordered]@{ kind = 'execute'; name = 'Run'; action = 'PrivateUsed' }) }
    # PrivateRow: a structure that is not public (Service Studio's consumer search cannot find it; the map does not track a structure's uses).
    $isSpec.structures += [pscustomobject]@{ name = 'PrivateRow'; attributes = @([ordered]@{ name = 'Id' }) }
    $isFile = Join-Path $Tmp 'map-is.json'
    $isSpec | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $isFile
    $r = Json apply (Join-Path $Tmp 'is-blank.oml') $isFile (Join-Path $in 'CrmIS.oml')
    Assert $r.saved "fixture CrmIS: $($r | ConvertTo-Json -Compress -Depth 5)"
    $core = Join-Path $Tmp 'map-core.json'
    (Get-Content (Join-Path $PSScriptRoot 'map-core.json') -Raw).Replace('{{PRODUCER}}', (Join-Path $in 'CrmIS.oml').Replace('\', '\\')) | Set-Content $core
    & $Oml new (Join-Path $Tmp 'core-blank.oml') --name CrmCore --kind CrossDevice | Out-Null
    $r = Json apply (Join-Path $Tmp 'core-blank.oml') $core (Join-Path $in 'CrmCore.oml')
    Assert $r.saved "fixture CrmCore: $($r | ConvertTo-Json -Compress -Depth 5)"
    # The manifest oml studio pull --app writes: the version of each copy (3), which uses compares with the environment's latest.
    $manifest = Join-Path $in 'oml-studio.json'
    $entries = [ordered]@{}
    foreach ($n in 'CrmIS', 'CrmCore') {
        $entries["k-$n"] = [ordered]@{ name = $n; key = "k-$n"; application = 'Crm'; file = "$n.oml"; mode = 'published'; version = 3
            sha256 = (Get-FileHash -LiteralPath (Join-Path $in "$n.oml") -Algorithm SHA256).Hash.ToLowerInvariant() }
    }
    Set-Content -LiteralPath $manifest -Value ([ordered]@{ schema = 1; environment = 'mock-env.example.com'; applications = [ordered]@{ Crm = '.' }; modules = $entries } | ConvertTo-Json -Depth 5)

    # The mock, with the environment in its state file: a module, the elements uses asks about, the build and its probe.
    $readyFile = Join-Path $Tmp 'mock-ready'
    $state = Join-Path $Tmp 'mock-state.json'
    $downloads = Join-Path $Tmp 'downloads.txt'
    $token = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    $module = [ordered]@{ Name = 'Reg'; Key = 'k-reg'; App = 'Orders'; Version = 1; Published = 1; Fixture = '' }
    $elements = @(
        [ordered]@{ Name = 'GetClientInfo'; Producer = 'CrmIS'; Consumers = @([ordered]@{ Name = 'CrmCore'; App = 'Crm'; Usages = 2 }) },
        [ordered]@{ Name = 'OldHelper'; Producer = 'CrmIS'; Consumers = @() },
        [ordered]@{ Name = 'Idle'; Producer = 'CrmIS'; Consumers = @([ordered]@{ Name = 'CrmCore'; App = 'Crm'; Usages = 0 }) },
        [ordered]@{ Name = 'Unsearched'; Producer = 'CrmIS'; Consumers = @([ordered]@{ Name = 'CrmCore'; App = 'Crm'; Usages = 0 }); Unchecked = @('CrmCore') },
        [ordered]@{ Name = 'ExtElement'; Producer = 'ExtLib'; Extension = $true; Consumers = @() },
        [ordered]@{ Name = 'Twin'; Producer = 'CrmIS'; Consumers = @() },
        [ordered]@{ Name = 'Twin'; Producer = 'CrmCore'; Consumers = @() },
        # GetCredits: CrmCore calls CrmIS's, and another producer has one of the same name (an ambiguous name with calls in the map).
        [ordered]@{ Name = 'GetCredits'; Producer = 'CrmIS'; Consumers = @([ordered]@{ Name = 'CrmCore'; App = 'Crm'; Usages = 1 }) },
        [ordered]@{ Name = 'GetCredits'; Producer = 'OtherLib'; Consumers = @() },
        # ClientInfo is a structure in the map (CrmIS); Banner is asked about as a WebBlock: kinds whose uses the map does not record.
        [ordered]@{ Name = 'ClientInfo'; Producer = 'CrmIS'; Consumers = @() },
        [ordered]@{ Name = 'Banner'; Producer = 'CrmIS'; Kind = 'WebBlock'; Consumers = @() },
        # SetActive's producer is not in the map at all.
        [ordered]@{ Name = 'SetActive'; Producer = 'SampleCS'; Consumers = @() },
        # Badge: a public client function CrmCore uses only in a screen's Expression widget, outside every flow.
        [ordered]@{ Name = 'Badge'; Producer = 'CrmCore'; Kind = 'ClientAction'; Consumers = @() },
        # AddedLater: an action of CrmIS that the map's (older) copy of CrmIS does not have.
        [ordered]@{ Name = 'AddedLater'; Producer = 'CrmIS'; Consumers = @() })
    # A module that exists but is not open (layout asks for it to be opened; a module that does not exist is not).
    $closed = [ordered]@{ Name = 'Closed'; Key = 'k-closed'; App = 'Orders'; Version = 1; Published = 1; Fixture = '' }
    # The map's two modules in the environment, latest version 3 (the map's copies are version 3: current).
    $crmIs = [ordered]@{ Name = 'CrmIS'; Key = 'k-CrmIS'; App = 'Crm'; Version = 3; Published = 3; Fixture = '' }
    $crmCore = [ordered]@{ Name = 'CrmCore'; Key = 'k-CrmCore'; App = 'Crm'; Version = 3; Published = 3; Fixture = '' }
    function Set-State($Build, $Capabilities) {
        $o = [ordered]@{ modules = @($module, $closed, $crmIs, $crmCore); elements = $elements; studioVersion = $Build }
        if ($Capabilities) { $o.capabilities = $Capabilities }
        Set-Content -LiteralPath $state -Value ($o | ConvertTo-Json -Depth 6)
    }
    Set-State '11.55.98.65437' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'ok'; AddDependency = 'ok, through the fallback routine (the public route changed in this build: mock)'; Upload = 'ok' })
    $omlVersion = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $started = Start-OnFreePorts 'mock oml studio' -Count 3 -Start { param($port)
        Remove-Item -LiteralPath $readyFile -ErrorAction SilentlyContinue
        Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-addin-mock.ps1') -ArgumentList $port, $token, $readyFile, $problems, $state, $Fixtures, $downloads, $omlVersion
    } -Ready { Test-Path -LiteralPath $readyFile }
    $port = $started.Port; $job = $started.Handle
    Set-StudioHome $mainRoot $token $port

    Push-Location $work
    try {
        $b = Json map build crm --in $in
        Assert ($LASTEXITCODE -eq 0 -and $b.read -eq 2) "map build: $($b | ConvertTo-Json -Compress)"
    } finally { Pop-Location }
    Set-Location $work

    # 1. status: the first check records the build; a degraded group is reported, nothing is off.
    $r = Studio @('status')
    $c = $r.canary
    Assert ($r.ready -and $c.firstCheck -and $c.ok -and -not $c.changed -and $c.serviceStudio -eq '11.55.98.65437' -and @($c.toolsOff).Count -eq 0) "first check: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Assert ($c.degraded[0].group -eq 'AddDependency' -and $c.capabilities.OpenModule -eq 'ok' -and $c.summary -match 'First check') "first check detail: $($c | ConvertTo-Json -Depth 6 -Compress)"
    # The degraded group is in summary and next too (they said every tool resolves its members, and "Nothing to do.").
    Assert ($c.summary -notmatch 'resolves its members' -and $c.summary -match '1 group works with less or through a fallback: AddDependency' -and $c.next -ne 'Nothing to do.' -and $c.next -match '^Nothing blocks a tool' -and $c.next -match 'AddDependency') "a degraded group in summary and next: $($c | ConvertTo-Json -Depth 6 -Compress)"
    $record = Get-Content -LiteralPath (Join-Path $mainRoot 'oml-cli\studio-canary.json') -Raw | ConvertFrom-Json
    Assert ($record.serviceStudio -eq '11.55.98.65437' -and @($record.off).Count -eq 0) "the record is oml's local file: $($record | ConvertTo-Json -Compress)"
    $r = Studio @('status')
    Assert ($r.canary.firstCheck -ne $true -and $r.canary.changed -eq $false -and $r.canary.summary -match 'as at the last check') "unchanged build: $($r.canary | ConvertTo-Json -Depth 6 -Compress)"
    Write-Host 'ok   studio-refs: status records the build, reports a degraded group, an unchanged build says so'

    # 2. An update that switches a tool off: exit 1, the tools named with the reason, the version change and the record.
    Set-State '11.55.99.65452' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'LayoutFlows: OutSystems.Model.IFlowNode.HorizontalPosition is missing'; Upload = 'ok' })
    $r = Studio @('status') 1
    $c = $r.canary
    Assert ($c.changed -and $c.previous -eq '11.55.98.65437' -and $c.serviceStudio -eq '11.55.99.65452' -and -not $c.ok) "an update: $($c | ConvertTo-Json -Depth 6 -Compress)"
    Assert ((@($c.toolsOff) -join ',') -eq 'getFlowLayout,layoutFlows' -and $c.off[0].group -eq 'LayoutFlows' -and $c.off[0].because -match 'HorizontalPosition' -and $c.summary -match 'is 11\.55\.99\.65452 now' -and $c.next -match 'toolsOff') "tools off: $($c | ConvertTo-Json -Depth 6 -Compress)"
    $r = Studio @() 2   # bare oml studio answers as in 2.2.2: no canary (Service Studio's own server is not there: exit 2)
    Assert ($null -eq $r.omlStudio.canary -and $r.omlStudio.ready) "bare oml studio carries no canary: $($r.omlStudio | ConvertTo-Json -Depth 6 -Compress)"
    # oml doctor warns from the record alone (the first Service Studio check of this machine decides the rest).
    $d = (& $Oml doctor) | ConvertFrom-Json
    $w = $d.checks | Where-Object name -eq 'studioCanary'
    Assert ($w -and $w.status -eq 'warn' -and $w.detail -match 'getFlowLayout, layoutFlows' -and $w.fix -match 'oml studio status') "doctor: $($d.checks | ConvertTo-Json -Compress)"
    # oml studio not running (no token, no config.json): what oml saw last.
    Set-StudioHome $mainRoot $null 0
    $r = Studio @('status') 2
    Assert ($r.ready -eq $false -and $r.lastCheck.checked -and $r.lastCheck.serviceStudio -eq '11.55.99.65452' -and (@($r.lastCheck.toolsOff) -join ',') -eq 'getFlowLayout,layoutFlows' -and -not $r.lastCheck.ok) "not running: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Set-StudioHome $mainRoot $token $port
    # A fixed build with everything back: ok again and the doctor warning goes.
    Set-State '11.55.99.65452' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'ok'; Upload = 'ok' })
    $r = Studio @('status')
    Assert ($r.canary.ok -and $r.canary.changed -eq $false -and $r.canary.previous -eq '11.55.98.65437') "everything back: $($r.canary | ConvertTo-Json -Depth 6 -Compress)"
    $d = (& $Oml doctor) | ConvertFrom-Json
    Assert (-not ($d.checks | Where-Object name -eq 'studioCanary')) 'doctor has no canary line when nothing is off and the build is the one checked'
    Write-Host 'ok   studio-refs: an update that switches layoutFlows off (exit 1, tools and reason), bare oml studio, doctor warning, not running (last check), fixed again'

    # 3. uses with both halves: the consumers (Studio) and the flows (the map).
    $r = Studio @('uses', 'GetClientInfo', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($r.total -eq 1 -and $r.unknown -eq 0 -and $e.verdict -eq 'inUse' -and $e.safeToDelete -eq $false -and $e.studio -eq 'answered' -and $e.map -eq 'answered') "uses, both halves: $($r | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($e.referencedBy[0].module -eq 'CrmCore' -and $e.referencedBy[0].usages -eq 2 -and $e.places.studio -eq 2 -and ($e.usedIn | Where-Object module -eq 'CrmCore').calls -ge 1 -and $e.summary -match 'referenced by CrmCore') "uses, rows: $($e | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'CrmIS.GetClientInfo')   # Producer.Element names the producer
    Assert ($r.elements[0].producer -eq 'CrmIS' -and $r.elements[0].verdict -eq 'inUse') "uses Producer.Element: $($r | ConvertTo-Json -Depth 8 -Compress)"
    # Nothing references it and no flow calls it: safe, both halves said so.
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'noUsesFound' -and $e.safeToDelete -eq $true -and @($e.referencedBy).Count -eq 0 -and $e.reason -match 'No module references it') "an unused element: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # Referenced but not used: still no uses, and the reason says the references are unused dependencies.
    $r = Studio @('uses', 'Idle', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'noUsesFound' -and $e.safeToDelete -eq $true -and $e.referencedBy[0].usages -eq 0 -and $e.reason -match 'unused dependencies') "referenced, not used: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # A consumer that could not be searched: not safe, not known.
    $r = Studio @('uses', 'Unsearched', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.unchecked[0].module -eq 'CrmCore' -and $e.reason -match 'could not be searched') "an unchecked consumer: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # --no-count: references only, so a reference may still be a use; the reason does not say "No use found" while modules
    # reference it, and next says to drop --no-count, not to start Service Studio (it is running).
    $r = Studio @('uses', 'Idle', '--producer', 'CrmIS', '--no-count') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $e.studioNote -match 'Not counted' -and $e.reason -match '1 module\(s\) reference it and usages were not counted' -and $e.reason -notmatch 'No use found') "--no-count: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'without --no-count' -and $r.next -notmatch 'oml studio start' -and $r.next -notmatch 'map build') "--no-count next: $($r.next)"
    # --no-count with no reference at all: nothing to count, so the answer stands.
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS', '--no-count')
    Assert ($r.elements[0].verdict -eq 'noUsesFound' -and $r.elements[0].safeToDelete -eq $true) "--no-count, no reference: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    # An extension's element is not covered; an ambiguous name asks for the producer; several elements in one call.
    $r = Studio @('uses', 'ExtElement', '--producer', 'ExtLib') 1
    Assert ($r.elements[0].studio -eq 'notCovered' -and $r.elements[0].studioNote -match 'extension' -and $r.elements[0].verdict -eq 'unknown' -and $r.elements[0].reason -match 'extension') "an extension element: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -notmatch 'oml studio start') "an extension element's next does not start a running Service Studio: $($r.next)"
    $r = Studio @('uses', 'Twin') 1
    Assert ($r.elements[0].studio -eq 'ambiguous' -and $r.elements[0].studioNote -match 'Pass the producer' -and $r.elements[0].reason -match '--producer' -and $r.elements[0].map -eq 'ambiguous') "an ambiguous name: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    # An ambiguous name with calls in the map: the calls may be another producer's, so unknown (exit 1), never inUse.
    $r = Studio @('uses', 'GetCredits') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'ambiguous' -and $e.map -eq 'ambiguous' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $r.unknown -eq 1 -and $e.reason -match '--producer' -and ($e.usedIn | Where-Object module -eq 'CrmCore').calls -ge 1) "an ambiguous name with calls: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match '--producer' -and $r.next -notmatch 'Move or delete') "an ambiguous name's next: $($r.next)"
    $r = Studio @('uses', 'GetCredits', '--producer', 'CrmIS')
    Assert ($r.elements[0].verdict -eq 'inUse' -and $r.elements[0].map -eq 'answered') "the same name with its producer: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    # Kinds the map does not record (a structure used as a type, a block's instances): never safeToDelete, even with no
    # consumer and no flow use.
    $r = Studio @('uses', 'ClientInfo', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.map -eq 'notCovered' -and $e.mapNote -match 'Structure' -and $e.reason -match 'does not record uses of a Structure') "a structure: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'Find Usages' -and $r.next -notmatch 'oml studio start') "a structure's next: $($r.next)"
    $r = Studio @('uses', 'Banner', '--producer', 'CrmIS', '--kind', 'WebBlock') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.map -eq 'notCovered' -and $e.mapNote -match 'instances') "a web block: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # A producer the map does not hold: its own uses are unknown, so not safe; the producer Service Studio found is named.
    $r = Studio @('uses', 'SetActive') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.producer -eq 'SampleCS' -and $e.map -eq 'notMapped' -and $e.reason -match 'does not hold SampleCS') "a producer not in the map: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'oml studio pull SampleCS' -and $r.next -match 'oml map build crm') "a producer not in the map, next: $($r.next)"
    # A name no module exposes: not "the consumer search failed" and not "No use found"; next says to search for the name.
    $r = Studio @('uses', 'NoSuchThing', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'notFound' -and $e.verdict -eq 'unknown' -and $e.reason -match 'no module exposes a public element named NoSuchThing in CrmIS' -and $e.reason -notmatch 'No use found|search failed') "an unknown name: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'oml studio search NoSuchThing' -and $r.next -notmatch 'oml studio start') "an unknown name's next: $($r.next)"
    # The add-on's message names its MCP tools (searchPublicElements, getElementConsumers): the CLI gives oml's commands, and no
    # clause about a part, which oml has no way to ask about.
    Assert ($e.studioNote -match 'oml studio search finds names that are close' -and "$($e.studioNote) $($e.reason) $($r.next)" -notmatch 'searchPublicElements|getElementConsumers|listModules|getConsumers') "no add-on tool names: $($e.studioNote)"
    # A private action Service Studio cannot find, which the map's copy of the producer defines as not public: no other module
    # can reference it, so the map half decides (it said "ask about its entity" and "check the name with oml studio search").
    $r = Studio @('uses', 'PrivateIdle', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.studio -eq 'private' -and $e.verdict -eq 'noUsesFound' -and $e.safeToDelete -eq $true -and $e.map -eq 'answered' -and $e.studioNote -match 'PrivateIdle is not public in CrmIS' -and $e.reason -match 'not public in CrmIS' -and "$($e.reason) $($e.studioNote)" -notmatch 'entity|search for') "an unused private action: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.unknown -eq 0 -and $r.next -notmatch 'oml studio search') "an unused private action, next: $($r.next)"
    $r = Studio @('uses', 'PrivateUsed', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.studio -eq 'private' -and $e.verdict -eq 'inUse' -and $e.safeToDelete -eq $false -and @(($e.usedIn | Where-Object module -eq 'CrmIS').flows) -match '^CrmIS/CallsPrivate' -and $e.studioNote -notmatch 'entity') "a private action in use: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # A structure Service Studio does not find, which the map's facts record as not public (map build writes public for each
    # structure; definedIn dropped it, and uses said the map doesn't record it): private, so no consumers; its uses inside CrmIS
    # are not in the map, so the verdict stays unknown with Find Usages as the step, never a search for the name.
    $r = Studio @('uses', 'PrivateRow', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'private' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.map -eq 'notCovered' -and @($e.definedIn | Where-Object { $_.kind -eq 'Structure' -and $_.public -eq $false }).Count -eq 1 `
        -and $e.studioNote -match 'PrivateRow is not public in CrmIS' -and $e.studioNote -match 'Find Usages' -and $e.reason -match '^No use found, but the map does not record uses of a Structure' `
        -and "$($e.reason) $($e.studioNote)" -notmatch "ask about its entity|no module exposes|doesn't record whether") "a private structure: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'Find Usages' -and $r.next -notmatch 'oml studio search') "a private structure, next: $($r.next)"
    # A map an older oml built, whose facts have no public for the structure: not known, so notFound and Find Usages, never private.
    $cachedStruct = Get-ChildItem (Join-Path (Get-MapsDir) 'crm\sources') -Filter *.json | Where-Object { (Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json).file -match 'CrmIS\.oml$' } | Select-Object -First 1
    $structText = Get-Content -LiteralPath $cachedStruct.FullName -Raw
    $structDoc = $structText | ConvertFrom-Json
    foreach ($fact in @($structDoc.facts)) { foreach ($st in @($fact.structures)) { if ($st) { $st.PSObject.Properties.Remove('public') } } }
    $structDoc | ConvertTo-Json -Depth 100 -Compress | Set-Content -LiteralPath $cachedStruct.FullName
    $r = Studio @('uses', 'PrivateRow', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'notFound' -and $e.verdict -eq 'unknown' -and $e.studioNote -match "a Structure, a kind whose public setting the map doesn't record" -and $e.reason -match "the map doesn't record whether a Structure is public") "a structure in a map without public: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Set-Content -LiteralPath $cachedStruct.FullName -Value $structText -NoNewline
    # --kind that the map's copy of the producer does not define the element with: unknown, and the reason names its kind (it
    # answered noUsesFound and safeToDelete true for a ClientAction that does not exist, and "a Entity" for an Entity).
    $r = Studio @('uses', 'PrivateIdle', '--producer', 'CrmIS', '--kind', 'ClientAction') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.studio -ne 'private' -and $e.reason -match 'PrivateIdle in CrmIS is a ServerAction, not a ClientAction' -and $e.map -eq 'notMapped') "--kind of another kind, a private action: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'oml studio uses PrivateIdle --producer CrmIS --kind ServerAction' -and $r.next -notmatch 'oml studio search') "--kind of another kind, next: $($r.next)"
    $r = Studio @('uses', 'PrivateIdle', '--producer', 'CrmIS', '--kind', 'Entity') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $e.reason -match 'is a ServerAction, not an Entity' -and "$($e.reason) $($e.mapNote)" -notmatch 'a Entity|does not record uses of') "--kind Entity on a private action: $($e | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'PrivateIdle', '--producer', 'CrmIS', '--kind', 'Action')
    Assert ($r.elements[0].studio -eq 'private' -and $r.elements[0].verdict -eq 'noUsesFound') "--kind Action takes a ServerAction: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    # The wrong --producer for a private element: the map defines it in CrmIS, so mapNote and next say so (it said "its kind is
    # unknown", notCovered, and next searched for the name, which finds no private element); with --kind, never "the copy is older"
    # and a pull of a module that never had it.
    $r = Studio @('uses', 'PrivateIdle', '--producer', 'CrmCore') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.map -eq 'notMapped' -and $e.mapNote -match 'copy of CrmCore has no PrivateIdle; the map defines it in CrmIS \(ServerAction, not public\)' -and $e.mapNote -match 'did you mean --producer CrmIS' -and $e.mapNote -notmatch 'kind is unknown') "the wrong producer of a private action: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'oml studio uses PrivateIdle --producer CrmIS' -and $r.next -notmatch 'oml studio search|oml studio pull') "the wrong producer, next: $($r.next)"
    $r = Studio @('uses', 'PrivateIdle', '--producer', 'CrmCore', '--kind', 'ServerAction') 1
    $e = $r.elements[0]
    Assert ($e.map -eq 'notMapped' -and $e.mapNote -match 'defines it in CrmIS' -and $e.mapNote -notmatch 'older than' -and $r.next -notmatch 'oml studio pull') "the wrong producer with --kind: $($e | ConvertTo-Json -Depth 8 -Compress) next: $($r.next)"
    # A function no other module references, used only in its producer's screen expression: in use, never safeToDelete
    # (a map that records uses inside flows only called it noUsesFound).
    $r = Studio @('uses', 'Badge', '--producer', 'CrmCore')
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'inUse' -and $e.safeToDelete -eq $false -and $e.map -eq 'answered' -and @(($e.usedIn | Where-Object module -eq 'CrmCore').flows) -match '^CrmCore/MainFlow/CustomerSync( \(|$)' -and $e.reason -match '1 outside the flows') "a function used in a screen expression: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # --kind Action on a public ClientAction: Service Studio's Action is a server action (it answered notFound while the map half
    # took Action for any action and answered inUse): asked again without the kind, said in studioNote, both halves agree.
    $r = Studio @('uses', 'Badge', '--producer', 'CrmCore', '--kind', 'Action')
    $e = $r.elements[0]
    Assert ($e.studio -eq 'answered' -and $e.studioNote -match "Service Studio's kind Action means a server action, and Badge is a ClientAction there" -and $e.verdict -eq 'inUse' -and $e.map -eq 'answered') "--kind Action on a ClientAction: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # --kind ServerAction on it: Service Studio is asked for its Action (none), and the map says it is a ClientAction.
    $r = Studio @('uses', 'Badge', '--producer', 'CrmCore', '--kind', 'ServerAction') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'notFound' -and $e.verdict -eq 'unknown' -and $e.reason -match 'Badge in CrmCore is a ClientAction, not a ServerAction') "--kind ServerAction on a ClientAction: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # Service Studio answers without naming the producer (the mock's GetOrders): the map's only GetOrders (a CrmCore client
    # action) is not taken for it, since it may be another element; the map half is notMapped and the step asks for --producer.
    $r = Studio @('uses', 'GetOrders') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'answered' -and -not $e.producer -and $e.map -eq 'notMapped' -and $e.mapNote -match 'without naming' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.reason -match 'did not name') "Service Studio names no producer: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match '--producer') "Service Studio names no producer, next: $($r.next)"
    # The map holds CrmIS, but its copy of CrmIS has no AddedLater (built before it was added): CrmIS's own uses of it are
    # unknown, so never safeToDelete; the step is to pull the current CrmIS and rebuild. places.flows is no 0 then.
    $r = Studio @('uses', 'AddedLater', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'answered' -and $e.map -eq 'notMapped' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.mapNote -match "copy of CrmIS has no AddedLater" -and $e.reason -match "copy of CrmIS has no AddedLater" -and $null -eq $e.places.flows) "an element the map's copy of its producer lacks: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'oml studio pull CrmIS' -and $r.next -match 'oml map build crm') "an element the map's copy lacks, next: $($r.next)"
    # The map's copy of CrmIS (version 3) holds OldHelper, but the environment's CrmIS is at version 4: a screen added since may
    # use it, and Service Studio counts only the consumers. Unknown, never safeToDelete (it said noUsesFound and true).
    $crmIs.Version = 4
    Set-State '11.55.99.65452' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'ok'; Upload = 'ok' })
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'answered' -and $e.map -eq 'notMapped' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.mapNote -match "copy of CrmIS is version 3; the environment's latest is 4" -and $e.reason -match 'may not be its current version') "a copy older than the environment's: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'oml studio pull --app Crm --version latest --out' -and $r.next -match 'oml map build crm') "a copy older than the environment's, next: $($r.next)"
    $crmIs.Version = 3
    # Version 4 published after the module list oml studio keeps (the mock lists it with refresh: true only): uses reads the
    # list fresh for this check (it read the kept list, saw 3 and said safeToDelete true).
    $crmIs.FreshVersion = 4
    Set-State '11.55.99.65452' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'ok'; Upload = 'ok' })
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.mapNote -match "the environment's latest is 4") "a version published after the kept module list: $($e | ConvertTo-Json -Depth 8 -Compress)"
    $crmIs.Remove('FreshVersion')
    # A module row without a version: said so, not "the environment lists no module CrmIS".
    $crmIs.NoVersion = $true
    Set-State '11.55.99.65452' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'ok'; Upload = 'ok' })
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $e.mapNote -match 'module list gives no version for CrmIS' -and $e.mapNote -notmatch 'lists no module' -and $r.next -match 'oml studio versions CrmIS') "a module row without a version: $($e | ConvertTo-Json -Depth 8 -Compress) next: $($r.next)"
    $crmIs.Remove('NoVersion')
    # An empty consumer list oml studio kept (CacheAgeSeconds 42) while a consumer was published since: asked again fresh, so
    # the consumer is there (references not counted: unknown). It used to take the kept empty list and say safeToDelete true.
    $oldHelper = $elements[1]
    $oldHelper.Consumers = @([ordered]@{ Name = 'CrmCore'; App = 'Crm'; Usages = 0 }); $oldHelper.KeptConsumers = @()
    Set-State '11.55.99.65452' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'ok'; Upload = 'ok' })
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS', '--no-count') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.referencedBy[0].module -eq 'CrmCore') "a kept empty consumer list is fetched again: $($e | ConvertTo-Json -Depth 8 -Compress)"
    $oldHelper.Consumers = @(); $oldHelper.Remove('KeptConsumers')
    Set-State '11.55.99.65452' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'ok'; Upload = 'ok' })
    # A copy whose version no manifest gives (a module pulled by name, an .oap): not taken as current either.
    Move-Item -LiteralPath $manifest "$manifest.off"
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.map -eq 'notMapped' -and $null -eq $e.safeToDelete -and $e.mapNote -match 'cannot tell which version of CrmIS' -and $r.next -match 'oml map build crm --in <folder>') "a copy of unknown version: $($e | ConvertTo-Json -Depth 8 -Compress) next: $($r.next)"
    Move-Item -LiteralPath "$manifest.off" $manifest
    # A map an older oml built (schema 4, facts without the actions list): whether its copy of CrmIS holds OldHelper is unknown,
    # so notMapped and never safeToDelete; the reason does not say the copy lacks it (it used to), the step rebuilds the map.
    $cachedIs = Get-ChildItem (Join-Path (Get-MapsDir) 'crm\sources') -Filter *.json | Where-Object { (Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json).file -match 'CrmIS\.oml$' } | Select-Object -First 1
    Assert $cachedIs 'the map source of CrmIS.oml'
    $sourceText = Get-Content -LiteralPath $cachedIs.FullName -Raw
    $doc = $sourceText | ConvertFrom-Json
    $doc.schema = '4'
    Assert (@($doc.facts | Where-Object { $_.actions }).Count -ge 1) "the CrmIS source lists actions before the edit: $($doc.facts | ConvertTo-Json -Depth 4 -Compress)"
    foreach ($fact in @($doc.facts)) { $fact.PSObject.Properties.Remove('actions') }
    $doc | ConvertTo-Json -Depth 100 -Compress | Set-Content -LiteralPath $cachedIs.FullName
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.studio -eq 'answered' -and $e.map -eq 'notMapped' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.mapNote -match 'does not list its actions \(an older oml built the map\)' -and
        $e.reason -match 'does not list its actions' -and $e.reason -notmatch 'has no OldHelper') "a map without the actions list: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'oml map build crm') "a map without the actions list, next: $($r.next)"
    Set-Content -LiteralPath $cachedIs.FullName -Value $sourceText -NoNewline
    $r = Studio @('uses', 'GetClientInfo,OldHelper', '--producer', 'CrmIS')
    Assert ($r.total -eq 2 -and $r.elements[0].element -eq 'GetClientInfo' -and $r.elements[1].element -eq 'OldHelper' -and $r.next -match 'Move or delete') "two elements: $($r | ConvertTo-Json -Depth 8 -Compress)"
    Write-Host 'ok   studio-refs: uses with both halves (in use, unused, referenced but unused, unsearched consumer, --no-count, extension, ambiguous, ambiguous with calls, kinds the map does not record, a producer not in the map, an unknown name, a function used on a screen, no producer named by Service Studio, several, a copy older than the environment''s or of unknown version)'

    # 4. The map half alone (oml studio not running) and the consumer half alone (no map).
    Set-StudioHome $mainRoot $null 0
    $r = Studio @('uses', 'GetClientInfo', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.studio -eq 'needsStudio' -and $e.studioNote -match 'oml studio start' -and $e.verdict -eq 'inUse' -and $e.map -eq 'answered' -and @($e.referencedBy).Count -eq 0) "the map half alone: $($e | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    Assert ($r.elements[0].verdict -eq 'unknown' -and $null -eq $r.elements[0].safeToDelete -and $r.elements[0].reason -match 'need Service Studio') "no use in the map, consumers unknown: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($r.next -match 'oml studio start') "without Service Studio next says to start it: $($r.next)"
    # No producer named and Service Studio not there: the map's only module that holds the name is the producer.
    $r = Studio @('uses', 'GetCredits')
    Assert ($r.elements[0].producer -eq 'CrmIS' -and $r.elements[0].verdict -eq 'inUse' -and $r.elements[0].map -eq 'answered') "the producer from the map: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    # A structure from the map alone: the map does not record its uses.
    $r = Studio @('uses', 'ClientInfo', '--producer', 'CrmIS') 1
    Assert ($r.elements[0].map -eq 'notCovered' -and $null -eq $r.elements[0].safeToDelete) "a structure, map half alone: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    # --kind of another kind, map half alone: the map's calls of the ServerAction GetClientInfo are not an Entity's uses (it said inUse).
    $r = Studio @('uses', 'GetClientInfo', '--producer', 'CrmIS', '--kind', 'Entity') 1
    $e = $r.elements[0]
    Assert ($e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.map -eq 'notMapped' -and $e.reason -match 'GetClientInfo in CrmIS is a ServerAction, not an Entity' -and @($e.usedIn | Where-Object { $_ }).Count -eq 0) "--kind of another kind, map half alone: $($e | ConvertTo-Json -Depth 8 -Compress)"
    Set-StudioHome $mainRoot $token $port
    Set-StudioHome (Join-Path $Tmp 'la-no-maps') $token $port   # a root with no maps
    $none = Join-Path $Tmp 'no-project'; New-Item -ItemType Directory $none | Out-Null
    Set-Location $none
    $r = Studio @('uses', 'GetClientInfo', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.map -eq 'none' -and $e.mapNote -match 'application map' -and $e.studio -eq 'answered' -and $e.verdict -eq 'inUse' -and $e.referencedBy[0].module -eq 'CrmCore') "the consumer half alone: $($e | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    Assert ($r.elements[0].verdict -eq 'unknown' -and $null -eq $r.elements[0].safeToDelete -and $r.elements[0].reason -match 'no map') "no use among the consumers, no map: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    Set-StudioHome $mainRoot $token $port
    Set-Location $work
    Write-Host 'ok   studio-refs: the map half alone says the consumers need Service Studio; the consumer half alone says to build a map; neither calls an unknown element safe'

    # 4b. Which map answered (mapProject, per row and for the answer); with no --project, a producer that several maps hold is
    #     ambiguous (the same command flipped between safeToDelete true and unknown with the folder's last build); an unknown
    #     --project lists the maps and leads the steps; a producer whose file the map could not read (a module the model refuses,
    #     --test-refuse-load standing in for OutSystems Sample Data) gets Find Usages, never "pull it and rebuild".
    Set-StudioHome (Join-Path $Tmp 'la-maps2') $token $port   # a root of its own for these maps
    $two = Join-Path $Tmp 'two-maps'; New-Item -ItemType Directory $two | Out-Null
    $sampleIn = Join-Path $Tmp 'sample-in'; New-Item -ItemType Directory $sampleIn | Out-Null
    Copy-Item -LiteralPath (Join-Path $in 'CrmIS.oml') (Join-Path $sampleIn 'SampleCS.oml')
    Set-Location $two
    $b = Json map build first --in $in
    Assert ($LASTEXITCODE -eq 0 -and $b.read -eq 2) "map build first: $($b | ConvertTo-Json -Compress)"
    $b = Json map build second --in $in --in $sampleIn --test-refuse-load SampleCS
    Assert ($b.read -eq 2 -and @($b.failed).Count -eq 1 -and $b.failed[0].reason -match '^Load is not allowed for this module: ' -and @($b.warnings | Where-Object { $_ -match 'SampleCS' }).Count -eq 0) "map build with a file the model refuses (once in failed, not again in warnings): $($b | ConvertTo-Json -Depth 4 -Compress)"
    $r = Studio @('uses', 'GetClientInfo', '--producer', 'CrmIS', '--project', 'first')
    Assert ($r.mapProject -eq 'first' -and $r.elements[0].mapProject -eq 'first' -and $r.elements[0].map -eq 'answered' -and $r.elements[0].verdict -eq 'inUse') "--project first: $($r | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.map -eq 'ambiguous' -and $e.mapProject -eq 'second' -and $e.mapNote -match 'the maps first, second each hold CrmIS' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $r.next -match 'pass --project <name>') "two maps hold the producer, no --project: $($e | ConvertTo-Json -Depth 8 -Compress) next: $($r.next)"
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS', '--project', 'secnd') 1
    $e = $r.elements[0]
    Assert ($e.map -eq 'none' -and $e.mapNote -match "No map named 'secnd'\. Closest: second\." -and $r.next -match '^For the row\(s\) with verdict unknown: fix --project: the maps are first, second' -and $null -eq $r.mapProject) "an unknown --project: $($e | ConvertTo-Json -Depth 8 -Compress) next: $($r.next)"
    $m = (& $Oml map uses OldHelper --project secnd) -join "`n" | ConvertFrom-Json
    Assert ($m.error -match 'Closest: second' -and $m.hint -match 'Give --project second') "oml map uses with an unknown --project: $($m | ConvertTo-Json -Compress)"
    # Several maps hold the producer, no --project, and the element has uses: the uses stand (inUse, safeToDelete false, exit 0);
    # the doubt only keeps an unused element from safeToDelete true (every row was unknown, even one with calls).
    $r = Studio @('uses', 'GetClientInfo', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.map -eq 'ambiguous' -and $e.verdict -eq 'inUse' -and $e.safeToDelete -eq $false -and $r.unknown -eq 0 -and $e.places.flows -ge 1 -and $e.places.flowsPartial -eq $true -and $e.mapNote -match 'uses it shows count') "two maps, an element with uses: $($e | ConvertTo-Json -Depth 8 -Compress)"
    # A map whose files could not be read may hold the producer too: named whole in mapNote (it was skipped silently), and an
    # unused element is never safe to delete; read once for all the rows of one call.
    $broken = Join-Path (Get-MapsDir) 'broken'
    New-Item -ItemType Directory (Join-Path $broken 'sources') -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $broken 'project.json') -Value '{ "project": "broken" }'
    Set-Content -LiteralPath (Join-Path $broken 'sources/bad.json') -Value '{ "facts": ['
    $r = Studio @('uses', 'OldHelper,GetClientInfo', '--producer', 'CrmIS') 1
    $e = $r.elements[0]
    Assert ($e.map -eq 'ambiguous' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.mapNote -match 'the map broken could not be read whole \(.*bad\.json' -and $e.mapNote -match 'the maps first, second each hold CrmIS' `
        -and $r.next -match 'maps that could not be read whole: broken' -and $r.elements[1].verdict -eq 'inUse') "a map that could not be read: $($r | ConvertTo-Json -Depth 8 -Compress)"
    # ...but it hides no other status: a producer only one map holds, whose copy could not be read, stays notMapped with its own
    # step (Find Usages), the unreadable map added to mapNote (it was "ambiguous" with only a --project step).
    $r = Studio @('uses', 'SetActive', '--producer', 'SampleCS') 1
    $e = $r.elements[0]
    Assert ($e.map -eq 'notMapped' -and $e.mapNote -match 'could not be read when the map was built' -and $e.mapNote -match 'Also, with no --project: the map broken could not be read whole' `
        -and $r.next -match 'Find Usages' -and $r.next -notmatch 'pass --project') "a map that could not be read, next to a producer whose copy could not be read: $($e | ConvertTo-Json -Depth 8 -Compress) next: $($r.next)"
    # It still turns an answer into ambiguous: with the map first set aside, second alone holds CrmIS and answers for OldHelper.
    $aside = Join-Path $Tmp 'first-aside'
    Move-Item -LiteralPath (Join-Path (Get-MapsDir) 'first') $aside
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    Move-Item -LiteralPath $aside (Join-Path (Get-MapsDir) 'first')
    $e = $r.elements[0]
    Assert ($e.map -eq 'ambiguous' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete -and $e.mapNote -match '^No --project, and the map broken could not be read whole' -and $e.mapNote -notmatch 'each hold' `
        -and $r.next -match 'maps that could not be read whole: broken') "a map that could not be read, the only holder answering: $($e | ConvertTo-Json -Depth 8 -Compress) next: $($r.next)"
    Remove-Item -LiteralPath $broken -Recurse -Force
    $r = Studio @('uses', 'SetActive', '--producer', 'SampleCS', '--project', 'second') 1
    $e = $r.elements[0]
    Assert ($e.map -eq 'notMapped' -and $e.mapNote -match "The map's copy of SampleCS .* could not be read when the map was built \(Load is not allowed" -and $e.reason -match 'could not be read' `
        -and $r.next -match 'Find Usages' -and $r.next -notmatch 'oml studio pull SampleCS|oml map build second') "a producer whose file the map could not read: $($e | ConvertTo-Json -Depth 8 -Compress) next: $($r.next)"
    Set-StudioHome $mainRoot $token $port
    Set-Location $work
    Write-Host 'ok   studio-refs: uses names its map; several maps without --project are ambiguous (uses found stand; a map that could not be read is named); an unknown --project lists the maps; a producer the map could not read gets Find Usages'

    # 5. layout: every node and comment, whole; no width or height; a module that is not open is refused.
    $r = Studio @('layout', 'Reg')
    $f = $r.flows[0]
    Assert ($r.module -eq 'Reg' -and $r.flowCount -eq 1 -and $r.nodeCount -eq 2 -and $r.commentCount -eq 1 -and $f.path -eq '/Act') "layout: $($r | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($f.nodes[0].kind -eq 'Start' -and $f.nodes[0].x -eq 3196 -and $f.nodes[0].y -eq 800 -and $f.nodes[0].targets[0] -eq 1 -and @($f.nodes[1].targets).Count -eq 0 -and $null -eq $f.nodes[0].width) "layout nodes (no width): $($f | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($f.comments[0].text -eq 'Starts here' -and $f.comments[0].linksTo[0] -eq 0 -and $f.comments[0].estimatedWidth -eq 800 -and $r.sizeNote -match 'no width or height') "layout comments: $($f.comments | ConvertTo-Json -Depth 8 -Compress)"
    # Width and height are null keys, as the add-on's sizeNote and tool description say: present, never left out.
    foreach ($item in @($f.nodes[0], $f.nodes[1], $f.comments[0])) {
        $keys = @($item.PSObject.Properties.Name)
        Assert ($keys -contains 'width' -and $keys -contains 'height' -and $null -eq $item.width -and $null -eq $item.height) "width and height are null keys: $($item | ConvertTo-Json -Depth 4 -Compress)"
    }
    Assert ($r.next -match 'width and height are null') "layout next: $($r.next)"
    # A module that exists but is not open: open it first. One that does not exist: no 'open it' (a person would approve
    # opening a module that cannot open), the step is to find the name.
    $r = Studio @('layout', 'Closed') 2
    Assert ($r.error -match 'not open' -and $r.next -match 'oml studio open Closed') "layout of a module that is not open: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('layout', 'Nope') 2
    Assert ($r.error -cmatch '^No module named Nope on mock-env\.example\.com' -and $r.next -match 'oml studio modules --filter Nope' -and $r.next -notmatch 'oml studio open') "layout of a module that does not exist: $($r | ConvertTo-Json -Compress)"
    Assert ([regex]::Matches($r.error, 'no module named', 'IgnoreCase').Count -eq 1) "layout names the missing module once: $($r.error)"
    # An older add-on says "not open" for a missing module too: oml's look-up in the module list tells them apart.
    $r = Studio @('layout', 'OldNope') 2
    Assert ($r.error -match 'mock-env\.example\.com has no module named OldNope' -and $r.next -match 'oml studio modules --filter OldNope' -and $r.next -notmatch 'oml studio open') "layout of a missing module, older add-on: $($r | ConvertTo-Json -Compress)"
    # --flows naming a flow the module lacks: the step is layout without --flows. Another failure with --flows keeps its own
    # message and gets no such step.
    $r = Studio @('layout', 'Reg', '--flows', '/Missing') 2
    Assert ($r.error -match 'has no logic flow /Missing' -and $r.next -match 'without --flows') "layout --flows of a flow the module lacks: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('layout', 'Busy', '--flows', '/Act') 2
    Assert ($r.error -match 'is busy verifying' -and $r.next -notmatch 'without --flows') "layout --flows with an unrelated failure: $($r | ConvertTo-Json -Compress)"
    # With --flows: the module is missing, so the step is to find its name, not to drop --flows.
    $r = Studio @('layout', 'Nope', '--flows', '/A') 2
    Assert ($r.error -match 'no module named Nope' -and [regex]::Matches($r.error, 'no module named', 'IgnoreCase').Count -eq 1 -and $r.next -match 'oml studio modules --filter Nope' -and $r.next -notmatch 'without --flows|oml studio open') "layout --flows of a module that does not exist: $($r | ConvertTo-Json -Compress)"
    # A module key (or tabId) is not a name the module list has: the add-on's not-open message stands; open takes a module's
    # name, so the step finds the name (it said "oml studio open <key>", which cannot open anything).
    $key = [guid]::NewGuid().ToString()
    $r = Studio @('layout', $key) 2
    Assert ($r.error -match 'not open' -and $r.error -notmatch 'no module named' -and $r.next -match 'oml studio modules' -and $r.next -notmatch [regex]::Escape("oml studio open $key")) "layout of a module key that is not open: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('layout', 'Reg/9') 2
    Assert ($r.error -match 'not open' -and $r.next -match "with the module's name" -and $r.next -notmatch 'oml studio open') "layout of a tabId no tab has: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('layout') 2
    Assert ($r.error -match 'layout needs the module') "layout without a module: $($r.error)"
    $r = Studio @('uses') 2
    Assert ($r.error -match 'uses needs an element') "uses without an element: $($r.error)"
    Write-Host 'ok   studio-refs: layout (positions, targets, comments, width and height as null keys), a module not open, a module that does not exist (also with --flows, said once), a module key, bad input'
} finally {
    Set-Location $cwd
    if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
    $env:LOCALAPPDATA = $savedLocalAppData
    Remove-TestWorkFolder $Tmp
}
