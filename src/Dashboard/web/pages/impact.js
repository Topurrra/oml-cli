// Impact, as three steps: 1 the module (the page builds or refreshes its application map by itself, with progress),
// 2 the element, picked from a searchable list of that module's elements, 3 one button. The answer comes in plain words
// first (who uses it, what breaks, what to test), then the full report (oml map impact --html) to read or send.
import { h, add, icon } from '../core/dom.js';
import { api, need, inspect } from '../core/api.js';
import { task, reportView, cli, fileName } from '../core/ui.js';
import { store } from '../core/store.js';
import { moduleChooser } from '../core/picker.js';
import { num, count } from '../core/format.js';

const GROUPS = [
  ['serverActions', 'Server actions'], ['serviceActions', 'Service actions'], ['clientActions', 'Client actions'], ['entities', 'Entities'],
  ['staticEntities', 'Static entities'], ['structures', 'Structures'], ['screens', 'Screens'], ['blocks', 'Blocks'],
  ['restServices', 'Exposed REST methods'], ['restClients', 'Consumed REST methods'], ['timers', 'Timers'], ['processes', 'Processes'],
];
const FIRST = 12;

// A list that shows its first rows and a "Show all" for the rest: never cut silently.
function shortList(items, render, what) {
  const ul = h('ul', { class: 'impact-list' }, items.slice(0, FIRST).map(render));
  const more = items.length > FIRST ? h('button', { class: 'button small', type: 'button', onclick: e => { add(ul, items.slice(FIRST).map(render)); e.currentTarget.remove(); } }, `Show all ${num(items.length)} ${what}`) : null;
  return h('div', {}, ul, more);
}

// The plain-words answer from the report's data.
function plain(report) {
  if (!report) return null;
  const rings = report.rings || {};
  const direct = rings.direct || [];
  const flows = [...direct, ...(rings.near || []), ...(rings.further || [])];
  const apps = report.applications || [];
  const tests = report.tests || [];
  const level = report.reach && report.reach.level;
  return h('div', { class: 'stack' },
    h('div', { class: 'impact-verdict ' + (level === 'wide' ? 'fail' : level === 'medium' ? 'warn' : 'ok') },
      h('p', { class: 'impact-headline' }, report.headline || report.title || ''), report.verdict ? h('p', { class: 'muted' }, report.verdict) : null),
    (report.notFound || []).length ? h('p', { class: 'message warn' }, 'Not in the map: ', report.notFound.join(', '), '. Rebuild the map: pick the module again.') : null,
    report.stale ? h('p', { class: 'message warn', text: report.stale }) : null,
    h('div', { class: 'impact-grid' },
      h('section', { class: 'card', 'aria-labelledby': 'impact-who' }, h('h2', { id: 'impact-who' }, 'Who uses it'),
        apps.length ? shortList(apps, a => h('li', {}, h('strong', {}, a.application), h('span', { class: 'muted small' }, ` · ${count(a.flows, 'flow')}${a.changedHere ? ' · changed here' : ''}`)), 'applications')
          : h('p', { class: 'muted' }, 'Nothing in the map uses it.')),
      h('section', { class: 'card', 'aria-labelledby': 'impact-breaks' }, h('h2', { id: 'impact-breaks' }, 'What can break'),
        flows.length ? [h('p', { class: 'muted small' }, `${count(direct.length, 'flow')} call it directly, ${num(flows.length - direct.length)} through others`),
          shortList(flows, f => h('li', {}, h('code', { text: f.name || f.flow }), h('span', { class: 'muted small' }, ` ${f.module || ''}${f.kind ? ' · ' + f.kind : ''}`)), 'flows')]
          : h('p', { class: 'muted' }, 'No flow runs it.')),
      h('section', { class: 'card', 'aria-labelledby': 'impact-test' }, h('h2', { id: 'impact-test' }, 'What to test'),
        tests.length ? shortList(tests, t => h('li', {}, h('strong', {}, t.what), t.why ? h('div', { class: 'muted small' }, t.why) : null), 'tests')
          : h('p', { class: 'muted' }, 'Nothing to test beyond the element itself.'))));
}

export default {
  async render(main) {
    let project = null, moduleName = '', picked = null;
    const step = (n, title, body) => h('section', { class: 'card impact-step', 'aria-labelledby': 'impact-step-' + n },
      h('h2', { id: 'impact-step-' + n }, h('span', { class: 'step-number' }, String(n)), title), body);

    // Step 1: the module, and its map.
    const mapOut = h('div', { 'aria-live': 'polite' });
    // Step 2: the elements.
    const search = h('input', { type: 'search', id: 'impact-search', placeholder: 'Search the elements', autocomplete: 'off', spellcheck: 'false', disabled: true });
    const list = h('div', { class: 'impact-elements' }, h('p', { class: 'muted small' }, 'Pick a module first.'));
    const pickedLine = h('p', { class: 'hint' });
    // Step 3: the answer.
    const go = h('button', { class: 'button primary', type: 'button', id: 'impact-run', disabled: true }, icon('impact'), 'Show impact');
    const out = h('div', { class: 'stack' });

    const chooser = moduleChooser({ label: 'Module', onPick: path => prepare(path) });
    add(main,
      step(1, 'Pick the module', [chooser.el, mapOut]),
      step(2, 'Pick the element', [h('label', { for: 'impact-search', class: 'sr-only' }, 'Search the elements'), search, list, pickedLine]),
      step(3, 'Show the impact', h('div', { class: 'toolbar' }, go)),
      out);

    search.addEventListener('input', () => {
      const q = search.value.trim().toLowerCase();
      list.querySelectorAll('li').forEach(li => { li.hidden = !!q && !li.dataset.name.includes(q); });
      list.querySelectorAll('.impact-group').forEach(g => { g.hidden = ![...g.querySelectorAll('li')].some(li => !li.hidden); });
    });

    async function prepare(path) {
      project = null; picked = null; go.disabled = true; search.disabled = true; out.replaceChildren(); pickedLine.textContent = '';
      list.replaceChildren(h('p', { class: 'muted small' }, 'Reading the module…'));
      // The map: built the first time (it reads every module of the folder), refreshed after (only changed files).
      const map = await task(null, mapOut, `Preparing the application map of ${fileName(path.replace(/[\\/][^\\/]*$/, ''))}… The first time reads every module of the folder.`,
        async () => need(await api('impact/map', { path }), [0, 1]));
      if (map) {
        project = map.project;
        const o = map.output || {};
        mapOut.replaceChildren(h('p', { class: 'hint' }, `Map ${map.project} · ${count(o.files ?? o.modules ?? 0, 'file')}` + ((o.failed || []).length ? ` · ${o.failed.length} could not be read` : '')), cli(map.cli));
      }
      const data = await task(null, list, 'Reading the elements…', () => inspect(path));
      if (!data) return;
      const o = data.output || {};
      moduleName = o.name || fileName(path).replace(/\.oml$/i, '');
      const groups = [];
      for (const [key, title] of GROUPS) {
        let items = (o[key] || []).map(x => ({ name: x.name, element: x.flow && key === 'screens' ? `${x.flow}/${x.name}` : x.name }));
        if (key === 'restServices' || key === 'restClients') items = (o[key] || []).flatMap(a => (a.methods || []).map(m => ({ name: `${a.name}.${m.name}`, element: `${a.name}.${m.name}`, sub: `${m.method || ''} ${m.url || ''}`.trim() })));
        if (!items.length) continue;
        groups.push(h('div', { class: 'impact-group' }, h('p', { class: 'impact-group-title' }, title, h('span', { class: 'count' }, String(items.length))),
          h('ul', {}, items.map(item => {
            const b = h('button', { type: 'button', class: 'impact-element', 'aria-pressed': 'false' }, item.name, item.sub ? h('span', { class: 'tiny muted' }, ' ' + item.sub) : null);
            b.addEventListener('click', () => {
              list.querySelectorAll('.impact-element[aria-pressed="true"]').forEach(x => x.setAttribute('aria-pressed', 'false'));
              b.setAttribute('aria-pressed', 'true');
              picked = item.element.includes('.') && key.startsWith('rest') ? item.element : `${moduleName}.${item.element}`;
              pickedLine.replaceChildren('Picked: ', h('code', { text: picked }));
              go.disabled = !project;
              store.set('impact-last', { path, element: item.element });
              go.focus();
            });
            return h('li', { 'data-name': item.name.toLowerCase() }, b);
          }))));
      }
      list.replaceChildren(...(groups.length ? groups : [h('p', { class: 'muted' }, 'This module has no elements of its own to trace.')]));
      search.disabled = !groups.length;
      if (!project) pickedLine.textContent = 'The map could not be built: see step 1.';
    }

    go.addEventListener('click', async () => {
      if (!picked || !project) return;
      const data = await task(go, out, `Tracing ${picked}…`, async () => need(await api('map/impact', { project, elements: [picked] })));
      if (!data) return;
      add(out, plain(data.report), h('details', { class: 'card impact-details' }, h('summary', {}, 'The full report'), reportView(data, 'Impact report', 'impact')));
      out.scrollIntoView({ block: 'start' });
    });

    if (chooser.value()) await prepare(chooser.value());
  },
};
