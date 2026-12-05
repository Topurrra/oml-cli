// Memories: what agents really learned about a project, the records of its memory (.oml/memory). Search and filter,
// one line per record (the whole text in a popup), and Edit: saving adds a new record that supersedes the old one
// (memory is append-only, the old one stays in the history), Retract takes one back with a reason. When the project's
// memory.write is off, editing is off and the page says why in one line.
import { h, add, icon } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, toast, errorBox } from '../core/ui.js';
import { dataTable } from '../core/table.js';
import { oneLine, formPopup } from '../core/popup.js';
import { projectPicker } from '../core/picker.js';
import { num, day } from '../core/format.js';

let fieldId = 0;
const field = (label, control, hint) => {
  const id = 'mem-field-' + (++fieldId);
  control.id = id;
  return h('div', { class: 'field' }, h('label', { for: id }, label), control, hint ? h('p', { class: 'hint' }, hint) : null);
};

export default {
  async render(main) {
    const project = projectPicker('memory-dir', () => load());
    const all = h('input', { type: 'checkbox', id: 'memory-all' });
    const status = h('div');
    const out = h('div');
    let current = null;
    const table = dataTable({
      caption: 'Memories', empty: 'No records yet.', searchPlaceholder: 'Search what agents learned',
      columns: [
        { key: 'kind', label: 'Kind', width: '9%', render: r => h('span', { class: 'badge' + (r.kind === 'trap' ? ' warn' : '') }, r.kind) },
        { key: 'text', label: 'What', width: '40%', render: r => [oneLine(r.text, 'Memory ' + r.id), r.status ? h('span', { class: 'tiny muted' }, ` ${r.status}`) : null] },
        { key: 'why', label: 'Why', width: '20%', render: r => oneLine(r.why, 'Why') },
        { key: 'scope', label: 'Scope', width: '12%', render: r => r.scope ? h('code', { text: r.scope }) : h('span', { class: 'muted small' }, 'whole project') },
        { key: 'date', label: 'Date', width: '10%', render: r => day(r.date) || r.date, value: r => r.date },
        { key: 'edit', label: '', width: '9%', sortable: false, render: r => {
          const b = h('button', { class: 'button small', type: 'button', disabled: !!(current && current.readOnly) || !!r.status, title: current && current.readOnly ? current.readOnly : r.status ? 'This record was replaced' : 'Edit this record' }, icon('dif'), 'Edit');
          b.setAttribute('aria-label', 'Edit record ' + r.id);
          b.addEventListener('click', () => edit(r));
          return b;
        } },
      ],
      filters: [{ key: 'kind', label: 'Kinds' }, { key: 'scope', label: 'Scopes' }],
      sort: { key: 'date', desc: true },
    });
    all.addEventListener('change', () => load());
    add(main, h('div', { class: 'toolbar' }, h('div', { class: 'grow' }, project.el), h('label', { class: 'check inline small', for: 'memory-all' }, all, 'Show replaced')),
      status, out, table.el);

    async function load() {
      const q = [project.value() ? 'dir=' + encodeURIComponent(project.value()) : '', all.checked ? 'all=1' : ''].filter(Boolean).join('&');
      const data = await task(null, out, 'Reading the memory…', () => api('memory' + (q ? '?' + q : '')));
      if (!data) return;
      current = data;
      status.replaceChildren(data.readOnly ? h('p', { class: 'message info', id: 'memory-readonly' }, data.readOnly, ' ', h('a', { href: '#/config' }, 'Settings')) : '');
      if (!data.exists) {
        out.replaceChildren(h('p', { class: 'muted' }, 'This project has no memory yet. Agents start one, or run: '), cli(data.next));
        table.update([]);
        return;
      }
      out.replaceChildren(h('p', { class: 'prov' }, `${data.file} · ${num((data.records || []).length)} shown of ${num(data.total)} records`),
        data.damaged ? h('p', { class: 'message warn' }, `${data.damaged} record(s) failed their check. Run: `, h('code', { text: 'oml memory doctor' })) : null);
      table.update((data.records || []).map(r => ({ ...r, searchText: [r.elements, r.tags, r.src].filter(Boolean).join(' ') })));
    }

    // Edit: a new record that supersedes this one. Retract: takes it back, with a reason.
    function edit(r) {
      const text = h('textarea', { rows: 4, maxlength: 300, spellcheck: 'true' }); text.value = r.text;
      const why = h('input', { type: 'text', maxlength: 200, value: r.why || '' });
      const kind = h('select', {}, (current.kinds || []).map(k => h('option', { value: k, selected: k === r.kind }, k)));
      const scope = h('input', { type: 'text', maxlength: 40, value: r.scope || '', placeholder: 'Empty: the whole project', spellcheck: 'false' });
      const retract = h('button', { class: 'button small', type: 'button' }, icon('trash'), 'Retract');
      const p = formPopup(`Edit record ${r.id}`, [
        field('What agents learned', text, 'One fact. Never a password, key or token.'),
        h('div', { class: 'grid-2' }, field('Kind', kind), field('Scope (module)', scope)),
        field('Why', why),
        h('p', { class: 'hint' }, 'Saving adds a new record that replaces this one; the old one stays in the history.'),
        h('div', { class: 'row' }, retract),
      ], 'Save', async box => {
        const body = { dir: current.dir, id: r.id, text: text.value, why: why.value, kind: kind.value, scope: scope.value };
        try {
          const res = need(await api('memory/edit', body));
          const o = res.output || {};
          toast(o.duplicate ? 'Nothing changed: the same record exists' : `Saved as record ${o.id}`);
          await load();
          return true;
        } catch (e) { box.replaceChildren(errorBox(e)); return false; }
      });
      retract.addEventListener('click', async () => {
        const reason = h('input', { type: 'text', maxlength: 200, placeholder: 'Why it is no longer true' });
        p.close();
        formPopup(`Retract record ${r.id}`, [h('p', { class: 'small' }, r.text), field('Why', reason)], 'Retract', async box => {
          try { need(await api('memory/retract', { dir: current.dir, id: r.id, why: reason.value })); toast(`Record ${r.id} retracted`); await load(); return true; }
          catch (e) { box.replaceChildren(errorBox(e)); return false; }
        });
      });
    }

    await load();
  },
};
