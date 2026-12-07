# oml doc read and documents in oml doc --search --in (the vendored omldoc, src/OmlDoc). Fixtures in tests/fixtures/docs
# are small files of anydoc's corpus (MIT), copied from omldoc's tests: a .docx, an .xls and an .xlsx convert; the scanned PDF exits 1 with
# code needsOcr and the binary .ppt converts (OmlDoc 3.3, 20 formats), plus HTML, email and text, --anydoc-compat, --hidden, --formulas, --no-front-matter. Also a long document printed whole (--full accepted), --out (and --force), --assets,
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

# 2. a scanned PDF has no text: exit 1, code needsOcr; a binary PPT converts now; an unknown extension is unsupported
$r = Call 'doc', 'read', (Join-Path $docs 'handmade-scanned.pdf')
Require ($r.Exit -eq 1 -and $r.Json.code -eq 'needsOcr') "scanned pdf: $($r.Text)"
$r = Call 'doc', 'read', (Join-Path $docs 'handmade-sparsenotes.ppt')
Require ($r.Exit -eq 0 -and $r.Json.format -eq 'ppt' -and $r.Json.chars -eq $r.Json.markdown.Length -and $r.Json.chars -gt 0) "ppt: $($r.Text)"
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
$cache = @(Get-ChildItem $env:OML_DOC_CACHE -Filter "*-$sha.md" | Where-Object { $_.Name -match "^\d+\.\d+\.\d+-[0-9a-f]{8}-$sha\.md$" } | ForEach-Object FullName)[0]
Require ($cache -and (Test-Path $cache) -and (Get-Content -Raw $cache) -match 'Quarterly Widgets') "no cache file <parser version>-<build>-$sha.md in $env:OML_DOC_CACHE"
Require (@(Get-ChildItem $env:OML_DOC_CACHE).Count -eq 1) "cache holds more than the docx: $(@(Get-ChildItem $env:OML_DOC_CACHE).Name -join ', ')"
Add-Content $cache "`nzorblaxian marker line"
$r = Call 'doc', '--search', 'zorblaxian', '--in', $folder
Require ($r.Exit -eq 0 -and $r.Json.hits.Count -ge 1 -and $r.Json.hits[0].open -like 'oml doc read "*handmade-rich.docx"') "second search did not read the cache: $($r.Text)"
$r = Call 'doc', '--search', 'quarterly widgets', '--in', $folder
Require ($r.Exit -eq 0 -and $r.Json.hits[0].open -like 'oml doc read "*handmade-rich.docx"') "second search: $($r.Text)"

# 7. docs.folders: a vault of notes in a temp folder (never a real one). Without --in the search covers oml's docs and the vault, each hit with
# its source; recall and map brief add notes; oml doc open follows [[wikilinks]] and #headings; a missing folder warns with the fix; the vault is never written;
# with no folders the output is byte for byte what it was before the setting existed.
$env:OML_GLOBAL_CONFIG = Join-Path $Tmp 'no-global.json'
$proj = Join-Path $Tmp 'proj'; $vault = Join-Path $Tmp 'vault'
New-Item -ItemType Directory -Force (Join-Path $proj '.oml'), (Join-Path $vault 'sub') | Out-Null
Set-Content (Join-Path $proj '.oml/oml-config.json') '{}' -Encoding utf8NoBOM
Set-Content (Join-Path $proj 'Orders.oml') 'placeholder' # memory init wants a module file; it is never read
Set-Content (Join-Path $vault 'Billing.md') "# Billing flow`n`nInvoices are rounded per line by the zorbquux rule. See [[Tax rules#VAT rates]] and [[Missing note]].`n`n## Retry policy`n`nRetry payment three times.`n`n## Other`n`nNothing.`n"
Set-Content (Join-Path $vault 'sub/Tax rules.md') "# Tax rules`n`nIntro.`n`n## VAT rates`n`nStandard 21 percent, reduced 9 percent.`n`n## Exemptions`n`nNone.`n"
function Snapshot { (Get-ChildItem $vault -Recurse -File | Sort-Object FullName | ForEach-Object { "$($_.FullName)|$($_.Length)|$($_.LastWriteTimeUtc.Ticks)" }) -join "`n" }
$vaultBefore = Snapshot
Push-Location $proj
try {
  $none = (& $Oml doc --search 'invoice rounding zorbquux' 2>&1 | ForEach-Object { "$_" }) -join "`n"
  Require ($none -notmatch '"source"' -and $none -notmatch 'Billing') "no folders: the output has a source or a note: $none"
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
  # cleared: the same bytes as before the setting
  $r = Call 'config', 'set', 'docs.folders', '""'
  Require ($r.Exit -eq 0) "clearing docs.folders: $($r.Text)"
  $after = (& $Oml doc --search 'invoice rounding zorbquux' 2>&1 | ForEach-Object { "$_" }) -join "`n"
  Require ($after -ceq $none) "cleared folders: the output differs from before: $after"
  $r = Call 'memory', 'recall', 'invoice rounding zorbquux', '--dir', $proj
  Require ($r.Exit -eq 0 -and $r.Text -notmatch '"notes"' -and $r.Text -notmatch 'notesWarning') "recall without folders has notes: $($r.Text)"
} finally { Pop-Location }
Require ((Snapshot) -ceq $vaultBefore) 'oml wrote into the notes folder'
Remove-Item env:OML_GLOBAL_CONFIG -ErrorAction SilentlyContinue
Write-Host 'ok   doc search: docs.folders hits with a source, recall notes, doc open follows wikilinks and headings, a missing folder warns, no folders = unchanged output, the vault is never written'
Write-Host 'ok   doc read: docx, xls, xlsx, ppt, html, eml, tsv convert; a scanned pdf is needsOcr; a .txt is text; io error; a long document whole, --full accepted; --format; --out, --force, --assets; refusals; doc --search --in finds a docx, notes the pdf, and reads the cache the second time'
}
finally {
  foreach ($k in $saved.Keys) { if ($null -eq $saved[$k]) { Remove-Item "env:$k" -ErrorAction SilentlyContinue } else { Set-Item "env:$k" $saved[$k] } }
  Remove-TestWorkFolder $Tmp
}
