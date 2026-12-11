# OmlDoc (vendored)

Documents to GitHub-Flavored Markdown for `oml doc read` and `oml doc --search --in`.

- Source: `C:/Users/user/Desktop/ForOmlCli/parser/src/OmlDoc` (the owner's C# / .NET parser, OmlDoc 3.0.0: `Converter.ParserVersion = "3.0.0"`; 20 formats; its own corpus derives from Firecrawl's `anydoc`, MIT)
- Commit: dcb7ad4 (ParserVersion 3.10.0: PDF tables and columns reworked over 3.4.0 to 3.10.0 - borderless and ruled tables, header rows, merged cells, row-group labels, leader dots cut, page numbers on the margin line; new opt-in options --html-tables, --table-model, --strip-page-headers, which oml does not expose; --anydoc-compat unchanged). Before that: 9e7ca66 (ParserVersion 3.3.0, office fidelity: hidden text runs omitted by default with a one-line notice like hidden
  sheets and slides, pptx equations as LaTeX, xlsx cell hyperlinks, xlsx pictures and text boxes after the sheet, plain decimal
  list levels as ordered items; PDF and --anydoc-compat output unchanged). Before that: 6bcf1a8 (ParserVersion 3.2.0: P3 opt-in output - provenance, chunking, NDJSON, chart data - with default Markdown and JSON
  byte-identical to 3.1.0; oml does not expose the new options yet). Before that: ed1aa40 = 05f2aba (P2: PDF columns read in order, real tables from rulings or alignment, headings as #, repeated page furniture
  dropped, formula text kept, outlined-text PDFs answer needsOcr; office output byte-identical) + ParserVersion 3.1.0 (feedback item 46:
  the version now changes whenever output can). oml's doc cache keys on the version and the OmlDoc build (src/Docs/DocRead.cs).
- Copied: 2026-12-07 (sources and OmlDoc.csproj only: no bin, obj or tests)
- Packages: OpenMcdf 3.4.0 and System.Text.Encoding.CodePages 11.0.0 (restores offline here; 10.0.0 would work the same on net10.0). oml builds it for net10.0 (the source project multi-targets net11.0 only on a .NET 11 SDK for the OmlDoc project alone; the ProjectReference from oml takes net10.0).

Never edit these files. Update by a fresh copy of `src/OmlDoc` from the parser repository, then change the commit and date
above. Build settings that oml needs go in `src/OmlCli.csproj`, not here. oml's glue is `src/Docs/DocRead.cs` (options, cache key
with `Converter.ParserVersion`).

Cleanup of 2026-12-10 (the one change made here): files over about 600 lines are split into partial-class files named
`<Type>.<Part>.cs` (moves only), unused usings and banner comments are removed, and empty `catch` blocks name the exceptions
they expect or say why they catch all. Behaviour and public API are unchanged: the Markdown of 178 corpus documents is
byte-identical to the copy above. A later fresh copy of the parser repository needs the same split, or this layout goes
back there first.
