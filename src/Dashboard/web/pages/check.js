// Check a module: oml check <module.oml> through the dashboard's runner (POST module/check). Read only: the server
// takes the module path and nothing else, so rules files, reports and team checks stay in the CLI.
// The module is remembered; #/check?run=1 (Home's "Check <module>") checks it at once: one click from Home.
import { h, add, icon } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, fileName, emptyState } from '../core/ui.js';
import { setModule, hashParams } from '../core/state.js';
import { noModules } from '../core/workset.js';
import { moduleChooser } from '../core/picker.js';
import { dataTable } from '../core/table.js';
import { prov, time, num } from '../core/format.js';

const SEV = { high: 'fail', medium: 'warn', low: '' };

function result(data) {
  const o = data.output || {};
  const s = o.summary || {};
  const findings = o.findings || [];
  const parts = [
    h('div', { class: 'figures' },
      figure('Findings', num(s.findings ?? findings.length)), figure('High', num(s.high || 0), s.high ? 'fail' : ''),
      figure('Medium', num(s.medium || 0), s.medium ? 'warn' : ''), figure('Low', num(s.low || 0))),
    prov('oml check', data.module, time(data.checkedAt)),
  ];
  if (!findings.length) parts.push(emptyState('No findings', `oml check found nothing to fix in ${data.module}`, h('a', { class: 'button', href: '#/impact' }, icon('impact'), 'Impact of a change')));
  else parts.push(dataTable({
    caption: 'Findings', rows: findings.map(f => ({ ...f, where: f.element || f.module })), searchPlaceholder: 'Search findings, elements, fixes',
    columns: [
      { key: 'severity', label: 'Severity', width: '11%', render: f => h('span', { class: 'badge ' + (SEV[f.severity] ?? '') }, f.severity), value: f => ({ high: 0, medium: 1, low: 2 })[f.severity] ?? 3 },
      { key: 'title', label: 'Finding', width: '25%', render: f => [h('strong', {}, f.title), h('div', { class: 'tiny muted' }, f.category)] },
      { key: 'where', label: 'Element', width: '18%', render: f => h('code', { text: f.where }) },
      { key: 'detail', label: 'Why', width: '24%' },
      { key: 'fix', label: 'Fix', width: '22%' },
    ],
    filters: [{ key: 'severity', label: 'Severities' }, { key: 'category', label: 'Categories' }],
    sort: { key: 'severity' }, pageSize: 30,
  }).el);
  if ((s.skipped || []).length) parts.push(h('p', { class: 'message warn', text: 'Not checked: ' + s.skipped.map(x => typeof x === 'string' ? x : (x.name || JSON.stringify(x))).join(', ') }));
  parts.push(cli(data.cli));
  return h('div', { class: 'stack' }, parts);
}

function figure(label, value, tone) {
  return h('div', { class: 'figure' }, h('span', { class: 'figure-label' }, label), h('strong', { class: 'figure-value' + (tone ? ' ' + tone : '') }, value));
}

export default {
  async render(main) {
    const out = h('div', { class: 'stack' });
    const where = h('p', { class: 'hint check-where' });
    const run = h('button', { class: 'button primary', type: 'button', id: 'check-run' }, icon('check'), 'Check');
    // The module picker of this page: the modules in use, a file, or a folder's modules. Picking one checks it at once.
    const chooser = moduleChooser({ label: 'Module', onPick: path => { where.textContent = path; go(); } });
    const go = async () => {
      const path = chooser.value();
      if (!path) { out.replaceChildren(h('p', { class: 'message warn' }, 'Choose a module first: a file, or a folder with modules.')); return; }
      setModule(path);
      where.textContent = path;
      const data = await task(run, out, `Checking ${fileName(path)}…`, async () => need(await api('module/check', { path }), [0, 1]));
      if (data) out.replaceChildren(result(data));
    };
    run.addEventListener('click', go);
    where.textContent = chooser.value();
    add(main, h('section', { class: 'card', id: 'check-picker' }, chooser.el, where, h('div', { class: 'toolbar' }, run, h('span', { class: 'hint' }, 'Read only: nothing is changed'))), out);
    if (!chooser.value()) add(out, noModules(() => { chooser.refresh(); where.textContent = chooser.value(); }, 'Choose a module above, or use the ones in this folder'));
    if (hashParams().get('run') === '1' && chooser.value()) { history.replaceState(null, '', '#/check'); await go(); }
  },
};
