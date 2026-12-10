# oml outsystems-docs and doc --search --library, offline: no library yet, an import with --from, status, search with a hit that
# opens its file and section, a "{ #anchor }" title, refused options, and a failed fetch (a proxy that refuses) that keeps
# the last copy. LOCALAPPDATA points at a test folder (the library is oml-cli\library below it), so the user's library is never touched.
# Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Fixtures = $Tmp
$Tmp = New-TestFolder $Tmp 'library'
try {
$work = Join-Path $Tmp ('library-' + [guid]::NewGuid().ToString('N')); New-Item -ItemType Directory -Force $work | Out-Null
function Fail($m) { throw "library: $m" }
function Require($condition, $message) { if (-not $condition) { Fail $message } }
function Call([string[]]$a) {
  $out = & $Oml @a 2>&1
  $text = ($out | ForEach-Object { "$_" }) -join "`n"
  $json = $null; try { $json = $text | ConvertFrom-Json } catch { }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $text; Json = $json }
}
$saved = @{ LOCALAPPDATA = $env:LOCALAPPDATA; HTTPS_PROXY = $env:HTTPS_PROXY; HTTP_PROXY = $env:HTTP_PROXY; NO_PROXY = $env:NO_PROXY }
try {
  $env:LOCALAPPDATA = Join-Path $work 'localappdata'
  $libDir = Join-Path $env:LOCALAPPDATA 'oml-cli\library'

  $r = Call 'outsystems-docs'
  Require ($r.Exit -eq 0 -and $r.Json.sources.Count -eq 0 -and $r.Json.hint -match 'oml doc library fetch') "empty status: $($r.Text)"
  $r = Call 'doc', '--search', 'zone address', '--library'
  Require ($r.Exit -eq 2 -and $r.Text -match 'oml doc library fetch') "search without a library: $($r.Text)"

  # A repository as GitHub's "Download ZIP" gives it: src\ with Markdown, a LICENSE, and files that are not copied.
  $repo = Join-Path $work 'docs-product-master'
  New-Item -ItemType Directory -Force (Join-Path $repo 'src\deploying-apps\zones'), (Join-Path $repo 'images') | Out-Null
  Set-Content (Join-Path $repo 'src\deploying-apps\zones\address.md') "---`nsummary: Quuxle frobnication of deployment zones.`ntags:`n  - Deployment`n---`n# Deployment zones`n`nIntro.`n`n## Zone address { #zone-address }`n`nThe zorblax address of a zone is a bare host name.`n"
  Set-Content (Join-Path $repo 'src\other.md') "# Other page`n`nNothing here.`n"
  Set-Content (Join-Path $repo 'README.md') "# Not under src"
  Set-Content (Join-Path $repo 'LICENSE') 'Attribution-NonCommercial-NoDerivatives 4.0 International'

  $r = Call 'outsystems-docs', 'fetch', '--from', $repo
  Require ($r.Exit -eq 2 -and $r.Text -match 'exactly one --source') "--from without --source: $($r.Text)"
  $r = Call 'outsystems-docs', 'fetch', '--source', 'nosuch'
  Require ($r.Exit -eq 2 -and $r.Text -match 'Unknown source') "unknown source: $($r.Text)"
  $r = Call 'outsystems-docs', 'fetch', '--source', 'product', '--from', $work
  Require ($r.Exit -eq 2 -and $r.Text -match 'No src folder') "--from without src: $($r.Text)"

  $r = Call 'outsystems-docs', 'fetch', '--source', 'product', '--from', $repo
  Require ($r.Exit -eq 0 -and $r.Json.sources[0].files -eq 2 -and $r.Json.sources[0].commit -eq 'local copy') "import: $($r.Text)"
  $copy = Join-Path $libDir 'docs-product'
  Require (Test-Path (Join-Path $copy 'LICENSE.txt')) 'LICENSE.txt not copied'
  Require (-not (Test-Path (Join-Path $copy 'README.md'))) 'a file outside src was copied'
  Require (@(Get-ChildItem $libDir -Directory | Where-Object Name -like '*.tmp-*').Count -eq 0) 'a temp folder was left'
  $r = Call 'outsystems-docs'
  Require ($r.Json.sources.Count -eq 1 -and $r.Json.sources[0].repo -eq 'OutSystems/docs-product') "status: $($r.Text)"

  $r = Call 'doc', '--search', 'zorblax zone address', '--library'
  $hit = $r.Json.hits[0]
  Require ($r.Exit -eq 0 -and $hit.kind -eq 'library' -and $hit.title -eq 'Zone address') "search: $($r.Text)"
  Require ($hit.open -match '#zone-address$' -and (Test-Path ($hit.open -replace '#.*$', ''))) "hit does not open its file: $($hit.open)"
  # Front matter is not a section of its own; its summary finds the page by its title.
  $r = Call 'doc', '--search', 'quuxle frobnication', '--library'
  Require ($r.Exit -eq 0 -and $r.Json.hits[0].title -eq 'Deployment zones' -and -not ($r.Json.hits | Where-Object { $_.title -match 'address\.md|summary' })) "front matter: $($r.Text)"
  # The saved index: written by the import and the first search, read by the next one (same hit), rebuilt when it is
  # damaged or when a source changes.
  $index = Join-Path $libDir 'index.oml2'
  Require (Test-Path $index) 'no saved index after the import'
  $again = Call 'doc', '--search', 'zorblax zone address', '--library'
  Require ($again.Json.hits[0].open -eq $hit.open -and $again.Json.hits[0].score -eq $hit.score) "saved index gives another hit: $($again.Text)"
  Set-Content $index 'damaged'
  $again = Call 'doc', '--search', 'zorblax zone address', '--library'
  Require ($again.Exit -eq 0 -and $again.Json.hits[0].open -eq $hit.open -and (Get-Item $index).Length -gt 100) "damaged index: $($again.Text)"
  Add-Content (Join-Path $repo 'src\other.md') "`n## Gloopwerk`n`nA word that only the second import has.`n"
  $r = Call 'outsystems-docs', 'fetch', '--source', 'product', '--from', $repo
  Require ($r.Exit -eq 0 -and $r.Json.indexed -gt 0) "re-import: $($r.Text)"
  $again = Call 'doc', '--search', 'gloopwerk', '--library'
  Require ($again.Json.hits[0].title -eq 'Gloopwerk') "a changed source kept the old index: $($again.Text)"
  $r = Call 'doc', '--search', 'zone', '--library', '--in', $repo
  Require ($r.Exit -eq 2 -and $r.Text -match 'do not go together') "--in with --library: $($r.Text)"
  $r = Call 'doc', '--search', 'zorblax'
  Require ($r.Exit -eq 0 -and @($r.Json.hits | Where-Object kind -eq 'library').Count -eq 0) "plain search read the library: $($r.Text)"

  # docs.library is a switch a setting turned off never overrides: off, the library search is refused with a message that
  # names the setting (and nothing is searched), whatever the route; the fetch and the status are not affected; on, it runs.
  $off = Join-Path $work 'proj-off'; $on = Join-Path $work 'proj-on'
  foreach ($p in $off, $on) { New-Item -ItemType Directory -Force (Join-Path $p '.oml') | Out-Null }
  Set-Content (Join-Path $off '.oml\oml-config.json') '{ "docs": { "library": false } }' -Encoding utf8NoBOM
  Set-Content (Join-Path $on '.oml\oml-config.json') '{ "docs": { "library": true } }' -Encoding utf8NoBOM
  Push-Location $off
  try {
    $r = Call 'doc', '--search', 'gloopwerk', '--library'
    Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'docs.library' -and $r.Json.error -match 'docs\.library is off' -and -not $r.Json.hits) "docs.library off did not refuse the library search: $($r.Text)"
    $r = Call 'doc', '--search', 'gloopwerk', '--library', '--no-profile'
    Require ($r.Exit -eq 2 -and $r.Json.setting -eq 'docs.library') "docs.library off: --no-profile got past the gate: $($r.Text)"
    $r = Call 'outsystems-docs'
    Require ($r.Exit -eq 0 -and $r.Json.sources.Count -eq 1) "docs.library off must not touch the status: $($r.Text)"
    $r = Call 'doc', '--search', 'zorblax'
    Require ($r.Exit -eq 0) "docs.library off must not touch the search of oml's own docs: $($r.Text)"
  } finally { Pop-Location }
  Push-Location $on
  try {
    $r = Call 'doc', '--search', 'gloopwerk', '--library'
    Require ($r.Exit -eq 0 -and $r.Json.hits[0].title -eq 'Gloopwerk') "docs.library on: $($r.Text)"
  } finally { Pop-Location }

  # A fetch that cannot reach GitHub fails with the ZIP hint and keeps the last copy.
  $env:HTTPS_PROXY = 'http://127.0.0.1:9'; $env:HTTP_PROXY = 'http://127.0.0.1:9'; $env:NO_PROXY = ''
  $r = Call 'outsystems-docs', 'fetch', '--source', 'product'
  Require ($r.Exit -eq 2 -and $r.Json.sources[0].error -and $r.Json.hint -match 'Download ZIP') "failed fetch: $($r.Text)"
  Require ((Get-Content (Join-Path $copy 'source.json') -Raw) -match 'local copy') 'a failed fetch removed the last copy'
  Require (@(Get-ChildItem $libDir -Directory | Where-Object Name -like '*.tmp-*').Count -eq 0) 'a failed fetch left a temp folder'

  # update: refusals offline, and a failed check keeps the last copy
  $r = Call 'outsystems-docs', 'update', '--source', 'support'
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'never fetched') "update of a source never fetched: $($r.Text)"
  $r = Call 'outsystems-docs', 'update', '--bogus'
  Require ($r.Exit -eq 2 -and $r.Json.error -match 'Unknown option') "update with a bad option: $($r.Text)"
  $r = Call 'outsystems-docs', 'update', '--check'
  Require ($r.Exit -eq 2 -and $r.Json.sources[0].commit -eq 'local copy' -and $r.Json.sources[0].error -and $r.Json.hint -match 'Download ZIP') "update without GitHub: $($r.Text)"
  Require ((Get-Content (Join-Path $copy 'source.json') -Raw) -match 'local copy') 'a failed update removed the last copy'

  $r = Call 'outsystems-docs', '--help'
  Require ($r.Exit -eq 0 -and $r.Text -match 'oml outsystems-docs fetch' -and $r.Text -match 'oml outsystems-docs update') "help: $($r.Text)"
  Write-Host 'ok   library: empty status, import with --from (src only, LICENSE), status, search hit with file and section, refusals, failed fetch keeps the last copy, update refusals and a failed update'
}
finally {
  foreach ($k in $saved.Keys) { Set-Item "env:$k" $saved[$k] -ErrorAction SilentlyContinue; if ($null -eq $saved[$k]) { Remove-Item "env:$k" -ErrorAction SilentlyContinue } }
}
} finally { Remove-TestWorkFolder $Tmp }
