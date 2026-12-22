# Search and document parser

[Back to the guide](README.md)

Search the guidance installed with oml or extract text from a requirements document. Local searches and conversion work offline. Downloading the optional OutSystems library requires a connection.

## Read a document or find a rule

```powershell
oml doc read changes\Requirements.pdf
oml doc read changes\Requirements.pdf --lines 40:80
oml doc --search "aggregate filter performance" --explain
```

- `oml doc read <file>` turns a document into Markdown. It reads Word, Excel, PowerPoint, OpenDocument files, RTF, EPUB, PDF text, HTML, email, CSV and plain text. Add `--out file.md` to save it, `--hidden` to include hidden sheets and slides, `--formulas` to show Excel formulas.
- `oml doc --search "<words>"` returns the 3 most likely hits: doc sections, spec keys, recipes, warnings or commands, each with the command to open it. It matches words first, and uses a small bundled model only when the words find little (setting `search.semantic`).

Use `--lines 40:80` to read lines 40 through 80 of the converted Markdown. The first line is 1. Line numbers refer to the Markdown, so they can differ from the original page numbers. Use a separate call to save the full document with `--out` or extract its assets.

For PDFs, check `pages` and any `warnings` before relying on the text. A `low-confidence-text` warning means some characters may be missing. Verify the reported page against the original, especially amounts, dates and conditions.

Add `--explain` to a search to see which words appear in the first result’s title and snippet. If the match is weak, open the source before using it in a story or test case.

A sheet that is almost empty but has a very large used range (over 250,000 cells) is refused with code `resourceLimit`. Open it in Excel, delete the empty rows and columns that stretch the range, save, and read it again.

## Read the result

`read` prints JSON with the file name, the format, the size and the Markdown. Add `--human` to see only the text. `--search` prints a ranked list with a `snippet` and an `open` hint for each hit.

## Other searches

| Need | Command |
|---|---|
| List the OutSystems rule topics | `oml doc` |
| Read one topic | `oml doc oml-data` |
| Cause and fix of a validation message | `oml doc warning NoErrorHandlingInFlow` |
| Search a folder of your own documents | `oml doc --search "order status flow" --in specs\` |
| Search your notes with other docs | `oml config set docs.folders notes` (an Obsidian vault or wiki export), then `oml doc --search`. oml reads them and never writes to them. |
| Open a note or one section | `oml doc open "[[Note#Heading]]"` |

## The OutSystems 11 documentation, offline

```powershell
oml doc library fetch
oml doc --search "wake timer" --library
```

`fetch` downloads the OutSystems 11 docs from GitHub, about 15 MB of Markdown. Automatic updates are off by default. `oml doc library status` shows what you have. `oml doc library update --check` lists changed pages without downloading. The docs belong to OutSystems under their own licence: use them yourself, do not share or change them.

`oml create` has a library step too. Pass `--no-library` to skip it, and run `oml doc library fetch` later.

## Automatic library updates

In the dashboard, open **Settings → Service Studio and library → Documentation library updates** and choose **off**, **weekly** or **monthly**.

Run `oml config set library.autoUpdate weekly` for a seven-day interval or `oml config set library.autoUpdate monthly` for 30 days. Use `oml config set library.autoUpdate off` to disable checks for this project.

The next eligible CLI command after the interval starts a background check. Nothing runs while oml is unused. No system scheduler is required. The library is shared across projects. Only previously fetched GitHub sources are checked, and local `--from` imports are left alone. A failed check can retry after an hour. Run `oml doc library status` to see the last result and next eligible check.

## Troubleshooting

- `unsupported input`: oml cannot read that file type. Convert it, or open it by hand.
- `--search --library` finds nothing: run `oml doc library fetch` first.
- More: [Troubleshooting](troubleshooting.md).

Continue with [Saving tokens](saving-tokens.md).
