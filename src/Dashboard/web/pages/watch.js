import { h, add } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, severityBadge } from '../core/ui.js';
import { store } from '../core/store.js';
import { dataTable, section, actionButton } from '../core/table.js';
import { projectPicker } from '../core/picker.js';

// What the team changed in the environment: the report of the last `oml watch` run (read from .oml/watch, nothing runs on
// a page load), a button that runs it, the change feed and the API map of one application. Everything is read through
// oml studio inside Service Studio; nothing here changes or publishes anything.
const names = list => (list || []).map(x => x.name || x).join(', ');
const code = text => h('code', { text: String(text) });
const day = iso => String(iso || '').replace('T', ' ').slice(0, 16);
const dateDaysAgo = n => { const d = new Date(Date.now() - n * 864e5); return d.toISOString().slice(0, 10); };

export default {
  async render(main) {
    const project = projectPicker('watch-dir', () => load());
    // Which application a run downloads (--app; "All": every application that is not an OutSystems one), from the
    // list oml studio gives, and where its change feed starts (--since; the default is the last look).
    const appInput = h('select', { id: 'watch-run-app' }, h('option', { value: '' }, 'All applications'));
    const sinceInput = h('input', { type: 'date', id: 'watch-run-since' });
    const sinceNote = h('span', { class: 'hint' });
    const out = h('div', { class: 'stack' });
    const plainBox = h('div', { class: 'stack' });
    const reportBox = h('div', { class: 'stack' });
    const run = actionButton('run', 'Show what changed', () => runWatch(), { primary: true });
    let lastLook = '';
    add(main,
      h('section', { class: 'card watch-form' },
        project.el,
        h('div', { class: 'row' }, h('label', { for: 'watch-run-app', class: 'path-label' }, 'Application'), h('div', { class: 'grow' }, appInput)),
        h('div', { class: 'row' }, h('label', { for: 'watch-run-since', class: 'path-label' }, 'Since'), sinceInput, sinceNote),
        h('div', { class: 'toolbar' }, run, h('span', { class: 'hint' }, 'Needs Service Studio started with oml studio start. Nothing is changed'))),
      out, plainBox, reportBox, feedSection(), apiSection());
    const query = () => project.value() ? '?dir=' + encodeURIComponent(project.value()) : '';
    const load = async () => {
      const last = await task(null, reportBox, 'Reading the last look…', () => api('watch' + query()));
      if (!last) return;
      const r = last.report;
      lastLook = r && r.run && r.run.at ? String(r.run.at).slice(0, 10) : '';
      if (!sinceInput.value || sinceInput.dataset.auto === '1') { sinceInput.value = lastLook; sinceInput.dataset.auto = '1'; }
      sinceNote.textContent = lastLook ? 'Default: since your last look' : 'The first look is the baseline';
      plainBox.replaceChildren(grouped(r));
      reportBox.replaceChildren(r ? lastReport(last) : '');
    };
    sinceInput.addEventListener('change', () => { sinceInput.dataset.auto = '0'; });
    // The applications for the list: oml studio answers when Service Studio runs with it; else "All" stays the only choice.
    api('studio/apps').then(data => {
      const apps = (data.output && data.output.applications) || [];
      const keep = store.get('watch-run-app', '');
      apps.forEach(a => add(appInput, h('option', { value: a.name, selected: a.name === keep }, a.name)));
      if (data.code !== 0 && !apps.length) add(appInput, h('option', { value: '', disabled: true }, 'Start Service Studio with oml studio start to list them'));
    }).catch(() => { /* All applications still works */ });
    const runWatch = async () => {
      store.set('watch-run-app', appInput.value);
      const body = {};
      if (project.value()) body.dir = project.value();
      if (appInput.value) body.app = appInput.value;
      if (sinceInput.value && sinceInput.value !== lastLook) body.since = sinceInput.value;
      const done = await task(run, out, 'Downloading and reviewing what changed… this can take a minute.', async () => need(await api('watch/run', body), [0, 1]));
      if (!done) return;
      add(out, cli(done.cli));
      await load();
    };
    await load();
  },
};

// The answer in plain groups: new modules, changed modules, modules that are gone (still referenced), each a line.
function grouped(r) {
  if (!r) return h('div', { class: 'empty' }, h('p', { class: 'empty-title' }, 'No look yet'), h('p', { class: 'muted' }, 'Press Show what changed. The first look is the baseline'));
  if (r.baseline) return h('p', { class: 'message info' }, 'Baseline saved ', day(r.run && r.run.at), '. The next look lists what changed after it.');
  const changed = r.changed || [];
  const gone = [...new Set((r.brokenReferences || []).map(b => b.missingProducer))];
  const group = (title, items, render) => h('section', { class: 'card watch-group', 'aria-label': title }, h('h2', {}, title, h('span', { class: 'count' }, String(items.length))),
    items.length ? h('ul', { class: 'impact-list' }, items.map(render)) : h('p', { class: 'muted small' }, 'None.'));
  const row = c => h('li', {}, h('details', {}, h('summary', {}, h('strong', {}, c.module), h('span', { class: 'muted small' }, ` ${c.application || ''}${c.by ? ' · ' + c.by : ''}${c.at ? ' · ' + day(c.at) : ''}`),
    c.newFindings ? h('span', { class: 'badge warn' }, `${c.newFindings} new findings`) : null),
    h('dl', { class: 'kv' }, ...[['Version', c.version], ['Used by', names(c.usedBy)], ['Not read', c.notRead], ['Error', c.error]].filter(([, v]) => v).flatMap(([k, v]) => [h('dt', { text: k }), h('dd', { text: String(v) })]))));
  return h('div', { class: 'watch-groups' },
    group('Added', changed.filter(c => c.change === 'new'), row),
    group('Changed', changed.filter(c => c.change !== 'new'), row),
    group('Removed', gone, m => h('li', {}, h('strong', {}, m), h('span', { class: 'muted small' }, ' · still referenced by ' + names((r.brokenReferences || []).filter(b => b.missingProducer === m).map(b => b.module))))));
}

function lastReport(last) {
  const r = last.report;
  if (!r) return h('div');
  const s = r.summary || {};
  const badge = (text, tone) => h('span', { class: 'badge' + (tone ? ' ' + tone : '') }, text);
  const sec = section('Details of the last look: ' + day(r.run && r.run.at) + ' · ' + ((r.run && r.run.environment) || ''), { key: 'watch-details', open: false });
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
  // What a run did not compare (a module oml cannot read, parts a review could not read): never a quiet "nothing new".
  if (s.notRead) badges.push(badge(`${s.notRead} not read`, 'warn'));
  if (s.partsNotRead) badges.push(badge(`${s.partsNotRead} parts not compared`, 'warn'));
  if (s.feedPartial) badges.push(badge('Change feed partial', 'warn'));
  add(sec.body, h('div', { class: 'row' }, badges), r.baseline ? h('p', {}, r.baseline) : null);
  const parts = [];
  if ((r.changed || []).length) parts.push(h('h3', {}, 'What changed'), dataTable({
    caption: 'Changed modules', rows: r.changed.map(c => ({ ...c, users: names(c.usedBy), findings: c.newFindings || 0 })), searchPlaceholder: 'Search modules',
    columns: [{ key: 'module', label: 'Module', width: '20%', render: c => h('strong', {}, c.module) }, { key: 'application', label: 'Application', width: '16%' },
      { key: 'version', label: 'Version', width: '8%', num: true }, { key: 'change', label: 'Change', width: '9%' }, { key: 'by', label: 'By', width: '12%' },
      { key: 'at', label: 'When', width: '13%', render: c => day(c.at) }, { key: 'findings', label: 'New findings', width: '8%', num: true },
      { key: 'users', label: 'Used by', width: '14%', render: c => c.error ? h('span', { class: 'badge fail', title: c.error }, 'not analysed') : c.notRead ? h('span', { class: 'badge warn', title: c.notRead }, 'not read') : c.users }],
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
      { key: 'new', label: 'Since last run', width: '30%', render: b => b.new ? h('span', { class: 'badge warn' }, 'New') : /not known/.test(b.note || '') ? 'Not known' : 'Already there' }],
  }).el);
  // What the server did not answer for the feed: the feed may be partial (report.md says the same).
  // The feed starts where --since says (else at the last run); what was downloaded is what changed since the last run. Its notes
  // name the changes with no known application and those another --app left out.
  if (r.feed) parts.push(h('h3', {}, 'Change feed since ' + day(r.feed.since)), feedTable(r.feed.changes || []),
    ...[r.feed.applicationNote, r.feed.applicationsNote].filter(Boolean).map(text => h('p', { class: 'muted small', text })),
    ...(r.feed.problems || []).map(p => h('p', { class: 'message warn', text: p.part ? `${p.part}: ${p.reason}` : (p.reason || JSON.stringify(p)) })));
  (r.warnings || []).forEach(w => parts.push(h('p', { class: 'message warn', text: w })));
  if (r.next) parts.push(h('p', { class: 'hint', text: r.next }));
  add(sec.body, parts, h('p', { class: 'tiny muted' }, 'The whole report is in ', code(last.file || last.folder), '; the reviews of each changed module are next to it.'),
    r.files && r.files.previous ? h('p', { class: 'tiny muted' }, 'The copies this run replaced are in ', code(r.files.previous), '.') : null);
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
    const data = await task(read, result, 'Reading what was published…', async () => need(await api('studio/changes', { since: since.value }), [0, 1]));   // exit 1: a part under problems, shown below as warnings
    if (!data) return;
    const o = data.output || {};
    sec.count(o.total);
    add(result, feedTable(o.changes || []), o.note ? h('p', { class: 'hint' }, o.note) : null, o.applicationNote ? h('p', { class: 'muted small', text: o.applicationNote }) : null,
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
  add(sec.body, h('p', { class: 'muted small' }, 'What an application exposes, who uses it and what it uses, and its live address, as the server describes them. No module is opened.'),
    h('div', { class: 'toolbar' }, loadApps, h('div', { class: 'grow' }, select), show), result);
  return sec.el;
}

// One application's contract: its address, then per module the public elements it exposes, the applications that use it
// (consumedBy: which of its elements each uses) and the applications it uses (consumes: which of their elements).
function apiView(data) {
  const o = data.output || {};
  // A row only the dependency graph names has no modules: its elementDetail says why. listed false: not in the application list.
  const contract = (c, title) => h('div', { class: 'stack' }, h('h3', {}, title + (c.listed === false ? ' (not in the application list)' : '')),
    c.elementDetail ? h('p', { class: 'muted small', text: c.elementDetail }) : null,
    ...((c.modules || []).map(m => h('details', {}, h('summary', {}, `${m.module || `(module ${m.key || 'with no key'})`}${m.shownAs ? ` (${m.shownAs})` : ''} ·${(m.elements || []).length} elements`),
      dataTable({ caption: `Public elements of ${m.module || 'the module'}`, rows: m.elements || [], searchPlaceholder: 'Search elements',
        columns: [{ key: 'name', label: 'Element', width: '34%' }, { key: 'kind', label: 'Kind', width: '16%' }, { key: 'description', label: 'Description', width: '50%' }] }).el))));
  // A part oml studio api left out was not answered (it is under problems): never shown as "none".
  const notAnswered = title => h('p', { class: 'message warn' }, `${title}: not answered (see below).`);
  return h('div', { class: 'stack' },
    h('div', { class: 'row' }, o.url ? h('a', { href: o.url, target: '_blank', rel: 'noopener noreferrer', text: o.url }) : h('span', { class: 'muted' }, o.urlNote || 'No live address'),
      o.details && o.details.kind ? h('span', { class: 'badge' }, o.details.kind) : null),
    o.details && o.details.description ? h('p', { text: o.details.description }) : null,
    o.exposes === undefined ? notAnswered('Exposes') : o.exposes ? contract(o.exposes, 'Exposes') : null,
    o.urlSource ? h('p', { class: 'muted small', text: `Address: ${o.urlSource}` }) : null,
    ...(o.consumedBy === undefined ? [notAnswered('Used by')]
      : o.consumedBy.length ? [h('h3', {}, 'Used by'), ...o.consumedBy.map(c => contract(c, `${c.consumer || 'Application'}${c.inApplication ? ' (its own modules)' : ''}`))] : [h('p', { class: 'muted' }, 'No application uses its elements.')]),
    ...(o.consumes === undefined ? [notAnswered('Uses')]
      : o.consumes.length ? [h('h3', {}, 'Uses'), ...o.consumes.map(c => contract(c, c.producer || 'Application'))] : [h('p', { class: 'muted' }, 'It uses no other application\'s elements.')]),
    o.consumedBySource ? h('p', { class: 'muted small', text: `Used by: ${o.consumedBySource}` }) : null,
    // Which applications "Uses" was read from, and what the answer says once about its elements (descriptions none, kinds not known).
    o.consumesSource ? h('p', { class: 'muted small', text: `Uses: ${o.consumesSource}` }) : null,
    (o.notes || []).map(n => h('p', { class: 'muted small', text: n })),
    (o.problems || []).map(p => h('p', { class: 'message warn', text: `${p.part}: ${p.reason}` })), cli(data.cli));
}
