// Get modules: the modules in use (the list every module page works on), then where to get more: Service Studio, a
// folder picked with the folder picker, or dropped files. A package (.oap) shows its modules and extracts them on a click.
import { h, add, icon } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, toast, bytes, fileName, pullWarning, dropZone, readFiles, CONNECT_NOTE } from '../core/ui.js';
import { onLeave } from '../core/lifecycle.js';
import { workset } from '../core/workset.js';
import { tabs, actionButton, iconButton } from '../core/table.js';
import { pathPicker } from '../core/picker.js';

const ROLE = { change: 'May change', read: 'Read only' };

export default {
  async render(main) {
    const list = h('ul', { class: 'inuse-list', 'aria-label': 'Modules in use' });
    const clear = h('button', { class: 'button small', type: 'button' }, icon('trash'), 'Remove all');
    clear.addEventListener('click', () => { if (confirm('Remove every module from the list? The files stay.')) workset.clear(); });
    const count = h('span', { class: 'count' });
    const drawSet = () => {
      const set = workset.list();
      count.textContent = String(set.length);
      clear.hidden = set.length < 2;
      list.replaceChildren(...(set.length ? set.map(m => {
        const id = 'role-' + m.path.replace(/\W/g, '-');
        const role = h('select', { id, class: 'small', onchange: e => workset.setRole(m.path, e.target.value) }, Object.entries(ROLE).map(([v, t]) => h('option', { value: v }, t)));
        role.value = m.role;
        return h('li', { class: 'inuse-row' },
          h('div', { class: 'inuse-name' }, h('strong', {}, m.name), h('span', { class: 'tiny muted mono', text: m.path })),
          h('span', { class: 'tiny muted inuse-source' }, workset.sourceLine(m)),
          h('label', { for: id, class: 'sr-only' }, 'Role of ' + m.name), role,
          iconButton('trash', 'Remove ' + m.name, () => workset.remove(m.path), { small: true }));
      }) : [h('li', { class: 'muted small inuse-empty' }, 'None yet. Get them below.')]));
    };
    onLeave(workset.onChange(drawSet));
    drawSet();
    add(main, h('section', { class: 'card', 'aria-labelledby': 'inuse-title' },
      h('div', { class: 'card-head' }, h('h2', { id: 'inuse-title' }, 'Modules in use ', count), clear),
      list, h('p', { class: 'hint' }, 'Read only: an agent reads it but does not change it. Removing keeps the file.')),
    h('section', { class: 'card', 'aria-labelledby': 'get-title' }, h('h2', { id: 'get-title' }, 'Get modules'),
      tabs([
        { id: 'studio', label: 'Service Studio', icon: 'modules', render: studioTab },
        { id: 'folder', label: 'Folder', icon: 'folder', render: folderTab },
        { id: 'drop', label: 'Drop files', icon: 'upload', render: dropTab },
      ], { key: 'modules-source', label: 'Where the modules come from' }).el));
  },
};

// A list of modules with a checkbox each, and one button that adds the checked ones.
function pickList(items, source) {
  const boxes = items.map(item => {
    const id = 'pick-' + Math.random().toString(36).slice(2);
    const usable = item.path && /\.oml$/i.test(item.path);
    return { item, box: h('input', { type: 'checkbox', id, checked: usable, disabled: !usable }), id, usable };
  });
  const addButton = actionButton('plus', 'Use these', () => {
    const chosen = boxes.filter(b => b.box.checked);
    if (!chosen.length) { toast('Check at least one module.'); return; }
    chosen.forEach(b => workset.add(b.item.path, typeof source === 'function' ? source(b.item) : source));
    toast(`Added ${chosen.length} module${chosen.length > 1 ? 's' : ''}`);
  }, { primary: true, small: true });
  return h('div', { class: 'stack-tight' },
    h('ul', { class: 'checklist', 'aria-label': 'Modules' }, boxes.map(b => h('li', {},
      h('label', { class: 'check', for: b.id }, b.box, h('span', {}, h('strong', {}, b.item.name), ' ', h('span', { class: 'tiny muted' }, b.item.note || '')))))),
    addButton);
}

// An .oap: `app list` on a click, then `app extract` into a new work folder on another click.
function packageView(file, out) {
  const show = actionButton('eye', 'Show modules', async () => {
    const data = await task(show, out, `Reading ${fileName(file)}…`, async () => need(await api('modules/app', { path: file })));
    if (!data) return;
    const modules = (data.output && data.output.modules) || [];
    const extracted = h('div');
    const extract = actionButton('download', 'Extract', async () => {
      const r = await task(extract, extracted, 'Extracting…', async () => need(await api('modules/extract', { path: file })));
      if (!r) return;
      const files = ((r.output && r.output.extracted) || []).map(f => ({ name: f.name, path: f.path, note: bytes(f.size) }));
      add(extracted, pickList(files, { kind: 'package', file }), cli(r.cli));
    }, { primary: true, small: true });
    add(out, h('p', { class: 'small' }, `${modules.length} module${modules.length === 1 ? '' : 's'}: ${modules.map(m => m.name).join(', ')}`), extract, extracted, cli(data.cli));
  }, { small: true, aria: 'Show the modules of ' + fileName(file) });
  return show;
}

function studioTab(body) {
  const out = h('div', { class: 'stack', 'aria-live': 'polite' });
  const show = actionButton('search', 'Show open modules', async () => {
    const data = await task(show, out, 'Asking Service Studio…', async () => need(await api('studio')));
    if (!data) { out.prepend(h('div', { class: 'message info' }, 'In Service Studio: Edit > MCP Server > Start MCP server. Then try again.')); return; }
    const apps = (data.output && data.output.apps) || [];
    if (!apps.some(a => a.isOpen)) { add(out, h('p', { class: 'muted' }, 'No module is open in Service Studio.'), cli(data.cli)); return; }
    const rows = apps.filter(a => a.isOpen).map(a => ({ a, box: h('input', { type: 'checkbox', id: 'ss-' + Math.random().toString(36).slice(2), checked: !a.isReference }) }));
    const result = h('div', { class: 'stack-tight' });
    const copy = actionButton('download', 'Copy the checked modules', async () => {
      const chosen = rows.filter(r => r.box.checked).map(r => r.a.name);
      if (!chosen.length) { toast('Check at least one module.'); return; }
      result.replaceChildren();
      for (const name of chosen) {
        const line = h('div');
        add(result, line);
        const r = await task(copy, line, `Copying ${name}… Approve the request in Service Studio if it asks.`, async () => need(await api('pull', { module: name }), [0, 1]));
        if (!r) continue;
        workset.add(r.path, { kind: 'studio', module: name });
        add(line, h('p', { class: 'small' }, 'Copied ', h('strong', {}, name)), pullWarning(r), cli(r.cli));
      }
    }, { primary: true });
    add(out, h('ul', { class: 'checklist', 'aria-label': 'Open modules' }, rows.map(({ a, box }) => h('li', {},
      h('label', { class: 'check', for: box.id }, box, h('strong', {}, a.name), a.isReference ? h('span', { class: 'badge' }, 'Reference') : null)))),
      copy, result, cli(data.cli));
  }, { primary: true });
  add(body, h('p', { class: 'muted small' }, 'Copies open modules to new files. Service Studio does not change.'),
    h('div', { class: 'toolbar' }, show), h('p', { class: 'hint' }, CONNECT_NOTE), out);
}

function folderTab(body) {
  const out = h('div', { class: 'stack', 'aria-live': 'polite' });
  const run = async path => {
    if (!path) return;
    const data = await task(null, out, 'Listing the folder…', () => api('modules/folder', { folder: path }));
    if (!data) return;
    const files = data.files || [];
    const omls = files.filter(f => f.kind === 'oml'), oaps = files.filter(f => f.kind === 'oap');
    add(out, files.length === 0 ? h('p', { class: 'muted' }, 'No .oml or .oap file here or below. Choose another folder.') : null,
      data.stoppedEarly ? h('p', { class: 'hint', role: 'status' }, 'Listing stopped after 10 seconds, so some files may be missing. Choose a smaller folder.') : null,
      omls.length ? h('div', { class: 'stack-tight' }, h('h3', {}, `Modules (${omls.length})`), pickList(omls.map(f => ({ name: f.name, path: f.path, note: bytes(f.bytes) })), { kind: 'folder', folder: data.folder })) : null,
      oaps.length ? h('div', { class: 'stack-tight' }, h('h3', {}, `Packages (${oaps.length})`),
        oaps.map(f => { const o = h('div', { class: 'stack-tight' }); return h('div', { class: 'panel' }, h('div', { class: 'row' }, h('strong', {}, f.name), h('span', { class: 'tiny muted' }, bytes(f.bytes)), packageView(f.path, o)), o); })) : null);
  };
  const folder = pathPicker({ label: 'Folder', mode: 'folder', key: 'modules-folder', placeholder: 'Choose a folder with .oml or .oap files', onChange: run });
  add(body, folder.el, h('p', { class: 'hint' }, 'Subfolders count too. Extracting a package never changes it.'), out);
  if (folder.value()) run(folder.value());
}

function dropTab(body) {
  const out = h('div', { class: 'stack', 'aria-live': 'polite' });
  let busy = false;
  add(body, dropZone('.oml,.oap', 'Drop .oml or .oap files', async files => {
    if (busy) { toast('Wait for the files before to finish.'); return; }
    busy = true;
    try {
      const data = await task(null, out, 'Uploading…', async () => api('modules/upload', { files: await readFiles(files, ['.oml', '.oap']) }));
      if (!data) return;
      const omls = (data.files || []).filter(f => f.kind === 'oml');
      omls.forEach(f => workset.add(f.path, { kind: 'drop', file: f.name }));
      add(out, omls.length ? h('div', { class: 'message' }, `Added ${omls.length} module${omls.length > 1 ? 's' : ''}: ${omls.map(f => f.name).join(', ')}.`) : null,
        (data.files || []).filter(f => f.kind === 'oap').map(f => { const o = h('div', { class: 'stack-tight' }); return h('div', { class: 'panel' }, h('div', { class: 'row' }, h('strong', {}, f.name), packageView(f.path, o)), o); }));
    } finally { busy = false; }
  }), h('p', { class: 'hint' }, 'Dropped files are kept in the dashboard\'s work folder.'), out);
}
