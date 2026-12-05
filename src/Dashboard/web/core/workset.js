import { h, icon } from './dom.js';
import { store } from './store.js';
import { state, remember, setModule } from './state.js';
import { api } from './api.js';
import { toast, fileName } from './ui.js';

// Modules in use: the modules the module pages work on, from any source ("Get modules" page). Kept in the browser
// (store 'workset'). Pages read it through this singleton:
//   list()                  -> [{ path, name, role, source }], a copy, in the order the modules were added
//   add(path, source, role) adds a module, or updates its source (and its role when one is given)
//   remove(path), setRole(path, role), clear()
//   onChange(fn)            calls fn(list()) after every change; returns the function that stops it (pass it to onLeave)
//   sourceLine(m)           a few words: where the module came from
//   changes(), reads()      the modules by role
// role:   'change' (the agent may change it) or 'read' (read only: a producer, passed with --in).
// source: { kind, at, ... } with kind 'studio' { module } (a copy saved by oml pull), 'folder' { folder },
//         'package' { file } (extracted from an .oap), 'drop' { file } (uploaded), 'path' {}.
// Paths compare without case, as Windows does.
export const workset = (() => {
  const listeners = new Set();
  const same = (a, b) => String(a).toLowerCase() === String(b).toLowerCase();
  const read = () => store.get('workset', []).filter(m => m && typeof m.path === 'string');
  const save = list => { store.set('workset', list); for (const fn of [...listeners]) { try { fn(list.map(m => ({ ...m }))); } catch { /* a page that is gone */ } } };
  const ws = {
    list: () => read().map(m => ({ ...m })),
    add(path, source, role) {
      const list = read();
      const found = list.find(m => same(m.path, path));
      const src = { kind: 'path', ...(source || {}), at: new Date().toISOString() };
      if (found) { found.source = src; if (role) found.role = role; }
      else list.push({ path, name: fileName(path).replace(/\.oml$/i, ''), role: role === 'read' ? 'read' : 'change', source: src });
      remember(path);
      save(list);
    },
    remove(path) { save(read().filter(m => !same(m.path, path))); },
    setRole(path, role) { const list = read(); const m = list.find(x => same(x.path, path)); if (m) { m.role = role === 'read' ? 'read' : 'change'; save(list); } },
    clear() { save([]); },
    onChange(fn) { listeners.add(fn); return () => listeners.delete(fn); },
    changes: () => ws.list().filter(m => m.role !== 'read'),
    reads: () => ws.list().filter(m => m.role === 'read'),
    sourceLine(m) {
      const s = m.source || {};
      switch (s.kind) {
        case 'studio': return `Copied from Service Studio (${s.module || m.name})`;
        case 'folder': return 'From a folder';
        case 'package': return `From the package ${fileName(s.file)}`;
        case 'drop': return 'Uploaded';
        default: return 'Chosen file';
      }
    },
  };
  return ws;
})();

// The .oml files in the folder the dashboard started in (its project), leaving out oml's own copies under .oml\.
export async function folderModules() {
  const folder = state.info && (state.info.project || state.info.folder);
  if (!folder) return [];
  const data = await api('modules/folder', { folder });
  return (data.files || []).filter(f => f.kind === 'oml' && !/[\\/]\.oml[\\/]/i.test(f.path));
}

// When no module is picked yet: never a dead end. "Use the N modules in this folder" (one click: they join the
// modules in use) and "Get modules" for the other sources. onDone(list) runs after the folder's modules were added.
export function noModules(onDone, what = 'This page reads a module') {
  const use = h('button', { class: 'button primary', type: 'button', hidden: true }, icon('folder'), 'Use the modules in this folder');
  const box = h('div', { class: 'empty', role: 'status' }, h('p', { class: 'empty-title' }, 'No module yet'),
    h('p', { class: 'muted' }, what),
    h('div', { class: 'empty-actions' }, use, h('a', { class: 'button', href: '#/modules' }, icon('modules'), 'Get modules')));
  folderModules().then(list => {
    if (!list.length) return;
    use.replaceChildren(icon('folder'), list.length === 1 ? `Use ${list[0].name}` : `Use the ${list.length} modules in this folder`);
    use.hidden = false;
    use.onclick = () => {
      for (const f of list) workset.add(f.path, { kind: 'folder', folder: state.info.project || state.info.folder });
      if (!state.module) setModule(list[0].path);
      toast(list.length === 1 ? `${list[0].name} added` : `${list.length} modules added`);
      if (onDone) onDone(workset.list());
    };
  }).catch(() => { /* Get modules still works */ });
  return box;
}
