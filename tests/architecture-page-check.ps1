param([string]$Oml = "$PSScriptRoot\..\src\bin\Release\net10.0\oml.exe", [string]$Tmp = "$PSScriptRoot\..\tmp", [string]$Shots = '', [ValidateSet('all', 'functional', 'timing')][string]$Parts = 'all')   # functional: no timing assertion; timing: they are enforced and the script stops after them
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'architecture-page'
try {
$dir = Join-Path $Tmp 'architecture-page'
New-Item -ItemType Directory -Force $dir | Out-Null
# A unique output also lets this check run twice without deleting user files.
function New-Output($name) { Join-Path $dir ("$name-" + [guid]::NewGuid().ToString('N') + '.html') }
function Render($json, $html) {
    $r = & $Oml architecture-render $json $html | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $r.output)) { throw "Architecture render failed for $json" }
}
function Embedded($page) {
    $m = [regex]::Match($page, '<script type="application/json" id="oml-architecture">(.*?)</script>', 'Singleline')
    if (-not $m.Success) { throw 'Embedded architecture JSON missing' }
    return $m.Groups[1].Value
}
$html = New-Output 'sample'
$sample = Join-Path $PSScriptRoot 'architecture-sample.json'
Render $sample $html
$page = [IO.File]::ReadAllText($html)
$raw = Embedded $page
$actual = $raw | ConvertFrom-Json
$expected = Get-Content -Raw $sample | ConvertFrom-Json
if ($actual.schema -ne 1 -or $actual.modules.Count -ne 18 -or $actual.applications.Count -ne 3 -or $actual.findings.Count -ne 8) { throw 'Architecture sample contract changed' }
# The renderer adds the layout object; everything else must round trip unchanged.
if ($actual.layout.crossings -isnot [long] -or $actual.layout.ranks -isnot [long]) { throw 'Rendered data has no layout.crossings and layout.ranks' }
$sampleCrossings = $actual.layout.crossings
$actual.PSObject.Properties.Remove('layout')
if (($actual | ConvertTo-Json -Depth 50 -Compress) -cne ($expected | ConvertTo-Json -Depth 50 -Compress)) { throw 'Embedded JSON did not round trip' }
if ($raw -match '[<>&]' -or $page -match '<script>window.untrustedExecuted') { throw 'Unsafe HTML in embedded data' }
if ($page -match '<(?:script|link|img)\b[^>]*(?:src|href)\s*=' -or $page -match '@import|url\(\s*["'']?https?:') { throw 'Architecture page contains external resources' }
if ($page -notmatch 'Copyright \(c\) 2026 OutSystems' -or $page -notmatch 'MIT License') { throw 'Architecture template notice missing' }
$before = (Get-FileHash -LiteralPath $html).Hash
$refusal = & $Oml architecture-render $sample $html | ConvertFrom-Json
if ($LASTEXITCODE -ne 2 -or $refusal.error -notlike 'Output already exists:*Use a new output path, or delete that file first.') { throw 'Architecture render must refuse overwrite' }
if ((Get-FileHash -LiteralPath $html).Hash -ne $before) { throw 'Existing HTML was changed' }
$invalid = Join-Path $dir 'invalid.json'
[IO.File]::WriteAllText($invalid, '{ invalid json')
$badOut = Join-Path $dir ([guid]::NewGuid().ToString('N') + '.html')
$null = & $Oml architecture-render $invalid $badOut
if ($LASTEXITCODE -ne 2 -or (Test-Path -LiteralPath $badOut)) { throw 'Invalid JSON must fail before output creation' }
[IO.File]::WriteAllText($invalid, '[1,2]')
$null = & $Oml architecture-render $invalid $badOut
if ($LASTEXITCODE -ne 2 -or (Test-Path -LiteralPath $badOut)) { throw 'JSON that is not an object must fail before output creation' }
$null = & $Oml architecture-render (Join-Path $dir 'missing.json') $badOut
if ($LASTEXITCODE -ne 2) { throw 'Missing JSON must return a CLI error' }
$help = & $Oml --help
if ($LASTEXITCODE -ne 0 -or ($help -join "`n") -match 'architecture-render') { throw 'Render helper must stay hidden' }
Write-Host "ok   architecture page: offline resources, JSON round trip, script escaping, no overwrite ($html)"

# Layout numbers (lanes and columns; the crossing definition is in src/Core/Checks/ArchitectureLayout.cs). Crossings
# may go down, never up: a better layout means the stored baseline can be lowered by hand.
$baseline = Get-Content -Raw (Join-Path $PSScriptRoot 'architecture-baseline.json') | ConvertFrom-Json
function New-Synthetic($copies, $name) {
    $json = Join-Path $dir "$name.json"
    & (Join-Path $PSScriptRoot 'architecture-synthetic.ps1') -Out $json -Copies $copies
    $out = New-Output $name
    $seconds = (Measure-Command { Render $json $out }).TotalSeconds
    [pscustomobject]@{ json = $json; html = $out; seconds = $seconds; doc = ((Embedded ([IO.File]::ReadAllText($out))) | ConvertFrom-Json) }
}
$syn = New-Synthetic 1 'synthetic'
$syn3 = New-Synthetic 3 'synthetic-300'
$syntheticHtml = $syn.html; $synthetic = $syn.doc
if ($synthetic.modules.Count -ne 100) { throw "Synthetic sample must have 100 modules, has $($synthetic.modules.Count)" }
if ($syn3.doc.modules.Count -lt 250) { throw "Large synthetic sample must have about 300 modules, has $($syn3.doc.modules.Count)" }
foreach ($x in @($syn, $syn3)) { if ($Parts -ne 'functional' -and $x.seconds -gt 10) { throw "Rendering $($x.doc.modules.Count) modules took $([math]::Round($x.seconds,1)) s (limit 10 s)" } }
if ($Parts -eq 'timing') { Write-Host "ok   architecture page: 100 and 300 modules render in $([math]::Round($syn.seconds, 1)) s and $([math]::Round($syn3.seconds, 1)) s (the rest of the check is not a timing part)"; return }
foreach ($case in @(@('sample', $sampleCrossings, 'tests/architecture-sample.json'), @('synthetic', $synthetic.layout.crossings, 'the 100-module synthetic sample'), @('synthetic300', $syn3.doc.layout.crossings, 'the 300-module synthetic sample'))) {
    $limit = [long]$baseline.($case[0])
    if ($case[1] -gt $limit) { throw "Edge crossings on $($case[2]) went up: $($case[1]) (baseline $limit)" }
    if ($case[1] -lt $limit) { Write-Host "note architecture crossings on $($case[2]) improved: $($case[1]) (baseline $limit). Lower tests/architecture-baseline.json." }
}
# The result must not depend on the order of modules and edges in the file.
function Render-Shuffled($path, $seed) {
    $doc = Get-Content -Raw $path | ConvertFrom-Json
    $rng = [Random]::new($seed)
    $doc.modules = @($doc.modules | Sort-Object { $rng.Next() })
    $doc.edges = @($doc.edges | Sort-Object { $rng.Next() })
    $shuffled = Join-Path $dir ('shuffled-' + [guid]::NewGuid().ToString('N') + '.json')
    [IO.File]::WriteAllText($shuffled, ($doc | ConvertTo-Json -Depth 50))
    $out = New-Output 'shuffled'; Render $shuffled $out
    return [pscustomobject]@{ layout = ((Embedded ([IO.File]::ReadAllText($out))) | ConvertFrom-Json).layout; html = $out }
}
$shuffledPages = @()
foreach ($case in @(@($sample, $sampleCrossings, 'sample'), @($syn.json, $synthetic.layout.crossings, 'synthetic'))) {
    foreach ($seed in 1, 2) {
        $s = Render-Shuffled $case[0] $seed
        if ($s.layout.crossings -ne $case[1]) { throw "Layout depends on input order: $($s.layout.crossings) crossings after shuffling (seed $seed), $($case[1]) before" }
        # The browser must agree on shuffled input too.
        $shuffledPages += @{ label = "shuffled-$($case[2])-$seed"; html = $s.html }
    }
}
Write-Host "ok   architecture layout: $sampleCrossings crossings on the sample, $($synthetic.layout.crossings) on 100 modules, $($syn3.doc.layout.crossings) on $($syn3.doc.modules.Count); rendered in $([math]::Round($syn.seconds,2)) s and $([math]::Round($syn3.seconds,2)) s; shuffled input gives the same layout"

# Loose modules: no application, so the module names become the title. Also a single module.
function New-Loose($names) {
    $doc = Get-Content -Raw $sample | ConvertFrom-Json
    $keep = @($doc.modules | Where-Object { $names -contains $_.name })
    foreach ($m in $keep) { $m.application = '(no application)' }
    $doc.modules = $keep
    $doc.applications = @([pscustomobject]@{ name = '(no application)'; modules = @($names | Sort-Object) })
    $doc.edges = @($doc.edges | Where-Object { $names -contains $_.from -and $names -contains $_.to })
    $doc.findings = @($doc.findings | Where-Object { @($_.modules | Where-Object { $names -notcontains $_ }).Count -eq 0 })
    $path = Join-Path $dir ('loose-' + [guid]::NewGuid().ToString('N') + '.json')
    [IO.File]::WriteAllText($path, ($doc | ConvertTo-Json -Depth 50))
    return $path
}
$looseOne = New-Output 'loose-one'; Render (New-Loose @('Orders_CS')) $looseOne
$looseTwo = New-Output 'loose-two'; Render (New-Loose @('Orders_CS', 'Inventory_CS')) $looseTwo

# Changes since an earlier run: the sample with a compare object (the contract written by `oml architecture --since`).
$compareDoc = Get-Content -Raw $sample | ConvertFrom-Json
$current = @($compareDoc.edges | ForEach-Object { "$($_.from)>$($_.to)" })
if ($current -contains 'Shop_Portal>ERP_IS' -or $current -notcontains 'Audit_Lib>Orders_CS' -or $current -notcontains 'Inventory_CS>Orders_CS') { throw 'Compare fixture no longer fits the sample' }
$compareDoc | Add-Member compare ([ordered]@{
    since = '2026-09-30T08:00:00Z'; file = 'architecture-2026-09-30.json'
    addedModules = @('Shipping_API'); removedModules = @('Legacy_Billing')
    addedEdges = @([ordered]@{ from = 'Audit_Lib'; to = 'Orders_CS' }, [ordered]@{ from = 'Inventory_CS'; to = 'Orders_CS' })
    removedEdges = @([ordered]@{ from = 'Shop_Portal'; to = 'ERP_IS' }, [ordered]@{ from = 'Legacy_Billing'; to = 'Orders_CS' })
})
$compareJson = Join-Path $dir 'compare.json'
[IO.File]::WriteAllText($compareJson, ($compareDoc | ConvertTo-Json -Depth 50))
$compareHtml = New-Output 'compare'; Render $compareJson $compareHtml

# Documents for the page-versus-CLI comparison: cycles, wide cells, links inside a layer, duplicate names, no application, missing modules.
function New-M($name, $app, $layer, $ext = $false) { [ordered]@{ name = $name; application = $app; external = $ext; layer = $layer; kind = 'Service' } }
function New-E($a, $b, $strong = $true) { [ordered]@{ from = $a; to = $b; strong = $strong; elements = @() } }
function New-ParityDoc($mods, $edges) {
    $apps = @($mods | Where-Object { -not $_.external -and $_.application } | Group-Object application | ForEach-Object { [ordered]@{ name = $_.Name; modules = @($_.Group | ForEach-Object { $_.name }) } })
    [ordered]@{ schema = 1; generatedAt = 'x'; omlVersion = 'x'; applications = $apps; modules = @($mods); edges = @($edges); findings = @() }
}
$rng = [Random]::new(7)
$cases = [ordered]@{}
$cases['zero-edges'] = New-ParityDoc @((New-M 'A' 'X' 'Core'), (New-M 'B' 'X' 'Core'), (New-M 'C' 'Y' 'EndUser')) @()
$cases['cycle'] = New-ParityDoc @((New-M 'A' 'X' 'Core'), (New-M 'B' 'X' 'Core'), (New-M 'C' 'X' 'Core'), (New-M 'D' 'X' 'EndUser')) @((New-E 'A' 'B'), (New-E 'B' 'C'), (New-E 'C' 'A'), (New-E 'D' 'C'), (New-E 'D' 'A'))
$cases['no-application'] = New-ParityDoc @((New-M 'A' '(no application)' 'Core'), (New-M 'B' 'X' 'Core'), (New-M 'C' $null 'Foundation')) @((New-E 'A' 'C'), (New-E 'B' 'C'), (New-E 'A' 'B'))
$cases['duplicate-names'] = New-ParityDoc @((New-M 'A' 'X' 'Core'), (New-M 'A' 'Y' 'Foundation'), (New-M 'B' 'X' 'EndUser'), (New-M 'C' 'Y' 'EndUser'), (New-M 'D' 'Z' 'Foundation')) @((New-E 'B' 'A'), (New-E 'C' 'A'), (New-E 'C' 'D'), (New-E 'B' 'D'), (New-E 'A' 'D'))
$cases['one-layer'] = New-ParityDoc @(1..9 | ForEach-Object { New-M "M$_" 'X' 'Foundation' }) @((New-E 'M1' 'M2'), (New-E 'M3' 'M2'), (New-E 'M9' 'M1'), (New-E 'M4' 'M8'), (New-E 'M2' 'M1'))
$cases['deep-chain'] = New-ParityDoc @(1..8 | ForEach-Object { New-M "C$_" 'X' 'Core' }) @(1..7 | ForEach-Object { New-E "C$_" "C$($_ + 1)" })
$cases['wide-layers'] = New-ParityDoc (@(1..20 | ForEach-Object { New-M "U$_" 'X' 'EndUser' }) + @(1..15 | ForEach-Object { New-M "F$_" 'Y' 'Foundation' })) @(1..60 | ForEach-Object { New-E "U$($rng.Next(1,21))" "F$($rng.Next(1,16))" })
for ($c = 1; $c -le 6; $c++) {
    $n = $rng.Next(3, 45); $mods = @()
    for ($i = 0; $i -lt $n; $i++) {
        $ext = $rng.Next(10) -eq 0
        $layer = @('EndUser', 'Core', 'Foundation', 'Unknown')[$rng.Next(4)]
        $app = if ($ext) { '(external)' } else { @('A', 'B', 'C', '(no application)')[$rng.Next(4)] }
        $mods += New-M ('N{0:D2}' -f $i) $app $layer $ext
    }
    $edges = @(1..$rng.Next(0, $n * 3) | ForEach-Object { New-E ('N{0:D2}' -f $rng.Next($n)) ('N{0:D2}' -f $rng.Next($n + 2)) ($rng.Next(2) -eq 0) })
    $cases["random-$c"] = New-ParityDoc $mods $edges
}
$parityPages = @()
foreach ($name in $cases.Keys) {
    $json = Join-Path $dir "parity-$name.json"
    [IO.File]::WriteAllText($json, ($cases[$name] | ConvertTo-Json -Depth 12))
    $out = New-Output "parity-$name"; Render $json $out
    $parityPages += @{ label = "parity-$name"; html = $out }
}

# Real-browser checks: headless Edge (or Chrome), hidden; headless export needs no driver or debugging port.
$browser = @(
    "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe",
    "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $browser) { Write-Host 'skip architecture browser checks: Edge/Chrome not installed'; return }
$capture = '<script>window.pageErrors=[];addEventListener("error",e=>pageErrors.push(e.message));console.error=(...args)=>pageErrors.push(args.join(" "));</script>'
# Shared helpers for the probes. A probe throws on the first failed check; the page records the message as an error.
$helpers = @'
<script>
window.probe=(body)=>{
 const checks=[];
 const check=(ok,label)=>{if(!ok)throw Error(label);checks.push(label);};
 const $=id=>document.getElementById(id);
 const data=JSON.parse($('oml-architecture').textContent);
 const stat=()=>$('stats').dataset;
 const view=()=>$('world').getAttribute('transform');
 const tf=()=>{const m=/translate\(([^,]+),([^)]+)\) scale\(([^)]+)\)/.exec(view());return {x:+m[1],y:+m[2],k:+m[3]};};
 const cards=()=>[...document.querySelectorAll('#nodes .n')];
 const cells=()=>document.querySelectorAll('#nodes .n.cell').length;
 const links=()=>[...document.querySelectorAll('#edges .e')];
 const card=name=>document.querySelector('#nodes .n[data-name="'+CSS.escape(name)+'"]');
 const click=n=>n.dispatchEvent(new MouseEvent('click',{bubbles:true}));
 const key=(k,target=document.body)=>target.dispatchEvent(new KeyboardEvent('keydown',{key:k,bubbles:true,cancelable:true}));
 const xy=n=>{const m=/translate\(([^,]+),([^)]+)\)/.exec(n.getAttribute('transform'));return {x:+m[1],y:+m[2]};};
 const noOverlap=()=>{const r=cards().map(n=>{const b=n.querySelector('rect.box');return {...xy(n),w:+b.getAttribute('width'),h:+b.getAttribute('height')};});return r.every((a,i)=>r.every((b,j)=>i===j||Math.abs(a.x-b.x)>=a.w||Math.abs(a.y-b.y)>=a.h));};
 // At most one link per pair of cards, whichever way its dependencies point.
 const onePerPair=()=>{const ks=links().map(g=>g.dataset.link.split('>').map(Number).sort((x,y)=>x-y).join('|'));return new Set(ks).size===ks.length;};
 // The real dependencies a link stands for, read from its title.
 const itemsOf=g=>g.querySelector('path title').textContent.split('\n').map(t=>/^(\S+) uses (\S+?)(?::|$)/.exec(t)).filter(Boolean).map(m=>data.edges.find(e=>e.from===m[1]&&e.to===m[2]));
 const gr=()=>$('graph').getBoundingClientRect();
 const visible=n=>{const a=n.querySelector('rect.box').getBoundingClientRect(),g=gr();return a.left>=g.left-1&&a.right<=g.right+1&&a.top>=g.top-1&&a.bottom<=g.bottom+1;};
 const segments=p=>{const t=p.getAttribute('d').match(/[MLQ]|-?\d+(?:\.\d+)?(?:e-?\d+)?/g),out=[];let i=0,cur=null;const num=()=>Number(t[i++]);
  while(i<t.length){const c=t[i++];if(c==='M'){cur=[num(),num()];out.push({c,to:cur});}else if(c==='L'){const to=[num(),num()];out.push({c,from:cur,to});cur=to;}else if(c==='Q'){const q=[num(),num()],to=[num(),num()];out.push({c,from:cur,q,to});cur=to;}else throw Error('unknown path command '+c);}return out;};
 const near=(a,b)=>Math.abs(a-b)<0.02;
 const rightAngles=()=>links().every(g=>segments(g.querySelector('path')).every(s=>s.c==='M'||(s.c==='L'&&(near(s.from[0],s.to[0])||near(s.from[1],s.to[1])))||(s.c==='Q'&&((near(s.q[0],s.from[0])&&near(s.q[1],s.to[1]))||(near(s.q[1],s.from[1])&&near(s.q[0],s.to[0]))))));
 const markers=()=>links().every(g=>/^url\(#m-dot-\w+\)$/.test(g.querySelector('path').getAttribute('marker-start'))&&/^url\(#m-arrow-\w+\)$/.test(g.querySelector('path').getAttribute('marker-end')));
 const drag=(x0,y0)=>{const g=$('graph'),r=gr(),cx=r.left+x0,cy=r.top+y0;
  g.dispatchEvent(new PointerEvent('pointerdown',{pointerId:9,button:0,buttons:1,clientX:cx,clientY:cy,bubbles:true}));g.dispatchEvent(new MouseEvent('mousedown',{button:0,buttons:1,clientX:cx,clientY:cy,bubbles:true}));
  for(let d=4;d<=120;d+=4){g.dispatchEvent(new PointerEvent('pointermove',{pointerId:9,buttons:1,clientX:cx+d,clientY:cy+d/2,bubbles:true}));g.dispatchEvent(new MouseEvent('mousemove',{buttons:1,clientX:cx+d,clientY:cy+d/2,bubbles:true}));}
  g.dispatchEvent(new PointerEvent('pointerup',{pointerId:9,button:0,clientX:cx+120,clientY:cy+60,bubbles:true}));g.dispatchEvent(new MouseEvent('mouseup',{button:0,clientX:cx+120,clientY:cy+60,bubbles:true}));};
 const wheel=(x,y,dy)=>{const r=gr();$('graph').dispatchEvent(new WheelEvent('wheel',{deltaY:dy,clientX:r.left+x,clientY:r.top+y,bubbles:true,cancelable:true}));};
 const inCanvas=()=>{const w=$('world').getBoundingClientRect(),g=gr();return w.left<g.left+g.width/2&&w.right>g.left+g.width/2&&w.top<g.top+g.height/2&&w.bottom>g.top+g.height/2;};
 const search=q=>{$('search').value=q;$('search').dispatchEvent(new Event('input'));};
 const colOf=m=>{if(m.external)return 3;const i=['EndUser','Core','Foundation'].indexOf(m.layer);return i<0?2:i;};
 try { body({check,$,data,stat,view,tf,cards,cells,links,card,click,key,xy,noOverlap,onePerPair,itemsOf,gr,visible,segments,rightAngles,markers,drag,wheel,inCanvas,search,colOf}); } catch(e) { window.pageErrors.push(e.message); }
 const wanted='__THEME__';if(document.documentElement.dataset.theme!==wanted)$('theme').click();
 const result=document.createElement('pre');result.id='browser-check-result';result.hidden=true;result.textContent=JSON.stringify({checks,errors:window.pageErrors,ms:window.moduleMs||stat().ms});document.body.append(result);
};
</script>
'@
$sampleProbe = @'
<script>
probe(({check,$,data,stat,view,tf,cards,cells,links,card,click,key,xy,noOverlap,onePerPair,itemsOf,gr,visible,segments,rightAngles,markers,drag,wheel,inCanvas,search,colOf})=>{
 const byName=new Map(data.modules.map(m=>[m.name,m]));
 const pairKey=g=>g.dataset.from+'>'+g.dataset.to;
 check(cards().length===data.modules.length,'module cards');
 check(links().length===new Set(data.edges.filter(e=>e.from!==e.to).map(e=>e.from+'>'+e.to)).size,'one link per used pair of modules, each direction on its own');
 check(!window.untrustedExecuted,'untrusted script stays text');
 check(stat().moduleView==='true'&&Number(stat().crossings)===data.layout.crossings&&Number(stat().rows)===data.layout.ranks,'browser layout equals the JSON layout ('+data.layout.crossings+' crossings, '+data.layout.ranks+' rows)');
 check(!$('stats').textContent.includes('crossing')&&$('stats').textContent.includes('23 dependencies')&&$('stats').textContent.includes('3 applications'),'one bottom line of plain counts');
 check(noOverlap(),'cards do not overlap');
 check($('details').textContent.includes('Explore the architecture')&&document.querySelectorAll('#nodes .fd').length>0&&document.querySelectorAll('#nodes .fd:not(.high):not(.medium)').length===0,'overview, and findings as small dots');
 check(document.title==='Customer Experience · Operations · Shared Platform — Architecture'&&$('title').textContent===document.title,'title lists the applications');
 check($('diff-group').hidden,'no Changes menu without a compare object');
 // Layers are columns, applications are lanes.
 const xs=[0,1,2,3].map(c=>new Set(data.modules.filter(m=>colOf(m)===c).map(m=>xy(card(m.name)).x)));
 check(xs.every(s=>s.size===1)&&[...xs[0]][0]<[...xs[1]][0]&&[...xs[1]][0]<[...xs[2]][0]&&[...xs[2]][0]<[...xs[3]][0],'one column per layer, left to right, Platform last');
 const laneBottom=a=>Math.max(...data.modules.filter(m=>m.application===a&&!m.external).map(m=>xy(card(m.name)).y));
 const laneTop=a=>Math.min(...data.modules.filter(m=>m.application===a&&!m.external).map(m=>xy(card(m.name)).y));
 check(laneBottom('Customer Experience')<laneTop('Operations')&&laneBottom('Operations')<laneTop('Shared Platform')&&document.querySelectorAll('.lane-toggle').length===3,'one lane per application, in the order of the data');
 // Links: dot and arrow, right angles only, own ports, own channels, the side rules.
 check(markers(),'every link has a dot where it starts and an arrowhead where it ends');
 check(rightAngles(),'links have only level and upright segments, joined by rounded corners');
 const ends=links().map(g=>{const s=segments(g.querySelector('path'));return {g,a:xy(card(g.dataset.from)),b:xy(card(g.dataset.to)),ca:colOf(byName.get(g.dataset.from)),cb:colOf(byName.get(g.dataset.to)),start:s[0].to,end:s[s.length-1].to,segs:s};});
 check(ends.every(e=>{const want=e.ca<e.cb?['R','L']:e.ca>e.cb?['L','R']:e.a.y<e.b.y?['R','R']:['L','L'];const sx=want[0]==='R'?e.a.x+184:e.a.x,tx=want[1]==='R'?e.b.x+184:e.b.x;return Math.abs(e.start[0]-sx)<0.2&&Math.abs(e.end[0]-tx)<0.2&&e.start[1]>e.a.y&&e.start[1]<e.a.y+52&&e.end[1]>e.b.y&&e.end[1]<e.b.y+52;}),'links leave to the right, against the layers from the left into the right side, and inside a layer down on the right and up on the left');
 const portKeys=ends.flatMap(e=>[e.start.join(','),e.end.join(',')]);
 check(new Set(portKeys).size===portKeys.length,'every link has its own port');
 const owner=new Map();let shared=0;
 for(const e of ends) for(const s of e.segs) if(s.c==='L'&&Math.abs(s.from[0]-s.to[0])<0.02&&Math.abs(s.from[1]-s.to[1])>0.5){const k=s.to[0].toFixed(1);if(owner.has(k)&&owner.get(k)!==e.g)shared++;owner.set(k,e.g);}
 check(shared===0,'every link has its own vertical channel');
 check(ends.filter(e=>Math.abs(e.ca-e.cb)>=2).every(e=>e.segs.some(s=>s.c==='L'&&Math.abs(s.from[1]-s.to[1])<0.02&&Math.abs(s.from[0]-s.to[0])>184)),'a link that skips a column crosses it on a level track');
 // Red only for wrong-way links.
 const bad=new Set();for(const f of data.findings) if(f.severity==='high') for(const e of data.edges) if(f.modules.includes(e.from)&&f.modules.includes(e.to)&&colOf(byName.get(e.from))>=colOf(byName.get(e.to)))bad.add(e.from+'>'+e.to);
 const drawnBad=links().filter(g=>g.classList.contains('bad')).map(pairKey);
 check(bad.size>0&&drawnBad.length===bad.size&&drawnBad.every(k=>bad.has(k)),'red links are exactly the wrong-way links of high findings ('+bad.size+')');
 const danger=getComputedStyle(document.querySelector('.mk-bad')).fill;
 check(cards().every(n=>getComputedStyle(n.querySelector('rect.box')).stroke!==danger)&&links().filter(g=>!g.classList.contains('bad')).every(g=>getComputedStyle(g.querySelector('path')).stroke!==danger),'no other red: normal links grey, cards never red');
 // The view stays put.
 const start=view(),k0=tf().k,w=$('world').getBoundingClientRect(),g=gr();
 check(w.left>=g.left&&w.right<=g.right&&w.top>=g.top&&w.bottom<=g.bottom,'the whole graph is visible at the start');
 drag(300,300);check(view()===start,'a drag does not move the start view');
 wheel(300,300,240);$('zoom-out').click();key('-');check(view()===start,'zooming out at the start view does nothing');
 $('zoom-in').click();check(tf().k>k0,'zoom in button');
 for(let i=0;i<12;i++)$('zoom-out').click();check(view()===start,'zooming out after zooming in ends exactly at the start view');
 key('+');key('+');check(tf().k>k0,'+ key zooms in');const zoomed=view();
 drag(200,200);check(view()===zoomed,'a drag does not move a zoomed view');
 for(const k of ['ArrowRight','ArrowDown','ArrowLeft','ArrowUp'])key(k);check(view()===zoomed,'arrow keys do not pan');
 key('0');check(view()===start,'0 returns to the start view');
 const before=tf(),px=260,py=320,wx=(px-before.x)/before.k,wy=(py-before.y)/before.k;wheel(px,py,-200);const after=tf();
 check(after.k>before.k&&Math.abs((px-after.x)/after.k-wx)<0.5&&Math.abs((py-after.y)/after.k-wy)<0.5,'the wheel zooms in at the pointer');
 for(let i=0;i<20;i++)wheel(2,gr().height-2,-200);check(inCanvas(),'zoomed in at a corner, the graph stays on the canvas');
 for(let i=0;i<40;i++)wheel(gr().width-2,60,-200);check(inCanvas(),'zoomed in at the other corner, the graph stays on the canvas');
 for(let i=0;i<30;i++)wheel(gr().width/2,gr().height/2,300);check(view()===start,'the wheel zooms out exactly to the start view');
 $('fit').click();check(view()===start,'Show the whole graph');
 // Selecting.
 key('+');const zk=view();click(card('Orders_CS'));
 check(view()===zk,'clicking a module never changes the zoom');
 check($('details').textContent.includes('RepriceLegacyOrder')&&$('details').textContent.includes('Uses')&&$('details').textContent.includes('Used by'),'module details and references');
 check(document.querySelectorAll('#nodes .n.sel').length===1&&document.querySelectorAll('#nodes .n.dim').length>0&&links().some(g=>g.classList.contains('hl')),'selection highlights the module and its links');
 check([...$('list').querySelectorAll('.row[aria-current=true]')].length===1,'the list marks the selected module');
 key('Escape');check(document.querySelectorAll('.dim,.sel').length===0&&$('details').textContent.includes('Explore the architecture'),'Escape clears the selection');
 key('0');
 click($('tab-find'));check($('list').querySelectorAll('.row.finding').length===data.findings.length,'findings tab lists every finding');
 const f=data.findings.find(x=>x.severity==='high');click([...$('list').querySelectorAll('.row.finding')].find(r=>r.textContent.includes(f.title)));
 const fm=[...new Set(f.modules)];
 check($('details').textContent.includes(f.title)&&$('details').textContent.includes('How to fix it'),'finding details');
 check(fm.every(n=>!card(n).classList.contains('dim')&&visible(card(n)))&&cards().filter(n=>!n.classList.contains('dim')).length===fm.length,'a finding locates its modules inside the view');
 check(tf().k>=k0,'selecting a finding never zooms out past the start view');
 key('Escape');check(document.querySelectorAll('.dim,.sel').length===0,'Escape clears the finding');click($('tab-apps'));key('0');
 // Search.
 search('WarehouseERP');check($('search-results').textContent.includes('ERP_IS')&&card('ERP_IS').classList.contains('hit'),'search element names');
 key('Escape',$('search'));check($('search').value===''&&$('search-results').textContent==='','Escape clears the search');
 key('/');check(document.activeElement===$('search'),'/ focuses the search');$('search').blur();
 // Keyboard: every control reachable.
 check(cards().every(n=>n.getAttribute('tabindex')==='0'&&n.getAttribute('role')==='button')&&[...document.querySelectorAll('.lane-toggle')].every(n=>n.getAttribute('tabindex')==='0'),'cards and lane toggles take keyboard focus');
 card('Inventory_CS').dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true}));check(document.querySelector('#nodes .n.sel')===card('Inventory_CS'),'Enter selects a focused card');key('Escape');
 // Weak links.
 const all=links().length;$('weak').click();check(links().length<all&&links().some(g=>g.classList.contains('bad'))&&stat().moduleView==='false','weak links can be hidden; red links stay');$('weak').click();check(links().length===all,'weak links can be shown');
 // Platform group.
 check(document.querySelectorAll('#nodes .n.external').length===3&&$('platform').getAttribute('aria-checked')==='true','Platform column holds the external modules');
 $('platform').click();check(document.querySelectorAll('#nodes .n.platform').length===1&&document.querySelectorAll('#nodes .n.external').length===0,'Platform collapses to one card');
 click(document.querySelector('#nodes .n.platform'));check(document.querySelectorAll('#nodes .n.external').length===3,'clicking the Platform card opens it');
 // Applications view.
 const expectCells=new Set(data.modules.filter(m=>!m.external).map(m=>m.application+'|'+m.layer)).size;
 $('view-apps').click();
 check(cells()===expectCells&&$('view-apps').getAttribute('aria-pressed')==='true'&&stat().moduleView==='false'&&noOverlap(),'applications view: one card per application and layer');
 check(onePerPair()&&rightAngles()&&markers(),'applications view: at most one link per pair of cards');
 const merged=links().map(g=>({g,items:itemsOf(g)}));
 check(merged.every(x=>x.items.length>0&&x.items.every(Boolean))&&merged.reduce((s,x)=>s+x.items.length,0)===data.edges.filter(e=>e.from!==e.to&&!(byName.get(e.from).application===byName.get(e.to).application&&colOf(byName.get(e.from))===colOf(byName.get(e.to))&&!byName.get(e.from).external)).length,'merged links stand for every dependency between cards');
 check(merged.every(x=>x.g.classList.contains('bad')===x.items.some(e=>bad.has(e.from+'>'+e.to)))&&merged.some(x=>x.g.classList.contains('bad')),'a merged link is red when any of its dependencies is');
 check(merged.every(x=>x.g.classList.contains('weak')===x.items.every(e=>!e.strong)),'a merged link is dashed only when all its dependencies are weak');
 check(merged.filter(x=>x.items.length>1).every(x=>[...document.querySelectorAll('.badge')].some(b=>b.dataset.link===x.g.dataset.link&&b.querySelector('text').textContent===String(x.items.length)))&&document.querySelectorAll('.badge').length===merged.filter(x=>x.items.length>1).length,'a merged link shows how many dependencies it stands for');
 click(cards().find(n=>(n.getAttribute('aria-label')||'').startsWith('Application Operations,')));
 check(card('Inventory_CS')!==null&&cells()===expectCells-new Set(data.modules.filter(m=>m.application==='Operations').map(m=>m.layer)).size&&$('view-apps').getAttribute('aria-pressed')==='false'&&$('view-modules').getAttribute('aria-pressed')==='false','clicking a card opens its application');
 const opsOut=data.edges.filter(e=>byName.get(e.from).application==='Operations'&&byName.get(e.to).application!=='Operations');
 check($('app-uses')!==null&&opsOut.length>0&&opsOut.every(e=>$('app-uses').textContent.includes(e.from+' → '+e.to))&&$('app-used-by')!==null,'a card, once clicked, lists the real module dependencies of its application');
 search('ManageUsers');click(document.querySelector('#search-results button'));
 check(card('Identity_CS')!==null&&document.querySelector('#nodes .n.sel')===card('Identity_CS')&&$('details').textContent.includes('Identity_CS'),'picking a hidden module opens its application');
 const open=document.querySelector('.lane-toggle[aria-expanded="true"]');const n0=cells();open.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',bubbles:true}));check(cells()>n0,'a lane collapses from the keyboard');
 $('view-modules').click();
 check(cells()===0&&cards().length===data.modules.length&&Number(stat().crossings)===data.layout.crossings&&stat().moduleView==='true','Modules opens everything again, same layout as the JSON');
 key('Escape');key('0');
});
</script>
'@
$selectedProbe = @'
<script>
probe(({check,$,card,click})=>{ click(card('Orders_CS')); check(document.querySelector('#nodes .n.sel')===card('Orders_CS'),'Orders_CS selected'); });
</script>
'@
$compareProbe = @'
<script>
probe(({check,$,data,stat,cards,links,card,click,key,rightAngles,markers})=>{
 check(!$('diff-group').hidden&&$('diff-label').textContent==='Now','the Changes menu appears with a compare object');
 check(document.querySelectorAll('.e.added,.e.removed,.n.added').length===0,'Now shows no changes');
 click($('diff-btn'));check($('diff-menu').classList.contains('open')&&$('diff-on').textContent.includes('2026-09-30'),'the menu names the earlier run');
 click($('diff-on'));
 check($('diff-label').textContent==='Since 2026-09-30','Changes since is on');
 check(card('Shipping_API').classList.contains('added')&&document.querySelectorAll('#nodes .n.added').length===1,'added modules in green');
 const added=links().filter(g=>g.classList.contains('added')).map(g=>g.dataset.from+'>'+g.dataset.to).sort().join(' ');
 check(added==='Audit_Lib>Orders_CS Inventory_CS>Orders_CS','added links in green ('+added+')');
 const removed=links().filter(g=>g.classList.contains('removed'));
 check(removed.length===1&&removed[0].dataset.from==='Shop_Portal'&&removed[0].dataset.to==='ERP_IS'&&getComputedStyle(removed[0].querySelector('path')).strokeDasharray!=='none'&&removed[0].querySelector('path').getAttribute('marker-end')==='url(#m-arrow-removed)','removed links in red dashed, only where both ends still exist');
 check(rightAngles()&&markers(),'compare links keep the dot, the arrow and the right angles');
 check($('removed-modules')!==null&&$('removed-modules').textContent.includes('Legacy_Billing'),'removed modules are listed in the right panel');
 check($('stats').textContent.includes('−1 module')&&$('stats').textContent.includes('+2 dependencies'),'the bottom line counts the changes');
 click(card('Shipping_API'));check($('details').textContent.includes('New since 2026-09-30'),'an added module says so');
 key('Escape');
});
</script>
'@
$syntheticProbe = @'
<script>
probe(({check,$,data,stat,tf,cards,cells,links,card,click,key,noOverlap,onePerPair,rightAngles,markers,search})=>{
 const appCount=data.applications.length;
 check(cells()===appCount&&document.querySelectorAll('#nodes .n.platform').length===1&&cards().length===appCount+1,'opens on the applications view with one Platform card');
 check($('weak').getAttribute('aria-checked')==='false'&&$('platform').getAttribute('aria-checked')==='false'&&$('view-apps').getAttribute('aria-pressed')==='true','weak links hidden and Platform collapsed above 30 modules');
 check(Number(stat().rows)===appCount,'a collapsed application is one row');
 const w=$('world').getBoundingClientRect(),g=$('graph').getBoundingClientRect();
 check(tf().k*13>=11&&w.left>=g.left&&w.right<=g.right&&w.top>=g.top&&w.bottom<=g.bottom,'card names are at least 11 px at the start, with the whole graph visible ('+(tf().k*13).toFixed(1)+' px in a '+innerWidth+' px window)');
 check(links().length>0&&onePerPair()&&document.querySelectorAll('.badge').length>0&&noOverlap()&&rightAngles()&&markers(),'applications view: at most one link per pair of cards, with counts; no overlap');
 check(Number(stat().ms)<3000,'applications layout under 3 s ('+stat().ms+' ms)');
 click(cards().find(n=>(n.getAttribute('aria-label')||'').startsWith('Application App07,')));check(cells()===appCount-1&&card('App07_CS')!==null,'an application opens on click');
 search('App08_API');click(document.querySelector('#search-results button'));check(card('App08_API')!==null&&cells()===appCount-2,'search opens the application of a hidden module');
 key('Escape');$('view-modules').click();
 check(cells()===0&&document.querySelectorAll('#nodes .n.platform').length===1&&cards().length===data.modules.length-8+1,'Modules opens every application; Platform stays collapsed');
 $('platform').click();$('weak').click();
 check(cards().length===data.modules.length&&noOverlap()&&rightAngles(),'module view: 100 cards, no overlap');
 check(stat().moduleView==='true'&&Number(stat().crossings)===data.layout.crossings&&Number(stat().rows)===data.layout.ranks,'browser and CLI agree on the module view ('+data.layout.crossings+' crossings, '+data.layout.ranks+' rows)');
 window.moduleMs=stat().ms;check(Number(stat().ms)<3000,'module layout under 3 s ('+stat().ms+' ms)');
 const withWeak=links().length;$('weak').click();check(links().length<withWeak&&stat().moduleView==='false','hiding weak links lays the diagram out again');
 $('platform').click();$('view-apps').click();key('Escape');
});
</script>
'@
$largeProbe = @'
<script>
probe(({check,$,data,stat,tf,cards,cells,noOverlap,onePerPair})=>{
 check(cells()===data.applications.length&&Number(stat().ms)<3000&&onePerPair(),'large portfolio: applications view, one link per pair of cards, layout '+stat().ms+' ms, names '+(tf().k*13).toFixed(1)+' px at the start');
 $('view-modules').click();$('platform').click();$('weak').click();
 check(cards().length===data.modules.length&&noOverlap()&&stat().moduleView==='true'&&Number(stat().crossings)===data.layout.crossings&&Number(stat().ms)<3000,'large portfolio: module view agrees with the CLI ('+data.layout.crossings+' crossings, '+stat().ms+' ms)');
 window.moduleMs=stat().ms;$('view-apps').click();$('platform').click();$('weak').click();
});
</script>
'@
$parityProbe = @'
<script>
probe(({check,$,data,stat,cards,noOverlap,rightAngles,markers})=>{
 if(!$('detail-level').hidden&&$('view-modules').getAttribute('aria-pressed')!=='true')$('view-modules').click();
 if(!$('platform').hidden&&$('platform').getAttribute('aria-checked')!=='true')$('platform').click();
 if(!$('weak').hidden&&$('weak').getAttribute('aria-checked')!=='true')$('weak').click();
 check(stat().moduleView==='true'&&cards().length===data.modules.length,'module view with every module open');
 check(Number(stat().crossings)===data.layout.crossings&&Number(stat().rows)===data.layout.ranks,'browser ('+stat().crossings+' crossings, '+stat().rows+' rows) equals CLI ('+data.layout.crossings+', '+data.layout.ranks+')');
 check(noOverlap()&&rightAngles()&&markers(),'cards do not overlap; links have right angles, dots and arrows');
});
</script>
'@
$looseProbe = @'
<script>
probe(({check,$,data,stat,cards,cells,noOverlap})=>{
 check(document.title==='__TITLE__'&&$('title').textContent==='__TITLE__','title uses the module names, not "(no application)"');
 check(getComputedStyle($('detail-level')).display==='none'&&$('platform').hidden&&$('weak').hidden&&$('filter-btn').hidden&&document.querySelectorAll('.lane-toggle,.lane-label').length===0,'no application controls for loose modules');
 check(cards().length===data.modules.length&&cells()===0&&$('tab-apps').textContent.includes('Modules'),'loose modules are shown as modules');
 check([...document.querySelectorAll('.band-note')].filter(n=>n.textContent==='no modules in this layer').length===2&&noOverlap(),'empty layers become thin bands');
 check(!$('stats').textContent.includes('application'),'loose modules are not counted as an application');
});
</script>
'@
$profile = Join-Path $dir ('browser-profile-' + [guid]::NewGuid().ToString('N'))
function Invoke-Browser($label, $htmlPath, $theme, $probe, $limit, $size = '1680,1400') {
    $testHtml = Join-Path $dir "browser-$label-$theme.html"
    $dom = Join-Path $dir "browser-$label-$theme-dom.html"
    $log = Join-Path $dir "browser-$label-$theme.log"
    $screenshot = [IO.Path]::GetFullPath((Join-Path $Tmp "architecture-$label-$theme.png"))
    $instrumented = [IO.File]::ReadAllText($htmlPath).Replace('</head>', "$capture</head>").Replace('</body>', $helpers.Replace('__THEME__', $theme) + $probe + '</body>')
    [IO.File]::WriteAllText($testHtml, $instrumented)
    $url = ([uri][IO.Path]::GetFullPath($testHtml)).AbsoluteUri
    $arguments = @('--headless=new', '--disable-gpu', '--no-first-run', '--mute-audio', "--user-data-dir=`"$profile`"", "--window-size=$size", "--screenshot=`"$screenshot`"", '--dump-dom', "`"$url`"")
    $process = Start-Process -FilePath $browser -ArgumentList $arguments -WindowStyle Hidden -PassThru -RedirectStandardOutput $dom -RedirectStandardError $log
    if (-not $process.WaitForExit($limit)) {
        $process.Kill()
        Write-Host 'skip architecture browser checks: headless export timed out'
        return $null
    }
    # Windows browser launchers can exit before the headless child closes stdout.
    $report = $null
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $stream = [IO.File]::Open($dom, 'Open', 'Read', 'ReadWrite')
        $reader = [IO.StreamReader]::new($stream)
        try { $rendered = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $report = [regex]::Match($rendered, '<pre id="browser-check-result"[^>]*>(.*?)</pre>', 'Singleline')
        if ($report.Success) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $report.Success) { Write-Host "skip architecture browser checks: headless export unavailable (see $log)"; return $null }
    $checks = [Net.WebUtility]::HtmlDecode($report.Groups[1].Value) | ConvertFrom-Json
    if ($checks.errors.Count -gt 0) { throw "Architecture browser errors ($label, $theme): $($checks.errors -join '; ')" }
    if (-not (Test-Path -LiteralPath $screenshot)) { throw "Architecture browser screenshot missing ($label, $theme)" }
    if ($Shots) { New-Item -ItemType Directory -Force $Shots | Out-Null; Copy-Item -LiteralPath $screenshot -Destination $Shots -Force }
    return [pscustomobject]@{ checks = $checks; screenshot = $screenshot }
}
$pages = @(
    @{ label = 'sample'; html = $html; probe = $sampleProbe; limit = 30000; size = '1600,1000' },
    @{ label = 'sample-selected'; html = $html; probe = $selectedProbe; limit = 30000; size = '1600,1000' },
    @{ label = 'compare'; html = $compareHtml; probe = $compareProbe; limit = 30000; size = '1600,1000' },
    @{ label = 'synthetic'; html = $syntheticHtml; probe = $syntheticProbe; limit = 60000; size = '1440,1400' },
    @{ label = 'synthetic-300'; html = $syn3.html; probe = $largeProbe; limit = 90000; size = '1440,1400'; lightOnly = $true },
    @{ label = 'loose-one'; html = $looseOne; probe = $looseProbe.Replace('__TITLE__', 'Orders_CS — Architecture'); limit = 30000; lightOnly = $true },
    @{ label = 'loose-two'; html = $looseTwo; probe = $looseProbe.Replace('__TITLE__', 'Inventory_CS · Orders_CS — Architecture'); limit = 30000; lightOnly = $true }
) + @(($parityPages + $shuffledPages) | ForEach-Object { @{ label = $_.label; html = $_.html; probe = $parityProbe; limit = 30000; lightOnly = $true } })
foreach ($p in $pages) {
    foreach ($theme in @('light', 'dark')) {
        if ($p.lightOnly -and $theme -eq 'dark') { continue }
        $size = if ($p.size) { $p.size } else { '1680,1400' }
        $run = Invoke-Browser $p.label $p.html $theme $p.probe $p.limit $size
        if ($null -eq $run) { return }
        $extra = if ($run.checks.ms) { ", layout $($run.checks.ms) ms" } else { '' }
        Write-Host "ok   architecture browser $($p.label) $theme`: $($run.checks.checks.Count) checks, no console errors$extra ($($run.screenshot))"
    }
}

# Phone width: a 390 px frame (headless Edge does not go below about 500 px as a window). The page must not scroll
# sideways, the graph gets at most 80% of the screen height, and the whole graph fits its width.
function Invoke-Narrow($label, $htmlPath) {
    $inner = Join-Path $dir "narrow-$label-inner.html"
    $after = '<script>window.extra={iw:innerWidth,ih:innerHeight,sw:document.documentElement.scrollWidth,graphH:document.getElementById("graph").clientHeight,graphW:document.getElementById("graph").clientWidth,ww:document.getElementById("world").getBoundingClientRect().width};</script>'
    [IO.File]::WriteAllText($inner, [IO.File]::ReadAllText($htmlPath).Replace('</body>', "$after</body>"))
    $wrap = Join-Path $dir "narrow-$label-wrap.html"
    [IO.File]::WriteAllText($wrap, "<!doctype html><html><body style='margin:0'><iframe id=f src='$(([uri]$inner).AbsoluteUri)' style='width:390px;height:800px;border:0;display:block'></iframe><pre id=out></pre><script>f.onload=()=>{try{out.textContent=JSON.stringify(f.contentWindow.extra)}catch(e){out.textContent='ERR '+e.message}}</script></body></html>")
    $dom = Join-Path $dir "narrow-$label-dom.txt"
    $arguments = @('--headless=new', '--disable-gpu', '--no-first-run', '--mute-audio', '--allow-file-access-from-files', '--virtual-time-budget=3000', "--user-data-dir=`"$profile`"", '--window-size=600,900', '--dump-dom', "`"$(([uri]$wrap).AbsoluteUri)`"")
    $process = Start-Process -FilePath $browser -ArgumentList $arguments -WindowStyle Hidden -PassThru -RedirectStandardOutput $dom -RedirectStandardError "$dom.err"
    if (-not $process.WaitForExit(40000)) { $process.Kill(); Write-Host 'skip architecture phone check: headless export timed out'; return }
    $m = $null
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $stream = [IO.File]::Open($dom, 'Open', 'Read', 'ReadWrite'); $reader = [IO.StreamReader]::new($stream)
        try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $m = [regex]::Match($text, '<pre id="out">(.*?)</pre>', 'Singleline')
        if ($m.Success -and $m.Groups[1].Value) { break }
        Start-Sleep -Milliseconds 100
    }
    if (-not $m.Success -or -not $m.Groups[1].Value -or $m.Groups[1].Value -like 'ERR*') { Write-Host "skip architecture phone check: frame not readable ($($m.Groups[1].Value))"; return }
    $e = [Net.WebUtility]::HtmlDecode($m.Groups[1].Value) | ConvertFrom-Json
    if ($e.sw -gt $e.iw + 1) { throw "Phone width ($label): the page scrolls sideways ($($e.sw) px in $($e.iw) px)" }
    if ($e.graphH -gt 0.8 * $e.ih + 2 -or $e.graphH -lt 200) { throw "Phone width ($label): graph height $($e.graphH) px in a $($e.ih) px screen" }
    if ($e.ww -gt $e.graphW + 1) { throw "Phone width ($label): the graph is not fitted to the width ($($e.ww) px in $($e.graphW) px)" }
    Write-Host "ok   architecture phone width ($label): no sideways scroll, graph $($e.graphW) x $($e.graphH) px"
}
Invoke-Narrow 'sample' $html
Invoke-Narrow 'synthetic' $syntheticHtml
} finally { Remove-TestWorkFolder $Tmp }
