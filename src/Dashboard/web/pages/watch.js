import { h, add } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, errorBox, severityBadge } from '../core/ui.js';
import { store } from '../core/store.js';
import { dataTable, section, actionButton } from '../core/table.js';

// What the team changed in the environment: the report of the last `oml watch` run (read from .oml/watch, nothing runs on
// a page load), a button that runs it, the change feed and the API map of one application. Everything is read through
// oml studio inside Service Studio; nothing here changes or publishes anything.
const names = list => (list || []).map(x => x.name || x).join(', ');
const code = text => h('code', { text: String(text) });
const day = iso => String(iso || '').replace('T', ' ').slice(0, 16);
const dateDaysAgo = n => { const d = new Date(Date.now() - n * 864e5); return d.toISOString().slice(0, 10); };

export default {
  id: 'watch', group: 'Environment', title: 'What changed', icon: 'activity',
  description: 'What the team published in the environment since the last run: who, new findings, broken references. Plus the change feed and an application\'s API. Read only.',
  async render(main) {
    const dirInput = h('input', { type: 'text', id: 'watch-dir', class: 'code', placeholder: 'Project folder (empty: where the dashboard started)', spellcheck: 'false', value: store.get('watch-dir', '') });
    const out = h('div', { class: 'stack' });
    const reportBox = h('div', { class: 'stack' });
    const run = actionButton('run', 'Run watch now', () => runWatch(), { primary: true });
    add(main,
      h('div', { class: 'toolbar' }, h('label', { for: 'watch-dir', class: 'sr-only' }, 'Project folder'), h('div', { class: 'grow' }, dirInput), run),
      h('p', { class: 'hint' }, 'Run watch downloads what changed since the last run, reviews each changed module and writes the report. Service Studio must be running with oml studio (oml studio start). Nothing is changed or published. The first run is the baseline.'),
      out, reportBox, feedSection(), apiSection());
    const query = () => dirInput.value.trim() ? '?dir=' + encodeURIComponent(dirInput.value.trim()) : '';
    const load = async () => {
      store.set('watch-dir', dirInput.value.trim());
      const last = await task(null, reportBox, 'Reading the last report…', () => api('watch' + query()));
      if (last) reportBox.replaceChildren(lastReport(last));
    };
    const runWatch = async () => {
      store.set('watch-dir', dirInput.value.trim());
      const body = dirInput.value.trim() ? { dir: dirInput.value.trim() } : {};
      const done = await task(run, out, 'Running oml watch… it downloads what changed and reviews it, so it can take a minute.', async () => need(await api('watch/run', body), [0, 1]));
      if (!done) return;
      add(out, cli(done.cli));
      await load();
    };
    dirInput.addEventListener('keydown', e => { if (e.key === 'Enter') load(); });
    await load();
  },
};

function lastReport(last) {
  const r = last.report;
  if (!r) return h('div', { class: 'empty' }, h('p', {}, h('strong', {}, 'No watch run yet.')), h('p', { class: 'small' }, 'Run watch now. The first run downloads the environment as the baseline; the next one shows what changed after it.'),
    h('p', { class: 'tiny muted' }, 'Reports are kept in ', code(last.folder)));
  const s = r.summary || {};
  const badge = (text, tone) => h('span', { class: 'badge' + (tone ? ' ' + tone : '') }, text);
  const sec = section('Last run: ' + day(r.run && r.run.at) + ' · ' + ((r.run && r.run.environment) || ''), { key: 'watch-last' });
  const badges = [];
  if (r.baseline) badges.push(badge('Baseline', 'accent'));
  else {
    badges.push(badge(`${s.changed || 0} changed`), badge(`${s.new || 0} new`));
    badges.push(badge(`${s.newFindings || 0} new findings`, s.newFindings ? 'warn' : 'ok'));
    badges.push(badge(`${s.brokenReferences || 0} broken references`, s.brokenReferences ? 'fail' : 'ok'));
    if (s.risks) badges.push(badge(`${s.risks} risks`, 'warn'));
  }
  if (s.failedToDownload) badges.push(badge(`${s.failedToDownload} not downloaded`, 'fail'));
  if (s.analysisFailed) badges.push(badge(`${s.analysisFailed} not analysed`, 'fail'));
  add(sec.body, h('div', { class: 'row' }, badges), r.baseline ? h('p', {}, r.baseline) : null);
  const parts = [];
  if ((r.changed || []).length) parts.push(h('h3', {}, 'What changed'), dataTable({
    caption: 'Changed modules', rows: r.changed.map(c => ({ ...c, users: names(c.usedBy), findings: c.newFindings || 0 })), searchPlaceholder: 'Search modules',
    columns: [{ key: 'module', label: 'Module', width: '20%', render: c => h('strong', {}, c.module) }, { key: 'application', label: 'Application', width: '16%' },
      { key: 'version', label: 'Version', width: '8%', num: true }, { key: 'change', label: 'Change', width: '9%' }, { key: 'by', label: 'By', width: '12%' },
      { key: 'at', label: 'When', width: '13%', render: c => day(c.at) }, { key: 'findings', label: 'New findings', width: '8%', num: true },
      { key: 'users', label: 'Used by', width: '14%', render: c => c.error ? h('span', { class: 'badge fail', title: c.error }, 'not analysed') : c.users }],
    filters: [{ key: 'application', label: 'Applications' }],
  }).el);
  if ((r.newFindings || []).length) parts.push(h('h3', {}, 'New findings'), dataTable({
    caption: 'New findings', rows: r.newFindings, searchPlaceholder: 'Search findings',
    columns: [{ key: 'module', label: 'Module', width: '16%' }, { key: 'severity', label: 'Severity', width: '9%', render: f => severityBadge(f.severity) },
      { key: 'title', label: 'Finding', width: '30%' }, { key: 'element', label: 'Element', width: '17%' }, { key: 'fix', label: 'Fix', width: '28%' }],
    filters: [{ key: 'severity', label: 'Severities' }, { key: 'module', label: 'Modules' }],
  }).el);
  if ((r.brokenReferences || []).length) parts.push(h('h3', {}, 'Broken references'), dataTable({
    caption: 'Broken references', rows: r.brokenReferences, searchPlaceholder: 'Search references',
    columns: [{ key: 'module', label: 'Module', width: '25%' }, { key: 'application', label: 'Application', width: '20%' }, { key: 'missingProducer', label: 'References', width: '25%', render: b => code(b.missingProducer) },
      { key: 'new', label: 'Since last run', width: '30%', render: b => b.new ? h('span', { class: 'badge warn' }, 'New') : 'Already there' }],
  }).el);
  if (r.feed) parts.push(h('h3', {}, 'Change feed since ' + day(r.feed.since)), feedTable(r.feed.changes || []));
  (r.warnings || []).forEach(w => parts.push(h('p', { class: 'message warn', text: w })));
  add(sec.body, parts, h('p', { class: 'tiny muted' }, 'The whole report is in ', code(last.file || last.folder), '; the reviews of each changed module are next to it.'));
  return sec.el;
}

const feedTable = changes => dataTable({
  caption: 'Change feed', rows: changes, empty: 'Nothing was published in this time.', searchPlaceholder: 'Search the feed',
  sort: { key: 'at', desc: true },
  columns: [{ key: 'at', label: 'When', width: '14%', render: c => day(c.at) }, { key: 'module', label: 'Module', width: '20%', render: c => h('strong', {}, c.module) },
    { key: 'application', label: 'Application', width: '17%' }, { key: 'version', label: 'Version', width: '8%', num: true }, { key: 'by', label: 'By', width: '12%' },
    { key: 'comment', label: 'Commit message', width: '29%' }],
  filters: [{ key: 'application', label: 'Applications' }, { key: 'by', label: 'People' }],
}).el;

function feedSection() {
  const sec = section('Change feed', { key: 'watch-feed', open: false });
  const since = h('input', { type: 'date', id: 'watch-since', value: dateDaysAgo(7), 'aria-label': 'Since' });
  const result = h('div', { class: 'stack' });
  const read = actionButton('refresh', 'Read the feed', async () => {
    const data = await task(read, result, 'Reading what was published…', async () => need(await api('studio/changes', { since: since.value })));
    if (!data) return;
    const o = data.output || {};
    sec.count(o.total);
    add(result, feedTable(o.changes || []), o.note ? h('p', { class: 'hint' }, o.note) : null,
      (o.problems || []).map(p => h('p', { class: 'message warn', text: `${p.part}: ${p.reason}` })), cli(data.cli));
  }, { primary: true });
  add(sec.body, h('p', { class: 'muted small' }, 'Every module published since a day, with who and the commit message, as the server lists them. It stays on this computer.'),
    h('div', { class: 'toolbar' }, h('label', { for: 'watch-since' }, 'Since'), since, read), result);
  return sec.el;
}

function apiSection() {
  const sec = section('Application API map', { key: 'watch-api', open: false });
  const select = h('select', { id: 'watch-app', 'aria-label': 'Application' }, h('option', { value: '' }, 'Load the applications first'));
  const result = h('div', { class: 'stack' });
  const loadApps = actionButton('refresh', 'Load applications', async () => {
    const data = await task(loadApps, result, 'Reading the applications…', async () => need(await api('studio/apps')));
    if (!data) return;
    const apps = (data.output && data.output.applications) || [];
    select.replaceChildren(h('option', { value: '' }, 'Choose an application'), ...apps.map(a => h('option', { value: a.name }, a.name)));
    sec.count(apps.length);
  });
  const show = actionButton('search', 'Show the API', async () => {
    if (!select.value) { result.replaceChildren(h('p', { class: 'message warn' }, 'Choose an application.')); return; }
    const data = await task(show, result, 'Reading the API…', async () => need(await api('studio/api', { application: select.value }), [0, 1]));
    if (data) result.replaceChildren(apiView(data));
  }, { primary: true });
  add(sec.body, h('p', { class: 'muted small' }, 'What an application exposes and consumes, and its live address, as the server describes them. No module is opened.'),
    h('div', { class: 'toolbar' }, loadApps, h('div', { class: 'grow' }, select), show), result);
  return sec.el;
}

// One application's contract: its address, then per module the public elements it exposes and the applications it consumes.
function apiView(data) {
  const o = data.output || {};
  const contract = (c, title) => h('div', { class: 'stack' }, h('h3', {}, title),
    ...((c.modules || []).map(m => h('details', {}, h('summary', {}, `${m.module || '(module)'} · ${(m.elements || []).length} elements`),
      dataTable({ caption: `Public elements of ${m.module || 'the module'}`, rows: m.elements || [], searchPlaceholder: 'Search elements',
        columns: [{ key: 'name', label: 'Element', width: '34%' }, { key: 'kind', label: 'Kind', width: '16%' }, { key: 'description', label: 'Description', width: '50%' }] }).el))));
  return h('div', { class: 'stack' },
    h('div', { class: 'row' }, o.url ? h('a', { href: o.url, target: '_blank', rel: 'noopener noreferrer', text: o.url }) : h('span', { class: 'muted' }, 'No live address'),
      o.details && o.details.kind ? h('span', { class: 'badge' }, o.details.kind) : null),
    o.details && o.details.description ? h('p', { text: o.details.description }) : null,
    o.exposes ? contract(o.exposes, 'Exposes') : null,
    ...((o.consumes || []).length ? [h('h3', {}, 'Consumes'), ...o.consumes.map(c => contract(c, c.application || 'Application'))] : [h('p', { class: 'muted' }, 'It consumes no other application\'s API.')]),
    (o.problems || []).map(p => h('p', { class: 'message warn', text: `${p.part}: ${p.reason}` })), cli(data.cli));
}
