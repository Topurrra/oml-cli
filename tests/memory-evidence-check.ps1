param([Parameter(Mandatory)][string]$Oml, [Parameter(Mandatory)][string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$project = New-TestFolder $Tmp 'memory-evidence'
$savedLocalApp = $env:LOCALAPPDATA
$savedHost = $env:OML_SERVER_HOST

function Invoke-Evidence([string[]]$Arguments, [switch]$Refused) {
    $reply = (& $Oml memory @Arguments --dir $project 2>&1 | ForEach-Object { "$_" }) -join ' '
    if (($Refused -and $LASTEXITCODE -notin 1,2) -or (!$Refused -and $LASTEXITCODE -ne 0)) {
        throw "memory $Arguments returned $LASTEXITCODE. $reply"
    }
    if (!$Refused) { $reply | ConvertFrom-Json }
}
function New-Source($text, $module = 'Orders') {
    $id = (Invoke-Evidence @('add', $text, '--module', $module, '--elements', 'ServerAction/SaveOrder')).id
    (Invoke-Evidence @('why', $id)).record
}
function New-Edge($a, $b, $relation = 'supported_by') {
    @('link', $a.id, $relation, $b.id, '--revision', $a.revision, '--target-revision', $b.revision)
}
function Assert-Evidence($pass, $message) { if (!$pass) { throw "memory evidence: $message" } }

$Oml = (Resolve-Path $Oml).Path
Push-Location $project
try {
    $env:LOCALAPPDATA = Join-Path $project profile
    $env:OML_SERVER_HOST = '0'
    Set-TestConfig $project @{ 'usage.log' = $true }
    Invoke-Evidence @('init', '--force') | Out-Null
    $a = New-Source 'SaveOrder requires a transaction'
    $b = New-Source 'SaveOrder test failed outside transaction'
    $c = New-Source 'Orders pilot run 17'
    Invoke-Evidence @('inspect',$a.id,'--revision',$c.revision) -Refused
    $other = New-Source 'SaveOrder requires a transaction' 'Billing'
    $proof = @('--confirm', '--why', 'Verified with the pilot log')
    Invoke-Evidence (New-Edge $a $other) -Refused
    Invoke-Evidence ((New-Edge $a $b) + '--confirm') -Refused
    $ab = New-Edge $a $b
    Invoke-Evidence $ab | Out-Null
    Assert-Evidence ((Invoke-Evidence @('why',$a.id)).status -eq 'unknown') 'proposal became support'
    Invoke-Evidence ($ab + $proof) -Refused
    Invoke-Evidence ($ab + '--remove') | Out-Null
    Invoke-Evidence ($ab + $proof) | Out-Null
    Assert-Evidence (!(Invoke-Evidence ($ab + $proof)).changed) 'replayed link changed state'
    Invoke-Evidence ((New-Edge $b $c) + $proof) | Out-Null
    Invoke-Evidence ((New-Edge $c $a) + $proof) -Refused
    $why = Invoke-Evidence @('why',$a.id)
    Assert-Evidence ($why.status -eq 'supported' -and $why.citations.Count -eq 2) 'two-hop support'
    $brief = Invoke-Evidence @('handoff','--module','Orders','--explain')
    $ref = $brief.references | Where-Object id -eq $a.id
    Assert-Evidence ($ref.support -eq 1 -and $ref.revision -eq $a.revision) 'handoff references'
    $ops = Join-Path $project 'linked.json'
    ConvertTo-Json -InputObject @(@{op='retract'; id=$b.id; why='Retire linked source'}) | Set-Content $ops
    $import = Invoke-Evidence @('dream','--import',$ops)
    Assert-Evidence ($import.summary.rejected -eq 1 -and $import.rejected[0].reason -match 'linked') 'dream retracted evidence'
    Assert-Evidence (Invoke-Evidence @('why',$a.id,'--top',1)).truncated 'citation cap'
    Invoke-Evidence @('revise',$c.id,'Orders pilot run 18','--why','Replaced run','--revision',$c.revision) | Out-Null
    Assert-Evidence ((Invoke-Evidence @('why',$a.id)).citations.Count -eq 1) 'superseded support'
    $contrary = Invoke-Evidence @('add','SaveOrder does not require a transaction','--kind','decision','--module','Orders')
    $d = (Invoke-Evidence @('why',$contrary.id)).record
    Invoke-Evidence ((New-Edge $a $d contradicts) + $proof) | Out-Null
    $trace = (Invoke-Evidence @('add','Order logs','--module','Orders','--kind','log','--tags','ephemeral')).id
    $temp = (Invoke-Evidence @('why',$trace)).record
    $archive = @('archive',$trace,'--revision',$temp.revision,'--why','Old logs','--test-now',[DateTime]::UtcNow.AddDays(100).ToString('o'))
    Invoke-Evidence $archive | Out-Null
    Invoke-Evidence (New-Edge $a $temp) -Refused
    Invoke-Evidence @('inspect',$trace) -Refused
    Invoke-Evidence @('restore',$trace,'--revision',$temp.revision,'--why','Run again') | Out-Null
    Invoke-Evidence ((New-Edge $a $temp depends_on) + $proof) | Out-Null
    Invoke-Evidence (New-Edge $temp $a related_to) | Out-Null
    Invoke-Evidence $archive -Refused
    $wal = Join-Path $project '.oml/memory/memory.wal'
    $hash = (Get-FileHash $wal).Hash
    $preview = Invoke-Evidence @('consolidate',$a.id)
    Assert-Evidence ($preview.pairs[0].conflict -and !$preview.pairs[0].summary) 'lost conflict'
    Assert-Evidence ((Get-FileHash $wal).Hash -eq $hash) 'preview modified WAL'
    $revise = @('revise',$d.id,'SaveOrder uses a transaction','--why','Retested','--revision')
    Invoke-Evidence ($revise + $c.revision) -Refused
    $new = Invoke-Evidence ($revise + $d.revision)
    Assert-Evidence ($new.logicalId -eq $d.logicalId -and $new.revision -ne $d.revision) 'revision identity'
    $latest = Invoke-Evidence @('show',$new.id,'--module','Orders')
    $page = Invoke-Evidence @('history',$d.id,'--top','1')
    Assert-Evidence ($latest.revision -eq $new.revision -and $page.truncated -and
        $page.logicalId -eq $d.logicalId -and $page.history[0].id -eq $new.id) 'bounded checked history'
    foreach ($read in 'show','history') {
        Invoke-Evidence @($read,$new.id,'--module','Billing') -Refused
    }
    Invoke-Evidence @('show',"##$($new.id)") -Refused
    Invoke-Evidence @('retract',$new.id,'--revision',$d.revision,'--why','stale edit') -Refused
    Invoke-Evidence ($revise + $d.revision) -Refused
    Assert-Evidence (Invoke-Evidence @('consolidate',$a.id,'--version',$preview.version)).stale 'outdated preview'
    Invoke-Evidence @('retract',$b.id,'--why','Faulty test') | Out-Null
    $after = Invoke-Evidence @('why',$a.id,'--version',$why.version)
    Assert-Evidence ($after.stale -and $after.status -eq 'unknown') 'stale or unrelated support'
    $edges = Invoke-Evidence @('inspect',$a.id)
    Assert-Evidence ($edges.links.status -contains 'retracted') 'missing invalidation'
    Assert-Evidence (!($edges.links.source.text -contains $b.text)) 'returned stale text'
    Invoke-Evidence ($ab + '--remove') | Out-Null
    $backup = [IO.File]::ReadAllBytes($wal)
    $until = [DateTime]::UtcNow.AddSeconds(8)
    $temporary = Invoke-Evidence @('add','SaveOrder pilot log','--module','Orders','--valid-until',$until.ToString('o'))
    $pilot = Invoke-Evidence @('show',$temporary.id)
    $pilotLink = New-Edge $a $pilot
    Invoke-Evidence ($pilotLink + $proof) | Out-Null
    $active = Invoke-Evidence @('why',$a.id)
    Assert-Evidence ($active.citations.source.id -contains $pilot.id) 'live support missing'
    $full = [IO.File]::ReadAllBytes($wal)
    try {
        [IO.File]::WriteAllBytes($wal, $backup)
        Assert-Evidence ((Invoke-Evidence @('inspect',$a.id)).links.status -contains 'missing') 'missing source'
        Assert-Evidence ((Invoke-Evidence @('why',$a.id)).status -eq 'unknown') 'lost WAL source still supported'
    } finally { [IO.File]::WriteAllBytes($wal, $full) }
    if ($until -gt [DateTime]::UtcNow) { Start-Sleep -Milliseconds ([Math]::Max(1, ($until - [DateTime]::UtcNow).TotalMilliseconds + 20)) }
    $expired = Invoke-Evidence @('why',$a.id,'--version',$active.version)
    Assert-Evidence ($expired.stale -and $expired.status -eq 'unknown') 'expired support'
    Assert-Evidence ((Invoke-Evidence @('inspect',$a.id)).links.status -contains 'expired') 'expired source'
    Invoke-Evidence ($pilotLink + '--remove') | Out-Null
    $backup = $full
    try {
        [IO.File]::AppendAllText($wal, 'torn')
        Invoke-Evidence @('inspect',$a.id) -Refused
    } finally { [IO.File]::WriteAllBytes($wal, $backup) }
    $sidecar = Join-Path $project '.oml/memory/links.v1'
    Set-Content "$sidecar.1.interrupted.tmp" 'incomplete'
    Invoke-Evidence @('inspect',$a.id) | Out-Null
    Set-Content $sidecar 'damaged'
    Invoke-Evidence @('why',$a.id) -Refused
    Invoke-Evidence (New-Edge $a $temp) -Refused
    Write-Host 'ok   memory evidence: revisions, links, previews, invalidation, failed writes'
} finally {
    Pop-Location
    $env:LOCALAPPDATA = $savedLocalApp
    $env:OML_SERVER_HOST = $savedHost
    Remove-TestWorkFolder $project
}
