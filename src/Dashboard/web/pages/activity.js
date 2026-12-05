// Agent activity, three tabs: Summary (per command: count, failures, the most common problem), Agent activity (one table
// of everything agents ran: the usage log's commands and the code-mode programs, with a Kind column), and Last session
// (the end-of-session report, pages/afk.js). Long texts show one line and open whole in a popup. Read only: a program
// that waits for an approval is approved in the person's own terminal.
import { h, add } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, errorBox, fileName } from '../core/ui.js';
import { onLeave } from '../core/lifecycle.js';
import { store } from '../core/store.js';
import { dataTable, tabs, iconButton } from '../core/table.js';
import { clearLogButton } from '../core/logs.js';
import { num, count, time as clock, time as when } from '../core/format.js';
import { oneLine } from '../core/popup.js';
import { projectPicker } from '../core/picker.js';
import { hashParams } from '../core/state.js';

const STATUS = { completed: ['ok', 'Done'], paused: ['warn', 'Waits for you'], running: ['', 'Running'], error: ['fail', 'Failed'], unknown: ['', 'Unknown'] };
const took = ms => ms === undefined || ms === null ? '' : ms >= 1000 ? (ms / 1000).toFixed(1) + ' s' : ms + ' ms';
const badge = (tone, word) => h('span', { class: 'badge ' + tone }, word);
const text = v => v === null || v === undefined ? '' : typeof v === 'string' ? v : JSON.stringify(v);

// A program's detail: what it waits to run, its failed calls, its code.
function programDetail(p) {
  return h('div', { class: 'stack-tight' },
    (p.pending || []).length ? h('div', {}, h('p', { class: 'small' }, h('strong', {}, 'Waits for approval:')),
      p.pending.map(c => h('div', { class: 'cli' }, h('span', { class: 'cli-label' }, c.tool), h('code', { text: c.command }))),
      cli('oml code approve ' + p.id)) : null,
    (p.failures || []).map(f => h('div', { class: 'message error' }, h('code', { text: f.command }), h('div', { class: 'small', text: text(f.error) }), f.hint ? h('div', { class: 'small muted', text: text(f.hint) }) : null)),
    p.error ? h('div', { class: 'message error', text: text(p.error) }) : null,
    p.note ? h('p', { class: 'hint' }, p.note) : null,
    p.code ? h('pre', { class: 'out', text: p.code }) : null,
    cli('oml code get ' + p.id + ' --json'));
}

// A command's detail: every field of its log line.
function commandDetail(l) {
  const skip = new Set(['kind', 'kindText', 'what', 'result', 'when', 'problem', 'verb', 'searchText']);
  return h('dl', { class: 'kv' }, Object.entries(l.line || {}).filter(([k]) => !skip.has(k)).flatMap(([k, v]) => [h('dt', { text: k }), h('dd', { text: text(v) })]));
}

function activityTab(box) {
  const scope = h('input', { type: 'checkbox', id: 'activity-scope-all', checked: store.get('activity-scope', 'project') === 'all' });
  const project = projectPicker('code-dir', () => load());
  const out = h('div');
  const waiting = h('div');
  const source = h('p', { class: 'prov' });
  const table = dataTable({
    caption: 'Agent activity', empty: 'Nothing yet.', searchPlaceholder: 'Search commands, programs, modules, problems',
    columns: [
      { key: 'when', label: 'Time', width: '14%', render: r => r.when ? when(r.when) : '', value: r => r.when || '' },
      { key: 'kindText', label: 'Kind', width: '10%', render: r => h('span', { class: 'badge' + (r.kind === 'program' ? ' accent' : '') }, r.kindText) },
      { key: 'what', label: 'What', width: '24%', render: r => h('code', { class: 'one-line', title: r.what, text: r.what }) },
      { key: 'module', label: 'Module', width: '13%' },
      { key: 'result', label: 'Result', width: '12%', render: r => badge(r.tone, r.result) },
      { key: 'ms', label: 'Took', width: '8%', num: true, render: r => took(r.ms) },
      { key: 'problem', label: 'Problem', width: '19%', render: r => oneLine(r.problem, 'Problem') },
    ],
    filters: [{ key: 'kindText', label: 'Kinds' }, { key: 'result', label: 'Results' }],
    sort: { key: 'when', desc: true },
    detail: r => r.kind === 'program' ? programDetail(r.program) : commandDetail(r), rowKey: r => r.key,
  });
  const reload = iconButton('refresh', 'Read again', () => load(), { small: true });
  scope.addEventListener('change', () => { store.set('activity-scope', scope.checked ? 'all' : 'project'); load(); });
  add(box, h('div', { class: 'toolbar activity-tools' }, h('div', { class: 'grow' }, project.el),
    h('label', { class: 'check inline small' }, scope, 'All projects'), reload,
    clearLogButton('usage', 'Clear the usage log', null, () => load()),
    clearLogButton('code', 'Clear the logs of finished programs', () => project.value(), () => load())),
    waiting, out, source, table.el);

  async function load() {
    const [log, code] = await Promise.all([
      api('log' + (scope.checked ? '?scope=all' : '')).catch(e => ({ error: e })),
      api('code' + (project.value() ? '?dir=' + encodeURIComponent(project.value()) : '')).catch(e => ({ error: e })),
    ]);
    out.replaceChildren(log.error ? errorBox(log.error) : null, code.error ? errorBox(code.error) : null,
      log.enabled === false ? h('p', { class: 'message warn' }, 'The usage log is off (OML_LOG is 0). To turn it on, run this, then start the dashboard again: ', cli('Remove-Item Env:OML_LOG')) : null);
    const rows = [];
    for (const l of log.lines || []) rows.push({
      key: 'c' + l.ts + l.cmd, kind: 'command', kindText: 'Command', when: l.ts, what: 'oml ' + (l.cmd || ''), module: l.module || '', ms: l.ms,
      result: l.exit === 0 ? 'OK' : 'Exit ' + l.exit, tone: l.exit === 0 ? 'ok' : l.exit === 1 ? 'warn' : 'fail', problem: l.error || '', line: l,
    });
    for (const p of code.programs || []) {
      const [tone, word] = STATUS[p.status] || ['', p.status];
      rows.push({
        key: 'p' + p.id, kind: 'program', kindText: 'Program', when: p.started, what: Object.entries(p.tools || {}).map(([n, c]) => `${n} ${c}`).join(', ') || p.id,
        module: '', ms: p.started && p.ended ? Date.parse(p.ended) - Date.parse(p.started) : null, result: word, tone,
        problem: [text(p.error), ...(p.failures || []).map(f => `${f.command}: ${text(f.error)}`)].filter(Boolean).join('\n'), program: p, searchText: p.code || '',
      });
    }
    table.update(rows);
    const paused = (code.programs || []).filter(p => p.status === 'paused').length;
    waiting.replaceChildren(paused ? h('div', { class: 'message warn', role: 'status' }, h('strong', {}, paused === 1 ? 'A program waits for your approval. ' : `${paused} programs wait for your approval. `),
      'Open it to see what it will run, then approve it in your own terminal.') : '');
    source.textContent = ['usage log', log.scope === 'all' ? 'all projects' : `${count(log.modules || 0, 'module')} of ${fileName(log.project || '')}`, 'code mode · ' + fileName(code.folder || ''), 'read ' + clock(new Date())].join(' · ');
  }
  const first = load();
  // Read again when the person comes back to this tab of the browser (no timer: idle means idle).
  const onBack = () => { if (document.visibilityState === 'visible' && box.isConnected) load(); };
  document.addEventListener('visibilitychange', onBack);
  onLeave(() => document.removeEventListener('visibilitychange', onBack));
  return first;
}

function summaryTab(box) {
  const out = h('div');
  const table = dataTable({
    caption: 'Summary per command', empty: 'Nothing to count yet.', searchPlaceholder: 'Search commands',
    columns: [
      { key: 'command', label: 'Command', width: '22%', render: c => h('code', { text: 'oml ' + c.command }) },
      { key: 'count', label: 'Runs', width: '10%', num: true },
      { key: 'failures', label: 'Failed', width: '10%', num: true },
      { key: 'medianMs', label: 'Median time', width: '12%', num: true, render: c => took(c.medianMs) },
      { key: 'problem', label: 'Most common problem', width: '46%', render: c => oneLine(c.problemText, 'Problems of oml ' + c.command) },
    ],
    sort: { key: 'count', desc: true },
  });
  add(box, out, table.el);
  return (async () => {
    const data = await task(null, out, 'Counting…', async () => need(await api('log/summary')));
    if (!data || !data.output) return;
    const list = (data.output.commands || []).map(c => ({ ...c, problem: ((c.topFailures || [])[0] || {}).message || '',
      problemText: (c.topFailures || []).map(f => `${f.count}× ${f.message}`).join('\n') }));
    table.update(list);
    add(out, h('p', { class: 'prov' }, `oml learn usage · ${num(list.length)} commands`));
  })();
}

export default {
  async render(main) {
    // The tab shown first finishes loading before the page says it is ready.
    let first = null;
    const keep = fn => box => { const p = fn(box); if (!first) first = p; return p; };
    // #/activity?tab=session (or summary, activity) opens that tab, and it stays the remembered one.
    if (['summary', 'activity', 'session'].includes(hashParams().get('tab'))) store.set('tab:activity-tab', hashParams().get('tab'));
    add(main, tabs([
      { id: 'summary', label: 'Summary', icon: 'activity', render: keep(summaryTab) },
      { id: 'activity', label: 'Agent activity', icon: 'activity', render: keep(activityTab) },
      { id: 'session', label: 'Last session', icon: 'afk', render: keep(box => import('./afk.js').then(m => m.default.render(box)).catch(e => add(box, errorBox(e)))) },
    ], { key: 'activity-tab', label: 'Agent activity', initial: 'activity' }).el);
    await first;
  },
};
