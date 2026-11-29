# oml never changes a module of an OutSystems application (src/Data/platform-apps.json, PlatformGuard): apply in place,
# tidy in place, install onto it, apply --batch in place, publish and references refuse it with exit 2 and the next step,
# and leave the file as it was; apply or tidy with a staged output is fine. A module counts as one by its key in the
# header (OML_PLATFORM_MODULE_KEYS adds a test module's key to the list), by an applications file that marks it protected
# or names an OutSystems application, or (publish, references) by its name. Independent Modules is the user's: allowed.
# publish and references are refused before Service Studio is asked anything (OML_STUDIO_PORT points nowhere here).
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'platform-guard'
$names = @('OML_PLATFORM_MODULE_KEYS', 'OML_STUDIO_PORT')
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
  & $Oml config set autoApprove.install on | Out-Null   # apply in place is allowed here, so only the guard refuses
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
} finally {
  Set-Location $cwd
  foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
  Remove-TestWorkFolder $Tmp
}
