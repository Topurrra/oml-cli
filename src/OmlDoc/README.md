# OmlDoc

Documents to GitHub-Flavored Markdown: Word, Excel, PowerPoint, OpenDocument, RTF, legacy .doc, .xls and .ppt, EPUB,
PDF (text layer), email (.eml, .msg), CSV and TSV, HTML, Markdown and plain text. One whole-document answer, stable
error codes (`ConvertException.Code`), fixed safety limits, no network. Parser version `Converter.ParserVersion`
(3.20.0); the corpus the output is checked against derives from Firecrawl's anydoc (MIT, see
`licenses/anydoc-omldoc-LICENSE.txt` and `THIRD-PARTY-NOTICES.md` at the repository root).

## Public entry points

- `Converter.ToMarkdownBytes(bytes, format, options)`: Markdown of an in-memory document.
- `Converter.Convert(bytes, format, options)`: the Markdown and the parsed `Document` (its `Assets` are the images and
  embedded objects) in one pass.
- `FormatInfo.FromBytes`, `FromPath`, `FromExtension`: format detection from content, then extension.
- `ConvertOptions.Default` and `ConvertOptions.AnydocCompat`; `ConvertException` with `Code` and `Message`.

## What oml uses it for

`src/Docs/DocRead.cs` calls it for `oml doc read` and for the documents of `oml doc --search --in`. The doc cache
there keys on `Converter.ParserVersion` and the OmlDoc build, so a new parser version invalidates it once.

Options oml sets on purpose, so its output stays what it was:

- `Charts = false` (the parser's default is on: chart tables are printed).
- PDF edge lines that say what they are (a DOI, a copyright line) stay in the output.
- A plain ZIP archive and a pptx without slides are refused as before; the parser has no ZIP reader here.

## Tests

`tests/doc-read-check.ps1` (formats, options, assets, errors, the doc cache) and `tests/doc-check.ps1`, run through
`tests/regress.ps1`. For corpus checks, compare each document with the previous build using the same input set.

## Packages

OpenMcdf 3.4.0 (.doc, .xls, .ppt, .msg) and System.Text.Encoding.CodePages 11.0.0. It builds for net10.0, and for
net11.0 as well on a .NET 11 SDK.

## Cancellation

Callers can set `ConvertOptions.Cancel` to interrupt long conversions. A cancellation propagates as `OperationCanceledException`. A malformed document still raises `ConvertException`. The default token leaves conversion behavior unchanged.
