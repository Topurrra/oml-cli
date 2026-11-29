# An application package (.oap) where a module is expected: inspect, describe, inspect --header (also --in) and
# inspect --in on a folder of packages say it is a package and name the exact `oml app extract` command (no empty
# answer, no made-up "older ZIP module" header); following that hint works; the map counts a module that is both in the
# package and extracted next to it once, keeps the package's application name, and reports a copy that differs; and
# `oml create --in <app.oap>` puts the package's modules next to it (modules/<app>/). Throws on the first failure.
param([string]$Oml = (Join-Path $PSScriptRoot '..\src\bin\Release\net10.0\oml.exe'), [string]$Tmp = (Join-Path $PSScriptRoot '..\tmp'))
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Oml = [IO.Path]::GetFullPath($Oml)
$Tmp = New-TestFolder $Tmp 'oap'
$names = 'OML_LOG', 'OML_MAPS', 'OML_RECENT_PROJECTS'
$saved = @{}; foreach ($n in $names) { $saved[$n] = [Environment]::GetEnvironmentVariable($n) }
Push-Location $Tmp
try {
  function Require($condition, $message) { if (-not $condition) { throw "oap: $message" } }
  function Run([string[]]$a) {
    $all = & $Oml @a 2>&1; $exit = $LASTEXITCODE
    $o = (@($all | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) | Out-String)
    [pscustomobject]@{ Exit = $exit; Text = $o; Json = try { $o | ConvertFrom-Json } catch { $null } }
  }
  $env:OML_LOG = '0'; $env:OML_MAPS = Join-Path $Tmp 'maps'; $env:OML_RECENT_PROJECTS = Join-Path $Tmp 'recent.json'
  New-Item -ItemType Directory -Force (Join-Path $Tmp 'in'), (Join-Path $Tmp 'pkg') | Out-Null
  foreach ($m in 'Shop_CS', 'Shop') {
    $r = Run @('new', "in/$m.oml", '--name', $m, '--kind', 'CrossDevice')
    Require ($r.Exit -eq 0) "oml new ${m}: $($r.Text)"
  }
  $r = Run @('app', 'pack', 'pkg/Shop.oap', '--name', 'Shop', 'in/Shop_CS.oml', 'in/Shop.oml')
  Require ($r.Exit -eq 0) "app pack: $($r.Text)"
  $hint = 'oml app extract \S*pkg/Shop\.oap \S*pkg/Shop\b'

  # 1. A module command on the package: exit 2, "application package", the extract command and the folder to use.
  foreach ($a in @(@('inspect', 'pkg/Shop.oap'), @('describe', 'pkg/Shop.oap', 'Anything'))) {
    $r = Run $a
    Require ($r.Exit -eq 2 -and $r.Json.error -match 'is an application package \(\.oap\), not a module' -and $r.Json.error -match $hint -and $r.Json.error -match 'oml inspect --in \S*pkg/Shop\b') "oml $($a -join ' '): $($r.Text)"
  }
  Write-Host 'ok   oap: inspect and describe of a package name the extract command'

  # 2. inspect --header: the package note, not a made-up header; --in <folder> reads the folder; an unknown option is refused.
  $r = Run @('inspect', '--header', 'pkg/Shop.oap')
  Require ($r.Exit -eq 1 -and $r.Json.error -match 'application package' -and $r.Json.error -match $hint -and $r.Text -notmatch 'older ZIP') "inspect --header of a package: $($r.Text)"
  $r = Run @('inspect', '--header', '--in', 'in')
  Require ($r.Exit -eq 0 -and @($r.Json).Count -eq 2 -and @($r.Json | Where-Object { $_.info.Name -eq 'Shop_CS' }).Count -eq 1) "inspect --header --in: $($r.Text)"
  $r = Run @('inspect', '--header', '--in')
  Require ($r.Exit -eq 2) "inspect --header --in without a folder: $($r.Text)"
  $r = Run @('inspect', '--header', '--bogus', 'in/Shop.oml')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'does not take --bogus') "inspect --header with an unknown option: $($r.Text)"
  Write-Host 'ok   oap: inspect --header says a package is a package; --in reads a folder; unknown options are refused'

  # 3. inspect --in a folder that holds only a package: exit 2 naming the package and the extract command, never {}.
  $r = Run @('inspect', '--in', 'pkg')
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'no \.oml modules, only 1 package\(s\): Shop\.oap' -and $r.Json.error -match $hint) "inspect --in a folder of packages: $($r.Text)"
  Write-Host 'ok   oap: inspect --in on a folder of packages names them and the extract command'

  # 4. Following the hint works; a folder with modules and a package reads the modules and names the package.
  $r = Run @('app', 'extract', 'pkg/Shop.oap', 'pkg/Shop')
  Require ($r.Exit -eq 0 -and @($r.Json.extracted).Count -eq 2) "app extract: $($r.Text)"
  $r = Run @('inspect', '--in', 'pkg/Shop')
  Require ($r.Exit -eq 0 -and @($r.Json.modules).Count -eq 2) "inspect --in the extracted folder: $($r.Text)"
  Copy-Item 'pkg/Shop.oap' 'in/Shop.oap'
  $r = Run @('inspect', '--in', 'in', '--only', 'structures')
  Require ($r.Exit -eq 0 -and @($r.Json.modules).Count -eq 2 -and @($r.Json.packages) -contains 'Shop.oap' -and $r.Json.next -match 'oml app extract') "inspect --in with modules and a package: $($r.Text)"
  Write-Host 'ok   oap: the extracted modules read; a package beside modules is named with the extract command'

  # 5. The map: the package and its extracted modules count each module once, under the package's application; a copy
  #    that differs is reported and the newer one is used. (A module in two inputs made map overview fail.)
  $r = Run @('map', 'build', 'oapcheck', '--in', 'pkg')
  Require ($r.Exit -eq 0) "map build of a package and its extracted modules: $($r.Text)"
  $r = Run @('map', 'overview', '--project', 'oapcheck')
  Require ($r.Exit -eq 0 -and $r.Json.totals.modules -eq 2 -and @($r.Json.applications).Count -eq 1 -and $r.Json.applications[0].application -eq 'Shop' -and -not $r.Json.repeated) "map overview with each module in two inputs: $($r.Text)"
  Set-Content 'change.json' '{ "structures": [ { "name": "Basket", "attributes": [ { "name": "Label" } ] } ] }' -Encoding utf8
  $r = Run @('apply', 'pkg/Shop/Shop.oml', 'change.json', 'pkg/Shop/Shop.changed.oml')
  Require ($r.Exit -eq 0) "apply to the extracted Shop: $($r.Text)"
  Move-Item -Force 'pkg/Shop/Shop.changed.oml' 'pkg/Shop/Shop.oml'
  $r = Run @('map', 'build', 'oapcheck', '--in', 'pkg')
  Require ($r.Exit -eq 0) "map build after the change: $($r.Text)"
  $r = Run @('map', 'overview', '--project', 'oapcheck')
  Require ($r.Exit -eq 0 -and $r.Json.totals.modules -eq 2 -and $r.Json.repeated -match '\bShop \(Shop\.oap; read from the newer Shop\.oml\)' -and $r.Json.applications[0].application -eq 'Shop') "map overview with a changed copy: $($r.Text)"
  Write-Host 'ok   oap: the map counts a module in two inputs once (application kept), and reports a copy that differs'

  # 6. oml create --in <app.oap>: the package is copied and its modules are put next to it as .oml files.
  $r = Run @('create', 'shop', '--dir', $Tmp, '--in', 'pkg/Shop.oap', '--no-skill', '--no-library', '--no-doctor')
  $project = Join-Path $Tmp 'shop'
  Require ($r.Exit -eq 0 -and (Test-Path (Join-Path $project 'modules/Shop.oap')) -and (Test-Path (Join-Path $project 'modules/Shop/Shop_CS.oml')) -and (Test-Path (Join-Path $project 'modules/Shop/Shop.oml'))) "create --in a package: $($r.Text)"
  Require (@($r.Json.ready | Where-Object { $_.step -eq 'extract' -and $_.status -eq 'done' }).Count -eq 1 -and @($r.Json.ready | Where-Object { $_.step -eq 'map' -and $_.status -eq 'done' }).Count -eq 1) "create: extract and map steps: $($r.Text)"
  Write-Host 'ok   oap: oml create --in a package puts its modules next to it and builds the map'
}
finally {
  Pop-Location
  foreach ($n in $names) { [Environment]::SetEnvironmentVariable($n, $saved[$n]) }
  Remove-TestFolder $Tmp
}
