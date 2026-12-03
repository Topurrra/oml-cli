import { h, add } from '../core/dom.js';
import { store } from '../core/store.js';
import { api, need } from '../core/api.js';
import { task, reportView, dropZone, readFiles, toast, cli, fileName } from '../core/ui.js';
import { section, actionButton } from '../core/table.js';

const lines = text => String(text || '').split(/\r?\n/).map(s => s.trim().replace(/^"(.*)"$/, '$1')).filter(Boolean);

// Impact: the plain report for people (oml map impact --html). One form: which map, what changed (names, or the change
// file that oml review or oml check --diff printed), and, folded, the saved versions for who published what. One button.
// The report takes the full width below, in the dashboard's look, with Download HTML: a file people without oml open.
export default {
  id: 'impact', group: 'Module', title: 'Impact',
  description: 'What a change touches, in plain words for developers, testers and leads: how big the change is, what to test as a checklist, which applications it touches and what changed. Saved as one HTML file anyone can open.',
  async render(main) {
    const out = h('div', { class: 'stack' });
    const maps = await api('map/list');
    const list = (maps.output && maps.output.maps) || [];
    if (!list.length) {
      add(main, h('div', { class: 'card' }, h('h2', {}, 'No application map yet'),
        h('p', { class: 'muted' }, 'The impact report reads the application map of a project. Build it once from the folder with the project\'s .oap or .oml files:'),
        cli('oml map build <project> --in <folder>')));
      return;
    }
    const project = h('select', { id: 'impact-project' }, list.map(m => h('option', { value: m.project }, m.project + (m.builtAt ? ' (built ' + String(m.builtAt).slice(0, 10) + ')' : ''))));
    if (list.some(m => m.project === store.get('impact-project', ''))) project.value = store.get('impact-project', '');
    const elements = h('textarea', { id: 'impact-elements', class: 'code', rows: 3, spellcheck: 'false', placeholder: 'GetCreditLines\nOrdersCore.Order_Save' });
    elements.value = store.get('impact-elements', '');
    const change = h('input', { type: 'text', id: 'impact-change', class: 'code', spellcheck: 'false', placeholder: 'C:\\Work\\review.json (empty: only the names above)', value: store.get('impact-change', '') });
    const versions = h('textarea', { id: 'impact-versions', class: 'code', rows: 2, spellcheck: 'false', placeholder: 'C:\\Work\\orders-versions.json (one per line)' });
    versions.value = store.get('impact-versions', '');
    let changeFiles = null, versionFiles = null;
    const droppedChange = h('p', { class: 'hint' });
    const droppedVersions = h('p', { class: 'hint' });

    let busy = false;
    const run = actionButton('impact', 'Make the report', async () => {
      if (busy) { toast('A report is being made. Wait for it to finish.'); return; }
      const body = {
        project: project.value, elements: lines(elements.value), change: change.value.trim().replace(/^"(.*)"$/, '$1') || undefined,
        versions: lines(versions.value), changeFiles: changeFiles || undefined, versionFiles: versionFiles || undefined,
      };
      if (!body.elements.length && !body.change && !body.changeFiles) { elements.focus(); toast('Type an element name, or give a change file.'); return; }
      store.set('impact-project', project.value); store.set('impact-elements', elements.value); store.set('impact-change', change.value); store.set('impact-versions', versions.value);
      busy = true;
      try {
        const data = await task(run, out, 'Reading the map and writing the report…', async () => need(await api('map/impact', body)));
        if (data) { add(out, reportView(data, 'Impact report', 'impact')); out.scrollIntoView({ block: 'start' }); }
      } finally { busy = false; }
    }, { primary: true });

    const form = section('What changed', { key: 'impact-form' });
    add(form.body,
      h('div', { class: 'field' }, h('label', { for: 'impact-project' }, 'Application map (--project)'), project),
      h('div', { class: 'field' }, h('label', { for: 'impact-elements' }, 'Elements, one per line'), elements,
        h('p', { class: 'hint' }, 'A name, or Module.Name for one module: an action, entity, REST method, screen path or process.')),
      h('div', { class: 'field' }, h('label', { for: 'impact-change' }, 'Or a change file (--change)'), change,
        h('p', { class: 'hint' }, 'What oml review or oml check --diff printed, saved as .json; or a .txt list of names. You can also drop it here.')),
      dropZone('.json,.txt', 'Drop a change file', async files => {
        changeFiles = await readFiles(files.slice(0, 1), ['.json', '.txt']);
        droppedChange.textContent = 'Change file: ' + changeFiles[0].name + ' (used instead of the path above)';
      }), droppedChange,
      h('div', { class: 'toolbar' }, run));

    const who = section('Who published what (optional)', { key: 'impact-versions', open: false });
    add(who.body,
      h('p', { class: 'muted small' }, 'Save the versions of a module with oml studio versions <Module> > versions.json (or oml server versions), then give the files here. The report shows them as a timeline.'),
      h('div', { class: 'field' }, h('label', { for: 'impact-versions' }, 'Versions files (--versions)'), versions),
      dropZone('.json', 'Drop versions files', async files => {
        versionFiles = await readFiles(files, ['.json']);
        droppedVersions.textContent = 'Versions: ' + versionFiles.map(f => fileName(f.name)).join(', ');
      }), droppedVersions);

    add(main, form.el, who.el, out);
  },
};
