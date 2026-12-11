# Offline Search & Document Parser (`oml doc`)

[Back to User Guide](README.md)

`oml` bundles two fast, offline libraries — **OmlDoc** (document parser) and **OmlSearch** (hybrid BM25 + semantic search) — under the `oml doc` command. Nothing is sent to external APIs.

## 1. Parsing Documents (`oml doc read`)

Convert local documents into clean Markdown (or chunked JSON) so humans or AI agents can read them without opening Office/PDF viewers:

```powershell
# Read a PDF, Word, Excel, PowerPoint, HTML, RTF, EPUB, or CSV file as Markdown
oml doc read specs\Requirements.pdf
oml doc read specs\DataModel.xlsx --human
```

Supported formats include PDF, DOCX, DOC, XLSX, XLS, PPTX, PPT, ODT/ODS/ODP, HTML, RTF, EPUB, CSV, and plain text/Markdown.

## 2. Searching OutSystems Docs (`oml doc --search`)

`oml` ships an offline index of OutSystems 11 documentation (`oml doc --search`) plus a bundled semantic model:

```powershell
# Hybrid search (keyword + semantic)
oml doc --search "aggregate filter performance"

# Search inside local project documents or notes folders
oml doc --search "order status flow" --in specs\
```

- **Project Notes (`docs.folders`):** Configure local documentation folders in `oml-config.json` so `oml doc` searches your team's specs and notes alongside OutSystems docs.
- **Search Cache:** Repeated queries reuse cached segment indexes for sub-second responses.

## Next Steps

- [Project Memory](memory.md)
- [Saving Tokens with AI Agents](saving-tokens.md)
