# oml map impact, the plain report for people: a hand-written application map (no Service Studio: two applications, an
# integration module with a REST method behind a public wrapper, a core module whose screen action, timer and process
# reach it, an exposed REST method, and a module that only references it), then the report from names, from a review
# JSON, from a check --diff JSON and from a names file, with versions; the offline HTML page; the agents' JSON for one
# element unchanged; one English text table with every key and its .one/.many pair; and the errors. Throws on the
# first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'impact'
$saved = @{}; foreach ($n in 'LOCALAPPDATA') { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
try {
  function Require($condition, $message) { if (-not $condition) { throw "impact: $message" } }
  function Json { param([Parameter(ValueFromRemainingArguments)]$a) $out = & $Oml @a; ($out -join "`n") | ConvertFrom-Json }
  $env:LOCALAPPDATA = Join-Path $Tmp 'localappdata'

  # The map: project.json and one source document, as oml map build writes them (the input file is gone: stale, not fatal).
  $folder = Join-Path $env:LOCALAPPDATA 'oml-cli\maps\shop'
  New-Item -ItemType Directory (Join-Path $folder 'sources') -Force | Out-Null
  '{"project":"shop","files":1,"builtAt":"2026-12-01T10:00:00Z","inputs":["C:/nowhere"]}' | Set-Content (Join-Path $folder 'project.json')
  @'
{ "file": "C:/nowhere/shop.oap", "size": 1, "mtime": 1,
  "modules": [
    { "name": "CrmIS", "application": "Crm", "layer": "Foundation", "kind": "Service" },
    { "name": "ShopCore", "application": "Shop", "layer": "Core", "kind": "Service" },
    { "name": "ShopUI", "application": "Shop", "layer": "End-user", "kind": "Reactive" },
    { "name": "Reports", "application": "Back office", "layer": "End-user", "kind": "Reactive" } ],
  "edges": [ { "from": "ShopCore", "to": "CrmIS", "elements": [ { "name": "GetCredits" } ] },
             { "from": "Reports", "to": "CrmIS", "elements": [ { "name": "GetCredits" } ] } ],
  "facts": [
    { "name": "CrmIS", "application": "Crm", "entities": [], "structures": [], "processes": [], "timers": [], "restExposed": [],
      "restConsumed": [ { "name": "CrmApi", "baseUrl": "https://crm", "methods": [ { "name": "GetCreditLines", "verb": "GET", "url": "/credits" } ] } ],
      "flows": [ { "path": "GetCredits", "kind": "ServerAction", "public": true,
                   "calls": [ { "type": "rest", "node": "R", "api": "CrmApi", "target": "GetCreditLines", "module": "CrmIS" } ] } ] },
    { "name": "ShopCore", "application": "Shop", "entities": [ { "name": "Order" } ], "structures": [],
      "processes": [ { "name": "ApproveOrder", "launchOn": { "entity": "Order", "event": "Create" } } ],
      "timers": [ { "name": "NightlyCredits", "action": "SyncCredits", "schedule": "daily" } ],
      "restConsumed": [],
      "restExposed": [ { "name": "ShopApi", "methods": [ { "name": "Credits", "verb": "GET", "url": "/credits" } ] } ],
      "flows": [
        { "path": "LoadCredits", "kind": "ServerAction", "public": true, "calls": [ { "type": "action", "node": "A", "module": "CrmIS", "target": "GetCredits" } ] },
        { "path": "SyncCredits", "kind": "ServerAction", "calls": [ { "type": "action", "node": "A", "module": "ShopCore", "target": "LoadCredits" } ] },
        { "path": "ShopApi/Credits", "kind": "RestServiceMethod", "calls": [ { "type": "action", "node": "A", "module": "ShopCore", "target": "LoadCredits" } ] },
        { "path": "Order_Save", "kind": "ServerAction", "public": true, "calls": [ { "type": "entity", "node": "C", "entity": "Order", "op": "create" } ] } ] },
    { "name": "ShopUI", "application": "Shop", "entities": [], "structures": [], "processes": [], "timers": [], "restConsumed": [], "restExposed": [],
      "flows": [ { "path": "MainFlow/Checkout/OnPay", "kind": "ScreenAction", "calls": [ { "type": "action", "node": "A", "module": "ShopCore", "target": "Order_Save" }, { "type": "action", "node": "B", "module": "ShopCore", "target": "LoadCredits" } ] } ] },
    { "name": "Reports", "application": "Back office", "entities": [], "structures": [], "processes": [], "timers": [], "restConsumed": [], "restExposed": [], "flows": [] } ] }
'@ | Set-Content (Join-Path $folder 'sources\shop.json')

  # 1. One element and nothing else: the agents' JSON, as before.
  $j = Json map impact CrmApi.GetCreditLines --project shop
  Require ($LASTEXITCODE -eq 0 -and $j.affected -and -not $j.rings) "one element keeps the agents' JSON: $($j | ConvertTo-Json -Compress -Depth 6)"
  Write-Host 'ok   map impact <element>: the agents JSON is unchanged'

  # 2. Two elements: the report JSON. Rings, applications, tests, reach, story.
  $r = Json map impact CrmApi.GetCreditLines ShopCore.Order --project shop
  Require ($LASTEXITCODE -eq 0) "report: exit $LASTEXITCODE"
  $direct = @($r.rings.direct | ForEach-Object flow)
  Require ($direct -contains 'CrmIS/GetCredits' -and $direct -contains 'ShopCore/Order_Save') "direct ring: $($direct -join ', ')"
  Require (@($r.rings.near | ForEach-Object flow) -contains 'ShopCore/LoadCredits') "near ring: $($r.rings | ConvertTo-Json -Compress -Depth 6)"
  Require (@($r.rings.further | ForEach-Object flow) -contains 'ShopCore/SyncCredits') 'further ring: SyncCredits'
  Require ($r.reach.level -eq 'wide' -and $r.reach.text -like '*timer*' -and $r.verdict -like 'Wide change, high risk. *' -and @($r.reach.reasons).Count -ge 2) "reach: $($r.reach | ConvertTo-Json -Compress)"
  Require ($r.changed[0].module -eq 'CrmIS' -and $r.changed[0].application -eq 'Crm') 'a consumed API method belongs to the consuming module'
  Require (@($r.next) -like 'oml studio versions CrmIS *') 'version lookup needs the consuming module, not the API name'
  Require ($null -eq $r.lang -and $r.story[0] -eq 'This report is about 2 changed elements in 2 applications: Crm and Shop.') "story opens plainly: $($r.story[0])"
  $tests = @($r.tests | ForEach-Object what)
  Require (($tests -like 'Open the screen MainFlow/Checkout and run OnPay*') -and ($tests -like 'Run the timer NightlyCredits once*') -and ($tests -like 'Call ShopApi.Credits (GET /credits)*') -and ($tests -like '*ApproveOrder starts*')) "tests: $($tests -join ' | ')"
  Require (@($r.applications | ForEach-Object application) -contains 'Shop' -and @($r.applications | ForEach-Object application) -contains 'Crm') 'applications'
  Require (@($r.references | ForEach-Object module) -contains 'Reports' -or @($r.references).Count -eq 0) 'references'
  Require (@($r.story).Count -ge 3 -and $r.headline -like 'This change reaches*') "story: $($r.story -join ' ')"
  Require ($r.stale -like 'This report may be incomplete*1 file gone*oml map build shop' -and $r.stale -notmatch '\b0 ') "a missing input is reported plainly, not fatal: $($r.stale)"
  Require (@($r.next).Count -ge 1) 'next'
  # Tests carry an id (ticks are kept by it); people get what to prepare,
  # what the list leaves out, and the dates near the title.
  Require (@($r.tests | Where-Object { -not $_.id }).Count -eq 0 -and @($r.tests | ForEach-Object id) -contains 'api:ShopCore/ShopApi/Credits') "test ids: $(@($r.tests | ForEach-Object id) -join ', ')"
  Require (@($r.prepare).Count -ge 3 -and $r.prepare[0] -like 'Use a test environment*' -and ($r.prepare -like '*REST line*') -and ($r.prepare -like '*Service Center*')) "prepare: $($r.prepare -join ' | ')"
  Require ($r.limits -like 'This list leaves out*' -and $r.dates -like 'Report date: *' -and $r.title -eq 'Impact of a change to 2 elements in Crm and Shop') "limits, dates, title: $($r.limits) | $($r.dates) | $($r.title)"
  Require ($r.versionsHow -like '*--versions*' -and $r.story -notmatch 'one step away') "versionsHow, no ring counts in the story: $($r.versionsHow)"
  Write-Host 'ok   map impact with two elements: rings, reach, applications, tests, story'

  # 3. --change: a review JSON, a check --diff JSON, a names file; --versions gives the timeline.
  $review = Join-Path $Tmp 'review.json'
  '{"module":"ShopCore","summary":{"changes":2},"changes":[{"area":"logic","kind":"Server action","name":"LoadCredits","change":"changed","details":["input added"]},{"area":"data","kind":"Entity","name":"Order.Total","change":"changed","details":["type changed"]}]}' | Set-Content $review
  $versions = Join-Path $Tmp 'versions.json'
  '{"module":"ShopCore","publishedVersion":12,"versions":[{"version":12,"published":true,"uploadedBy":"ana","uploadedDate":"2026-11-30T09:00:00Z","comment":"credits"},{"version":11,"uploadedBy":"bo","uploadedDate":"2026-11-20T09:00:00Z"}]}' | Set-Content $versions
  $c = Json map impact --change $review --versions $versions --project shop
  Require ($LASTEXITCODE -eq 0 -and @($c.changed).Count -eq 2 -and $c.changed[1].element -eq 'ShopCore.Order.Total' -and $c.source -like 'the review*') "review change: $($c.changed | ConvertTo-Json -Compress -Depth 5)"
  Require (@($c.timeline).Count -eq 2 -and $c.timeline[0].by -eq 'ana' -and $c.timeline[0].published) "timeline: $($c.timeline | ConvertTo-Json -Compress)"
  $diff = Join-Path $Tmp 'diff.json'
  '{"rules":[{"rule":"x","introducedFindings":[{"module":"ShopCore","element":"Order_Save","title":"a title"}],"fixedFindings":[]}],"summary":{"introduced":1}}' | Set-Content $diff
  $d = Json map impact --change $diff --project shop
  Require ($LASTEXITCODE -eq 0 -and $d.changed[0].change -eq 'finding introduced' -and @($d.rings.direct | ForEach-Object flow) -contains 'ShopUI/MainFlow/Checkout/OnPay') "check --diff change: $($d | ConvertTo-Json -Compress -Depth 6)"
  # check --diff prints by rule (the title once per rule entry, a note per finding): the same change, with the title.
  '{"rules":[{"rule":"x","title":"a title","detail":"Rule text.","fixed":0,"introduced":1,"fixedFindings":[],"introducedFindings":[{"severity":"low","module":"ShopCore","element":"Order_Save","note":"Facts."}]}],"summary":{"introduced":1}}' | Set-Content $diff
  $d = Json map impact --change $diff --project shop
  Require ($LASTEXITCODE -eq 0 -and $d.changed[0].change -eq 'finding introduced' -and ($d | ConvertTo-Json -Compress -Depth 8).Contains('new finding: a title')) "check --diff change by rule: $($d | ConvertTo-Json -Compress -Depth 6)"
  $names = Join-Path $Tmp 'names.txt'
  "# changed today`nGetCredits`nNoSuchThing" | Set-Content $names
  $n = Json map impact --change $names --project shop
  Require ($LASTEXITCODE -eq 0 -and @($n.notFound) -contains 'NoSuchThing') "names file: $($n.notFound)"
  Write-Host 'ok   map impact --change: review, check --diff and names files; --versions timeline'

  # 4. --html: one offline page; never over a file without --force.
  $page = Join-Path $Tmp 'impact.html'
  $w = Json map impact --change $review --versions $versions --html $page --project shop
  Require ($LASTEXITCODE -eq 0 -and $w.written -eq $page -and (Test-Path $page)) "html: $($w | ConvertTo-Json -Compress)"
  $html = Get-Content $page -Raw
  Require ($html -notmatch '__IMPACT_JSON__' -and $html -match 'ShopCore.Order.Total' -and $html -notmatch '<script src' -and $html -notmatch '<link ') 'html: self-contained, data embedded'
  Require ($html -match '--bg: #fafafa' -and $html -match ':root\[data-theme="dark"\]') 'html: the dashboard tokens, light and dark'
  $again = Json map impact GetCredits --html $page --project shop
  Require ($LASTEXITCODE -eq 2 -and $again.error -like '*--force*') "html over a file: $($again | ConvertTo-Json -Compress)"
  $forced = Json map impact GetCredits --html $page --force --project shop
  Require ($LASTEXITCODE -eq 0 -and $forced.written) 'html --force'
  # Text from the map cannot end the script block.
  $evil = Join-Path $Tmp 'evil.txt'
  'Shop</script><script>alert(1)</script>' | Set-Content $evil
  Json map impact --change $evil --html (Join-Path $Tmp 'evil.html') --project shop | Out-Null
  Require ((Get-Content (Join-Path $Tmp 'evil.html') -Raw) -notmatch '<script>alert') 'html: escaped data'
  # The theme button names the theme a click switches to ("Light theme" while the page is dark);
  # never one fixed "Dark theme" label on a page that is already dark.
  Require ($html -match "button\.textContent = t\(value === 'dark' \? 'page\.lightTheme' : 'page\.darkTheme'\)" -and $html -notmatch "button\.textContent = t\('page\.darkTheme'\)") 'html: the theme button names the other theme'
  Require ($html -match '"page\.lightTheme":"Light theme"' -and $html -match '"page\.darkTheme":"Dark theme"') 'html: English theme labels'
  # --out <file.html> is --html here (the HTML report of check and review is --out): accepted as written.
  $outPage = Join-Path $Tmp 'impact-out.html'
  $o = Json map impact GetCredits --out $outPage --project shop
  Require ($LASTEXITCODE -eq 0 -and (Test-Path $outPage)) "map impact --out <file.html>: $($o | ConvertTo-Json -Compress)"
  Write-Host 'ok   map impact --html: one offline page in the dashboard look, escaped, no overwrite without --force, theme button names the other theme'

  # 6. The text table (src/Map/impact-text.json): English only, one string per key, every .one with its .many.
  $tablePath = Join-Path $PSScriptRoot '..\src\Map\impact-text.json'
  $table = Get-Content $tablePath -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
  $bad = @()
  foreach ($key in $table.Keys | Where-Object { $_ -ne '//' }) {
    $e = $table[$key]
    if (-not ($e -is [string]) -or [string]::IsNullOrWhiteSpace($e)) { $bad += "$key`: needs one English text"; continue }
    if ($e -match '[^\x00-\x7F\u2013\u2014\u2019\u2026\u00b7\u2192\u2190]') { $bad += "$key`: a character outside English text: $e" }
    if ($key -match '\.one$' -and -not $table.ContainsKey(($key -replace '\.one$', '.many'))) { $bad += "$key`: no .many" }
    if ($key -match '\.many$' -and -not $table.ContainsKey(($key -replace '\.many$', '.one'))) { $bad += "$key`: no .one" }
  }
  Require ($bad.Count -eq 0) "text table:`n  $($bad -join "`n  ")"
  Require ($table.Count -gt 100) "text table: $($table.Count) keys"
  Require ((Get-Content $page -Raw) -match '<html lang="en">' -and (Get-Content $page -Raw) -notmatch 'otherLanguage') 'en page: lang, no other-language link'
  # Every changed element in a known application: the title and the story name the applications.
  $p2 = Json map impact GetCredits Order_Save --project shop
  Require ($p2.title -eq 'Impact of a change to 2 elements in Crm and Shop' -and $p2.story[0] -eq 'This report is about 2 changed elements in 2 applications: Crm and Shop.') "applications in the title and story: $($p2.title) | $($p2.story[0])"
  # Eight elements of no known application: the story names every one, never "N more".
  $eight = @(1..8 | ForEach-Object { "Missing$_" })
  $p8 = Json map impact @eight --project shop
  Require ($LASTEXITCODE -eq 0 -and $p8.story[0] -like 'This report is about 8 elements: *' -and $p8.story[0] -notmatch 'more' -and @($eight | Where-Object { -not $p8.story[0].Contains($_) }).Count -eq 0) "the story lists every element: $($p8.story[0])"
  # No language option: --lang is an unknown option (exit 2).
  $null = Json map impact GetCredits --lang en --project shop
  Require ($LASTEXITCODE -eq 2) '--lang is not an option'
  Write-Host 'ok   map impact text: one English table, every .one with its .many, no language option'

  # 5. Errors.
  $e = Json map impact --project shop
  Require ($LASTEXITCODE -eq 2 -and $e.error -like 'Usage*') 'no element'
  $e = Json map impact --change (Join-Path $Tmp 'missing.json') --project shop
  Require ($LASTEXITCODE -eq 2 -and $e.error -like 'File not found*') 'missing change file'
  $e = Json map impact GetCredits --versions $review --project shop
  Require ($LASTEXITCODE -eq 2 -and $e.error -like '*not a versions list*') 'a review is not a versions file'
  $e = Json map impact GetCredits --force --project shop
  Require ($LASTEXITCODE -eq 2 -and $e.error -like '--force is for --html*') '--force without --html'
  $e = Json map impact GetCredits --module ShopCore --project shop
  Require ($LASTEXITCODE -eq 2) '--module'
  Write-Host 'ok   map impact errors: usage, missing files, wrong versions file, --force alone, --module'
}
finally {
  foreach ($n in $saved.Keys) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Remove-TestWorkFolder $Tmp
}
