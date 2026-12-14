# oml doc read and documents in oml doc --search --in (the document parser, src/OmlDoc). Fixtures in tests/fixtures/docs
# are small files of anydoc's corpus (MIT), copied from omldoc's tests: a .docx, an .xls and an .xlsx convert; the scanned PDF exits 1 with
# code needsOcr and the binary .ppt converts (OmlDoc 3.3, 20 formats), plus HTML, email and text, --anydoc-compat, --hidden, --formulas, --no-front-matter. Also a long document printed whole (--full accepted), --out (and --force), --assets,
# --format, refused options (exit 2), and a search over a folder with a .docx, twice: the second reads the doc cache
# (the cache is oml-cli\doc-cache in this check's own LOCALAPPDATA, so the user's cache is never touched). Throws on the first failure.
param([string]$Oml, [string]$Tmp)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'lib.ps1')
$Tmp = New-TestFolder $Tmp 'docread'
$docs = Join-Path $PSScriptRoot 'fixtures/docs'
$saved = @{ LOCALAPPDATA = $env:LOCALAPPDATA }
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
# oml keeps every cache in oml-cli under LOCALAPPDATA: a scratch one, whatever the caller set
$env:LOCALAPPDATA = Join-Path $Tmp 'localappdata'
$docCache = Join-Path $env:LOCALAPPDATA 'oml-cli\doc-cache'

# 1. the three convertible fixtures: exit 0, the format, a known line of the Markdown (anydoc's snapshots)
$r = Call 'doc', 'read', (Join-Path $docs 'handmade-rich.docx')
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'docx' -and $r.Json.markdown -match '\| Q2 \| 14 \|' -and $r.Json.chars -eq $r.Json.markdown.Length -and -not $r.Json.truncated) "docx: $($r.Text)"
foreach ($f in 'sheet.xls', 'sheet.xlsx') {
  $r = Call 'doc', 'read', (Join-Path $docs $f)
  Require ($r.Exit -eq 0 -and $r.Json.format -eq 'excel' -and $r.Json.markdown -match '(?m)^## Values$' -and $r.Json.markdown -match '\| Percent \| 15\.5% \| fifteen and a half \|') "$f`: $($r.Text)"
}

# 2. a scanned PDF has no text: exit 1, code needsOcr; a binary PPT converts now; an unknown extension is unsupported
$r = Call 'doc', 'read', (Join-Path $docs 'handmade-scanned.pdf')
Require ($r.Exit -eq 1 -and $r.Json.code -eq 'needsOcr') "scanned pdf: $($r.Text)"
$r = Call 'doc', 'read', (Join-Path $docs 'handmade-sparsenotes.ppt')
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'ppt' -and $r.Json.chars -eq $r.Json.markdown.Length -and $r.Json.chars -gt 0) "ppt: $($r.Text)"
# a sheet whose range is huge and almost empty (two cells a thousand rows apart) is refused with the fix in the message
Add-Type -AssemblyName System.IO.Compression
$sparse = Join-Path $Tmp 'sparse.xlsx'
$zip = [IO.Compression.ZipArchive]::new([IO.File]::Create($sparse), [IO.Compression.ZipArchiveMode]::Create)
$rel = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
$pkg = 'http://schemas.openxmlformats.org/package/2006/relationships'
$parts = [ordered]@{
  '[Content_Types].xml' = '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/></Types>'
  '_rels/.rels' = "<Relationships xmlns=`"$pkg`"><Relationship Id=`"rId1`" Type=`"$rel/officeDocument`" Target=`"xl/workbook.xml`"/></Relationships>"
  'xl/workbook.xml' = "<workbook xmlns=`"http://schemas.openxmlformats.org/spreadsheetml/2006/main`" xmlns:r=`"$rel`"><sheets><sheet name=`"Data`" sheetId=`"1`" r:id=`"rId1`"/></sheets></workbook>"
  'xl/_rels/workbook.xml.rels' = "<Relationships xmlns=`"$pkg`"><Relationship Id=`"rId1`" Type=`"$rel/worksheet`" Target=`"worksheets/sheet1.xml`"/></Relationships>"
  'xl/worksheets/sheet1.xml' = '<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="A1"><v>1</v></c></row><row r="1000"><c r="ALL1000"><v>2</v></c></row></sheetData></worksheet>'
}
foreach ($name in $parts.Keys) {
  $w = [IO.StreamWriter]::new($zip.CreateEntry($name).Open()); $w.Write($parts[$name]); $w.Dispose()
}
$zip.Dispose()
$r = Call 'doc', 'read', $sparse
Require ($r.Exit -eq 1 -and $r.Json.code -eq 'resourceLimit' -and $r.Json.error -like '*max_sparse_grid*' -and $r.Json.error -like '*Open the file in Excel, delete the empty rows and columns*') "sparse sheet: $($r.Text)"
$odd = Join-Path $Tmp 'odd.dat'
[IO.File]::WriteAllBytes($odd, [byte[]](1..40))
$r = Call 'doc', 'read', $odd
Require ($r.Exit -eq 1 -and $r.Json.code -eq 'unsupported' -and $r.Json.error -like 'unsupported input: *') "unknown extension: $($r.Text)"
$r = Call 'doc', 'read', (Join-Path $Tmp 'nosuch.docx')
Require ($r.Exit -eq 1 -and $r.Json.code -eq 'io' -and $r.Json.error -like 'io error: *') "missing file: $($r.Text)"

# 3. a long document prints whole (no cut at 60,000 characters), --full is accepted, and --format for a file its name does not tell
$big = Join-Path $Tmp 'big.txt'
$rows = [System.Collections.Generic.List[string]]::new(); $rows.Add('Id,Name,Note')
for ($i = 1; $i -le 3000; $i++) { $rows.Add("$i,Row name $i,a note long enough to grow the table") }
[IO.File]::WriteAllLines($big, $rows)
$r = Call 'doc', 'read', $big
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'text') "a .txt is text now: $($r.Text.Substring(0, [math]::Min(300, $r.Text.Length)))"
$r = Call 'doc', 'read', $big, '--format', 'CSV'
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'csv' -and $r.Json.chars -gt 60000 -and $r.Json.markdown.Length -eq $r.Json.chars -and -not $r.Json.truncated -and $r.Json.markdown -match '\| 3000 \| Row name 3000 \|') "whole: $($r.Text.Substring(0, [math]::Min(300, $r.Text.Length)))"
$total = $r.Json.chars
$r = Call 'doc', 'read', $big, '--format', 'csv', '--full'
Require ($r.Exit -eq 0 -and -not $r.Json.truncated -and $r.Json.markdown.Length -eq $total) "--full is accepted and changes nothing: exit $($r.Exit), $($r.Json.markdown.Length) of $total"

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

# 4b. new formats and options: html, eml, tsv; --anydoc-compat and --no-front-matter drop the front matter; --json is the parsed document
$page = Join-Path $Tmp 'page.html'
[IO.File]::WriteAllText($page, '<html><head><title>Plan Title</title><meta name="author" content="Ada"></head><body><h1>Plan</h1><p>Zorp first paragraph.</p><table><tr><th>A</th><th>B</th></tr><tr><td>1</td><td>2</td></tr></table></body></html>')
$r = Call 'doc', 'read', $page
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'html' -and $r.Json.markdown -match 'Zorp first paragraph' -and $r.Json.markdown -match '\| 1 \| 2 \|') "html: $($r.Text)"
$mail = Join-Path $Tmp 'note.eml'
[IO.File]::WriteAllText($mail, "From: a@example.com`r`nTo: b@example.com`r`nSubject: Quokka sync`r`nContent-Type: text/plain`r`n`r`nThe quokka body line.`r`n")
$r = Call 'doc', 'read', $mail
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'eml' -and $r.Json.markdown -match 'quokka body line') "eml: $($r.Text)"
$tsv = Join-Path $Tmp 'grid.tsv'
[IO.File]::WriteAllText($tsv, "a`tb`n1`t2`n")
$r = Call 'doc', 'read', $tsv
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'tsv' -and $r.Json.markdown -match '\| 1 \| 2 \|') "tsv: $($r.Text)"
$plain = Call 'doc', 'read', $page, '--no-front-matter'
$compat = Call 'doc', 'read', $page, '--anydoc-compat'
Require ($plain.Exit -eq 0 -and $compat.Exit -eq 0 -and $plain.Json.markdown -notmatch '(?m)^---$' -and $compat.Json.markdown -notmatch '(?m)^---$') "no front matter: $($plain.Text)"
$r = Call 'doc', 'read', $page
Require ($r.Json.markdown -match '(?m)^---$' -and $r.Json.markdown -match 'Plan Title') "the default has front matter: $($r.Text)"
$r = Call 'doc', 'read', (Join-Path $docs 'sheet.xlsx'), '--formulas', '--hidden'
Require ($r.Exit -eq 0 -and $r.Json.markdown -match '(?m)^## Values$') "--formulas --hidden: $($r.Text)"
$old = Call 'doc', 'read', (Join-Path $docs 'sheet.xlsx'), '--anydoc-compat'
Require ($old.Exit -eq 0 -and $old.Json.markdown -match '(?m)^## Values$') "--anydoc-compat: $($old.Text)"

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
Require (@($r.Json.notes | Where-Object { $_ -like '*handmade-scanned.pdf: needsOcr' }).Count -eq 1) "pdf note: $($r.Text)"
$sha = (Get-FileHash -Algorithm SHA256 (Join-Path $docs 'handmade-rich.docx')).Hash.ToLowerInvariant()
# The name is <parser version>-<parser build (8 hex)>-<sha256>.md: the build part changes when the parser's code does.
$cache = @(Get-ChildItem $docCache -Filter "*-$sha.md" | Where-Object { $_.Name -match "^\d+\.\d+\.\d+-[0-9a-f]{8}-$sha\.md$" } | ForEach-Object FullName)[0]
Require ($cache -and (Test-Path $cache) -and (Get-Content -Raw $cache) -match 'Quarterly Widgets') "no cache file <parser version>-<build>-$sha.md in $docCache"
Require (@(Get-ChildItem $docCache).Count -eq 1) "cache holds more than the docx: $(@(Get-ChildItem $docCache).Name -join ', ')"
Add-Content $cache "`nzorblaxian marker line"
$r = Call 'doc', '--search', 'zorblaxian', '--in', $folder
Require ($r.Exit -eq 0 -and $r.Json.hits.Count -ge 1 -and $r.Json.hits[0].open -like 'oml doc read "*handmade-rich.docx"') "second search did not read the cache: $($r.Text)"
$r = Call 'doc', '--search', 'quarterly widgets', '--in', $folder
Require ($r.Exit -eq 0 -and $r.Json.hits[0].open -like 'oml doc read "*handmade-rich.docx"') "second search: $($r.Text)"

# 7. docs.folders: a vault of notes in a temp folder (never a real one). Without --in the search covers oml's docs and the vault, each hit with
# its source; recall and map brief add notes; oml doc open follows [[wikilinks]] and #headings; a missing folder warns with the fix; the vault is never written;
# with no folders the output is byte for byte what it was before the setting existed.
# oml's search indexes (its own docs and the notes) are in oml-cli of this check's LOCALAPPDATA, never the user's cache
$searchCache = Join-Path $env:LOCALAPPDATA 'oml-cli'
$proj = Join-Path $Tmp 'proj'; $vault = Join-Path $Tmp 'vault'
New-Item -ItemType Directory -Force (Join-Path $proj '.oml'), (Join-Path $vault 'sub') | Out-Null
Set-Content (Join-Path $proj '.oml/oml-config.json') '{ "performance": { "warm": false }, "usage": { "log": false } }' -Encoding utf8NoBOM   # the project's own config: warm off, usage log off
Set-Content (Join-Path $proj 'Orders.oml') 'placeholder' # memory init wants a module file; it is never read
Set-Content (Join-Path $vault 'Billing.md') "# Billing flow`n`nInvoices are rounded per line by the zorbquux rule. See [[Tax rules#VAT rates]] and [[Missing note]].`n`n## Retry policy`n`nRetry payment three times.`n`n## Other`n`nNothing.`n"
Set-Content (Join-Path $vault 'sub/Tax rules.md') "# Tax rules`n`nIntro.`n`n## VAT rates`n`nStandard 21 percent, reduced 9 percent.`n`n## Exemptions`n`nNone.`n"
function Snapshot { (Get-ChildItem $vault -Recurse -File | Sort-Object FullName | ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" }) -join "`n" }
$vaultBefore = Snapshot
Push-Location $proj
try {
  $none = (& $Oml doc --search 'invoice rounding zorbquux' 2>&1 | ForEach-Object { "$_" }) -join "`n"
  Require ($none -notmatch '"source"' -and $none -notmatch 'Billing') "no folders: the output has a source or a note: $none"
  # the saved search index: oml-cli\search-index.oml2 is written by the first search and reused (not rewritten) by the next
  $idx = Join-Path $searchCache 'search-index.oml2'
  Require ((Test-Path $idx) -and (Get-Item $idx).Length -gt 0) "no search index written at $idx"
  $idxStamp = "$((Get-Item $idx).Length)|$((Get-Item $idx).LastWriteTimeUtc.Ticks)"
  $none2 = (& $Oml doc --search 'invoice rounding zorbquux' 2>&1 | ForEach-Object { "$_" }) -join "`n"
  Require ($none2 -ceq $none -and "$((Get-Item $idx).Length)|$((Get-Item $idx).LastWriteTimeUtc.Ticks)" -ceq $idxStamp) 'a second search did not reuse the saved search index'
  $r = Call 'config', 'set', 'docs.folders', $vault
  Require ($r.Exit -eq 0 -and $r.Json.value -eq $vault) "config set docs.folders: $($r.Text)"
  Require ((Get-Content -Raw (Join-Path $proj '.oml/oml-config.json') | ConvertFrom-Json).docs.folders -contains $vault) 'docs.folders is not a list in the file'
  $r = Call 'config', 'show'
  Require (@($r.Json.settings | Where-Object { $_.key -eq 'docs.folders' -and $_.value -eq $vault }).Count -eq 1) "config show: docs.folders: $($r.Text)"
  $r = Call 'config'
  Require ($r.Text -match 'The user.s notes \(read-only') "oml config does not name the notes folders: $($r.Text)"
  # first call (the vault is read) and the warm call both find the note; oml's own docs stay in the answer
  foreach ($call in 'first', 'warm') {
    $r = Call 'doc', '--search', 'invoice rounding zorbquux'
    $note = @($r.Json.hits | Where-Object { $_.source -eq 'vault' })
    Require ($r.Exit -eq 0 -and $note.Count -ge 1 -and $note[0].title -eq 'Billing flow' -and $note[0].open -like 'oml doc open "*Billing.md"') "$call search: no vault hit: $($r.Text)"
    Require (@($r.Json.hits | Where-Object { $_.source -eq 'oml' }).Count -ge 1) "$call search: oml's own docs are gone: $($r.Text)"
  }
  $r = Call 'doc', '--search', 'zorbquux', '--in', $vault
  Require ($r.Exit -eq 0 -and -not ($r.Text -match '"source"')) "--in output changed: $($r.Text)"
  # oml doc open: a wikilink, a heading of it, a path with a heading, the links of a note, a link that goes nowhere
  $r = Call 'doc', 'open', '[[Tax rules#VAT rates]]'
  Require ($r.Exit -eq 0 -and $r.Text -match '## VAT rates' -and $r.Text -match 'reduced 9 percent' -and $r.Text -notmatch 'Exemptions') "open [[Tax rules#VAT rates]]: $($r.Text)"
  $r = Call 'doc', 'open', ($note[0].open.Substring(13).Trim('"') + '#retry-policy')
  Require ($r.Exit -eq 0 -and $r.Text -match 'Retry payment three times' -and $r.Text -notmatch 'Nothing\.') "open path#heading: $($r.Text)"
  $r = Call 'doc', 'open', '[[billing]]'
  Require ($r.Exit -eq 0 -and $r.Text -match '# Billing flow' -and $r.Text -match 'oml doc open "\[\[Tax rules#VAT rates\]\]"' -and $r.Text -match 'Missing note\]\]\s+\(no such note') "open [[billing]] and its links: $($r.Text)"
  $r = Call 'doc', 'open', '[[Tax rules#No such heading]]'
  Require ($r.Exit -eq 2 -and $r.Text -match 'No heading' -and $r.Text -match 'VAT rates') "open a missing heading: $($r.Text)"
  $r = Call 'doc', 'open', '[[Missing note]]'
  Require ($r.Exit -eq 2 -and $r.Text -match "No note 'Missing note'") "open a missing note: $($r.Text)"
  $r = Call 'doc', 'open', (Join-Path $proj 'Orders.oml')
  Require ($r.Exit -eq 2) "open a file outside the folders: $($r.Text)"
  # recall adds the top notes; a memory store is made for it
  $r = Call 'memory', 'init', '--dir', $proj
  Require ($r.Exit -eq 0) "memory init: $($r.Text)"
  $r = Call 'memory', 'recall', 'invoice rounding zorbquux', '--dir', $proj
  Require ($r.Exit -eq 0 -and @($r.Json.notes).Count -ge 1 -and @($r.Json.notes).Count -le 2 -and $r.Json.notes[0].title -eq 'Billing flow' -and $r.Json.notes[0].source -eq 'vault') "recall notes: $($r.Text)"
  # a missing folder: a warning with the one fix, the search still works
  $r = Call 'config', 'set', 'docs.folders', $vault, (Join-Path $Tmp 'not-there')
  Require ($r.Exit -eq 0) "config set two folders: $($r.Text)"
  $r = Call 'doc', '--search', 'invoice rounding zorbquux'
  Require ($r.Exit -eq 0 -and @($r.Json.notes | Where-Object { $_ -match 'folder not found: .*not-there' -and $_ -match 'oml config set docs\.folders' }).Count -eq 1 -and @($r.Json.hits | Where-Object { $_.source -eq 'vault' }).Count -ge 1) "missing folder: $($r.Text)"
  $r = Call 'memory', 'recall', 'invoice rounding zorbquux', '--dir', $proj
  Require ($r.Exit -eq 0 -and $r.Text -match 'notesWarning' -and $r.Text -match 'not-there') "recall with a missing folder: $($r.Text)"
  $r = Call 'config', 'set', 'docs.folders', (Join-Path $Tmp 'not-there')
  $r = Call 'doc', '--search', 'invoice rounding zorbquux'
  Require ($r.Exit -eq 0 -and $r.Json.hits.Count -ge 1 -and $r.Text -match 'folder not found') "only a missing folder: $($r.Text)"
  # 7b. the notes index is kept in oml's cache between calls (never inside the folder) and follows the notes: a second call reuses the
  # saved file (its size and write time do not change), an added, changed or removed note is found by the next call, the folder is untouched.
  # Then the meaning: with search.semantic on (or gated and the words-only result weak) a note is found by what it says, with it off it is not.
  $vault2 = Join-Path $Tmp 'vault2'
  New-Item -ItemType Directory -Force $vault2 | Out-Null
  Set-Content (Join-Path $vault2 'Alpha.md') "# Alpha`n`nThe quasarwhistle handler resets the counters." -Encoding utf8NoBOM
  Set-Content (Join-Path $vault2 'Hibernation.md') "# Hibernation`n`nBears sleep through the winter months in a den and live off stored fat." -Encoding utf8NoBOM
  Set-Content (Join-Path $vault2 'Gardening.md') "# Gardening`n`nWater the tomatoes every morning and pull the weeds." -Encoding utf8NoBOM
  Set-Content (Join-Path $vault2 'Budget.md') "# Budget`n`nMonthly spending on rent and groceries is tracked in a sheet." -Encoding utf8NoBOM
  function Snap2 { (Get-ChildItem $vault2 -Recurse -File | Sort-Object FullName | ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" }) -join "`n" }
  function NotesCache([switch]$Hybrid) {
    @(Get-ChildItem $searchCache -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '\.notes-[0-9A-F]+(\.hybrid)?$' -and (($_.Name -match '\.hybrid$') -eq [bool]$Hybrid) })
  }
  function Stamp($f) { "$($f.Length)|$($f.LastWriteTimeUtc.Ticks)" }
  function VaultHit($r, $title) { @($r.Json.hits | Where-Object { $_.source -eq 'vault2' -and $_.title -eq $title }).Count }
  $r = Call 'config', 'set', 'docs.folders', $vault2
  Require ($r.Exit -eq 0) "config set vault2: $($r.Text)"
  $r = Call 'config', 'set', 'search.semantic', 'off'
  Require ($r.Exit -eq 0) "config set search.semantic off: $($r.Text)"
  Get-ChildItem $searchCache -Filter '*.notes-*' | Remove-Item -Force # the vault's index of the steps before: only the one of vault2 is counted
  $snap = Snap2
  $r = Call 'doc', '--search', 'quasarwhistle'
  Require ($r.Exit -eq 0 -and (VaultHit $r 'Alpha') -eq 1) "vault2 search: $($r.Text)"
  $saved1 = NotesCache
  Require ($saved1.Count -eq 1 -and $saved1[0].Length -gt 0) "no notes index saved in the cache folder: $(@(Get-ChildItem $searchCache).Name -join ', ')"
  Require (@(Get-ChildItem $vault2 -Recurse -File | Where-Object { $_.Name -match 'oml|index|cache' }).Count -eq 0) 'oml wrote an index into the notes folder'
  $stamp1 = Stamp $saved1[0]
  Start-Sleep -Milliseconds 50
  $r = Call 'doc', '--search', 'quasarwhistle'
  Require ($r.Exit -eq 0 -and (VaultHit $r 'Alpha') -eq 1 -and (Stamp (NotesCache)[0]) -ceq $stamp1) "a warm call rebuilt the notes index: $stamp1 -> $(Stamp (NotesCache)[0])"
  # a note added
  Set-Content (Join-Path $vault2 'Gamma.md') "# Gamma`n`nThe nebulafizz job runs nightly." -Encoding utf8NoBOM
  $snap = Snap2
  $r = Call 'doc', '--search', 'nebulafizz'
  Require ($r.Exit -eq 0 -and (VaultHit $r 'Gamma') -eq 1) "an added note is not found: $($r.Text)"
  $stamp2 = Stamp (NotesCache)[0]
  Require ($stamp2 -cne $stamp1) 'an added note did not make a new notes index'
  # a note changed (another size)
  Set-Content (Join-Path $vault2 'Alpha.md') "# Alpha`n`nThe zephyrmoth handler resets all of the counters at midnight." -Encoding utf8NoBOM
  $snap = Snap2
  $r = Call 'doc', '--search', 'zephyrmoth'
  Require ($r.Exit -eq 0 -and (VaultHit $r 'Alpha') -eq 1) "a changed note is not found: $($r.Text)"
  $r = Call 'doc', '--search', 'quasarwhistle'
  Require ($r.Exit -eq 0 -and (VaultHit $r 'Alpha') -eq 0) "the old text of a changed note is still found: $($r.Text)"
  Require ((Stamp (NotesCache)[0]) -cne $stamp2) 'a changed note did not make a new notes index'
  # a note removed
  Remove-Item (Join-Path $vault2 'Gamma.md')
  $snap = Snap2
  $r = Call 'doc', '--search', 'nebulafizz'
  Require ($r.Exit -eq 0 -and (VaultHit $r 'Gamma') -eq 0) "a removed note is still found: $($r.Text)"
  Require ((Snap2) -ceq $snap) 'oml wrote into the notes folder (vault2)'
  # the notes cache is a cache only: a damaged file is rebuilt, the answer is the same
  $first = Call 'doc', '--search', 'zephyrmoth'
  [IO.File]::WriteAllBytes((NotesCache)[0].FullName, [byte[]](1..40))
  $r = Call 'doc', '--search', 'zephyrmoth'
  Require ($r.Exit -eq 0 -and $r.Text -ceq $first.Text) "a damaged notes index changed the answer: $($r.Text)"
  # by meaning. The model is the bundled one (next to oml.exe) or the repository's.
  $model = Join-Path (Split-Path $Oml -Parent) 'models/potion-base-8M.omlv'
  if (Test-Path $model) {
    $by = 'plants need watering'
    $null = Call 'config', 'set', 'search.semantic', 'off'
    $off = Call 'doc', '--search', $by, '--top', '3'
    Require ($off.Exit -eq 0 -and -not (@($off.Json.hits)[0].source -eq 'vault2' -and @($off.Json.hits)[0].title -eq 'Gardening')) "semantic off: the note was found by meaning: $($off.Text)"
    Require ((NotesCache -Hybrid).Count -eq 0) 'semantic off saved a notes index with vectors'
    foreach ($state in 'on', 'gated') {
      $null = Call 'config', 'set', 'search.semantic', $state
      $r = Call 'doc', '--search', $by, '--top', '3'
      Require ($r.Exit -eq 0 -and @($r.Json.hits)[0].source -eq 'vault2' -and @($r.Json.hits)[0].title -eq 'Gardening') "semantic $state`: Gardening is not the first hit for '$by': $($r.Text)"
      $hybrid = NotesCache -Hybrid
      Require ($hybrid.Count -eq 1) "semantic $state`: no notes index with vectors saved"
      $hs = Stamp $hybrid[0]
      $again = Call 'doc', '--search', $by, '--top', '3'
      Require ($again.Text -ceq $r.Text -and (Stamp (NotesCache -Hybrid)[0]) -ceq $hs) "semantic $state`: the warm call differs or rebuilt the vectors"
    }
    $null = Call 'config', 'set', 'search.semantic', 'off'
    $r = Call 'doc', '--search', $by, '--top', '3'
    Require ($r.Text -ceq $off.Text) "semantic off again: the answer changed: $($r.Text)"
    Require ((Snap2) -ceq $snap) 'oml wrote into the notes folder (vault2) by the semantic search'
    Write-Host 'ok   doc search: notes by meaning with search.semantic on and gated (weak words-only result), not with it off; the vectors are cached'
  } else { Write-Host "skip doc search: notes by meaning ($model is not there)" }
  $null = Call 'config', 'set', 'search.semantic', 'gated'   # the default again
  Write-Host 'ok   doc search: the notes index is cached in oml cache, reused by a warm call, follows an added, changed and removed note, a damaged file is rebuilt, the folder is untouched'
  $r = Call 'config', 'set', 'docs.folders', (Join-Path $Tmp 'not-there')
  # cleared: the same bytes as before the setting
  $r = Call 'config', 'set', 'docs.folders', '""'
  Require ($r.Exit -eq 0) "clearing docs.folders: $($r.Text)"
  $after = (& $Oml doc --search 'invoice rounding zorbquux' 2>&1 | ForEach-Object { "$_" }) -join "`n"
  Require ($after -ceq $none) "cleared folders: the output differs from before: $after"
  $r = Call 'memory', 'recall', 'invoice rounding zorbquux', '--dir', $proj
  Require ($r.Exit -eq 0 -and $r.Text -notmatch '"notes"' -and $r.Text -notmatch 'notesWarning') "recall without folders has notes: $($r.Text)"
} finally { Pop-Location }
Require ((Snapshot) -ceq $vaultBefore) 'oml wrote into the notes folder'
Write-Host 'ok   doc search: docs.folders hits with a source, recall notes, doc open follows wikilinks and headings, a missing folder warns, no folders = unchanged output, the vault is never written'
Write-Host 'ok   doc read: docx, xls, xlsx, ppt, html, eml, tsv convert; a scanned pdf is needsOcr; a .txt is text; io error; a long document whole, --full accepted; --format; --out, --force, --assets; refusals; doc --search --in finds a docx, notes the pdf, and reads the cache the second time'
}
finally {
  foreach ($k in $saved.Keys) { if ($null -eq $saved[$k]) { Remove-Item "env:$k" -ErrorAction SilentlyContinue } else { Set-Item "env:$k" $saved[$k] } }
  Remove-TestWorkFolder $Tmp
}
