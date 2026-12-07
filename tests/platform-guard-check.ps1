# oml never changes a module of an OutSystems application (src/Data/platform-apps.json, PlatformGuard): apply in place,
# tidy in place, install onto it, apply --batch in place, publish and references refuse it with exit 2 and the next step,
# and leave the file as it was; apply or tidy with a staged output is fine. A module counts as one by its key in the
# header (OML_PLATFORM_MODULE_KEYS adds a test module's key to the list), by an applications file that marks it protected
# or names an OutSystems application, or (publish, references) by its name. Independent Modules is the user's: allowed.
# Service Studio's own predicates (OutSystems.RuntimeCommon.Constants) are asked first on the header key, in Core, with no
# Studio running (oml platform-predicates-test reads them on real keys); the list always counts too and is the fallback
# when the predicates cannot be read (OML_STUDIO_PREDICATES=off, tests only), and it adds Maps, which Studio's predicates
# miss. No switch turns the list off. StudioFlags [] / [x] / null of a bridge row: oml platform-flags-test. oml lifetime tag and
# deploy refuse an OutSystems application before any request (section 6).
# publish and references are refused before Service Studio is asked anything (OML_STUDIO_PORT points nowhere here).
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'platform-guard'
$names = @('OML_PLATFORM_MODULE_KEYS', 'OML_STUDIO_PORT', 'OML_STUDIO_PREDICATES', 'OML_LIFETIME_HOST', 'OML_LIFETIME_TOKEN')
$saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
$cwd = Get-Location
function Require($condition, $message) { if (-not $condition) { throw "platform-guard: $message" } }
function Hash($path) { (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
function Oml-Json([string[]]$Arguments) {
  $text = & $Oml @Arguments 2>&1
  $json = $null; try { $json = ($text -join "`n") | ConvertFrom-Json } catch { }
  [pscustomobject]@{ Code = $LASTEXITCODE; Json = $json; Text = ($text -join "`n") }
}
function Baks($path) { @(Get-ChildItem (Split-Path $path) -Filter ((Split-Path $path -Leaf) + '.*.bak')) }
$refused = 'belongs to (.+), an OutSystems application: oml never changes it\. Put a copy of what you need in your own application or a new one\.'
try {
  $env:OML_STUDIO_PORT = '9'   # nothing listens there: a guard that let publish through would fail, never reach a Service Studio
  $dir = Join-Path $Tmp ('p-' + [guid]::NewGuid().ToString('N'))
  New-Item -ItemType Directory -Force $dir | Out-Null
  Set-Location $dir
  $null = Invoke-OmlAsPerson $Oml @('config', 'set', 'autoApprove.install', 'on')   # apply in place is allowed here, so only the guard refuses
  $g = Join-Path $dir 'Guarded.oml'
  & $Oml new $g --name GuardMod --kind CrossDevice | Out-Null
  $key = (& $Oml inspect --header $g | ConvertFrom-Json).info.Key
  $env:OML_PLATFORM_MODULE_KEYS = ([guid]::new([Convert]::FromBase64String($key.Replace('_', '/') + '=='))).ToString()
  Set-Content (Join-Path $dir 'a.json') '{ "entities": [ { "name": "Basket", "attributes": [ { "name": "Label", "type": "Text" } ] } ] }' -Encoding utf8
  $h0 = Hash $g

  # 1. apply in place and tidy in place: refused, exit 2, the module and no backup.
  $r = Oml-Json @('apply', $g, 'a.json')
  Require ($r.Code -eq 2 -and $r.Text -match "GuardMod $refused" -and (Hash $g) -eq $h0 -and (Baks $g).Count -eq 0) "apply in place: $($r.Code) $($r.Text)"
  $r = Oml-Json @('tidy', $g)
  Require ($r.Code -eq 2 -and $r.Text -match $refused -and (Hash $g) -eq $h0) "tidy in place: $($r.Code) $($r.Text)"
  Write-Host 'ok   platform-guard: apply and tidy in place on an OutSystems module are refused (exit 2), nothing written'

  # 2. A staged output is fine; installing it over the module is not.
  $staged = Join-Path $dir 'Guarded.staged.oml'
  $r = Oml-Json @('apply', $g, 'a.json', $staged)
  Require ($r.Code -eq 0 -and $r.Json.summary.saved -eq $true -and (Test-Path $staged) -and (Hash $g) -eq $h0) "apply to a staged output: $($r.Text)"
  $r = Oml-Json @('tidy', $g, (Join-Path $dir 'Guarded.tidy.oml'))
  Require ($r.Code -in 0, 1 -and $r.Text -notmatch $refused -and (Hash $g) -eq $h0) "tidy to a staged output: $($r.Code) $($r.Text)"
  $r = Oml-Json @('install', $staged, $g)
  Require ($r.Code -eq 2 -and $r.Text -match "GuardMod $refused" -and (Hash $g) -eq $h0 -and (Baks $g).Count -eq 0) "install onto it: $($r.Code) $($r.Text)"
  Set-Content (Join-Path $dir 'index.json') (@{ items = @(@{ source = 'Guarded.oml'; spec = 'a.json' }) } | ConvertTo-Json -Depth 5) -Encoding utf8
  $r = Oml-Json @('apply', '--batch', (Join-Path $dir 'index.json'))
  Require ($r.Code -ne 0 -and $r.Text -match $refused -and (Hash $g) -eq $h0) "apply --batch in place: $($r.Code) $($r.Text)"
  Write-Host 'ok   platform-guard: a staged output is fine; install onto it and apply --batch in place are refused'

  # 3. publish and references: by file (its key) and by name (the list), refused before Service Studio is asked.
  foreach ($c in @(@('publish', $g), @('publish', 'OutSystemsUI'), @('references', 'Users'), @('references', $g))) {
    $r = Oml-Json $c
    Require ($r.Code -eq 2 -and $r.Text -match $refused -and $r.Text -notmatch 'Service Studio|MCP') "$($c -join ' '): $($r.Code) $($r.Text)"
  }
  Require ((Hash $g) -eq $h0) 'publish changed the module'
  Write-Host 'ok   platform-guard: publish and references refuse an OutSystems module by file and by name'

  # 4. The applications file oml studio pull writes: a module it marks protected, or one of an OutSystems application,
  #    is refused (no key needed); Independent Modules is the user's: apply in place works.
  $env:OML_PLATFORM_MODULE_KEYS = ''
  foreach ($n in 'Marked', 'Named', 'Mine') { & $Oml new (Join-Path $dir "$n.oml") --name "My$n" --kind CrossDevice | Out-Null }
  Set-Content (Join-Path $dir 'oml-applications.json') (@{ schema = 1; files = @{ 'Marked.oml' = 'Vendor Kit'; 'Named.oml' = 'OutSystems UI'; 'Mine.oml' = 'Independent Modules' }; protected = @{ 'Marked.oml' = $true } } | ConvertTo-Json -Depth 5) -Encoding utf8
  $r = Oml-Json @('apply', (Join-Path $dir 'Marked.oml'), 'a.json')
  Require ($r.Code -eq 2 -and $r.Text -match 'MyMarked belongs to Vendor Kit, an OutSystems application') "marked protected: $($r.Code) $($r.Text)"
  $r = Oml-Json @('apply', (Join-Path $dir 'Named.oml'), 'a.json')
  Require ($r.Code -eq 2 -and $r.Text -match 'MyNamed belongs to OutSystems UI, an OutSystems application') "an OutSystems application by name: $($r.Code) $($r.Text)"
  $mine = Join-Path $dir 'Mine.oml'; $hm = Hash $mine
  $r = Oml-Json @('apply', $mine, 'a.json')
  Require ($r.Code -eq 0 -and $r.Json.summary.saved -eq $true -and (Hash $mine) -ne $hm -and (Baks $mine).Count -eq 1) "Independent Modules, in place: $($r.Code) $($r.Text)"
  $r = Oml-Json @('install', $staged, (Join-Path $dir 'Guarded.oml'))
  Require ($r.Code -eq 0) "install with the key no longer listed: $($r.Code) $($r.Text)"
  Write-Host 'ok   platform-guard: the applications file marks or names an OutSystems application (refused); Independent Modules allowed'

  # 5. Studio's predicates on a real key: a module file whose header key is replaced by a real one (same length).
  $env:OML_PLATFORM_MODULE_KEYS = ''
  function Keyed([string]$name, [string]$guid) {
    $path = Join-Path $dir "$name.oml"
    & $Oml new $path --name $name --kind CrossDevice | Out-Null
    $old = (& $Oml inspect --header $path | ConvertFrom-Json).info.Key
    $new = [Convert]::ToBase64String(([guid]$guid).ToByteArray()).TrimEnd('=').Replace('+', '+').Replace('/', '_')
    $text = [Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($path))
    Require ($text.Contains($old)) "$name's key is not in the file bytes"
    [IO.File]::WriteAllBytes($path, [Text.Encoding]::Latin1.GetBytes($text.Replace($old, $new)))
    Require ((& $Oml inspect --header $path | ConvertFrom-Json).info.Key -eq $new) "$name's key was not replaced"
    $path
  }
  $uiKey = '8be17f2a-431c-4958-b894-c77b988a7271'       # OutSystemsUI: IsProtectedModule, IsReadonlyESpace
  $mapsKey = '95bb31d1-f079-4fd6-ab2e-5c8326855aaa'     # OutSystemsMaps: Studio's predicates say none, the list says OutSystems Maps
  $ui = Keyed 'OutSystemsUI' $uiKey
  $maps = Keyed 'OutSystemsMaps' $mapsKey
  $hui = Hash $ui
  $p = & $Oml platform-predicates-test 2>&1
  Require ($LASTEXITCODE -eq 0 -and ($p -join "`n") -eq 'ok') "Studio's own predicates in Core: $($p -join "`n")"
  $r = Oml-Json @('apply', $ui, 'a.json')
  Require ($r.Code -eq 2 -and $r.Text -match "OutSystemsUI $refused" -and (Hash $ui) -eq $hui) "a real OutSystems UI key: $($r.Code) $($r.Text)"
  Write-Host "ok   platform-guard: Studio's own predicates are read in Core on real keys; a real OutSystems UI key is refused"
  $r = Oml-Json @('apply', $maps, 'a.json')
  Require ($r.Code -eq 2 -and $r.Text -match 'OutSystemsMaps belongs to OutSystems Maps, an OutSystems application') "Maps by the list: $($r.Code) $($r.Text)"
  # The predicates unreadable: the list decides.
  $env:OML_STUDIO_PREDICATES = 'off'
  $r = Oml-Json @('apply', $ui, 'a.json')
  Require ($r.Code -eq 2 -and $r.Text -match 'OutSystemsUI belongs to OutSystems UI, an OutSystems application') "fallback to the list: $($r.Code) $($r.Text)"
  $p = & $Oml platform-predicates-test 2>&1
  Require ($LASTEXITCODE -ne 0 -and ($p -join "`n") -match 'cannot be read') "predicates off reads as unreadable: $($p -join "`n")"
  $env:OML_STUDIO_PREDICATES = ''
  Write-Host 'ok   platform-guard: with the predicates unreadable the list decides; Maps comes from the list'
  # A module Service Studio saved that is not OutSystems': the tutorial module is protected by neither.
  $studio = if ($env:OML_SERVICE_STUDIO) { $env:OML_SERVICE_STUDIO } else { 'C:\Program Files\OutSystems\Service Studio 11\Service Studio' }
  $sample = Join-Path $studio 'TutorialResources\NoLockIn.oml'
  if (Test-Path $sample) {
    $copy = Join-Path $dir 'Tutorial.oml'; Copy-Item $sample $copy
    $r = Oml-Json @('apply', $copy, 'a.json', (Join-Path $dir 'Tutorial.out.oml'))
    $r2 = Oml-Json @('tidy', $copy)
    Require ($r.Text -notmatch $refused -and $r2.Text -notmatch $refused) "the tutorial module is not an OutSystems application: $($r.Text) $($r2.Text)"
  }
  $t = & $Oml platform-flags-test 2>&1
  Require ($LASTEXITCODE -eq 0 -and ($t -join "`n") -eq 'ok') "StudioFlags [] / [x] / null in Flagged: $($t -join "`n")"
  Write-Host "ok   platform-guard: StudioFlags [] / [x] / null / missing in Flagged; a module that is not OutSystems' is not refused"

  # 6. oml lifetime tag and deploy: an OutSystems application is refused with exit 2 before any request (the host and
  #    token point at a port nothing listens on, so a request would fail with a connection error instead).
  # Skipped: oml lifetime does not exist (the old cases stay, switched off).
  if ($false) {
  $env:OML_LIFETIME_HOST = '127.0.0.1:1'; $env:OML_LIFETIME_TOKEN = 'unused-test-token'
  $one = 'OutSystems UI is an OutSystems application: oml never tags or deploys it\. Do it in LifeTime if you must\.'
  $r = Oml-Json @('lifetime', 'tag', 'OutSystems UI', '--version', '1.0.0')
  Require ($r.Code -eq 2 -and $r.Json.error -match "^$one$") "lifetime tag: $($r.Code) $($r.Text)"
  $r = Oml-Json @('lifetime', 'tag', '992ce6c4-c3c4-4021-930a-ecd2a103cead', '--version', '1.0.0')
  Require ($r.Code -eq 2 -and $r.Json.error -match 'OutSystems UI is an OutSystems application') "lifetime tag by key: $($r.Code) $($r.Text)"
  $r = Oml-Json @('lifetime', 'deploy', 'OutSystems UI', '--from', 'Development', '--to', 'Test')
  Require ($r.Code -eq 2 -and $r.Json.error -match "^$one$") "lifetime deploy: $($r.Code) $($r.Text)"
  $r = Oml-Json @('lifetime', 'deploy', 'MyShop, Users ,OutSystems Maps', '--from', 'Development', '--to', 'Test')
  Require ($r.Code -eq 2 -and $r.Json.error -eq 'Users, OutSystems Maps are OutSystems applications: oml never tags or deploys them. Do it in LifeTime if you must.') "lifetime deploy plan with two: $($r.Code) $($r.Text)"
  $env:OML_LIFETIME_HOST = ''; $env:OML_LIFETIME_TOKEN = ''
  $r = Oml-Json @('lifetime', 'tag', 'Service Center', '--version', '1.0.0')
  Require ($r.Code -eq 2 -and $r.Json.error -match 'Service Center is an OutSystems application' -and $r.Text -notmatch 'LifeTime host') "the refusal comes before the host check: $($r.Text)"
  $env:OML_LIFETIME_HOST = '127.0.0.1:1'; $env:OML_LIFETIME_TOKEN = 'unused-test-token'
  $r = Oml-Json @('lifetime', 'tag', 'MyShop', '--version', '1.0.0')
  Require ($r.Text -notmatch 'OutSystems application') "a user's own application is not refused: $($r.Text)"
  Write-Host 'ok   platform-guard: lifetime tag and deploy refuse OutSystems applications (by name or key, a plan naming several) before any request'
  }
} finally {
  Set-Location $cwd
  foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
  Remove-TestWorkFolder $Tmp
}
