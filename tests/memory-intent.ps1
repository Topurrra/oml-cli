param([Parameter(Mandatory)][string]$Oml, [switch]$Baseline, [string]$Tmp = (Join-Path $PSScriptRoot '../tmp'))
$ErrorActionPreference = 'Stop'
$Oml = (Resolve-Path -LiteralPath $Oml).Path
$parent = New-Item -ItemType Directory -Path $Tmp -Force
$root = New-Item -ItemType Directory (Join-Path $parent.FullName ('oml-intent-' + [guid]::NewGuid()))
$profileVars = @{}
function Invoke-Memory {
    $json = & $Oml memory @args
    if ($LASTEXITCODE) { throw ($json -join ' ') }
    $json | ConvertFrom-Json
}
Push-Location $root
try {
    foreach ($name in 'USERPROFILE','LOCALAPPDATA','APPDATA','OML_SERVER_HOST') {
        $profileVars[$name] = [Environment]::GetEnvironmentVariable($name)
        $value = if ($name -eq 'OML_SERVER_HOST') { '0' } else { $root.FullName }
        [Environment]::SetEnvironmentVariable($name, $value)
    }
    Invoke-Memory init --force | Out-Null
    # Each pair has a relevant record followed by a plausible lexical distractor.
    $cases = @(
        @('decision','SaveOrder','SaveOrder commits after approval','Partial writes lost orders','SaveOrder approval checklist','Why SaveOrder approval?'),
        @('decision','InvoiceApi','InvoiceApi retries are disabled','Duplicate REST requests double bill customers','REST InvoiceApi retries dashboard','Why disable InvoiceApi retries?'),
        @('decision','StockSync','StockSync timer polls every hour','Producer throttling','StockSync timer poll every hour settings','Why hourly StockSync timer?'),
        @('log','Invoice','Invoice attribute renamed on 2025-03-12','','Invoice attribute renamed in producer','When was Invoice attribute renamed?'),
        @('log','ImportJob','ImportJob timeout fixed 2024-02-20','','ImportJob timeout fixed in consumer','When was ImportJob timeout fixed?'),
        @('log','OrderScreen','OrderScreen deployed 2025-07-06 after review','','OrderScreen deployed checklist','When was OrderScreen deployed?'),
        @('fact','GetCustomers','Server action owns the aggregate','','GetCustomers GetCustomers documentation','GetCustomers'),
        @('fact','RenderBadge','Client action refreshes the block','','RenderBadge RenderBadge UI ticket','RenderBadge'),
        @('fact','CustomerEmail','Entity attribute is optional','','CustomerEmail CustomerEmail email template','CustomerEmail'),
        @('trap','Cart','Empty basket causes checkout regression','','Pricing widget','checkout regression'),
        @('fact','WebHook','Producer publishes callback contract','','REST endpoint naming','callback contract'),
        @('fact','Billing','Consumer requires decimal totals','','Invoice styling','decimal totals')
    )
    $expected = foreach ($c in $cases) {
        $why = if ($c[3]) { @('--why', $c[3]) }
        (Invoke-Memory add $c[2] --module Sales --elements $c[1] --kind $c[0] @why).id
        Invoke-Memory add $c[4] --module Sales --kind fact | Out-Null
        Invoke-Memory add $c[2] --module Returns --elements $c[1] --kind $c[0] | Out-Null
    }
    $exploratory = 'Invoice vendor tax report','When was OrderScreen retired?',
        'Why StockSync timezone migration?', 'ExchangeRateCache'
    $negative = 'Why SaveOrder encryption?', 'When was ImportJob audited?',
        'REST InvoiceApi sandbox keys', 'When was StockSync disabled?', 'Why RenderBadge animation?',
        'RegionalPortal'
    $modes = if ($Baseline) { 'control' } else { 'control','auto' }
    foreach ($mode in $modes) {
        $options = if ($mode -eq 'auto') { @('--intent','auto') }
        $ranks = @()
        $wrong = $leaks = $bytes = $chars = 0
        for ($i=0; $i -lt $cases.Count; $i++) {
            $raw = & $Oml memory recall $cases[$i][5] --module Sales --top 5 @options
            if ($LASTEXITCODE) { throw $raw }
            $answer = $raw | ConvertFrom-Json
            $bytes += [Text.Encoding]::UTF8.GetByteCount($raw)
            $chars += $raw.Length
            $rank = [array]::IndexOf(@($answer.hits | ForEach-Object id), $expected[$i]) + 1
            $ranks += $rank
            if ($answer.hits.Count -and $rank -ne 1 -and !$answer.weak) { $wrong++ }
            $leaks += @($answer.hits | Where-Object module -ne Sales).Count
        }
        $misses = foreach ($set in @($exploratory,$negative)) {
            $strong = 0
            foreach ($question in $set) {
                $miss = Invoke-Memory recall $question --module Sales --top 5 @options
                if ($miss.hits.Count -and !$miss.weak) { $strong++ }
            }
            $strong
        }
        $rr = ($ranks | Where-Object { $_ } | ForEach-Object { 1 / $_ } | Measure-Object -Sum).Sum
        $report = [pscustomobject]@{
            mode=$mode; count=$cases.Count; ranks=$ranks -join ','
            top1=@($ranks -eq 1).Count; recall3=@($ranks | Where-Object { $_ -in 1,2,3 }).Count
            recall5=@($ranks -gt 0).Count; mrr=[math]::Round($rr/$cases.Count,3)
            confidentErrors=$wrong; strongMisses=$misses[0]; unanswerable=$exploratory.Count
            negativeStrongMisses=$misses[1]; negativeCount=$negative.Count
            moduleLeaks=$leaks; bytes=$bytes; tokensAtFourChars=[math]::Ceiling($chars/4)
        }
        $report
        if ($leaks) { throw 'Cross-module result' }
        if ($mode -eq 'auto' -and ($report.top1 -lt $cases.Count -or $misses[0] -gt 0 -or $misses[1] -gt 1)) {
            throw 'Intent recall missed an expected top hit or returned too many confident misses'
        }
    }
    # The old name can still match text, but only the new revision may appear.
    $life = New-Item -ItemType Directory 'lifecycle'
    Push-Location $life
    try {
        Invoke-Memory init --force | Out-Null
        $old = Invoke-Memory add 'SaveInvoice posts v1' --kind decision --module Billing --elements SaveInvoice
        $current = Invoke-Memory add 'PostInvoice posts v2' --kind decision --module Billing --elements PostInvoice --supersedes $old.id
        Invoke-Memory add 'PostInvoice v1 still works' --valid-until '2020-01-01' --module Billing | Out-Null
        $withdrawn = Invoke-Memory add 'PostInvoice v2 canceled' --module Billing
        Invoke-Memory retract $withdrawn.id --why 'Wrong environment' | Out-Null
        Invoke-Memory add 'PostInvoice v1 in Sales' --module Sales --elements PostInvoice | Out-Null
        foreach ($query in 'PostInvoice','SaveInvoice','invoice posts v1','Why PostInvoice v2','PostInvoice canceled','PostInvoice still works') {
            foreach ($include in $false,$true) {
                $flags = if ($include) { '--include-stale' }
                $answer = Invoke-Memory recall $query --module Billing --top 5 @flags
                if ($answer.hits.Count -ne 1 -or $answer.hits[0].id -ne $current.id) {
                    throw "Wrong revision or module returned for $query"
                }
            }
        }
        Write-Host 'ok   memory: 12 rename, expiry, scope and withdrawal probes'
    } finally { Pop-Location }
    if ($Baseline) { return }
    $globalId = (Invoke-Memory add 'Global sales reminder' --kind trap).id
    1..10 | ForEach-Object {
        Invoke-Memory add "Onboarding handbook version $_" --kind fact | Out-Null
    }
    $id = (Invoke-Memory add 'Onboarding local' --module Sales --kind fact).id
    $mixed = Invoke-Memory recall 'Onboarding handbook' --module Sales
    if ($globalId -notin $mixed.traps.id -or !$mixed.hits) { throw 'Mixed scope lost global notes' }
    $strict = Invoke-Memory recall 'Onboarding handbook' --module Sales --exact-module --explain --top 1
    if ($strict.hits.Count -ne 1 -or $strict.hits[0].id -ne $id -or
        $strict.traps.Count -ne 1 -or $strict.traps[0].module -ne 'Sales' -or
        $strict.searched -ne 25 -or $strict.ranking.Count -ne 1 -or !$strict.ranking[0].revision -or
        !$strict.ranking[0].logicalId) { throw "Expected #$id in Sales only. Got $($strict | ConvertTo-Json -Depth 6)" }
    $fallback = Invoke-Memory recall 'When was WebHook published?' --module Sales --intent when
    if (!$fallback.fallback -or $fallback.intent -ne 'when') { throw 'Undated match must use control ranking' }
    $entry = Invoke-Memory add 'CleanupTrace batch status' --kind log --tags ephemeral --module Sales
    $before = Invoke-Memory recall 'CleanupTrace' --module Sales --explain
    Invoke-Memory confirm $entry.id --revision $before.ranking[0].revision | Out-Null
    $after = Invoke-Memory recall 'CleanupTrace' --module Sales --adaptive --explain
    if ($before.ranking[0].adaptiveFactor -ne 1 -or $after.ranking[0].adaptiveFactor -le 1 -or
        $after.ranking[0].adaptiveFactor -gt 1.05) { throw 'Adaptive boost outside expected bounds' }
    foreach ($argsToReject in @(@('--exact-module'), @('--intent','invalid'))) {
        & $Oml memory recall 'Invoice' @argsToReject | Out-Null
        if ($LASTEXITCODE -ne 2) { throw "Unexpected acceptance of $argsToReject" }
    }
} finally {
    Pop-Location
    foreach ($name in $profileVars.Keys) { [Environment]::SetEnvironmentVariable($name,$profileVars[$name]) }
    if ($root.Parent.FullName -eq $parent.FullName -and
        $root.Name -match '^oml-intent-[0-9a-f-]{36}$') { Remove-Item -LiteralPath $root.FullName -Recurse -Force }
}
