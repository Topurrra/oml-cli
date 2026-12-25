// Home: a start, not a report. One setup line (open it for the details), "Needs you" only when something does, the five
// things done most, then what changed since the last look and today's figures, each with where it came from.
// It never calls `studio` or `pull` on its own: they ask Service Studio for a session, which shows a dialog there.
// The setup line comes from `doctor` (an MCP initialize only, kept for this dashboard run) and oml's own record of the
// Service Studio build it checked; the rest waits for a click.
import { iconButton } from '../core/table.js';
import { h, add, icon } from '../core/dom.js';
import { api, need as needCode } from '../core/api.js'; // `need` below is the "Needs you" strip
import { task, cli, pullWarning, emptyState, fileName, CONNECT_NOTE } from '../core/ui.js';
import { state, setModule } from '../core/state.js';
import { store } from '../core/store.js';
import { workset } from '../core/workset.js';
import { num, count, time, prov } from '../core/format.js';

const CHECK_NAMES = {
  serviceStudio: 'Service Studio', dotnet: '.NET runtime', model: 'Model API', selfTest: 'Self-test',
  studioMcp: 'MCP server', studioSettings: 'MCP settings', studioCanary: 'Service Studio update', browser: 'Browser', path: 'PATH',
};
const label = c => CHECK_NAMES[c.name] || c.name;
const STATUS_WORD = { ok: 'OK', warn: 'Check', fail: 'Fix needed', skip: 'Skipped' };

function action(id, href, iconName, title, note) {
  const noteEl = h('span', { class: 'action-note' }, note);
  return { el: h('a', { class: 'action', href, id }, h('span', { class: 'action-title' }, icon(iconName), title), noteEl), note: noteEl };
}

function figure({ id, label: text, value, note, href, source }) {
  return h('a', { class: 'figure', href, id }, h('span', { class: 'figure-label' }, text), h('strong', { class: 'figure-value' }, value),
    note ? h('span', { class: 'figure-note' }, note) : null, source ? h('span', { class: 'prov' }, source) : null);
}

// A line that opens to its details: a status dot, one short sentence, details below on click.
function line(id, text) {
  const dot = h('span', { class: 'status' }, h('span', { class: 'dot' }));
  const words = h('span', {}, text);
  const body = h('div', { class: 'stack-tight setup-line-body' });
  const el = h('details', { class: 'setup-line', id }, h('summary', {}, dot, words, h('span', { class: 'muted small setup-open' }, 'Details')), body);
  return { el, body, set: (tone, t) => { dot.className = 'status ' + tone; words.textContent = t; } };
}

export default {
  async render(main) {
    const projectName = state.info && state.info.project ? fileName(state.info.project) : 'this project';

    const statusText = h('span', {}, 'Checking your setup…');
    const statusDot = h('span', { class: 'status' }, h('span', { class: 'dot' }));
    const detailsBody = h('div', { class: 'stack' });
    const details = h('details', { class: 'setup-details' }, h('summary', {}, statusDot, statusText, h('span', { class: 'muted small setup-open' }, 'Details')), detailsBody);
    const doctorOut = h('div');
    const again = iconButton('refresh', 'Check the setup again', null, { small: true });

    const needs = h('section', { class: 'needs', 'aria-labelledby': 'needs-title', hidden: true }, h('h2', { id: 'needs-title' }, 'Needs you'), h('ul', { class: 'needs-list' }));
    const needsList = needs.querySelector('ul');
    const needItems = new Map();
    const need = (key, node) => {
      if (needItems.has(key)) needItems.get(key).remove();
      if (!node) { needItems.delete(key); } else { const li = h('li', {}, node); needItems.set(key, li); add(needsList, li); }
      needs.hidden = needItems.size === 0;
    };

    const mod = state.module || (workset.list()[0] || {}).path || '';
    const modName = mod ? fileName(mod).replace(/\.oml$/i, '') : '';
    const acts = {
      watch: action('act-watch', '#/watch', 'watch', 'What changed', 'Since you last looked'),
      check: action('act-check', mod ? '#/check?run=1' : '#/check', 'check', mod ? `Check ${modName}` : 'Check a module', 'Findings and fixes'),
      impact: action('act-impact', '#/impact', 'impact', 'Impact', 'Who uses it, what to test'),
      agent: action('act-agent', '#/agents', 'prompt', 'Work with agents', 'Copy a ready prompt'),
      settings: action('act-settings', '#/config', 'config', 'Settings', `What agents may do in ${projectName}`),
    };
    const ledger = h('div', { class: 'ledger-body' }, h('p', { class: 'muted small' }, 'Reading the last look…'));
    const figures = h('div', { class: 'figures' });
    const scopeAll = store.get('home-scope', 'project') === 'all';
    const scopeSwitch = h('label', { class: 'check inline small' }, h('input', { type: 'checkbox', id: 'home-scope-all', checked: scopeAll }), 'All projects');

    add(main,
      h('section', { class: 'setup', 'aria-label': 'Setup' }, details),
      needs,
      h('nav', { class: 'actions', 'aria-label': 'Common tasks' }, Object.values(acts).map(a => a.el)),
      h('div', { class: 'home-grid' },
        h('section', { class: 'card ledger', 'aria-labelledby': 'ledger-title' }, h('div', { class: 'card-head' }, h('h2', { id: 'ledger-title' }, 'Changed since you last looked'),
          h('a', { href: '#/watch', class: 'small' }, 'Open')), ledger),
        h('section', { class: 'today', 'aria-labelledby': 'today-title' }, h('div', { class: 'card-head' }, h('h2', { id: 'today-title' }, 'Today'), scopeSwitch), figures)));

    // ---- figures: one cheap local read (usage log, code-mode logs) ----
    const overview = async () => {
      const all = scopeSwitch.querySelector('input').checked;
      let o;
      try { o = await api('overview' + (all ? '?scope=all' : '')); } catch (e) { figures.replaceChildren(h('p', { class: 'message error' }, 'The figures did not load: ' + e.message)); return; }
      const log = o.log || {}, code = o.code || {}, sav = o.savings || {};
      const fmtTok = n => n >= 1e6 ? (n / 1e6).toFixed(1) + 'M' : n >= 1e3 ? (n / 1e3).toFixed(1) + 'k' : num(n || 0);
      figures.replaceChildren(
        figure(log.enabled
          ? { id: 'fig-commands', label: log.scope === 'all' ? 'Commands, all projects' : `Commands in ${projectName}`, href: '#/activity', value: num(log.today || 0),
              note: log.today ? `${num(log.failed || 0)} failed · last ${time(log.last)}` : 'None yet today' + (log.scope !== 'all' && log.allToday ? ` (${num(log.allToday)} in all projects)` : ''),
              source: `usage log · ${log.scope === 'all' ? 'all projects' : count(log.modules, 'module') + ' of ' + projectName}` }
          : { id: 'fig-commands', label: 'Commands today', href: '#/activity', value: 'Log off', note: 'usage.log is off' }),
        figure(log.enabled
          ? { id: 'fig-savings', label: 'Tokens & time saved', href: '#/activity?tab=savings',
              value: sav.todayTokens > 0 || sav.todayMs > 0 ? `${fmtTok(sav.todayTokens)} · ${sav.todayTime || '0s'}` : '0',
              note: sav.todayRuns ? `${sav.todayPct || 0}% cut · ${count(sav.todayRuns, 'optimized run')}` : 'Runs automatically via oml exec, spill & Code Mode',
              source: 'token & time savings · today' }
          : { id: 'fig-savings', label: 'Tokens & time saved', href: '#/activity?tab=savings', value: 'Log off', note: 'usage.log is off' }),
        figure({ id: 'fig-waiting', label: 'Programs waiting for you', href: '#/activity', value: num(code.waiting || 0),
          note: code.waiting ? 'Approve in your terminal' : code.recent ? `${num(code.recent)} recent` : 'None here yet', source: 'code mode · ' + projectName }));
      need('programs', (code.paused || []).length ? h('div', { class: 'need' },
        h('p', {}, h('strong', {}, code.paused.length === 1 ? 'A program waits for your approval' : `${code.paused.length} programs wait for your approval`),
          h('span', { class: 'muted' }, '. Approve it in your own terminal')),
        code.paused.map(p => h('div', { class: 'stack-tight' },
          (p.pending || []).map(c => h('p', { class: 'small' }, h('span', { class: 'muted' }, 'Will run: '), h('code', { text: c.command }))),
          cli('oml code approve ' + p.id)))) : null);
    };
    scopeSwitch.querySelector('input').addEventListener('change', e => { store.set('home-scope', e.target.checked ? 'all' : 'project'); overview(); });

    // ---- what changed: the last oml watch report of this project (a file read; nothing runs) ----
    const loadLedger = async () => {
      let last;
      try { last = await api('watch'); } catch (e) { ledger.replaceChildren(h('p', { class: 'message error' }, e.message)); return; }
      const r = last.report;
      if (!r) {
        ledger.replaceChildren(emptyState('No look yet', 'The first look is the baseline', h('a', { class: 'button primary', href: '#/watch' }, icon('watch'), 'Look now')));
        acts.watch.note.textContent = 'No look yet';
        return;
      }
      const at = r.run && r.run.at;
      const changed = r.changed || [];
      acts.watch.note.textContent = `Last look ${time(at)} · ${num(changed.length)} changed`;
      if (r.baseline || !changed.length) {
        ledger.replaceChildren(emptyState(r.baseline ? 'Baseline saved' : 'Nothing changed', null,
          h('a', { class: 'button', href: '#/watch' }, icon('watch'), 'Look again')), prov('oml watch', r.run && r.run.environment, time(at)));
        return;
      }
      const row = c => h('li', { class: 'ledger-row' },
        h('span', { class: 'ledger-when' }, time(c.at)),
        h('span', { class: 'ledger-what' }, h('code', { text: c.module }), h('span', { class: 'muted' }, ` ${c.application || ''}`)),
        h('span', { class: 'ledger-change' }, [c.change, c.version ? 'v' + c.version : null].filter(Boolean).join(' · ')),
        h('span', { class: 'ledger-by muted' }, c.by || ''),
        h('span', { class: 'ledger-findings' + (c.newFindings ? ' warn' : '') }, c.error ? 'not analysed' : c.notRead ? 'not read' : c.newFindings ? `${num(c.newFindings)} new findings` : 'no new findings'));
      const FIRST = 8;
      const list = h('ul', { class: 'ledger-list', 'aria-label': 'Changed modules' }, changed.slice(0, FIRST).map(row));
      const more = changed.length > FIRST ? h('button', { class: 'button small', type: 'button', onclick: e => { add(list, changed.slice(FIRST).map(row)); e.currentTarget.remove(); } }, `Show all ${num(changed.length)}`) : null;
      ledger.replaceChildren(list, more, prov('oml watch', r.run && r.run.environment, time(at)));
    };

    // ---- setup details: the doctor checks, one line for Service Studio, one for the agent permit ----
    const studio = line('setup-studio', 'Service Studio: reading…');
    const permit = line('setup-permit', 'Agent permit: reading…');
    const canaryOut = h('div');
    const canaryAgain = h('button', { class: 'button small', type: 'button' }, icon('refresh'), 'Check now');
    const openOut = h('div');
    const openModules = h('button', { class: 'button small', type: 'button' }, 'Show open modules');
    add(studio.body, canaryOut, h('div', { class: 'row' }, canaryAgain, openModules), h('p', { class: 'hint' }, CONNECT_NOTE), openOut);
    const permitOut = h('div');
    add(permit.body, permitOut);
    add(detailsBody, h('div', { class: 'card-head' }, h('h2', {}, 'Setup'), again), doctorOut, studio.el, permit.el);

    const runDoctor = async fresh => {
      const data = await task(again, doctorOut, 'Checking your setup…', async () => needCode(await api('doctor' + (fresh ? '?fresh=1' : '')), [0, 1]));
      if (!data || !data.output || !data.output.checks) { statusText.textContent = 'The setup check did not finish. Open Details'; statusDot.className = 'status warn'; return; }
      const checks = data.output.checks;
      const open = checks.filter(c => c.status === 'warn' || c.status === 'fail');
      const failed = checks.filter(c => c.status === 'fail');
      const ok = checks.filter(c => c.status === 'ok').length;
      statusDot.className = 'status ' + (failed.length ? 'fail' : open.length ? 'warn' : 'ok');
      statusText.textContent = failed.length ? `Fix needed: ${failed.map(label).join(', ')}`
        : open.length ? `Ready · check ${open.map(label).join(', ')}` : `All set · ${ok} checks OK`;
      if (failed.length) { details.open = true; need('setup', h('p', {}, h('strong', {}, 'Setup needs a fix: '), failed.map(label).join(', '))); }
      else need('setup', null);
      add(doctorOut,
        h('ul', { class: 'checks', 'aria-label': 'Setup checks' }, checks.map(c => h('li', {},
          h('div', {}, h('span', { class: 'badge ' + c.status }, STATUS_WORD[c.status] || c.status)),
          h('div', {}, h('div', { class: 'what' }, label(c)), h('div', { class: 'detail', text: c.detail }),
            c.fix ? h('div', { class: 'fix' + (c.status === 'fail' ? ' fail' : '') }, h('strong', {}, 'Fix: '), c.fix) : null)))),
        prov('oml doctor', data.checkedAt), cli('oml doctor --text'));
    };

    // Service Studio in one line: whether it ran with oml's add-on and which oml studio tools still work with its build.
    const showCanary = c => {
      canaryOut.replaceChildren();
      if (!c || c.checked === false) {
        studio.set('warn', 'Service Studio: not checked yet. Start it with oml studio start, then Check now');
        add(canaryOut, cli('oml studio start'));
        return;
      }
      const off = [...(c.toolsOff || []), ...(c.missingTools || (c.oml && c.oml.missingTools) || [])];
      if (c.updatedSinceCheck) studio.set('warn', `Service Studio: updated to ${c.installed}. Check now`);
      else if (!c.ok || off.length) studio.set('warn', `Service Studio: ${off.length} oml studio tool${off.length === 1 ? '' : 's'} off in this build`);
      else studio.set('ok', 'Service Studio: connected, all tools work');
      if (c.updatedSinceCheck || !c.ok) need('canary', h('p', {}, h('strong', {}, 'Service Studio changed. '), 'Open Setup > Service Studio and press Check now'));
      add(canaryOut,
        h('p', { class: 'small' }, `Service Studio ${c.serviceStudio || c.installed || '(version unknown)'}` + (c.previous ? `, was ${c.previous}` : '')),
        off.length ? h('ul', { class: 'small' }, (c.off && c.off.length ? c.off.map(o => h('li', {}, h('strong', {}, (o.tools || []).join(', ') || o.group), ': ', o.because || '')) : off.map(t => h('li', {}, t)))) : null,
        c.next && c.next !== 'Nothing to do.' ? h('p', { class: 'small muted', text: c.next }) : null,
        c.checkedAt ? prov('oml studio status', c.checkedAt) : null);
    };
    const loadCanary = async () => {
      try { const d = await api('studio/canary'); showCanary(d.output); } catch { studio.set('warn', 'Service Studio: the record could not be read'); }
    };
    canaryAgain.addEventListener('click', async () => {
      const data = await task(canaryAgain, canaryOut, 'Asking oml studio inside Service Studio…', async () => api('studio/canary', {}));
      if (!data) return;
      if (data.code === 2 || !data.output || !data.output.canary) {
        studio.set('warn', 'Service Studio: not running with oml. Start it with oml studio start');
        add(canaryOut, h('p', { class: 'small', text: (data.output && data.output.error) || 'oml studio does not answer.' }), cli('oml studio start'));
        return;
      }
      showCanary(data.output.canary);
      add(canaryOut, cli(data.cli));
    });
    openModules.addEventListener('click', async () => {
      const data = await task(openModules, openOut, 'Asking Service Studio…', async () => api('studio'));
      if (!data) return;
      if (data.code !== 0) {
        add(openOut, h('p', { class: 'small' }, 'Service Studio\'s MCP server does not answer. In Service Studio: Edit > MCP Server > Start MCP server.'), cli(data.cli));
        return;
      }
      const open = ((data.output && data.output.apps) || []).filter(a => a.isOpen);
      const out = h('div');
      add(openOut, open.length === 0 ? h('p', { class: 'muted small' }, 'No module is open in Service Studio.') :
        h('ul', { class: 'checklist' }, open.map(a => {
          const b = iconButton('download', `Copy ${a.name} to a file`, null, { small: true });
          b.addEventListener('click', async () => {
            const r = await task(b, out, `Saving ${a.name}… Approve the request in Service Studio if it asks.`, async () => needCode(await api('pull', { module: a.name }), [0, 1]));
            if (r) { setModule(r.path); workset.add(r.path, { kind: 'studio', module: a.name }); add(out, h('div', { class: 'message' }, 'Saved to ', h('code', { text: r.path }), ' ', h('a', { href: '#/check' }, 'Check it')), pullWarning(r), cli(r.cli)); }
          });
          return h('li', {}, b, h('span', {}, a.name));
        })), out, cli(data.cli));
    });

    const loadPermit = async () => {
      try {
        const d = await api('studio/permit');
        const p = d.output || {};
        permitOut.replaceChildren();
        if (!p.permit) { permit.set('ok', 'Agent permit: none (agents cannot start Service Studio)'); add(permitOut, p.next ? cli(p.next) : null); return; }
        permit.set('warn', `Agent permit: ${p.environment}, ${p.minutesLeft} min left`);
        add(permitOut, h('p', { class: 'small muted' }, `Made by ${p.user} on ${p.machine} at ${p.createdLocal}, until ${p.untilLocal}. ${p.launches} launch${p.launches === 1 ? '' : 'es'}. To end it:`),
          cli('oml studio permit --revoke'));
      } catch { permit.set('warn', 'Agent permit: could not be read'); }
    };

    again.addEventListener('click', () => runDoctor(true));
    await Promise.all([overview(), loadLedger(), runDoctor(false), loadCanary(), loadPermit()]);
  },
};
