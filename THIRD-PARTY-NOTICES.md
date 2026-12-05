# Third-party notices

`oml` includes adapted or ported work from these sources.
Read the linked license files for their full terms.

| Source | License | License file | Used in |
|---|---|---|---|
| OutSystems `outsystems11-mcp` examples | MIT | [outsystems11-mcp-LICENSE.txt](licenses/outsystems11-mcp-LICENSE.txt) | Adapted in `src/Core/Platform.cs`, `src/Core/Rest.cs`, `src/Core/Sql.cs`, `src/Core/StaticEntities.cs`, and `src/Core/WebUi.cs`. Facts from its skill docs (OutSystems UI block names, inputs, placeholders, enumeration records, design tokens) re-written in our own words in `skill/reference/osui-patterns.md`. |
| `o11-mcp` (https://github.com/caiosm1005/o11-mcp), a fork of OutSystems `outsystems11-mcp`, Copyright (c) 2026 OutSystems | MIT | [outsystems11-mcp-LICENSE.txt](licenses/outsystems11-mcp-LICENSE.txt) (the same text) | Its Service Studio add-on (`bridge/`) is the start of `studio/` (oml studio inside Service Studio, shipped as `bin/studio/ServiceStudioBridge.dll` and `ServiceStudioBridge.Hook.dll`), changed and extended since. |
| OutSystems `outsystems-mcp` architecture template | MIT | [outsystems-mcp-LICENSE.txt](licenses/outsystems-mcp-LICENSE.txt) | Visual style adapted in `src/Core/Architecture/template.html`. |
| OutSystems `outsystems-pipeline` | Apache-2.0 | [outsystems-pipeline-LICENSE.txt](licenses/outsystems-pipeline-LICENSE.txt) | Ported in `src/LifeTime.cs`. |
| Jakub Krehel `skills` (https://github.com/jakubkrehel/skills) | MIT | [jakubkrehel-skills-LICENSE.txt](licenses/jakubkrehel-skills-LICENSE.txt) | Its 16 interface skills, adapted for OutSystems 11 Reactive and Traditional Web in `skill/frontend/` (the license text is also in `skill/frontend/LICENSE.txt`, so project copies of the skill keep it). |
| Simple Icons (https://simpleicons.org) | CC0-1.0 | (public domain, none needed) | The agent logos in the strip on `docs/index.html`. The logos are trademarks of their owners. |
| GitHub Primer Octicons (https://primer.style/foundations/icons), through Simple Icons | MIT | [primer-octicons-LICENSE.txt](licenses/primer-octicons-LICENSE.txt) | The GitHub Copilot logo in the strip on `docs/index.html`. |
| Lobe Icons (https://github.com/lobehub/lobe-icons) | MIT | [lobe-icons-LICENSE.txt](licenses/lobe-icons-LICENSE.txt) | The OpenAI logo for Codex in the strip on `docs/index.html`. |
| codemode-runtime (the author's own project) | MIT | [codemode/LICENSE](codemode/LICENSE) | Copied into `codemode/` for `oml code`. |
| Firecrawl `anydoc` (https://github.com/firecrawl/anydoc), Copyright (c) 2026 Sideguide Technologies Inc., through `omldoc` (the author's C# port of it) | MIT | [anydoc-omldoc-LICENSE.txt](licenses/anydoc-omldoc-LICENSE.txt) | Ported in `src/OmlDoc/` (shipped as `OmlDoc.dll`) for `oml doc read` and documents in `oml doc --search --in`. |
| OpenMcdf 3.4.0 (https://github.com/openmcdf/openmcdf), Copyright (c) 2010-2026 Federico Blaseotto, Jeremy Powell | MPL-2.0 | [openmcdf-LICENSE.txt](licenses/openmcdf-LICENSE.txt) | Shipped unchanged as `OpenMcdf.dll` (NuGet package OpenMcdf 3.4.0); `OmlDoc.dll` reads Word 97-2003 and Excel 97-2003 files with it. Its source code: https://github.com/openmcdf/openmcdf (commit 687fae7286167035a2a1f2c7ab39720679a187a5). |
| System.Text.Encoding.CodePages 11.0.0 (https://github.com/dotnet/runtime), Copyright (c) .NET Foundation and Contributors | MIT | [system-text-encoding-codepages-LICENSE.txt](licenses/system-text-encoding-codepages-LICENSE.txt) | Shipped unchanged as `System.Text.Encoding.CodePages.dll` (NuGet package); `OmlDoc.dll` decodes the legacy code pages of RTF, DOC and XLS files with it. |
| Model2Vec `potion-base-8M` (https://huggingface.co/minishlab/potion-base-8M) by MinishLab, Copyright (c) 2024 Thomas van Dongen (the Model2Vec license line) | MIT | [models/NOTICE.md](models/NOTICE.md) (full text) | Shipped as `potion-base-8M.omlv` next to `oml.exe`, converted to oml's `.omlv` format without changes to its weights; read by the semantic search (`search.semantic`, gated by default; it never downloads the model). |
| pixelmatch (https://github.com/mapbox/pixelmatch), Copyright (c) Mapbox | ISC | [pixelmatch-LICENSE.txt](licenses/pixelmatch-LICENSE.txt) | Its colour distance and anti-aliasing test, ported to C# in `src/Qa/QaPixelMatch.cs` for `expect screenshot` of `oml browser` (see `src/Qa/PIXELMATCH-NOTICE.md`). |
| OmlSearch, OmlMemory and OmlCodeMode (the author's own libraries) | MIT (as oml) | [LICENSE](LICENSE) | Vendored in `src/OmlSearch/`, `src/OmlMemory/` and `src/OmlCodeMode/` for search, project memory and `oml code`; each folder has a `VENDORED.md` with its source commit. |

`oml` uses the locally installed Service Studio assemblies. It does not ship those assemblies.
