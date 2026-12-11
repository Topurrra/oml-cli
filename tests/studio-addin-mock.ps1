# A local stand-in for oml's part inside Service Studio (studio/, `oml studio start`), for tests/studio-addin-check.ps1.
# The tool names, arguments and result shapes follow its tools/list and answers on a real Service Studio:
# {"Environment": {...}, "Result": {"Total", "Returned", "Note", "Items", "CacheAgeSeconds"}}, getModuleVersions with its
# list under Versions, getApplicationDependencies with Result a list, downloadModule with Path, Bytes, Sha256, Version,
# VersionId, IsPublishedVersion; downloadModules with Result.Modules a page of rows (Name, Key, Application, Status,
# Version, VersionId, Path, Sha256, Reason); getConsumers modules / getElementConsumers elements with Result.Modules or
# Result.Elements, each row with its own Consumers page; StudioFlags on application rows.
# Three servers on three ports: $Port the current one (status OmlStudio = $Version), $Port+1 an older one (0.18.0: no
# getApplicationDependencies, no downloadModules, no refresh, modules or elements arguments), $Port+2 a Service Studio not
# signed in. Every request needs "Authorization: Bearer $Token" (else 401). The environment is read from $StateFile on
# every request (the check edits it): modules {Name, Key, App, Version, Published, Fixture, and optionally AppKey, AppFlag,
# Kind, FreshVersion (the version listModules gives with refresh: true only: one published after the kept list), KeptVersion
# (the newest version getModuleVersions gives without refresh: true: a list kept from before a publish) and
# NoVersion (listModules gives no version), Hidden (listModules leaves it out but counts it in Total: a list cut short)};
# changesNoApp: listChanges rows and operations carry no ApplicationName (as ListCommits answers); elements may have KeptConsumers (the list getElementConsumers answers from what
# it keeps, CacheAgeSeconds 42, unless refresh: true); a module's file is $OmlDir/<Fixture> when it has one, else a short text. Each download is a line
# "<Name> <version>" in $DownloadLog. A list answers CacheAgeSeconds 42, or null when refresh: true was passed. listModules
# answers as server-sent events (as an MCP server may); a write tool, an argument the tool does not take, or a request of
# the wrong shape is written to $ProblemFile, so the check fails with the reason. forgetKept (on $Port, unless the state
# has noForget: an add-on older than it) writes its time to "$StateFile.forget": a kept answer (age 42 s) fetched before
# that time is dropped, so the call answers as with refresh: true. While "$StateFile.calls" exists, each tools/call on $Port
# adds a line "<tool> refresh=<value sent>" to it.
param([int]$Port, [string]$Token, [string]$ReadyFile, [string]$ProblemFile, [string]$StateFile, [string]$OmlDir, [string]$DownloadLog, [string]$Version)
$ErrorActionPreference = 'Stop'
$listener = [System.Net.HttpListener]::new()
foreach ($p in 0..2) { $listener.Prefixes.Add("http://127.0.0.1:$($Port + $p)/") }
$listener.Start()
$readTools = [ordered]@{
    status = @(); listApplications = @('filter', 'limit', 'refresh'); listModules = @('filter', 'application', 'details', 'limit', 'refresh')
    getModuleVersions = @('module', 'limit', 'refresh'); getConsumers = @('module', 'modules', 'job', 'limit', 'refresh')
    getElementConsumers = @('element', 'elements', 'producer', 'kind', 'job', 'limit', 'refresh', 'countUsages'); searchPublicElements = @('text', 'kind', 'producer', 'limit', 'refresh')
    getApplicationDependencies = @('application', 'refresh'); listReferenceable = @('module', 'filter', 'limit', 'refresh'); downloadModule = @('module', 'version', 'outputDir', 'refresh')
    downloadModules = @('applications', 'modules', 'all', 'version', 'outputDir', 'changedOnly', 'workers', 'job', 'refresh', 'limit')
    downloadApplication = @('application', 'outputDir')
    getFlowLayout = @('module', 'flows')
    getTrueChange = @('module', 'keys', 'cachedOnly'); checkJavaScript = @('items')
    getApplicationApi = @('application', 'refresh'); listChanges = @('since', 'limit', 'refresh'); forgetKept = @('before')
}
$newArgs = @('refresh', 'modules', 'elements', 'job', 'countUsages')
$writeTools = @('openModule', 'closeModule', 'closeDialog', 'addDependency', 'uploadModules', 'createApplication', 'updateApplication', 'createModule', 'cloneModule', 'moveModule', 'convertModule', 'setReferenceTenantIdentifier', 'layoutFlows')
$envInfo = [ordered]@{ Host = 'mock-env.example.com'; DisplayName = 'mock-env.example.com'; User = 'dev@example.com' }

# The tools and arguments a server on this port has.
function Tools($mode) {
    $t = [ordered]@{}
    foreach ($k in $readTools.Keys) {
        if ($mode -eq 1 -and $k -in 'getApplicationDependencies', 'downloadModules', 'downloadApplication', 'getFlowLayout', 'getTrueChange', 'checkJavaScript', 'getApplicationApi', 'listChanges', 'forgetKept') { continue }
        if ($k -eq 'forgetKept' -and (Get-Content -LiteralPath $StateFile -Raw | ConvertFrom-Json).noForget) { continue }
        $t[$k] = @($readTools[$k] | Where-Object { -not ($mode -eq 1 -and $_ -in $newArgs) })
    }
    foreach ($k in $writeTools) { $t[$k] = @('module') }
    $t
}
function Page($items, $limit, $a) {
    $all = @($items); $n = if ($limit) { [int]$limit } else { $all.Count }
    $some = @($all | Select-Object -First $n)
    $page = [ordered]@{ Total = $all.Count; Returned = $some.Count; Note = $(if ($all.Count -gt $some.Count) { "The first $($some.Count) of $($all.Count)." } else { $null }); Items = $some }
    if ($a) { $page.CacheAgeSeconds = $(if ($a.refresh) { $null } else { 42 }) }
    $page
}
function Wrap($result) { [ordered]@{ Environment = $envInfo; Result = $result } }
# An application's key: AppKey on its modules when the state gives one (a real OutSystems key), else app-<name>.
function AppKey($module) { if ($module.AppKey) { $module.AppKey } else { "app-$($module.App)" } }
function Fail-Tool($text) { throw [System.ArgumentException]::new($text) }
function Find-Module($mods, $name) { $mods | Where-Object { $_.Name -eq $name -or $_.Key -eq $name } | Select-Object -First 1 }
# A module no open tab matches, as the add-on's NotOpenOrMissing refuses it: a plain name the state lacks has nothing to open;
# a module it has, a key or a tabId is not open ($wording). A missing name starting with Old answers as an older add-on did
# (not open for both), so oml's own look-up in the module list is tested too.
function Not-Open($mods, $module, $wording) {
    $g = [guid]::Empty
    if ($module -notmatch '/' -and -not [guid]::TryParse($module, [ref]$g) -and -not (Find-Module $mods $module) -and $module -notlike 'Old*') {
        Fail-Tool "No module named $module on $($envInfo.Host): there is nothing to open. listModules lists the modules there."
    }
    Fail-Tool $wording
}
function Consumers-Of($mods, $name, $limit, $a) { Page @($mods | Where-Object Name -ne $name | Sort-Object Name | ForEach-Object { [ordered]@{ Name = $_.Name; Key = $_.Key; Application = $_.App } }) $limit $a }
# The version a download takes: published (none: $null) or latest.
function Pick-Version($m, $choice) { if ($choice -eq 'latest') { $m.Version } elseif ($m.Published) { $m.Published } else { $null } }
function Save-Module($m, $v, $path) {
    if ($m.Fixture) { Copy-Item -LiteralPath (Join-Path $OmlDir $m.Fixture) $path -Force } else { [IO.File]::WriteAllText($path, "mock module $($m.Name) version $v") }
    Add-Content -LiteralPath $DownloadLog -Value "$($m.Name) $v"
    (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Invoke-Tool($name, $a, $mode, $state) {
    $mods = @($state.modules)
    # What forgetKept dropped: a kept answer is 42 s old, so one fetched before the time it was given is fetched now.
    $forget = "$StateFile.forget"
    if ($mode -eq 0 -and $name -ne 'forgetKept' -and (Test-Path -LiteralPath $forget) -and [datetime]::Parse((Get-Content -LiteralPath $forget -Raw).Trim(), [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind) -gt (Get-Date).ToUniversalTime().AddSeconds(-42)) { $a['refresh'] = $true }
    switch ($name) {
        'forgetKept' {
            # ConvertFrom-Json may have made the text a DateTime already.
            $t = if ($a.before -is [datetime]) { $a.before.ToUniversalTime() } else { [datetime]::Parse("$($a.before)", [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]'AssumeUniversal, AdjustToUniversal') }
            Set-Content -LiteralPath $forget -Value $t.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
            return [ordered]@{ Before = $t.ToString('o', [Globalization.CultureInfo]::InvariantCulture); Dropped = 3; Kept = 0 }
        }
        'status' {
            $conn = [Collections.ArrayList]::new()
            if ($mode -ne 2) { [void]$conn.Add([ordered]@{ Module = $null; Host = $envInfo.Host; DisplayName = $envInfo.DisplayName; User = $envInfo.User; Ready = $true }) }
            # The state file may set the running build and what its probe says (the update canary check edits both).
            $build = if ($state.studioVersion) { $state.studioVersion } else { '11.55.98.65437' }
            $caps = [ordered]@{}; if ($state.capabilities) { foreach ($p in $state.capabilities.PSObject.Properties) { $caps[$p.Name] = $p.Value } }
            $s = [ordered]@{ ServiceStudio = $build; Port = $Port; Connections = $conn; Capabilities = $caps; Tabs = [Collections.ArrayList]::new(); Extra = 'ignored' }
            if ($mode -eq 1) { $s.Bridge = '0.18.0-mock' } else { $s.OmlStudio = $Version }
            return $s
        }
        'listApplications' {
            # A module with Fresh was created after the kept list: listed only when refresh: true is passed.
            $apps = @($mods | Where-Object { -not $_.Fresh -or $a.refresh } | ForEach-Object { $_.App } | Where-Object { $_ } | Sort-Object -Unique)
            if ($a.filter) { $apps = @($apps | Where-Object { $_ -like "*$($a.filter)*" }) }
            $items = @($apps | ForEach-Object { $app = $_; $first = @($mods | Where-Object App -eq $app)[0]
                $row = [ordered]@{ Name = $app; ApplicationKind = 'CrossDevice'; Key = (AppKey $first); Modules = @($mods | Where-Object App -eq $app | ForEach-Object Name | Sort-Object) }
                # Service Studio's ownership predicates that are true for it (PlatformApps.Flagged reads them); [] the user's own.
                # Assigned as a string[] directly: $( ) or an if-expression would unwrap a one-item array into a string.
                [string[]]$flags = @(); if ($first.AppFlag) { $flags = [string[]]@($first.AppFlag) }
                $row['StudioFlags'] = $flags
                $row })
            return Wrap (Page $items $a.limit $a)
        }
        'listModules' {
            $list = @($mods | Where-Object { -not $_.Fresh -or $a.refresh } | Sort-Object Name)
            if ($a.application) { $list = @($list | Where-Object { $_.App -eq $a.application }) }
            if ($a.filter) { $list = @($list | Where-Object { $_.Name -like "*$($a.filter)*" }) }
            $hiddenCount = @($list | Where-Object { $_.Hidden }).Count
            $list = @($list | Where-Object { -not $_.Hidden })
            $items = @($list | ForEach-Object {
                $row = [ordered]@{ Name = $_.Name; Kind = $(if ($_.Kind) { $_.Kind } else { 'Espace' }); ESpaceKind = 'CrossDevice'; ApplicationName = $(if ($_.App) { $_.App } else { $null }); Version = $(if ($_.NoVersion) { $null } elseif ($a.refresh -and $_.FreshVersion) { $_.FreshVersion } else { $_.Version }); IsActive = $true
                                   UploadDate = '2026-11-08T23:34:56.0230000+04:00'; UploaderUsername = 'dev@example.com'; NewField = 1; StudioFlags = @() }
                if ($a.details) { $row.Description = ''; $row.Key = $_.Key; $row.ApplicationKey = (AppKey $_) }
                $row })
            $page = Page $items $a.limit $a
            $page.Total += $hiddenCount
            return Wrap $page
        }
        'getModuleVersions' {
            $m = $mods | Where-Object Name -eq $a.module
            if (-not $m) { Fail-Tool "No module named $($a.module)." }
            # KeptVersion: the newest version of the list oml studio kept (a publish since is missing) unless refresh: true.
            $top = if ($m.KeptVersion -and -not $a.refresh) { $m.KeptVersion } else { $m.Version }
            $items = @($top..1 | ForEach-Object { [ordered]@{ Version = $_; UploadDate = "2026-11-0$([math]::Min($_, 9))T10:00:00Z"; UploaderUsername = 'dev@example.com'; UploaderName = 'Dev'; CommitMessage = "v$_"; Published = ($_ -eq $m.Published) } })
            # As the add-on answers: the age beside the page (Result.CacheAgeSeconds), the page's own CacheAgeSeconds null.
            $page = Page $items $a.limit $null; $page.CacheAgeSeconds = $null
            return Wrap ([ordered]@{ Module = $m.Name; PublishedVersion = $m.Published; CacheAgeSeconds = $(if ($a.refresh) { $null } else { 42 }); Versions = $page })
        }
        'getConsumers' {
            if ($a.modules) {
                $rows = @(($a.modules -split ',') | ForEach-Object {
                    $m = Find-Module $mods $_.Trim()
                    if (-not $m) { [ordered]@{ Name = $_.Trim(); Status = 'failed'; Reason = "No module named $($_.Trim())." } }
                    else { [ordered]@{ Name = $m.Name; Key = $m.Key; Application = $m.App; Consumers = (Consumers-Of $mods $m.Name $a.limit $a) } } })
                return Wrap ([ordered]@{ Selected = $rows.Count; Reached = $rows.Count; Failed = @($rows | Where-Object { $_.Status }).Count; Seconds = 0; Note = 'mock'; Unreached = $null; Modules = (Page $rows $null $null) })
            }
            if (-not ($mods | Where-Object Name -eq $a.module)) { Fail-Tool "No module named $($a.module)." }
            return Wrap (Consumers-Of $mods $a.module $a.limit $a)
        }
        'getFlowLayout' {
            # Busy: a failure that is neither not open nor about --flows; Reg's flows are /Act only.
            if ($a.module -eq 'Busy') { Fail-Tool 'Service Studio is busy verifying another module: try again shortly.' }
            if ($a.module -ne 'Reg') { Not-Open $mods $a.module "$($a.module) is not open in Service Studio." }
            $missingFlows = @(@(if ($a.flows) { $a.flows -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ } }) | Where-Object { $_ -ne '/Act' -and $_ -ne 'Act' })
            # As the add-on: every name must match a flow (one that matches does not let a typo through), and the refusal lists the flows.
            if ($missingFlows.Count) { Fail-Tool "Reg has no logic flow $($missingFlows -join ', '). Names are paths or flow names, as getFlowLayout's Path gives them (`"/Customer_CreateOrUpdate`"); its 1 flow: /Act. Leave flows empty for every flow." }
            $nodes = @([ordered]@{ Index = 0; Kind = 'Start'; Name = 'Start'; X = 3196; Y = 800; Width = $null; Height = $null; Targets = @(1) },
                       [ordered]@{ Index = 1; Kind = 'End'; Name = 'End'; X = 3196; Y = 2600; Width = $null; Height = $null; Targets = @() })
            $comments = @([ordered]@{ Index = 2; X = 800; Y = 800; Width = $null; Height = $null; EstimatedWidth = 800; EstimatedHeight = 495; Text = 'Starts here'; LinksTo = @(0) })
            return Wrap ([ordered]@{ Module = 'Reg'; FlowCount = 1; NodeCount = 2; CommentCount = 1; Units = 'mock'; SizeNote = 'The model holds no width or height.'
                                     Flows = @([ordered]@{ Path = '/Act'; Nodes = $nodes; Comments = $comments }) })
        }
        'getElementConsumers' {
            # Elements the check defines in its state (Name, Producer, Extension, Consumers {Name, App, Usages}): the add-on's own shapes.
            if ($a.element -and $state.elements) {
                # Kind: Service Studio's (Action is a server action; ClientAction, WebBlock, ...), Action when the state gives none; kind filters by it.
                $found = @($state.elements | Where-Object { $_.Name -eq $a.element -and (-not $a.producer -or $_.Producer -eq $a.producer) -and (-not $a.kind -or $(if ($_.Kind) { $_.Kind } else { 'Action' }) -eq $a.kind) })
                if ($found.Count -gt 1) { Fail-Tool "$($found.Count) public elements match: $(($found | ForEach-Object { "$($_.Name) in $($_.Producer)" }) -join '; '). Pass the producer (and kind, if one producer has several) of the one you mean." }
                if ($found.Count -eq 1) {
                    $e = $found[0]; $described = "$($e.Name) ($(if ($e.Kind) { $e.Kind } else { 'Action' })) in $($e.Producer)"
                    if ($e.Extension) { Fail-Tool "$described comes from an extension, which oml studio can't cover." }
                    if ($a.countUsages) {
                        $rows = @($e.Consumers | ForEach-Object { [ordered]@{ Name = $_.Name; Key = "k-$($_.Name)"; Application = $_.App; Usages = [int]$_.Usages; ReadFrom = 'published' } })
                        return Wrap ([ordered]@{ Element = $described; ReadFrom = 'published'; Searched = $rows.Count; Using = @($rows | Where-Object { $_.Usages -gt 0 }).Count; Note = 'mock'
                                                 Consumers = (Page $rows $a.limit $null); Unchecked = $(if ($e.Unchecked) { ,@($e.Unchecked | ForEach-Object { [ordered]@{ Name = $_; Reason = 'not searched within 120 s' } }) } else { $null }) })
                    }
                    $kept = -not $a.refresh -and $null -ne $e.PSObject.Properties['KeptConsumers']
                    $rows = @($(if ($kept) { $e.KeptConsumers } else { $e.Consumers }) | ForEach-Object { [ordered]@{ Name = $_.Name; Key = "k-$($_.Name)"; Application = $_.App } })
                    return Wrap ([ordered]@{ Element = $described; ReadFrom = 'published'; CacheAgeSeconds = $(if ($kept) { 42 } elseif ($a.refresh) { $null } else { 0 }); Note = 'mock'; Consumers = (Page $rows $a.limit $null) })
                }
            }
            if ($a.elements) {
                $rows = @(($a.elements -split ',') | ForEach-Object {
                    $e = $_.Trim()
                    # An element of the state with KeptConsumers: its row answered from what oml studio kept (42 s old) unless refresh: true.
                    $known = @($state.elements | Where-Object { $_.Name -eq $e -and $_.PSObject.Properties['KeptConsumers'] })
                    if ($known.Count -eq 1) {
                        $kept = -not $a.refresh
                        $list = @($(if ($kept) { $known[0].KeptConsumers } else { $known[0].Consumers }) | ForEach-Object { [ordered]@{ Name = $_.Name; Key = "k-$($_.Name)"; Application = $_.App } })
                        $page = Page $list $a.limit $null; $page.CacheAgeSeconds = $(if ($kept) { 42 } else { $null })
                        [ordered]@{ Element = "$e (Action) in $($known[0].Producer)"; Producer = $known[0].Producer; Kind = 'Action'; ReadFrom = 'published'; Consumers = $page }
                    }
                    elseif ($e -ne 'GetOrders') { [ordered]@{ Element = $e; Status = 'failed'; Reason = "No module exposes a public element named $e. searchPublicElements finds names that are close." } }
                    else { [ordered]@{ Element = 'GetOrders (Action) in Reg'; Producer = 'Reg'; Kind = 'Action'; ReadFrom = 'published'; Consumers = (Page @([ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; Application = 'Shop: Main*.' }) $a.limit $null) } } })
                return Wrap ([ordered]@{ Selected = $rows.Count; Reached = $rows.Count; Failed = @($rows | Where-Object { $_.Status }).Count; Seconds = 0; Note = 'mock'; Unreached = $null; Elements = (Page $rows $null $null) })
            }
            # The add-on's own words (Studio.ElementConsumers.cs NoPublicElement), MCP tool names included: oml's CLI gives its commands instead.
            $nameTail = '. searchPublicElements (oml studio search) finds names that are close. A static record, an attribute or an entity action is not a public element of its own: ask about its entity (oml studio uses and consumers take the entity''s name; getElementConsumers takes the entity as element and the record, attribute or action as part).'
            if ($a.element -ne 'GetOrders') { Fail-Tool "No module exposes a public element named $($a.element)$nameTail" }
            if ($a.producer -and $a.producer -ne 'Reg') { Fail-Tool "No module exposes a public element named $($a.element) in $($a.producer)$nameTail" }
            return Wrap (Page @([ordered]@{ Name = 'RegSvc'; Key = 'k-regsvc'; Application = 'Shop: Main*.' }) $a.limit $a)
        }
        'searchPublicElements' {
            $all = @(
                [ordered]@{ Name = 'GetOrders'; Kind = 'Action'; Producer = 'Reg'; Description = 'Lists orders.'; Key = 'e1' },
                [ordered]@{ Name = 'Order'; Kind = 'Entity'; Producer = 'Reg'; Description = ''; Key = 'e2' },
                [ordered]@{ Name = 'GetShop'; Kind = 'Action'; Producer = 'RegSvc'; Description = ''; Key = 'e3' })
            # manyElements N: N more public elements, Gen0..; the ones past row 2000 have kind Timer, which none before has (the add-on
            # answers every row without a limit and refuses a limit above 2000, as Studio.Page does).
            if ($state.manyElements) { $all += @(0..([int]$state.manyElements - 1) | ForEach-Object { [ordered]@{ Name = "Gen$_"; Kind = $(if ($_ -ge 2000) { 'Timer' } else { 'Action' }); Producer = 'RegSvc'; Description = ''; Key = "g$_" } }) }
            if ($a.limit -and [int]$a.limit -gt 2000) { Fail-Tool "limit is at most 2000." }
            $hits = @($all | Where-Object { (-not $a.text -or $_.Name -like "*$($a.text)*") -and (-not $a.producer -or $_.Producer -eq $a.producer) -and (-not $a.kind -or $_.Kind -eq $a.kind) })
            return Wrap (Page $hits $a.limit $a)
        }
        'getApplicationDependencies' {
            if (-not ($mods | Where-Object App -eq $a.application)) { Fail-Tool "No application named $($a.application)." }
            return Wrap @([ordered]@{ Name = 'OutSystems UI'; Description = ''; ApplicationKind = 'CrossDevice'; IsIsolated = $false; Key = 'app-oui' })
        }
        'getApplicationApi' {
            $own = @($mods | Where-Object App -eq $a.application)
            if ($own.Count -eq 0) { Fail-Tool "No application named $($a.application)." }
            # Service Center: a system application, whose consumers the add-on completes from Studio's module consumers
            # (FromModuleConsumers), here with a ConsumedBy problem on a present consumedBy (one module's GetConsumers failed).
            if ($a.application -eq 'Service Center') {
                return Wrap ([ordered]@{ Application = $a.application; Key = 'app-sc'; Url = 'https://mock-env.example.com/ServiceCenter/'; UrlSource = 'GetApplicationUrl'
                    ConsumedBy = @([ordered]@{ Name = 'Reports'; Consumer = 'Reports'; Key = 'app-reports'; ApplicationKind = 'Reactive'; Modules = $null; FromModuleConsumers = $true
                        ElementDetail = "Not available: Studio's module consumers (GetConsumers) list RepCore of Reports as referencing SCLib of Service Center" })
                    ConsumedBySource = 'mock system'; Consumes = @(); ConsumesSource = 'mock'; Notes = @()
                    Problems = @([ordered]@{ Part = 'ConsumedBy'; Reason = 'GetConsumers failed for 1 of the 2 modules of Service Center asked who references them' }) })
            }
            $elements = @([ordered]@{ Name = 'GetOrders'; Kind = 'Action'; ProducerName = $own[0].Name; ProducerKind = 'Espace'; ESpaceKind = 'CrossDevice'; Description = 'Lists orders.' })
            # The add-on's shapes: modules named by their key (Key), ConsumedBy = who uses the application (GetApplicationConsumedAPI), with the
            # application's own modules and the elements used (Kind the element's, never the module's), Consumes = what it uses (none here).
            # Reports: a consumer only the dependency graph names (the server's answer leaves it out): no modules, FromDependencies and
            # ElementDetail, and a note naming it (the add-on's shape since the third live check). CloudConnectAgent: a consumer the
            # environment's application list lacks (Listed false).
            $usedBy = @([ordered]@{ Name = 'Shop: Main*.'; Consumer = 'Shop: Main*.'; Key = 'app-shop'; ApplicationKind = 'CrossDevice'; APIHash = 'h-shop'
                Modules = @([ordered]@{ Kind = 'eSpace'; Module = $own[0].Name; Key = 'u1'; ConsumingModules = 1; PublicElements = @([ordered]@{ Name = 'GetOrders'; Kind = 'Action'; CompatibilitySignatureHash = 's1' }) }) },
                [ordered]@{ Name = 'Reports'; Consumer = 'Reports'; Key = 'app-reports'; ApplicationKind = 'Reactive'; Modules = $null; FromDependencies = $true
                    ElementDetail = "Not available: getApplicationDependencies of Reports lists $($a.application), but the server's GetApplicationConsumedAPI answer for $($a.application) has no entry for Reports" },
                [ordered]@{ Name = 'CloudConnectAgent'; Consumer = 'CloudConnectAgent'; Key = 'app-cca'; ApplicationKind = 'CrossDevice'; Listed = $false
                    Modules = @([ordered]@{ Kind = 'eSpace'; Module = $own[0].Name; Key = 'u1'; ConsumingModules = 1; PublicElements = @([ordered]@{ Name = 'GetOrders'; Kind = 'Action' }) }) })
            $apiNotes = @("consumedBy lists 1 application from the dependency graph that the server's GetApplicationConsumedAPI answer for $($a.application) leaves out: Reports.")
            $modules = @($own | ForEach-Object { [ordered]@{ Name = $_.Name; Kind = 'Espace'; ESpaceKind = 'CrossDevice'; ApplicationName = $a.application; Version = $_.Version; UploaderUsername = 'dev@example.com'; UploadDate = '2026-11-08T23:34:56' } })
            return Wrap ([ordered]@{ Application = $a.application; Key = "app-$($a.application)"; Url = "https://mock-env.example.com/$($a.application)/"; UrlSource = 'GetApplicationUrl'
                Details = [ordered]@{ Name = $a.application; Description = 'A mock application.'; ApplicationKind = 'CrossDevice'; Revision = 3; IsIsolated = $false; Modules = $modules }
                Exposes = [ordered]@{ Name = $a.application; ApplicationKind = 'CrossDevice'; APIHash = 'h1'; HasLocalChanges = $false; Modules = @([ordered]@{ Kind = 'Espace'; ESpaceType = 'CrossDevice'; Module = $own[0].Name; Key = 'u1'; PublicElements = $elements }) }
                ConsumedBy = $usedBy; ConsumedBySource = 'mock'; Consumes = @(); ConsumesSource = 'mock'; Notes = $apiNotes; Problems = @() })
        }
        'listChanges' {
            $since = [datetime]$a.since
            $rows = @($mods | Sort-Object Name | ForEach-Object { [ordered]@{ Name = $_.Name; Key = $_.Key; ApplicationName = $(if ($_.App -and -not $state.changesNoApp) { $_.App } else { $null }); Kind = 'Espace'; Version = $_.Version; VersionId = 100 + $_.Version
                UploadDate = (Get-Date).AddMinutes(-5).ToString('s'); UploaderUsername = 'dev@example.com'; UploaderName = 'Dev'; CommitMessage = "mock commit $($_.Name)" } } | Where-Object { [datetime]$_.UploadDate -ge $since })
            # As the add-on: each commit's ApplicationName comes from the module list (the server leaves it empty), each operation's too;
            # changesNoApp: none, as an add-on whose module list could not be read (oml places each row from the list it fetched).
            $regApp = if ($state.changesNoApp) { $null } else { ($mods | Where-Object Name -eq 'Reg' | Select-Object -First 1).App }
            return Wrap ([ordered]@{ Since = $a.since; Source = 'ListCommits'; Changes = (Page $rows $a.limit $null); UnknownApplication = $null
                DeveloperOperations = @([ordered]@{ DeveloperUsername = 'dev@example.com'; ESpaceName = 'Reg'; ApplicationName = $regApp }); Problems = @() })
        }
        'downloadModule' {
            $m = $mods | Where-Object Name -eq $a.module
            if (-not $m) { Fail-Tool "No module named $($a.module)." }
            $v = if (-not $a.version -or $a.version -eq 'published') { if ($m.Published) { $m.Published } else { $m.Version } } elseif ($a.version -eq 'latest') { $m.Version } else { [int]$a.version }
            if ($v -lt 1 -or $v -gt $m.Version) { Fail-Tool "Module $($m.Name) has no version $v." }
            if (-not $a.outputDir -or -not [IO.Path]::IsPathRooted($a.outputDir)) { throw "downloadModule without an absolute outputDir: $($a.outputDir)" }
            $path = Join-Path $a.outputDir "$($m.Name).v$v.oml"
            $sha = Save-Module $m $v $path
            return Wrap ([ordered]@{ Module = $m.Name; Path = $path.Replace('\', '/'); Bytes = (Get-Item -LiteralPath $path).Length; Sha256 = $sha; Version = $v; VersionId = 100 + $v
                                     IsPublishedVersion = ($v -eq $m.Published); UploadedBy = 'dev@example.com'; UploadDate = '2026-11-08T23:34:56Z'; Comment = '' })
        }
        'downloadModules' {
            # oml asks by module name, into an empty staging folder, every module again (changedOnly false).
            if (-not $a.outputDir -or -not [IO.Path]::IsPathRooted($a.outputDir)) { throw "downloadModules without an absolute outputDir: $($a.outputDir)" }
            if (-not $a.modules -or $a.changedOnly -ne $false) { throw "downloadModules as oml calls it: modules and changedOnly false, got $($a | ConvertTo-Json -Compress)" }
            $rows = @(($a.modules -split ',') | ForEach-Object {
                $m = Find-Module $mods $_.Trim()
                if (-not $m) { return [ordered]@{ Name = $_.Trim(); Status = 'failed'; Reason = "No module named $($_.Trim())." } }
                $row = [ordered]@{ Name = $m.Name; Key = $m.Key; Application = $m.App }
                if ($m.Kind -eq 'Extension') { $row.Status = 'skipped'; $row.Reason = 'an extension has no OML to download'; return $row }
                $v = Pick-Version $m $a.version
                if (-not $v) { $row.Status = 'skipped'; $row.Reason = 'no published version: pass version "latest" to download its newest upload'; return $row }
                $dir = Join-Path $a.outputDir $(if ($m.App) { $m.App -replace '[:*?"<>|]', '_' } else { '(no application)' })
                New-Item -ItemType Directory -Force $dir | Out-Null
                $path = Join-Path $dir "$($m.Name).oml"
                $sha = Save-Module $m $v $path
                $row.Status = 'downloaded'; $row.Version = $v; $row.VersionId = 100 + $v; $row.Path = $path; $row.Bytes = (Get-Item -LiteralPath $path).Length; $row.Sha256 = $sha; $row.IsPublishedVersion = ($v -eq $m.Published)
                $row })
            return Wrap ([ordered]@{ Folder = $a.outputDir; Selected = $rows.Count; Reached = $rows.Count; Downloaded = @($rows | Where-Object Status -eq 'downloaded').Count; Modules = (Page $rows $null $null) })
        }
        'downloadApplication' {
            if (-not $a.outputDir -or -not [IO.Path]::IsPathRooted($a.outputDir)) { throw "downloadApplication without an absolute outputDir: $($a.outputDir)" }
            $inApp = @($mods | Where-Object App -eq $a.application)
            if ($inApp.Count -eq 0) { throw "No application named $($a.application)." }
            $build = Join-Path $a.outputDir "build-$([guid]::NewGuid().ToString('N'))"
            New-Item -ItemType Directory -Force (Join-Path $build 'pkg') | Out-Null
            Set-Content -LiteralPath (Join-Path $build 'Manifest.xml') -Value '<Manifest/>'
            foreach ($m in $inApp | Where-Object Kind -eq 'Extension') { Set-Content -LiteralPath (Join-Path $build "pkg/$($m.Name).xif") -Value "xif of $($m.Name)" }
            $path = Join-Path $a.outputDir "$($a.application -replace '[:*?"<>|]', '_').oap"
            Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue
            [IO.Compression.ZipFile]::CreateFromDirectory($build, $path)
            Remove-Item -LiteralPath $build -Recurse -Force
            $sha = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
            return Wrap ([ordered]@{ Application = $a.application; Key = "app-$($a.application)"; Path = $path.Replace('\', '/'); Bytes = (Get-Item -LiteralPath $path).Length; Sha256 = $sha })
        }
        'getTrueChange' {
            # Service Studio's TrueChange of the module open in it: Shop is open (element keys shop*k-a and shop*k-b, <moduleKey>*<elementKey>
            # as the live ones), anything else is not.
            if ($a.module -ne 'Shop') { Not-Open $mods $a.module "$($a.module) isn't open in Service Studio (signed in to $($envInfo.Host)). Open it first." }
            $all = @(
                [ordered]@{ Id = 'ExpressionUnknownObject'; Type = 'Error'; IsError = $true; Hidden = $false; Message = 'Unknown object'; Detail = "Unknown object 'X'."; ExtraInfo = $null; HelpRef = 30117; HelpUrl = $null
                            ElementKey = 'shop*k-a'; Element = 'Assign1'; ElementKind = 'Assignment'; Path = '/A/Assign1'; Properties = @('Value'); Parameters = @('X'); Start = 0; Length = 1; ElKeys = @('shop*k-a1', 'shop*k-a') },
                [ordered]@{ Id = 'UnusedElement'; Type = 'Warning'; IsError = $false; Hidden = $true; Message = 'Unused element'; Detail = ''; ExtraInfo = $null; HelpRef = $null; HelpUrl = $null
                            ElementKey = 'shop*k-b'; Element = 'B'; ElementKind = 'Action'; Path = '/B'; Properties = $null; Parameters = $null; Start = $null; Length = $null; ElKeys = @('shop*k-b') })
            $known = @('shop*k-a', 'shop*k-a1', 'shop*k-b')
            $wanted = @(if ($a['keys']) { $a['keys'] -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ } })
            $kept = @(if ($wanted.Count) { $all | Where-Object { @($_['ElKeys'] | Where-Object { $_ -in $wanted }).Count -gt 0 } } else { $all })
            $missing = @($wanted | Where-Object { $_ -notin $known })
            $shown = @($kept | Where-Object { -not $_.Hidden })
            $rows = @($kept | ForEach-Object { $r = [ordered]@{}; foreach ($k in $_.PSBase.Keys) { if ($k -ne 'ElKeys') { $r[$k] = $_[$k] } }; $r })
            return Wrap ([ordered]@{ Module = 'Shop'; Source = $(if ($a.cachedOnly) { 'cached' } else { 'verified' }); Total = $all.Count; Returned = $kept.Count
                Errors = @($shown | Where-Object { $_.IsError }).Count; Warnings = @($shown | Where-Object { -not $_.IsError -and $_.Type -eq 'Warning' }).Count; Hidden = @($kept | Where-Object { $_.Hidden }).Count
                KeysAsked = $(if ($wanted.Count) { $wanted.Count } else { $null }); KeysFound = $(if ($wanted.Count) { $wanted.Count - $missing.Count } else { $null })
                KeysMissing = $(if ($missing.Count) { ,$missing } else { $null }); Note = $(if ($missing.Count) { 'not in the open copy' } else { $null }); Messages = $rows })
        }
        'checkJavaScript' {
            # Studio's checker: a text with "+;" or "(a;" is invalid, at that line and the column of the semicolon.
            $results = [Collections.ArrayList]::new(); $i = 0
            foreach ($item in @($a.items)) {
                $code = if ($item -is [string]) { $item } else { $item.code }
                $lines = $code -split "`n"; $bad = $null
                for ($n = 0; $n -lt $lines.Count; $n++) { foreach ($t in '+;', '(a;') { $c = $lines[$n].IndexOf($t); if ($c -ge 0 -and -not $bad) { $bad = @(($n + 1), ($c + $t.Length)) } } }
                [void]$results.Add([ordered]@{ Index = $i; Kind = 'javascript'; Valid = (-not $bad); Line = $(if ($bad) { $bad[0] } else { $null }); Column = $(if ($bad) { $bad[1] } else { $null }); Error = $(if ($bad) { 'Unexpected token (mock checker)' } else { $null }) })
                $i++
            }
            # EsVersion and EsEdition: the ECMAScript edition Studio's checker parses (NodeAPI.EsVersion, 8 in 11.55).
            return [ordered]@{ Checker = 'mock'; EsVersion = 8; EsEdition = 'ES2017'; Positions = $true; Total = $results.Count; Invalid = @($results | Where-Object { -not $_.Valid }).Count; Results = $results }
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
        $mode = $request.Url.Port - $Port
        $code = 200; $body = $null; $sse = $false
        try {
            if ($request.HttpMethod -ne 'POST' -or $request.Url.AbsolutePath -ne '/mcp') { $code = 404 }
            elseif ($request.Headers['Authorization'] -cne "Bearer $Token") { $code = 401 }
            else {
                if ($request.Headers['Accept'] -notmatch 'application/json' -or $request.Headers['Accept'] -notmatch 'text/event-stream') { throw "Accept header: $($request.Headers['Accept'])" }
                $reader = [IO.StreamReader]::new($request.InputStream); $text = $reader.ReadToEnd(); $reader.Dispose()
                $msg = $text | ConvertFrom-Json -AsHashtable
                if ($msg.jsonrpc -ne '2.0') { throw "not JSON-RPC 2.0: $text" }
                $tools = Tools $mode
                if (-not $msg.ContainsKey('id')) { $code = 202 }   # a notification
                elseif ($msg.method -eq 'initialize') {
                    $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ protocolVersion = '2025-06-18'; capabilities = @{ tools = @{ listChanged = $false } }; serverInfo = @{ name = 'oml-studio'; version = $(if ($mode -eq 1) { '0.18.0-mock' } else { $Version }) } } }
                }
                elseif ($msg.method -eq 'tools/list') {
                    $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ tools = @($tools.Keys | ForEach-Object { $props = @{}; foreach ($p in $tools[$_]) { $props[$p] = @{ type = 'string' } }
                        @{ name = $_; description = ''; inputSchema = @{ type = 'object'; properties = $props } } }) } }
                }
                elseif ($msg.method -eq 'tools/call') {
                    $name = $msg.params.name
                    if ($writeTools -contains $name) { Add-Content -LiteralPath $ProblemFile -Value "write tool called: $name"; throw "write tool $name" }
                    $state = Get-Content -LiteralPath $StateFile -Raw | ConvertFrom-Json
                    try {
                        if (-not $tools.Contains($name)) { throw [System.MissingMethodException]::new() }
                        if ($mode -eq 0 -and (Test-Path -LiteralPath "$StateFile.calls")) { Add-Content -LiteralPath "$StateFile.calls" -Value "$name refresh=$($msg.params.arguments['refresh'])" }
                        foreach ($arg in @($msg.params.arguments.Keys)) {
                            if ($arg -notin $tools[$name]) { Add-Content -LiteralPath $ProblemFile -Value "$name on port +$mode does not take $arg"; throw "argument $arg" }
                        }
                        $result = Invoke-Tool $name $msg.params.arguments $mode $state
                        $body = @{ jsonrpc = '2.0'; id = $msg.id; result = @{ content = @(@{ type = 'text'; text = ($result | ConvertTo-Json -Depth 20 -Compress) }); isError = $false } }
                        $sse = $name -eq 'listModules'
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
            $json = $body | ConvertTo-Json -Depth 30 -Compress
            if ($sse) { $response.ContentType = 'text/event-stream'; $json = "event: message`ndata: $json`n`n" } else { $response.ContentType = 'application/json' }
            $bytes = [Text.Encoding]::UTF8.GetBytes($json)
            $response.OutputStream.Write($bytes, 0, $bytes.Length)
        }
        $response.Close()
    }
} finally { $listener.Stop() }
