# oml doc read and documents in oml doc --search --in (the vendored omldoc, src/OmlDoc). Fixtures in tests/fixtures/docs
# are small files of anydoc's corpus (MIT), copied from omldoc's tests: a .docx, an .xls and an .xlsx convert; a PDF and a
# binary .ppt exit 1 with code unsupported. Also the 60,000-character cut and --full, --out (and --force), --assets,
# --format, refused options (exit 2), and a search over a folder with a .docx, twice: the second reads the doc cache
# (OML_DOC_CACHE points it at a test folder, so the user's cache is never touched). Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'docread'
$docs = Join-Path $PSScriptRoot 'fixtures/docs'
$saved = @{ OML_DOC_CACHE = $env:OML_DOC_CACHE }
try {
function Fail($m) { throw "doc read: $m" }
function Require($condition, $message) { if (-not $condition) { Fail $message } }
function Call([string[]]$a) {
  $prev = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
  try { $out = & $Oml @a 2>&1 } finally { $ErrorActionPreference = $prev }
  $text = ($out | ForEach-Object { "$_" }) -join "`n"
  $json = $null; try { $json = $text | ConvertFrom-Json } catch { }
  [pscustomobject]@{ Exit = $LASTEXITCODE; Text = $text; Json = $json }
}
$env:OML_DOC_CACHE = Join-Path $Tmp 'cache'

# 1. the three convertible fixtures: exit 0, the format, a known line of the Markdown (anydoc's snapshots)
$r = Call 'doc', 'read', (Join-Path $docs 'handmade-rich.docx')
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'docx' -and $r.Json.markdown -match '\| Q2 \| 14 \|' -and $r.Json.chars -eq $r.Json.markdown.Length -and -not $r.Json.truncated) "docx: $($r.Text)"
foreach ($f in 'sheet.xls', 'sheet.xlsx') {
  $r = Call 'doc', 'read', (Join-Path $docs $f)
  Require ($r.Exit -eq 0 -and $r.Json.format -eq 'excel' -and $r.Json.markdown -match '(?m)^## Values$' -and $r.Json.markdown -match '\| Percent \| 15\.5% \| fifteen and a half \|') "$f`: $($r.Text)"
}

# 2. PDF and binary PPT are detected and refused: exit 1, omldoc's message as it is, code unsupported
foreach ($f in 'handmade-scanned.pdf', 'handmade-sparsenotes.ppt') {
  $r = Call 'doc', 'read', (Join-Path $docs $f)
  Require ($r.Exit -eq 1 -and $r.Json.code -eq 'unsupported' -and $r.Json.error -like 'unsupported input: *') "$f`: $($r.Text)"
}
$r = Call 'doc', 'read', (Join-Path $Tmp 'nosuch.docx')
Require ($r.Exit -eq 1 -and $r.Json.code -eq 'io' -and $r.Json.error -like 'io error: *') "missing file: $($r.Text)"

# 3. the 60,000-character cut (truncated first, with the whole length), --full, and --format for a file its name does not tell
$big = Join-Path $Tmp 'big.txt'
$rows = [System.Collections.Generic.List[string]]::new(); $rows.Add('Id,Name,Note')
for ($i = 1; $i -le 3000; $i++) { $rows.Add("$i,Row name $i,a note long enough to grow the table") }
[IO.File]::WriteAllLines($big, $rows)
$r = Call 'doc', 'read', $big
Require ($r.Exit -eq 1 -and $r.Json.code -eq 'unsupported') "no format for a .txt: $($r.Text)"
$r = Call 'doc', 'read', $big, '--format', 'CSV'
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'csv' -and $r.Json.truncated.chars -gt 60000 -and $r.Json.chars -eq $r.Json.truncated.chars -and $r.Json.markdown.Length -le 60000 -and $r.Json.truncated.hint -match '--full') "cut: $($r.Text.Substring(0, [math]::Min(300, $r.Text.Length)))"
Require (($r.Text -split '"')[1] -eq 'truncated') "truncated is not first: $($r.Text.Substring(0, 80))"
$total = $r.Json.chars
$r = Call 'doc', 'read', $big, '--format', 'csv', '--full'
Require ($r.Exit -eq 0 -and -not $r.Json.truncated -and $r.Json.markdown.Length -eq $total -and $r.Json.markdown -match '\| 3000 \| Row name 3000 \|') "--full: exit $($r.Exit), $($r.Json.markdown.Length) of $total"

# 4. --out writes the whole Markdown as UTF-8 without a BOM; an existing file is refused unless --force; --assets
$md = Join-Path $Tmp 'out/big.md'
$r = Call 'doc', 'read', $big, '--format', 'csv', '--out', $md
Require ($r.Exit -eq 0 -and $r.Json.written -and $r.Json.chars -eq $total -and -not $r.Json.markdown) "--out: $($r.Text)"
$bytes = [IO.File]::ReadAllBytes($md)
Require ($bytes[0] -ne 0xEF -and [Text.Encoding]::UTF8.GetString($bytes).Length -eq $total) "--out file: $($bytes.Length) bytes"
$r = Call 'doc', 'read', $big, '--format', 'csv', '--out', $md
Require ($r.Exit -eq 2 -and $r.Text -match 'already exists' -and $r.Text -match '--force') "existing --out: $($r.Text)"
$r = Call 'doc', 'read', (Join-Path $docs 'handmade-rich.docx'), '--out', $md, '--force', '--assets', (Join-Path $Tmp 'assets')
Require ($r.Exit -eq 0 -and $r.Json.assets -eq 2 -and (Get-Content -Raw $md) -match 'Quarterly Widgets') "--force and --assets: $($r.Text)"
$files = @(Get-ChildItem (Join-Path $Tmp 'assets') | ForEach-Object Name | Sort-Object)
Require (($files -join ',') -eq 'handmade-rich-0.png,handmade-rich-1.bin') "asset files: $($files -join ', ')"
$r = Call 'doc', 'read', (Join-Path $docs 'handmade-rich.docx'), '--assets', (Join-Path $Tmp 'assets')
Require ($r.Exit -eq 2 -and $r.Text -match 'already exists') "existing assets: $($r.Text)"

# 5. refused input: exit 2 with the usage line
foreach ($bad in @(@('doc', 'read'), @('doc', 'read', 'a.docx', '--bogus'), @('doc', 'read', 'a.docx', '--format', 'nosuch'), @('doc', 'read', 'a.docx', '--out'), @('doc', 'read', 'a.docx', 'b.docx'))) {
  $r = Call $bad
  Require ($r.Exit -eq 2 -and $r.Text -match 'Usage: oml doc read') "$($bad -join ' '): exit $($r.Exit), $($r.Text)"
}
$r = Call 'doc', 'read', '--help'
Require ($r.Exit -eq 0 -and $r.Text -match 'Usage: oml doc read') "--help: $($r.Text)"
$r = Call 'help', 'doc'
Require ($r.Text -match 'oml doc read <file>') "help doc has no doc read line: $($r.Text)"

# 6. doc --search --in over a folder with a .docx, a PDF and a .md: the docx is found and opens with oml doc read; the PDF
# is a note, not an error; the second search reads the cache (a word only the cache file holds is found)
$folder = Join-Path $Tmp 'folder'
New-Item -ItemType Directory -Force $folder | Out-Null
Copy-Item (Join-Path $docs 'handmade-rich.docx'), (Join-Path $docs 'handmade-scanned.pdf') $folder
Set-Content (Join-Path $folder 'notes.md') "# Notes`n`nNothing about widgets here."
$r = Call 'doc', '--search', 'quarterly widgets', '--in', $folder
$hit = @($r.Json.hits | Where-Object { $_.open -like 'oml doc read "*handmade-rich.docx"' })
Require ($r.Exit -eq 0 -and $hit.Count -ge 1 -and $r.Json.hits[0].open -eq $hit[0].open) "search: $($r.Text)"
Require (@($r.Json.notes | Where-Object { $_ -like '*handmade-scanned.pdf: unsupported' }).Count -eq 1) "pdf note: $($r.Text)"
$sha = (Get-FileHash -Algorithm SHA256 (Join-Path $docs 'handmade-rich.docx')).Hash.ToLowerInvariant()
$cache = Join-Path $env:OML_DOC_CACHE "$sha.md"
Require ((Test-Path $cache) -and (Get-Content -Raw $cache) -match 'Quarterly Widgets') "no cache file $cache"
Require (@(Get-ChildItem $env:OML_DOC_CACHE).Count -eq 1) "cache holds more than the docx: $(@(Get-ChildItem $env:OML_DOC_CACHE).Name -join ', ')"
Add-Content $cache "`nzorblaxian marker line"
$r = Call 'doc', '--search', 'zorblaxian', '--in', $folder
Require ($r.Exit -eq 0 -and $r.Json.hits.Count -ge 1 -and $r.Json.hits[0].open -like 'oml doc read "*handmade-rich.docx"') "second search did not read the cache: $($r.Text)"
$r = Call 'doc', '--search', 'quarterly widgets', '--in', $folder
Require ($r.Exit -eq 0 -and $r.Json.hits[0].open -like 'oml doc read "*handmade-rich.docx"') "second search: $($r.Text)"
Write-Host 'ok   doc read: docx, xls, xlsx convert; pdf and ppt unsupported; io error; 60,000 cut and --full; --format; --out, --force, --assets; refusals; doc --search --in finds a docx, notes the pdf, and reads the cache the second time'
}
finally {
  foreach ($k in $saved.Keys) { if ($null -eq $saved[$k]) { Remove-Item "env:$k" -ErrorAction SilentlyContinue } else { Set-Item "env:$k" $saved[$k] } }
  Remove-TestWorkFolder $Tmp
}
