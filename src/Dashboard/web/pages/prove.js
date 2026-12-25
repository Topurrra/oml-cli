// Formal proofs (OMLean): visual mix of Flow Canvas (A), Health Tiles (B), and Pill Stage (C).
// Strict CSP safe: zero inline style attributes, all SVG built with createElementNS + textContent.
import { h, add, icon } from '../core/dom.js';
import { api, need } from '../core/api.js';
import { task, cli, fileName } from '../core/ui.js';
import { moduleChooser, choosePath } from '../core/picker.js';

const SVG_NS = 'http://www.w3.org/2000/svg';
const MODE_LABEL = { v1: 'v1', guard: 'Guard', math: 'Math', nested: 'Nested', diff: 'Diff' };

function sv(tag, attrs, ...children) {
  const el = document.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === null || v === undefined || v === false) continue;
    el.setAttribute(k, String(v));
  }
  for (const ch of children.flat(Infinity)) {
    if (ch === null || ch === undefined || ch === false) continue;
    el.appendChild(ch instanceof Node ? ch : document.createTextNode(String(ch)));
  }
  return el;
}

function statusOf(output) {
  return String(output?.status || output?.outcome?.kind || '').toLowerCase();
}

function toneOf(output, code) {
  const st = statusOf(output);
  if (st === 'proved' || st === 'equivalent') return 'ok';
  if (st === 'counterexample' || st === 'changed' || st === 'invalid' || st === 'tool-error') return 'fail';
  if (st === 'unsupported' || st === 'inconclusive') return 'warn';
  if (code === 0) return 'ok';
  if (code === 1 || code === 4 || code === 5) return 'fail';
  if (code === 2 || code === 3) return 'warn';
  return 'idle';
}

function badgeText(output, code, kind) {
  const st = statusOf(output);
  if (hasRoundingWarning(output) && (st === 'unsupported' || code === 2)) return 'Rounds to 0.00';
  const map = {
    proved: 'Proved',
    equivalent: 'Same behavior',
    counterexample: 'Bug found',
    changed: 'Changed',
    unsupported: 'Blocked',
    inconclusive: 'Inconclusive',
    invalid: 'Invalid',
    'tool-error': 'Tool error',
  };
  if (map[st]) return map[st];
  if (code === undefined || code === null) return 'Ready';
  return code === 0 ? (kind === 'diff' ? 'Same behavior' : 'Proved') : 'Check';
}

function hasRoundingWarning(output) {
  return Array.isArray(output?.warnings)
    && output.warnings.some(w => w.code === 'decimal-scale-rounding-to-zero');
}

function shortSha(sha) {
  return sha && sha.length > 18 ? sha.slice(0, 8) + '…' + sha.slice(-6) : (sha || '—');
}

function miniGlyph(tone, kind) {
  const col = tone === 'ok' ? 'var(--ok)' : tone === 'warn' ? 'var(--warn)' : tone === 'fail' ? 'var(--fail)' : 'var(--line-strong)';
  if (kind === 'diff' && tone === 'fail') {
    return sv('svg', { class: 'prove-mini', viewBox: '0 0 68 22', 'aria-hidden': 'true' },
      sv('path', { d: 'M2 7 H30 L48 4 H64', fill: 'none', stroke: 'var(--ok)', 'stroke-width': 2 }),
      sv('path', { d: 'M2 15 H30 L48 18 H64', fill: 'none', stroke: 'var(--fail)', 'stroke-width': 2 }));
  }
  if (kind === 'diff' && tone === 'ok') {
    return sv('svg', { class: 'prove-mini', viewBox: '0 0 68 22', 'aria-hidden': 'true' },
      sv('line', { x1: 2, y1: 7, x2: 64, y2: 7, stroke: 'var(--ok)', 'stroke-width': 2 }),
      sv('line', { x1: 2, y1: 15, x2: 64, y2: 15, stroke: 'var(--ok)', 'stroke-width': 2 }));
  }
  if (tone === 'warn') {
    return sv('svg', { class: 'prove-mini', viewBox: '0 0 68 22', 'aria-hidden': 'true' },
      sv('line', { x1: 4, y1: 15, x2: 64, y2: 15, stroke: 'var(--line-strong)', 'stroke-width': 2 }),
      sv('path', { d: 'M36 12 C28 2 14 2 8 12', fill: 'none', stroke: col, 'stroke-width': 2 }),
      sv('circle', { cx: 36, cy: 12, r: 2.5, fill: col }));
  }
  if (tone === 'fail') {
    return sv('svg', { class: 'prove-mini', viewBox: '0 0 68 22', 'aria-hidden': 'true' },
      sv('path', { d: 'M2 11 H34 L50 18 H64', fill: 'none', stroke: col, 'stroke-width': 2, 'stroke-linecap': 'round' }),
      sv('circle', { cx: 64, cy: 18, r: 2.5, fill: col }));
  }
  return sv('svg', { class: 'prove-mini', viewBox: '0 0 68 22', 'aria-hidden': 'true' },
    sv('path', { d: 'M2 11 H20 L30 4 L42 18 H64', fill: 'none', stroke: col, 'stroke-width': 2, 'stroke-linecap': 'round', 'stroke-linejoin': 'round' }),
    sv('circle', { cx: 64, cy: 18, r: 2.5, fill: col }));
}

function verdictRing(pct, tone, text, sub) {
  const r = 45;
  const c = 2 * Math.PI * r;
  const off = c * (1 - Math.max(0, Math.min(100, pct)) / 100);
  const wrap = h('div', { class: 'prove-ring' },
    sv('svg', { viewBox: '0 0 104 104', 'aria-hidden': 'true' },
      sv('circle', { class: 'prove-ring-bg', cx: 52, cy: 52, r }),
      sv('circle', {
        class: `prove-ring-fg ${tone}`,
        cx: 52, cy: 52, r,
        'stroke-dasharray': c.toFixed(1),
        'stroke-dashoffset': off.toFixed(1),
      })),
    h('div', { class: 'prove-ring-text' },
      h('div', { class: `prove-ring-big ${tone}` }, text),
      h('div', { class: 'prove-ring-sub' }, sub)));
  return wrap;
}

function arrowMarker(id, colorVar) {
  return sv('defs', {},
    sv('marker', { id, viewBox: '0 0 10 10', refX: 8, refY: 5, markerWidth: 6, markerHeight: 6, orient: 'auto' },
      sv('path', { d: 'M0 1 L9 5 L0 9 z', fill: `var(${colorVar})` })));
}

function diagramFor(output, code, kind, fallbackAction) {
  const tone = toneOf(output, code);
  const action = output?.action || fallbackAction || 'Action';
  const uid = 'pm' + Math.random().toString(36).slice(2, 7);

  // 1. Scale-rounding zoomed number line (real warning data)
  if (hasRoundingWarning(output)) {
    const w = output.warnings.find(x => x.code === 'decimal-scale-rounding-to-zero');
    const exIn = w.exampleInput || '0.004';
    const rnd = w.roundedValue || '0.00';
    const thr = w.threshold || '0.005';
    return sv('svg', { class: 'prove-svg', viewBox: '0 0 820 198', role: 'img', 'aria-label': `Scale rounding ${exIn} to ${rnd}` },
      arrowMarker(uid, '--warn'),
      sv('rect', { x: 80, y: 92, width: 330, height: 16, rx: 8, class: 'p-box-warn' }),
      sv('rect', { x: 410, y: 92, width: 330, height: 16, rx: 8, class: 'p-box-ok' }),
      sv('text', { x: 245, y: 134, 'text-anchor': 'middle', class: 'p-t-warn' }, `Rounds to ${rnd}`),
      sv('text', { x: 575, y: 134, 'text-anchor': 'middle', class: 'p-t-ok' }, 'Saves non-zero'),
      sv('line', { x1: 80, y1: 84, x2: 80, y2: 116, class: 'p-ln' }),
      sv('text', { x: 80, y: 158, 'text-anchor': 'middle', class: 'p-t-hi p-mono' }, rnd),
      sv('line', { x1: 410, y1: 76, x2: 410, y2: 120, class: 'p-ln p-dash' }),
      sv('text', { x: 410, y: 158, 'text-anchor': 'middle', class: 'p-t-hi p-mono' }, thr),
      sv('text', { x: 410, y: 176, 'text-anchor': 'middle', class: 'p-t-sm' }, 'half-away threshold'),
      sv('line', { x1: 740, y1: 84, x2: 740, y2: 116, class: 'p-ln' }),
      sv('text', { x: 740, y: 158, 'text-anchor': 'middle', class: 'p-t-hi p-mono' }, `${w.decimals ?? 2} dec`),
      sv('circle', { cx: 344, cy: 100, r: 7, fill: 'var(--warn)' }),
      sv('text', { x: 344, y: 78, 'text-anchor': 'middle', class: 'p-t-hi p-mono' }, exIn),
      sv('path', { d: 'M 336 90 C 270 28 150 28 84 82', class: 'p-ln-warn', 'marker-end': `url(#${uid})` }),
      sv('text', { x: 210, y: 34, 'text-anchor': 'middle', class: 'p-t-warn p-halo' },
        w.bypassesZeroGuard ? `Passes > 0 guard, saved as ${rnd}` : `Can round to ${rnd}`));
  }

  // 2. Relational diff diagrams
  if (kind === 'diff' && tone === 'ok') {
    return sv('svg', { class: 'prove-svg', viewBox: '0 0 820 176', role: 'img', 'aria-label': 'Equivalent versions' },
      arrowMarker(uid, '--ok'),
      sv('rect', { x: 36, y: 30, width: 210, height: 46, rx: 10, class: 'p-box' }),
      sv('text', { x: 141, y: 58, 'text-anchor': 'middle', class: 'p-t-hi' }, 'Before'),
      sv('rect', { x: 36, y: 100, width: 210, height: 46, rx: 10, class: 'p-box' }),
      sv('text', { x: 141, y: 128, 'text-anchor': 'middle', class: 'p-t-hi' }, 'After'),
      sv('path', { d: 'M 246 53 C 310 53 310 88 370 88', class: 'p-ln-ok' }),
      sv('path', { d: 'M 246 123 C 310 123 310 88 370 88', class: 'p-ln-ok' }),
      sv('circle', { cx: 410, cy: 88, r: 32, class: 'p-box-ok' }),
      sv('text', { x: 410, y: 97, 'text-anchor': 'middle', class: 'p-t-sym' }, '≡'),
      sv('line', { x1: 442, y1: 88, x2: 545, y2: 88, class: 'p-ln-ok', 'marker-end': `url(#${uid})` }),
      sv('rect', { x: 545, y: 56, width: 235, height: 64, rx: 10, class: 'p-box-ok' }),
      sv('text', { x: 662, y: 84, 'text-anchor': 'middle', class: 'p-t-hi' }, 'Identical behavior'),
      sv('text', { x: 662, y: 104, 'text-anchor': 'middle', class: 'p-t-ok p-mono' }, '0 axioms · kernel replayed'));
  }

  if (kind === 'diff' && tone === 'fail' && output?.witness) {
    const inp = formatPairs(output.witness.inputs, 2);
    const bef = formatOutcome(output.witness.before);
    const aft = formatOutcome(output.witness.after);
    return sv('svg', { class: 'prove-svg', viewBox: '0 0 820 198', role: 'img', 'aria-label': 'Behavior changed' },
      sv('defs', {},
        sv('marker', { id: uid + 'o', viewBox: '0 0 10 10', refX: 8, refY: 5, markerWidth: 6, markerHeight: 6, orient: 'auto' },
          sv('path', { d: 'M0 1 L9 5 L0 9 z', fill: 'var(--ok)' })),
        sv('marker', { id: uid + 'f', viewBox: '0 0 10 10', refX: 8, refY: 5, markerWidth: 6, markerHeight: 6, orient: 'auto' },
          sv('path', { d: 'M0 1 L9 5 L0 9 z', fill: 'var(--fail)' }))),
      sv('text', { x: 32, y: 60, class: 'p-t-sm' }, 'BEFORE'),
      sv('rect', { x: 104, y: 30, width: 210, height: 50, rx: 10, class: 'p-box' }),
      sv('text', { x: 209, y: 60, 'text-anchor': 'middle', class: 'p-t-hi p-mono' }, clip(inp, 24)),
      sv('line', { x1: 314, y1: 55, x2: 430, y2: 55, class: 'p-ln-ok', 'marker-end': `url(#${uid}o)` }),
      sv('rect', { x: 430, y: 30, width: 350, height: 50, rx: 10, class: 'p-box-ok' }),
      sv('text', { x: 605, y: 60, 'text-anchor': 'middle', class: 'p-t-ok p-mono' }, clip(bef, 38)),
      sv('line', { x1: 32, y1: 100, x2: 780, y2: 100, class: 'p-ln p-dash' }),
      sv('text', { x: 32, y: 148, class: 'p-t-sm' }, 'AFTER'),
      sv('rect', { x: 104, y: 118, width: 210, height: 50, rx: 10, class: 'p-box' }),
      sv('text', { x: 209, y: 148, 'text-anchor': 'middle', class: 'p-t-hi p-mono' }, clip(inp, 24)),
      sv('line', { x1: 314, y1: 143, x2: 430, y2: 143, class: 'p-ln-fail', 'marker-end': `url(#${uid}f)` }),
      sv('rect', { x: 430, y: 118, width: 350, height: 50, rx: 10, class: 'p-box-fail' }),
      sv('text', { x: 605, y: 148, 'text-anchor': 'middle', class: 'p-t-fail p-mono' }, clip(aft, 38)));
  }

  // 3. Counterexample flow (real witness data)
  if (tone === 'fail' && output?.witness) {
    const inp = formatPairs(output.witness.inputs, 2);
    const act = formatOutcome(output.witness.actual);
    return sv('svg', { class: 'prove-svg', viewBox: '0 0 820 190', role: 'img', 'aria-label': 'Counterexample path' },
      arrowMarker(uid, '--fail'),
      sv('rect', { x: 24, y: 58, width: 205, height: 74, rx: 10, class: 'p-box-fail' }),
      sv('text', { x: 126, y: 90, 'text-anchor': 'middle', class: 'p-t-hi p-mono' }, clip(inp, 24)),
      sv('text', { x: 126, y: 112, 'text-anchor': 'middle', class: 'p-t-fail' }, 'Breaking input'),
      sv('line', { x1: 229, y1: 95, x2: 315, y2: 95, class: 'p-ln-fail', 'marker-end': `url(#${uid})` }),
      sv('rect', { x: 315, y: 62, width: 175, height: 66, rx: 10, class: 'p-box-soft p-dash' }),
      sv('text', { x: 402, y: 92, 'text-anchor': 'middle', class: 'p-t-md' }, clip(action.split('.').pop(), 20)),
      sv('text', { x: 402, y: 110, 'text-anchor': 'middle', class: 'p-t-sm' }, clip(output.caseId || 'obligation', 20)),
      sv('line', { x1: 490, y1: 95, x2: 565, y2: 95, class: 'p-ln-fail', 'marker-end': `url(#${uid})` }),
      sv('rect', { x: 565, y: 58, width: 230, height: 74, rx: 10, class: 'p-box-fail' }),
      sv('text', { x: 680, y: 90, 'text-anchor': 'middle', class: 'p-t-fail p-mono' }, clip(act, 26)),
      sv('text', { x: 680, y: 112, 'text-anchor': 'middle', class: 'p-t-md' }, 'Rule broken'));
  }

  // 4. Proved flow diagram
  if (tone === 'ok') {
    const cases = Array.isArray(output?.cases) && output.cases.length ? output.cases.slice(0, 3) : null;
    if (cases) {
      const ys = cases.length === 1 ? [95] : cases.length === 2 ? [55, 135] : [40, 95, 150];
      return sv('svg', { class: 'prove-svg', viewBox: '0 0 820 190', role: 'img', 'aria-label': 'Verified action cases' },
        arrowMarker(uid, '--ok'),
        sv('rect', { x: 24, y: 68, width: 150, height: 54, rx: 10, class: 'p-box' }),
        sv('text', { x: 99, y: 92, 'text-anchor': 'middle', class: 'p-t-hi' }, clip(action.split('.').pop(), 16)),
        sv('text', { x: 99, y: 110, 'text-anchor': 'middle', class: 'p-t-sm p-mono' }, 'all inputs'),
        sv('line', { x1: 174, y1: 95, x2: 245, y2: 95, class: 'p-ln-ok', 'marker-end': `url(#${uid})` }),
        sv('polygon', { points: '325,40 405,95 325,150 245,95', class: 'p-box-ok' }),
        sv('text', { x: 325, y: 99, 'text-anchor': 'middle', class: 'p-t-ok' }, '0 axioms'),
        ...cases.map((c, i) => {
          const y = ys[i];
          return [
            sv('path', { d: `M 405 95 C 455 95 455 ${y} 510 ${y} L 545 ${y}`, class: 'p-ln-ok', 'marker-end': `url(#${uid})` }),
            sv('rect', { x: 545, y: y - 22, width: 250, height: 44, rx: 10, class: 'p-box-ok' }),
            sv('text', { x: 670, y: y - 2, 'text-anchor': 'middle', class: 'p-t-hi' }, clip(c.sign || c.id || 'case', 26)),
            sv('text', { x: 670, y: y + 14, 'text-anchor': 'middle', class: 'p-t-ok' }, clip(c.expected || '✓ Proved', 32)),
          ];
        }));
    }
    return sv('svg', { class: 'prove-svg', viewBox: '0 0 820 176', role: 'img', 'aria-label': 'Proved action flow' },
      arrowMarker(uid, '--ok'),
      sv('rect', { x: 36, y: 58, width: 170, height: 58, rx: 10, class: 'p-box' }),
      sv('text', { x: 121, y: 84, 'text-anchor': 'middle', class: 'p-t-hi' }, 'All valid inputs'),
      sv('text', { x: 121, y: 102, 'text-anchor': 'middle', class: 'p-t-sm p-mono' }, clip(output?.scope || 'bounded', 22)),
      sv('line', { x1: 206, y1: 87, x2: 315, y2: 87, class: 'p-ln-ok', 'marker-end': `url(#${uid})` }),
      sv('polygon', { points: '405,36 495,87 405,138 315,87', class: 'p-box-ok' }),
      sv('text', { x: 405, y: 84, 'text-anchor': 'middle', class: 'p-t-hi' }, clip(action.split('.').pop(), 14)),
      sv('text', { x: 405, y: 102, 'text-anchor': 'middle', class: 'p-t-ok' }, 'Lean kernel'),
      sv('line', { x1: 495, y1: 87, x2: 580, y2: 87, class: 'p-ln-ok', 'marker-end': `url(#${uid})` }),
      sv('rect', { x: 580, y: 56, width: 205, height: 62, rx: 10, class: 'p-box-ok' }),
      sv('text', { x: 682, y: 84, 'text-anchor': 'middle', class: 'p-t-hi' }, '✓ Contract holds'),
      sv('text', { x: 682, y: 102, 'text-anchor': 'middle', class: 'p-t-ok p-mono' }, '0 axioms replayed'));
  }

  // 5. Idle / empty canvas
  return sv('svg', { class: 'prove-svg', viewBox: '0 0 820 150', role: 'img', 'aria-label': 'Ready to verify' },
    arrowMarker(uid, '--line-strong'),
    sv('rect', { x: 48, y: 48, width: 170, height: 54, rx: 10, class: 'p-box-soft' }),
    sv('text', { x: 133, y: 80, 'text-anchor': 'middle', class: 'p-t-md' }, clip(action.split('.').pop(), 18)),
    sv('line', { x1: 218, y1: 75, x2: 335, y2: 75, class: 'p-ln p-dash', 'marker-end': `url(#${uid})` }),
    sv('polygon', { points: '410,32 485,75 410,118 335,75', class: 'p-box' }),
    sv('text', { x: 410, y: 79, 'text-anchor': 'middle', class: 'p-t-md' }, kind === 'diff' ? 'v1 ≡ v2 ?' : 'Check rule'),
    sv('line', { x1: 485, y1: 75, x2: 600, y2: 75, class: 'p-ln p-dash', 'marker-end': `url(#${uid})` }),
    sv('rect', { x: 600, y: 48, width: 170, height: 54, rx: 10, class: 'p-box-soft' }),
    sv('text', { x: 685, y: 80, 'text-anchor': 'middle', class: 'p-t-sm' }, tone === 'idle' ? (kind === 'diff' ? 'Press Compare' : 'Press Verify') : badgeText(output, code, kind)));
}

function clip(s, n) {
  const t = String(s ?? '');
  return t.length > n ? t.slice(0, n - 1) + '…' : t;
}

function formatPairs(obj, max) {
  if (!obj || typeof obj !== 'object') return 'witness';
  const entries = Object.entries(obj).slice(0, max);
  return entries.map(([k, v]) => `${k}=${v}`).join(', ') || 'inputs';
}

function formatOutcome(out) {
  if (!out || typeof out !== 'object') return 'unknown';
  if (out.kind === 'raise') return `Raise ${String(out.target || 'error').split('-').pop()}`;
  if (out.kind === 'return') return `Return ${formatPairs(out.outputs, 2)}`;
  if (out.kind === 'call') return `Call ${String(out.target || 'op').split('-').pop()}`;
  return JSON.stringify(out);
}

function renderStage(output, code, kind, fallbackAction, cliText, stderr, extraAction) {
  const st = statusOf(output);
  const tone = toneOf(output, code);
  const label = badgeText(output, code, kind);
  const msg = output?.message || output?.outcome?.message || '';
  const audit = output?.auditSha256 || output?.outcome?.auditSha256 || '';
  const actionLabel = (output?.action && output.action !== 'unknown') ? output.action : (fallbackAction || '');
  const title = st === 'proved' ? 'All paths safe'
    : st === 'equivalent' ? '100% identical'
    : st === 'changed' ? 'Behavior changed'
    : st === 'counterexample' ? 'Rule broken'
    : hasRoundingWarning(output) ? 'Rounding trap'
    : msg ? clip(msg, 56)
    : code === null ? 'Ready' : label;
  const sub = msg || (code === null ? 'Pick an action and run.' : '');
  const ringText = tone === 'ok' ? (kind === 'diff' ? '≡' : '0')
    : tone === 'fail' ? (kind === 'diff' ? '≠' : '!')
    : tone === 'warn' ? '!' : '—';
  const ringSub = tone === 'ok' ? (kind === 'diff' ? 'match' : 'axioms')
    : tone === 'fail' ? (kind === 'diff' ? 'split' : 'bug')
    : tone === 'warn' ? 'warning' : 'ready';
  const pct = tone === 'ok' ? 100 : tone === 'warn' ? 70 : tone === 'fail' ? 25 : 0;

  const techBody = h('div', { class: 'prove-tech-body' },
    audit ? h('div', {}, 'Audit SHA-256: ', h('code', { text: shortSha(audit) })) : null,
    stderr ? h('p', { class: 'message warn', text: stderr }) : null,
    cliText ? cli(cliText) : null);

  return h('section', { class: 'card prove-stage' },
    h('div', { class: 'prove-hero' },
      verdictRing(pct, tone, ringText, ringSub),
      h('div', { class: 'prove-hero-main' },
        h('div', { class: 'row' },
          h('span', { class: `prove-chip ${tone}` }, h('span', { class: `prove-dot ${tone}` }), label),
          h('span', { class: 'tiny mono' }, actionLabel)),
        h('div', { class: 'prove-hero-title' }, title),
        h('div', { class: 'prove-hero-sub' }, sub)),
      extraAction || null),
    h('div', { class: 'prove-rule' }),
    diagramFor(output, code, kind, actionLabel),
    (audit || stderr || cliText)
      ? h('details', { class: 'prove-tech' },
        h('summary', {}, 'Technical details ▸'),
        techBody)
      : null);
}

function filePickRow(placeholder, input, types, title) {
  const pick = h('button', { class: 'button', type: 'button' }, 'Browse…');
  const normTypes = (types || []).map(t => String(t).replace(/^\./, ''));
  pick.addEventListener('click', async () => {
    const p = await choosePath({ title, mode: 'file', types: normTypes, start: input.value });
    if (p) input.value = p;
  });
  return h('div', { class: 'prove-file-row' }, input, pick);
}

export default {
  async render(main) {
    let cfgScaleRounding = 'auto';
    let cfgRounding = 'half-away';
    let savedProofs = [];
    try {
      const cfg = await api('config');
      const settings = cfg?.output?.settings || [];
      const find = k => settings.find(s => s.key === k)?.value;
      if (find('prove.scaleRounding')) cfgScaleRounding = find('prove.scaleRounding');
      if (find('prove.rounding')) cfgRounding = find('prove.rounding');
    } catch { /* keep defaults */ }
    try {
      const scan = await api('prove/scan');
      savedProofs = Array.isArray(scan?.proofs) ? scan.proofs : [];
    } catch { savedProofs = []; }

    // Shared settings gear state
    const srSel = h('select', { 'aria-label': 'Scale rounding' },
      ...['auto', 'warn', 'fail', 'off'].map(v => {
        const o = h('option', { value: v }, v);
        if (v === cfgScaleRounding) o.selected = true;
        return o;
      }));
    const rmSel = h('select', { 'aria-label': 'Rounding mode' },
      h('option', { value: 'half-away' }, 'half-away (OutSystems)'),
      h('option', { value: 'floor' }, 'floor'));
    rmSel.value = cfgRounding;
    const scaleInput = h('input', { type: 'number', min: '0', max: '12', value: '2', 'aria-label': 'Decimal scale' });

    const gearPanel = h('div', { class: 'prove-gear', hidden: true },
      h('label', {}, 'Scale rounding', srSel),
      h('label', {}, 'Rounding', rmSel),
      h('label', {}, 'Scale', scaleInput));
    const gearBtn = h('button', { class: 'icon-button small', type: 'button', title: 'Options', 'aria-label': 'Options' }, icon('config'));
    gearBtn.addEventListener('click', () => { gearPanel.hidden = !gearPanel.hidden; });

    // Top-level view switch (Suite vs One-off)
    let view = savedProofs.length ? 'suite' : 'manual';
    let manualMode = 'prove';
    let selectedIdx = 0;
    const resultsById = new Map();

    const bodyHost = h('div', { class: 'stack' });
    add(main, bodyHost);

    async function runSaved(item, triggerBtn, statusTarget) {
      if (!item.modulePath) {
        resultsById.set(item.contractPath, {
          code: 4,
          output: { status: 'invalid', action: item.action, message: `Module '${item.moduleName}.oml' not found in project. Use One-off to pick it.` },
          cli: '',
        });
        renderSuite();
        return;
      }
      const payload = {
        module: item.modulePath,
        action: item.action,
        mode: item.mode,
        contract: item.contractPath,
        scaleRounding: srSel.value,
      };
      if (item.mode === 'v1' && item.bindingsPath) payload.bindings = item.bindingsPath;
      let data;
      if (triggerBtn) {
        data = await task(triggerBtn, statusTarget, `Verifying ${item.action}…`,
          async () => need(await api('prove', payload), [0, 1, 2, 3, 4, 5]));
      } else {
        try {
          data = need(await api('prove', payload), [0, 1, 2, 3, 4, 5]);
        } catch (err) {
          data = { code: 5, output: { status: 'tool-error', action: item.action, message: String(err?.message || err) }, cli: '' };
        }
      }
      if (data) resultsById.set(item.contractPath, data);
      renderSuite();
    }

    function openDiffFor(item) {
      view = 'manual';
      manualMode = 'diff';
      manualOut.replaceChildren();
      if (item?.modulePath) modChooser.set(item.modulePath);
      actionInput.value = item?.action || '';
      renderCurrent();
    }

    function renderSuite() {
      const safeCount = savedProofs.filter(p => toneOf(resultsById.get(p.contractPath)?.output, resultsById.get(p.contractPath)?.code) === 'ok').length;
      const runAllBtn = h('button', { class: 'button primary', type: 'button' }, icon('run'), 'Run all');
      const oneOffBtn = h('button', { class: 'button', type: 'button' }, '+ New check');
      const stageStatus = h('div');

      runAllBtn.addEventListener('click', async () => {
        runAllBtn.disabled = true;
        let done = 0;
        const total = savedProofs.length;
        const updateBtn = () => { runAllBtn.textContent = `Running ${done} / ${total}…`; };
        updateBtn();
        let next = 0;
        async function worker() {
          while (next < total) {
            const p = savedProofs[next++];
            await runSaved(p, null, stageStatus);
            done++;
            updateBtn();
          }
        }
        try {
          await Promise.all(Array.from({ length: Math.min(3, total) }, worker));
        } finally {
          runAllBtn.disabled = false;
          runAllBtn.replaceChildren(icon('run'), 'Run all');
        }
      });
      oneOffBtn.addEventListener('click', () => { view = 'manual'; manualMode = 'prove'; renderCurrent(); });

      const actionCounts = new Map();
      const modules = new Set();
      for (const p of savedProofs) {
        actionCounts.set(p.action, (actionCounts.get(p.action) || 0) + 1);
        if (p.moduleName) modules.add(p.moduleName);
      }

      const active = savedProofs[selectedIdx] || savedProofs[0];
      const activeRes = active ? resultsById.get(active.contractPath) : null;
      const activeActionLabel = active ? (active.moduleName ? `${active.moduleName}.${active.action}` : active.action) : '';
      let stageActions = null;
      if (active) {
        const checkBtn = h('button', { class: 'button small', type: 'button' }, activeRes ? 'Re-run' : 'Check');
        const diffBtn = h('button', { class: 'button small', type: 'button' }, 'Diff');
        checkBtn.addEventListener('click', () => runSaved(active, checkBtn, stageStatus));
        diffBtn.addEventListener('click', () => openDiffFor(active));
        stageActions = h('div', { class: 'prove-stage-actions' }, checkBtn, diffBtn);
      }

      const tiles = h('div', { class: 'prove-tiles' },
        ...savedProofs.map((p, idx) => {
          const r = resultsById.get(p.contractPath);
          const t = r ? toneOf(r.output, r.code) : 'idle';
          const lbl = r ? badgeText(r.output, r.code, 'prove') : (p.modulePath ? 'Ready' : 'Pick .oml');
          const subText = (actionCounts.get(p.action) || 0) > 1
            ? (p.id || p.moduleName || '')
            : (modules.size > 1 ? (p.moduleName || '') : '');
          const checkCardBtn = h('button', { class: 'button small', type: 'button' }, 'Check');
          const diffCardBtn = h('button', { class: 'button small', type: 'button' }, 'Diff');
          checkCardBtn.addEventListener('click', e => {
            e.stopPropagation();
            selectedIdx = idx;
            runSaved(p, checkCardBtn, stageStatus);
          });
          diffCardBtn.addEventListener('click', e => {
            e.stopPropagation();
            openDiffFor(p);
          });
          const tile = h('div', {
            class: 'prove-tile',
            role: 'button',
            tabindex: '0',
            'aria-current': idx === selectedIdx ? 'true' : 'false',
          },
            h('div', { class: 'prove-tile-top' },
              h('span', { class: `prove-dot ${t}` }),
              h('span', { class: 'prove-tile-name' }, p.action)),
            subText ? h('div', { class: 'prove-tile-sub', title: subText }, subText) : null,
            h('div', { class: 'prove-tile-mid' },
              miniGlyph(t, p.mode),
              h('span', { class: 'tiny' }, MODE_LABEL[p.mode] || p.mode)),
            h('div', { class: 'prove-tile-foot' },
              h('span', { class: t }, lbl),
              h('span', { class: 'prove-tile-actions' }, checkCardBtn, diffCardBtn)));
          tile.addEventListener('click', () => { selectedIdx = idx; renderSuite(); });
          tile.addEventListener('keydown', e => {
            if (e.target !== tile) return;
            if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); selectedIdx = idx; renderSuite(); }
          });
          return tile;
        }));

      bodyHost.replaceChildren(
        h('div', {},
          h('div', { class: 'prove-bar' },
            h('span', { class: `prove-chip ${safeCount ? 'ok' : ''}` }, `${safeCount} / ${savedProofs.length} safe`),
            h('span', { class: 'tiny' }, `${savedProofs.length} saved proofs`),
            h('span', { class: 'prove-bar-spacer' }),
            gearBtn,
            oneOffBtn,
            runAllBtn),
          gearPanel),
        stageStatus,
        h('div', { class: 'prove-split' },
          tiles,
          active ? renderStage(activeRes?.output, activeRes?.code, 'prove', activeActionLabel, activeRes?.cli, activeRes?.stderr, stageActions) : h('div')));
    }

    // --- One-off visual mode (Option A + C mix) ---
    const modChooser = moduleChooser({ label: 'Module', onPick: path => loadActions(path) });
    const afterInput = h('input', { type: 'text', placeholder: 'After .oml' });
    const contractInput = h('input', { type: 'text', placeholder: 'Contract .json' });
    const bindingsInput = h('input', { type: 'text', placeholder: 'Bindings .json (v1 only)' });
    const domainsInput = h('input', { type: 'text', placeholder: 'Optional domains .json' });
    const modeSel = h('select', { 'aria-label': 'Profile' },
      h('option', { value: 'nested' }, 'Nested'),
      h('option', { value: 'math' }, 'Math'),
      h('option', { value: 'guard' }, 'Guard'),
      h('option', { value: 'v1' }, 'v1'));
    const actionInput = h('input', { type: 'text', placeholder: 'Action name' });
    const pillsHost = h('div', { class: 'prove-pills' });
    const manualOut = h('div', { class: 'stack' });
    let loadedActions = [];

    function renderPills() {
      if (!loadedActions.length) { pillsHost.replaceChildren(); return; }
      pillsHost.replaceChildren(
        ...loadedActions.slice(0, 14).map(name => {
          const pill = h('button', {
            class: 'prove-pill',
            type: 'button',
            'aria-pressed': actionInput.value.trim() === name ? 'true' : 'false',
          }, h('span', { class: 'prove-dot' }), name);
          pill.addEventListener('click', () => {
            actionInput.value = name;
            renderPills();
          });
          return pill;
        }));
    }

    async function loadActions(modPath) {
      if (!modPath) { loadedActions = []; renderPills(); return; }
      try {
        const res = await api('prove/actions', { module: modPath });
        loadedActions = Array.isArray(res?.actions) ? res.actions : [];
        if (loadedActions.length && !actionInput.value.trim()) actionInput.value = loadedActions[0];
        renderPills();
      } catch { loadedActions = []; renderPills(); }
    }

    function renderManual() {
      const isDiff = manualMode === 'diff';
      const segProve = h('button', { type: 'button', 'aria-pressed': !isDiff ? 'true' : 'false' }, 'Prove a rule');
      const segDiff = h('button', { type: 'button', 'aria-pressed': isDiff ? 'true' : 'false' }, 'Compare versions');
      segProve.addEventListener('click', () => { manualMode = 'prove'; manualOut.replaceChildren(); renderManual(); });
      segDiff.addEventListener('click', () => { manualMode = 'diff'; manualOut.replaceChildren(); renderManual(); });

      const runBtn = h('button', { class: 'button primary', type: 'button', id: 'prove-run' }, icon('check'), isDiff ? 'Compare' : 'Verify');
      const suiteBtn = savedProofs.length
        ? h('button', { class: 'button', type: 'button' }, `Saved proofs (${savedProofs.length})`)
        : null;
      if (suiteBtn) suiteBtn.addEventListener('click', () => { view = 'suite'; renderCurrent(); });

      runBtn.addEventListener('click', async () => {
        const mod = modChooser.value();
        const action = actionInput.value.trim();
        if (!mod || !action) {
          manualOut.replaceChildren(renderStage({ status: 'invalid', action, message: 'Pick a module and an action first.' }, 4, manualMode, action));
          return;
        }
        if (isDiff) {
          if (!afterInput.value.trim()) {
            manualOut.replaceChildren(renderStage({ status: 'invalid', action, message: 'Pick an after .oml file to compare.' }, 4, 'diff', action));
            return;
          }
          const payload = {
            before: mod,
            after: afterInput.value.trim(),
            action,
            scale: Number(scaleInput.value || 2),
            rounding: rmSel.value,
          };
          if (domainsInput.value.trim()) payload.domains = domainsInput.value.trim();
          const data = await task(runBtn, manualOut, `Comparing ${action}…`,
            async () => need(await api('prove/diff', payload), [0, 1, 2, 3, 4, 5]));
          if (data) manualOut.replaceChildren(renderStage(data.output, data.code, 'diff', action, data.cli, data.stderr));
        } else {
          if (!contractInput.value.trim()) {
            manualOut.replaceChildren(renderStage({ status: 'invalid', action, message: 'Pick a contract .json file.' }, 4, 'prove', action));
            return;
          }
          const payload = {
            module: mod,
            action,
            mode: modeSel.value,
            contract: contractInput.value.trim(),
            scaleRounding: srSel.value,
          };
          if (modeSel.value === 'v1') payload.bindings = bindingsInput.value.trim();
          const data = await task(runBtn, manualOut, `Verifying ${action}…`,
            async () => need(await api('prove', payload), [0, 1, 2, 3, 4, 5]));
          if (data) manualOut.replaceChildren(renderStage(data.output, data.code, 'prove', action, data.cli, data.stderr));
        }
      });

      const rightField = isDiff
        ? h('div', {}, h('label', {}, 'After .oml'), filePickRow('After .oml', afterInput, ['.oml'], 'After module'))
        : h('div', {}, h('label', {}, 'Contract .json'), filePickRow('Contract .json', contractInput, ['.json'], 'Contract JSON'));

      const extraField = isDiff
        ? h('div', {}, h('label', {}, 'Domains (optional)'), filePickRow('Domains .json', domainsInput, ['.json'], 'Domains JSON'))
        : (modeSel.value === 'v1'
          ? h('div', {}, h('label', {}, 'Bindings .json'), filePickRow('Bindings .json', bindingsInput, ['.json'], 'Bindings JSON'))
          : null);

      modeSel.onchange = () => renderManual();

      const emptyStage = renderStage(null, null, manualMode, actionInput.value.trim() || fileName(modChooser.value() || 'Action'));
      if (!manualOut.children.length) manualOut.replaceChildren(emptyStage);

      bodyHost.replaceChildren(
        h('div', {},
          h('div', { class: 'prove-bar' },
            h('div', { class: 'segmented', role: 'group' }, segProve, segDiff),
            isDiff ? null : modeSel,
            h('span', { class: 'prove-bar-spacer' }),
            suiteBtn,
            gearBtn,
            runBtn),
          gearPanel),
        h('section', { class: 'card stack' },
          h('div', { class: 'prove-inputs' },
            h('div', {}, modChooser.el),
            rightField,
            h('div', {}, h('label', {}, 'Server Action'), actionInput),
            extraField),
          pillsHost),
        manualOut);

      renderPills();
    }

    function renderCurrent() {
      if (view === 'suite' && savedProofs.length) renderSuite();
      else renderManual();
    }

    renderCurrent();
    if (modChooser.value()) loadActions(modChooser.value());
  },
};
