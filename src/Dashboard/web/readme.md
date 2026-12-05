# oml dashboard web front end

Plain JavaScript, ES modules, no build step, no CDN, no dependency. Served by `oml dashboard`
from embedded resources (`src/Dashboard/Dashboard.cs`, `src/OmlCli.csproj`); the server refuses anything
deeper than one folder level. CSP is `script-src 'self'`: no inline scripts, no eval. A Debug build of oml
serves these files from this folder instead, so a change shows on reload (`oml-dashboard-dev` in `.claude/launch.json`).

The dashboard is for looking; it changes very little. The only actions that make something are the Developer
tools (fonts and images), Architecture, Impact (it builds the application map of the picked module's folder and the
report), Settings (`oml config set` one setting at a time, `oml config preset` after a preview, `oml config init`,
always with `--dir` of the project picked on the page) and an edit on Memories (`oml memory add --supersedes`,
`oml memory retract`, behind `memory.write`); Get modules copies modules into the work folder; What changed
(`pages/watch.js`) shows the last `oml watch` report and runs `oml watch`. The Clear buttons (`core/logs.js`) delete
oml's own logs by an allow-list key the server knows (`usage`, `code`): the page never sends a file path.
No page has a field for a typed path: folders and files come from the folder picker (`core/picker.js`).

## Structure

- `main.js`: the shell: starts the router, the sidebar (from `nav.js`) and the global controls.
- `nav.js`: the sidebar: ordered groups and page ids. The only place to change it; remove an id to hide a page.
- `core/`: shared machinery, no page logic: `dom.js` (h/add/icon), `api.js`, `store.js`, `state.js`,
  `router.js` (also sends old addresses of removed pages to where the thing is now), `workset.js` (Modules in use),
  `ui.js`, `viewer.js`, `markdown.js`, `lifecycle.js`, and:
  - `table.js`: the widgets every page uses: `dataTable` (search, filters, click-to-sort, pages, fixed column
    widths, a detail row per row), `section` (a card that folds and remembers it), `tabs`, `iconButton` and
    `actionButton`. A new table or card uses these, so every page looks and works the same.
  - `picker.js`: the folder and file picker (`choosePath`, a popup over the read-only `GET /api/fs`), `pathPicker`
    (a path without typing), `projectPicker` and `moduleChooser` (Check and Impact).
  - `popup.js`: one popup for every page (`popup`, `textPopup`, `formPopup`) and `oneLine` (a long text in a table
    cell: one line, the rest in a popup).
- `pages/<id>.js`: one file per page, each exports `{ render(main, ctx) }`. Pages are registered in `pages/index.js`
  with `{ id, group, title, description, icon, load }`: the sidebar and title bar need no page code, and a page's code
  loads the first time it is opened (`load()` is a dynamic import). Work with agents (`agents`) shows the `recipes`
  (the three ready prompts) and `dif` pages as tabs; Agent activity shows `afk` as its Last session tab. Those stay
  registered and reachable by URL (`#/recipes`, `#/dif`, also with `?selftest=1`, `#/afk`).
- `core/format.js`: the one number and time format, and the provenance line (`prov`). No page polls: a page that
  shows a file that changes reads it again on `visibilitychange` or a button.
- `data/cookbook.js`: command examples (only its setup-check names are shown now).
- Developer tools: `tools-assets.js` (Images and Fonts to WOFF2: they upload to the server), `tools.js` and
  `tools-more.js` (text tools, browser only), `tools-ui.js` (their small form helpers and the size limit),
  `regex-worker.js` (the Regex tester runs here and is stopped after 1.5 s).

## Rules

- No new dependency, no framework, no inline scripts. Everything a page needs comes through imports.
- Keep each file under 400 lines; most pages under 250. Short labels, one-line descriptions, details behind a click.
- Buttons are icons when the icon is clear (refresh, search, open, download, copy, delete); the label goes in
  `aria-label` and `title`. Form actions with no clear icon keep a word.
- A tool that takes text limits its size (`tooLong`); a drop checks types and sizes (`readFiles`), and the server
  checks the content of fonts and images again.
- `tests/dashboard-check.ps1` verifies the sidebar matches `nav.js`, every web file is served, traversal is
  refused, the removed endpoints answer 404, and the self-tests run in the page (dif, settings, and on Developer
  tools: every tool opens and the shared table pages, searches, filters and sorts).
