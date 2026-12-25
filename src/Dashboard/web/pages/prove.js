// Formal proofs (OMLean): run `oml prove` (v1, guard, math, nested) and `oml prove diff`
// with --scale-rounding and rounding-mode controls. Read only: nothing changes a module.
import { h, add, icon } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, fileName } from '../core/ui.js';
import { moduleChooser, choosePath } from '../core/picker.js';

const STATUS_BADGE = {
  proved: 'ok',
  equivalent: 'ok',
  counterexample: 'fail',
  changed: 'fail',
  invalid: 'fail',
  'tool-error': 'fail',
  unsupported: 'warn',
  inconclusive: 'warn',
};

function renderResult(data, kind) {
  const o = data.output || {};
  const status = String(o.status || (data.code === 0 ? (kind === 'diff' ? 'equivalent' : 'proved') : 'inconclusive'));
  const badgeClass = 'badge ' + (STATUS_BADGE[status] ?? '');
  const parts = [
    h('div', { class: 'toolbar' },
      h('span', { class: badgeClass }, status),
      h('strong', {}, o.action || ''),
      h('span', { class: 'tiny muted' }, o.scope ? `(${o.scope})` : '')),
  ];
  if (o.message) parts.push(h('p', {}, o.message));
  if (o.auditSha256) {
    parts.push(h('p', { class: 'tiny muted' }, 'Audit SHA-256: ', h('code', { text: o.auditSha256 })));
  }
  if (o.witness) {
    parts.push(h('details', { open: true },
      h('summary', {}, 'Witness'),
      h('pre', {}, JSON.stringify(o.witness, null, 2))));
  }
  if (Array.isArray(o.warnings) && o.warnings.length) {
    parts.push(h('div', { class: 'stack' },
      h('strong', {}, `Warnings (${o.warnings.length})`),
      ...o.warnings.map(w => h('p', { class: 'message ' + (w.severity === 'error' ? 'fail' : 'warn') },
        `[${w.code}] ${w.message}`))));
  }
  if (data.stderr) parts.push(h('p', { class: 'message warn', text: data.stderr }));
  parts.push(cli(data.cli));
  return h('section', { class: 'card stack' }, parts);
}

function fileRow(labelText, input, types) {
  const pick = h('button', { class: 'button', type: 'button' }, 'Browse…');
  pick.addEventListener('click', async () => {
    const p = await choosePath({ title: labelText, types, start: input.value });
    if (p) input.value = p;
  });
  return h('div', { class: 'toolbar' },
    h('label', { class: 'cfg-name', style: 'min-width:130px' }, labelText),
    h('div', { class: 'grow' }, input),
    pick);
}

export default {
  async render(main) {
    let cfgScaleRounding = 'auto';
    let cfgRounding = 'half-away';
    try {
      const cfg = await api('config');
      const settings = cfg?.output?.settings || [];
      const find = k => settings.find(s => s.key === k)?.value;
      if (find('prove.scaleRounding')) cfgScaleRounding = find('prove.scaleRounding');
      if (find('prove.rounding')) cfgRounding = find('prove.rounding');
    } catch { /* defaults stay */ }

    // --- Section 1: Prove a contract (`oml prove`) ---
    const proveOut = h('div', { class: 'stack' });
    const proveChooser = moduleChooser({ label: 'Module', onPick: () => {} });
    const actionInput = h('input', { type: 'text', placeholder: 'Server Action name, e.g. CheckoutOrder' });
    const modeSelect = h('select', {},
      h('option', { value: 'v1' }, 'v1 contract + bindings'),
      h('option', { value: 'guard' }, 'Guard profile (--guard-contract)'),
      h('option', { value: 'math' }, 'Bounded decimal math (--math-contract)'),
      h('option', { value: 'nested' }, 'Nested action contracts (--nested-contract)'));
    const contractInput = h('input', { type: 'text', placeholder: 'Path to contract .json' });
    const bindingsInput = h('input', { type: 'text', placeholder: 'Path to bindings .json (v1 only)' });
    const bindingsRow = fileRow('Bindings JSON', bindingsInput, ['.json']);
    const srSelect = h('select', {},
      ...['auto', 'warn', 'fail', 'off'].map(v => {
        const opt = h('option', { value: v }, v);
        if (v === cfgScaleRounding) opt.selected = true;
        return opt;
      }));
    const syncMode = () => { bindingsRow.hidden = modeSelect.value !== 'v1'; };
    modeSelect.addEventListener('change', syncMode);
    syncMode();

    const proveBtn = h('button', { class: 'button primary', type: 'button', id: 'prove-run' }, icon('check'), 'Prove');
    proveBtn.addEventListener('click', async () => {
      const mod = proveChooser.value();
      const action = actionInput.value.trim();
      const contract = contractInput.value.trim();
      if (!mod || !action || !contract) {
        proveOut.replaceChildren(h('p', { class: 'message warn' }, 'Choose a module, action name, and contract JSON file.'));
        return;
      }
      const payload = {
        module: mod,
        action,
        mode: modeSelect.value,
        contract,
        scaleRounding: srSelect.value,
      };
      if (modeSelect.value === 'v1') payload.bindings = bindingsInput.value.trim();
      const data = await task(proveBtn, proveOut, `Proving ${fileName(mod)} / ${action}…`,
        async () => need(await api('prove', payload), [0, 1, 2, 3, 4, 5]));
      if (data) proveOut.replaceChildren(renderResult(data, 'prove'));
    });

    // --- Section 2: Relational diff (`oml prove diff`) ---
    const diffOut = h('div', { class: 'stack' });
    const beforeInput = h('input', { type: 'text', placeholder: 'Path to before .oml' });
    const afterInput = h('input', { type: 'text', placeholder: 'Path to after .oml' });
    const diffActionInput = h('input', { type: 'text', placeholder: 'Server Action name, e.g. ApproveAmount' });
    const scaleInput = h('input', { type: 'number', min: '0', max: '12', value: '2', style: 'width:90px' });
    const roundSelect = h('select', {},
      h('option', { value: 'half-away' }, 'half-away (OutSystems)'),
      h('option', { value: 'floor' }, 'floor (toward -∞)'));
    roundSelect.value = cfgRounding;
    const domainsInput = h('input', { type: 'text', placeholder: 'Optional domains .json override' });

    const diffBtn = h('button', { class: 'button primary', type: 'button', id: 'prove-diff-run' }, icon('check'), 'Compare behavior');
    diffBtn.addEventListener('click', async () => {
      const before = beforeInput.value.trim();
      const after = afterInput.value.trim();
      const action = diffActionInput.value.trim();
      if (!before || !after || !action) {
        diffOut.replaceChildren(h('p', { class: 'message warn' }, 'Choose before .oml, after .oml, and action name.'));
        return;
      }
      const payload = {
        before,
        after,
        action,
        scale: Number(scaleInput.value || 2),
        rounding: roundSelect.value,
      };
      if (domainsInput.value.trim()) payload.domains = domainsInput.value.trim();
      const data = await task(diffBtn, diffOut, `Comparing ${action}…`,
        async () => need(await api('prove/diff', payload), [0, 1, 2, 3, 4, 5]));
      if (data) diffOut.replaceChildren(renderResult(data, 'diff'));
    });

    add(main,
      h('section', { class: 'card stack', id: 'prove-card' },
        h('h2', {}, 'Prove a contract (oml prove)'),
        proveChooser.el,
        h('div', { class: 'toolbar' },
          h('label', { class: 'cfg-name', style: 'min-width:130px' }, 'Action'),
          h('div', { class: 'grow' }, actionInput)),
        h('div', { class: 'toolbar' },
          h('label', { class: 'cfg-name', style: 'min-width:130px' }, 'Profile'),
          h('div', { class: 'grow' }, modeSelect)),
        fileRow('Contract JSON', contractInput, ['.json']),
        bindingsRow,
        h('div', { class: 'toolbar' },
          h('label', { class: 'cfg-name', style: 'min-width:130px' }, 'Scale rounding'),
          srSelect,
          h('span', { class: 'hint' }, 'Defaults from Settings → Formal proofs (OMLean)')),
        h('div', { class: 'toolbar' }, proveBtn, h('span', { class: 'hint' }, 'Zero Lean axioms · read only on modules'))),
      proveOut,
      h('section', { class: 'card stack', id: 'prove-diff-card' },
        h('h2', {}, 'Compare two versions (oml prove diff)'),
        fileRow('Before .oml', beforeInput, ['.oml']),
        fileRow('After .oml', afterInput, ['.oml']),
        h('div', { class: 'toolbar' },
          h('label', { class: 'cfg-name', style: 'min-width:130px' }, 'Action'),
          h('div', { class: 'grow' }, diffActionInput)),
        h('div', { class: 'toolbar' },
          h('label', { class: 'cfg-name', style: 'min-width:130px' }, 'Scale / Rounding'),
          scaleInput,
          roundSelect),
        fileRow('Domains JSON', domainsInput, ['.json']),
        h('div', { class: 'toolbar' }, diffBtn, h('span', { class: 'hint' }, 'Proves equivalence without a contract, or returns a distinguishing witness'))),
      diffOut);
  },
};
