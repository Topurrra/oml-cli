// Work with agents > Config: the project settings in .oml/oml-config.json, the profile agents follow. A project picker
// (where the dashboard started, the recent projects oml keeps, or another folder) chooses the file; every change goes to
// that project with --dir. Presets (oml config preset) change several settings after a preview. Every setting of
// `oml config show`, grouped, with the right control for its kind; a change is saved at once with `oml config set`,
// which checks it (kind, range, locked). Each setting shows where its value comes from (Default, Global, Project) and a
// change is written to the project or, by choice, to the per-user global file (scope: global; Global when no project is open).
// Logins and tokens are never settings, so none can be typed here.
import { h, add, icon } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, toast, errorBox } from '../core/ui.js';
import { store } from '../core/store.js';
import { section, iconButton, actionButton } from '../core/table.js';

const GROUPS = [
  ['ui', 'Screens and UI', 'What the app supports: agents design and test only these.'],
  ['checks', 'Checks agents run', 'Steps an agent runs on a change before it reports.'],
  ['ask', 'Questions agents ask', 'Off: the agent decides from the other settings and says what it did.'],
  ['autoApprove', 'Without asking', 'On: the agent runs these without your yes. Entity data is never deleted.'],
  ['commands', 'Commands oml may run', 'Off: oml refuses the command, and the agent leaves the step to you.'],
  ['project', 'Project and servers', 'Addresses and names. Logins and tokens stay in environment variables, never here.'],
  ['habits', 'Agent habits', 'Code mode, memory, docs and the application map.'],
  ['hooks', 'Hooks', 'Guards the agent hooks apply (oml hooks install).'],
  ['more', 'Apply, migrate and output', null],
  ['performance', 'Speed', 'Warm workers keep Service Studio loaded between commands.'],
];
const groupOf = key => {
  const head = key.split('.')[0];
  if (['ui', 'checks', 'ask', 'autoApprove', 'commands', 'hooks', 'performance'].includes(head)) return head;
  if (['app', 'author', 'outsystems', 'browser'].includes(head)) return 'project';
  if (['code', 'memory', 'docs', 'map'].includes(head)) return 'habits';
  return 'more';
};
const label = key => {
  const last = key.includes('.') ? key.split('.').slice(1).join('.') : key;
  const words = { Ui: 'UI', Url: 'URL', Mcp: 'MCP', Odc: 'ODC', Rtl: 'RTL', Api: 'API', Dev: 'DEV' };
  return last.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/^./, c => c.toUpperCase()).split(' ').map(w => words[w] || w).join(' ');
};
const ANOTHER = '*another';
const SOURCES = { default: 'Default', global: 'Global', project: 'Project', env: 'Variable' };

export default {
  id: 'config', group: 'Agents', title: 'Project settings', icon: 'settings',
  description: 'The settings in .oml/oml-config.json: what agents do, skip and ask in a project you pick.',
  async render(main) {
    const picker = h('select', { id: 'cfg-project' });
    const other = h('input', { type: 'text', id: 'cfg-dir', class: 'code', placeholder: 'Path of a project folder', spellcheck: 'false' });
    const openButton = actionButton('folder', 'Open', () => openOther(), { small: true });
    const otherRow = h('div', { class: 'toolbar cfg-other', hidden: true }, h('label', { for: 'cfg-dir', class: 'sr-only' }, 'Project folder'), h('div', { class: 'grow' }, other), openButton);
    const otherOut = h('div');
    const picked = h('div', { class: 'cfg-picked', 'aria-live': 'polite' });
    const filter = h('input', { type: 'search', id: 'cfg-filter', placeholder: 'Search settings', autocomplete: 'off' });
    const summaryBox = h('div');
    const status = h('div');
    const scopeSel = h('select', { id: 'cfg-scope' }, h('option', { value: 'project' }, 'This project'), h('option', { value: 'global' }, 'Global (every project)'));
    scopeSel.addEventListener('change', () => { if (current) picked.querySelector('.cfg-where').textContent = whereText(); });
    const presetBox = h('div');
    const body = h('div', { class: 'stack' });
    const reload = iconButton('refresh', 'Read the settings again', () => load(), { primary: true });
    other.addEventListener('keydown', e => { if (e.key === 'Enter') openOther(); });
    add(main,
      h('section', { class: 'card cfg-project' },
        h('div', { class: 'toolbar' }, h('label', { for: 'cfg-project', class: 'cfg-name' }, 'Project'), h('div', { class: 'grow' }, picker), reload),
        otherRow, otherOut, picked),
      summaryBox, status, presetBox,
      h('div', { class: 'toolbar cfg-search' }, h('div', { class: 'table-search' }, icon('search'), h('label', { for: 'cfg-filter', class: 'sr-only' }, 'Search settings'), filter)), body);

    let rows = [];
    let current = null; // the picked project: { name, path, file }
    let globalFile = '';
    const scope = () => (!current || scopeSel.value === 'global') ? 'global' : 'project';
    const whereText = () => scope() === 'global' ? globalFile : (current ? current.file : '');
    let known = [];
    filter.addEventListener('input', () => {
      const q = filter.value.trim().toLowerCase();
      for (const r of rows) r.el.hidden = !!q && !(r.key + ' ' + r.about).toLowerCase().includes(q);
      body.querySelectorAll('details.section').forEach(s => { const any = [...s.querySelectorAll('.cfg-row')].some(x => !x.hidden); s.hidden = !any; if (q && any) s.open = true; });
    });

    // The known projects: where the dashboard started (when it is a project) and the recent ones, then "Another folder".
    async function listProjects(want) {
      let data = { projects: [], startFolder: '' };
      try { data = await api('projects'); } catch (e) { otherOut.replaceChildren(errorBox(e)); }
      known = data.projects || [];
      picker.replaceChildren(...known.map(p => h('option', { value: p.path }, `${p.name}${p.from === 'start' ? ' (where the dashboard started)' : ''} — ${p.path}`)),
        h('option', { value: ANOTHER }, 'Another folder…'));
      const keep = want || store.get('config-project', '');
      const match = known.find(p => p.path.toLowerCase() === String(keep).toLowerCase());
      if (match) picker.value = match.path;
      else if (keep) { picker.value = ANOTHER; other.value = keep; }
      else picker.value = known.length ? known[0].path : ANOTHER;
      if (!other.value) other.value = data.startFolder || '';
    }

    picker.addEventListener('change', () => {
      if (picker.value !== ANOTHER) { pick(known.find(p => p.path === picker.value)); return; }
      otherRow.hidden = false; other.focus();
    });

    // "Another folder": a project (here or above) opens; a folder without settings is offered oml config init.
    async function openOther() {
      const dir = other.value.trim();
      if (!dir) { other.focus(); return; }
      const data = await task(openButton, otherOut, 'Looking at the folder…', () => api('projects/check', { dir }));
      if (!data) return;
      if (data.project) { await listProjects(data.entry.path); pick(data.entry); return; }
      const init = actionButton('plus', 'Create the settings file', async () => {
        const r = await task(init, otherOut, 'Creating the settings file…', async () => need(await api('config/init', { dir: data.folder })));
        if (r && r.entry) { toast('Created ' + r.entry.file); await listProjects(r.entry.path); pick(r.entry); }
      }, { primary: true });
      otherOut.replaceChildren(h('div', { class: 'message warn cfg-not-project' }, h('strong', {}, 'Not a project yet. '),
        'There is no .oml/oml-config.json in ', h('code', { text: data.folder }), ' or above it. Create one with the defaults (',
        h('code', { text: 'oml config init' }), '):', h('div', { class: 'toolbar' }, init)));
    }

    function pick(p) {
      if (!p) return;
      current = p;
      otherRow.hidden = picker.value !== ANOTHER;
      otherOut.replaceChildren();
      store.set('config-project', p.path);
      scopeSel.value = 'project';
      picked.replaceChildren(h('p', { class: 'cfg-picked-line' }, icon('folder'), h('strong', { 'data-project': p.path }, p.name), ' ', h('code', { text: p.path })),
        h('p', { class: 'hint' }, h('label', { for: 'cfg-scope' }, 'Write changes to '), scopeSel, ' ', h('code', { class: 'cfg-where', text: whereText() }), '.'));
      return load();
    }

    async function load() {
      // No project open: the settings are the global ones, and a change is written there.
      const dir = current ? current.path : '';
      body.replaceChildren();
      const data = await task(reload, status, 'Reading the settings…', async () => need(await api(dir ? 'config?dir=' + encodeURIComponent(dir) : 'config'), [0, 1]));
      if (!data || (current ? current.path : '') !== dir) return;
      globalFile = data.globalFile || '';
      if (current) picked.querySelector('.cfg-where').textContent = whereText();
      else picked.replaceChildren(h('p', { class: 'hint' }, 'No project is open: changes are written to the global file ', h('code', { class: 'cfg-where', text: globalFile }), ', which every project uses for what its own file does not set.'));
      const o = data.output || {};
      const missing = !!current && /\(not there yet\)$/.test(o.file || '');
      summaryBox.replaceChildren(Array.isArray(data.summary) && data.summary.length
        ? h('section', { class: 'card cfg-summary' }, h('h2', {}, 'In short'), data.summary.map(line => h('p', {}, String(line)))) : '');
      status.replaceChildren();
      add(status,
        missing ? h('p', { class: 'hint' }, 'No settings file yet: these are the defaults. The first change writes ', h('code', { text: String(o.file || '').replace(/ \(not there yet\)$/, '') }), '.') : null,
        o.error ? h('div', { class: 'message error', role: 'alert' }, h('strong', {}, 'The file has a problem. '), o.error) : null,
        (o.problems || []).length ? h('div', { class: 'message warn' }, h('strong', {}, 'Ignored: '), o.problems.join(' ')) : null);
      rows = [];
      const byGroup = new Map(GROUPS.map(([id]) => [id, []]));
      for (const s of o.settings || []) byGroup.get(groupOf(s.key)).push(s);
      for (const [id, title, hint] of GROUPS) {
        const list = byGroup.get(id);
        if (!list.length) continue;
        const sec = section(title, { key: 'config-' + id, open: id === 'checks' || id === 'autoApprove' });
        const changed = list.filter(s => s.default !== null && s.default !== undefined).length;
        sec.count(changed ? `${list.length} · ${changed} changed` : list.length);
        add(sec.body, hint ? h('p', { class: 'hint cfg-group-hint' }, hint) : null, list.map(s => { const r = row(s, dir); rows.push(r); return r.el; }));
        add(body, sec.el);
      }
      add(body, cli(dir ? 'oml config show --dir ' + quote(dir) : 'oml config show'));
      await loadPresets(dir);
    }

    // Presets: a click previews (--dry-run) what changes, Apply writes it. An oml without them shows a quiet note.
    async function loadPresets(dir) {
      let data = null;
      try { data = await api(dir ? 'config/presets?dir=' + encodeURIComponent(dir) : 'config/presets'); } catch { /* shown as not available */ }
      if ((current ? current.path : '') !== dir) return;
      const o = data && data.output;
      if (!data || data.available === false || data.code !== 0 || !o || !Array.isArray(o.presets)) {
        presetBox.replaceChildren(h('p', { class: 'hint', 'data-presets': 'off' }, 'Presets are not available in this oml.'));
        return;
      }
      const sec = section('Presets', { key: 'config-presets' });
      const preview = h('div', { 'aria-live': 'polite' });
      const list = h('div', { class: 'cfg-presets', 'data-presets': 'on' }, o.presets.map(p => {
        const b = h('button', { type: 'button', class: 'cfg-preset' + (p.name === o.current ? ' current' : ''), 'aria-pressed': String(p.name === o.current) },
          h('strong', {}, p.title || p.name), p.name === o.current ? h('span', { class: 'badge ok' }, 'current') : null,
          h('span', { class: 'hint block' }, p.summary || ''));
        b.addEventListener('click', () => previewPreset(p, b, preview, dir));
        return b;
      }));
      add(sec.body, h('p', { class: 'hint cfg-group-hint' }, 'A preset sets several settings at once. Click one to see what it changes; nothing is written before Apply.'), list, preview);
      presetBox.replaceChildren(sec.el);
    }

    async function previewPreset(p, button, out, dir) {
      const name = p.title || p.name;
      const dry = await task(button, out, `Checking what ${name} changes…`, async () => need(await api('config/preset', { name: p.name, dir, scope: scope(), dryRun: true })));
      if (!dry) return;
      const o = dry.output || {};
      const changes = Object.entries(o.set || {});
      const apply = actionButton('run', 'Apply', async () => {
        const r = await task(apply, out, `Applying ${name}…`, async () => need(await api('config/preset', { name: p.name, dir, scope: scope() })));
        if (r) { toast(`${name} applied to ${(r.output && r.output.file) || dir}`); await load(); }
      }, { primary: true });
      const cancel = actionButton('close', 'Cancel', () => out.replaceChildren());
      out.replaceChildren(h('div', { class: 'message info cfg-preset-preview' },
        h('strong', {}, `${name}: `), changes.length ? `${changes.length} setting${changes.length === 1 ? '' : 's'} change in ` : 'nothing changes in ', h('code', { text: o.file || dir }), '.',
        changes.length ? h('ul', {}, changes.map(([k, v]) => h('li', {}, h('code', { text: k }), ' → ', h('code', { text: String(v) })))) : null,
        (o.unchanged || []).length ? h('p', { class: 'hint' }, `Already so: ${o.unchanged.join(', ')}.`) : null,
        (o.locked || []).length ? h('p', { class: 'hint' }, `Locked, stays as it is: ${o.locked.join(', ')}.`) : null,
        h('div', { class: 'toolbar' }, changes.length ? apply : null, cancel)));
    }

    await listProjects();
    if (picker.value !== ANOTHER) await pick(known.find(p => p.path === picker.value));
    else { otherRow.hidden = false; if (store.get('config-project', '')) await openOther(); else await load(); }

    // One setting: its name, what it does, its control, and "Default: x" with a reset when it differs.
    function row(s, dir) {
      const id = 'cfg-' + s.key.replace(/\W/g, '-');
      const note = h('span', { class: 'cfg-saved', 'aria-live': 'polite' });
      const save = async value => {
        note.textContent = 'Saving…'; note.className = 'cfg-saved';
        try {
          const r = need(await api('config/set', { key: s.key, value, dir, scope: scope() }));
          // The value as oml config stored it, shown back (it drops https:// and a path from a host, for example).
          s.value = r.output && r.output.value !== undefined ? String(r.output.value) : value;
          s.source = scope();
          note.textContent = 'Saved: ' + (s.value === '' ? '(empty)' : s.value); note.className = 'cfg-saved ok';
          toast(`${s.key} = ${s.value === '' ? '(empty)' : s.value} in ${(r.output && r.output.file) || dir}`);
          setTimeout(() => { if (note.textContent.startsWith('Saved')) note.textContent = ''; }, 5000);
          return true;
        } catch (e) {
          note.replaceChildren(); note.className = 'cfg-saved';
          add(note, errorBox(e));
          return false;
        }
      };
      const control = controlFor(s, id, save);
      const reset = s.default !== null && s.default !== undefined && !s.locked
        ? h('span', { class: 'cfg-default' }, 'Default: ', h('code', { text: s.default === '' ? '(empty)' : String(s.default) }),
          iconButton('refresh', `Set ${s.key} back to its default`, async () => { if (await save(String(s.default))) load(); }, { small: true }))
        : null;
      const el = h('div', { class: 'cfg-row' + (s.locked ? ' locked' : '') },
        h('div', { class: 'cfg-text' }, h('label', { for: id, class: 'cfg-name' }, label(s.key), ' ', h('code', { class: 'cfg-key', text: s.key }),
            h('span', { class: 'badge cfg-source', 'data-source': s.source || 'default', title: 'Where the value comes from' }, SOURCES[s.source] || 'Default')),
          h('p', { class: 'cfg-about' }, s.about), s.locked ? h('p', { class: 'hint' }, 'Locked: this guard always stays on.') : null, reset),
        h('div', { class: 'cfg-control' }, control, note));
      return { el, key: s.key, about: s.about || '' };
    }
  },
};

const quote = s => /[\s"]/.test(s) ? '"' + s.replace(/"/g, '\\"') + '"' : s;

// The control for a setting, from the choices oml config show gives: on/off is a switch, one or more of a list is a set
// of checkboxes, a few words is a row of buttons, a number range is a number box, anything else is a text box.
function controlFor(s, id, save) {
  const choices = s.choices || '';
  if (choices === 'on, off') {
    const box = h('input', { type: 'checkbox', id, role: 'switch', class: 'switch', checked: s.value === 'true', disabled: !!s.locked });
    box.addEventListener('change', async () => { if (!await save(box.checked ? 'on' : 'off')) box.checked = !box.checked; });
    return box;
  }
  const many = /^(.*) \(one or more, comma-separated\)$/.exec(choices);
  if (many) {
    const options = many[1].split(', ');
    const picked = new Set(String(s.value).split(',').map(x => x.trim()).filter(Boolean));
    const boxes = options.map(v => h('input', { type: 'checkbox', id: id + '-' + v, value: v, checked: picked.has(v) }));
    const group = h('div', { class: 'cfg-many', role: 'group', id, 'aria-label': s.key }, boxes.map((b, i) => h('label', { class: 'check inline', for: b.id }, b, options[i])));
    boxes.forEach(b => b.addEventListener('change', async () => {
      const value = boxes.filter(x => x.checked).map(x => x.value).join(',');
      if (!value) { b.checked = true; toast('Keep at least one.'); return; }
      if (!await save(value)) b.checked = !b.checked;
    }));
    return group;
  }
  const range = /^a whole number from (\d+) to (\d+)$/.exec(choices);
  if (range) {
    const input = h('input', { type: 'number', id, min: range[1], max: range[2], step: '1', value: s.value, class: 'cfg-number' });
    input.addEventListener('change', async () => { if (!input.checkValidity()) { input.reportValidity(); return; } if (!await save(input.value)) input.value = s.value; });
    return input;
  }
  const words = choices && !/an address/.test(choices) ? choices.split(', ') : null;
  if (words && words.length <= 4 && words.every(w => /^[a-z]+$/.test(w))) {
    const group = h('div', { class: 'segmented', role: 'group', id, 'aria-label': s.key });
    for (const w of words) {
      const b = h('button', { type: 'button', 'aria-pressed': String(w === s.value) }, w);
      b.addEventListener('click', async () => {
        if (await save(w)) group.querySelectorAll('button').forEach(x => x.setAttribute('aria-pressed', String(x === b)));
      });
      add(group, b);
    }
    return group;
  }
  const input = h('input', { type: 'text', id, class: 'code', value: s.value, placeholder: /an address/.test(choices) ? 'Empty: the default' : 'Not set', spellcheck: 'false' });
  let last = s.value;
  // After a save the box shows what oml config stored (it drops https:// and a path from a host, for example).
  const commit = async () => { if (input.value.trim() === last) return; if (await save(input.value.trim())) { last = s.value; input.value = s.value; } else input.value = last; };
  input.addEventListener('change', commit);
  input.addEventListener('keydown', e => { if (e.key === 'Enter') commit(); });
  return input;
}
