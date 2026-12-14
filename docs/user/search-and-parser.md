# Search and document parser

[Back to the guide](README.md)

Read documents as Markdown, and search OutSystems rules, oml's own help, your notes and the OutSystems 11 docs. All of it runs on your PC.

## The common case

```powershell
oml doc read specs\Requirements.pdf
oml doc --search "aggregate filter performance"
```

- `oml doc read <file>` turns a document into Markdown. It reads Word, Excel, PowerPoint, OpenDocument files, RTF, EPUB, PDF text, HTML, email, CSV and plain text. Add `--out file.md` to save it, `--hidden` to include hidden sheets and slides, `--formulas` to show Excel formulas.
- `oml doc --search "<words>"` returns the 3 most likely hits: doc sections, spec keys, recipes, warnings or commands, each with the command to open it. It matches words first, and uses a small bundled model only when the words find little (setting `search.semantic`).

A sheet that is almost empty but has a very large used range (over 250,000 cells) is refused with code `resourceLimit`. Open it in Excel, delete the empty rows and columns that stretch the range, save, and read it again.

## What you see

`read` prints JSON with the file name, the format, the size and the Markdown. Add `--human` to see only the text. `--search` prints a ranked list with a `snippet` and an `open` hint for each hit.

## More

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

`fetch` downloads the OutSystems 11 docs from GitHub, about 15 MB of Markdown. This is the one step that uses the network, and it runs only when you ask. `oml doc library status` shows what you have. `oml doc library update --check` lists changed pages without downloading. The docs belong to OutSystems under their own licence: use them yourself, do not share or change them.

`oml create` has a library step too. Pass `--no-library` to skip it, and run `oml doc library fetch` later.

## If it fails

- `unsupported input`: oml cannot read that file type. Convert it, or open it by hand.
- `--search --library` finds nothing: run `oml doc library fetch` first.
- More: [Troubleshooting](troubleshooting.md).

Next: [Saving tokens](saving-tokens.md).
