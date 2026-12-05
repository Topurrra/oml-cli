import { h, add } from '../core/dom.js';
import { store } from '../core/store.js';
import { api, need } from '../core/api.js';
import { task, reportView, dropZone, readFiles, toast } from '../core/ui.js';
import { workset, noModules } from '../core/workset.js';
import { onLeave } from '../core/lifecycle.js';
import { section, tabs, actionButton, iconButton } from '../core/table.js';
import { pathPicker, choosePath } from '../core/picker.js';

// Architecture: options (folded: a layers file picked with the picker, a switch for the JSON download, and after the
// first page one switch per application), where the modules come from (modules in use, picked folders, dropped files),
// then the page. Nothing is typed.
export default {
  render(main) {
    const out = h('div', { class: 'stack' });
    const layers = pathPicker({ label: 'Layers file', mode: 'file', types: ['json'], key: 'arch-layers-file', clear: true, placeholder: 'None: oml guesses the layers' });
    const json = h('input', { type: 'checkbox', id: 'arch-json', role: 'switch', class: 'switch', checked: store.get('arch-json', false) });
    json.addEventListener('change', () => store.set('arch-json', json.checked));
    // The applications of the last page made without a filter: one switch each, all on. Off ones are left out (--app).
    let allApps = [];
    const appBox = h('div', { class: 'arch-apps' }, h('p', { class: 'hint' }, 'Make the page once; its applications show here as switches.'));
    const chosenApps = () => allApps.length ? [...appBox.querySelectorAll('input:checked')].map(i => i.value) : [];
    const options = () => {
      const apps = chosenApps();
      return { apps: apps.length && apps.length < allApps.length ? apps : [], layers: layers.value() || undefined, json: json.checked };
    };
    const drawApps = list => {
      if (!list.length) return;
      allApps = list;
      appBox.replaceChildren(h('div', { class: 'cfg-many arch-app-list', role: 'group', 'aria-label': 'Applications' }, list.map((name, i) => {
        const id = 'arch-app-' + i;
        return h('label', { class: 'check inline', for: id }, h('input', { type: 'checkbox', id, value: name, checked: true }), name);
      })), h('p', { class: 'hint' }, 'Turn one off, then make the page again.'));
    };
    let last = null;
    const show = data => {
      if (!data) return;
      if (!options().apps.length) drawApps(data.applications || []);
      add(out, reportView(data, 'Architecture page', 'architecture'));
      out.scrollIntoView({ block: 'start' });
    };
    let busy = false;
    const make = async (button, body, label) => {
      if (busy) { toast('A page is being made. Wait for it to finish.'); return; }
      busy = true;
      last = { button, body, label };
      try { show(await task(button, out, label, async () => need(await api('architecture', { ...body, ...options() })))); }
      finally { busy = false; }
    };

    const fromSet = box => {
      const list = h('ul', { class: 'checklist' });
      const run = actionButton('architecture', 'Make the page', () => {
        const paths = workset.list().map(m => m.path);
        if (!paths.length) { toast('No modules in use yet. Add some on Get modules.'); return; }
        make(run, { in: paths }, `Reading ${paths.length} modules…`);
      }, { primary: true });
      const empty = h('div');
      const draw = () => {
        const set = workset.list();
        list.replaceChildren(...set.map(m => h('li', {}, h('strong', {}, m.name), ' ', h('span', { class: 'tiny muted mono', text: m.path }))));
        empty.replaceChildren(set.length ? '' : noModules(null, 'The page reads your modules'));
        run.disabled = !set.length;
      };
      onLeave(workset.onChange(draw));
      draw();
      add(box, empty, list, h('div', { class: 'toolbar' }, run));
    };
    const fromFolder = box => {
      let folders = store.get('arch-folders', []);
      const list = h('ul', { class: 'inuse-list' });
      const draw = () => {
        store.set('arch-folders', folders);
        list.replaceChildren(...(folders.length ? folders.map(f => h('li', { class: 'inuse-row' }, h('code', { text: f }),
          iconButton('trash', 'Remove ' + f, () => { folders = folders.filter(x => x !== f); draw(); }, { small: true })))
          : [h('li', { class: 'muted small inuse-empty' }, 'No folder yet.')]));
        run.disabled = !folders.length;
      };
      const addFolder = actionButton('folder', 'Add a folder', async () => {
        const f = await choosePath({ title: 'A folder with .oap or .oml files', mode: 'folder' });
        if (f && !folders.some(x => x.toLowerCase() === f.toLowerCase())) { folders = [...folders, f]; draw(); }
      }, { small: true });
      const run = actionButton('architecture', 'Make the page', () => make(run, { in: folders }, 'Reading the modules…'), { primary: true });
      draw();
      add(box, list, h('div', { class: 'toolbar' }, addFolder, run), h('p', { class: 'hint' }, 'Subfolders count too.'));
    };
    const fromFiles = box => add(box, dropZone('.oap,.oml', 'Drop .oap or .oml files: the page is made at once', async files => {
      make(null, { files: await readFiles(files, ['.oap', '.oml']) }, 'Uploading and reading the modules…');
    }));

    const source = section('Modules', { key: 'arch-source' });
    add(source.body, tabs([
      { id: 'set', label: 'Modules in use', icon: 'modules', render: fromSet },
      { id: 'folder', label: 'Folders', icon: 'folder', render: fromFolder },
      { id: 'files', label: 'Drop files', icon: 'upload', render: fromFiles },
    ], { key: 'arch-source', label: 'Where the modules come from' }).el);

    const again = actionButton('refresh', 'Make the page again', () => { if (last) make(last.button, last.body, last.label); else toast('Make a page first, below.'); }, { small: true });
    const opts = section('Options', { key: 'arch-options', open: false });
    add(opts.body,
      h('div', { class: 'opt-row' }, h('div', {}, h('strong', {}, 'Applications'), h('p', { class: 'hint' }, 'Which applications the page shows')), appBox),
      h('div', { class: 'opt-row' }, h('div', {}, h('strong', {}, 'Layers'), h('p', { class: 'hint' }, 'A file that names each module\'s layer')), layers.el),
      h('div', { class: 'opt-row' }, h('label', { for: 'arch-json' }, h('strong', {}, 'JSON download'), h('span', { class: 'hint block' }, 'Offer the page\'s data as JSON too')), json),
      h('div', { class: 'toolbar' }, again));

    add(main, opts.el, source.el, out);
  },
};
