// The folder and file picker of every page. A browser cannot give a page the real path of a local folder, so the
// dashboard serves a read-only listing (GET fs, DashboardFiles.cs) and this popup browses it: places on the left (this
// project, recent folders, Desktop, Documents, the drives), the folder's subfolders (and files of the asked kinds) on
// the right. It starts at the last folder used. Nothing is typed, nothing is written.
import { h, add, icon } from './dom.js';
import { api } from './api.js';
import { store } from './store.js';
import { state } from './state.js';
import { popup } from './popup.js';
import { errorBox, fileName, toast, bytes } from './ui.js';
import { workset } from './workset.js';

const RECENT = 8;
const remember = folder => {
  store.set('picker-last', folder);
  store.set('picker-recent', [folder, ...store.get('picker-recent', []).filter(f => f.toLowerCase() !== folder.toLowerCase())].slice(0, RECENT));
};
const folderOf = p => String(p || '').replace(/[\\/][^\\/]*\.[A-Za-z0-9]+$/, '');

// opts: { title, mode: 'folder' | 'file', types: ['oml'] (file kinds to show and pick), start }. Resolves to the chosen
// path, or null when the popup is closed without a choice.
export function choosePath(opts = {}) {
  const mode = opts.mode || 'folder';
  const types = opts.types || [];
  return new Promise(resolve => {
    let chosen = null;
    let current = null;
    const places = h('nav', { class: 'picker-places', 'aria-label': 'Places' });
    const crumb = h('div', { class: 'picker-crumb' });
    const filter = h('input', { type: 'search', class: 'picker-filter', placeholder: 'Filter this folder', 'aria-label': 'Filter this folder', autocomplete: 'off', spellcheck: 'false' });
    const hidden = h('input', { type: 'checkbox', id: 'picker-hidden-' + Date.now() });
    const list = h('ul', { class: 'picker-list', 'aria-label': 'Folder contents' });
    const status = h('div', { 'aria-live': 'polite' });
    const up = h('button', { class: 'icon-button small', type: 'button', 'aria-label': 'Up one folder', title: 'Up one folder' }, icon('prev'));
    const pick = h('button', { class: 'button primary', type: 'button', disabled: true }, mode === 'folder' ? 'Choose this folder' : 'Choose a file');
    const cancel = h('button', { class: 'button', type: 'button' }, 'Cancel');
    const body = h('div', { class: 'picker' }, places,
      h('div', { class: 'picker-main' },
        h('div', { class: 'picker-bar' }, up, crumb),
        h('div', { class: 'picker-bar' }, filter, h('label', { class: 'check inline small', for: hidden.id }, hidden, 'Hidden')),
        status, list));
    const p = popup(opts.title || (mode === 'folder' ? 'Choose a folder' : 'Choose a file'), body, { wide: true, actions: [cancel, pick], onClose: () => resolve(chosen) });
    cancel.addEventListener('click', () => p.close());
    pick.addEventListener('click', () => { if (mode === 'folder' && current) { chosen = current.path; remember(current.path); p.close(); } });

    const entry = (iconName, label, sub, onclick, cls) => h('li', {}, h('button', { type: 'button', class: 'picker-entry' + (cls ? ' ' + cls : ''), onclick }, icon(iconName), h('span', { class: 'picker-name' }, label), sub ? h('span', { class: 'tiny muted' }, sub) : null));
    const applyFilter = () => {
      const q = filter.value.trim().toLowerCase();
      list.querySelectorAll('li').forEach(li => { li.hidden = !!q && !li.textContent.toLowerCase().includes(q); });
    };
    filter.addEventListener('input', applyFilter);
    filter.addEventListener('keydown', e => {
      if (e.key !== 'Enter') return;
      e.preventDefault();
      const first = [...list.querySelectorAll('li:not([hidden]) button')][0];
      if (first) first.click();
    });

    async function open(path) {
      status.replaceChildren();
      let data;
      try { data = await api('fs?path=' + encodeURIComponent(path) + (types.length ? '&types=' + types.join(',') : '') + (hidden.checked ? '&hidden=1' : '')); }
      catch (e) { status.replaceChildren(errorBox(e)); return; }
      current = data;
      pick.disabled = mode !== 'folder';
      up.disabled = !data.parent;
      up.onclick = () => data.parent && open(data.parent);
      crumb.replaceChildren(h('code', { text: data.path }));
      filter.value = '';
      const folders = (data.folders || []).map(f => entry('folder', f.name, f.link ? 'link' : '', () => open(f.path)));
      const files = (data.files || []).map(f => entry('dif', f.name, bytes(f.bytes), () => { chosen = f.path; remember(data.path); p.close(); }, 'file'));
      list.replaceChildren(...folders, ...files);
      if (!folders.length && !files.length) add(list, h('li', { class: 'muted small picker-none' }, mode === 'file' ? `No subfolder and no ${types.map(t => '.' + t).join(', ')} file here.` : 'No subfolder here.'));
      const firstButton = list.querySelector('button');
      (firstButton || filter).focus({ preventScroll: true });
    }
    hidden.addEventListener('change', () => current && open(current.path));

    // The places, then the start folder: the asked one, the last one used, else this project.
    (async () => {
      let data = { places: [] };
      try { data = await api('fs'); } catch (e) { status.replaceChildren(errorBox(e)); }
      const recent = store.get('picker-recent', []);
      const group = (title, items) => items.length ? h('div', { class: 'picker-group' }, h('p', { class: 'picker-group-title' }, title),
        h('ul', {}, items.map(i => h('li', {}, h('button', { type: 'button', class: 'picker-place', title: i.path, onclick: () => open(i.path) }, icon(i.icon), i.label))))) : null;
      const mark = { project: 'home', start: 'folder', recent: 'folder', desktop: 'folder', documents: 'folder', home: 'home', drive: 'modules' };
      add(places,
        group('Places', (data.places || []).filter(x => x.kind !== 'drive' && x.kind !== 'recent').map(x => ({ label: x.label, path: x.path, icon: mark[x.kind] || 'folder' }))),
        group('Recent', [...recent.map(r => ({ label: fileName(r) || r, path: r, icon: 'folder' })),
          ...(data.places || []).filter(x => x.kind === 'recent' && !recent.some(r => r.toLowerCase() === x.path.toLowerCase())).map(x => ({ label: x.label, path: x.path, icon: 'folder' }))]),
        group('Drives', (data.places || []).filter(x => x.kind === 'drive').map(x => ({ label: x.label, path: x.path, icon: 'modules' }))));
      const start = opts.start ? folderOf(opts.start) : store.get('picker-last', '') || data.project || (state.info && state.info.project) || '';
      if (start) await open(start); else status.replaceChildren(h('p', { class: 'muted small' }, 'Pick a place on the left.'));
      // A remembered folder that is gone: start from this project instead, without an error box.
      if (!current && start !== data.project && data.project) await open(data.project);
    })();
  });
}

let pickerCount = 0;

// A path field without typing: the chosen path (or a placeholder) and a Choose button that opens the picker.
// opts: { label, mode, types, value, placeholder, key (remembers the choice), onChange(path), clear (show a clear button) }.
// Returns { el, value(), set(path) }.
export function pathPicker(opts = {}) {
  const id = 'pick-' + (++pickerCount);
  let value = opts.value !== undefined ? opts.value : (opts.key ? store.get(opts.key, '') : '');
  const shown = h('span', { class: 'path-value', id });
  const choose = h('button', { class: 'button small', type: 'button', 'aria-describedby': id }, icon('folder'), value ? 'Change' : (opts.mode === 'file' ? 'Choose a file' : 'Choose a folder'));
  const clear = opts.clear ? h('button', { class: 'icon-button small', type: 'button', 'aria-label': 'Clear ' + (opts.label || 'the path'), title: 'Clear' }, icon('close')) : null;
  const draw = () => {
    shown.replaceChildren(value ? h('code', { text: value }) : h('span', { class: 'muted' }, opts.placeholder || 'Nothing chosen'));
    choose.replaceChildren(icon('folder'), value ? 'Change' : (opts.mode === 'file' ? 'Choose a file' : 'Choose a folder'));
    if (clear) clear.hidden = !value;
  };
  const set = (path, quiet) => { value = path || ''; if (opts.key) store.set(opts.key, value); draw(); if (!quiet && opts.onChange) opts.onChange(value); };
  choose.addEventListener('click', async () => {
    const path = await choosePath({ title: opts.title || opts.label, mode: opts.mode, types: opts.types, start: value || undefined });
    if (path) set(path);
  });
  if (clear) clear.addEventListener('click', () => set(''));
  draw();
  const el = h('div', { class: 'path-picker' }, opts.label ? h('span', { class: 'path-label' }, opts.label) : null, shown, h('span', { class: 'path-actions' }, choose, clear));
  return { el, value: () => value, set };
}

// The project a page reads (Agent activity, Memories, What changed): this project unless another folder was picked.
// value() is '' for this project, so the server uses where the dashboard started.
export function projectPicker(key, onChange) {
  const here = (state.info && (state.info.project || state.info.folder)) || '';
  const saved = store.get(key, '');
  const p = pathPicker({ label: 'Project', mode: 'folder', value: saved || here, title: 'Choose a project folder',
    onChange: path => { store.set(key, path && path.toLowerCase() !== here.toLowerCase() ? path : ''); if (onChange) onChange(path); } });
  return { el: p.el, value: () => { const v = p.value(); return v && v.toLowerCase() !== here.toLowerCase() ? v : ''; }, set: p.set };
}

// The module of a page (Check, Impact): the modules in use as a list, a file picked with the picker, or every module of
// a folder (they join the modules in use). onPick(path) runs on every choice. Returns { el, value(), refresh() }.
export function moduleChooser(opts = {}) {
  const id = 'module-choice-' + (++pickerCount);
  const select = h('select', { id, class: 'module-select' });
  const fileButton = h('button', { class: 'button small', type: 'button' }, icon('folder'), 'Choose a file');
  const folderButton = h('button', { class: 'button small', type: 'button' }, icon('modules'), 'From a folder');
  const note = h('div', { 'aria-live': 'polite' });
  let current = opts.value || state.module || '';
  const fill = () => {
    const paths = [...new Set([current, ...workset.list().map(m => m.path)].filter(Boolean))];
    if (!current && paths.length) current = paths[0];
    select.replaceChildren(...(paths.length ? paths.map(p => h('option', { value: p, title: p }, fileName(p).replace(/\.oml$/i, ''))) : [h('option', { value: '' }, 'No module yet: choose a file or a folder')]));
    select.disabled = !paths.length;
    if (current) select.value = current;
  };
  const choose = path => { current = path; fill(); if (opts.onPick) opts.onPick(path); };
  select.addEventListener('change', () => { if (select.value) choose(select.value); });
  fileButton.addEventListener('click', async () => {
    const path = await choosePath({ title: 'Choose a module (.oml)', mode: 'file', types: ['oml'], start: current || undefined });
    if (!path) return;
    workset.add(path, { kind: 'folder', folder: folderOf(path) });
    choose(path);
  });
  folderButton.addEventListener('click', async () => {
    const folder = await choosePath({ title: 'Choose a folder with modules', mode: 'folder', start: current || undefined });
    if (!folder) return;
    note.replaceChildren(h('p', { class: 'muted small' }, 'Listing the folder…'));
    let data;
    try { data = await api('modules/folder', { folder }); } catch (e) { note.replaceChildren(errorBox(e)); return; }
    const omls = (data.files || []).filter(f => f.kind === 'oml' && !/[\\/]\.oml[\\/]/i.test(f.path));
    if (!omls.length) { note.replaceChildren(h('p', { class: 'message warn' }, 'No .oml file in ', h('code', { text: folder }), ' or its subfolders. Choose another folder.')); return; }
    omls.forEach(f => workset.add(f.path, { kind: 'folder', folder }));
    note.replaceChildren(data.stoppedEarly ? h('p', { class: 'hint' }, 'Listing stopped after 10 seconds: some modules of this folder may be missing. Choose a smaller folder.') : '');
    toast(omls.length === 1 ? `${omls[0].name} added` : `${omls.length} modules added to Modules in use`);
    choose(omls[0].path);
  });
  fill();
  const el = h('div', { class: 'module-chooser' },
    h('label', { for: id, class: opts.label ? 'path-label' : 'sr-only' }, opts.label || 'Module'),
    h('div', { class: 'row' }, h('div', { class: 'grow' }, select), fileButton, folderButton), note);
  return { el, value: () => current, set: choose, refresh: fill };
}
