// Settings: the project settings in .oml/oml-config.json, the profile agents follow. A project picker (where the
// dashboard started, the recent projects, or another folder picked with the folder picker) chooses the file; every
// change goes to that project with --dir and is saved at once with `oml config set`, which checks it (kind, range,
// locked). A save changes only its own row: the page never redraws, so the scroll position and the focus stay.
// The most used settings come first, then one card per group; a search box filters them. Logins and tokens are never
// settings, so none can be typed here. Each row shows where its value comes from (Default, Project, Variable). Settings
// are per project only: a change is written to the picked project's file, and with no project open nothing can be saved.
// An old per-user file (oml 2.4 to 2.7) is never read; when it holds values that differ, one line names it with the commands.
import { h, add, icon } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, toast, errorBox } from '../core/ui.js';
import { store } from '../core/store.js';
import { section, actionButton } from '../core/table.js';
import { textPopup } from '../core/popup.js';
import { choosePath } from '../core/picker.js';
import { hashParams } from '../core/state.js';

const TOP = ['testing.browser', 'checks.review', 'autoApprove.install', 'autoApprove.publish', 'memory.write', 'code.use', 'ui.targets', 'testing.devUrl', 'author'];
// Not part of the dashboard: the code-mode daemon is retired, so code.daemon has no effect and is not shown.
const HIDDEN = new Set(['code.daemon']);
const STUDIO_SETTINGS = ['project.prefix', 'performance.prefetch', 'library.autoUpdate'];
const GROUPS = [
  ['ui', 'Screens and UI'], ['testing', 'Testing'], ['checks', 'Checks agents run'], ['ask', 'Questions agents ask'], ['autoApprove', 'Without asking'],
  ['commands', 'Commands oml may run'], ['habits', 'Agent habits'], ['project', 'Project'], ['prove', 'Formal proofs (OMLean)'], ['hooks', 'Hooks'],
  ['more', 'Apply, migrate and output'], ['performance', 'Speed'],
];
const groupOf = key => {
  if (STUDIO_SETTINGS.includes(key)) return 'studio';
  const head = key.split('.')[0];
  if (['ui', 'testing', 'checks', 'ask', 'autoApprove', 'commands', 'prove', 'hooks', 'performance'].includes(head)) return head;
  if (['author', 'outsystems', 'project'].includes(head)) return 'project';
  if (['code', 'memory', 'context', 'docs', 'map', 'search'].includes(head)) return 'habits';
  return 'more';
};
// The parts of the "Apply, migrate and output" group, each folded on its own: one per agent app (its model choices),
// then apply, migrate, output and lane.
const MODEL_APPS = { claude: 'Claude', copilot: 'Copilot', codex: 'Codex', gemini: 'Gemini', qwen: 'Qwen', cursor: 'Cursor' };
const partOf = key => {
  const p = key.split('.');
  if (p[0] === 'agents' && p[1] === 'models' && p[2]) return { id: 'models-' + p[2], title: (MODEL_APPS[p[2]] || label(p[2])) + ' models' };
  const titles = { apply: 'Apply', migrate: 'Migrate', output: 'Output', lane: 'Lane' };
  return { id: p[0], title: titles[p[0]] || label(p[0]) };
};
const label = key => {
  if (key === 'project.autoRefresh') return 'Project skill and hook updates';
  if (key === 'project.prefix') return 'Application prefix';
  if (key === 'performance.prefetch') return 'Studio metadata prefetch';
  if (key === 'library.autoUpdate') return 'Documentation library updates';
  const m = /^agents\.models\.[^.]+\.(.+)$/.exec(key);
  if (m) return m[1].replace(/^./, c => c.toUpperCase()) + ' model';
  const last = key.includes('.') ? key.split('.').slice(1).join('.') : key;
  const words = { Ui: 'UI', Url: 'URL', Mcp: 'MCP', Odc: 'ODC', Rtl: 'RTL', Api: 'API', Dev: 'DEV' };
  return last.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/^./, c => c.toUpperCase()).split(' ').map(w => words[w] || w).join(' ');
};
// The first sentence, as the one line under a setting; the rest is behind "More".
const firstSentence = text => { const m = /^(.+?\.)(\s|$)/.exec(String(text || '')); return m ? m[1] : String(text || ''); };
const quote = s => /[\s"]/.test(s) ? '"' + s.replace(/"/g, '\\"') + '"' : s;
const ANOTHER = '*another';
const SOURCES = { default: 'Default', project: 'Project', env: 'Variable' };

export default {
  async render(main) {
    const picker = h('select', { id: 'cfg-project' });
    const reload = h('button', { class: 'icon-button small', type: 'button', 'aria-label': 'Read the settings again', title: 'Read the settings again' }, icon('refresh'));
    const otherOut = h('div');
    const picked = h('p', { class: 'cfg-picked-line', 'aria-live': 'polite' });
    const filter = h('input', { type: 'search', id: 'cfg-filter', placeholder: 'Search settings', autocomplete: 'off' });
    const status = h('div');
    const body = h('div', { class: 'cfg-groups' });
    const presetBox = h('div');
    add(main,
      h('section', { class: 'card cfg-project' },
        h('div', { class: 'toolbar' }, h('label', { for: 'cfg-project', class: 'cfg-name' }, 'Project'), h('div', { class: 'grow' }, picker), reload),
        picked, otherOut),
      h('div', { class: 'cfg-search' }, h('div', { class: 'table-search' }, icon('search'), h('label', { for: 'cfg-filter', class: 'sr-only' }, 'Search settings'), filter)),
      status, body, presetBox);

    let rows = [];
    const prefetchHint = h('p', { class: 'hint', 'aria-live': 'polite' });
    function showPrefetch() {
      const value = key => rows.find(r => r.key === key)?.setting.value;
      const prefixes = String(value('project.prefix') || '').split(',').map(x => x.trim()).filter(Boolean);
      prefetchHint.textContent = value('performance.prefetch') === 'off' ? 'Prefetch is off.'
        : prefixes.length ? 'Studio will prefetch metadata when idle for applications starting with ' + prefixes.join(', ') + '.'
        : 'Prefetch is inactive until you set an application prefix.';
    }
    let current = null; // the picked project: { name, path, file }; null when none is open
    const whereText = () => current ? current.file : '';
    let known = [];
    const applyFilter = () => {
      const q = filter.value.trim().toLowerCase();
      for (const r of rows) r.el.hidden = !!q && !(r.key + ' ' + label(r.key) + ' ' + r.about).toLowerCase().includes(q);
      // A folded part with a match opens while searching, and hides when it has none.
      body.querySelectorAll('.cfg-part').forEach(f => {
        const any = [...f.querySelectorAll('.cfg-row')].some(x => !x.hidden);
        f.hidden = !any;
        if (q && any) f.open = true;
        if (!q) f.open = store.get('config-part-' + f.dataset.part, false) === true;
      });
      body.querySelectorAll('.cfg-group').forEach(g => { g.hidden = ![...g.querySelectorAll('.cfg-row')].some(x => !x.hidden); });
    };
    filter.addEventListener('input', applyFilter);
    reload.addEventListener('click', () => load());

    async function listProjects(want) {
      let data = { projects: [], startFolder: '' };
      try { data = await api('projects'); } catch (e) { otherOut.replaceChildren(errorBox(e)); }
      known = data.projects || [];
      // Names only; the full path is the option's tooltip. Two projects with one name get their parent folder too.
      const dup = new Set(known.map(p => p.name.toLowerCase()).filter((n, i, all) => all.indexOf(n) !== i));
      const parent = p => (p.path.split(/[\\/]/).slice(-2, -1)[0] || '');
      picker.replaceChildren(...known.map(p => h('option', { value: p.path, title: p.path },
        `${p.name}${dup.has(p.name.toLowerCase()) ? ' · ' + parent(p) : ''}${p.from === 'start' ? ' (this project)' : ''}`)),
        h('option', { value: ANOTHER }, 'Another folder…'));
      const keep = want || store.get('config-project', '');
      const match = known.find(p => p.path.toLowerCase() === String(keep).toLowerCase());
      picker.value = match ? match.path : known.length ? known[0].path : ANOTHER;
    }

    // "Another folder…" opens the folder picker. A project (here or above) opens; a folder without settings is offered
    // oml config init.
    picker.addEventListener('change', async () => {
      if (picker.value !== ANOTHER) { pick(known.find(p => p.path === picker.value)); return; }
      const dir = await choosePath({ title: 'Choose a project folder', mode: 'folder' });
      if (!dir) { picker.value = current ? current.path : (known[0] || {}).path || ANOTHER; return; }
      const data = await task(null, otherOut, 'Looking at the folder…', () => api('projects/check', { dir }));
      if (!data) return;
      if (data.project) { await listProjects(data.entry.path); pick(data.entry); return; }
      const init = actionButton('plus', 'Create the settings file', async () => {
        const r = await task(init, otherOut, 'Creating the settings file…', async () => need(await api('config/init', { dir: data.folder })));
        if (r && r.entry) { toast('Created ' + r.entry.file); await listProjects(r.entry.path); pick(r.entry); }
      }, { primary: true, small: true });
      otherOut.replaceChildren(h('div', { class: 'message warn cfg-not-project' }, h('strong', {}, 'Not a project yet. '),
        h('code', { text: data.folder }), ' has no settings file.', h('div', { class: 'toolbar' }, init)));
    });

    function pick(p) {
      if (!p) return;
      current = p;
      otherOut.replaceChildren();
      store.set('config-project', p.path);
      // The folder's own name, with the full file path as its tooltip.
      const short = p.path.split(/[\\/]/).filter(Boolean).slice(-2).join('\\');
      picked.replaceChildren(icon('folder'), h('span', { class: 'cfg-picked-path', 'data-project': p.path, title: p.file }, '…\\' + short));
      return load();
    }

    async function load() {
      // No project open: these are the defaults, and nothing can be saved.
      const dir = current ? current.path : '';
      const y = window.scrollY; // a reload keeps the place on the page
      const data = await task(null, status, 'Reading the settings…', async () => need(await api(dir ? 'config?dir=' + encodeURIComponent(dir) : 'config'), [0, 1]));
      if (!data || (current ? current.path : '') !== dir) return;
      if (!current) picked.replaceChildren();
      const o = data.output || {};
      const missing = !!current && /\(not there yet\)$/.test(o.file || '');
      status.replaceChildren();
      add(status,
        !current ? h('p', { class: 'hint' }, 'No project open: these are the defaults. Pick a project above to change its settings.') : null,
        o.oldGlobal ? h('div', { class: 'message info', 'data-old-global': 'on' }, o.oldGlobal) : null,
        o.defaultsChanged ? h('div', { class: 'message info', 'data-defaults-changed': 'on' }, o.defaultsChanged) : null,
        missing ? h('p', { class: 'hint' }, 'No settings file yet: these are the defaults. The first change creates it.') : null,
        o.error ? h('div', { class: 'message error', role: 'alert' }, h('strong', {}, 'The file has a problem. '), o.error) : null,
        (o.problems || []).length ? h('div', { class: 'message warn' }, h('strong', {}, 'Ignored: '), o.problems.join(' ')) : null);
      if (current && !missing && !o.error) {
        const message = h('span', { role: 'status' });
        const refresh = h('button', { type: 'button' }, 'Refresh project');
        const check = async apply => {
          refresh.disabled = true;
          try {
            const r = await api('config/refresh', { dir, apply });
            message.textContent = r.skipped || [
              r.updates.length ? (apply ? 'Updated ' : 'Available updates for ') + r.updates.join(', ') : (r.conflicts.length ? 'No safe updates pending.' : 'Project files are current.'),
              r.conflicts.length ? 'Kept local changes in ' + r.conflicts.join(', ') : '',
            ].filter(Boolean).join(' ');
          } catch (e) { message.textContent = e.message; }
          finally { refresh.disabled = false; }
        };
        refresh.onclick = () => check(true);
        add(status, h('div', { class: 'hint' }, refresh, message));
        await check(false);
        if (current?.path !== dir) return;
      }
      rows = [];
      const settings = (o.settings || []).filter(s => !HIDDEN.has(s.key));
      const byKey = new Map(settings.map(s => [s.key, s]));
      const card = (id, title, list) => {
        if (!list.length) return null;
        if (id === 'more') return foldedCard(id, title, list);
        const els = list.map(s => { const r = row(s, dir); rows.push(r); return r.el; });
        return h('section', { class: 'card cfg-group', 'data-group': id, 'aria-labelledby': 'cfg-group-' + id }, h('h2', { id: 'cfg-group-' + id }, title), els);
      };
      // A group of small parts: each part folds open and closed on its own, and remembers that.
      const foldedCard = (id, title, list) => {
        const parts = new Map();
        for (const s of list) { const p = partOf(s.key); if (!parts.has(p.id)) parts.set(p.id, { ...p, items: [] }); parts.get(p.id).items.push(s); }
        const folds = [...parts.values()].map(p => {
          const fold = h('details', { class: 'cfg-part', 'data-part': p.id });
          fold.open = store.get('config-part-' + p.id, false) === true;
          fold.addEventListener('toggle', () => store.set('config-part-' + p.id, fold.open));
          add(fold, h('summary', {}, h('span', {}, p.title), h('span', { class: 'cfg-part-count' }, String(p.items.length))),
            ...p.items.map(s => { const r = row(s, dir); rows.push(r); return r.el; }));
          return fold;
        });
        return h('section', { class: 'card cfg-group', 'data-group': id, 'aria-labelledby': 'cfg-group-' + id }, h('h2', { id: 'cfg-group-' + id }, title), folds);
      };
      body.replaceChildren(...[
        card('top', 'Most used', TOP.map(k => byKey.get(k)).filter(Boolean)),
        card('studio', 'Service Studio and library', STUDIO_SETTINGS.map(k => byKey.get(k)).filter(Boolean)),
        ...GROUPS.map(([id, title]) => card(id, title, settings.filter(s => groupOf(s.key) === id && !TOP.includes(s.key)))),
      ].filter(Boolean), cli(dir ? 'oml config show --dir ' + quote(dir) : 'oml config show'));
      showPrefetch();
      applyFilter();
      await loadPresets(dir);
      window.scrollTo(0, y);
    }

    async function loadPresets(dir) {
      let data = null;
      try { data = await api(dir ? 'config/presets?dir=' + encodeURIComponent(dir) : 'config/presets'); } catch { /* shown as not available */ }
      if ((current ? current.path : '') !== dir) return;
      const o = data && data.output;
      if (!data || data.available === false || data.code !== 0 || !o || !Array.isArray(o.presets)) {
        presetBox.replaceChildren(h('p', { class: 'hint', 'data-presets': 'off' }, 'Presets are not available in this oml.'));
        return;
      }
      const sec = section('Presets: change several at once', { key: 'config-presets', open: false });
      const preview = h('div', { 'aria-live': 'polite' });
      const list = h('div', { class: 'cfg-presets', 'data-presets': 'on' }, o.presets.map(p => {
        const b = h('button', { type: 'button', class: 'cfg-preset' + (p.name === o.current ? ' current' : ''), 'aria-pressed': String(p.name === o.current) },
          h('strong', {}, p.title || p.name), p.name === o.current ? h('span', { class: 'badge ok' }, 'current') : null,
          h('span', { class: 'hint block' }, p.summary || ''));
        b.addEventListener('click', () => previewPreset(p, b, preview, dir));
        return b;
      }));
      add(sec.body, list, preview);
      presetBox.replaceChildren(sec.el);
    }

    async function previewPreset(p, button, out, dir) {
      const name = p.title || p.name;
      const dry = await task(button, out, `Checking what ${name} changes…`, async () => need(await api('config/preset', { name: p.name, dir, dryRun: true })));
      if (!dry) return;
      const o = dry.output || {};
      const changes = Object.entries(o.set || {});
      const apply = actionButton('run', 'Apply', async () => {
        const r = await task(apply, out, `Applying ${name}…`, async () => need(await api('config/preset', { name: p.name, dir })));
        if (r) { toast(`${name} applied to ${(r.output && r.output.file) || dir}`); await load(); }
      }, { primary: true, small: true });
      const cancel = actionButton('close', 'Cancel', () => out.replaceChildren(), { small: true });
      out.replaceChildren(h('div', { class: 'message info cfg-preset-preview' },
        h('strong', {}, `${name}: `), changes.length ? `${changes.length} setting${changes.length === 1 ? '' : 's'} change` : 'nothing changes',
        ' in ', h('code', { text: (o.file || whereText()) }), '.',
        changes.length ? h('ul', {}, changes.map(([k, v]) => h('li', {}, h('code', { text: k }), ' → ', h('code', { text: String(v) })))) : null,
        (o.locked || []).length ? h('p', { class: 'hint' }, `Locked, stays: ${o.locked.join(', ')}.`) : null,
        h('div', { class: 'toolbar' }, changes.length ? apply : null, cancel)));
    }

    // One setting on one line: its name and source badge, one plain sentence (the rest behind More), its control, and
    // the save state right next to the control. A reset to the default redraws only this row.
    function row(s, dir) {
      const id = 'cfg-' + s.key.replace(/\W/g, '-');
      const note = h('span', { class: 'cfg-saved', 'aria-live': 'polite' });
      const problem = h('div', { class: 'cfg-problem' });
      const badge = h('span', { class: 'badge cfg-source', 'data-source': s.source || 'default', title: 'Where this value comes from' }, SOURCES[s.source || 'default'] || 'Default');
      let el = null;
      const save = async value => {
        note.textContent = 'Saving…'; note.className = 'cfg-saved';
        problem.replaceChildren();
        try {
          if (!current) throw new Error('Pick a project first: settings are saved in a project\'s own file.');
          const r = need(await api('config/set', { key: s.key, value, dir }));
          // The value as oml config stored it (it drops https:// and a path from a host, for example).
          s.value = r.output && r.output.value !== undefined ? String(r.output.value) : value;
          if (STUDIO_SETTINGS.includes(s.key)) showPrefetch();
          s.source = (r.output && r.output.source) || 'project';
          badge.textContent = SOURCES[s.source] || 'Default'; badge.dataset.source = s.source;
          note.textContent = 'Saved'; note.className = 'cfg-saved ok';
          defaultBox.hidden = !(s.default !== null && s.default !== undefined && String(s.value) !== String(s.default) && !s.locked);
          return true;
        } catch (e) {
          note.textContent = 'Not saved'; note.className = 'cfg-saved fail';
          problem.replaceChildren(errorBox(e));
          return false;
        }
      };
      const control = controlFor(s, id, save);
      const reset = h('button', { class: 'link-button tiny', type: 'button' }, 'Reset to ' + (s.default === '' ? '(empty)' : String(s.default)));
      reset.addEventListener('click', async () => {
        if (!await save(String(s.default))) return;
        const fresh = row(s, dir);
        const i = rows.findIndex(r => r.el === el);
        if (i >= 0) rows[i] = fresh;
        el.replaceWith(fresh.el);
        fresh.note.textContent = 'Saved'; fresh.note.className = 'cfg-saved ok';
        (fresh.el.querySelector('input, button, select') || fresh.el).focus({ preventScroll: true });
      });
      // oml config show gives "default" only when the value differs from it.
      const defaultBox = h('span', { class: 'cfg-default', hidden: !(s.default !== null && s.default !== undefined && !s.locked) }, reset);
      const about = String(s.about || '');
      const line = firstSentence(about);
      el = h('div', { class: 'cfg-row' + (s.locked ? ' locked' : ''), 'data-key': s.key },
        h('div', { class: 'cfg-text' },
          h('label', { for: id, class: 'cfg-name' }, label(s.key), badge),
          h('p', { class: 'cfg-about' }, line, line.length < about.length ? h('button', { class: 'link-button tiny more', type: 'button', 'aria-label': 'More about ' + s.key, onclick: () => textPopup(label(s.key) + ' (' + s.key + ')', about) }, 'More') : null),
          s.key === 'performance.prefetch' ? prefetchHint : null,
          s.locked ? h('p', { class: 'hint' }, 'Locked: always on.') : null, problem),
        h('div', { class: 'cfg-control' }, control, h('div', { class: 'cfg-state' }, note, defaultBox)));
      return { el, key: s.key, about, note, setting: s };
    }

    await listProjects();
    if (picker.value !== ANOTHER) await pick(known.find(p => p.path === picker.value));
    else await load();
    if (hashParams().get('selftest') === '1') await selfTest();

    // #/config?selftest=1 (tests/dashboard-check.ps1): scroll to a switch, change it, wait for "Saved", and check that
    // the page did not redraw (same row, same scroll position, the focus on the switch); then set it back.
    // The result is in <html data-selftest>.
    async function selfTest() {
      const root = document.documentElement;
      const wait = async (test, ms = 15000) => { for (const end = Date.now() + ms; Date.now() < end; await new Promise(r => setTimeout(r, 100))) if (test()) return true; return false; };
      const fail = why => { root.dataset.selftest = 'fail: ' + why; };
      const rowEl = body.querySelector('.cfg-row[data-key="testing.uiPreview"]');
      const box = rowEl && rowEl.querySelector('input.switch');
      if (!box) return fail('no switch for testing.uiPreview');
      rowEl.scrollIntoView({ block: 'center' });
      const y = window.scrollY;
      if (y < 50) return fail('the page is too short to scroll (' + y + ')');
      const flip = async () => {
        box.focus();
        box.click();
        const note = rowEl.querySelector('.cfg-saved');
        if (!await wait(() => /^Saved$/.test(note.textContent))) return 'no Saved after the change: ' + note.textContent;
        if (!rowEl.isConnected) return 'the row was redrawn';
        if (Math.abs(window.scrollY - y) > 1) return `the page scrolled from ${y} to ${window.scrollY}`;
        if (document.activeElement !== box) return 'the focus left the switch';
        return null;
      };
      const first = await flip();
      const second = await flip(); // back to the value it had
      root.dataset.selftest = first ? 'fail: ' + first : second ? 'fail: ' + second : 'ok';
    }
  },
};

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
      const b = h('button', { type: 'button', 'aria-pressed': String(w === s.value) },
        s.key === 'performance.prefetch' && w === 'project' ? 'Use prefix' : w);
      b.addEventListener('click', async () => {
        if (await save(w)) group.querySelectorAll('button').forEach(x => x.setAttribute('aria-pressed', String(x === b)));
      });
      add(group, b);
    }
    return group;
  }
  const placeholder = s.key === 'docs.folders' || /one or more folders/.test(choices) ? 'C:/Notes/OutSystems | D:/TeamWiki'
    : /an address/.test(choices) ? 'Empty: the default' : 'Not set';
  const input = h('input', { type: 'text', id, class: 'code', value: s.value, placeholder, spellcheck: 'false' });
  let last = s.value;
  const commit = async () => { if (input.value.trim() === last) return; if (await save(input.value.trim())) { last = s.value; input.value = s.value; } else input.value = last; };
  input.addEventListener('change', commit);
  input.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); commit(); } });
  return input;
}
