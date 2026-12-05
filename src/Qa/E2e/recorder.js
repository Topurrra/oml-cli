// oml browser recorder: records what is done in this page as the actions of an oml agent step (click, fill, select, check,
// uncheck, press), each target by its test id, role and accessible name, label, placeholder and text. Run it with your
// JavaScript tool, and again after every page load: it keeps what it recorded in sessionStorage after each action, so a reload
// or a navigation in this tab loses nothing. Read it with JSON.stringify(window.__omlRecording.take()) (take empties it, peek
// does not), write that to a file, then: oml browser cache save --script <script> --step <n> <file>.
// A password field's value is never recorded. Written by oml (src/Qa/E2e/recorder.js).
(() => {
  const KEY = '__omlRecording', TESTID = __TESTID__, MAX = 50, MAX_TEXT = 4096;
  const reader = /*READER*/null;
  const load = () => { try { return JSON.parse(sessionStorage.getItem(KEY)) || null; } catch (e) { return null; } };
  const save = r => { try { sessionStorage.setItem(KEY, JSON.stringify(r)); } catch (e) { window.__omlRecordingLost = true; } };
  if (!load()) save({ version: 1, start: location.href, actions: [] });
  if (window.__omlRecording && window.__omlRecording.on) return 'oml recorder: already on, ' + load().actions.length + ' action(s) so far';

  const norm = s => String(s == null ? '' : s).replace(/\s+/g, ' ').trim();
  const textOf = e => norm(e.innerText != null ? e.innerText : e.textContent);
  const byIds = ids => norm(String(ids).split(/\s+/).map(id => { const x = id && document.getElementById(id); return x ? textOf(x) : ''; }).join(' '));
  const INPUT_ROLES = { button: 'button', submit: 'button', reset: 'button', image: 'button', file: 'button', checkbox: 'checkbox', radio: 'radio', range: 'slider', number: 'spinbutton', search: 'searchbox', hidden: null };
  const roleOf = e => {
    const explicit = (e.getAttribute('role') || '').trim().split(/\s+/)[0];
    if (explicit) return explicit === 'img' ? 'image' : explicit;
    const t = e.localName;
    if (t === 'button' || t === 'summary') return 'button';
    if (t === 'a' || t === 'area') return e.hasAttribute('href') ? 'link' : null;
    if (t === 'select') return e.multiple || e.size > 1 ? 'listbox' : 'combobox';
    if (t === 'textarea') return 'textbox';
    if (t === 'input') { const ty = (e.type || 'text').toLowerCase(); return ty in INPUT_ROLES ? INPUT_ROLES[ty] : 'textbox'; }
    if (/^h[1-6]$/.test(t)) return 'heading';
    if (t === 'li') return 'listitem';
    if (t === 'option') return 'option';
    if (t === 'img') return e.getAttribute('alt') === '' ? 'presentation' : 'image';
    if (e.isContentEditable) return 'textbox';
    return null;
  };
  const labelsOf = e => {
    const out = [];
    if (e.getAttribute('aria-label')) out.push(norm(e.getAttribute('aria-label')));
    if (e.getAttribute('aria-labelledby')) { const t = byIds(e.getAttribute('aria-labelledby')); if (t) out.push(t); }
    if (e.labels) for (const l of e.labels) { const t = textOf(l); if (t) out.push(t); }
    return out;
  };
  const FROM_CONTENT = new Set(['button', 'link', 'checkbox', 'radio', 'switch', 'tab', 'menuitem', 'option', 'heading', 'cell', 'gridcell', 'listitem', 'treeitem']);
  const nameOf = (e, role) => {
    const labels = labelsOf(e);
    if (labels.length) return labels[0];
    if (e.localName === 'input' && /^(button|submit|reset)$/.test(e.type)) return norm(e.value || (e.type === 'submit' ? 'Submit' : e.type === 'reset' ? 'Reset' : ''));
    if (e.localName === 'img' || (e.localName === 'input' && e.type === 'image')) return norm(e.getAttribute('alt'));
    if (FROM_CONTENT.has(role)) return textOf(e);
    return norm(e.getAttribute('title') || (/^(textbox|searchbox|combobox|spinbutton)$/.test(role) ? e.getAttribute('placeholder') : ''));
  };
  const describe = e => {
    const d = { tag: e.localName };
    if (reader) {
      const x = reader(e, { testIdAttribute: TESTID, secureFieldSelector: 'input[type="password" i]', mode: { kind: 'node' } });
      if (x.role) d.role = x.role;
      if (x.name) d.name = norm(x.name).slice(0, 200);
      if (x.testId) d.testId = x.testId;
      if (x.labels && x.labels.length) d.label = norm(x.labels[0]).slice(0, 200);
      const t = x.text ? norm(x.text) : '';
      if (t && t.length <= 200) d.text = t;
    } else {
      const role = roleOf(e);
      if (role) d.role = role;
      const name = role ? nameOf(e, role) : '';
      if (name) d.name = name.slice(0, 200);
      if (e.getAttribute(TESTID)) d.testId = e.getAttribute(TESTID);
      const labels = labelsOf(e);
      if (labels.length) d.label = labels[0].slice(0, 200);
      const t = textOf(e);
      if (t && t.length <= 200) d.text = t;
    }
    if (e.getAttribute('placeholder')) d.placeholder = norm(e.getAttribute('placeholder')).slice(0, 200);
    if (e.localName === 'input') d.type = (e.type || 'text').toLowerCase();
    if (e.localName === 'input' && e.type === 'password') d.secret = true;
    return d;
  };

  // Flushed after every action: the page can go away on the next event.
  const add = action => {
    const r = load() || { version: 1, start: location.href, actions: [] };
    if (r.actions.length >= MAX) r.truncated = true;
    else r.actions.push(action);
    save(r);
  };
  const FIELD = 'input:not([type=button]):not([type=submit]):not([type=reset]):not([type=image]):not([type=checkbox]):not([type=radio]):not([type=file]):not([type=hidden]),textarea,[contenteditable=""],[contenteditable=true]';
  const CLICKABLE = 'button,a[href],summary,input[type=button],input[type=submit],input[type=reset],input[type=image],[role=button],[role=link],[role=tab],[role=menuitem],[role=option],[role=treeitem],[role=switch],[role=checkbox],[role=radio],[onclick],[data-testid]';
  const typed = new WeakMap();   // the value last recorded for a field
  const valueOf = f => f.isContentEditable ? f.innerText : f.value;
  const flushField = f => {
    if (!f || !f.matches || !f.matches(FIELD)) return;
    const v = valueOf(f);
    if ((typed.has(f) ? typed.get(f) : f.defaultValue != null ? f.defaultValue : '') === v) return;
    typed.set(f, v);
    const d = describe(f);
    if (d.secret) add({ do: 'fill', target: d, value: null, secret: true });
    else if (v.length > MAX_TEXT) add({ do: 'fill', target: d, value: null, tooLong: v.length });
    else add({ do: 'fill', target: d, value: v });
  };
  const deep = ev => (ev.composedPath && ev.composedPath()[0]) || ev.target;
  const active = () => { let a = document.activeElement; while (a && a.shadowRoot && a.shadowRoot.activeElement) a = a.shadowRoot.activeElement; return a; };

  document.addEventListener('pointerdown', ev => { flushField(active()); }, true);
  document.addEventListener('click', ev => {
    const t = deep(ev);
    if (!t || !t.closest) return;
    if (t.closest('input[type=checkbox],input[type=radio],select,label') || t.closest(FIELD)) return;   // recorded on change
    const c = t.closest(CLICKABLE) || t;
    const role = c.getAttribute && c.getAttribute('role');
    if (role === 'checkbox' || role === 'switch' || role === 'radio') {
      // aria-checked is read after the app's own handler ran.
      setTimeout(() => add({ do: c.getAttribute('aria-checked') === 'true' ? 'check' : 'uncheck', target: describe(c) }), 0);
      return;
    }
    add({ do: 'click', target: describe(c) });
  }, true);
  document.addEventListener('change', ev => {
    const t = deep(ev);
    if (!t || !t.matches) return;
    if (t.matches('input[type=checkbox],input[type=radio]')) { add({ do: t.checked ? 'check' : 'uncheck', target: describe(t) }); return; }
    if (t.localName === 'select') { const o = t.selectedOptions[0]; add({ do: 'select', target: describe(t), value: o ? norm(o.text) : '' }); return; }
    flushField(t);
  }, true);
  const KEYS = new Set(['Enter', 'Escape', 'Tab', 'ArrowUp', 'ArrowDown', 'ArrowLeft', 'ArrowRight', 'PageUp', 'PageDown', 'Home', 'End']);
  document.addEventListener('keydown', ev => {
    if (!KEYS.has(ev.key) || ev.isComposing) return;
    const t = active();
    flushField(t);
    add(t && t !== document.body ? { do: 'press', key: ev.key, target: describe(t) } : { do: 'press', key: ev.key });
  }, true);
  window.addEventListener('pagehide', () => flushField(active()), true);
  // The keyboard went into an iframe: what is done there is not seen from this page. The recording says which frame (cache save
  // marks it as not replaying).
  window.addEventListener('blur', ev => {
    if (ev.target !== window) return;
    setTimeout(() => {
      const a = document.activeElement;
      if (a && (a.localName === 'iframe' || a.localName === 'frame')) add({ do: 'frame', frame: a.id ? '#' + a.id : a.getAttribute('name') ? a.localName + '[name="' + a.getAttribute('name') + '"]' : a.localName });
    }, 0);
  }, true);

  window.__omlRecording = {
    on: true,
    peek() { return load(); },
    take() { const r = load(); save({ version: 1, start: location.href, actions: [] }); return r; },
    clear() { save({ version: 1, start: location.href, actions: [] }); return 'cleared'; },
  };
  return 'oml recorder: on, ' + load().actions.length + ' action(s) so far. Run this again after each page load; read with JSON.stringify(window.__omlRecording.take()). The first time in a step, run window.__omlRecording.clear() once: an earlier step\'s last actions may still be in sessionStorage.';
})()
