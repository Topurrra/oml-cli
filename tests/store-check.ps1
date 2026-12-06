# The read store (src/Core/ReadStore.cs): describe and find --text answered from a module's store are the live answers byte
# for byte (find's `ms`, a time, aside); a live read writes the store (describe: the answers it printed; find: the whole
# module), the next read is served from it (a store changed on purpose shows in the answer); a changed module file, a
# damaged store, OML_STORE=live and an option the store does not hold are read live; `oml store build` + `oml store verify`
# find every element's describe answer and find --text from the store equal to live reading.
param([string]$Oml, [string]$Tmp, [string]$Module)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
Require-TestFile $Module 'module for store-check'
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'store'
$savedStore = $env:OML_STORE
try {
function Fail($m) { throw "store: $m" }
function Run([string[]]$a) {
  $out = & $Oml @a 2>$null
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = ($out | ForEach-Object { "$_" }) -join "`n" }
}
function NoMs([string]$json) { $json -replace '"ms":\s*\d+', '"ms":0' }
function Live([string[]]$a) { $env:OML_STORE = 'live'; try { Run $a } finally { $env:OML_STORE = $store } }
function Cut([string]$s) { $s.Substring(0, [math]::Min(600, $s.Length)) }
function Same([string[]]$a, [string]$what) {
  $live = Live $a
  $first = Run $a    # live (or from the store), and the store written
  $second = Run $a   # from the store when it holds the answer
  foreach ($r in $first, $second) {
    if ($r.Exit -ne $live.Exit) { Fail "$what exit $($r.Exit), live $($live.Exit): $(Cut $r.Text)" }
    if ((NoMs $r.Text) -cne (NoMs $live.Text)) { Fail "$what differs from live:`n live:  $(Cut $live.Text)`n store: $(Cut $r.Text)" }
  }
}
function Status([string]$file) {
  $all = (Run @('store', 'status', $file)).Text | ConvertFrom-Json
  $one = $all.modules[0]
  $one | Add-Member storeFiles $all.storeFiles; $one | Add-Member storeBytes $all.storeBytes
  $one
}

$store = Join-Path $Tmp 'store'
$env:OML_STORE = $store
$work = Join-Path $Tmp 'mods'; New-Item -ItemType Directory -Force $work | Out-Null
$b = Join-Path $work 'StoreB.oml'
$r = Run @('new', $b, '--kind', 'CrossDevice', '--name', 'StoreB'); if ($r.Exit -ne 0) { Fail "new: $($r.Text)" }
# A module with actions, a screen, entities and structures: the logic fixture applied to a copy of the given module.
$blank = Join-Path $Tmp 'store-blank.oml'; Copy-Item $Module $blank
$fixture = Join-Path $Tmp 'StoreA.oml'
$r = Run @('apply', $blank, (Join-Path $PSScriptRoot 'logic.json'), $fixture); if ($r.Exit -ne 0) { Fail "apply logic.json: $($r.Text)" }
$a = Join-Path $work 'StoreA.oml'; Copy-Item $fixture $a

# Names to describe: the module's own elements as inspect lists them.
$inspect = (Run @('inspect', $a, '--own')).Text | ConvertFrom-Json
$names = @()
foreach ($key in 'serverActions', 'clientActions', 'entities', 'structures', 'screens') {
  $list = if ($inspect.$key) { $inspect.$key } elseif ($inspect.content.$key) { $inspect.content.$key } else { @() }
  $names += @($list | ForEach-Object { $_.path ?? $_.name } | Select-Object -First 1)
}
$names = @($names | Where-Object { $_ })
if ($names.Count -lt 3) { Fail "too few elements to describe: $($names -join ', ')" }

# 1. No store yet. Each answer equals live: the first read live (it writes the store), the second from the store.
$s = Status $a
if ($s.describe -or $s.find) { Fail 'a store before any read' }
Same @('describe', $a, $names[0]) "describe $($names[0])"
if (-not (Status $a).describe) { Fail 'no describe store after a live describe' }
foreach ($n in $names) { Same @('describe', $a, $n) "describe $n" }
Same (@('describe', $a) + $names) 'describe of several names'
Same @('describe', $a, $names[0], '--depth', '1') 'describe --depth 1'
Same @('describe', $a, $names[0], '--pretty') 'describe --pretty (keeps the empty values)'
Same @('describe', $a, $names[0], '--human') 'describe --human'
Same @('describe', $a, 'NoSuchElementAnywhere') 'describe of a missing name (live)'
Same @('describe', $a, $names[0], 'NoSuchElementAnywhere') 'describe of a good and a missing name (live)'
Same @('describe', $a, $names[0], '--depth', '0') 'describe --depth 0 (live)'
Same @('find', $a, '--text', 'get') 'find --text (one module)'
if (-not (Status $a).find) { Fail 'no find store after a live find --text' }
Same @('find', $a, '--text', 'name list', '--top', '9') 'find --text --top 9'
Same @('find', $a, '--text', 'get', '--pretty') 'find --text --pretty'
Same @('find', '--in', $work, '--text', 'get') 'find --text --in (two modules)'
Same @('find', $a, $b, '--text', 'user') 'find --text over two modules named'
Write-Host 'ok   store: describe and find --text from the store equal live reading, byte for byte'

# 2. Served from the store: a stored answer changed on purpose (same length) shows in the answer.
$file = (Status $a).describeStore
$bytes = [IO.File]::ReadAllBytes($file)
$text = [Text.Encoding]::UTF8.GetString($bytes)
$moduleName = $inspect.name
$marker = '"element":"' + $moduleName + '.'
$at = $text.LastIndexOf($marker)
if ($at -lt 0) { Fail "no stored describe answer names $moduleName" }
$poison = '"element":"' + ('Z' * $moduleName.Length) + '.'
[IO.File]::WriteAllBytes($file, [Text.Encoding]::UTF8.GetBytes($text.Substring(0, $at) + $poison + $text.Substring($at + $marker.Length)))
$served = $false
foreach ($n in $names) { if ((Run @('describe', $a, $n)).Text.Contains($poison)) { $served = $true } }
if (-not $served) { Fail 'describe was not served from the store' }
[IO.File]::WriteAllBytes($file, $bytes)
Write-Host 'ok   store: describe is served from the store'

# 3. Every element: oml store build writes all describe answers and find --text; verify compares them with live reading.
$r = Run @('store', 'build', $a, $b); if ($r.Exit -ne 0) { Fail "store build: $(Cut $r.Text)" }
$v = Run @('store', 'verify', $a, $b, '--text', 'get', '--text', 'name', '--text', 'order')
$verdict = $v.Text | ConvertFrom-Json
if ($v.Exit -ne 0 -or -not $verdict.identical) { Fail "store verify: $($v.Text.Substring(0, [math]::Min(3000, $v.Text.Length)))" }
$count = ($verdict.modules | ForEach-Object { $_.aliases } | Measure-Object -Sum).Sum
if ($count -lt 20) { Fail "store verify compared only $count describe answers" }
Write-Host "ok   store: store verify finds all $count stored describe answers and find --text equal to live reading"

# 4. A changed module file (an entity added, as apply writes it) is read live (the new answers) and its store written again.
$probe = Join-Path $Tmp 'probe.json'
Set-Content $probe '{"entities":[{"name":"StoreProbe","attributes":[{"name":"Note","type":"Text","length":50}]}]}'
$changed = Join-Path $Tmp 'StoreA2.oml'
$r = Run @('apply', $fixture, $probe, $changed); if ($r.Exit -ne 0) { Fail "apply probe: $($r.Text)" }
Copy-Item $changed $a -Force
$s = Status $a
if ($s.describe -or $s.find) { Fail 'the store of a changed file is fresh' }
Same @('describe', $a, 'StoreProbe') 'describe of the new entity after the file changed'
Same @('describe', $a, $names[0]) 'describe after the file changed'
Same @('find', $a, '--text', 'probe note') 'find --text after the file changed'
$s = Status $a
if (-not $s.describe -or -not $s.find) { Fail 'no fresh store after reading the changed file' }
# Same bytes, new write time: stale by the stamp, read live, written again.
(Get-Item $a).LastWriteTimeUtc = [DateTime]::UtcNow.AddMinutes(-5)
if ((Status $a).describe) { Fail 'the store is fresh after the write time changed' }
Same @('describe', $a, 'StoreProbe') 'describe after the write time changed'
if (-not (Status $a).describe) { Fail 'no describe store after the write time changed' }
Write-Host 'ok   store: a changed module file is read live and its store written again'

# 5. A damaged store: read live, then written again.
Copy-Item $fixture $a -Force
Same @('describe', $a, $names[0]) 'describe after the module came back'
Same @('find', $a, '--text', 'get') 'find --text after the module came back'
$s = Status $a
[IO.File]::WriteAllText($s.describeStore, 'OMLSTORE' + "`n" + 'garbage')
if ((Status $a).describe) { Fail 'a damaged store is fresh' }
Same @('describe', $a, $names[1]) 'describe with a damaged store'
if (-not (Status $a).describe) { Fail 'the damaged store was not written again' }
foreach ($part in $s.describeStore, $s.findStore) {
  $len = (Get-Item $part).Length
  $fs = [IO.File]::Open($part, 'Open', 'ReadWrite'); $fs.SetLength([math]::Floor($len / 2)); $fs.Close()   # cut in half
}
Same @('describe', $a, $names[1]) 'describe with a store cut in half'
Same @('find', $a, '--text', 'get') 'find --text with a store cut in half'
Write-Host 'ok   store: a damaged store is read live and written again'

# 6. OML_STORE=live writes and reads no store.
$c = Join-Path $work 'StoreC.oml'; Copy-Item $fixture $c
$env:OML_STORE = 'live'
$r = Run @('describe', $c, $names[0]); if ($r.Exit -ne 0) { Fail "describe live: $($r.Text)" }
$r = Run @('find', $c, '--text', 'get'); if ($r.Exit -ne 0) { Fail "find live: $($r.Text)" }
$env:OML_STORE = $store
$s = Status $c
if ($s.describe -or $s.find -or (Test-Path -LiteralPath $s.describeStore) -or (Test-Path -LiteralPath $s.findStore)) { Fail 'OML_STORE=live wrote a store' }
Write-Host 'ok   store: OML_STORE=live reads and writes no store'

# 7. The size cap: over it, writing a store removes the oldest files first, never the one just written.
$capped = Join-Path $Tmp 'capped'; New-Item -ItemType Directory -Force $capped | Out-Null
$env:OML_STORE = $capped
$fillers = foreach ($i in 1..3) {
  $f = Join-Path $capped "filler$i.oms"; [IO.File]::WriteAllBytes($f, [byte[]]::new(40KB))
  (Get-Item $f).LastWriteTimeUtc = [DateTime]::UtcNow.AddHours(-10 + $i); $f   # filler1 oldest
}
$env:OML_STORE_MAX_KB = '100'
try {
  $r = Run @('describe', $c, $names[0]); if ($r.Exit -ne 0) { Fail "describe under the cap: $($r.Text)" }
  $s = Status $c
  if (-not $s.describe) { Fail 'the store just written was removed by the size cap' }
  if (Test-Path -LiteralPath $fillers[0]) { Fail 'the oldest store file stayed over the size cap' }
  if (-not (Test-Path -LiteralPath $fillers[2])) { Fail 'the newest filler left although the oldest was enough' }
  if ($s.storeBytes -gt 100KB) { Fail "the store is $($s.storeBytes) bytes over a 100 KB cap" }
  # A cap smaller than the new file alone: everything older leaves, the new file stays.
  $env:OML_STORE_MAX_KB = '1'
  $r = Run @('find', $c, '--text', 'get'); if ($r.Exit -ne 0) { Fail "find under a tiny cap: $($r.Text)" }
  $s = Status $c
  if (-not $s.find -or $s.storeFiles -ne 1) { Fail "under a 1 KB cap the new find store alone should stay: $($s | ConvertTo-Json -Compress)" }
} finally { Remove-Item Env:OML_STORE_MAX_KB -ErrorAction SilentlyContinue; $env:OML_STORE = $store }
Write-Host 'ok   store: the size cap removes the oldest files first and keeps the one just written'

} finally { $env:OML_STORE = $savedStore; Remove-TestWorkFolder $Tmp }
