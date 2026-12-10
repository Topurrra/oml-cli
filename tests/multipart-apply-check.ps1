# Multi-part apply (one `oml apply <source> <part1.json> <part2.json> <staged>` for several spec parts):
#   1. the worked example runs: two spec parts built from recipes, spec check, ONE multi-part apply, review --md, check, a batch of two read steps;
#   2. the same part given twice is refused (saved=false): parts must not repeat an element.
# Formerly tests/architect-check.ps1, which also checked the retired conductor guide (skill/architect.md). Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'multipart'
try {
$repo = Split-Path $PSScriptRoot -Parent
$work = Join-Path $Tmp 'multipart-apply-check'; Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $work | Out-Null
function Fail($m) { throw "multipart-apply: $m" }
function Run([string[]]$a) {
  $out = & $Oml @a 2>&1
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = ($out | ForEach-Object { "$_" }) -join "`n" }
}

# --- 1. The worked example. ---
function Ok($r, $what) { if ($LASTEXITCODE -ne 0 -or -not $r.saved -or $r.newErrors.Count -or $r.reopenNewErrors.Count -or $r.problems.Count) { Fail "$what failed: $($r | ConvertTo-Json -Depth 8 -Compress)" } }
$oldTemp = $env:TEMP; $oldTmp = $env:TMP
$env:TEMP = $work; $env:TMP = $work
try {
$ui = Join-Path $work 'ui-base.json'
Set-Content $ui -Encoding utf8 @'
{ "blocks": [ { "name": "LayoutTopMenu", "flow": "Common", "widgets": [
    { "type": "Placeholder", "name": "Title" }, { "type": "Placeholder", "name": "Actions" },
    { "type": "Placeholder", "name": "MainContent" } ] } ],
  "onException": { "name": "OnException", "flow": "MainFlow", "nodes": [
    { "kind": "exceptionHandler", "name": "OnAllErrors", "exception": "AllExceptions", "logError": true },
    { "kind": "message", "message": "\"Something went wrong\"", "type": "error" } ] },
  "globalExceptionHandler": "MainFlow/OnException" }
'@
& $Oml new (Join-Path $work 'shop0.oml') --name Shop --kind CrossDevice | Out-Null
$r = & $Oml apply (Join-Path $work 'shop0.oml') $ui (Join-Path $work 'shop.oml') | ConvertFrom-Json; Ok $r 'Shop base'
& $Oml new (Join-Path $work 'core0.oml') --name Core --kind CrossDevice | Out-Null
$coreSpec = Join-Path $work 'core.json'
Set-Content $coreSpec -Encoding utf8 '{ "entities": [{ "name": "Customer", "public": true, "attributes": [{ "name": "Name", "length": 100 }, { "name": "Email", "type": "Email", "length": 250 }] }] }'
$r = & $Oml apply (Join-Path $work 'core0.oml') $coreSpec (Join-Path $work 'core.oml') | ConvertFrom-Json; Ok $r 'Core'
$shop = Join-Path $work 'shop.oml'; $core = Join-Path $work 'core.oml'

# Part A: the list-search-paging recipe with the names of an Orders screen.
$a = (Get-Content -Raw (Join-Path $repo 'skill/recipes/list-search-paging.jsonc')) -creplace 'Customers', 'Orders' -creplace 'Customer', 'Order' -creplace '\bName\b', 'Number' -creplace '\bCity\b', 'Status' -creplace 'No customers match', 'No orders match'
$partA = Join-Path $work 'orders-screen.json'; Set-Content $partA -Encoding utf8 $a
# Part B: copy the producer-reference recipe, then edit it. The test Core has no Product_GetById action, so the edit
# drops the execute node and the second element; the rest is a rename list.
$producer = $core -replace '\\', '/'
$partB = Join-Path $work 'customer-validate.json'
$b = Get-Content -Raw (Join-Path $repo 'skill/recipes/references-from-producer.jsonc')
$b = $b -replace '(?m)^\s*\{ "kind": "execute".*\r?\n', ''
$b = $b.Replace('tmp/recipes/producer.oml', $producer).Replace('"Product", "Product_GetById"', '"Customer"')
$b = $b.Replace('"UseCatalog"', '"Customer_Validate"').Replace('"name": "Id"', '"name": "CustomerId"').Replace('RecipeProducer.Product Identifier', 'Core.Customer Identifier')
$b = $b.Replace('"Counts products of the producer."', '"Checks that a customer of Core exists."')
$b = $b.Replace('{ "name": "ProductCount", "type": "Integer", "description": "Number of products." }', '{ "name": "IsValid", "type": "Boolean" }, { "name": "Reason", "type": "Text" }')
$b = $b.Replace('"name": "Products", "sources": ["RecipeProducer.Product"], "sorts": [{ "attribute": "Product.Name" }], "maxRecords": 10','"name": "FindCustomer", "sources": ["Core.Customer"], "filters": ["Customer.Id = CustomerId"], "maxRecords": 1')
$b = $b.Replace('{ "ProductCount": "Products.List.Length" }', '{ "IsValid": "NOT FindCustomer.List.Empty", "Reason": "\"\"" }')
if (($b -replace '(?m)^//.*','') -match 'Product') { Fail "recipe edit left 'Product' in part B: $b" }
Set-Content $partB -Encoding utf8 $b
foreach ($p in $partA, $partB) {
  $r = Run 'spec', 'check', $p
  if ($r.Exit -ne 0 -or $r.Text -notmatch '"ok":true') { Fail "spec check $p : $($r.Text)" }
}
# ONE apply for both parts.
$staged = Join-Path $work 'shop.staged.oml'
$r = & $Oml apply $shop $partA $partB $staged --describe-created | ConvertFrom-Json; Ok $r 'multi-part apply'
if (@($r.specs).Count -ne 2) { Fail "apply did not report both parts: $($r.specs)" }
foreach ($e in 'entity Order', 'screen Orders', 'serverAction Customer_Validate') { if ($r.created -notcontains $e) { Fail "apply did not create '$e': $($r.created -join ', ')" } }
# Only the one expected warning: the new action is called by nothing yet.
$other = @($r.newWarnings | Where-Object { $_ -and -not ($_.id -eq 'UnusedUserAction' -and @($_.samples | Where-Object { $_.detail -notlike "'Customer_Validate' action is never used*" }).Count -eq 0) })
if ($other.Count) { Fail "unexpected new warnings: $($other | ConvertTo-Json -Depth 6 -Compress)" }
if (-not @($r.newWarnings | Where-Object id -eq 'UnusedUserAction').Count) { Fail 'the expected UnusedUserAction warning is gone; update this check' }
$md = Join-Path $work 'shop.review.md'
$rv = & $Oml review $shop $staged --md $md | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $md) -or $rv.summary.added -lt 3 -or $rv.summary.risks -ne 0) { Fail "review: $($rv | ConvertTo-Json -Depth 5 -Compress)" }
$ck = & $Oml check $staged | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or $null -eq $ck.summary) { Fail 'check did not report' }
$rd = Join-Path $work 'reads.json'
$steps = foreach ($el in 'Orders', 'Customer_Validate') { , @('describe', $staged, $el) }
Set-Content $rd -Encoding utf8 (@{ steps = @($steps) } | ConvertTo-Json -Depth 5)
$pr = & $Oml batch $rd | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or @($pr.results | Where-Object exitCode -ne 0).Count -or @($pr.results).Count -ne 2) { Fail 'batch of two describe steps (Orders, Customer_Validate) failed' }
Write-Host "ok   multipart apply: 2 parts, one apply (saved, 0 newErrors, only UnusedUserAction), review --md ($($rv.summary.added) added, 0 risks), check, a batch of two describe steps"

# --- 2. A repeated part is refused. ---
$r = Run 'apply', $shop, $partA, $partA, (Join-Path $work 'dup.oml')
if ($r.Exit -eq 0 -or $r.Text -notmatch '"saved":false') { Fail "a repeated part was not refused: $($r.Text)" }
Write-Host 'ok   multipart apply: a repeated part gives saved=false'
} finally { $env:TEMP = $oldTemp; $env:TMP = $oldTmp }
} finally { Remove-TestWorkFolder $Tmp }
