# A local stand-in for Service Studio's MCP server, for tests/studio-check.ps1 and tests/studio-traps-check.ps1. Two
# servers on two ports:
#   $Port      an early contract 1 build (11.55.97): listApps, no searchApps or openModule, no contract line; its rows
#              carry isReference and include a loaded reference (SharedTheme, isOpen false, no tabId; not an
#              OutSystems module, which oml refuses to publish before it asks Service Studio anything);
#   $Port + 1  a newer build (11.55.99.65452+): listOpenModules, searchApps, openModule, closeModule, "MCP contract 3" (11.55.101: the number is in the
#              server instructions and in the createSessionToken description); one row per open tab, no reference rows.
# Shapes follow the official skill (OutSystems/outsystems11-mcp, servicestudio-mcp-oml/reference/module-discovery.md,
# verb-reference.md and contracts.md); no real server was recorded. Every tool call is a line "<port offset> <tool>" in
# $CallLog. A call of the wrong shape is written to $ProblemFile and answers an error, so the check fails with the reason.
# $Scenario 'traps' (studio-traps-check.ps1) adds: on $Port a reference row named Orders with version 0 before the open
# Orders; on both ports an open module Locked (version 0 on $Port + 1) whose omlPublish answers "blocked", and a first runQuery of Orders that
# fails with "OML not found: ...-in.oml" (the snapshot race of parallel live reads); on $Port + 1 two more open modules of
# version 0 (as a file Service Studio opened from oml studio pull or a package): Fresh publishes, Copied answers "A concurrent
# publication was detected" (published false).
# $Scenario 'addin' (studio-check.ps1, part 5) is instead oml's own part inside Service Studio (studio/, oml studio start) on
# $Port alone, with the answers the live check of Service Studio 11.55.99 got: Bearer mock-addin-token; Independent Modules
# (Oml222Theme, Oml222Flows), OutSystems UI, Users and an extension BinaryData (Kind Extension, a default ESpaceKind);
# getApplicationApi of Users (GetApplicationUrl empty, so the address is the front-office module's) with Exposes, ConsumedBy and
# Consumes failed (null, under Problems), of OutSystems UI with no front-office module (UrlNote), who uses it (ConsumedBy) and
# what it uses (Consumes, a system application); listChanges with DeveloperOperations not implemented and commits without ApplicationName
# (as ListCommits answers), one of a module the list no longer has; getTrueChange of the open Oml222Flows (one element key
# found, the others missing), of any other module not open (for a module named Busy, another failure; a tabId with the
# add-on's listOpenModules words); getFlowLayout of Oml222Flows (two flows, a comment with line breaks). getApplicationApi of
# Extensions Lib answers as the add-on before the api fix (Consumes listed the users, no ConsumedBy or ConsumesSource);
# listChanges since 2001 answers as the add-on whose module list could not be read (ApplicationsNote, rows without an
# application), and the listModules call after it fails too.
# $OpenedFile (studio-check's batch publish): on $Port + 1 every module name in that file (one per line, written by the
# test's fake launcher) is an open module, so a file oml opened in the "Service Studio" shows up as open and publishes.
param([int]$Port, [string]$ReadyFile, [string]$ProblemFile, [string]$CallLog, [string]$Scenario = '', [string]$OpenedFile = '')
$ErrorActionPreference = 'Stop'

if ($Scenario -eq 'addin') {
    $listener = [System.Net.HttpListener]::new()
    $listener.Prefixes.Add("http://127.0.0.1:$Port/")
    $listener.Start()
    $envInfo = [ordered]@{ Host = 'mock-env.example.com'; DisplayName = 'mock-env.example.com'; User = 'dev@example.com' }
    # Key: the module key (a GUID, as listModules gives it with details); an element key starts with it in base64 (16 bytes,
    # '/' as '_', no padding): Oml222Flows' is Dh88a0otXEuOfwobLD1OXw, Oml222Theme's TD0uH2pbeEmGlaSzwtHg+Q.
    $mods = @(
        [ordered]@{ Name = 'Oml222Theme'; App = 'Independent Modules'; Kind = 'Espace'; Key = '1f2e3d4c-5b6a-4978-8695-a4b3c2d1e0f9' },
        [ordered]@{ Name = 'Oml222Flows'; App = 'Independent Modules'; Kind = 'Espace'; Key = '6b3c1f0e-2d4a-4b5c-8e7f-0a1b2c3d4e5f' },
        # OML: a short name inside the misspelling oml222thme (the live environment has one): the closest names rank it after Oml222Theme.
        [ordered]@{ Name = 'OML'; App = 'Independent Modules'; Kind = 'Espace'; Key = '2a3b4c5d-6e7f-4a8b-9c0d-1e2f3a4b5c6d' },
        [ordered]@{ Name = 'OutSystemsUI'; App = 'OutSystems UI'; Kind = 'Espace'; Key = '0c9d8e7f-6a5b-4c3d-9e2f-1a0b9c8d7e6f' },
        [ordered]@{ Name = 'Users'; App = 'Users'; Kind = 'Espace'; Key = '5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d' },
        [ordered]@{ Name = 'BinaryData'; App = 'Extensions Lib'; Kind = 'Extension'; Key = '9e8d7c6b-5a49-4382-b1a0-f9e8d7c6b5a4' })
    $elements = @(
        [ordered]@{ Name = 'GetName'; Kind = 'Action'; Producer = 'Oml222Theme'; Description = '' },
        [ordered]@{ Name = 'Customer'; Kind = 'Entity'; Producer = 'Oml222Flows'; Description = '' })
    # The tools and the arguments each takes (an argument outside them is a bad call).
    $tools = [ordered]@{
        status = @(); listApplications = @('filter', 'limit', 'refresh'); listModules = @('filter', 'application', 'details', 'limit', 'refresh')
        getModuleVersions = @('module', 'limit', 'refresh'); getConsumers = @('module', 'limit', 'refresh'); searchPublicElements = @('text', 'kind', 'producer', 'limit', 'refresh')
        getApplicationDependencies = @('application', 'refresh'); getApplicationApi = @('application', 'refresh'); listChanges = @('since', 'limit', 'refresh')
        getTrueChange = @('module', 'keys', 'cachedOnly'); getFlowLayout = @('module', 'flows')
    }
    # Oml222Flows is open (check and layout answer for it): the one element key its copy has, and its flows. A tabId is refused
    # with the add-on's own words (studio/src/Studio.cs NotOpen), which name its MCP tool listOpenModules.
    $flowsKeys = @('Dh88a0otXEuOfwobLD1OXw*FlowA')
    $tabIdText = " A tabId stops matching once its tab closes or holds another module: Service Studio's listOpenModules gives the current ones."
    function Wrap($result) { [ordered]@{ Environment = $envInfo; Result = $result } }
    function Page($items, $limit) {
        $all = @($items | Where-Object { $null -ne $_ })
        $some = @($all | Select-Object -First $(if ($limit) { [int]$limit } else { $all.Count }))
        [ordered]@{ Total = $all.Count; Returned = $some.Count; Items = $some; CacheAgeSeconds = 0 }
    }
    function Fail-Tool([string]$text) { throw [System.ArgumentException]::new($text) }
    function Find-Module($name) { $mods | Where-Object { $_.Name -eq $name } | Select-Object -First 1 }
    function Answer($name, $a) {
        switch ($name) {
            'status' {
                $conn = @([ordered]@{ Module = $null; Host = $envInfo.Host; DisplayName = $envInfo.DisplayName; User = $envInfo.User; Ready = $true })
                return [ordered]@{ OmlStudio = '999.0.0'; ServiceStudio = '11.55.99.65464'; Port = $Port; Connections = $conn; Capabilities = [ordered]@{}; Tabs = @() }
            }
            'listApplications' {
                $apps = @($mods | ForEach-Object { $_.App } | Sort-Object -Unique)
                if ($a.filter) { $apps = @($apps | Where-Object { $_ -like "*$($a.filter)*" }) }
                return Wrap (Page @($apps | ForEach-Object { $app = $_; [ordered]@{ Name = $app; ApplicationKind = 'CrossDevice'; Key = "app-$app"; Modules = @($mods | Where-Object { $_.App -eq $app } | ForEach-Object { $_.Name }) } }) $a.limit)
            }
            'listModules' {
                # Names and applications match in any case (PowerShell's -eq and -like), as the add-on's do. A look-up of
                # Unlisted fails (a module list that cannot be read): consumers must not take its empty list for "unused".
                if ($a.filter -eq 'Unlisted') { Fail-Tool 'The module list could not be read right now.' }
                if ($script:failModulesOnce) { $script:failModulesOnce = $false; Fail-Tool 'The module list could not be read right now.' }
                $list = @($mods)
                if ($a.application) { $list = @($list | Where-Object { $_.App -eq $a.application }) }
                if ($a.filter) { $list = @($list | Where-Object { $_.Name -like "*$($a.filter)*" }) }
                return Wrap (Page @($list | ForEach-Object { $row = [ordered]@{ Name = $_.Name; Kind = $_.Kind; ESpaceKind = 'WebResponsive'; ApplicationName = $_.App; Version = 3; IsActive = $true
                    UploaderUsername = 'dev@example.com'; UploadDate = '2026-11-30T10:00:00' }
                    if ($a.details) { $row.Key = $_.Key }
                    $row }) $a.limit)
            }
            'getModuleVersions' {
                $m = Find-Module $a.module
                if (-not $m) { Fail-Tool "No module named $($a.module)." }
                $versions = @(3, 2, 1 | ForEach-Object { [ordered]@{ Version = $_; Published = ($_ -eq 3); UploaderUsername = 'dev@example.com'; UploadDate = '2026-11-30T10:00:00'; CommitMessage = "v$_" } })
                return Wrap ([ordered]@{ Module = $m.Name; PublishedVersion = 3; Versions = (Page $versions $a.limit) })
            }
            'getConsumers' {
                if ($a.module -eq 'Unlisted') { return Wrap (Page @() $a.limit) }
                $m = Find-Module $a.module
                if (-not $m) { Fail-Tool "No module named $($a.module)." }
                $rows = @()
                if ($m.Name -eq 'Oml222Theme') { $rows = @([ordered]@{ Name = 'Oml222Flows'; Application = 'Independent Modules'; Key = 'k-flows' }) }
                return Wrap (Page $rows $a.limit)
            }
            'searchPublicElements' {
                $hits = @($elements | Where-Object { (-not $a.text -or $_.Name -like "*$($a.text)*") -and (-not $a.kind -or $_.Kind -eq $a.kind) -and (-not $a.producer -or $_.Producer -eq $a.producer) })
                return Wrap (Page $hits $a.limit)
            }
            'getApplicationDependencies' {
                if (-not ($mods | Where-Object { $_.App -eq $a.application })) { Fail-Tool "No application named $($a.application)." }
                # As the live server: the system application Users, which Oml222Theme references, is not in the list.
                return Wrap @([ordered]@{ Name = 'OutSystems UI'; ApplicationKind = 'CrossDevice'; Key = 'app-oui' }, [ordered]@{ Name = 'OutSystems Charts'; ApplicationKind = 'CrossDevice'; Key = 'app-charts' })
            }
            'getApplicationApi' {
                $app = @($mods | Where-Object { $_.App -eq $a.application } | ForEach-Object { $_.App }) | Select-Object -First 1
                if (-not $app) { Fail-Tool "No application named $($a.application)." }
                $details = [ordered]@{ Name = $app; Description = ''; ApplicationKind = 'CrossDevice'; Revision = 1; IsIsolated = $false; ApplicationUrl = ''
                    FrontOfficeESpaceName = $(if ($app -eq 'Users') { 'Users' } else { $null }); BackOfficeESpaceName = $null; Modules = @() }
                if ($app -eq 'Extensions Lib') {
                    # An older add-on: its Consumes is who uses the application (the reversed answer), and it has no ConsumedBy or ConsumesSource.
                    return Wrap ([ordered]@{ Application = $app; Key = "app-$app"; Url = 'https://mock-env.example.com/BinaryData/'; UrlSource = 'GetApplicationUrl'; Details = $details
                        Exposes = [ordered]@{ Name = $app; ApplicationKind = 'Extension'; APIHash = 'h-ext'; Modules = @() }
                        Consumes = @([ordered]@{ Name = 'Independent Modules'; Key = 'app-im'; ApplicationKind = 'CrossDevice'; APIHash = 'h-im'; Modules = @() }); Problems = @() })
                }
                if ($app -eq 'Users') {
                    $notImplemented = 'The method or operation is not implemented.'
                    # As the add-on on 11.55.99: GetApplicationUrl answers empty, so the address is the front-office module's.
                    return Wrap ([ordered]@{ Application = $app; Key = "app-$app"; Url = 'https://mock-env.example.com/Users/'
                        UrlSource = "the front-office module's address (https://mock-env.example.com/Users/): GetApplicationUrl answered no address of the application's own"
                        Details = $details; Exposes = $null; ConsumedBy = $null; Consumes = $null
                        Problems = @([ordered]@{ Part = 'Exposes'; Reason = $notImplemented }, [ordered]@{ Part = 'ConsumedBy'; Reason = $notImplemented }, [ordered]@{ Part = 'Consumes'; Reason = $notImplemented }) })
                }
                # As the add-on: no front-office module, so no address and a note that says what was observed. ConsumedBy is who
                # uses OutSystems UI (its own modules, the elements used); Consumes what it uses (Users, a system application).
                $usedBy = @([ordered]@{ Name = 'Independent Modules'; Consumer = 'Independent Modules'; Key = 'app-im'; ApplicationKind = 'CrossDevice'; APIHash = 'h-im'
                    Modules = @([ordered]@{ Kind = 'eSpace'; Module = 'OutSystemsUI'; Key = '0c9d8e7f-6a5b-4c3d-9e2f-1a0b9c8d7e6f'; PublicElements = @([ordered]@{ Name = 'Button'; Kind = 'WebBlock'; Description = 'A button.'; CompatibilitySignatureHash = 's1' }) }) })
                $uses = @([ordered]@{ Name = 'Users'; Producer = 'Users'; Key = 'app-Users'; ApplicationKind = 'Reactive'
                    Modules = @([ordered]@{ Kind = 'eSpace'; Module = 'Users'; Key = '5a4b3c2d-1e0f-4a9b-8c7d-6e5f4a3b2c1d'; PublicElements = @([ordered]@{ Name = 'User'; Kind = 'Entity' }) }) })
                return Wrap ([ordered]@{ Application = $app; Key = "app-$app"; Url = $null; UrlNote = "No address: GetApplicationUrl answered none of the application's own, and Service Studio's details name no front-office module for it."
                    Details = $details
                    Exposes = [ordered]@{ Name = $app; ApplicationKind = 'CrossDevice'; APIHash = 'h1'; HasLocalChanges = $false; Modules = @() }; ConsumedBy = $usedBy; Consumes = $uses
                    ConsumesSource = "Each other application's GetApplicationConsumedAPI"
                    Notes = @('1 of the 2 elements have no description: the environment''s public elements (GetPublicElements) are where a description comes from (the API answers never carry one), and they give none for it.')
                    Problems = @() })
            }
            'listChanges' {
                if ("$($a.since)" -match '2001') {
                    # The add-on's module list could not be read: the rows have no application, ApplicationsNote says why (no problem
                    # of the add-on's), and oml's own listModules call fails as well.
                    $script:failModulesOnce = $true
                    $at = (Get-Date).AddMinutes(-5).ToString('s')
                    $rows = @([ordered]@{ Name = 'Oml222Theme'; Key = '1f2e3d4c-5b6a-4978-8695-a4b3c2d1e0f9'; Version = 4; UploaderUsername = 'dev@example.com'; UploadDate = $at; CommitMessage = 'mock' })
                    return Wrap ([ordered]@{ Since = $a.since; Source = 'ListCommits'; Changes = (Page $rows $null); DeveloperOperations = @()
                        ApplicationsNote = "The module list couldn't be read to give each change its application (the server did not answer): the changes are whole, but ApplicationName is empty where ListCommits left it so."
                        Problems = @() })
                }
                # As the provider's ListCommits answers on 11.55.99: the commits carry no ApplicationName (oml places each by its
                # module in the module list). GoneModule is no longer in the module list (deleted since): its application is not known.
                $at = (Get-Date).AddMinutes(-5).ToString('s')
                $rows = @([ordered]@{ Name = 'Oml222Theme'; Version = 3; UploaderUsername = 'dev@example.com'; UploaderName = 'Dev'; UploadDate = $at; CommitMessage = 'mock' },
                          [ordered]@{ Name = 'OutSystemsUI'; Version = 9; UploaderUsername = 'dev@example.com'; UploaderName = 'Dev'; UploadDate = $at; CommitMessage = 'mock' },
                          [ordered]@{ Name = 'GoneModule'; Version = 2; UploaderUsername = 'dev@example.com'; UploaderName = 'Dev'; UploadDate = $at; CommitMessage = 'mock' })
                return Wrap ([ordered]@{ Since = $a.since; Source = 'ListCommits'; Changes = (Page $rows $null); DeveloperOperations = $null
                    Problems = @([ordered]@{ Part = 'DeveloperOperations'; Reason = 'The method or operation is not implemented.' }) })
            }
            'getTrueChange' {
                # Busy: a failure that is not the not-open refusal (its message is oml's answer, whatever the module list says).
                if ($a.module -eq 'Busy') { Fail-Tool 'Service Studio is busy verifying another module: try again shortly.' }
                # As the add-on's NotOpenOrMissing: a plain name no module has has nothing to open. A missing name starting
                # with Old answers as an older add-on did (not open for both); a key or tabId is not open.
                $g = [guid]::Empty
                if ($a.module -notmatch '/' -and -not [guid]::TryParse($a.module, [ref]$g) -and -not (Find-Module $a.module) -and $a.module -notlike 'Old*') {
                    # oml222thme: the add-on's own close matches, in its order (a name inside the word first: OML before Oml222Theme).
                    if ($a.module -eq 'oml222thme') { Fail-Tool "No module named $($a.module) on $($envInfo.Host): there is nothing to open. Close matches: OML, Oml222Theme." }
                    Fail-Tool "No module named $($a.module) on $($envInfo.Host): there is nothing to open. listModules lists the modules there."
                }
                if ($a.module -eq 'Oml222Flows') {
                    # The add-on's answer for an open module: a key its copy lacks is in KeysMissing, with the add-on's own note.
                    $asked = @(if ($a.keys) { $a.keys -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ } })
                    $missing = @($asked | Where-Object { $_ -notin $flowsKeys })
                    $messages = @([ordered]@{ Id = 'W1'; Type = 'Warning'; IsError = $false; Hidden = $false; Message = 'A mock warning.'; ElementKey = $flowsKeys[0]; Element = 'FlowA' })
                    $answer = [ordered]@{ Module = 'Oml222Flows'; Source = 'verified'; Total = 1; Returned = 1; Errors = 0; Warnings = 1; Hidden = 0; KeysAsked = $null; KeysFound = $null; KeysMissing = $null; Note = $null; Messages = $messages }
                    if ($asked.Count) { $answer.KeysAsked = $asked.Count; $answer.KeysFound = $asked.Count - $missing.Count }
                    if ($missing.Count) {
                        $answer.KeysMissing = $missing
                        $answer.Note = "$($missing.Count) of the elements asked for are not in the copy open in Service Studio: it is not the version they were made in (open the changed module in Service Studio, then ask again)."
                    }
                    return Wrap $answer
                }
                Fail-Tool ("$($a.module) isn't open in Service Studio (signed in to $($envInfo.Host)). Open it first." + $(if ($a.module -match '/') { $tabIdText } else { '' }))
            }
            'getFlowLayout' {
                # As the add-on on 11.55.99: --flows keeps the flows a name matches (path, path without '/', or the last part)
                # and refuses only when none matches. The comment's text has line breaks (a blank line too).
                if ($a.module -ne 'Oml222Flows') { Fail-Tool "$($a.module) isn't open in Service Studio (signed in to $($envInfo.Host)). Open it first." }
                $only = @(if ($a.flows) { $a.flows -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ } })
                $flowRows = @(foreach ($path in '/RouteKind', '/Other') {
                    if ($only.Count -and -not ($only | Where-Object { $_ -eq $path -or $_.TrimStart('/') -eq $path.TrimStart('/') })) { continue }
                    $nodes = @([ordered]@{ Index = 0; Kind = 'Start'; Name = 'Start'; X = 100; Y = 100; Width = $null; Height = $null; Targets = @(1) },
                               [ordered]@{ Index = 1; Kind = 'End'; Name = 'End'; X = 100; Y = 900; Width = $null; Height = $null; Targets = @() })
                    $comments = @([ordered]@{ Index = 2; X = 900; Y = 100; Width = $null; Height = $null; EstimatedWidth = 800; EstimatedHeight = 1020
                        Text = "This action runs when ready.`n`nDo:`n- Initialize components;"; LinksTo = @(0) })
                    [ordered]@{ Path = $path; Nodes = $nodes; Comments = $comments } })
                if ($only.Count -and $flowRows.Count -eq 0) { Fail-Tool "Oml222Flows has no logic flow $($only -join ', '). Names are paths or action names, as getFlowLayout's Path gives them (`"/Customer_CreateOrUpdate`"); leave flows empty for every flow." }
                return Wrap ([ordered]@{ Module = 'Oml222Flows'; FlowCount = $flowRows.Count; NodeCount = 2 * $flowRows.Count; CommentCount = $flowRows.Count; Units = 'mock'
                    SizeNote = 'The model holds no width or height for a node or a note, so Width and Height are null; a note''s estimate comes from its text the way layoutFlows places it.'; Flows = $flowRows })
            }
        }
        throw [System.MissingMethodException]::new()
    }

    Set-Content -LiteralPath $ReadyFile -Value 'ready'
    try {
        while ($listener.IsListening) {
            $pending = $listener.GetContextAsync()
            while (!$pending.IsCompleted) { Start-Sleep -Milliseconds 10 }
            $context = $pending.GetAwaiter().GetResult(); $request = $context.Request; $response = $context.Response
            $code = 200; $body = $null
            try {
                if ($request.HttpMethod -ne 'POST' -or $request.Url.AbsolutePath -ne '/mcp') { $code = 404 }
                elseif ($request.Headers['Authorization'] -cne 'Bearer mock-addin-token') { $code = 401 }
                else {
                    $reader = [IO.StreamReader]::new($request.InputStream); $text = $reader.ReadToEnd(); $reader.Dispose()
                    $msg = $text | ConvertFrom-Json -AsHashtable
                    if (-not $msg.ContainsKey('id')) { $code = 202 }
                    elseif ($msg.method -eq 'initialize') {
                        $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ protocolVersion = '2025-06-18'; capabilities = @{ tools = @{} }; serverInfo = @{ name = 'oml-studio'; version = '999.0.0' } } }
                    }
                    elseif ($msg.method -eq 'tools/list') {
                        $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ tools = @($tools.Keys | ForEach-Object { $props = @{}; foreach ($p in $tools[$_]) { $props[$p] = @{ type = 'string' } }
                            @{ name = $_; description = ''; inputSchema = @{ type = 'object'; properties = $props } } }) } }
                    }
                    elseif ($msg.method -eq 'tools/call') {
                        $name = $msg.params.name
                        try {
                            if (-not $tools.Contains($name)) { throw [System.MissingMethodException]::new() }
                            foreach ($arg in @($msg.params.arguments.Keys)) {
                                if ($arg -notin $tools[$name]) { Add-Content -LiteralPath $ProblemFile -Value "$name does not take $arg"; throw "argument $arg" }
                            }
                            $result = Answer $name $msg.params.arguments
                            $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ content = @(@{ type = 'text'; text = ($result | ConvertTo-Json -Depth 20 -Compress) }); isError = $false } }
                        } catch [System.ArgumentException] {
                            $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ content = @(@{ type = 'text'; text = $_.Exception.Message }); isError = $true } }
                        } catch [System.MissingMethodException] {
                            $body = @{ jsonrpc = '2.0'; id = $msg.id; error = @{ code = -32602; message = "Unknown tool: $name" } }
                        }
                    }
                    else { $body = @{ jsonrpc = '2.0'; id = $msg.id; error = @{ code = -32601; message = "Method not found: $($msg.method)" } } }
                }
            } catch {
                Add-Content -LiteralPath $ProblemFile -Value "$($request.HttpMethod) $($request.Url): $_"
                $code = 418
            }
            $response.StatusCode = $code
            if ($body) {
                $bytes = [Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Depth 30 -Compress))
                $response.ContentType = 'application/json'
                $response.OutputStream.Write($bytes, 0, $bytes.Length)
            }
            $response.Close()
        }
    } finally { $listener.Stop() }
    return
}
$listener = [System.Net.HttpListener]::new()
foreach ($p in 0..1) { $listener.Prefixes.Add("http://127.0.0.1:$($Port + $p)/") }
$listener.Start()
$token = 'mock-token-1'
$opened = @{}      # module key -> times openModule was called (the first answers "opening")
$queried = @{}     # port offset -> runQuery calls of Orders (scenario traps: the first one fails)
function Row($key, $tab, $name, [bool]$open, [bool]$ref = $false, [string]$version = '1') {
    $r = [ordered]@{ key = $key; name = $name; kind = 'eSpace'; version = $version; isOpen = $open; isReference = $ref; moduleType = 'Reactive' }
    if ($tab) { $r.tabId = $tab; $r.isSelected = $false }
    $r
}
function OpenRows([int]$mode) {
    # Contract 1 lists a loaded reference too; contract 2 one row per open tab (two tabs here, so both list two rows).
    $rows = if ($mode -eq 0) { @((Row 'k-orders' 't-1' 'Orders' $true), (Row 'k-theme' $null 'SharedTheme' $false $true)) }
            else { @((Row 'k-orders' 't-1' 'Orders' $true), (Row 'k-customers' 't-3' 'Customers' $true)) }
    if ($Scenario -eq 'traps') {
        if ($mode -eq 0) { $rows = @((Row 'k-orders-ref' $null 'Orders' $false $true '0')) + $rows }
        $rows += (Row 'k-locked' 't-4' 'Locked' $true $false $(if ($mode -eq 1) { '0' } else { '1' }))
        if ($mode -eq 1) { $rows += (Row 'k-fresh' 't-5' 'Fresh' $true $false '0'); $rows += (Row 'k-copied' 't-6' 'Copied' $true $false '0') }
    }
    if ($mode -eq 1 -and $opened['k-shop'] -ge 2) { $rows += (Row 'k-shop' 't-2' 'Shop' $true) }
    if ($mode -eq 1 -and $OpenedFile -and (Test-Path -LiteralPath $OpenedFile)) {
        $tab = 10
        # Version 0, as Service Studio shows a file it opened (the live batch publish of 2026-12-04): the publish still succeeds.
        foreach ($n in @(Get-Content -LiteralPath $OpenedFile | ForEach-Object { $_.Trim() } | Where-Object { $_ } | Select-Object -Unique)) { $tab++; $rows += (Row "k-$n" "t-$tab" $n $true $false '0') }
    }
    if ($mode -eq 0) { foreach ($r in $rows) { $r.Remove('tabId'); $r.Remove('isSelected') } }
    else { foreach ($r in $rows) { $r.Remove('isReference') } }   # contract 2 and later list no reference rows
    , $rows
}
$catalog = @(
    @{ key = 'app-shop'; name = 'Shop App'; modules = @(@{ key = 'k-shop'; name = 'Shop'; moduleType = 'Reactive'; lastChangedBy = 'ana' }) }
    @{ key = 'app-orders'; name = 'Order Management'; modules = @(@{ key = 'k-orders'; name = 'Orders'; moduleType = 'Reactive'; lastChangedBy = 'rui' }) }
    @{ key = 'app-twins'; name = 'Twins'; modules = @(@{ key = 'k-twin-1'; name = 'Twin'; moduleType = 'Reactive' }, @{ key = 'k-twin-2'; name = 'twin'; moduleType = 'Service' }) }
)
function Problem([string]$text) { Add-Content -LiteralPath $ProblemFile -Value $text; throw $text }
function ToolResult($value) { @{ content = @(@{ type = 'text'; text = ($value | ConvertTo-Json -Depth 10 -Compress) }); isError = $false } }
function ToolError([string]$text) { @{ content = @(@{ type = 'text'; text = $text }); isError = $true } }

Set-Content -LiteralPath $ReadyFile -Value 'ready'
try {
    while ($listener.IsListening) {
        $pending = $listener.GetContextAsync()
        while (!$pending.IsCompleted) { Start-Sleep -Milliseconds 20 }
        $context = $pending.GetAwaiter().GetResult(); $request = $context.Request; $response = $context.Response
        $mode = $request.Url.Port - $Port
        $reader = [IO.StreamReader]::new($request.InputStream); $text = $reader.ReadToEnd(); $reader.Dispose()
        $rpc = $null; $result = $null; $rpcError = $null
        try {
            if ($request.HttpMethod -ne 'POST' -or $request.Url.AbsolutePath -ne '/mcp') { Problem "$($request.HttpMethod) $($request.Url.AbsolutePath)" }
            $rpc = $text | ConvertFrom-Json -AsHashtable
            switch ($rpc.method) {
                'initialize' {
                    $result = @{ protocolVersion = '2025-06-18'; capabilities = @{ tools = @{} }; serverInfo = @{ name = 'outsystems-studio'; version = '0.0.1' } }
                    if ($mode -eq 1) { $result.instructions = "Service Studio 11.55.101.65529, MCP contract 3.`nGet the latest skill at https://github.com/OutSystems/outsystems11-mcp." }
                }
                'notifications/initialized' { }
                'tools/list' {
                    $names = if ($mode -eq 0) { @('createSessionToken', 'listApps', 'runQuery', 'omlPublish') } else { @('createSessionToken', 'listOpenModules', 'searchApps', 'openModule', 'closeModule', 'runQuery', 'omlPublish') }
                    $contractText = 'Asks the user to approve this agent and, once approved, returns a new session token to pass as the sessionToken argument of every other tool call. Pass ''clientName'' with your own agent/application name so the user can identify who is asking. This server speaks MCP contract 3.'
                    $result = @{ tools = @($names | ForEach-Object {
                        $t = @{ name = $_; inputSchema = @{ type = 'object' } }
                        if ($_ -eq 'createSessionToken' -and $mode -eq 1) { $t.description = $contractText }
                        $t }) }
                }
                'tools/call' {
                    $tool = $rpc.params.name; $arguments = $rpc.params.arguments
                    Add-Content -LiteralPath $CallLog -Value "$mode $tool"
                    if ($tool -eq 'createSessionToken') { $result = @{ content = @(@{ type = 'text'; text = $token }); isError = $false }; break }
                    if ($arguments.sessionToken -cne $token) { Problem "$tool without the session token" }
                    $input = $arguments.input
                    $known = if ($mode -eq 0) { @('listApps', 'runQuery', 'omlPublish') } else { @('listOpenModules', 'searchApps', 'openModule', 'closeModule', 'runQuery', 'omlPublish') }
                    if ($tool -notin $known) { $rpcError = @{ code = -32602; message = "Unknown tool: $tool" }; break }
                    switch ($tool) {
                        'listApps' { if ($null -ne $input) { Problem 'listApps takes no input' }; $result = ToolResult @{ apps = (OpenRows 0) } }
                        'listOpenModules' { if ($null -ne $input) { Problem 'listOpenModules takes no input' }; $result = ToolResult @{ modules = (OpenRows 1) } }
                        'searchApps' {
                            if ($input.environment -and $input.environment -ne 'dev.example.com') { $result = ToolError "NOT_LOGGED_IN: No Service Studio window is logged in to '$($input.environment)'. Logged in: dev.example.com."; break }
                            $words = "$($input.search)".ToLowerInvariant().Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
                            $apps = @(foreach ($a in $catalog) {
                                $mods = @(foreach ($m in $a.modules) {
                                    $hay = "$($m.name) $($a.name)".ToLowerInvariant()
                                    if (@($words | Where-Object { $hay -notlike "*$_*" }).Count -eq 0) {
                                        $row = $m.Clone()
                                        $isOpen = $m.key -eq 'k-orders' -or ($m.key -eq 'k-shop' -and $opened['k-shop'] -ge 2)
                                        $row.isOpen = $isOpen
                                        if ($isOpen) { $row.tabIds = @($(if ($m.key -eq 'k-orders') { 't-1' } else { 't-2' })) }
                                        $row
                                    }
                                })
                                if ($mods.Count -gt 0) { @{ key = $a.key; name = $a.name; modules = $mods } }
                            })
                            $message = if ($apps.Count -eq 0) { "No module matches '$($input.search)'. Close names: Shop, Orders." } else { '' }
                            $result = ToolResult @{ environment = 'dev.example.com'; apps = $apps; hasMore = $false; message = $message }
                        }
                        'openModule' {
                            if ($input.moduleKey -ne 'k-shop') { $result = ToolError "INVALID_ARGUMENT: '$($input.moduleKey)' is not a module key searchApps lists."; break }
                            $opened['k-shop'] = 1 + [int]$opened['k-shop']
                            $result = if ($opened['k-shop'] -lt 2) { ToolResult @{ status = 'opening'; message = 'Service Studio is downloading Shop.' } }
                                      else { ToolResult @{ status = 'opened'; message = 'Opened Shop.'; module = (Row 'k-shop' 't-2' 'Shop' $true) } }
                        }
                        'runQuery' {
                            $open = @((OpenRows $mode) | Where-Object { $_.isOpen } | ForEach-Object { $_.name; $_.tabId; $_.key })
                            if ($input.eSpaceName -notin $open) { $result = ToolError "MODULE_NOT_LOADED: No open module matches '$($input.eSpaceName)'."; break }
                            # studio-timeouts-check: a query with the comment "# OMLTOOL:<CODE>" fails as Service Studio's OML tools fail, with that
                            # OML_TOOL_ code; "# OMLHANG" holds the answer back for 60 s (Service Studio stuck).
                            if ("$($input.query)" -match 'OMLTOOL:(\w+)') { $result = ToolError "OML_TOOL_$($Matches[1]): simulated by the mock."; break }
                            if ("$($input.query)" -match 'OMLHANG') { Start-Sleep -Seconds 60 }
                            if ($Scenario -eq 'traps' -and $input.eSpaceName -eq 'Orders' -and 1 -eq ($queried[$mode] = 1 + [int]$queried[$mode])) {
                                $result = ToolError "OML not found: C:\Users\dev\AppData\Local\Temp\ServiceStudio.MCPServer\r$mode-in.oml"; break
                            }
                            $result = ToolResult @{ data = @{ Root = @{ Name = $input.eSpaceName } } }
                        }
                        'omlPublish' {
                            $open = @((OpenRows $mode) | Where-Object { $_.isOpen } | ForEach-Object { $_.name })
                            if ($input.eSpaceName -notin $open) { $result = ToolError "MODULE_NOT_LOADED: No open module matches '$($input.eSpaceName)'."; break }
                            # studio-timeouts-check: Service Studio's own write timeout fired on this module's publish.
                            if ($input.eSpaceName -eq 'Customers') { $result = ToolError 'OML_TOOL_TIMEOUT'; break }
                            $result = if ($input.eSpaceName -eq 'Locked') {
                                ToolResult @{ published = $false; status = 'blocked'; reason = 'Publishing requires a write permission the user has not granted. Ask the user to publish from Service Studio, or to allow automatic merge and publish in the MCP Server dialog.'; messages = @() } }
                            elseif ($input.eSpaceName -eq 'Copied') {
                                ToolResult @{ published = $false; status = 'error'; reason = 'A concurrent publication was detected.'; messages = @('A concurrent publication was detected') } }
                            else { ToolResult @{ published = $true; status = 'success'; reason = ''; messages = @('Uploading', 'Compiling', 'Deploying', 'Done') } }
                        }
                        default { Problem "unexpected tool $tool" }
                    }
                }
                default { Problem "unexpected method $($rpc.method)" }
            }
        }
        catch { if (-not $rpcError) { $rpcError = @{ code = -32000; message = "mock: $_" } } }
        if ($null -eq $rpc -or $null -eq $rpc.id) { $response.StatusCode = 202; $response.Close(); continue }
        $reply = @{ jsonrpc = '2.0'; id = $rpc.id }
        if ($rpcError) { $reply.error = $rpcError } else { $reply.result = $result }
        $bytes = [Text.Encoding]::UTF8.GetBytes(($reply | ConvertTo-Json -Depth 12 -Compress))
        $response.ContentType = 'application/json'
        $response.OutputStream.Write($bytes, 0, $bytes.Length)
        $response.Close()
    }
}
finally { $listener.Stop() }
