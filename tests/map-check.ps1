# oml map: build an application map of two modules (an integration module that calls a REST API inside public wrapper
# actions, and a core module that calls the wrappers, saves the result in an entity and launches a process on it), then
# check every query: overview, uses, impact, data, api with its chain through the wrappers, the project remembered by
# the folder, reuse of unchanged files, stale and removed files, and the errors. Throws on the first failure.
param([string]$Oml, [string]$Tmp, [switch]$CachedOnly)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'map'
$saved = @{}; foreach ($n in 'LOCALAPPDATA') { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
try {
  function Require($condition, $message) { if (-not $condition) { throw "map: $message" } }
  function Json { param([Parameter(ValueFromRemainingArguments)]$a) $out = & $Oml @a; ($out -join "`n") | ConvertFrom-Json }
  # The maps folder is oml-cli\maps below LOCALAPPDATA; a scenario that needs another one sets LOCALAPPDATA to another scratch root.
  function Maps { Join-Path $env:LOCALAPPDATA 'oml-cli\maps' }
  $env:LOCALAPPDATA = Join-Path $Tmp 'la-main'
  $in = Join-Path $Tmp 'in'; New-Item -ItemType Directory $in | Out-Null
  $work = Join-Path $Tmp 'project'; New-Item -ItemType Directory $work | Out-Null

  if (-not $CachedOnly) {
  # Fixtures: CrmIS (REST CrmApi, wrappers GetClientInfo and GetCredits) and CrmCore (references CrmIS).
  & $Oml new (Join-Path $Tmp 'is-blank.oml') --name CrmIS --kind CrossDevice | Out-Null
  $r = Json apply (Join-Path $Tmp 'is-blank.oml') (Join-Path $PSScriptRoot 'map-is.json') (Join-Path $in 'CrmIS.oml')
  Require $r.saved "fixture CrmIS: $($r | ConvertTo-Json -Compress -Depth 5)"
  $core = Join-Path $Tmp 'map-core.json'
  (Get-Content (Join-Path $PSScriptRoot 'map-core.json') -Raw).Replace('{{PRODUCER}}', (Join-Path $in 'CrmIS.oml').Replace('\', '\\')) | Set-Content $core
  & $Oml new (Join-Path $Tmp 'core-blank.oml') --name CrmCore --kind CrossDevice | Out-Null
  $r = Json apply (Join-Path $Tmp 'core-blank.oml') $core (Join-Path $in 'CrmCore.oml')
  Require $r.saved "fixture CrmCore: $($r | ConvertTo-Json -Compress -Depth 5)"

  # 1. Build: both files read; the folder remembers the project.
  Push-Location $work
  try {
    $b = Json map build crm --in $in
    Require ($LASTEXITCODE -eq 0 -and $b.read -eq 2 -and $b.reused -eq 0) "build: $($b | ConvertTo-Json -Compress)"
    Require ((Get-Content (Join-Path $work '.oml\map.json') -Raw | ConvertFrom-Json).project -eq 'crm') 'build: .oml/map.json'
    Write-Host 'ok   map build: two modules read, the folder remembers the project'

    # 2. Overview, uses, impact.
    $o = Json map overview
    Require ($o.totals.modules -eq 2 -and $o.consumedApis[0].api -eq 'CrmApi' -and $o.consumedApis[0].methods -eq 2) "overview: $($o | ConvertTo-Json -Compress -Depth 6)"
    $u = Json map uses GetClientInfo
    Require ($u.definedIn[0].module -eq 'CrmIS' -and $u.definedIn[0].kind -eq 'ServerAction' -and $u.calledBy[0].flow -eq 'CrmCore/SyncCustomer' -and $u.referencedBy -contains 'CrmCore') "uses: $($u | ConvertTo-Json -Compress -Depth 6)"
    $i = Json map impact CrmApi.GetCreditLines
    $flows = @($i.affected | ForEach-Object flow)
    Require ($flows -contains 'CrmIS/GetCredits' -and $flows -contains 'CrmCore/LoadCredits' -and $flows -contains 'CrmCore/CustomerCredits/Load') "impact: $($flows -join ', ')"
    # A Reactive screen action: the model throws NotImplementedException for its outputs; the module must still be read.
    $u = Json map uses SyncCustomer
    Require (@($u.calledBy | ForEach-Object flow) -match 'CustomerSync' ) "screen action call: $($u | ConvertTo-Json -Compress -Depth 6)"
    Write-Host 'ok   map overview, uses, impact (through the wrapper, the process activity and a screen action)'
    $br = Json map brief
    Require ($LASTEXITCODE -eq 0 -and @($br.applications.modules).Count -eq 2 -and @($br.data.'CrmCore.Customer'.writtenBy) -like 'CrmCore/SyncCustomer*' -and @($br.consumedApis) -like 'CrmIS.CrmApi.GetClient GET /customers/{Id} <- CrmIS/GetClientInfo*' -and @($br.entryPoints.processes) -contains 'CrmCore.CustomerCredits (launched on Customer Create)') "brief on the fixture: $($br | ConvertTo-Json -Compress -Depth 6)"
    Write-Host 'ok   map brief on the fixture map: modules, data, consumed APIs, processes'

    # 2b. Calls that are not call nodes. A public function used in an If's condition (CheckVip: IsVip(Id)) is a caller,
    # said as a function use, and not unusedPublic; a JavaScript node's $actions (Refresh: SyncNow, Notify; the one in a
    # comment left out) are callers too, impact follows them, and oml flow names them in the node's detail.
    $u = Json map uses CrmIS.IsVip
    Require (@($u.calledBy).Count -eq 1 -and $u.calledBy[0].flow -eq 'CrmCore/CheckVip' -and $u.calledBy[0].node -eq 'VipCheck' -and $u.calledBy[0].use -like 'function*VipCheck*') "uses of a function in an expression: $($u | ConvertTo-Json -Compress -Depth 6)"
    Require (@(Json map uses GetClientInfo).calledBy[0].PSObject.Properties.Name -notcontains 'use') 'a call node has no use field'
    # CrmCore.SyncNow is public and called by nothing: the $actions.SyncNow calls run the screens' own SyncNow actions.
    # CrmCore.Badge is used only in a screen expression, so it is not unused either.
    Require ((@($br.notice.unusedPublic) -join ',') -eq 'CrmCore.SyncNow,CrmIS.NeverUsed' -and @($br.entryPoints.publicActions) -contains 'CrmIS.IsVip <- 1 call(s) from CrmCore') "brief unusedPublic and publicActions count function uses: $($br.notice | ConvertTo-Json -Compress -Depth 4) | $($br.entryPoints.publicActions -join ' | ')"
    # A public client function used only outside the flows, in its own module's screen (CustomerSync's Expression widget:
    # Badge(ClientId)): uses names the screen, impact reaches it (schema 4 recorded no use, so uses called it unused).
    $u = Json map uses CrmCore.Badge
    Require (@($u.calledBy | Where-Object { $_.flow -eq 'CrmCore/MainFlow/CustomerSync' -and $_.use -like 'expression:*CustomerSync*outside any flow' }).Count -eq 1) "uses of a function in a screen expression: $($u | ConvertTo-Json -Compress -Depth 6)"
    Require (@((Json map impact CrmCore.Badge).affected | ForEach-Object flow) -contains 'CrmCore/MainFlow/CustomerSync') 'impact of a function used in a screen expression'
    $u = Json map uses SyncNow
    Require (@($u.calledBy | Where-Object { $_.flow -eq 'CrmCore/MainFlow/CustomerSync/Refresh' -and $_.node -eq 'Go' -and $_.use -like 'javascript*$actions.SyncNow*' }).Count -eq 1) "uses of a screen action through `$actions: $($u | ConvertTo-Json -Compress -Depth 6)"
    Require (@((Json map uses CrmCore.Notify).calledBy | ForEach-Object flow) -contains 'CrmCore/MainFlow/CustomerSync/Refresh') 'uses of a module client action through $actions["Notify"]'
    Require (-not (Json map uses Old).calledBy) 'a $actions name in a comment line is not a use'
    $i = Json map impact SyncCustomer
    Require (@($i.affected | Where-Object { $_.flow -eq 'CrmCore/MainFlow/CustomerSync/Refresh' -and $_.depth -eq 2 }).Count -eq 1) "impact through `$actions: $($i.affected | ConvertTo-Json -Compress)"
    $g = Json flow (Join-Path $in 'CrmCore.oml') MainFlow/CustomerSync/Refresh
    Require (($g.nodes | Where-Object id -eq 'Go').detail -eq 'javascript: uses $actions.SyncNow, $actions.Notify') "flow names a JavaScript node's `$actions: $($g | ConvertTo-Json -Compress -Depth 6)"
    Require (-not ((Json flow (Join-Path $in 'CrmCore.oml') Notify).nodes | Where-Object id -eq 'Log').detail) 'a JavaScript node without $actions has no detail, as before'
    # Screen actions repeat names: CustomerList/Kick calls its own SyncNow through $actions, not CustomerSync's, so impact
    # of SyncCustomer never reaches it; uses says which SyncNow each caller runs, and a path asks for one.
    # The $actions names follow the platform's check (apply refuses an unknown one, so this fixture saves only when oml
    # agrees with it): a name in a string (Ghost) is a use, since deleting it breaks the module; one in /* */ or in a line
    # that is only a comment (Old) is not; a /* inside a string opens no comment (Notify); the quote in /it's/ opens a
    # string to the end for the platform, so the comment line after it (Total) is a use.
    Require (-not @($i.affected | Where-Object { $_.flow -like '*CustomerList*' })) "impact follows a same-named screen action of another screen: $($i.affected | ConvertTo-Json -Compress)"
    $u = Json map uses SyncNow
    Require ((@($u.calledBy | Where-Object node -eq 'Go').calls -eq 'CrmCore/MainFlow/CustomerSync/SyncNow') -and (@($u.calledBy | Where-Object node -eq 'K').calls -eq 'CrmCore/MainFlow/CustomerList/SyncNow')) "uses names the screen action each caller runs: $($u | ConvertTo-Json -Compress -Depth 6)"
    $u = Json map uses CrmCore.MainFlow/CustomerList/SyncNow
    Require ((@($u.calledBy | ForEach-Object flow) -join ',') -eq 'CrmCore/MainFlow/CustomerList/Kick') "uses by path: $($u | ConvertTo-Json -Compress -Depth 6)"
    Require ((@((Json map uses Ghost).calledBy | ForEach-Object flow) -join ',') -eq 'CrmCore/MainFlow/CustomerList/Kick') 'a $actions name in a string is a use'
    Require (@((Json map uses CrmCore.Notify).calledBy | ForEach-Object flow) -contains 'CrmCore/MainFlow/CustomerList/Kick') 'a /* in a string opens no comment'
    $g = Json flow (Join-Path $in 'CrmCore.oml') MainFlow/CustomerList/Kick
    Require (($g.nodes | Where-Object id -eq 'K').detail -eq 'javascript: uses $actions.SyncNow, $actions.Ghost, $actions.Notify, $actions.Total') "flow detail follows the platform's check: $($g | ConvertTo-Json -Compress -Depth 6)"
    Write-Host 'ok   map: functions in expressions (flows and screens) and JavaScript $actions are calls (uses, brief, impact); oml flow names the $actions'

    # 3. Data lineage: the API output saved in the entity, through the wrapper; the entity feeds the next API.
    $d = Json map data Customer
    Require ($d.writtenBy[0].flow -eq 'CrmCore/SyncCustomer' -and $d.readBy -contains 'CrmCore/LoadCredits' -and $d.launches[0].process -eq 'CustomerCredits') "data: $($d | ConvertTo-Json -Compress -Depth 6)"
    $from = $d.valuesFrom | Where-Object attribute -eq 'ExternalId'
    Require ($from.from -eq 'api:CrmApi.GetClient.out:Response.CustomerId' -and $from.via -like '*GetClientInfo*SyncCustomer*') "data valuesFrom: $($from | ConvertTo-Json -Compress)"
    Require (($d.valuesTo | Where-Object attribute -eq 'ExternalId').to -eq 'api:CrmApi.GetCreditLines.in:CustomerId') 'data valuesTo'
    Write-Host 'ok   map data: API output -> entity attribute -> next API input, through wrappers'
    # The tracing on a large map (10,000 flows) is an xUnit test: tests/OmlCli.Tests, MapLinksTests.

    # 4. The API chain: GetClient -> Customer.ExternalId (launches CustomerCredits) -> GetCreditLines.
    $a = Json map api CrmApi.GetClient
    Require ($a.verb -eq 'GET' -and $a.url -eq '/customers/{Id}' -and $a.inputs[0].in -eq 'path') "api: $($a | ConvertTo-Json -Compress -Depth 6)"
    $steps = @($a.chain | ForEach-Object { "$($_.from) -> $($_.to)" })
    Require ($steps -contains 'api:CrmApi.GetClient.out:Response.CustomerId -> entity:Customer.ExternalId' -and $steps -contains 'entity:Customer.ExternalId -> api:CrmApi.GetCreditLines.in:CustomerId') "api chain: $($steps -join ' | ')"
    Require (($a.chain | Where-Object to -eq 'entity:Customer.ExternalId').launches -contains 'CustomerCredits (on Create)') 'api chain: the process launched on Customer'
    Write-Host 'ok   map api: the chain from one API to the next, with the process it launches'
  } finally { Pop-Location }

  # 5. Outside the project folder: --project; an unknown project and a bad name are errors.
  $o = Json map overview --project crm
  Require ($o.project -eq 'crm') 'map --project'
  $x = Json map overview --project nope
  Require ($LASTEXITCODE -eq 1 -and $x.hint -like '*map build nope*') "unknown project: $($x | ConvertTo-Json -Compress)"
  $bad = Json map build Bad_Name --in $in
  Require ($LASTEXITCODE -eq 2 -and $bad.error -like '*lower-case*') 'bad project name'
  $l = Json map list
  Require (@($l.maps).Count -eq 1 -and $l.maps[0].project -eq 'crm') 'map list'
  Write-Host 'ok   map --project, list, unknown project and bad name'

  # 6. Chained mocks: GetClient's CustomerId for a persona is the value that selects GetCreditLines' answer for it.
  Push-Location $work
  try {
    $m = Json map mock --all --out (Join-Path $Tmp 'mocks')
    Require ($LASTEXITCODE -eq 0 -and $m.methods -eq 2 -and $m.files -eq 10) "mock: $($m | ConvertTo-Json -Compress -Depth 5)"
    $mocks = Join-Path $Tmp 'mocks'
    $client = Get-Content (Join-Path $mocks 'CrmApi\GetClient\normal.json') -Raw | ConvertFrom-Json
    $list = Get-Content (Join-Path $mocks 'CrmApi\checklist.md') -Raw
    Require ($client.CustomerId -and $list -match [regex]::Escape("CustomerId=$($client.CustomerId) (query)")) "mock chain: GetClient CustomerId $($client.CustomerId) does not select GetCreditLines`n$list"
    $many = Get-Content (Join-Path $mocks 'CrmApi\GetClient\many.json') -Raw | ConvertFrom-Json
    Require ($many.CustomerId -ne $client.CustomerId) 'mock: two personas share a CustomerId'
    Require ((Get-Content (Join-Path $mocks 'CrmApi\GetClient\error.json') -Raw | ConvertFrom-Json).status -eq 500) 'mock: error persona'
    Require ($list -match 'Id=I-1001 \(path\)') 'mock: the first API of the chain gets a request value per persona'
    # Same input, same output.
    $again = Json map mock --all --out (Join-Path $Tmp 'mocks2')
    Require ((Get-Content (Join-Path $Tmp 'mocks2\CrmApi\GetClient\normal.json') -Raw) -eq (Get-Content (Join-Path $mocks 'CrmApi\GetClient\normal.json') -Raw)) 'mock: not deterministic'
    # The personas file: the developer's own test values flow through the whole chain.
    $personas = Join-Path $Tmp 'personas.json'
    '[{"name":"anna","items":1,"values":{"Customer.ExternalId":"C-77","Customer.Name":"Anna Smith"}},{"name":"down","status":503}]' | Set-Content $personas
    $m = Json map mock --all --personas $personas --out (Join-Path $Tmp 'mocks3')
    $anna = Get-Content (Join-Path $Tmp 'mocks3\CrmApi\GetClient\anna.json') -Raw | ConvertFrom-Json
    Require ($anna.CustomerId -eq 'C-77' -and $anna.FullName -eq 'Anna Smith') "mock personas: $($anna | ConvertTo-Json -Compress)"
    Require ((Get-Content (Join-Path $Tmp 'mocks3\CrmApi\checklist.md') -Raw) -match 'CustomerId=C-77 \(query\)') 'mock personas: the chain uses the given value'
    '[{"name":"leak","values":{"Customer.ExternalId":"ghp_1234567890abcdefghijklmnopqrstuvwxyzAB"}}]' | Set-Content $personas
    $bad = Json map mock --all --personas $personas --out (Join-Path $Tmp 'mocks4')
    Require ($LASTEXITCODE -eq 2 -and ($bad.error -like '*secret*' -or $bad.error -like '*token*')) "mock: a secret in personas must be refused: $($bad | ConvertTo-Json -Compress)"
    # A sample response in the module gives the shape: its extra fields stay, lists follow the persona, linked fields get the chain's value.
    $source = Get-ChildItem (Join-Path (Maps) 'crm\sources') -Filter *.json | Where-Object { (Get-Content $_.FullName -Raw) -match '"GetClient"' } | Select-Object -First 1
    $doc = Get-Content $source.FullName -Raw | ConvertFrom-Json -Depth 50
    $method = ($doc.facts[0].restConsumed[0].methods | Where-Object name -eq 'GetClient')
    $method.sampleResponse = '{"CustomerId":"X1","FullName":"Ann","Since":"2020-01-31","Tags":[{"T":"vip"}]}'
    $doc | ConvertTo-Json -Depth 50 -Compress | Set-Content $source.FullName
    Json map mock CrmApi.GetClient --out (Join-Path $Tmp 'mocks5') | Out-Null
    $shaped = Get-Content (Join-Path $Tmp 'mocks5\CrmApi\GetClient\many.json') -Raw | ConvertFrom-Json
    Require ($shaped.CustomerId -eq $many.CustomerId -and @($shaped.Tags).Count -eq 5 -and $shaped.Since -match '^\d{4}-\d\d-\d\d$') "mock sample shape: $($shaped | ConvertTo-Json -Compress -Depth 5)"
  } finally { Pop-Location }
  Write-Host 'ok   oml mock: chained values across APIs, request values per persona, personas file, sample shape, deterministic'

  # 7. Rebuild reads only what changed; a changed file is stale until then; a removed file leaves the map.
  Push-Location $work
  try {
    $b = Json map build crm
    Require ($b.read -eq 0 -and $b.reused -eq 2) "rebuild unchanged: $($b | ConvertTo-Json -Compress)"
    # A file read only in part (a module failed) is read again; so is a file stored by an older map schema.
    $cached = Get-ChildItem (Join-Path (Maps) 'crm\sources') -Filter *.json | Where-Object { (Get-Content $_.FullName -Raw) -match 'CrmIS\.oml' } | Select-Object -First 1
    $doc = Get-Content $cached.FullName -Raw | ConvertFrom-Json; $doc | Add-Member partial $true -Force; $doc | ConvertTo-Json -Depth 100 -Compress | Set-Content $cached.FullName
    $b = Json map build crm
    Require ($b.read -eq 1 -and $b.reused -eq 1) "rebuild after a partial read: $($b | ConvertTo-Json -Compress)"
    $doc = Get-Content $cached.FullName -Raw | ConvertFrom-Json; $doc.schema = '1'; $doc | ConvertTo-Json -Depth 100 -Compress | Set-Content $cached.FullName
    $b = Json map build crm
    Require ($b.read -eq 1 -and $b.reused -eq 1) "rebuild after an old schema: $($b | ConvertTo-Json -Compress)"
    # Schema 2 (before function and $actions calls): every query says to rebuild, never answers as if complete.
    $doc = Get-Content $cached.FullName -Raw | ConvertFrom-Json; $doc.schema = '2'; $doc | ConvertTo-Json -Depth 100 -Compress | Set-Content $cached.FullName
    Require ((Json map uses IsVip).stale -like '*1 input file(s) were read by an older oml*Run: oml map build crm') 'a schema 2 map is called stale'
    $b = Json map build crm
    Require ($b.read -eq 1 -and $b.reused -eq 1 -and -not (Json map overview).stale) "rebuild after schema 2: $($b | ConvertTo-Json -Compress)"
    # Schema 3 (calls to screen actions without their path): called stale, and the rebuild reads it again.
    $doc = Get-Content $cached.FullName -Raw | ConvertFrom-Json; $doc.schema = '3'; $doc | ConvertTo-Json -Depth 100 -Compress | Set-Content $cached.FullName
    Require ((Json map uses IsVip).stale -like '*1 input file(s) were read by an older oml*Run: oml map build crm') 'a schema 3 map is called stale'
    $b = Json map build crm
    Require ($b.read -eq 1 -and $b.reused -eq 1 -and -not (Json map overview).stale) "rebuild after schema 3: $($b | ConvertTo-Json -Compress)"
    # Schema 4 (no uses outside the flows): called stale, and the rebuild reads it again.
    $doc = Get-Content $cached.FullName -Raw | ConvertFrom-Json; $doc.schema = '4'; $doc | ConvertTo-Json -Depth 100 -Compress | Set-Content $cached.FullName
    Require ((Json map uses IsVip).stale -like '*1 input file(s) were read by an older oml*uses outside the flows*Run: oml map build crm') 'a schema 4 map is called stale'
    $b = Json map build crm
    Require ($b.read -eq 1 -and $b.reused -eq 1 -and -not (Json map overview).stale) "rebuild after schema 4: $($b | ConvertTo-Json -Compress)"
    (Get-Item (Join-Path $in 'CrmCore.oml')).LastWriteTimeUtc = (Get-Date).ToUniversalTime().AddMinutes(1)
    Require ((Json map overview).stale -like '*1 input file(s) changed*') 'stale after a change'
    # Only the write time changed (same bytes: a folder made again, a copy): the rebuild reuses the file and takes its
    # new stamps, so the map is no longer stale (2.2.1 said stale for ever).
    $b = Json map build crm
    Require ($b.read -eq 0 -and $b.reused -eq 2) "rebuild after a new write time: $($b | ConvertTo-Json -Compress)"
    Require (-not (Json map overview).stale) 'stale after a rebuild that reused a file with a new write time'
    Remove-Item (Join-Path $in 'CrmIS.oml')
    $b = Json map build crm
    Require ($b.removed -eq 1 -and $b.files -eq 1) "rebuild after removal: $($b | ConvertTo-Json -Compress)"
    Require ((Json map overview).totals.modules -eq 1) 'removed module left the map'
  } finally { Pop-Location }
  Write-Host 'ok   map build: reuses unchanged files, rereads partial and old reads, reports stale ones, refreshes stamps, drops removed ones'

  # 7b. The same input gives the same map on every build: an API's methods by name, a call's arguments in the method's
  # input order (Days, City, ApiKey: neither name order nor the order the spec passed them), in the stored sources and
  # in brief and api. Two builds into fresh map folders must write the same sources (but readAt) and answer the same.
  $wx = Join-Path $Tmp 'weather'; New-Item -ItemType Directory $wx | Out-Null
  $inputs = @(@{ name = 'Days'; location = 'query' }, @{ name = 'City'; location = 'query' }, @{ name = 'ApiKey'; location = 'query' })
  $spec = @{ restClients = @(@{ name = 'Weather'; baseUrl = 'https://weather.example'; actions = @(
        @{ name = 'PostForecast'; method = 'POST'; url = '/forecast'; inputs = $inputs }, @{ name = 'GetForecast'; method = 'GET'; url = '/forecast'; inputs = $inputs },
        @{ name = 'DeleteForecast'; method = 'DELETE'; url = '/forecast'; inputs = $inputs }) })
    serverActions = @(@{ name = 'Plan'; public = $true; flow = @(@{ kind = 'execute'; name = 'Ask'; action = 'Weather.GetForecast'; args = [ordered]@{ ApiKey = '"k"'; City = '"Lisbon"'; Days = '3' } }) })
  } | ConvertTo-Json -Depth 10
  Set-Content (Join-Path $Tmp 'weather.json') $spec
  & $Oml new (Join-Path $Tmp 'weather-blank.oml') --name WeatherIS --kind CrossDevice | Out-Null
  $r = Json apply (Join-Path $Tmp 'weather-blank.oml') (Join-Path $Tmp 'weather.json') (Join-Path $wx 'WeatherIS.oml')
  Require $r.saved "fixture WeatherIS: $($r | ConvertTo-Json -Compress -Depth 5)"
  $profileBefore = $env:LOCALAPPDATA
  $answers = @(); $stored = @()
  Push-Location $wx
  try {
    foreach ($k in 1..2) {
      $env:LOCALAPPDATA = Join-Path $Tmp "la-same-$k"
      $b = Json map build wx --in $wx
      Require ($LASTEXITCODE -eq 0 -and $b.read -eq 1) "build $k of the weather map: $($b | ConvertTo-Json -Compress)"
      $stored += , (@(Get-ChildItem (Join-Path (Maps) 'wx\sources') -Filter *.json | Sort-Object Name | ForEach-Object { (Get-Content $_.FullName -Raw) -replace '"readAt":"[^"]*",?', '' }) -join "`n")
      $answers += , ((@((& $Oml map brief), (& $Oml map api Weather.GetForecast)) | ForEach-Object { $_ -join "`n" }) -join "`n" -replace '"builtAt":\s*"[^"]*"', '')
    }
  } finally { Pop-Location; $env:LOCALAPPDATA = $profileBefore }
  Require ($stored[0] -ceq $stored[1]) 'two builds of the same module wrote different map sources'
  Require ($answers[0] -ceq $answers[1]) 'map brief or map api differ between two builds of the same module'
  $doc = $stored[0] | ConvertFrom-Json -Depth 50
  $api = $doc.facts[0].restConsumed | Where-Object name -eq 'Weather'
  Require ((@($api.methods | ForEach-Object name) -join ',') -ceq 'DeleteForecast,GetForecast,PostForecast') "stored methods are not by name: $(@($api.methods | ForEach-Object name) -join ',')"
  $call = @($doc.facts[0].flows | Where-Object path -eq 'Plan')[0].calls[0]
  Require ((@($call.args.PSObject.Properties.Name) -join ',') -ceq 'Days,City,ApiKey') "stored args are not in input order: $(@($call.args.PSObject.Properties.Name) -join ',')"
  Write-Host 'ok   map build: the same module gives the same sources, brief and api on every build (methods by name, args in input order)'

  }

  # 8. map brief on a map written for it (no Service Studio): Shop (Core) exposes orders.Get, has a timer, writes Order,
  # reads Product that nothing writes, writes AuditLog that nothing reads, reads the static Country; Web (EndUser) calls
  # Shop.ListOrders from a screen, consumes Pay.Charge, and has its own Notify action like Shop.
  $env:LOCALAPPDATA = Join-Path $Tmp 'la-brief'   # also no Service Studio add-on state (oml-cli\studio) below it
  $bw = Join-Path $Tmp 'brief'; New-Item -ItemType Directory -Force (Join-Path (Maps) 'shop\sources'), $bw | Out-Null
  function Doc($file, $module, $layer, $kind, $fact, $project = 'shop') {
    Set-Content $file 'not a module' -NoNewline
    $fi = Get-Item $file
    @{ schema = '5'; file = $fi.FullName; size = $fi.Length; mtime = $fi.LastWriteTimeUtc.Ticks; edges = @()
       modules = @(@{ name = $module; application = 'Shop App'; external = $false; layer = $layer; kind = $kind; counts = @{ entities = @($fact.entities).Count } })
       facts = @($fact) } | ConvertTo-Json -Depth 30 -Compress | Set-Content (Join-Path (Maps) "$project\sources\$module.json")
  }
  function Flow($path, $kind, $calls = @(), $reads = @(), $public = $null) { @{ path = $path; kind = $kind; public = $public; inputs = @(); outputs = @(); calls = @($calls); reads = @($reads); assigns = @() } }

  # A cycle across modules, duplicate calls, a property reference and same-named screen actions.
  $cw = Join-Path $Tmp 'callers'
  New-Item -ItemType Directory -Force (Join-Path (Maps) 'callers\sources'), $cw | Out-Null
  Doc (Join-Path $cw 'Core.oml') 'Core' 'Core' 'Service' @{
    name = 'Core'; application = 'Shop App'; entities = @()
    flows = @(
      (Flow 'Root' 'ServerAction'),
      (Flow 'Run' 'ServerAction' @(@{ type = 'action'; module = 'Core'; target = 'Root' },
          @{ type = 'action'; module = 'Web'; target = 'Call' }) @() $true))
  } 'callers'
  Doc (Join-Path $cw 'Web.oml') 'Web' 'EndUser' 'Reactive' @{
    name = 'Web'; application = 'Shop App'; entities = @()
    otherUses = @(@{ path = 'Home'; kind = 'Screen'; calls = @(@{ type = 'reference'; module = 'CORE'; target = 'run' }) })
    flows = @(
      (Flow 'Call' 'ServerAction' @(@{ type = 'action'; module = 'core'; target = 'RUN' },
          @{ type = 'function'; module = 'Core'; target = 'Run' })),
      (Flow 'WrongModule' 'ServerAction' @(@{ type = 'action'; module = 'Web'; target = 'Run' })),
      (Flow 'WrongPath' 'ClientAction' @(@{ type = 'action'; module = 'Core'; target = 'Run'; path = 'UI/Home/Run' })),
      (Flow 'UI/Home/Run' 'ClientAction' @(@{ type = 'rest'; module = 'Web'; api = 'CORE'; target = 'run' })),
      (Flow 'Button' 'ClientAction' @(@{ type = 'action'; module = 'Web'; target = 'Run'; path = 'ui/home/run' })))
  } 'callers'
  @{ project = 'callers'; inputs = @($cw); apps = @(); files = 2 } | ConvertTo-Json | Set-Content (Join-Path (Maps) 'callers\project.json')
  $br = Json map brief --project callers
  Require (@($br.entryPoints.publicActions) -contains 'Core.Run <- 3 call(s) from Web') "duplicate calls and property: $($br.entryPoints.publicActions)"
  $impact = Json map impact Core.Root --project callers
  Require (($impact.affected.flow -join ',') -eq 'Core/Run,Web/Call,Web/Home,Web/UI/Home/Run,Web/Button') "cycle and path resolution: $($impact.affected.flow)"
  Require (($impact.affected.depth -join ',') -eq '1,2,2,2,3') "depth through callers: $($impact.affected.depth)"
  Write-Host 'ok   map callers: cycles, repeated calls, properties, module and API qualification, screen paths'

  # Web schedules a public action in Sales. A local action with the same name calls Web's own LogIt.
  $tw = Join-Path $Tmp 'timers'
  New-Item -ItemType Directory -Force (Join-Path (Maps) 'timers\sources'), $tw | Out-Null
  Doc (Join-Path $tw 'Sales-Export.oml') 'Sales' 'Core' 'Service' @{
    name = 'Sales'; application = 'Shop App'; entities = @()
    timers = @(@{ name = 'Nightly'; action = 'SaveOrder' })
    flows = @(
      (Flow 'SaveOrder' 'ServerAction' @(@{ type = 'action'; module = 'Sales'; target = 'AuditOrder' }) @() $true),
      (Flow 'AuditOrder' 'ServerAction' @(@{ type = 'action'; module = 'Sales'; target = 'LogIt' })),
      (Flow 'LogIt' 'ServerAction'))
  } 'timers'
  Doc (Join-Path $tw 'Web.oml') 'Web' 'EndUser' 'Reactive' @{
    name = 'Web'; application = 'Shop App'; entities = @()
    timers = @(@{ name = 'Nightly'; action = 'SaveOrder'; actionModule = 'Sales'; schedule = 'daily' })
    flows = @(
      (Flow 'SaveOrder' 'ServerAction' @(@{ type = 'action'; module = 'Web'; target = 'LogIt' })),
      (Flow 'LogIt' 'ServerAction'))
  } 'timers'
  @{ project = 'timers'; inputs = @($tw); apps = @(); files = 2 } | ConvertTo-Json | Set-Content (Join-Path (Maps) 'timers\project.json')
  Push-Location $tw
  try {
    $web = Json map brief --module Web --project timers
    Require (@($web.next) -contains 'oml flow Sales-Export.oml SaveOrder' -and @($web.next) -notcontains 'oml flow Web.oml SaveOrder') "timer flow target: $($web.next)"
    Require (@($web.entryPoints.timers) -contains 'Web.Nightly -> Sales.SaveOrder (daily)') "timer target: $($web.entryPoints.timers)"
    $sales = Json map brief --module Sales --project timers
    Require (@($sales.entryPoints.timers) -contains 'Sales.Nightly -> SaveOrder' -and @($sales.next) -contains 'oml flow Sales-Export.oml SaveOrder') 'a timer without actionModule runs its own module action'
    $timer = (Json map uses Web.Nightly --project timers).definedIn[0]
    Require ($timer.module -eq 'Web' -and $timer.actionModule -eq 'Sales') 'timer owner and action owner'
    Require (@($sales.notice.unusedPublic) -contains 'Sales.SaveOrder') 'a timer is an entry point, not a flow caller'
    foreach ($target in 'Sales.SaveOrder', 'sales.logit', 'SaveOrder') {
      $hit = Json map impact $target --project timers
      $external = @($hit.timers | Where-Object module -eq 'Web')
      Require (@($hit.timers).Count -eq 2 -and $external.Count -eq 1 -and $external[0].timer -eq 'Nightly' -and $external[0].actionModule -eq 'Sales' -and $external[0].runs -eq 'SaveOrder') "timer impact of $target : $($hit | ConvertTo-Json -Compress -Depth 5)"
      Require (@($hit.timers | Where-Object module -eq 'Sales').timer -eq 'Nightly') "missing local timer for $target"
    }
    foreach ($target in 'Web.SaveOrder', 'Web.LogIt') {
      $miss = Json map impact $target --project timers
      Require ($LASTEXITCODE -eq 0 -and -not $miss.timers) "timer followed the wrong action for $target"
    }
    # Web.SaveOrder is one step away. The timer actually runs Sales.SaveOrder, two steps away.
    $report = Json map impact Sales.LogIt Web.LogIt --project timers
    $test = @($report.tests | Where-Object id -eq 'timer:Web/Nightly')
    Require ($test.Count -eq 1 -and $test[0].ring -eq 'near' -and $test[0].why -like '*Sales.SaveOrder*') 'timer test follows the producer'
    Require ($report.throughOthers -like '*Web/SaveOrder*') 'Web.SaveOrder still needs separate coverage'
    $both = Json map impact Sales.LogIt Sales.SaveOrder --project timers
    Require (@($both.tests | Where-Object { $_.kind -eq 'timer' -and $_.ring -eq 'direct' }).Count -eq 2) 'direct changes take priority for both timers named Nightly'
    Set-Content 'changed.txt' 'Sales.SaveOrder'
    $direct = Json map impact --change changed.txt --project timers
    Require ($direct.counts.flows -eq 0 -and $direct.counts.modules -eq 2 -and $direct.counts.timers -eq 2) 'timer-only report includes the scheduling module'
    Require ($direct.reach.level -ne 'none' -and $direct.headline -like '*2 timers*') 'direct timers count as impact'
  } finally { Pop-Location }
  Write-Host 'ok   map: local and referenced timers, direct and indirect impact, same names and flow-only unusedPublic'

  # A newer Web drops GetBalance. Keep the older package's other modules and edges without facts.
  $dupes = Join-Path (Maps) 'dupes'
  New-Item -ItemType Directory -Force (Join-Path $dupes 'sources') | Out-Null
  Set-Content (Join-Path $dupes 'project.json') '{}'
  function Write-MapCopy($name, $age, $facts, $edges) {
    $file = Join-Path $dupes $name
    Set-Content $file 'cached input'
    [IO.File]::SetLastWriteTimeUtc($file, [datetime]::UtcNow.AddDays(-$age))
    $fi = Get-Item $file
    @{ schema = '5'; file = $fi.FullName; size = $fi.Length; mtime = $fi.LastWriteTimeUtc.Ticks
       modules = @($facts | ForEach-Object { @{ name = $_.name; external = $false } })
       facts = $facts; edges = $edges } | ConvertTo-Json -Depth 10 -Compress | Set-Content (Join-Path $dupes "sources\$age.json")
  }
  $oldFacts = @(@{ name = 'Web'; flows = @() }, @{ name = 'Mobile'; flows = @() })
  $oldEdges = foreach ($consumer in 'wEB', 'Mobile', 'Legacy') {
    @{ from = $consumer; to = 'Customers'; elements = @(@{ name = 'GetBalance' }) }
  }
  Write-MapCopy 'App.oap' 2 $oldFacts $oldEdges
  foreach ($newFile in 'A-Web.oml', 'Z-Web.oml') {
    Write-MapCopy $newFile 1 @(@{ name = 'Web'; flows = @((Flow 'Current' 'ServerAction')) }) @(
      @{ from = 'Web'; to = 'Customers'; elements = @(@{ name = 'GetName' }) })
    foreach ($verb in 'uses', 'impact') {
      $removed = Json map $verb Customers.GetBalance --project dupes
      Require ($LASTEXITCODE -eq 0 -and ($removed.referencedBy -join ',') -eq 'Legacy,Mobile') "$verb ($newFile) GetBalance: $($removed.referencedBy)"
      $kept = Json map $verb Customers.GetName --project dupes
      Require ($LASTEXITCODE -eq 0 -and ($kept.referencedBy -join ',') -eq 'Web') "$verb ($newFile) GetName: $($kept.referencedBy)"
    }
  }
  Write-Host 'ok   map: edges follow the newest module in either input order, including mixed packages and edge-only sources'

  # A module consumes two APIs that both have GetCount. It also has its own action of that name.
  New-Item -ItemType Directory -Force (Join-Path (Maps) 'apilookup\sources') | Out-Null
  @{ project = 'apilookup'; inputs = @($bw); apps = @(); files = 1 } | ConvertTo-Json | Set-Content (Join-Path (Maps) 'apilookup\project.json')
  Doc (Join-Path $bw 'Catalog.oml') 'Catalog' 'Core' 'Service' @{
    name = 'Catalog'; application = 'Shop App'; entities = @(); structures = @(); processes = @(); timers = @()
    restConsumed = @(
      @{ name = 'Inventory'; methods = @(@{ name = 'GetCount'; verb = 'GET'; url = '/stock' }) },
      @{ name = 'Invoices'; methods = @(@{ name = 'GetCount'; verb = 'GET'; url = '/invoices' }) })
    flows = @(
      (Flow 'GetCount' 'ServerAction'),
      (Flow 'ReadStock' 'ServerAction' @(@{ type = 'rest'; module = 'Catalog'; api = 'Inventory'; target = 'GetCount' })),
      (Flow 'ReadInvoices' 'ServerAction' @(@{ type = 'rest'; module = 'Catalog'; api = 'Invoices'; target = 'GetCount' })))
  } 'apilookup'
  $u = Json map uses inventory.GetCount --project apilookup
  Require ($u.definedIn.Count -eq 1 -and $u.definedIn[0].api -eq 'Inventory' -and $u.definedIn[0].url -eq '/stock') "API-qualified definitions: $($u.definedIn | ConvertTo-Json -Compress)"
  Require ($u.calledBy.Count -eq 1 -and $u.calledBy[0].flow -eq 'Catalog/ReadStock') 'only the caller of Inventory.GetCount'
  foreach ($target in 'GetCount', 'Catalog.GetCount') {
    $u = Json map uses $target --project apilookup
    $apis = @($u.definedIn | Where-Object kind -eq 'REST method' | ForEach-Object api | Sort-Object)
    Require (($apis -join ',') -eq 'Inventory,Invoices' -and @($u.definedIn | Where-Object kind -eq 'ServerAction').Count -eq 1) "missing definition for $target"
  }
  $u = Json map uses Catalog.ReadStock --project apilookup
  Require ($u.definedIn.Count -eq 1 -and $u.definedIn[0].kind -eq 'ServerAction') 'module-local action lookup'
  # Two modules consume Inventory.GetCount. Neither owns the method exclusively.
  Doc (Join-Path $bw 'Shipping.oml') 'Shipping' 'Core' 'Service' @{
    name = 'Shipping'; application = 'Shop App'; entities = @(); flows = @()
    restConsumed = @(@{ name = 'Inventory'; methods = @(@{ name = 'GetCount'; verb = 'GET'; url = '/stock' }) })
  } 'apilookup'
  @{ project = 'apilookup'; inputs = @($bw); apps = @(); files = 2 } | ConvertTo-Json | Set-Content (Join-Path (Maps) 'apilookup\project.json')
  $changes = Join-Path $Tmp 'api-changes.txt'
  Set-Content $changes 'Inventory.GetCount'
  $report = Json map impact --change $changes --project apilookup
  Require ($report.counts.modules -eq 2 -and -not $report.changed[0].module -and -not ($report.next -like 'oml studio versions *')) 'do not choose an arbitrary consumer for version history'
  Write-Host 'ok   map uses: API qualification separates same-named REST methods and local actions'

  Doc (Join-Path $bw 'Shop.oml') 'Shop' 'Core' 'Service' @{ name = 'Shop'; application = 'Shop App'; structures = @(); restConsumed = @(); processes = @()
    entities = @(@{ name = 'Order' }, @{ name = 'Product' }, @{ name = 'AuditLog' }, @{ name = 'Country'; static = $true })
    restExposed = @(@{ name = 'orders'; methods = @(@{ name = 'Get'; verb = 'GET'; url = '/orders/{Id}' }) })
    timers = @(@{ name = 'Nightly'; action = 'SaveOrder'; schedule = 'daily' })
    # The model could not give who uses Quiet (usesUnread): oml studio uses calls the map half notCovered for it.
    usesUnread = @('Shop.Quiet')
    flows = @(
      (Flow 'orders/Get' 'RestServiceAction' @(@{ type = 'action'; node = 'L'; module = 'Shop'; target = 'ListOrders' })),
      (Flow 'ListOrders' 'ServerAction' @() @(@{ node = 'Q'; entities = @('Order', 'Product', 'Country') }) $true),
      (Flow 'SaveOrder' 'ServerAction' @(@{ type = 'entity'; node = 'C'; module = 'Shop'; target = 'CreateOrder'; entity = 'Order'; op = 'create' }, @{ type = 'action'; node = 'N'; module = 'Shop'; target = 'LogIt' })),
      (Flow 'LogIt' 'ServerAction' @(@{ type = 'entity'; node = 'C'; module = 'Shop'; target = 'CreateAuditLog'; entity = 'AuditLog'; op = 'create' })),
      (Flow 'Notify' 'ServerAction' @(@{ type = 'action'; node = 'N'; module = 'Shop'; target = 'LogIt' }) @() $true)) }
  # Web's timer runs Shop's Idle2 (a referenced action, actionModule Shop): a use of Idle2 outside Shop.
  Doc (Join-Path $bw 'Web.oml') 'Web' 'EndUser' 'Reactive' @{ name = 'Web'; application = 'Shop App'; entities = @(); structures = @(); restExposed = @(); processes = @()
    timers = @(@{ name = 'WebNightly'; action = 'Idle2'; actionModule = 'Shop'; schedule = 'daily' })
    # The Home screen names Shop's Hook in a property (otherUses, type reference): a use outside the flows.
    otherUses = @(@{ path = 'MainFlow/Home'; kind = 'Screen'; calls = @(@{ node = 'OnReady'; type = 'reference'; module = 'Shop'; target = 'Hook' }) })
    restConsumed = @(@{ name = 'Pay'; baseUrl = 'https://pay.example'; methods = @(@{ name = 'Charge'; verb = 'POST'; url = '/charge' }) })
    flows = @(
      (Flow 'MainFlow/Home/OnClick' 'ClientAction' @(@{ type = 'action'; node = 'L'; module = 'Shop'; target = 'ListOrders' })),
      (Flow 'MainFlow/Home/Pay' 'ClientAction' @(@{ type = 'rest'; node = 'P'; module = 'Web'; api = 'Pay'; target = 'Charge' })),
      (Flow 'Notify' 'ServerAction' @(@{ type = 'action'; node = 'L'; module = 'Shop'; target = 'ListOrders' })),
      # A module client action Refresh and the Cart screen's own Refresh and Load (OnReady calls those two, by path);
      # the Basket screen calls the module's Refresh.
      (Flow 'Refresh' 'ClientAction'),
      (Flow 'MainFlow/Cart/Refresh' 'ScreenAction'),
      (Flow 'MainFlow/Cart/Load' 'ScreenAction'),
      (Flow 'MainFlow/Cart/OnReady' 'ScreenAction' @(@{ type = 'action'; node = 'R'; module = 'Web'; target = 'Refresh'; path = 'MainFlow/Cart/Refresh' }, @{ type = 'action'; node = 'L'; module = 'Web'; target = 'Load'; path = 'MainFlow/Cart/Load' })),
      (Flow 'MainFlow/Basket/Go' 'ScreenAction' @(@{ type = 'action'; node = 'G'; module = 'Web'; target = 'Refresh' }))) }
  # A module with 60 entities (nothing reads or writes them) and 30 timers: brief lists every one, no cut, no 'N more'.
  Doc (Join-Path $bw 'Big.oml') 'Big' 'Core' 'Service' @{ name = 'Big'; application = 'Shop App'; structures = @(); restConsumed = @(); restExposed = @(); processes = @()
    entities = @(1..60 | ForEach-Object { @{ name = "Ent$_" } })
    timers = @(1..30 | ForEach-Object { @{ name = "Tm$_"; action = 'Act'; schedule = 'daily' } })
    flows = @((Flow 'Act' 'ServerAction')) }
  @{ project = 'shop'; inputs = @($bw); apps = @(); builtAt = '2026-01-01T00:00:00Z'; files = 3 } | ConvertTo-Json | Set-Content (Join-Path (Maps) 'shop\project.json')
  Push-Location $bw
  try {
    $b = Json map brief --project shop
    $show = $b | ConvertTo-Json -Compress -Depth 8
    Require ($LASTEXITCODE -eq 0 -and $b.applications[0].name -eq 'Shop App' -and @($b.applications[0].modules).Count -eq 3 -and -not $b.stale) "brief applications: $show"
    Require (@($b.entryPoints.restExposed) -contains 'Shop.orders.Get GET /orders/{Id} -> Shop/orders/Get' -and @($b.entryPoints.timers) -contains 'Shop.Nightly -> SaveOrder (daily)') "brief entry points: $show"
    Require (@($b.entryPoints.ui) -contains 'Web/MainFlow/Home: OnClick, Pay' -and @($b.entryPoints.publicActions) -like 'Shop.ListOrders <- 2 call(s) from Web') "brief ui and public actions: $show"
    Require (@($b.data.'Shop.Order'.writtenBy) -contains 'Shop/SaveOrder (create)' -and @($b.data.'Shop.Order'.readBy) -contains 'Shop/ListOrders' -and $b.data.'Shop.Country'.static) "brief data: $show"
    Require ((@($b.notice.neverWritten) -join ',') -eq 'Shop.Product' -and (@($b.notice.neverRead) -join ',') -eq 'Shop.AuditLog' -and @($b.notice.sameNameInSeveralModules) -contains 'Notify (ServerAction): Shop, Web') "brief notice: $show"
    Require (@($b.consumedApis) -contains 'Web.Pay.Charge POST /charge <- Web/MainFlow/Home/Pay') "brief consumed APIs: $show"
    Require (@($b.next) -contains 'oml flow Shop.oml orders/Get' -and @($b.next) -contains 'oml flow Shop.oml SaveOrder' -and @($b.next) -contains 'oml check --in .' -and @($b.next).Count -le 8) "brief next: $show"
    Require (@($b.data.PSObject.Properties).Count -eq 64 -and @($b.notice.neitherReadNorWritten).Count -ge 60 -and @($b.entryPoints.timers).Count -eq 32 -and -not $b.cut -and $show -notmatch ' more' -and $show -notmatch 'not shown') "brief returns every entity and timer: $($b.data.PSObject.Properties.Count) entities, $(@($b.entryPoints.timers).Count) timers"
    $w = Json map brief --module web --project shop
    Require ($LASTEXITCODE -eq 0 -and @($w.applications[0].modules).Count -eq 1 -and -not $w.entryPoints.restExposed -and -not $w.data.'Shop.Order' -and @($w.notice.sameNameInSeveralModules) -contains 'Notify (ServerAction): Shop, Web' -and @($w.next) -contains 'oml check Web.oml') "brief --module: $($w | ConvertTo-Json -Compress -Depth 8)"
    $x = Json map brief --module Nope --project shop
    Require ($LASTEXITCODE -eq 1 -and $x.error -like "No module named 'Nope'*Shop, Web*") "brief unknown module: $($x | ConvertTo-Json -Compress)"
    # docs.folders: with a notes folder set, brief adds the top 2 notes about the module (or the applications) as notes; not set, no field.
    Require ($null -eq $b.notes -and $null -eq $w.notes) 'brief has notes without docs.folders'
    $notesDir = Join-Path $Tmp 'brief-notes'; New-Item -ItemType Directory -Force $notesDir | Out-Null
    Set-Content (Join-Path $notesDir 'Web notes.md') "# Web module`n`nThe Web module shows the Cart and Basket screens and takes payments.`n"
    New-Item -ItemType Directory -Force (Join-Path $bw '.oml') | Out-Null
    Set-TestConfig $bw @{ 'docs.folders' = @($notesDir) }
    $n = Json map brief --module Web --project shop
    Require ($LASTEXITCODE -eq 0 -and @($n.notes).Count -ge 1 -and @($n.notes).Count -le 2 -and $n.notes[0].title -eq 'Web module' -and $n.notes[0].source -eq 'brief-notes' -and $n.notes[0].open -like 'oml doc open "*Web notes.md"') "brief notes: $($n | ConvertTo-Json -Compress -Depth 6)"
    Remove-Item (Join-Path $bw '.oml') -Recurse -Force
    # map impact Web.Refresh (a module client action) follows calls to it only, never the Cart screen's own Refresh;
    # the impact report from a names file too. The screen action by its path, and Load (only a screen action has that
    # name), still find OnReady.
    $i = Json map impact Web.Refresh --project shop
    Require ($LASTEXITCODE -eq 0 -and (@($i.affected | ForEach-Object flow) -join ',') -eq 'Web/MainFlow/Basket/Go') "impact of a module action next to a same-named screen action: $($i | ConvertTo-Json -Compress -Depth 6)"
    Set-Content (Join-Path $bw 'names.txt') 'Web.Refresh'
    $r = Json map impact --change (Join-Path $bw 'names.txt') --project shop
    $show = $r | ConvertTo-Json -Compress -Depth 12
    Require ($LASTEXITCODE -eq 0 -and $show -match 'Basket/Go' -and $show -notmatch 'Cart/OnReady') "impact report of a module action next to a same-named screen action: $show"
    $i = Json map impact Web.MainFlow/Cart/Refresh --project shop
    Require ((@($i.affected | ForEach-Object flow) -join ',') -eq 'Web/MainFlow/Cart/OnReady') "impact of a screen action by its path: $($i | ConvertTo-Json -Compress -Depth 6)"
    $i = Json map impact Web.Load --project shop
    Require ((@($i.affected | ForEach-Object flow) -join ',') -eq 'Web/MainFlow/Cart/OnReady') "impact of a name only a screen action has: $($i | ConvertTo-Json -Compress -Depth 6)"
    # oml studio uses, map half alone (no Service Studio): an action whose referers the model could not give is notCovered,
    # never answered; a timer in another module that runs a referenced action is a use (only the producer's timers counted).
    $s = Json studio uses Shop.Quiet --kind ServerAction --project shop
    $e = $s.elements[0]
    Require ($LASTEXITCODE -eq 1 -and $e.map -eq 'notCovered' -and $e.mapNote -match 'could not read who uses Quiet in Shop' -and $e.verdict -eq 'unknown' -and $null -eq $e.safeToDelete) "uses of an action whose uses were not read: $($s | ConvertTo-Json -Compress -Depth 8)"
    $s = Json studio uses Shop.Idle2 --kind ServerAction --project shop
    $e = $s.elements[0]
    Require ($e.verdict -eq 'inUse' -and @(($e.usedIn | Where-Object module -eq 'Web').flows) -contains 'timer WebNightly (runs it)') "a timer of another module runs the action: $($s | ConvertTo-Json -Compress -Depth 8)"
    if (-not $CachedOnly) {
    # A real timer that runs an action: the timer facts hold it (startedBy) and the timer is no use outside the flows as well. A
    # referer under a timer is left out only when that timer's Action is this action (compared on the model; an Action that
    # cannot be read, or another one, keeps the referer as an outside "reference" so a use is never lost).
    $tmIn = Join-Path $Tmp 'tm-in'; New-Item -ItemType Directory -Force $tmIn | Out-Null
    $tmSpec = Join-Path $Tmp 'tm.json'
    Set-Content -LiteralPath $tmSpec -Value '{ "serverActions": [{ "name": "Sweep", "outputs": [{ "name": "Done", "type": "Boolean" }], "flow": [{ "kind": "assign", "name": "Mark", "assign": { "Done": "True" } }] }], "timers": [{ "name": "Nightly", "action": "Sweep", "schedule": "WhenPublished" }] }'
    & $Oml new (Join-Path $Tmp 'tm-blank.oml') --name TimerHost --kind CrossDevice | Out-Null
    $r = Json apply (Join-Path $Tmp 'tm-blank.oml') $tmSpec (Join-Path $tmIn 'TimerHost.oml')
    Require $r.saved "fixture TimerHost: $($r | ConvertTo-Json -Compress -Depth 5)"
    $tmWork = Join-Path $Tmp 'tm-project'; New-Item -ItemType Directory -Force $tmWork | Out-Null
    Push-Location $tmWork
    try {
      $b = Json map build tm --in $tmIn
      Require ($LASTEXITCODE -eq 0 -and $b.read -eq 1) "map build of the timer module: $($b | ConvertTo-Json -Compress)"
      # map uses lists flows only: the timer is no caller there, and no use outside the flows either.
      $u = Json map uses TimerHost.Sweep
      Require (@($u.calledBy).Count -eq 0) "a timer's action, map uses: no caller, no outside use: $($u | ConvertTo-Json -Compress -Depth 6)"
      # oml studio uses (map half, no Service Studio) counts the timer once, as the timer that runs it, never also as a reference.
      $s = Json studio uses TimerHost.Sweep --kind ServerAction --project tm
      $e = $s.elements[0]
      Require ($e.map -eq 'answered' -and @($e.usedIn).Count -eq 1 -and $e.usedIn[0].calls -eq 1 -and @($e.usedIn[0].flows).Count -eq 1 -and $e.usedIn[0].flows[0] -eq 'timer Nightly (runs it)') "a timer's action, studio uses: the timer once, no outside use: $($s | ConvertTo-Json -Compress -Depth 8)"
    } finally { Pop-Location }
    }
    # A property that names an action (otherUses, type reference) is marked outside: oml studio uses counts only those as outside the flows.
    $u = Json map uses Shop.Hook --project shop
    Require (@($u.calledBy | Where-Object { $_.flow -eq 'Web/MainFlow/Home' -and $_.outside -eq $true -and $_.use -eq 'reference: Web/MainFlow/Home names it (OnReady)' }).Count -eq 1) "uses of an action a property names: $($u | ConvertTo-Json -Compress -Depth 6)"
    # map api on an EXPOSED method answers with the module, the flow that implements it and what it calls.
    $a = Json map api orders --project shop
    Require ($LASTEXITCODE -eq 1 -and $a.error -like "'orders' is a REST API exposed by Shop*orders.Get*") "api exposed API name: $($a | ConvertTo-Json -Compress)"
    $a = Json map api Nope.Nope --project shop
    Require ($LASTEXITCODE -eq 1 -and $a.error -like 'No REST method named*') "api unknown: $($a | ConvertTo-Json -Compress)"
    # (last: the script's exit code is the last command's)
    $a = Json map api orders.Get --project shop
    Require ($LASTEXITCODE -eq 0 -and $a.exposed -and $a.module -eq 'Shop' -and $a.verb -eq 'GET' -and $a.implementedBy -eq 'Shop/orders/Get' -and @($a.calls) -contains 'Shop.ListOrders' -and @($a.next) -contains 'oml flow Shop.oml orders/Get') "api exposed: $($a | ConvertTo-Json -Compress -Depth 6)"
  } finally { Pop-Location }
  Write-Host 'ok   map brief: applications, entry points, data, notice, consumed APIs, next, --module; map api on an exposed method'
} finally {
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Remove-TestWorkFolder $Tmp
}
