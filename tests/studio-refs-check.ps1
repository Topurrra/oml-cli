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
$names = @('OML_ASK', 'OML_STUDIO_HOME', 'OML_STUDIO_URL', 'OML_STUDIO_CANARY', 'OML_MAPS', 'OML_LOG', 'OML_SERVER_USER_VARIABLES')
$saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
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
function Set-StudioHome([string]$Folder, [string]$Token, [int]$Port) {
    New-Item -ItemType Directory -Force $Folder | Out-Null
    if ($Token) { Set-Content -LiteralPath (Join-Path $Folder 'token') -Value $Token -NoNewline }
    if ($Port) { Set-Content -LiteralPath (Join-Path $Folder 'config.json') -Value "{`"port`": $Port}" }
    $env:OML_STUDIO_HOME = $Folder
}
try {
    foreach ($name in $names) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
    $env:OML_SERVER_USER_VARIABLES = '0'; $env:OML_LOG = '0'
    $env:OML_STUDIO_CANARY = Join-Path $Tmp 'studio-canary.json'
    $env:OML_STUDIO_URL = 'http://127.0.0.1:9/mcp'   # Service Studio's own MCP server (oml doctor asks it): nothing there
    $env:OML_MAPS = Join-Path $Tmp 'maps'

    # The map of two modules: CrmIS (public wrappers GetClientInfo and GetCredits) and CrmCore, which calls them.
    $in = Join-Path $Tmp 'in'; New-Item -ItemType Directory $in | Out-Null
    $work = Join-Path $Tmp 'project'; New-Item -ItemType Directory $work | Out-Null
    function Json { param([Parameter(ValueFromRemainingArguments)]$a) $out = & $Oml @a; ($out -join "`n") | ConvertFrom-Json }
    & $Oml new (Join-Path $Tmp 'is-blank.oml') --name CrmIS --kind CrossDevice | Out-Null
    $r = Json apply (Join-Path $Tmp 'is-blank.oml') (Join-Path $PSScriptRoot 'map-is.json') (Join-Path $in 'CrmIS.oml')
    Assert $r.saved "fixture CrmIS: $($r | ConvertTo-Json -Compress -Depth 5)"
    $core = Join-Path $Tmp 'map-core.json'
    (Get-Content (Join-Path $PSScriptRoot 'map-core.json') -Raw).Replace('{{PRODUCER}}', (Join-Path $in 'CrmIS.oml').Replace('\', '\\')) | Set-Content $core
    & $Oml new (Join-Path $Tmp 'core-blank.oml') --name CrmCore --kind CrossDevice | Out-Null
    $r = Json apply (Join-Path $Tmp 'core-blank.oml') $core (Join-Path $in 'CrmCore.oml')
    Assert $r.saved "fixture CrmCore: $($r | ConvertTo-Json -Compress -Depth 5)"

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
        [ordered]@{ Name = 'Twin'; Producer = 'CrmCore'; Consumers = @() })
    function Set-State($Build, $Capabilities) {
        $o = [ordered]@{ modules = @($module); elements = $elements; studioVersion = $Build }
        if ($Capabilities) { $o.capabilities = $Capabilities }
        Set-Content -LiteralPath $state -Value ($o | ConvertTo-Json -Depth 6)
    }
    Set-State '11.55.98.65437' ([ordered]@{ OpenModule = 'ok'; LayoutFlows = 'ok'; AddDependency = 'ok, through the fallback routine (the public route changed in this build: mock)'; Upload = 'ok' })
    $omlVersion = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\src\Directory.Build.props') -Raw)).Project.PropertyGroup.Version
    $started = Start-OnFreePorts 'mock oml studio' -Count 3 -Start { param($port)
        Remove-Item -LiteralPath $readyFile -ErrorAction SilentlyContinue
        Start-Job -FilePath (Join-Path $PSScriptRoot 'studio-addin-mock.ps1') -ArgumentList $port, $token, $readyFile, $problems, $state, $Fixtures, $downloads, $omlVersion
    } -Ready { Test-Path -LiteralPath $readyFile }
    $port = $started.Port; $job = $started.Handle
    $studioHome = Join-Path $Tmp 'studio-home'
    Set-StudioHome $studioHome $token $port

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
    Assert ($c.degraded[0].group -eq 'AddDependency' -and $c.capabilities.OpenModule -eq 'ok' -and $c.summary -match 'First check' -and $c.next -eq 'Nothing to do.') "first check detail: $($c | ConvertTo-Json -Depth 6 -Compress)"
    $record = Get-Content -LiteralPath $env:OML_STUDIO_CANARY -Raw | ConvertFrom-Json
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
    # oml studio not running: what oml saw last.
    Set-StudioHome (Join-Path $Tmp 'empty-home') $null 0
    $r = Studio @('status') 2
    Assert ($r.ready -eq $false -and $r.lastCheck.checked -and $r.lastCheck.serviceStudio -eq '11.55.99.65452' -and (@($r.lastCheck.toolsOff) -join ',') -eq 'getFlowLayout,layoutFlows' -and -not $r.lastCheck.ok) "not running: $($r | ConvertTo-Json -Depth 6 -Compress)"
    Set-StudioHome $studioHome $token $port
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
    # --no-count: references only, so a reference may still be a use.
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS', '--no-count') 1
    Assert ($r.elements[0].verdict -eq 'unknown' -and $r.elements[0].studioNote -match 'Not counted' -and $r.elements[0].reason -match 'not counted') "--no-count: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    # An extension's element is not covered; an ambiguous name asks for the producer; several elements in one call.
    $r = Studio @('uses', 'ExtElement', '--producer', 'ExtLib') 1
    Assert ($r.elements[0].studio -eq 'notCovered' -and $r.elements[0].studioNote -match 'extension' -and $r.elements[0].verdict -eq 'unknown' -and $r.elements[0].reason -match 'extension') "an extension element: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'Twin') 1
    Assert ($r.elements[0].studio -eq 'ambiguous' -and $r.elements[0].studioNote -match 'Pass the producer' -and $r.elements[0].reason -match '--producer') "an ambiguous name: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'GetClientInfo,OldHelper', '--producer', 'CrmIS')
    Assert ($r.total -eq 2 -and $r.elements[0].element -eq 'GetClientInfo' -and $r.elements[1].element -eq 'OldHelper' -and $r.next -match 'Move or delete') "two elements: $($r | ConvertTo-Json -Depth 8 -Compress)"
    Write-Host 'ok   studio-refs: uses with both halves (in use, unused, referenced but unused, unsearched consumer, --no-count, extension, ambiguous, several)'

    # 4. The map half alone (oml studio not running) and the consumer half alone (no map).
    Set-StudioHome (Join-Path $Tmp 'empty-home') $null 0
    $r = Studio @('uses', 'GetClientInfo', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.studio -eq 'needsStudio' -and $e.studioNote -match 'oml studio start' -and $e.verdict -eq 'inUse' -and $e.map -eq 'answered' -and @($e.referencedBy).Count -eq 0) "the map half alone: $($e | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    Assert ($r.elements[0].verdict -eq 'unknown' -and $null -eq $r.elements[0].safeToDelete -and $r.elements[0].reason -match 'need Service Studio') "no use in the map, consumers unknown: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    Set-StudioHome $studioHome $token $port
    $env:OML_MAPS = Join-Path $Tmp 'no-maps'
    $none = Join-Path $Tmp 'no-project'; New-Item -ItemType Directory $none | Out-Null
    Set-Location $none
    $r = Studio @('uses', 'GetClientInfo', '--producer', 'CrmIS')
    $e = $r.elements[0]
    Assert ($e.map -eq 'none' -and $e.mapNote -match 'application map' -and $e.studio -eq 'answered' -and $e.verdict -eq 'inUse' -and $e.referencedBy[0].module -eq 'CrmCore') "the consumer half alone: $($e | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('uses', 'OldHelper', '--producer', 'CrmIS') 1
    Assert ($r.elements[0].verdict -eq 'unknown' -and $null -eq $r.elements[0].safeToDelete -and $r.elements[0].reason -match 'no map') "no use among the consumers, no map: $($r.elements[0] | ConvertTo-Json -Depth 8 -Compress)"
    $env:OML_MAPS = Join-Path $Tmp 'maps'
    Set-Location $work
    Write-Host 'ok   studio-refs: the map half alone says the consumers need Service Studio; the consumer half alone says to build a map; neither calls an unknown element safe'

    # 5. layout: every node and comment, whole; no width or height; a module that is not open is refused.
    $r = Studio @('layout', 'Reg')
    $f = $r.flows[0]
    Assert ($r.module -eq 'Reg' -and $r.flowCount -eq 1 -and $r.nodeCount -eq 2 -and $r.commentCount -eq 1 -and $f.path -eq '/Act') "layout: $($r | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($f.nodes[0].kind -eq 'Start' -and $f.nodes[0].x -eq 3196 -and $f.nodes[0].y -eq 800 -and $f.nodes[0].targets[0] -eq 1 -and @($f.nodes[1].targets).Count -eq 0 -and $null -eq $f.nodes[0].width) "layout nodes (no width): $($f | ConvertTo-Json -Depth 8 -Compress)"
    Assert ($f.comments[0].text -eq 'Starts here' -and $f.comments[0].linksTo[0] -eq 0 -and $f.comments[0].estimatedWidth -eq 800 -and $r.sizeNote -match 'no width or height') "layout comments: $($f.comments | ConvertTo-Json -Depth 8 -Compress)"
    $r = Studio @('layout', 'Nope') 2
    Assert ($r.error -match 'not open') "layout of a module that is not open: $($r | ConvertTo-Json -Compress)"
    $r = Studio @('layout') 2
    Assert ($r.error -match 'layout needs the module') "layout without a module: $($r.error)"
    $r = Studio @('uses') 2
    Assert ($r.error -match 'uses needs an element') "uses without an element: $($r.error)"
    Write-Host 'ok   studio-refs: layout (positions, targets, comments, no width or height), a module not open, bad input'
} finally {
    Set-Location $cwd
    if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    Remove-TestWorkFolder $Tmp
}
