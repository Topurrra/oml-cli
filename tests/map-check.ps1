# oml map: build an application map of two modules (an integration module that calls a REST API inside public wrapper
# actions, and a core module that calls the wrappers, saves the result in an entity and launches a process on it), then
# check every query: overview, uses, impact, data, api with its chain through the wrappers, the project remembered by
# the folder, reuse of unchanged files, stale and removed files, and the errors. Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'map'
$saved = @{}; foreach ($n in 'OML_MAPS', 'OML_LOG') { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
try {
  function Require($condition, $message) { if (-not $condition) { throw "map: $message" } }
  function Json { param([Parameter(ValueFromRemainingArguments)]$a) $out = & $Oml @a; ($out -join "`n") | ConvertFrom-Json }
  $env:OML_LOG = '0'; $env:OML_MAPS = Join-Path $Tmp 'maps'
  $in = Join-Path $Tmp 'in'; New-Item -ItemType Directory $in | Out-Null
  $work = Join-Path $Tmp 'project'; New-Item -ItemType Directory $work | Out-Null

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

    # 3. Data lineage: the API output saved in the entity, through the wrapper; the entity feeds the next API.
    $d = Json map data Customer
    Require ($d.writtenBy[0].flow -eq 'CrmCore/SyncCustomer' -and $d.readBy -contains 'CrmCore/LoadCredits' -and $d.launches[0].process -eq 'CustomerCredits') "data: $($d | ConvertTo-Json -Compress -Depth 6)"
    $from = $d.valuesFrom | Where-Object attribute -eq 'ExternalId'
    Require ($from.from -eq 'api:CrmApi.GetClient.out:Response.CustomerId' -and $from.via -like '*GetClientInfo*SyncCustomer*') "data valuesFrom: $($from | ConvertTo-Json -Compress)"
    Require (($d.valuesTo | Where-Object attribute -eq 'ExternalId').to -eq 'api:CrmApi.GetCreditLines.in:CustomerId') 'data valuesTo'
    Write-Host 'ok   map data: API output -> entity attribute -> next API input, through wrappers'
    # The tracing on a large map (10,000 flows): it was quadratic and hung map data, map api and mock on ~100 modules.
    $s = Json map selftest
    Require ($LASTEXITCODE -eq 0 -and $s.ok) "map selftest: $($s | ConvertTo-Json -Compress)"
    Write-Host "ok   map data on 10,000 flows in $($s.ms) ms"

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
    $m = Json mock --all --out (Join-Path $Tmp 'mocks')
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
    $again = Json mock --all --out (Join-Path $Tmp 'mocks2')
    Require ((Get-Content (Join-Path $Tmp 'mocks2\CrmApi\GetClient\normal.json') -Raw) -eq (Get-Content (Join-Path $mocks 'CrmApi\GetClient\normal.json') -Raw)) 'mock: not deterministic'
    # The personas file: the developer's own test values flow through the whole chain.
    $personas = Join-Path $Tmp 'personas.json'
    '[{"name":"anna","items":1,"values":{"Customer.ExternalId":"C-77","Customer.Name":"Anna Smith"}},{"name":"down","status":503}]' | Set-Content $personas
    $m = Json mock --all --personas $personas --out (Join-Path $Tmp 'mocks3')
    $anna = Get-Content (Join-Path $Tmp 'mocks3\CrmApi\GetClient\anna.json') -Raw | ConvertFrom-Json
    Require ($anna.CustomerId -eq 'C-77' -and $anna.FullName -eq 'Anna Smith') "mock personas: $($anna | ConvertTo-Json -Compress)"
    Require ((Get-Content (Join-Path $Tmp 'mocks3\CrmApi\checklist.md') -Raw) -match 'CustomerId=C-77 \(query\)') 'mock personas: the chain uses the given value'
    '[{"name":"leak","values":{"Customer.ExternalId":"ghp_1234567890abcdefghijklmnopqrstuvwxyzAB"}}]' | Set-Content $personas
    $bad = Json mock --all --personas $personas --out (Join-Path $Tmp 'mocks4')
    Require ($LASTEXITCODE -eq 2 -and ($bad.error -like '*secret*' -or $bad.error -like '*token*')) "mock: a secret in personas must be refused: $($bad | ConvertTo-Json -Compress)"
    # A sample response in the module gives the shape: its extra fields stay, lists follow the persona, linked fields get the chain's value.
    $source = Get-ChildItem (Join-Path $env:OML_MAPS 'crm\sources') -Filter *.json | Where-Object { (Get-Content $_.FullName -Raw) -match '"GetClient"' } | Select-Object -First 1
    $doc = Get-Content $source.FullName -Raw | ConvertFrom-Json -Depth 50
    $method = ($doc.facts[0].restConsumed[0].methods | Where-Object name -eq 'GetClient')
    $method.sampleResponse = '{"CustomerId":"X1","FullName":"Ann","Since":"2020-01-31","Tags":[{"T":"vip"}]}'
    $doc | ConvertTo-Json -Depth 50 -Compress | Set-Content $source.FullName
    Json mock CrmApi.GetClient --out (Join-Path $Tmp 'mocks5') | Out-Null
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
    $cached = Get-ChildItem (Join-Path $env:OML_MAPS 'crm\sources') -Filter *.json | Where-Object { (Get-Content $_.FullName -Raw) -match 'CrmIS\.oml' } | Select-Object -First 1
    $doc = Get-Content $cached.FullName -Raw | ConvertFrom-Json; $doc | Add-Member partial $true -Force; $doc | ConvertTo-Json -Depth 100 -Compress | Set-Content $cached.FullName
    $b = Json map build crm
    Require ($b.read -eq 1 -and $b.reused -eq 1) "rebuild after a partial read: $($b | ConvertTo-Json -Compress)"
    $doc = Get-Content $cached.FullName -Raw | ConvertFrom-Json; $doc.schema = '1'; $doc | ConvertTo-Json -Depth 100 -Compress | Set-Content $cached.FullName
    $b = Json map build crm
    Require ($b.read -eq 1 -and $b.reused -eq 1) "rebuild after an old schema: $($b | ConvertTo-Json -Compress)"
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

  # 8. map brief on a map written for it (no Service Studio): Shop (Core) exposes orders.Get, has a timer, writes Order,
  # reads Product that nothing writes, writes AuditLog that nothing reads, reads the static Country; Web (EndUser) calls
  # Shop.ListOrders from a screen, consumes Pay.Charge, and has its own Notify action like Shop.
  $env:OML_MAPS = Join-Path $Tmp 'maps-brief'
  $bw = Join-Path $Tmp 'brief'; New-Item -ItemType Directory -Force (Join-Path $env:OML_MAPS 'shop\sources'), $bw | Out-Null
  function Doc($file, $module, $layer, $kind, $fact) {
    Set-Content $file 'not a module' -NoNewline
    $fi = Get-Item $file
    @{ schema = '2'; file = $fi.FullName; size = $fi.Length; mtime = $fi.LastWriteTimeUtc.Ticks; edges = @()
       modules = @(@{ name = $module; application = 'Shop App'; external = $false; layer = $layer; kind = $kind; counts = @{ entities = @($fact.entities).Count } })
       facts = @($fact) } | ConvertTo-Json -Depth 30 -Compress | Set-Content (Join-Path $env:OML_MAPS "shop\sources\$module.json")
  }
  function Flow($path, $kind, $calls = @(), $reads = @(), $public = $null) { @{ path = $path; kind = $kind; public = $public; inputs = @(); outputs = @(); calls = @($calls); reads = @($reads); assigns = @() } }
  Doc (Join-Path $bw 'Shop.oml') 'Shop' 'Core' 'Service' @{ name = 'Shop'; application = 'Shop App'; structures = @(); restConsumed = @(); processes = @()
    entities = @(@{ name = 'Order' }, @{ name = 'Product' }, @{ name = 'AuditLog' }, @{ name = 'Country'; static = $true })
    restExposed = @(@{ name = 'orders'; methods = @(@{ name = 'Get'; verb = 'GET'; url = '/orders/{Id}' }) })
    timers = @(@{ name = 'Nightly'; action = 'SaveOrder'; schedule = 'daily' })
    flows = @(
      (Flow 'orders/Get' 'RestServiceAction' @(@{ type = 'action'; node = 'L'; module = 'Shop'; target = 'ListOrders' })),
      (Flow 'ListOrders' 'ServerAction' @() @(@{ node = 'Q'; entities = @('Order', 'Product', 'Country') }) $true),
      (Flow 'SaveOrder' 'ServerAction' @(@{ type = 'entity'; node = 'C'; module = 'Shop'; target = 'CreateOrder'; entity = 'Order'; op = 'create' }, @{ type = 'action'; node = 'N'; module = 'Shop'; target = 'LogIt' })),
      (Flow 'LogIt' 'ServerAction' @(@{ type = 'entity'; node = 'C'; module = 'Shop'; target = 'CreateAuditLog'; entity = 'AuditLog'; op = 'create' })),
      (Flow 'Notify' 'ServerAction' @(@{ type = 'action'; node = 'N'; module = 'Shop'; target = 'LogIt' }) @() $true)) }
  Doc (Join-Path $bw 'Web.oml') 'Web' 'EndUser' 'Reactive' @{ name = 'Web'; application = 'Shop App'; entities = @(); structures = @(); restExposed = @(); processes = @(); timers = @()
    restConsumed = @(@{ name = 'Pay'; baseUrl = 'https://pay.example'; methods = @(@{ name = 'Charge'; verb = 'POST'; url = '/charge' }) })
    flows = @(
      (Flow 'MainFlow/Home/OnClick' 'ClientAction' @(@{ type = 'action'; node = 'L'; module = 'Shop'; target = 'ListOrders' })),
      (Flow 'MainFlow/Home/Pay' 'ClientAction' @(@{ type = 'rest'; node = 'P'; module = 'Web'; api = 'Pay'; target = 'Charge' })),
      (Flow 'Notify' 'ServerAction' @(@{ type = 'action'; node = 'L'; module = 'Shop'; target = 'ListOrders' }))) }
  # A module with 60 entities (nothing reads or writes them) and 30 timers: brief lists every one, no cut, no 'N more'.
  Doc (Join-Path $bw 'Big.oml') 'Big' 'Core' 'Service' @{ name = 'Big'; application = 'Shop App'; structures = @(); restConsumed = @(); restExposed = @(); processes = @()
    entities = @(1..60 | ForEach-Object { @{ name = "Ent$_" } })
    timers = @(1..30 | ForEach-Object { @{ name = "Tm$_"; action = 'Act'; schedule = 'daily' } })
    flows = @((Flow 'Act' 'ServerAction')) }
  @{ project = 'shop'; inputs = @($bw); apps = @(); builtAt = '2026-01-01T00:00:00Z'; files = 3 } | ConvertTo-Json | Set-Content (Join-Path $env:OML_MAPS 'shop\project.json')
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
    Require (@($b.data.PSObject.Properties).Count -eq 64 -and @($b.notice.neitherReadNorWritten).Count -ge 60 -and @($b.entryPoints.timers).Count -eq 31 -and -not $b.cut -and $show -notmatch ' more' -and $show -notmatch 'not shown') "brief returns every entity and timer: $($b.data.PSObject.Properties.Count) entities, $(@($b.entryPoints.timers).Count) timers"
    $w = Json map brief --module web --project shop
    Require ($LASTEXITCODE -eq 0 -and @($w.applications[0].modules).Count -eq 1 -and -not $w.entryPoints.restExposed -and -not $w.data.'Shop.Order' -and @($w.notice.sameNameInSeveralModules) -contains 'Notify (ServerAction): Shop, Web' -and @($w.next) -contains 'oml check Web.oml') "brief --module: $($w | ConvertTo-Json -Compress -Depth 8)"
    $x = Json map brief --module Nope --project shop
    Require ($LASTEXITCODE -eq 1 -and $x.error -like "No module named 'Nope'*Shop, Web*") "brief unknown module: $($x | ConvertTo-Json -Compress)"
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
