param([string]$Oml, [string]$Tmp, [ValidateSet('all', 'functional', 'timing')][string]$Parts = 'all')   # functional: no timing assertion; timing: they are enforced and the script stops after them
# oml check: every rule fires exactly once on tests/check-bad.json and never on tests/check-clean.json,
# then the rules file, ignore globs, baseline, --fail-on, several modules, input errors and timing.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'check'
try {
$tests = $PSScriptRoot
$dir = Join-Path $Tmp ('check-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $dir -Force | Out-Null
function Assert($Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
# check prints every field in every finding by default (flat, as 2.2.2); --by-rule groups them. The lossless rule, written here on its own so the code cannot drift from
# it: category, title, fix from rules[rule]; aiMentorName the finding's, else the rule's; detail the finding's, else its
# note + ' ' + rules[rule].detail, else rules[rule].detail. --diff: the same per rules entry (title, detail).
function Has($o, [string]$Name) { $null -ne $o -and $o.PSObject.Properties.Name -contains $Name }
function Expand-Finding($f, $rule, [string[]]$From) {
    $g = [ordered]@{}
    foreach ($p in $f.PSObject.Properties) { if ($p.Name -ne 'note') { $g[$p.Name] = $p.Value } }
    foreach ($k in $From) { $g[$k] = $rule.$k }
    if (-not (Has $f 'detail')) { $g['detail'] = if (Has $f 'note') { $f.note + ' ' + $rule.detail } else { $rule.detail } }
    return $g
}
function Expand-Check($r) {
    if ((Has $r 'rules') -and $r.rules -isnot [array] -and (Has $r 'findings')) {
        $flat = [ordered]@{}
        foreach ($p in $r.PSObject.Properties) { if ($p.Name -notin 'rules', 'read') { $flat[$p.Name] = $p.Value } }
        $flat['findings'] = @(foreach ($f in $r.findings) {
            $rule = $r.rules.($f.rule)
            Assert ($null -ne $rule) "rules has no entry for $($f.rule)"
            $g = Expand-Finding $f $rule @('category', 'title', 'fix')
            if (-not (Has $f 'aiMentorName')) { $g['aiMentorName'] = $rule.aiMentorName }
            [pscustomobject]$g })
        return [pscustomobject]$flat
    }
    if ((Has $r 'rules') -and @($r.rules).Count -gt 0 -and (Has @($r.rules)[0] 'title')) {
        $flat = [ordered]@{}
        foreach ($p in $r.PSObject.Properties) { if ($p.Name -ne 'read') { $flat[$p.Name] = $p.Value } }
        $flat['rules'] = @(foreach ($e in $r.rules) {
            $g = [ordered]@{}
            foreach ($p in $e.PSObject.Properties) { if ($p.Name -notin 'title', 'detail') { $g[$p.Name] = $p.Value } }
            foreach ($key in 'fixedFindings', 'introducedFindings') {
                $g[$key] = @(foreach ($f in $e.$key) { $x = Expand-Finding $f $e @('title'); $x['rule'] = $e.rule; [pscustomobject]$x })
            }
            [pscustomobject]$g })
        return [pscustomobject]$flat
    }
    return $r
}
# One object as JSON with its keys in order, nested objects too: two findings are equal field by field.
function Canon($o) {
    if ($o -is [System.Collections.IDictionary]) { $o = [pscustomobject]$o }
    if ($o -is [System.Management.Automation.PSCustomObject]) { $h = [ordered]@{}; foreach ($n in ($o.PSObject.Properties.Name | Sort-Object)) { $h[$n] = (Canon $o.$n) }; return $h }
    if ($o -is [array]) { return , @($o | ForEach-Object { Canon $_ }) }
    return $o
}
function Same-Json($A, $B) { ((Canon $A) | ConvertTo-Json -Depth 20 -Compress) -ceq ((Canon $B) | ConvertTo-Json -Depth 20 -Compress) }
# --by-rule expanded equals the default (flat), field by field (timing fields aside); --flat equals the default.
function Assert-Lossless([string[]]$Arguments, [int]$Expect = 0) {
    $by = & $Oml @($Arguments + '--by-rule') | ConvertFrom-Json; Assert ($LASTEXITCODE -eq $Expect) "oml $($Arguments -join ' ') --by-rule: exit $LASTEXITCODE"
    $flat = & $Oml @Arguments | ConvertFrom-Json; Assert ($LASTEXITCODE -eq $Expect) "oml $($Arguments -join ' '): exit $LASTEXITCODE"
    $old = & $Oml @($Arguments + '--flat') | ConvertFrom-Json; Assert ($LASTEXITCODE -eq $Expect) "oml $($Arguments -join ' ') --flat: exit $LASTEXITCODE"
    $expanded = Expand-Check $by
    $diff = $Arguments -contains '--diff'
    $list = if ($diff) { @($flat.rules | ForEach-Object { $_.fixedFindings; $_.introducedFindings }) } else { @($flat.findings) }
    $mine = if ($diff) { @($expanded.rules | ForEach-Object { $_.fixedFindings; $_.introducedFindings }) } else { @($expanded.findings) }
    Assert ($list.Count -eq $mine.Count) "lossless $($Arguments -join ' '): $($mine.Count) findings by rule, $($list.Count) flat"
    for ($i = 0; $i -lt $list.Count; $i++) {
        Assert (Same-Json $mine[$i] $list[$i]) "lossless $($Arguments -join ' '): finding $i by rule $(ConvertTo-Json (Canon $mine[$i]) -Compress -Depth 6) flat $(ConvertTo-Json (Canon $list[$i]) -Compress -Depth 6)"
        if (-not $diff) { Assert (-not (Has $by.findings[$i] 'title') -and -not (Has $by.findings[$i] 'fix') -and -not (Has $by.findings[$i] 'category')) "by rule: finding $i repeats its rule's fields" }
    }
    foreach ($k in @($flat.PSObject.Properties.Name | Where-Object { $_ -notin 'generatedAt', 'elapsedSeconds', 'modules', 'findings', 'rules', 'input' })) {   # input: --by-rule leaves out the null keys
        Assert (Same-Json $expanded.$k $flat.$k) "lossless $($Arguments -join ' '): top-level $k differs"
    }
    if ($diff) { Assert (Same-Json $expanded.rules $flat.rules) "lossless $($Arguments -join ' '): the rules entries differ" }
    else {
        Assert ((@($by.findings).Count -eq 0) -or ((Has $by 'read') -and (@($by.findings.rule | Sort-Object -Unique) -join ',') -eq (@($by.rules.PSObject.Properties.Name | Sort-Object) -join ','))) "by rule: rules lists exactly the rules with findings"
        foreach ($p in @($by.rules.PSObject.Properties)) { Assert ((Has $p.Value 'aiMentorName') -and $p.Value.aiMentorName -is [string]) "by rule: rules.$($p.Name).aiMentorName is absent (flat prints it, empty or not)" }
    }
    $key = if ($diff) { 'rules' } else { 'findings' }
    Assert (Same-Json $old.$key $flat.$key) "--flat (the default shape) changed the output of $($Arguments -join ' ')"
    return @($list).Count
}
# Determinism: the same input twice gives the same bytes, except the timing fields.
function Assert-Repeat([string[]]$Arguments, [int]$Expect = 0) {
    $runs = foreach ($n in 1, 2) { ((& $Oml @Arguments) -join "`n") -replace '"(generatedAt|elapsedSeconds|seconds)":("[^"]*"|[-0-9.eE+]+)', '"$1":0' }
    Assert ($runs[0] -ceq $runs[1]) "oml $($Arguments -join ' ') printed different output on two runs of the same input"
}
function Invoke-Oml([string[]]$Arguments, [int]$Expect = 0) {
    $text = & $Oml @Arguments
    $code = $LASTEXITCODE
    Assert ($code -eq $Expect) "oml $($Arguments -join ' '): exit $code, expected $Expect. $text"
    # The assertions below read findings flat: check's default shape is expanded with the rule above.
    return (Expand-Check ($text | ConvertFrom-Json))
}
function New-Fixture([string]$Name, [string]$Kind, [string]$Spec) {
    $blank = Join-Path $dir "$Name-blank.oml"
    $out = Join-Path $dir "$Name.oml"
    Invoke-Oml @('new', $blank, '--name', $Name, '--kind', $Kind) | Out-Null
    $r = Invoke-Oml @('apply', $blank, (Join-Path $tests $Spec), $out)
    Assert ($r.saved -and $r.reopenNewErrors.Count -eq 0) "Fixture $Spec did not save: $($r | ConvertTo-Json -Depth 8 -Compress)"
    return $out
}
function Count($Report, [string]$Rule) { @($Report.findings | Where-Object rule -eq $Rule).Count }

$bad = New-Fixture 'CheckBad' 'CrossDevice' 'check-bad.json'
$clean = New-Fixture 'CheckClean' 'CrossDevice' 'check-clean.json'
$webBad = New-Fixture 'CheckWebBad' 'WebResponsive' 'check-web-bad.json'
$webClean = New-Fixture 'CheckWebClean' 'WebResponsive' 'check-web-clean.json'
$hashes = @{}; foreach ($f in @($bad, $clean, $webBad, $webClean)) { $hashes[$f] = (Get-FileHash $f).Hash }

# Default rules: each module rule exactly once, opt-in rules and several-module rules never.
$once = @('aggregate-unlimited','sql-unlimited','sql-column-order','query-in-loop','server-call-in-client-loop','multiple-server-calls','server-call-in-client-event',
    'site-property-update','timer-long-timeout','anonymous-screen-server','sql-expand-inline','sql-expand-inline-input','getuserid-client',
    'getuserid-block-argument','site-property-secret','client-variable-secret','render-assign','public-entity-writable','long-flow','deep-nesting','duplicated-flow','missing-description',
    'unused-action','unused-query')
$json = Join-Path $dir 'bad.json'
$r = Invoke-Oml @('check', $bad, '--json', $json)
foreach ($rule in $once) { Assert ((Count $r $rule) -eq 1) "Rule $rule fired $(Count $r $rule) times on check-bad.json, expected 1" }
Assert ($r.findings.Count -eq $once.Count) "Unexpected findings on check-bad.json: $(($r.findings | ForEach-Object rule) -join ', ')"
foreach ($f in $r.findings) {
    foreach ($field in @('rule','severity','category','title','module','element','detail','fix','aiMentorName')) { Assert ($f.PSObject.Properties.Name -contains $field) "Finding field $field missing on $($f.rule)" }
    Assert ($f.severity -in @('high','medium','low') -and $f.category -in @('Security','Performance','Maintainability','Architecture') -and $f.module -eq 'CheckBad' -and $f.detail -and $f.fix) "Finding schema of $($f.rule)"
}
$where = @{ 'aggregate-unlimited'='MainFlow/Orders/LoadSql/AllOrders'; 'sql-unlimited'='MainFlow/Orders/LoadSql/AllCustomers'; 'sql-column-order'='MainFlow/Orders/LoadSql/AllCustomers'; 'query-in-loop'='LoopQuery/GetOrders'
    'server-call-in-client-loop'='ClientLoop/Ping'; 'multiple-server-calls'='ClientTwice'; 'server-call-in-client-event'='MainFlow/Dashboard/LoadOnReady'
    'sql-expand-inline'='InlinePrivate/Search'; 'sql-expand-inline-input'='InlineSearch/Search'; 'getuserid-client'='ClientUser/ForUser'
    'site-property-secret'='ApiToken'; 'public-entity-writable'='Customer'; 'long-flow'='LongFlow'; 'deep-nesting'='Nested'; 'duplicated-flow'='CopyB'
    'missing-description'='OrderDto'; 'unused-action'='NeverCalled'; 'client-variable-secret'='AuthToken'; 'render-assign'='MainFlow/Counter/CountRenders'; 'unused-query'='UnusedQuery/GetIgnored'; 'anonymous-screen-server'='MainFlow/PublicHome' }
foreach ($rule in $where.Keys) { Assert (($r.findings | Where-Object rule -eq $rule).element -eq $where[$rule]) "Element of $rule is '$(($r.findings | Where-Object rule -eq $rule).element)', expected '$($where[$rule])'" }
Assert (($r.findings | Where-Object rule -eq 'sql-column-order').detail -like 'AllCustomers selects Name as column 1, where the output attribute is Id*') "sql-column-order detail: $(($r.findings | Where-Object rule -eq 'sql-column-order').detail)"
Assert (($r.findings | Where-Object rule -eq 'query-in-loop').aiMentorName -eq 'Aggregate or SQL query inside a cycle') 'AI Mentor name of query-in-loop'
Assert (($r.findings | Where-Object rule -eq 'query-in-loop').detail -like 'GetOrders runs inside the loop Inner.*') 'A query in nested loops is reported once, with the inner loop'
Assert ((($r.findings | Where-Object rule -eq 'render-assign').detail) -like "'CountRenders' changes the Counter's data*") 'render-assign names the handler'
Assert (($r.findings | Where-Object rule -eq 'render-assign').severity -eq 'medium' -and ($r.findings | Where-Object rule -eq 'client-variable-secret').severity -eq 'medium') 'render-assign and client-variable-secret are medium'
Assert (($r.findings | Where-Object rule -eq 'sql-expand-inline-input').aiMentorName -eq 'Vulnerable SQL injection' -and ($r.findings | Where-Object rule -eq 'sql-expand-inline').aiMentorName -eq '') 'Reactive AI Mentor names of the SQL rules'
Assert ($r.summary.findings -eq $once.Count -and ($r.summary.high + $r.summary.medium + $r.summary.low) -eq $once.Count -and $r.summary.ignored -eq 0) 'Summary counts'
Assert ($r.modules.Count -eq 1 -and $r.modules[0].name -eq 'CheckBad' -and ($Parts -eq 'functional' -or $r.modules[0].seconds -lt 10)) "Module timing: $($r.modules | ConvertTo-Json -Compress)"
if ($Parts -eq 'timing') { Write-Host "ok   check: one module checked in $($r.modules[0].seconds) s (the rest of the check is not a timing part)"; return }
$saved = Get-Content $json -Raw | ConvertFrom-Json
Assert ($saved.findings.Count -eq $once.Count -and $saved.schema -eq 1) 'JSON report file'
Assert (-not (Has $saved 'rules') -and $saved.findings[0].title) 'The --json file is flat, as stdout'
# Both shapes: --by-rule expands to the default (flat) field by field, and --flat is the default.
$lossless = Assert-Lossless @('check', $bad)
Assert ($lossless -eq $once.Count) "lossless on check-bad.json: $lossless findings"
$byRule = & $Oml check $bad --by-rule | ConvertFrom-Json
Assert ((Has $byRule.rules.'sql-expand-inline' 'aiMentorName') -and $byRule.rules.'sql-expand-inline'.aiMentorName -eq '' -and $byRule.rules.'query-in-loop'.aiMentorName -eq 'Aggregate or SQL query inside a cycle') 'by rule: aiMentorName is in rules, empty or not, as flat prints it'
Assert ((Has $byRule 'read') -and -not (Has $byRule 'hint')) 'by rule: the read line, and no hint to add --by-rule'
$flatRun = & $Oml check $bad --flat | ConvertFrom-Json
Assert (-not (Has $flatRun 'rules') -and -not (Has $flatRun 'read') -and -not (Has $flatRun 'hint') -and $flatRun.findings[0].title) '--flat: every field in every finding, no rules'
$r = Invoke-Oml @('check', $clean)
Assert ($r.findings.Count -eq 0) "False positives on check-clean.json: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"
# The rules that read Service Studio's other warnings, and the flow rules of CheckRulesStudio.cs: each fires exactly once on
# check-studio-bad.json (at the element named) and never on check-studio-clean.json, the same module with every pattern fixed.
# javascript-injection, ldap-filter-injection and orphan-argument read warnings that Studio never gave for any module this
# suite can build (measured: the id is in oml's catalog, but no module made them fire): they run on both fixtures and find nothing, and are not asserted positive.
$studioBad = New-Fixture 'CheckStudioBad' 'CrossDevice' 'check-studio-bad.json'
$studioClean = New-Fixture 'CheckStudioClean' 'CrossDevice' 'check-studio-clean.json'
# Every rule added after 2.2.2 is off by default: the fixtures of those rules turn them on with --all-rules (or "allRules" in a rules file).
$r = Invoke-Oml @('check', $studioBad)
Assert (@($r.findings | Where-Object { $_.rule -in 'entity-action-in-loop', 'js-node-too-large', 'empty-exception-handler', 'deprecated-feature', 'lifecycle-screen-data', 'unused-variable', 'unused-parameter', 'unused-structure', 'unused-resource' }).Count -eq 0) 'a rule added after 2.2.2 fired with default settings'
$r = Invoke-Oml @('check', $studioBad, '--all-rules')
$studioWhere = [ordered]@{ 'entity-action-in-loop'='LoopWrite/Mk'; 'js-node-too-large'='BigJs/Script'; 'empty-exception-handler'='Swallow/OnAny'; 'deprecated-feature'=''
    'lifecycle-screen-data'='MainFlow/Home/OnInitialize[0]'; 'unused-variable'='LoopWrite/Spare'; 'unused-parameter'='Helper/Spare2'; 'unused-structure'='Lonely'; 'unused-resource'='Payload' }
foreach ($rule in $studioWhere.Keys) {
    Assert ((Count $r $rule) -eq 1) "Rule $rule fired $(Count $r $rule) times on check-studio-bad.json, expected 1"
    Assert (($r.findings | Where-Object rule -eq $rule).element -eq $studioWhere[$rule]) "Element of $rule is '$(($r.findings | Where-Object rule -eq $rule).element)', expected '$($studioWhere[$rule])'"
}
Assert ($r.findings.Count -eq $studioWhere.Count) "Unexpected findings on check-studio-bad.json: $(($r.findings | ForEach-Object rule) -join ', ')"
Assert (($r.findings | Where-Object rule -eq 'entity-action-in-loop').detail -like 'CreateCustomer runs inside the loop Each.*' -and ($r.findings | Where-Object rule -eq 'entity-action-in-loop').severity -eq 'low') 'entity-action-in-loop detail and severity'
Assert (($r.findings | Where-Object rule -eq 'deprecated-feature').module -eq 'CheckStudioBad') 'deprecated-feature is reported on the module'
$r = Invoke-Oml @('check', $studioClean, '--all-rules')
Assert ($r.findings.Count -eq 0) "False positives on check-studio-clean.json: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"
# Public parameters and structures may be used by other modules: the public structure of the clean fixture is never reported.
Assert (-not ($r.findings | Where-Object rule -eq 'unused-structure')) 'a public unused structure is reported'
# The single-module Code Quality rules of CheckRulesCodeQuality.cs: each fires exactly once on check-quality-bad.json (at the element named)
# and never on check-quality-clean.json, the same module with every pattern fixed. The rules that are off by default, and the ones whose limit
# a small fixture cannot pass (disabled nodes, image and resource size), run through a rules file that switches them on or lowers the limit.
# The three Traditional Web rules run on check-quality-web-bad.json. The Mobile rules need a local entity and a splash screen that no spec can
# make: the unit tests build them (tests/OmlCli.Tests/WithStudio/CheckTests.cs), and here they are checked negative (a Reactive module never reports them).
$qBad = New-Fixture 'CheckQualityBad' 'CrossDevice' 'check-quality-bad.json'
$qClean = New-Fixture 'CheckQualityClean' 'CrossDevice' 'check-quality-clean.json'
$qWebBad = New-Fixture 'CheckQualityWebBad' 'WebResponsive' 'check-quality-web-bad.json'
$qWebClean = New-Fixture 'CheckQualityWebClean' 'WebResponsive' 'check-quality-web-clean.json'
$qOn = Join-Path $dir 'quality-on.json'
Set-Content $qOn -Encoding utf8 '{ "schema": 1, "allRules": true, "rules": [ { "id": "anonymous-screen", "enabled": true }, { "id": "visible-disabled-button", "enabled": true }, { "id": "too-much-disabled-code", "options": { "maxDisabled": 1 } }, { "id": "large-image", "options": { "maxPixels": 1 } }, { "id": "large-resource", "options": { "maxKbWeb": 1 } } ] }'
$qWhere = [ordered]@{ 'anonymous-screen-system-entity'='MainFlow/AnonUsers'; 'registered-screen-system-entity'='MainFlow/RegUsers'; 'reminder-comment'='MainFlow/Comment[0]'
    'constant-condition'='Constant/Always'; 'public-action-transaction'='Commit'; 'count-empty-test'='MainFlow/Home/Box/content/Empty'; 'sql-count'='CountRows/Count'
    'server-timeout-long'=''; 'chained-aggregates'='Chain/GetSecond'; 'inline-css'='MainFlow/Home/Box'; 'screen-css'='MainFlow/Home' }
$r = Invoke-Oml @('check', $qBad)
Assert (@($r.findings | Where-Object { $_.rule -in $qWhere.Keys }).Count -eq 0 -and $r.findings.Count -eq 1) "Default settings on check-quality-bad.json: $(($r.findings | ForEach-Object rule) -join ', ')"
$r = Invoke-Oml @('check', $qBad, '--all-rules')
foreach ($rule in $qWhere.Keys) {
    Assert ((Count $r $rule) -eq 1) "Rule $rule fired $(Count $r $rule) times on check-quality-bad.json, expected 1"
    Assert (($r.findings | Where-Object rule -eq $rule).element -eq $qWhere[$rule]) "Element of $rule is '$(($r.findings | Where-Object rule -eq $rule).element)', expected '$($qWhere[$rule])'"
}
# The one other finding is anonymous-screen-server on the same screen (its User aggregate runs for Anonymous); the rules that are off, or have a limit above this fixture, stay quiet.
Assert ($r.findings.Count -eq $qWhere.Count + 1 -and (Count $r 'anonymous-screen-server') -eq 1) "Unexpected findings on check-quality-bad.json: $(($r.findings | ForEach-Object rule) -join ', ')"
foreach ($rule in 'anonymous-screen', 'visible-disabled-button', 'too-much-disabled-code', 'large-image', 'large-resource') { Assert ((Count $r $rule) -eq 0) "$rule is off by default (or its limit is above the fixture) but fired on check-quality-bad.json" }
$r = Invoke-Oml @('check', $qBad, '--rules', $qOn)
$qOnWhere = [ordered]@{ 'anonymous-screen'='MainFlow/AnonUsers'; 'visible-disabled-button'='MainFlow/Home/Save'; 'too-much-disabled-code'=''; 'large-image'='Banner'; 'large-resource'='Payload' }
foreach ($rule in $qOnWhere.Keys) {
    Assert ((Count $r $rule) -eq 1) "Rule $rule fired $(Count $r $rule) times on check-quality-bad.json with the rules file, expected 1"
    Assert (($r.findings | Where-Object rule -eq $rule).element -eq $qOnWhere[$rule]) "Element of $rule is '$(($r.findings | Where-Object rule -eq $rule).element)', expected '$($qOnWhere[$rule])'"
}
Assert ($r.findings.Count -eq $qWhere.Count + $qOnWhere.Count + 1) "Unexpected findings on check-quality-bad.json with the rules file: $(($r.findings | ForEach-Object rule) -join ', ')"
Assert (($r.findings | Where-Object rule -eq 'public-action-transaction').severity -eq 'low' -and ($r.findings | Where-Object rule -eq 'constant-condition').aiMentorName -eq 'Unreachable logic' -and ($r.findings | Where-Object rule -eq 'sql-count').aiMentorName -eq 'Inefficient query count') 'Code Quality rule severity and name'
Assert (($r.findings | Where-Object rule -eq 'server-timeout-long').module -eq 'CheckQualityBad' -and ($r.findings | Where-Object rule -eq 'too-much-disabled-code').detail -like '2 elements are disabled (limit 1).*') 'module-level Code Quality findings'
$qSwitchOn = Join-Path $dir 'quality-clean-on.json'
Set-Content $qSwitchOn -Encoding utf8 '{ "schema": 1, "allRules": true, "rules": [ { "id": "visible-disabled-button", "enabled": true } ] }'
$r = Invoke-Oml @('check', $qClean, '--rules', $qSwitchOn)
Assert ($r.findings.Count -eq 0) "False positives on check-quality-clean.json: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"
$r = Invoke-Oml @('check', $qWebBad, '--all-rules')
$qWeb = [ordered]@{ 'viewstate-query-data'='MainFlow/Orders/Pick'; 'viewstate-large-input'='MainFlow/Orders/Pick'; 'inline-javascript'='MainFlow/Orders/RawScript' }
foreach ($rule in $qWeb.Keys) {
    Assert ((Count $r $rule) -eq 1) "Rule $rule fired $(Count $r $rule) times on check-quality-web-bad.json, expected 1"
    Assert (($r.findings | Where-Object rule -eq $rule).element -eq $qWeb[$rule]) "Element of $rule is '$(($r.findings | Where-Object rule -eq $rule).element)', expected '$($qWeb[$rule])'"
}
Assert ($r.findings.Count -eq $qWeb.Count) "Unexpected findings on check-quality-web-bad.json: $(($r.findings | ForEach-Object rule) -join ', ')"
$r = Invoke-Oml @('check', $qWebClean, '--all-rules')
Assert ($r.findings.Count -eq 0) "False positives on check-quality-web-clean.json: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"
# The Mobile rules and the Traditional Web rules stay quiet where their module kind is not the one.
$r = Invoke-Oml @('check', $qBad, '--rules', $qOn)
foreach ($rule in 'viewstate-query-data', 'viewstate-large-input', 'inline-javascript', 'local-fetch-lifecycle', 'sync-direct-call', 'complex-splash-screen') { Assert ((Count $r $rule) -eq 0) "$rule fired on a Reactive module" }
Assert-Lossless @('check', $qBad, '--rules', $qOn) | Out-Null
# --init-rules lists every rule with its category and name, and the rules file accepts the options of the new rules.
$initOut = Join-Path $dir 'quality-init.json'
Invoke-Oml @('check', '--init-rules', '--out', $initOut) | Out-Null
$init = Get-Content $initOut -Raw | ConvertFrom-Json
foreach ($rule in 'anonymous-screen', 'visible-disabled-button', 'reminder-comment', 'sql-count', 'large-image', 'complex-splash-screen') { Assert (@($init.rules | Where-Object id -eq $rule).Count -eq 1) "--init-rules does not list $rule" }
Assert ((@($init.rules | Where-Object id -eq 'anonymous-screen')[0]).enabled -eq $false -and (@($init.rules | Where-Object id -eq 'visible-disabled-button')[0]).enabled -eq $false -and (@($init.rules | Where-Object id -eq 'too-much-disabled-code')[0]).enabled -eq $false -and (@($init.rules | Where-Object id -eq 'long-flow')[0]).enabled -eq $true -and $init.allRules -eq $false) '--init-rules: the rules added after 2.2.2 are off, the 36 of 2.2.2 on (but registered-screen and rest-no-auth), allRules false'
# oml's own best-practice rules of CheckRulesPractice.cs: off by default; with --all-rules each fires exactly once on check-practice-bad.json
# (at the element named) and never on check-practice-clean.json, the same module with every pattern fixed. The Traditional Web rule has its own pair.
# entity-reference-without-index (Studio's InvalidAttribute_EntRefWithoutIdx) is not built: Service Studio adds an index to every reference attribute
# (AutoIndex_<Attribute>), and a spec cannot remove it, so no fixture could prove the rule.
$pBad = New-Fixture 'PracBad' 'CrossDevice' 'check-practice-bad.json'
$pClean = New-Fixture 'PracClean' 'CrossDevice' 'check-practice-clean.json'
$pWebBad = New-Fixture 'PracWebBad' 'WebResponsive' 'check-practice-web-bad.json'
$pWebClean = New-Fixture 'PracWebClean' 'WebResponsive' 'check-practice-web-clean.json'
$pWhere = [ordered]@{ 'get-entity-few-attributes'='ReadName/Fetch'; 'delete-then-create'='Replace/Drop'; 'output-entity-records'='ListAll/Rows'; 'reference-attribute-name'='Orders/Buyer'
    'timer-action-name'='NightlyCleanup'; 'screen-input-sensitive-name'='MainFlow/Home/AccessToken'; 'image-without-size'='MainFlow/Home/Logo'; 'positive-tabindex'='MainFlow/Home/Box'; 'js-dom-change'='Paint/Mark' }
$r = Invoke-Oml @('check', $pBad)
Assert ($r.findings.Count -eq 0) "Default settings on check-practice-bad.json: $(($r.findings | ForEach-Object rule) -join ', ')"
$r = Invoke-Oml @('check', $pBad, '--all-rules')
foreach ($rule in $pWhere.Keys) {
    Assert ((Count $r $rule) -eq 1) "Rule $rule fired $(Count $r $rule) times on check-practice-bad.json, expected 1"
    Assert (($r.findings | Where-Object rule -eq $rule).element -eq $pWhere[$rule]) "Element of $rule is '$(($r.findings | Where-Object rule -eq $rule).element)', expected '$($pWhere[$rule])'"
}
Assert ($r.findings.Count -eq $pWhere.Count) "Unexpected findings on check-practice-bad.json: $(($r.findings | ForEach-Object rule) -join ', ')"
Assert (($r.findings | Where-Object rule -eq 'screen-input-sensitive-name').severity -eq 'medium' -and ($r.findings | Where-Object rule -eq 'get-entity-few-attributes').detail -like 'Fetch reads 7 columns of Customer and the flow uses only Name.*') 'practice rule severity and detail'
$r = Invoke-Oml @('check', $pClean, '--all-rules')
Assert ($r.findings.Count -eq 0) "False positives on check-practice-clean.json: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"
$r = Invoke-Oml @('check', $pWebBad, '--all-rules')
Assert ($r.findings.Count -eq 1 -and $r.findings[0].rule -eq 'preparation-query-in-if' -and $r.findings[0].element -eq 'MainFlow/Orders/Preparation/FetchCustomers') "check-practice-web-bad.json: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"
$r = Invoke-Oml @('check', $pWebClean, '--all-rules')
Assert ($r.findings.Count -eq 0) "False positives on check-practice-web-clean.json: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"
Assert-Lossless @('check', $pBad, '--all-rules') | Out-Null
# --all-rules in check --diff, and "allRules" in a rules file with one rule switched off again.
$pOn = Join-Path $dir 'practice-on.json'
Set-Content $pOn -Encoding utf8 '{ "schema": 1, "allRules": true, "rules": [ { "id": "js-dom-change", "enabled": false } ] }'
$r = Invoke-Oml @('check', $pBad, '--rules', $pOn)
Assert ($r.findings.Count -eq $pWhere.Count - 1 -and (Count $r 'js-dom-change') -eq 0) "allRules with one rule off: $(($r.findings | ForEach-Object rule) -join ', ')"
$d = Invoke-Oml @('check', '--diff', $pClean, $pBad, '--all-rules') 1
Assert ($d.summary.introduced -eq $pWhere.Count) "check --diff --all-rules: $($d.summary | ConvertTo-Json -Compress)"
$d = Invoke-Oml @('check', '--diff', $pClean, $pBad) 0
Assert ($d.summary.introduced -eq 0) 'check --diff with default settings sees none of the rules added after 2.2.2'
$null = Invoke-Oml @('check', '--init-rules', '--all-rules', '--out', (Join-Path $dir 'no-init.json')) 2
# flow on a screen answers (exit 0) with the flows it holds, the handler its OnReady runs first, and the next command;
# an element that is no flow and holds none says its kind first; a screen asked for under the wrong UI flow names where it is.
$r = Invoke-Oml @('flow', $clean, 'MainFlow/Dashboard')
Assert ($r.kind -eq 'Screen' -and -not $r.nodes -and $r.flows[0].path -eq 'MainFlow/Dashboard/MarkReady' -and $r.flows[0].event -eq 'OnReady' -and $r.next -like 'oml flow * MainFlow/Dashboard/MarkReady') "flow on a screen: $($r | ConvertTo-Json -Compress)"
$text = (& $Oml flow $clean 'OrderDto' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match "^\{`"error`":`"'OrderDto' is a Structure, not a flow; oml describe .+ OrderDto shows it\.") "flow on a structure: $text"
$text = (& $Oml flow $clean 'Common/Dashboard/MarkReady' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match "^\{`"error`":`"'Dashboard' is at MainFlow/Dashboard \(Screen\): MainFlow/Dashboard/MarkReady\.") "a screen under the wrong UI flow: $text"
# Where small-model agents stumbled (the Haiku examples experiment): a misspelled name lists the close names with their
# kinds; the module second says the order; inspect with an element name names describe, flow and map uses.
$text = (& $Oml flow $clean 'OrderDt' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match "no element 'OrderDt'" -and $text -match 'Close names in CheckClean: OrderDto \(Structure\)') "flow on a misspelled name: $text"
$text = (& $Oml tree $clean 'Nothing_Like_It' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match 'No close name in CheckClean' -and $text -match 'oml find Nothing_Like_It') "tree on an unknown name: $text"
$text = (& $Oml flow 'SafeSearch' $clean 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match 'The module comes first: oml flow .+CheckClean\.oml SafeSearch') "flow with the module second: $text"
$text = (& $Oml inspect $clean 'SafeSearch' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match 'oml describe .+ SafeSearch' -and $text -match 'oml map uses SafeSearch') "inspect with an element name: $text"
# check --html is check --out (both arms of the experiment guessed it); --output gets the closest real option, whole.
$page = Join-Path $dir 'html-alias.html'
$r = Invoke-Oml @('check', $clean, '--html', $page)
Assert ((Test-Path $page) -and (Get-Content $page -Raw) -match '<html') "check --html did not write the HTML report: $($r | ConvertTo-Json -Compress -Depth 3)"
$text = (& $Oml check $clean --output (Join-Path $dir 'output.html') 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match 'Unknown option --output for oml check\. Did you mean --out\?' -and $text -match 'oml check \[<module\.oml>\]') "check --output: $text"
# find without a module: every .oml of the current folder (or the project's modules folder), named in searched; an
# action found carries the fast route to its callers (the map), never a scan of every flow.
Push-Location $dir
try { $r = (& $Oml find 'SafeSearch') | ConvertFrom-Json; $code = $LASTEXITCODE } finally { Pop-Location }
Assert ($code -eq 0 -and @($r.matches | Where-Object module -eq 'CheckClean').Count -eq 1 -and $r.searched.from -like 'the current folder*' -and @($r.searched.modules) -contains 'CheckClean.oml') "find without a module: $($r | ConvertTo-Json -Compress -Depth 4)"
Assert ($r.callers -match 'oml map build .+, then oml map uses SafeSearch') "find of an action names the map route: $($r.callers)"
$empty = Join-Path $dir 'no-modules'; New-Item -ItemType Directory $empty -Force | Out-Null
Push-Location $empty
try { $text = (& $Oml find 'SafeSearch' 2>&1) -join ''; $code = $LASTEXITCODE } finally { Pop-Location }
Assert ($code -eq 2 -and $text -match 'oml find <Name> <module\.oml>') "find without a module in a folder with none: $text"
# The callers route is a call that works: map uses takes exact names (never the pattern), the map name is one map build
# accepts (folder My_Project.v2), the older .oml/config.json is a project too, a .oml/map.json that oml create wrote
# ahead is no built map, and away from the project folder the modules folder is a whole path.
$r = Invoke-Oml @('find', '*', $clean)
$acts = @($r.matches | Where-Object { $_.kind -like '*Action' } | ForEach-Object name | Sort-Object -Unique)
Assert ($acts.Count -ge 1 -and $r.callers -notmatch 'map uses \*' -and @($acts | Where-Object { $r.callers -notmatch [regex]::Escape($_) }).Count -eq 0) "find * names each action for map uses: $($r.callers)"
$proj = Join-Path $dir 'My_Project.v2'
New-Item -ItemType Directory (Join-Path $proj '.oml'), (Join-Path $proj 'modules') -Force | Out-Null
'{}' | Set-Content (Join-Path $proj '.oml\config.json')
Copy-Item $clean (Join-Path $proj 'modules\CheckClean.oml')
Push-Location $proj
try { $r = (& $Oml find 'SafeSearch') | ConvertFrom-Json; $code = $LASTEXITCODE } finally { Pop-Location }
Assert ($code -eq 0 -and $r.searched.from -like "the project's modules folder*" -and $r.callers -match 'oml map build my-project-v2 --in modules, then oml map uses SafeSearch --project my-project-v2') "find in a project with the older profile and a dotted folder name: $($r | ConvertTo-Json -Compress -Depth 4)"
$unbuilt = 'u' + [guid]::NewGuid().ToString('N').Substring(0, 12)
('{"project":"' + $unbuilt + '"}') | Set-Content (Join-Path $proj '.oml\map.json')
Push-Location (Join-Path $proj 'modules')
try { $r = (& $Oml find 'SafeSearch') | ConvertFrom-Json; $code = $LASTEXITCODE } finally { Pop-Location }
Assert ($code -eq 0 -and $r.callers -match "oml map build $unbuilt --in .+My_Project\.v2\\modules" -and $r.callers -notmatch 'lists every flow') "find with an unbuilt map, from the modules folder: $($r.callers)"
$text = (& $Oml inspect (Join-Path $proj 'modules\CheckClean.oml') 'SafeSearch' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match "oml map build $unbuilt" -and $text -match "oml map uses SafeSearch --project $unbuilt") "inspect with an element and no map built: $text"
$text = (& $Oml inspect $clean 'entities' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match 'Sections go after --only' -and $text -match '--only entities\.' -and $text -notmatch 'oml describe') "inspect with a bare section name: $text"
$text = (& $Oml inspect $clean '--only' 'entities' 'actions' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match '--only entities,actions') "inspect with two sections after a space: $text"
$text = (& $Oml describe $clean 'Nothing_Like_It' 2>&1) -join ''
Assert ($LASTEXITCODE -eq 2 -and $text -match 'oml find Nothing_Like_It --in \S+check-[0-9a-f]{32} searches every module in its folder') "describe of an unknown name names find --in the module's folder: $text"
$r = Invoke-Oml @('check', '--in', $webBad)
Assert ($r.findings.Count -eq 3 -and ($r.findings | Where-Object rule -eq 'large-session-variable').element -eq 'Cart') "Traditional fixture: $(($r.findings | ForEach-Object rule) -join ', ')"
$esc = $r.findings | Where-Object rule -eq 'escape-content-off'
Assert ($esc.element -eq 'MainFlow/Notice/RawMessage' -and $esc.aiMentorName -eq 'JavaScript or HTML injection' -and $esc.detail -like 'RawMessage shows Message with Escape Content = No.*') "escape-content-off: $($esc | ConvertTo-Json -Compress)"
Assert (($r.findings | Where-Object rule -eq 'sql-expand-inline-input').aiMentorName -eq 'SQL injection') 'Traditional Web AI Mentor name of the SQL rule'
# A finding whose AI Mentor name is not its rule's keeps its own (Traditional Web names the SQL rule differently).
Assert-Lossless @('check', '--in', $webBad) | Out-Null
$r = Invoke-Oml @('check', $webClean)
Assert ($r.findings.Count -eq 0) "False positives on check-web-clean.json: $(($r.findings | ForEach-Object rule) -join ', ')"

# An On After Fetch handler (spec key onAfterFetch) that refreshes another source: the Refresh Data node is named by its source.
$fetchSpec = Join-Path $dir 'after-fetch.json'
Set-Content $fetchSpec -Encoding utf8 @'
{ "entities": [{ "name": "Item", "description": "Items.", "attributes": [{ "name": "Title", "description": "Title." }] }],
  "screens": [{ "name": "Items",
    "aggregates": [{ "name": "GetItems", "sources": ["Item"], "maxRecords": 10, "onAfterFetch": "AfterItems" },
                   { "name": "GetMore", "sources": ["Item"], "maxRecords": 10, "fetch": "onDemand" }],
    "actions": [{ "name": "AfterItems", "description": "Loads more.", "flow": [{ "kind": "refreshData", "name": "LoadMore", "dataSource": "GetMore" }] }],
    "widgets": [{ "type": "Expression", "value": "GetItems.List.Length + GetMore.List.Length" }] }] }
'@
$fetchBlank = Join-Path $dir 'AfterFetch-blank.oml'; $fetchOut = Join-Path $dir 'AfterFetch.oml'
Invoke-Oml @('new', $fetchBlank, '--name', 'AfterFetch', '--kind', 'CrossDevice') | Out-Null
$fr = Invoke-Oml @('apply', $fetchBlank, $fetchSpec, $fetchOut)
Assert ($fr.saved) "after-fetch fixture did not save: $($fr | ConvertTo-Json -Depth 8 -Compress)"
$r = Invoke-Oml @('check', $fetchOut)
$hit = @($r.findings | Where-Object rule -eq 'server-call-in-client-event')
Assert ($hit.Count -eq 1 -and $hit[0].element -eq 'MainFlow/Items/AfterItems') "On After Fetch handler not reported: $($r.findings | ConvertTo-Json -Depth 4 -Compress)"
Assert ($hit[0].detail -like '*calls Refresh GetMore.*') "Refresh Data node label: '$($hit[0].detail)'"
Assert ((Count $r 'self-refreshing-aggregate') -eq 0) 'An On After Fetch handler that refreshes another source is not self-refreshing'

# An On After Fetch handler that refreshes its own database aggregate: reported on the aggregate.
# (The local storage case needs a local entity, which a spec cannot create: the self-test covers it.)
$selfSpec = Join-Path $dir 'self-refresh.json'
Set-Content $selfSpec -Encoding utf8 @'
{ "entities": [{ "name": "Item", "description": "Items.", "attributes": [{ "name": "Title", "description": "Title." }] }],
  "screens": [{ "name": "Items",
    "aggregates": [{ "name": "GetItems", "sources": ["Item"], "maxRecords": 10, "onAfterFetch": "Again" }],
    "actions": [{ "name": "Again", "description": "Reloads.", "flow": [{ "kind": "refreshData", "name": "Reload", "dataSource": "GetItems" }] }],
    "widgets": [{ "type": "Expression", "value": "GetItems.Count" }] }] }
'@
$selfBlank = Join-Path $dir 'SelfRefresh-blank.oml'; $selfOut = Join-Path $dir 'SelfRefresh.oml'
Invoke-Oml @('new', $selfBlank, '--name', 'SelfRefresh', '--kind', 'CrossDevice') | Out-Null
$sr = Invoke-Oml @('apply', $selfBlank, $selfSpec, $selfOut)
Assert ($sr.saved) "self-refresh fixture did not save: $($sr | ConvertTo-Json -Depth 8 -Compress)"
$r = Invoke-Oml @('check', $selfOut)
$hit = @($r.findings | Where-Object rule -eq 'self-refreshing-aggregate')
Assert ($hit.Count -eq 1 -and $hit[0].element -eq 'MainFlow/Items/GetItems' -and $hit[0].severity -eq 'medium') "self-refreshing-aggregate: $($r.findings | ConvertTo-Json -Depth 4 -Compress)"

# Rules file: init, refuse overwrite, disable, severity, option, opt-in rules, ignore globs.
$rulesFile = Join-Path $dir 'oml-rules.json'
$init = Invoke-Oml @('check', '--init-rules', '--out', $rulesFile)
$rules = Get-Content $rulesFile -Raw | ConvertFrom-Json
Assert ($init.rules -eq $rules.rules.Count -and $rules.rules.Count -ge 30 -and $rules.schema -eq 1 -and $rules.ignore.Count -eq 0) 'Init rules file'
foreach ($rule in $rules.rules) { foreach ($field in @('id','title','category','aiMentorName','enabled','severity','options')) { Assert ($rule.PSObject.Properties.Name -contains $field) "Rules file field $field on $($rule.id)" } }
Assert (-not ($rules.rules | Where-Object id -eq 'registered-screen').enabled -and -not ($rules.rules | Where-Object id -eq 'rest-no-auth').enabled) 'Opt-in rules start disabled'
Assert (($rules.rules | Where-Object id -eq 'long-flow').options.maxNodes -eq 40) 'Rule options in the rules file'
$before = (Get-FileHash $rulesFile).Hash
Invoke-Oml @('check', '--init-rules', '--out', $rulesFile) 2 | Out-Null
Assert ((Get-FileHash $rulesFile).Hash -eq $before) 'Init must not overwrite'
($rules.rules | Where-Object id -eq 'query-in-loop').enabled = $false
($rules.rules | Where-Object id -eq 'deep-nesting').severity = 'high'
($rules.rules | Where-Object id -eq 'long-flow').options.maxNodes = 50
($rules.rules | Where-Object id -eq 'registered-screen').enabled = $true
($rules.rules | Where-Object id -eq 'rest-no-auth').enabled = $true
$rules.ignore = @(@{ rule = 'duplicated-flow'; element = 'copy?'; reason = 'Kept on purpose.' }, @{ rule = '*'; element = 'CheckBad/OrderD*'; reason = 'Generated.' })
$rules | ConvertTo-Json -Depth 10 | Set-Content $rulesFile
$r = Invoke-Oml @('check', $bad, '--rules', $rulesFile)
Assert ((Count $r 'query-in-loop') -eq 0) 'Disabled rule still reported'
Assert (($r.findings | Where-Object rule -eq 'deep-nesting').severity -eq 'high') 'Severity override'
Assert ((Count $r 'long-flow') -eq 0) 'Option override (maxNodes 50)'
Assert ((Count $r 'registered-screen') -eq 1 -and ($r.findings | Where-Object rule -eq 'registered-screen').element -eq 'MainFlow/Profile') 'Opt-in registered-screen'
Assert ((Count $r 'rest-no-auth') -eq 1 -and ($r.findings | Where-Object rule -eq 'rest-no-auth').element -eq 'OrdersApi') 'Opt-in rest-no-auth'
Assert ((Count $r 'duplicated-flow') -eq 0 -and (Count $r 'missing-description') -eq 0 -and $r.summary.ignored -eq 2) "Ignore globs: ignored $($r.summary.ignored)"
Assert ($r.input.rules -eq $rulesFile) 'Rules path in the report'
Assert-Lossless @('check', $bad, '--rules', $rulesFile) | Out-Null
$r = Invoke-Oml @('check', $clean, '--rules', $rulesFile)
Assert ($r.findings.Count -eq 0) "Opt-in rules on check-clean.json: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"
$invalid = [ordered]@{
    'unknown rule' = '{"rules":[{"id":"no-such-rule"}]}'; 'severity' = '{"rules":[{"id":"long-flow","severity":"critical"}]}'
    'option name' = '{"rules":[{"id":"long-flow","options":{"maxLines":3}}]}'; 'option value' = '{"rules":[{"id":"long-flow","options":{"maxNodes":0}}]}'
    'enabled' = '{"rules":[{"id":"long-flow","enabled":"yes"}]}'; 'allRules' = '{"allRules":"yes"}'; 'duplicate' = '{"rules":[{"id":"long-flow"},{"id":"long-flow"}]}'
    'ignore reason' = '{"ignore":[{"rule":"long-flow","element":"X"}]}'; 'ignore rule' = '{"ignore":[{"rule":"nope","element":"X","reason":"r"}]}'
    'top key' = '{"rule":[]}'; 'json' = '{ not json'; 'array root' = '[]'; 'rules object' = '{"rules":{}}'
    'whole number' = '{"rules":[{"id":"long-flow","options":{"maxNodes":2.5}}]}'; 'null enabled' = '{"rules":[{"id":"long-flow","enabled":null}]}'
    'no options' = '{"rules":[{"id":"cycle","options":{"x":1}}]}'; 'ignore key' = '{"ignore":[{"rule":"*","element":"*","reason":"r","until":"x"}]}'
}
foreach ($case in $invalid.Keys) {
    $file = Join-Path $dir 'invalid-rules.json'
    [IO.File]::WriteAllText($file, $invalid[$case])
    $e = Invoke-Oml @('check', $bad, '--rules', $file) 2
    Assert ($e.error -like 'Rules file *') "Invalid rules ($case): $($e.error)"
}

# Baseline: new vs existing, and --fail-on only counts new findings when a baseline is given.
$changedSpec = Join-Path $dir 'more.json'
'{"serverActions":[{"name":"AlsoNeverCalled","flow":[]}]}' | Set-Content $changedSpec
$changed = Join-Path $dir 'CheckBad2.oml'
$applied = Invoke-Oml @('apply', $bad, $changedSpec, $changed)
Assert $applied.saved 'Changed module'
$r = Invoke-Oml @('check', $changed, '--baseline', $json)
Assert ($r.summary.new -eq 1 -and $r.summary.existing -eq $once.Count) "Baseline counts: new $($r.summary.new), existing $($r.summary.existing)"
Assert ((($r.findings | Where-Object status -eq 'new').element) -eq 'AlsoNeverCalled') 'The new finding'
# The baseline is the by-rule --json file; status stays in each finding.
Assert-Lossless @('check', $changed, '--baseline', $json) | Out-Null
Invoke-Oml @('check', $changed, '--baseline', $json, '--fail-on', 'low') 1 | Out-Null
Invoke-Oml @('check', $changed, '--baseline', $json, '--fail-on', 'medium') 0 | Out-Null
Invoke-Oml @('check', $bad, '--baseline', $json, '--fail-on', 'low') 0 | Out-Null
Invoke-Oml @('check', $bad, '--fail-on', 'high') 1 | Out-Null
Invoke-Oml @('check', $clean, '--fail-on', 'low') 0 | Out-Null
$e = Invoke-Oml @('check', $bad, '--fail-on', 'critical') 2
Assert ($e.error -like '*--fail-on*') 'Invalid --fail-on'
[IO.File]::WriteAllText((Join-Path $dir 'not-a-report.json'), '{"modules":[]}')
$e = Invoke-Oml @('check', $bad, '--baseline', (Join-Path $dir 'not-a-report.json')) 2
Assert ($e.error -like 'Baseline *findings*') "Invalid baseline: $($e.error)"

# check --diff: what a change fixed and what it introduced, per rule. $both fixes missing-description on OrderDto and keeps the new unused action.
$fixSpec = Join-Path $dir 'fix-description.json'
'{"edits":[{"op":"set","element":"OrderDto","properties":{"description":"An order."}}]}' | Set-Content $fixSpec
$both = Join-Path $dir 'CheckBad3.oml'
$fixed = Invoke-Oml @('apply', $changed, $fixSpec, $both)
Assert $fixed.saved 'Fixed and changed module'
$d = Invoke-Oml @('check', '--diff', $bad, $both) 1
Assert ($d.summary.fixed -eq 1 -and $d.summary.introduced -eq 1 -and $d.summary.unchanged -eq ($once.Count - 1)) "Diff summary: $($d.summary | ConvertTo-Json -Compress)"
Assert (@($d.rules).Count -eq 2) "Diff lists only the rules with a change: $(($d.rules | ForEach-Object rule) -join ', ')"
$mdRule = $d.rules | Where-Object rule -eq 'missing-description'
$ua = $d.rules | Where-Object rule -eq 'unused-action'
Assert ($mdRule.fixed -eq 1 -and $mdRule.introduced -eq 0 -and $mdRule.fixedFindings[0].element -eq 'OrderDto' -and @($mdRule.introducedFindings).Count -eq 0) "missing-description diff: $($mdRule | ConvertTo-Json -Compress -Depth 4)"
Assert ($ua.introduced -eq 1 -and $ua.fixed -eq 0 -and $ua.introducedFindings[0].element -eq 'AlsoNeverCalled' -and $ua.introducedFindings[0].module -eq 'CheckBad') "unused-action diff: $($ua | ConvertTo-Json -Compress -Depth 4)"
# The other way round, the description comes back and the new action goes: one fixed, one introduced, exit 1.
$d = Invoke-Oml @('check', '--diff', $both, $bad) 1
Assert ($d.summary.fixed -eq 1 -and $d.summary.introduced -eq 1) 'Diff reversed: the description comes back, the action goes'
$d = Invoke-Oml @('check', '--diff', $changed, $bad) 0
Assert ($d.summary.fixed -eq 1 -and $d.summary.introduced -eq 0 -and $d.summary.unchanged -eq $once.Count -and @($d.rules).Count -eq 1 -and $d.rules[0].rule -eq 'unused-action') "Diff with only fixes: $($d | ConvertTo-Json -Compress -Depth 4)"
$d = Invoke-Oml @('check', '--diff', $bad, $bad) 0
Assert ($d.summary.fixed -eq 0 -and $d.summary.introduced -eq 0 -and $d.summary.unchanged -eq $once.Count -and @($d.rules).Count -eq 0) 'Diff of a file with itself'
# The module name is not part of the match: a copy saved under another module name has the same findings.
$renamedCopy = New-Fixture 'CheckBadCopy' 'CrossDevice' 'check-bad.json'
$d = Invoke-Oml @('check', '--diff', $bad, $renamedCopy) 0
Assert ($d.summary.fixed -eq 0 -and $d.summary.introduced -eq 0 -and $d.summary.unchanged -eq $once.Count) "Diff of a renamed copy: $($d.summary | ConvertTo-Json -Compress)"
# --rules applies to both sides: with unused-action off, the introduced finding is not seen; an ignore hides a fix too.
$diffRules = Join-Path $dir 'diff-rules.json'
'{"rules":[{"id":"unused-action","enabled":false}],"ignore":[{"rule":"missing-description","element":"OrderDto","reason":"Test."}]}' | Set-Content $diffRules
$d = Invoke-Oml @('check', '--diff', $bad, $both, '--rules', $diffRules) 0
Assert ($d.summary.fixed -eq 0 -and $d.summary.introduced -eq 0) "Diff with --rules: $($d.summary | ConvertTo-Json -Compress)"
Assert-Lossless @('check', '--diff', $bad, $both) 1 | Out-Null
Assert-Lossless @('check', '--diff', $both, $bad) 1 | Out-Null
$d = & $Oml check --diff $bad $both --by-rule | ConvertFrom-Json
$e = @($d.rules | Where-Object introduced -gt 0)[0]
Assert ((Has $d 'read') -and $e.title -and -not (Has $e.introducedFindings[0] 'title') -and -not (Has $e.introducedFindings[0] 'rule')) "diff by rule: title once per rule: $($d | ConvertTo-Json -Compress -Depth 6)"
Invoke-Oml @('check', '--diff', $bad) 2 | Out-Null
Invoke-Oml @('check', '--diff', $bad, $both, '--baseline', $json) 2 | Out-Null
Invoke-Oml @('check', '--diff', $bad, (Join-Path $dir 'missing.oml')) 2 | Out-Null
Invoke-Oml @('check', '--diff', $bad, $fixSpec) 2 | Out-Null

# Several modules: the architecture rules join, and duplicates are found across modules.
$folder = Join-Path $dir 'team'; New-Item -ItemType Directory $folder | Out-Null
Copy-Item $bad, $clean $folder
$html = Join-Path $dir 'team.html'; $teamJson = Join-Path $dir 'team.json'
$watch = [Diagnostics.Stopwatch]::StartNew()
$layers = Join-Path $dir 'layers.json'; '{"CheckBad":"Core"}' | Set-Content $layers
$team = Invoke-Oml @('check', '--in', $folder, '--out', $html, '--json', $teamJson, '--team-label', 'Check Team', '--layers', $layers)
$seconds = $watch.Elapsed.TotalSeconds
$r = $team
Assert ($r.modules.Count -eq 2 -and $r.input.team -eq 'Check Team') 'Two modules'
Assert ((Count $r 'unused-public') -eq 2) "Architecture findings with several modules: $(Count $r 'unused-public') unused-public"
Assert (($r.findings | Where-Object rule -eq 'core-ui').module -eq 'CheckBad' -and $r.input.layers -eq $layers) '--layers sets the layer for the architecture rules'
$cross = $r.findings | Where-Object { $_.rule -eq 'duplicated-flow' -and $_.module -eq 'CheckClean' }
Assert ($cross.element -eq 'SimilarA' -and $cross.detail -like '*CheckBad.CopyA*') 'Duplicate across modules'
Assert (Test-Path $html) 'HTML report'
$page = Get-Content $html -Raw
Assert ($page -match '<script type="application/json" id="oml-check">([\s\S]*?)</script>') 'Embedded report JSON'
Assert (($Matches[1] | ConvertFrom-Json).findings.Count -eq $r.findings.Count) 'Embedded findings'
Assert ($page -notmatch '<(?:script|link|img)\b[^>]*(?:src|href)\s*=' -and $page -notmatch 'https?://') 'The page loads nothing from outside'
$e = Invoke-Oml @('check', '--in', $folder, '--out', $html) 2
Assert ($e.error -like 'Output already exists:*') 'HTML overwrite refusal'
# Several modules: the module graph rules keep their detail whole. And the same input twice gives the same bytes
# (timing fields aside): check in both shapes, --diff and review.
Assert-Lossless @('check', '--in', $folder, '--layers', $layers) | Out-Null
Assert-Repeat @('check', '--in', $folder)
Assert-Repeat @('check', '--in', $folder, '--flat')
Assert-Repeat @('check', '--diff', $bad, $both)
Assert-Repeat @('review', $bad, $both)
$r = Invoke-Oml @('check', '--in', $folder, '--app', 'NoSuchApp') 2
Assert ($r.error -like 'No module was checked*') 'Empty selection'

# Inputs that are not checked are listed; with --fail-on they make the run fail (exit 2).
[IO.File]::WriteAllText((Join-Path $folder 'broken.oml'), 'not a module')
$r = Invoke-Oml @('check', '--in', $folder)
Assert (@($r.summary.skipped).Count -eq 1 -and $r.summary.skipped[0].reason -like 'Not checked:*broken.oml*') "Skipped input: $($r.summary.skipped | ConvertTo-Json -Compress)"
$r = Invoke-Oml @('check', '--in', $folder, '--fail-on', 'high') 2
Assert (@($r.summary.skipped).Count -eq 1) 'Skipped input with --fail-on'
# Outputs: a missing folder is refused before anything is read or written.
$e = Invoke-Oml @('check', $clean, '--json', (Join-Path (Join-Path $dir 'no-such-folder') 'r.json'), '--out', (Join-Path $dir 'x.html')) 2
Assert ($e.error -like 'Output folder does not exist:*' -and -not (Test-Path (Join-Path $dir 'x.html'))) 'Missing output folder'

# Inside oml batch; --bogus is an unknown option.
$steps = Join-Path $dir 'steps.json'
[ordered]@{ steps = @(, [string[]]@('check', $clean)) + @(, [string[]]@('check', $clean, '--bogus', 'X')) } | ConvertTo-Json -Depth 5 | Set-Content $steps
$run = Invoke-Oml @('batch', $steps, '--continue') 2
Assert ($run.results[0].exitCode -eq 0 -and $run.results[0].output.summary.findings -eq 0 -and $run.results[1].output.error -like '*Unknown option --bogus*') 'check inside oml batch'

# missing-description: every kind once without and once with a description, the well-known names, allNames and attributes.
Copy-Item (Join-Path $tests 'check-desc.svg') $dir
$desc = New-Fixture 'CheckDesc' 'CrossDevice' 'check-desc.json'
function Same($A, $B) { (@($A) -join '|') -eq (@($B) -join '|') }
function Missing($Report) { @($Report.findings | Where-Object rule -eq 'missing-description' | ForEach-Object { ($_.detail -split ' has no description')[0] + ' @ ' + $_.element } | Sort-Object) }
$expected = @('Block BareCard @ MainFlow/BareCard', 'Image BareLogo @ BareLogo', 'Parameter Query of BareHome @ MainFlow/BareHome/Query', 'Parameter Ref of BareProc @ BareProc/Ref',
    'Parameter Title of BareCard @ MainFlow/BareCard/Title', 'Process BareProc @ BareProc', 'Role BareRole @ BareRole', 'Screen BareHome @ MainFlow/BareHome',
    'SiteProperty BareProp @ BareProp', 'Theme BareTheme @ BareTheme', 'Timer BareTimer @ BareTimer') | Sort-Object
$r = Invoke-Oml @('check', $desc)
Assert (Same (Missing $r) $expected) "missing-description kinds: $((Missing $r) -join '; ')"
$timer = $r.findings | Where-Object { $_.detail -like 'Timer *' }
Assert ($timer.detail -like '*timers have no public flag*' -and ($r.findings | Where-Object { $_.detail -like 'SiteProperty *' }).detail -like '*site properties have no public flag*') 'Timers and site properties say they have no public flag'
Assert (-not ($r.findings | Where-Object { $_.detail -like '*Lookup*' -or $_.detail -like '*FullCard*' -or $_.element -like '*Full*' })) 'Filled descriptions and Id/Name parameters are not reported'
# The options: allNames also reports the well-known names, attributes reports attributes of public entities and structures.
function Rules([hashtable]$Options) {
    $file = Join-Path $dir ('desc-rules-' + [guid]::NewGuid().ToString('N') + '.json')
    @{ rules = @(@{ id = 'missing-description'; options = $Options }) } | ConvertTo-Json -Depth 6 | Set-Content $file
    return $file
}
$r = Invoke-Oml @('check', $desc, '--rules', (Rules @{ allNames = 1 }))
$extra = @(Missing $r | Where-Object { $expected -notcontains $_ })
Assert (Same $extra (@('Parameter Id of Lookup @ Lookup/Id', 'Parameter Name of BareCard @ MainFlow/BareCard/Name') | Sort-Object)) "allNames: $($extra -join '; ')"
$r = Invoke-Oml @('check', $desc, '--rules', (Rules @{ attributes = 1 }))
$extra = @(Missing $r | Where-Object { $expected -notcontains $_ })
Assert (Same $extra (@('Attribute Amount of Ledger @ Ledger/Amount', 'Attribute Cell of Row @ Row/Cell') | Sort-Object)) "attributes: $($extra -join '; ')"
$descRules = Rules @{ allNames = 1; attributes = 1 }
$r = Invoke-Oml @('check', $desc, '--rules', $descRules)
Assert-Lossless @('check', $desc, '--rules', $descRules) | Out-Null
Assert ((Missing $r).Count -eq $expected.Count + 6) "allNames and attributes together (the 2 names, 2 attributes, and Ledger's Id and Name attributes): $((Missing $r).Count)"
foreach ($value in 2, -1) { $e = Invoke-Oml @('check', $desc, '--rules', (Rules @{ allNames = $value })) 2; Assert ($e.error -like '*option allNames must be 0 or 1*') "allNames $value is refused: $($e.error)" }
# Traditional Web: a session variable has no public flag and no spec key for a description; edits.set gives it one.
$webSpec = Get-Content (Join-Path $tests 'check-web-clean.json') -Raw | ConvertFrom-Json
$webSpec.PSObject.Properties.Remove('edits')
$webNoDesc = Join-Path $dir 'web-nodesc.json'; $webSpec | ConvertTo-Json -Depth 30 | Set-Content $webNoDesc
$blank = Join-Path $dir 'WebNoDesc-blank.oml'; $webMod = Join-Path $dir 'WebNoDesc.oml'
Invoke-Oml @('new', $blank, '--name', 'WebNoDesc', '--kind', 'WebResponsive') | Out-Null
$w = Invoke-Oml @('apply', $blank, $webNoDesc, $webMod); Assert $w.saved 'Web fixture without descriptions'
$r = Invoke-Oml @('check', $webMod)
Assert (Same (Missing $r) @('SessionVariable CartId @ CartId')) "Session variable: $((Missing $r) -join '; ')"
# set paths: the plain element name or a Kind: prefix works for each kind; a parameter is Owner/Param, a well-known name too.
$paths = @('BareLogo', 'BareProc', 'BareProc/Ref', 'BareProp', 'BareRole', 'BareTheme', 'BareTimer', 'BareCard', 'BareCard/Title', 'BareCard/Name', 'BareHome', 'BareHome/Query', 'ServerAction:Lookup/Id', 'Entity:Ledger/Amount', 'Entity:Ledger/Id', 'Entity:Ledger/Name', 'Structure:Row/Cell')
$setSpec = Join-Path $dir 'set-descriptions.json'
[ordered]@{ edits = @($paths | ForEach-Object { [ordered]@{ op = 'set'; element = $_; properties = [ordered]@{ description = "Set on $_" } } }) } | ConvertTo-Json -Depth 6 | Set-Content $setSpec
$setOut = Join-Path $dir 'CheckDesc-set.oml'
$a = Invoke-Oml @('apply', $desc, $setSpec, $setOut)
Assert ($a.saved -and $a.created.Count -eq $paths.Count) "set descriptions: $($a | ConvertTo-Json -Depth 5 -Compress)"
$r = Invoke-Oml @('check', $setOut, '--rules', (Rules @{ allNames = 1; attributes = 1 }))
Assert ((Missing $r).Count -eq 0) "Findings left after set: $((Missing $r) -join '; ')"
# The element of each finding is a set path as it is (commands.md says so).
$all = Invoke-Oml @('check', $desc, '--rules', (Rules @{ allNames = 1; attributes = 1 }))
$byElement = Join-Path $dir 'set-by-element.json'
[ordered]@{ edits = @($all.findings | Where-Object { $_.rule -eq 'missing-description' -and $_.element } | ForEach-Object { [ordered]@{ op = 'set'; element = $_.element; properties = [ordered]@{ description = "Set on $($_.element)" } } }) } | ConvertTo-Json -Depth 6 | Set-Content $byElement
$byOut = Join-Path $dir 'CheckDesc-by-element.oml'
$a = Invoke-Oml @('apply', $desc, $byElement, $byOut)
Assert ($a.saved -and $a.created.Count -eq $paths.Count) "set by finding element: $($a | ConvertTo-Json -Depth 5 -Compress)"
Assert ((Missing (Invoke-Oml @('check', $byOut, '--rules', (Rules @{ allNames = 1; attributes = 1 })))).Count -eq 0) 'Findings left after set by finding element'
$setSession = Join-Path $dir 'set-session.json'; '{"edits":[{"op":"set","element":"SessionVariable:CartId","properties":{"description":"Cart."}}]}' | Set-Content $setSession
$a = Invoke-Oml @('apply', $webMod, $setSession, (Join-Path $dir 'WebNoDesc-set.oml'))
Assert ($a.saved -and (Missing (Invoke-Oml @('check', (Join-Path $dir 'WebNoDesc-set.oml')))).Count -eq 0) 'set description of a session variable'
# duplicated-flow on odd flows (no nodes of its own, a node without an outgoing connector, a comment alone, a grouped
# query), counted from one node: the rule runs for the module, nothing is skipped, and the one real copy is found.
$flows = New-Fixture 'CheckFlows' 'CrossDevice' 'check-flows.json'
$oneNode = Join-Path $dir 'one-node-rules.json'
Invoke-Oml @('check', '--init-rules', '--out', $oneNode) | Out-Null
$oneRules = Get-Content $oneNode -Raw | ConvertFrom-Json
($oneRules.rules | Where-Object id -eq 'duplicated-flow').options.minNodes = 1
$oneRules | ConvertTo-Json -Depth 10 | Set-Content $oneNode
$r = Invoke-Oml @('check', $flows, '--rules', $oneNode)
Assert (@($r.summary.skipped).Count -eq 0) "duplicated-flow failed on odd flows: $(($r.summary.skipped | ConvertTo-Json -Compress))"
Assert ((Count $r 'duplicated-flow') -eq 1 -and ($r.findings | Where-Object rule -eq 'duplicated-flow').element -eq 'RaiseTwin') "duplicated-flow on odd flows: $(($r.findings | ForEach-Object { $_.rule + ' ' + $_.element }) -join '; ')"

# Cross-module and cross-application rules (CheckRulesArchitecture2.cs): off by default, each exactly once on a bad set of modules and never on a clean set.
# Applications come from oml-applications.json; Orchestration from the module name suffix _Orch.
$arch2 = Join-Path $dir 'arch2'
New-Item -ItemType Directory (Join-Path $arch2 'bad'), (Join-Path $arch2 'clean'), (Join-Path $arch2 'work') | Out-Null
function New-ArchModule([string]$Name, $Spec, [string]$Folder, [string]$Source = '') {
    $blank = if ($Source) { $Source } else { $b = Join-Path $arch2 "work\$Name-blank.oml"; Invoke-Oml @('new', $b, '--name', $Name, '--kind', 'CrossDevice') | Out-Null; $b }
    $specFile = Join-Path $arch2 "work\$Name-spec.json"
    $Spec | ConvertTo-Json -Depth 40 | Set-Content $specFile
    $out = if ($Folder) { Join-Path $Folder "$Name.oml" } else { Join-Path $arch2 "work\$Name.oml" }
    $r = Invoke-Oml @('apply', $blank, $specFile, $out)
    Assert ($r.saved -and $r.reopenNewErrors.Count -eq 0) "Fixture $Name did not save: $($r | ConvertTo-Json -Depth 8 -Compress)"
    return $out
}
function Pub([string]$Action) { @{ name = $Action; public = $true; flow = @() } }
$bad2 = Join-Path $arch2 'bad'; $clean2 = Join-Path $arch2 'clean'
$lib0 = New-ArchModule 'Util_Lib' @{ serverActions = @(Pub 'Ping') } ''
$bl = New-ArchModule 'Shop_BL' @{ serverActions = @(Pub 'Compute') } $bad2
$orch = New-ArchModule 'Shop_Orch' @{ serverActions = @(Pub 'Plan') } $bad2
$cs = New-ArchModule 'Shop_CS' @{ serverActions = @(Pub 'Save'); references = @(@{ producer = $lib0; elements = @('Ping') }, @{ producer = $bl; elements = @('Compute') }, @{ producer = $orch; elements = @('Plan') }) } $bad2
New-ArchModule 'Util_Lib' @{ screens = @(@{ name = 'LibScreen'; widgets = @(@{ type = 'Text'; text = 'x' }) }); references = @(@{ producer = $cs; elements = @('Save') }) } $bad2 $lib0 | Out-Null
$portal = New-ArchModule 'Portal_UI' @{ serverActions = @(Pub 'Greet'); screens = @(@{ name = 'Home'; widgets = @(@{ type = 'Text'; text = 'x' }) }) } $bad2
New-ArchModule 'Admin_UI' @{ screens = @(@{ name = 'Admin'; widgets = @(@{ type = 'Text'; text = 'x' }) }); references = @(@{ producer = $portal; elements = @('Greet') }) } $bad2 | Out-Null
@{ schema = 1; files = @{ 'Util_Lib.oml' = 'FoundApp'; 'Shop_BL.oml' = 'CoreApp'; 'Shop_CS.oml' = 'CoreApp'; 'Shop_Orch.oml' = 'OrchApp'; 'Portal_UI.oml' = 'PortalApp'; 'Admin_UI.oml' = 'AdminApp' } } | ConvertTo-Json | Set-Content (Join-Path $bad2 'oml-applications.json')
$cLib = New-ArchModule 'Clean_Lib' @{ serverActions = @(Pub 'Ping') } $clean2
$cCs = New-ArchModule 'Clean_CS' @{ serverActions = @(Pub 'Save'); references = @(@{ producer = $cLib; elements = @('Ping') }) } $clean2
$cOrch = New-ArchModule 'Clean_Orch' @{ serverActions = @(Pub 'Plan'); references = @(@{ producer = $cCs; elements = @('Save') }) } $clean2
New-ArchModule 'Clean_UI' @{ screens = @(@{ name = 'Home'; widgets = @(@{ type = 'Text'; text = 'x' }) }); references = @(@{ producer = $cOrch; elements = @('Plan') }) } $clean2 | Out-Null
@{ schema = 1; files = @{ 'Clean_Lib.oml' = 'CleanLib'; 'Clean_CS.oml' = 'CleanCore'; 'Clean_Orch.oml' = 'CleanOrch'; 'Clean_UI.oml' = 'CleanUI' } } | ConvertTo-Json | Set-Content (Join-Path $clean2 'oml-applications.json')
$newArch = @('orchestration-provides-services', 'orchestration-app-provides-services', 'enduser-app-provides-services', 'core-app-used-by-foundation', 'app-cycle', 'core-sublayer-upward', 'foundation-ui')
$r = Invoke-Oml @('check', '--in', $bad2)
foreach ($rule in $newArch) { Assert ((Count $r $rule) -eq 0) "$rule is on by default" }
$r = Invoke-Oml @('check', '--in', $bad2, '--all-rules')
foreach ($rule in $newArch) { Assert ((Count $r $rule) -eq 1) "Rule $rule fired $(Count $r $rule) times on the bad set, expected 1: $(($r.findings | Where-Object rule -in $newArch | ForEach-Object { $_.rule + ' ' + $_.module + ' ' + $_.element }) -join '; ')" }
$f = @{}; foreach ($x in @($r.findings | Where-Object rule -in $newArch)) { $f[$x.rule] = $x }
Assert ($f['orchestration-provides-services'].module -eq 'Shop_Orch' -and $f['orchestration-provides-services'].element -eq 'Shop_CS') "orchestration-provides-services: $($f['orchestration-provides-services'] | ConvertTo-Json -Compress)"
Assert ($f['orchestration-app-provides-services'].module -eq 'OrchApp' -and $f['orchestration-app-provides-services'].element -eq 'CoreApp') 'orchestration-app-provides-services'
Assert ($f['enduser-app-provides-services'].module -eq 'PortalApp' -and $f['enduser-app-provides-services'].element -eq 'AdminApp') 'enduser-app-provides-services'
Assert ($f['core-app-used-by-foundation'].module -eq 'FoundApp' -and $f['core-app-used-by-foundation'].element -eq 'CoreApp') 'core-app-used-by-foundation'
Assert ($f['app-cycle'].module -eq 'CoreApp' -and $f['app-cycle'].element -eq 'FoundApp' -and $f['app-cycle'].detail -like 'Application cycle: *') 'app-cycle'
Assert ($f['core-sublayer-upward'].module -eq 'Shop_CS' -and $f['core-sublayer-upward'].element -eq 'Shop_BL') 'core-sublayer-upward'
Assert ($f['foundation-ui'].module -eq 'Util_Lib') 'foundation-ui'
foreach ($rule in $newArch) { Assert ($f[$rule].category -eq 'Architecture' -and $f[$rule].fix -and $f[$rule].aiMentorName) "$rule has category, fix and a Code Quality name" }
Assert-Lossless @('check', '--in', $bad2, '--all-rules') | Out-Null
$r = Invoke-Oml @('check', '--in', $clean2, '--all-rules')
Assert (@($r.findings | Where-Object rule -in $newArch).Count -eq 0) "False positives on the clean set: $(($r.findings | Where-Object rule -in $newArch | ForEach-Object { $_.rule + ' ' + $_.module }) -join '; ')"
# oml architecture is unchanged: no new rule in its findings, Orchestration is a classification inside the Core band, and the layers file accepts it.
$archJson = Join-Path $arch2 'arch.json'
Invoke-Oml @('architecture', '--in', $bad2, '--json', $archJson, '--out', (Join-Path $arch2 'arch.html')) | Out-Null
$ad = Get-Content $archJson -Raw | ConvertFrom-Json
Assert (@($ad.findings | Where-Object id -in $newArch).Count -eq 0) 'oml architecture lists a check-only rule'
$om = $ad.modules | Where-Object name -eq 'Shop_Orch'
Assert ($om.layer -eq 'Core' -and $om.orchestration -eq $true -and -not (Has ($ad.modules | Where-Object name -eq 'Shop_CS') 'orchestration')) 'Orchestration classification of a _Orch module'
$layers2 = Join-Path $arch2 'layers.json'; '{"Shop_BL":"Orchestration"}' | Set-Content $layers2
$r = Invoke-Oml @('check', '--in', $bad2, '--all-rules', '--layers', $layers2)
Assert ((Count $r 'orchestration-provides-services') -eq 2 -and (Count $r 'core-sublayer-upward') -eq 0) 'The layers file classifies a module as Orchestration'
'{"Shop_BL":"Bogus"}' | Set-Content $layers2
$e = Invoke-Oml @('check', '--in', $bad2, '--layers', $layers2) 2
Assert ($e.error -like '*EndUser, Orchestration, Core, or Foundation*') 'Layers file error names Orchestration'

# Input errors.
Invoke-Oml @('check') 2 | Out-Null
Invoke-Oml @('check', (Join-Path $dir 'missing.oml')) 2 | Out-Null
Invoke-Oml @('check', $bad, '--bogus', 'x') 2 | Out-Null
foreach ($f in $hashes.Keys) { Assert ((Get-FileHash $f).Hash -eq $hashes[$f]) "Input changed: $f" }
Write-Host ("ok   check: {0} rules once on the bad fixture, none on the clean ones, rules file, ignore, baseline, --fail-on, two modules in {1:N1}s ({2}s and {3}s per module)" -f $once.Count, $seconds, $team.modules[0].seconds, $team.modules[1].seconds)
} finally {
  # The project folders above carry an older profile without performance.warm (warm is on there): never leave a worker behind.
  # (Only the workers below this check's own LOCALAPPDATA: oml warm stop would end the workers of units that run at the same time.)
  Stop-OwnWarmWorkers
  Remove-TestWorkFolder $Tmp
}
