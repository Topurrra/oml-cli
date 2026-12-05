import { h, add } from '../core/dom.js';
import { api } from '../core/api.js';
import { task, cli, errorBox, downloadLink } from '../core/ui.js';
import { dataTable, section, iconButton } from '../core/table.js';
import { viewer } from '../core/viewer.js';
import { projectPicker } from '../core/picker.js';

// The end of a session: the latest oml afk run of a project folder. The dashboard only reads (oml afk show, list);
// plan, idea, verify and report are commands the developer runs, and an install command is shown, never run.
const quote = s => /[\s"]/.test(s) ? '"' + String(s).replace(/"/g, '\\"') + '"' : s;
const list = a => Array.isArray(a) ? a : [];
const tile = (label, value, cls) => h('div', {}, h('div', { class: 'tile' }, h('span', { class: 'tile-label' }, label), h('span', { class: 'tile-value' + (cls ? ' ' + cls : '') }, String(value))));

export default {
  async render(main) {
    const project = projectPicker('afk-dir', () => load());
    const runSelect = h('select', { id: 'afk-run', 'aria-label': 'Session', title: 'Session', hidden: true });
    const show = iconButton('refresh', 'Read again', () => load(), { small: true });
    const body = h('div', { class: 'stack' });
    add(main, h('div', { class: 'toolbar' }, h('div', { class: 'grow' }, project.el), runSelect, show), body);
    runSelect.addEventListener('change', () => load(runSelect.value));
    const load = async date => {
      body.replaceChildren();
      const q = project.value() ? '?dir=' + encodeURIComponent(project.value()) : '';
      const runs = await task(show, body, 'Reading the sessions…', () => api('afk/list' + q));
      if (!runs) return;
      const dir = runs.dir || project.value();
      const names = list(runs.output && runs.output.runs);
      runSelect.replaceChildren(...names.map(r => h('option', { value: r.date }, r.date)));
      runSelect.hidden = names.length === 0;
      if (runs.code !== 0 || names.length === 0) {
        add(body, h('p', { class: 'muted afk-none' }, 'No session report yet. At the end of a session, run: ', h('code', { text: `oml afk plan --dir ${quote(dir)}` })));
        return;
      }
      const chosen = date && names.some(r => r.date === date) ? date : names[0].date;
      runSelect.value = chosen;
      const run = await task(null, body, 'Reading the run…', () => api('afk?date=' + encodeURIComponent(chosen) + (q ? '&' + q.slice(1) : '')));
      if (run) add(body, ...view(run, dir, chosen));
    };
    await load();
  },
};

function view(r, dir, date) {
  const o = r.output || {};
  if (r.code !== 0) return [errorBox(o.error || r.stderr || 'oml afk show failed.'), cli(r.cli)];
  const s = o.summary || {};
  const safety = o.safety || {};
  const out = [];
  out.push(h('div', { class: 'message ' + (safety.clean ? 'info' : safety.usageLog ? 'error' : 'warn'), role: safety.clean ? 'status' : 'alert' },
    h('strong', {}, safety.clean ? 'Nothing reached a server. ' : safety.usageLog ? 'A gated command ran. ' : 'Not checked. '), safety.text || ''));
  out.push(h('div', { class: 'tiles' }, tile('Built', s.built || 0, s.built ? 'ok' : ''), tile('Shrunk', s.shrunk || 0), tile('Dropped', s.dropped || 0), tile('Not built', s.notBuilt || 0)));
  if (list(o.problems).length) out.push(h('div', { class: 'message warn' }, h('strong', {}, 'Before you rely on this. '), h('ul', {}, list(o.problems).map(p => h('li', { text: p })))));
  if (o.clusterWarning) out.push(h('div', { class: 'message warn' }, h('strong', {}, 'Clustered evidence. '), o.clusterWarning));

  const idea = (title, key, built) => {
    const items = list(o[key]).map(i => ({ ...i, searchText: [i.sees, i.person, i.evidence, i.reason, i.module].join(' ') }));
    if (key === 'built' && o.combined) items.push({ ...o.combined, title: o.combined.title || 'All kept ideas together' });
    const sec = section(title, { key: 'afk-' + key });
    sec.count(items.length);
    const detail = i => h('div', { class: 'stack' },
      h('dl', { class: 'kv' },
        ...[['A user sees', i.sees], ['Who gains', i.person], ['Evidence', i.evidence], ['Risk', i.risk], [built ? 'Why this size' : 'Why not', i.reason], ['Module', i.module]]
          .filter(([, v]) => v).flatMap(([k, v]) => [h('dt', { text: k }), h('dd', { text: v })]),
        ...(built ? [['Staged file', i.staged && i.staged.path], ['Review', i.review && i.review.path], ['Test scenarios', i.scenarios && i.scenarios.path], ['Preview', i.preview && i.preview.path]]
          .filter(([, v]) => v).flatMap(([k, v]) => [h('dt', { text: k }), h('dd', {}, h('code', { text: v }))]) : [])),
      list(i.incomplete).length ? h('div', { class: 'message warn' }, h('strong', {}, 'Not complete. '), h('ul', {}, list(i.incomplete).map(p => h('li', { text: p })))) : null,
      list(i.verify && i.verify.risks).length ? h('div', { class: 'message warn' }, h('strong', {}, 'Review risks. '), h('ul', {}, i.verify.risks.map(p => h('li', { text: p })))) : null,
      built && i.installCommand ? h('div', {}, h('p', { class: 'hint' }, 'Run this yourself, after your yes. oml afk never installs.'), cli(i.installCommand)) : null);
    add(sec.body, dataTable({
      caption: title, rows: items, empty: 'None.', searchPlaceholder: 'Search ideas',
      columns: [{ key: 'id', label: 'Id', width: '10%', render: i => h('code', { text: i.id }) }, { key: 'title', label: 'Idea', width: '50%' },
        { key: 'kind', label: 'Kind', width: '14%', render: i => h('span', { class: 'badge' }, i.kind || '') }, { key: 'size', label: 'Size', width: '12%' },
        { key: 'visual', label: 'Check', width: '14%', render: i => i.visual ? h('span', { class: 'badge warn' }, i.visual) : (i.verify && i.verify.ok ? h('span', { class: 'badge ok' }, 'verified') : '') }],
      filters: [{ key: 'kind', label: 'Kinds' }], detail, rowKey: i => i.id,
    }).el);
    return sec.el;
  };
  out.push(idea('What was built', 'built', true), idea('What was dropped', 'dropped', false), idea('Ideas not built', 'notBuilt', false));

  const cand = section('Ranked evidence', { key: 'afk-candidates', open: false });
  cand.count(list(o.candidates).length);
  add(cand.body, dataTable({
    caption: 'Candidates', rows: list(o.candidates), empty: 'No evidence yet: oml afk plan.', searchPlaceholder: 'Search evidence', sort: { key: 'rank' },
    columns: [{ key: 'id', label: 'Id', width: '8%', render: c => h('code', { text: c.id }) }, { key: 'score', label: 'Score', width: '8%', num: true },
      { key: 'area', label: 'Where', width: '22%' }, { key: 'title', label: 'Evidence', width: '42%' }, { key: 'kind', label: 'Kind', width: '10%', render: c => h('span', { class: 'badge' }, c.kind || '') },
      { key: 'idea', label: 'Idea', width: '10%', render: c => c.idea ? h('code', { text: c.idea }) : '' }],
    filters: [{ key: 'kind', label: 'Kinds' }], rowKey: c => c.id,
  }).el);
  out.push(cand.el);

  const looked = section('What was not looked at', { key: 'afk-not-looked', open: false });
  looked.count(list(o.notLookedAt).length);
  add(looked.body, list(o.notLookedAt).length ? h('ul', {}, list(o.notLookedAt).map(t => h('li', { text: t }))) : h('p', { class: 'muted' }, 'Every evidence source was read.'));
  out.push(looked.el);

  const report = section('The report', { key: 'afk-report' });
  add(report.body,
    o.reportFile ? h('div', { class: 'stack' },
      h('div', { class: 'row' }, r.download ? downloadLink(r.download, 'Download HTML', `afk-${date}.html`) : null, o.reportStale ? h('span', { class: 'badge warn' }, 'older than the ideas') : null),
      r.view ? viewer({ view: r.view, title: 'afk report ' + date, width: 1000, height: 1100, themed: true }) : null)
      : h('p', { class: 'muted' }, 'No report file yet.'),
    cli(`oml afk report --dir ${quote(dir)} --date ${date}`));
  out.push(report.el);
  return out;
}
