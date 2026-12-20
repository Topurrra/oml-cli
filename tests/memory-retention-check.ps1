param([Parameter(Mandatory)][string]$Oml, [Parameter(Mandatory)][string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$exe = (Resolve-Path $Oml).Path
$work = New-TestFolder $Tmp 'retention'
$oldLocal = $env:LOCALAPPDATA
$oldHost = $env:OML_SERVER_HOST
function Check-Memory([string[]]$Words, [switch]$Refuse) {
    $out = & $exe memory @Words 2>&1
    if (($LASTEXITCODE -eq 0) -eq $Refuse.IsPresent) { throw "memory $Words returned $LASTEXITCODE $out" }
    if (!$Refuse) { $out | ConvertFrom-Json }
}
function Assert-Retention($Condition, $Failure) { if (!$Condition) { throw "retention $Failure" } }
Push-Location $work
try {
    $env:LOCALAPPDATA = $work
    $env:OML_SERVER_HOST = '0'
    Set-TestConfig $work @{ 'usage.log' = $true }
    Set-Content Orders.oml 'placeholder'
    Check-Memory init | Out-Null
    $temporary = @('--kind','log','--tags','ephemeral','--module','Orders')
    $a = (Check-Memory (@('add','Checkout trace for ValidateCart') + $temporary)).id
    $b = (Check-Memory (@('add','Coupon validation samples') + $temporary)).id
    $c = (Check-Memory @('add','Use price rounding before saving','--kind','decision','--module','Orders')).id
    $d = (Check-Memory (@('add','Preserve owner instructions','--src','owner') + $temporary)).id
    $preview = Check-Memory @('retention','--module','Orders')
    Assert-Retention ($preview.total -eq 4 -and $preview.eligible -eq 0) 'recent records'
    $refs = @{}
    foreach ($row in $preview.items) { $refs[$row.id] = $row.revision }
    $future = [DateTime]::UtcNow.AddDays(100).ToString('o')
    $clock = @('--test-now',$future)
    $archive = @('archive',$a,'--revision',$refs[$a],'--why','Reviewed trace')
    Check-Memory $archive -Refuse
    Check-Memory (@('confirm',$a,'--revision',$refs[$b])) -Refuse
    Check-Memory (@('archive',$d,'--revision',$refs[$d],'--why','Wrong source') + $clock) -Refuse
    $link = @('link',$c,'supported_by',$b,'--revision',$refs[$c],'--target-revision',$refs[$b])
    Check-Memory $link | Out-Null
    Check-Memory (@('archive',$b,'--revision',$refs[$b],'--why','Still linked') + $clock) -Refuse
    $review = Check-Memory (@('retention','--module','Orders','--top','1') + $clock)
    Assert-Retention ($review.eligible -eq 1 -and $review.items.Count -eq 1 -and $review.items[0].id -eq $a) 'eligible first'
    $wal = '.oml/memory/memory.wal'
    $before = (Get-FileHash $wal).Hash
    $result = Check-Memory ($archive + $clock)
    Assert-Retention ($result.archived -and $result.changed) 'archive'
    Assert-Retention ((Check-Memory @('retention','--archived')).items[0].id -eq $a) 'archived preview'
    Assert-Retention ((Check-Memory @('recall','ValidateCart')).hits.id -notcontains $a) 'excluded from recall'
    foreach ($scope in @(@(), @('--module','Orders','--exact-module'))) {
        $logs = Check-Memory (@('recall','Coupon','--kind','log','--top','1') + $scope)
        Assert-Retention ($logs.searched -eq 2 -and $logs.hits.Count -eq 1) 'kind count included archived or unrelated records'
    }
    Assert-Retention ((Check-Memory @('show',$a)).status -eq 'archived') 'archive status'
    Assert-Retention ((Check-Memory @('handoff')).recent.id -notcontains $a) 'handoff included archive'
    Assert-Retention ((Check-Memory @('pack','ValidateCart')).cited -notcontains $a) 'pack included archive'
    Check-Memory @('add','Replace hidden log','--supersedes',$a) -Refuse
    Check-Memory @('retract',$a,'--why','Old result') -Refuse
    $ops = Join-Path $work 'maintenance.json'
    ConvertTo-Json -InputObject @(@{ op='retract'; id=$a; why='Old result' },
        @{ op='add'; text='Replace hidden log'; supersedes=$a }) | Set-Content $ops
    $import = Check-Memory @('dream','--import',$ops)
    Assert-Retention ($import.summary.rejected -eq 2 -and $import.summary.accepted -eq 0) 'dream changed archive'
    Check-Memory @('link',$c,'depends_on',$a,'--revision',$refs[$c],'--target-revision',$refs[$a]) -Refuse
    Check-Memory @('revise',$a,'Trace updated','--revision',$refs[$a],'--why','Stale result') -Refuse
    Check-Memory @('confirm',$a,'--revision',$refs[$a]) -Refuse
    $restored = Check-Memory @('restore',$a,'--revision',$refs[$a],'--why','Need original trace')
    Assert-Retention ($restored.changed -and !$restored.archived) 'restore'
    Assert-Retention ((Check-Memory @('recall','ValidateCart')).hits.id -contains $a) 'visible after restore'
    $confirm = @('confirm',$a,'--revision',$refs[$a]) + $clock
    $one = Check-Memory $confirm
    $again = Check-Memory $confirm
    Assert-Retention ($one.confirmed -eq 1 -and !$again.changed -and $again.confirmed -eq 1) 'same hour counted twice'
    Assert-Retention ($one.adaptiveFactor -gt 1 -and $one.adaptiveFactor -le 1.05) 'bounded boost'
    Check-Memory ($archive + $clock) -Refuse
    Assert-Retention ((Get-FileHash $wal).Hash -eq $before) 'source WAL changed'
    $log = Join-Path $work 'oml-cli/usage.jsonl'
    New-Item -ItemType Directory -Force (Split-Path $log) | Out-Null
    Set-Content $log @(
        (@{ ts=$future; cmd='memory recall'; exit=0; ms=5; bytes=10; session='a'; recalled=@($a) } | ConvertTo-Json -Compress)
        (@{ ts=([DateTime]::Parse($future).ToUniversalTime().AddMinutes(1).ToString('o')); cmd='apply'; exit=0; ms=5; bytes=5; session='a' } | ConvertTo-Json -Compress)
    )
    $usage = Check-Memory (@('usage',$a) + $clock)
    Assert-Retention ($usage.inferredHelped -eq 1 -and $usage.confirmed -eq 1 -and $usage.helped -eq 1 -and $usage.adaptiveFactor -eq 1) 'inferred and explicit overlap'
    $writers = foreach ($id in $b,$c,$d,$d) {
        $psi = [Diagnostics.ProcessStartInfo]::new($exe)
        $psi.WorkingDirectory = $work
        $psi.UseShellExecute = $false
        $psi.RedirectStandardOutput = $true
        $psi.CreateNoWindow = $true
        foreach ($arg in 'memory','confirm',$id,'--revision',$refs[$id],'--test-now',$future) {
            $psi.ArgumentList.Add($arg)
        }
        [Diagnostics.Process]::Start($psi)
    }
    foreach ($writer in $writers) {
        try {
            $writer.WaitForExit()
            Assert-Retention ($writer.ExitCode -eq 0) 'concurrent confirmation'
        } finally { $writer.Dispose() }
    }
    foreach ($id in $b,$c,$d) {
        $result = Check-Memory @('usage',$id)
        Assert-Retention ($result.confirmed -eq 1 -and $result.adaptiveFactor -eq 1) 'concurrent counters and durable protection'
    }
    $ranking = Check-Memory (@('recall','Coupon validation samples','--kind','log','--adaptive','--explain') + $clock)
    Assert-Retention ($ranking.ranking[0].id -eq $b -and $ranking.ranking[0].adaptiveFactor -eq 1) 'linked log received adaptive boost'
    $later = [DateTime]::Parse($future).ToUniversalTime().AddHours(2).ToString('o')
    $second = Check-Memory @('confirm',$a,'--revision',$refs[$a],'--test-now',$later)
    Assert-Retention ($second.confirmed -eq 2 -and $second.adaptiveFactor -gt 1 -and $second.adaptiveFactor -le 1.05) 'next UTC hour'
    $new = Check-Memory @('revise',$d,'Updated owner instructions','--revision',$refs[$d],'--why','Owner corrected wording')
    Check-Memory @('confirm',$d,'--revision',$refs[$d]) -Refuse
    Check-Memory @('confirm',$new.id,'--revision',$refs[$d]) -Refuse
    Assert-Retention ((Check-Memory @('usage',$new.id)).confirmed -eq 0) 'new revision inherited confirmations'
    $file = '.oml/memory/retention.v1'
    Set-Content "$file.tmp" 'unfinished'
    Assert-Retention ((Check-Memory @('usage',$a)).confirmed -eq 2) 'interrupted snapshot'
    Set-Content $file 'damaged'
    Check-Memory $confirm -Refuse
    Write-Host 'ok   retention, archive protection, usage and recovery'
} finally {
    Pop-Location
    $env:LOCALAPPDATA = $oldLocal
    $env:OML_SERVER_HOST = $oldHost
    Remove-TestWorkFolder $work
}
