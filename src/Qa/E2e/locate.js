// oml's resolver over e2e's reader (read-semantics.js). Written by oml, after e2e's resolve.ts (Apache-2.0, see VENDORED.md).
// One expression: (readSemantics) => the page library. QaE2e.cs sends it once per document, with the reader as the argument.
//
// A locator is a list of steps, each one narrowing what the one before found:
//   role / label / placeholder / text / display / testid / css / xpath   search the strict descendants of the matches so far
//   hasText / hasNotText / visible                                       keep matches
//   nth                                                                  pick one (a number, 'first' or 'last')
//   frame                                                                enter the iframe a css selector names
// A text pattern is { s, exact } (exact: whole text, whitespace folded; else a case-insensitive substring) or { rx, flags }.
// Resolving lists every element of the document (hidden ones too, in the order of the reader's "all" mode) with a plain DOM
// walk, asks the reader's "node" mode for the elements a step can match (see prefilter), resolves over that list in the
// page, and answers like QaScript's locate does (found, x, y, visible, disabled, covered, el, kind), so clicks and typing
// need no change. Same-origin iframes are read in their own window; shadow roots, open and closed, are entered.
// An iframe from another origin cannot be read from here: at its frame step the answer is a hand-off ({ handoff: { at, fi,
// hidden } }, the frame element kept in window.__omlqaFrames[fi]), and oml (CdpEngine) resolves the rest of the locator in that
// frame's own document, from step `at`, then maps the point back with frameAt.
(readSemantics) => {
  const SOURCE = readSemantics.toString();
  const CLOSED = Symbol.for('e2e.closedShadowRoots');
  const MAX_NODES = 200000;
  const FIELDS = 'input:not([type=hidden]),textarea,select,[contenteditable]';
  const readers = new WeakMap();
  const fail = message => { const e = new Error(message); e.omlLocate = true; throw e; };

  const readerOf = win => {
    if (win === window) return readSemantics;
    let f = readers.get(win);
    if (!f) {
      try { f = win.eval('(' + SOURCE + ')'); }
      catch (e) { fail('the iframe cannot be read: ' + (e && e.message ? e.message : e)); }
      readers.set(win, f);
    }
    return f;
  };

  const norm = s => String(s).replace(/\s+/gu, ' ').trim();
  const matcher = p => {
    if (p.rx !== undefined) {
      let re;
      try { re = new RegExp(p.rx, p.flags || ''); }
      catch (e) { fail('the regular expression /' + p.rx + '/' + (p.flags || '') + ' is not valid: ' + (e && e.message ? e.message : e)); }
      return s => { re.lastIndex = 0; return re.test(norm(s)); };
    }
    if (!p.exact) { const needle = norm(p.s).toLowerCase(); return s => norm(s).toLowerCase().includes(needle); }
    const want = norm(p.s);
    return s => norm(s) === want;
  };
  const show = p => p.rx !== undefined ? '/' + p.rx + '/' + (p.flags || '') : JSON.stringify(p.s) + (p.exact ? '' : '~');

  const shadowOf = el => el.shadowRoot || (el.ownerDocument.defaultView[CLOSED] && el.ownerDocument.defaultView[CLOSED].get(el)) || null;
  // An iframe whose document this window may not read (another origin).
  const crossOrigin = f => { const w = f.contentWindow; if (!w) return false; try { void w.document.documentElement; return false; } catch (e) { return true; } };
  // An iframe that names a page (src) and still shows its first about:blank document: the page has not come (yet).
  const loading = f => {
    const src = f.getAttribute('src');
    if (src === null || f.hasAttribute('srcdoc') || /^\s*(about:|javascript:|$)/i.test(src)) return false;
    try { return f.contentWindow.location.href === 'about:blank'; } catch (e) { return false; }
  };
  // The content box of a frame element in the viewport of its own document, and that box clipped to the viewport.
  const contentBox = f => {
    const b = f.getBoundingClientRect(), s = f.ownerDocument.defaultView.getComputedStyle(f);
    const pl = parseFloat(s.paddingLeft) || 0, pt = parseFloat(s.paddingTop) || 0, pr = parseFloat(s.paddingRight) || 0, pb = parseFloat(s.paddingBottom) || 0;
    const x = b.left + f.clientLeft + pl, y = b.top + f.clientTop + pt;
    return { x, y, w: Math.max(0, f.clientWidth - pl - pr), h: Math.max(0, f.clientHeight - pt - pb) };
  };
  // Where a frame element's content starts in this window's viewport (through the same-origin frames that hold it), and the
  // part of its content box that shows there.
  const frameOrigin = f => {
    const c = contentBox(f), w0 = f.ownerDocument.defaultView;
    let dx = c.x, dy = c.y, l = Math.max(c.x, 0), t = Math.max(c.y, 0), r = Math.min(c.x + c.w, w0.innerWidth), b = Math.min(c.y + c.h, w0.innerHeight);
    for (let w = w0; w !== window && w.frameElement; w = w.frameElement.ownerDocument.defaultView) {
      const p = contentBox(w.frameElement), pw = w.frameElement.ownerDocument.defaultView;
      dx += p.x; dy += p.y; l += p.x; r += p.x; t += p.y; b += p.y;
      l = Math.max(l, p.x, 0); t = Math.max(t, p.y, 0); r = Math.min(r, p.x + p.w, pw.innerWidth); b = Math.min(b, p.y + p.h, pw.innerHeight);
    }
    return { dx, dy, clip: { l, t, r: Math.max(l, r), b: Math.max(t, b) } };
  };

  // One document, read: the nodes in document order, the element behind each, and where each subtree ends.
  // hidden: the document is in a frame that is hidden in a parent this window cannot read (an iframe of another origin).
  const readDoc = (win, testIdAttribute, parent, frameEl, hidden) => {
    let doc;
    try { doc = win.document; void doc.documentElement; }
    catch (e) { fail('the iframe is from another origin and cannot be read from this document'); }
    if (!doc.documentElement) return null;
    // The elements in the order the reader's "all" mode lists them (document order; a shadow root's children after the host's
    // own; an iframe, svg, canvas and the like are leaves), found by a plain walk that computes no style. What the reader says
    // about one element (role, name, text, states) is asked only for the elements a step can match: see node(i) and CANDIDATE.
    const els = [], end = [];
    let truncated = false;
    const walk = el => {
      const tag = el.localName;
      if (SKIP.has(tag)) return;
      if (els.length >= MAX_NODES) { truncated = true; return; }
      const i = els.length;
      els.push(el);
      end.push(i + 1);
      if (tag !== 'iframe' && (!OPAQUE.has(tag) || tag === 'svg' || tag === 'math')) {
        for (const c of el.children) walk(c);
        const s = shadowOf(el);
        if (s) for (const c of s.children) walk(c);
      }
      end[i] = els.length;
    };
    els.push(doc.documentElement);
    end.push(1);
    for (const c of doc.documentElement.children) walk(c);
    end[0] = els.length;
    if (truncated) fail('the page has more than ' + MAX_NODES + ' elements; the locator reads no more');
    const reader = readerOf(win), options = { testIdAttribute, secureFieldSelector: 'input[type="password" i]', mode: { kind: 'node' } };
    const cache = new Array(els.length);
    // What is inside a frame that is hidden (its own visibility, or an ancestor's, or no box) is hidden too: the frame's own document
    // does not know it.
    const frameHidden = !!hidden || !!parent && (parent.frameHidden || (() => { const k = parent.index().get(frameEl); return k !== undefined && !!parent.node(k).states.hidden; })());
    return { win, doc, els, end, n: els.length, parent, frameEl, frameHidden, byEl: null,
      node(i) {
        if (cache[i]) return cache[i];
        const x = reader(els[i], options);
        // A checkbox or radio with no box, drawn by a label of its own, is shown (the reader's tree walk lists it so; its "all"
        // mode, which this resolver reads, reports it hidden).
        if (x.states.hidden && drawnByLabel(els[i])) x.states.hidden = false;
        if (frameHidden) x.states.hidden = true;
        return cache[i] = x;
      },
      el(i) { return els[i]; },
      index() { if (!this.byEl) { this.byEl = new Map(); for (let i = 0; i < els.length; i++) this.byEl.set(els[i], i); } return this.byEl; } };
  };
  // After the reader's isDrawnByLabel: a checkbox or radio that is hidden only for having no box (its visibility is visible), and
  // a label of its own that is shown, is no control and holds none (a link in the label would take the click).
  const LABEL_BLOCKED = 'a,button,input,select,textarea,summary,[contenteditable],[role="button"],[role="link"]';
  const drawnByLabel = e => {
    if (e.localName !== 'input' || (e.type !== 'checkbox' && e.type !== 'radio') || !e.labels || !e.labels.length) return false;
    if (e.ownerDocument.defaultView.getComputedStyle(e).visibility !== 'visible') return false;
    for (const l of e.labels) {
      if (l.ownerDocument.defaultView.getComputedStyle(l).display === 'contents') continue;
      if (l.checkVisibility && !l.checkVisibility({ visibilityProperty: true })) continue;
      if (l.matches(LABEL_BLOCKED) || [...l.querySelectorAll(LABEL_BLOCKED)].some(i => i !== e)) continue;
      return true;
    }
    return false;
  };
  const SKIP = new Set(['script', 'style', 'noscript', 'template', 'head', 'meta', 'link', 'title', 'base', 'param', 'source', 'track', 'col', 'colgroup', 'frame', 'frameset', 'object', 'embed', 'next-route-announcer']);
  const OPAQUE = new Set(['svg', 'math', 'canvas', 'video', 'audio']);

  // What a query step may match, decided from the element alone (no style, no layout), so the reader is asked only about the
  // elements that can match. Each test may say yes to an element that does not match (the reader decides); it must never say no
  // to one that does. null: no cheap test, every element is asked.
  const squash = s => String(s).replace(/\s+/gu, '').toLowerCase();
  const ROLE_TAGS = (() => {
    const m = {
      button: 'button input', link: 'a area', textbox: 'textarea input', checkbox: 'input', radio: 'input', searchbox: 'input', slider: 'input',
      spinbutton: 'input', combobox: 'select input', listbox: 'select', image: 'img svg', navigation: 'nav', main: 'main', complementary: 'aside',
      banner: 'header', contentinfo: 'footer', region: 'section', form: 'form', article: 'article', figure: 'figure', separator: 'hr',
      progressbar: 'progress', meter: 'meter', list: 'ul ol menu', group: 'fieldset details optgroup address', option: 'option',
      heading: 'h1 h2 h3 h4 h5 h6', listitem: 'li', table: 'table', rowgroup: 'thead tbody tfoot', row: 'tr', gridcell: 'td', cell: 'td',
      rowheader: 'th', columnheader: 'th', dialog: 'dialog', status: 'output',
    };
    const out = new Map();
    for (const k of Object.keys(m)) out.set(k, new Set(m[k].split(' ')));
    return out;
  })();
  const NO_ROLE_TEST = new Set(['iframe', 'box', 'presentation', 'none']);   // roles the reader gives by other routes than a tag
  const NAMING = ['aria-label', 'title', 'alt', 'placeholder', 'value'];
  // A plain-text pattern (not a regular expression) names a needle every match's text must contain, spaces aside.
  const needleOf = p => p.rx === undefined ? squash(p.s) : null;
  // byName: also test by the words of an accessible name. A name has many sources (an embedded control's value, generated
  // content, aria-labelledby, a slot's content), so that test is a guess: locate() repeats a resolve that found nothing with it
  // switched off. The tests by role, placeholder, test id, text and value are exact.
  const prefilter = (step, testIdAttribute, byName) => {
    switch (step.k) {
      case 'role': {
        const want = step.role === 'img' ? 'image' : step.role;
        if (NO_ROLE_TEST.has(want)) return null;
        const tags = ROLE_TAGS.get(want);
        const byRole = e => e.hasAttribute('role') || e.hasAttribute('contenteditable') || (tags !== undefined && tags.has(e.localName));
        const named = byName && step.name && needleOf(step.name) !== null ? mayBeNamed(needleOf(step.name)) : null;
        return named ? e => byRole(e) && named(e) : byRole;
      }
      case 'placeholder': {
        const n = needleOf(step.v);
        return e => { const v = e.getAttribute('placeholder'); return v !== null && (n === null || squash(v).includes(n)); };
      }
      case 'testid': {
        const n = needleOf(step.v);
        return e => { const v = e.getAttribute(testIdAttribute); return v !== null && (n === null || squash(v).includes(n)); };
      }
      case 'text': {
        const n = needleOf(step.v);
        // innerText is what the reader matches, and a style may change its case: compare in lower case, with no spaces.
        return n === null ? null : e => squash(e.textContent || '').includes(n);
      }
      // A value belongs to a form control, an editor, or a range widget (a role attribute, progress, meter).
      case 'display': return e => HAS_VALUE.has(e.localName) || e.hasAttribute('contenteditable') || e.hasAttribute('role');
      case 'label': {
        const n = needleOf(step.v);
        return n === null || !byName ? null : mayBeNamed(n);
      }
    }
    return null;
  };
  // A name comes from an attribute, a label, aria-labelledby, a button's own caption, or the element's content. (Not from
  // generated content, a ::before whose text is the only name: such an element is not found by name here.)
  const mayBeNamed = n => e => {
    if (e.hasAttribute('aria-labelledby')) return true;
    for (const a of NAMING) { const v = e.getAttribute(a); if (v !== null && squash(v).includes(n)) return true; }
    if (e.labels) for (const l of e.labels) if (squash(l.textContent || '').includes(n)) return true;
    // A button input's caption is its value, or a default word the browser draws.
    if (e.localName === 'input' && /^(button|submit|reset|image|file)$/i.test(e.type)) return true;
    return squash(e.textContent || '').includes(n);
  };
  const HAS_VALUE = new Set(['input', 'textarea', 'select', 'option', 'progress', 'meter']);

  // The elements a css selector matches in a document, through open and closed shadow roots.
  const cssAll = (doc, sel) => {
    const found = [];
    const visit = root => {
      found.push(...root.querySelectorAll(sel));
      for (const e of root.querySelectorAll('*')) { const s = shadowOf(e); if (s) visit(s); }
    };
    visit(doc.doc);
    return found;
  };
  const xpathAll = (doc, expr) => {
    const out = [], res = doc.doc.evaluate(expr, doc.doc, null, XPathResult.ORDERED_NODE_SNAPSHOT_TYPE, null);
    for (let i = 0; i < res.snapshotLength; i++) { const e = res.snapshotItem(i); if (e && e.nodeType === 1) out.push(e); }
    return out;
  };

  const pool = (doc, matches) => {
    const n = doc.n;
    if (matches === null) return Array.from({ length: n }, (_, i) => i);
    const out = [];
    let upTo = 0;
    for (const m of matches) { for (let i = Math.max(m + 1, upTo); i < doc.end[m]; i++) out.push(i); upTo = Math.max(upTo, doc.end[m]); }
    return out;
  };
  const innermost = (doc, ms) => ms.filter((m, k) => { const next = ms[k + 1]; return next === undefined || !(next > m && next < doc.end[m]); });
  // Playwright's elementText (what has-text reads): the text nodes of the element and its descendants joined with nothing between, an
  // open shadow root's included and a closed one's not, script, style and noscript left out; a submit or button input is its value.
  const SKIP_TEXT = new Set(['script', 'noscript', 'style']);
  const elementText = e => {
    if (SKIP_TEXT.has(e.localName)) return '';
    if (e.localName === 'input' && (e.type === 'submit' || e.type === 'button')) return e.value;
    let s = '';
    const add = n => { for (const c of n.childNodes) s += c.nodeType === 3 ? c.nodeValue : c.nodeType === 1 ? elementText(c) : ''; };
    add(e);
    if (e.shadowRoot) add(e.shadowRoot);
    return s;
  };
  // Aria: hidden for this element or an ancestor (through slots and shadow hosts) removes it from the roles.
  const ariaHidden = e => {
    for (let n = e; n; n = n.assignedSlot || n.parentElement || (n.getRootNode && n.getRootNode().host) || null)
      if (n.getAttribute && n.getAttribute('aria-hidden') === 'true') return true;
    return false;
  };
  // A native option or optgroup of a closed select has no box but is shown with its select; display: none on it or its optgroup still
  // hides it (visibility is not looked at for an option, as in Playwright's isElementHiddenForAria).
  const roleHidden = (x, e, doc) => {
    if (e.localName !== 'option' && e.localName !== 'optgroup') return !!x.states.hidden;
    const select = e.closest('select'), win = e.ownerDocument.defaultView;
    for (let n = e; n && n !== select; n = n.parentElement) { const s = win.getComputedStyle(n); if (s.display === 'none' || (e.localName !== 'option' && s.visibility !== 'visible')) return true; }
    const k = select ? doc.index().get(select) : undefined;
    return k === undefined ? !!x.states.hidden : !!doc.node(k).states.hidden;
  };
  const closedRoot = e => {
    for (let n = e; n;) { const r = n.getRootNode(); if (!(r && r.nodeType === 11 && r.host)) return false; if (r.mode === 'closed') return true; n = r.host; }
    return false;
  };
  // Position (nth, first, last) counts the light DOM's matches first and a closed root's after them, as e2e's locators list them.
  const ordered = (doc, src) => src.some(i => closedRoot(doc.els[i])) ? [...src.filter(i => !closedRoot(doc.els[i])), ...src.filter(i => closedRoot(doc.els[i]))] : src;
  const STATE_KEYS = ['checked', 'disabled', 'selected', 'expanded', 'pressed'];

  // A state as Playwright's getByRole reads it: checked and pressed may be 'mixed' (an indeterminate native box, aria-checked or
  // aria-pressed "mixed"), which matches neither true nor false; expanded is unset (matches neither) without aria-expanded.
  const stateOf = (k, x, e) => {
    if (k === 'checked' && e && ((e.localName === 'input' && e.indeterminate) || e.getAttribute('aria-checked') === 'mixed')) return 'mixed';
    if (k === 'pressed' && e && e.getAttribute('aria-pressed') === 'mixed') return 'mixed';
    if (k === 'expanded') return x.states.expanded;
    return x.states[k] ?? false;
  };
  const kindTest = step => {
    switch (step.k) {
      case 'role': {
        const name = step.name ? matcher(step.name) : null;
        const want = step.role === 'img' ? 'image' : step.role;   // the reader says image; Playwright's spelling is img
        return (x, e, doc) => (x.role || '') === want && (!name || name(x.name || '')) && !roleHidden(x, e, doc) && !ariaHidden(e)
          && STATE_KEYS.every(k => step[k] === undefined || stateOf(k, x, e) === step[k]) && (step.level === undefined || x.level === step.level);
      }
      // Only what labels an element (a label element, aria-labelledby, aria-label): not the name a button's text or a placeholder gives.
      case 'label': { const t = matcher(step.v); return x => x.labels != null && x.labels.some(t); }
      case 'placeholder': { const t = matcher(step.v); return x => x.attributes && x.attributes.placeholder !== undefined && t(x.attributes.placeholder); }
      case 'text': { const t = matcher(step.v); return x => x.text != null && t(x.text); }
      case 'display': { const t = matcher(step.v); return x => x.value != null && t(x.value); }
      case 'testid': { const t = matcher(step.v); return x => x.testId != null && t(x.testId); }
    }
    return null;
  };

  // Resolves the steps; the answer is the document and the matched node indexes, plus what each step left.
  // The matches themselves and everything under them (a text step after >> includes the element it searches in, as Playwright's does).
  const poolSelf = (doc, matches) => {
    if (matches === null) return pool(doc, null);
    const out = [];
    let upTo = 0;
    for (const m of matches) { for (let i = Math.max(m, upTo); i < doc.end[m]; i++) out.push(i); upTo = Math.max(upTo, doc.end[m]); }
    return out;
  };
  // start: the matches to search in (null: the whole document); used by has, has-not, and, or, which resolve a locator of their own.
  // from: the first step to resolve (a hand-off from a parent document resolved the ones before it).
  const resolve = (steps, top, testIdAttribute, byName, start = null, from = 0) => {
    let doc = top, matches = start, guessed = false;
    const counts = [];
    for (let k = from; k < steps.length; k++) {
      const step = steps[k];
      let next;
      switch (step.k) {
        case 'role': case 'label': case 'placeholder': case 'text': case 'display': case 'testid': {
          const test = kindTest(step);
          const maybe = prefilter(step, testIdAttribute, byName);
          if (byName && (step.k === 'label' || step.k === 'role') && maybe && (step.k === 'label' || step.name)) guessed = true;
          next = (step.k === 'text' ? poolSelf(doc, matches) : pool(doc, matches)).filter(maybe ? i => maybe(doc.els[i]) && test(doc.node(i), doc.els[i], doc) : i => test(doc.node(i), doc.els[i], doc));
          if (step.k === 'text' || step.k === 'label') next = innermost(doc, next);
          break;
        }
        case 'has': case 'hasNot': {
          const want = step.k === 'has', src = matches === null ? pool(doc, null) : matches;
          next = src.filter(i => (resolve(step.steps, doc, testIdAttribute, byName, [i]).matches.length > 0) === want);
          break;
        }
        case 'and': case 'or': {
          if (matches === null) fail(step.k + ': needs a locator before it (css:.a >> ' + step.k + ':(css:.b))');
          const other = resolve(step.steps, doc, testIdAttribute, byName).matches, set = new Set(other);
          next = step.k === 'and' ? matches.filter(i => set.has(i)) : [...new Set([...matches, ...other])].sort((a, b) => a - b);
          break;
        }
        case 'css': case 'xpath': {
          let els;
          try { els = step.k === 'css' ? cssAll(doc, step.v) : xpathAll(doc, step.v); }
          catch (e) { fail(step.k + ' ' + JSON.stringify(step.v) + ' is not valid: ' + (e && e.message ? e.message : e)); }
          const inPool = new Set(pool(doc, matches)), index = doc.index();
          next = [...new Set(els.map(e => index.get(e)).filter(i => i !== undefined && inPool.has(i)))].sort((a, b) => a - b);
          break;
        }
        case 'hasText': case 'hasNotText': {
          const test = matcher(step.v), want = step.k === 'hasText';
          next = (matches === null ? pool(doc, null) : matches).filter(i => test(elementText(doc.els[i])) === want);
          break;
        }
        case 'visible': next = (matches === null ? pool(doc, null) : matches).filter(i => !doc.node(i).states.hidden); break;
        case 'nth': {
          const src = ordered(doc, matches === null ? pool(doc, null) : matches);
          const at = step.n === 'first' ? 0 : step.n === 'last' ? src.length - 1 : step.n;
          next = src[at] === undefined || at < 0 ? [] : [src[at]];
          break;
        }
        case 'frame': {
          let els;
          try { els = cssAll(doc, step.v); } catch (e) { fail('frame ' + JSON.stringify(step.v) + ' is not valid: ' + (e && e.message ? e.message : e)); }
          const inPool = new Set(pool(doc, matches)), index = doc.index();
          els = els.filter(e => inPool.has(index.get(e)));
          if (els.length > 1) {
            counts.push({ step: step.src, count: els.length });
            return { doc, matches: [], counts, frames: els.length, ambiguousFrame: els.map(describe) };
          }
          if (els.length === 0) { counts.push({ step: step.src, count: 0 }); return { doc, matches: [], counts }; }
          if (els[0].localName !== 'iframe' && els[0].localName !== 'frame') fail('frame ' + JSON.stringify(step.v) + ' is a ' + els[0].localName + ', not an iframe');
          const win = els[0].contentWindow;
          if (win && crossOrigin(els[0])) {
            // Another origin: the rest is resolved in the frame's own document (CdpEngine), from the next step.
            counts.push({ step: step.src, count: 1 });
            const k2 = doc.index().get(els[0]);
            return { doc, matches: [], counts, handoff: { at: k + 1, el: els[0], hidden: doc.frameHidden || (k2 !== undefined && !!doc.node(k2).states.hidden) } };
          }
          const inner = win ? readDoc(win, testIdAttribute, doc, els[0]) : null;
          if (!inner) { counts.push({ step: step.src, count: 0 }); return { doc, matches: [], counts }; }
          counts.push({ step: step.src, count: 1 });
          // The frame still shows its first, empty document while its page loads (or never comes).
          if (inner.n <= 3 && loading(els[0])) return { doc, matches: [], counts, loading: step.src + ' has not loaded its page yet (' + els[0].getAttribute('src') + ')' };
          doc = inner; matches = null;
          continue;
        }
        default: fail('unknown locator step ' + step.k);
      }
      matches = next;
      counts.push({ step: step.src, count: next.length });
    }
    if (matches === null) fail('the locator has no query');
    return { doc, matches, counts, guessed };
  };

  const describe = e => {
    const d = { tag: e.localName };
    if (e.id) d.id = e.id;
    const role = e.getAttribute && e.getAttribute('role');
    if (role) d.role = role;
    const t = String(e.innerText || e.value || e.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim();
    if (t) d.text = t;
    return d;
  };
  const describeNode = (doc, i) => {
    const e = doc.el(i), x = doc.node(i), d = e ? describe(e) : { tag: '?' };
    if (x.role) d.role = x.role;
    if (x.name) d.name = x.name;
    if (x.testId) d.testid = x.testId;
    return d;
  };

  const offsetOf = doc => {
    let x = 0, y = 0;
    for (let d = doc; d.parent; d = d.parent) {
      const f = d.frameEl, b = f.getBoundingClientRect(), s = f.ownerDocument.defaultView.getComputedStyle(f);
      x += b.left + f.clientLeft + (parseFloat(s.paddingLeft) || 0);
      y += b.top + f.clientTop + (parseFloat(s.paddingTop) || 0);
    }
    return { x, y };
  };
  // Walks up from hit through the slot an element is assigned to, its parents, and the host of each shadow root: Node.contains
  // stops at a slot and at a shadow root, and a click on either still reaches the element drawn there.
  const within = (hit, e) => {
    for (let n = hit; n; n = n.assignedSlot || n.parentElement || (n.getRootNode && n.getRootNode().host) || null) if (n === e) return true;
    return false;
  };
  const INTERACTIVE = 'a,button,input,select,textarea,summary,[contenteditable],[role="button"],[role="link"]';
  // A click on a part of a button or link reaches the control, so the control is the element too; a click inside the element's
  // label reaches it, unless it presses another control the label holds (a link in the same label).
  const reaches = (hit, e) => {
    if (within(hit, e) || within(e, hit)) return true;
    const control = e.matches('input,textarea,select') ? e : (e.closest('button,[role=button],a,[role=link]') || e);
    if (control !== e && within(hit, control)) return true;
    const label = hit.closest && hit.closest('label');
    return !!(label && e.labels && [...e.labels].includes(label) && !label.contains(hit.closest(INTERACTIVE)));
  };
  // A checkbox or radio drawn by its label has no box of its own: the click goes to the label's centre.
  const labelBox = e => {
    if (e.localName !== 'input' || (e.type !== 'checkbox' && e.type !== 'radio') || !e.labels) return null;
    for (const l of e.labels) {
      if (l.checkVisibility && !l.checkVisibility({ visibilityProperty: true })) continue;
      if (!window.__omlqaStill) l.scrollIntoView({ block: 'nearest', inline: 'nearest' });
      const b = l.getBoundingClientRect();
      if (b.width > 0 && b.height > 0) return b;
    }
    return null;
  };
  const deepAt = (doc, x, y) => {
    let at = doc.doc.elementFromPoint(x, y);
    for (let k = 0; at && k < 32; k++) {
      const s = shadowOf(at), inner = s && s.elementFromPoint(x, y);
      if (!inner || inner === at) break;
      at = inner;
    }
    return at;
  };
  const ANCHOR_ROLES = new Set(['alert', 'alertdialog', 'status', 'log', 'dialog', 'button', 'link', 'checkbox', 'radio', 'switch', 'textbox', 'searchbox',
    'combobox', 'spinbutton', 'slider', 'option', 'tab', 'menuitem', 'heading', 'listitem', 'cell', 'gridcell', 'img', 'image', 'progressbar']);
  const ANCHOR_TAGS = new Set(['button', 'a', 'input', 'select', 'textarea', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'li', 'td', 'th', 'option', 'dialog', 'output', 'img', 'summary', 'progress']);
  const fieldOf = e => {
    if (e.localName === 'label') return e.control || e.querySelector(FIELDS);
    return e.isContentEditable || e.matches(FIELDS) ? e : e.querySelector(FIELDS);
  };
  // The boxes of every shown match of one locator ({ steps, attr }), in viewport pixels of this window (through every same-origin
  // iframe), read without scrolling; a hand-off at an iframe of another origin (opts: as locate's).
  const boxes = (spec, opts) => {
    const o = opts || {};
    let r;
    try {
      const top = readDoc(window, spec.attr, null, null, !!o.hidden);
      r = resolve(spec.steps, top, spec.attr, true, null, o.from || 0);
      if (r.guessed && !r.matches.length && !r.ambiguousFrame && !r.handoff) r = resolve(spec.steps, top, spec.attr, false, null, o.from || 0);
    }
    catch (e) { if (e && e.omlLocate) return { error: e.message }; throw e; }
    if (r.ambiguousFrame) return { error: 'the frame locator matches ' + r.frames + ' frames' };
    if (r.handoff) {
      const fr = window.__omlqaFrames || (window.__omlqaFrames = []);
      fr.push(r.handoff.el);
      return { handoff: { at: r.handoff.at, fi: fr.length - 1, hidden: r.handoff.hidden } };
    }
    const off = offsetOf(r.doc), out = [];
    for (const i of r.matches) {
      const e = r.doc.el(i);
      if (!e || !e.isConnected || r.doc.node(i).states.hidden) continue;
      const b = e.getBoundingClientRect();
      if (b.width > 0 && b.height > 0) out.push({ x: off.x + b.left, y: off.y + b.top, w: b.width, h: b.height });
    }
    return { found: r.matches.length, boxes: out };
  };

  return {
    // The same answer as QaScript's locate, for the steps; nth is the step-level index of a { "target", "nth" } object.
    // opts (a hand-off into this frame): from, the first step left; hidden, the frame is hidden in a parent of another origin.
    locate(steps, wantField, testIdAttribute, opts) {
      const o = opts || {};
      let r;
      try {
        const top = readDoc(window, testIdAttribute, null, null, !!o.hidden);
        r = resolve(steps, top, testIdAttribute, true, null, o.from || 0);
        if (r.guessed && !r.matches.length && !r.ambiguousFrame && !r.handoff) r = resolve(steps, top, testIdAttribute, false, null, o.from || 0);
      }
      catch (e) { if (e && e.omlLocate) return { found: 0, how: 'e2e', error: e.message }; throw e; }
      const { doc, matches } = r;
      const counts = r.counts.map(c => c.step + ': ' + c.count).join(', then ');
      if (r.ambiguousFrame) return { found: r.frames, how: 'e2e', counts, ambiguous: r.ambiguousFrame };
      if (r.loading) return { found: 0, how: 'e2e', counts, error: r.loading };
      if (r.handoff) {
        window.__omlqaFrames = [r.handoff.el];
        if (!window.__omlqaStill) r.handoff.el.scrollIntoView({ block: 'nearest', inline: 'nearest' });
        return { found: 0, how: 'e2e', counts, handoff: { at: r.handoff.at, fi: 0, hidden: r.handoff.hidden } };
      }
      if (!matches.length) return { found: 0, how: 'e2e', counts };
      let pick = matches;
      if (wantField) {
        const seen = new Set();
        pick = matches.filter(i => { const e = doc.el(i), f = e && fieldOf(e); if (!f || seen.has(f)) return false; seen.add(f); return true; });
        if (!pick.length) return { found: 0, how: 'e2e', counts, error: 'matches ' + matches.length + ' element(s) but none is a field to type into (' + matches.map(i => describeNode(doc, i).tag).join(', ') + ')' };
      }
      if (pick.length > 1) return { found: pick.length, how: 'e2e', counts, ambiguous: pick.map(i => describeNode(doc, i)) };
      const i = pick[0], node = doc.node(i);
      let e = doc.el(i);
      if (!e || !e.isConnected) return { found: 0, how: 'e2e', counts, error: 'the element went away while it was read' };
      if (wantField) e = fieldOf(e) || e;
      // In a frame of another origin (a hand-off, o.from) only as far as needed: a centring scroll would also move the parents,
      // which are in other processes and move later than this answer.
      if (!window.__omlqaStill) e.scrollIntoView(o.from ? { block: 'nearest', inline: 'nearest' } : { block: 'center', inline: 'center' });
      window.__omlqaLast = e;
      let b = e.getBoundingClientRect();
      const own = b.width > 0 && b.height > 0;
      if (!own) b = labelBox(e) || b;
      const off = offsetOf(doc);
      const lx = b.left + b.width / 2, ly = b.top + b.height / 2;
      const hit = deepAt(doc, lx, ly);
      const covered = hit && !reaches(hit, e) ? describe(hit) : undefined;
      return { found: 1, how: 'e2e', counts, x: off.x + lx, y: off.y + ly, visible: !node.states.hidden, disabled: !!node.states.disabled, covered,
        viaLabel: !own && b.width > 0 || undefined,
        el: describeNode(doc, i), kind: e.localName === 'select' ? 'select' : e.type || undefined };
    },

    // expect screenshot (QaExpect.Screenshot.cs): where the page is and the boxes of every shown match of the target (one is wanted)
    // and of each mask locator, in viewport pixels of the top window (through every iframe), read without scrolling. A locator
    // that cannot be read (an invalid regular expression) answers { error }; hidden and box-less matches are left out.
    regions(target, masks) {
      window.__omlqaFrames = [];
      const boxesOf = spec => boxes(spec, null);
      const html = document.documentElement, body = document.body || html;
      return {
        scrollX: window.scrollX, scrollY: window.scrollY, width: window.innerWidth, height: window.innerHeight,
        pageWidth: Math.max(html.scrollWidth, body.scrollWidth), pageHeight: Math.max(html.scrollHeight, body.scrollHeight),
        target: target ? boxesOf(target) : null, masks: masks.map(boxesOf),
      };
    },

    // The recording cache (QaCache.cs): what an element is, by the reader's own projection, so a replay finds it again by the
    // same rules a locator uses (test id, role and accessible name, label, placeholder, shown text). A password field's value
    // is never read. null when the element is gone.
    descriptor(e, testIdAttribute) {
      if (!e || !e.isConnected) return null;
      const x = readerOf(e.ownerDocument.defaultView)(e, { testIdAttribute: testIdAttribute || 'data-testid', secureFieldSelector: 'input[type="password" i]', mode: { kind: 'node' } });
      const d = { tag: e.localName };
      if (x.role) d.role = x.role;
      if (x.name) d.name = norm(x.name).slice(0, 200);
      if (x.testId) d.testId = x.testId;
      if (x.labels && x.labels.length) d.label = norm(x.labels[0]).slice(0, 200);
      if (x.attributes && x.attributes.placeholder) d.placeholder = norm(x.attributes.placeholder).slice(0, 200);
      const t = x.text ? norm(x.text) : '';
      if (t && t.length <= 200) d.text = t;
      if (e.localName === 'input') d.type = (e.type || 'text').toLowerCase();
      if (x.states && x.states.secure) d.secret = true;
      return d;
    },

    // The nodes a step's effect shows in (QaCache's end anchors): every shown element with an outcome role (announcements,
    // controls, headings, list items, cells) or a test id, with its name, text, value and set states. Password values never.
    // prefix: the frame path of this document when oml reads it as an iframe of another origin.
    anchors(testIdAttribute, prefix) {
      const attr = testIdAttribute || 'data-testid';
      const out = [], cross = [];
      const fr = window.__omlqaFrames = [];
      // Each document: the top one, then every same-origin iframe in it (an anchor inside a frame says which: "frame": its name, id or
      // position, nested ones joined with ">"). A frame from another origin is listed in "cross" (oml reads it in its own document); one
      // that is hidden has no anchors.
      const collect = (doc, path) => {
        for (let i = 0; i < doc.n && out.length < 400; i++) {
          const e = doc.els[i];
          if (!(e.hasAttribute('role') || e.hasAttribute(attr) || ANCHOR_TAGS.has(e.localName))) continue;
          const x = doc.node(i);
          if (x.states.hidden || !(ANCHOR_ROLES.has(x.role) || x.testId)) continue;
          const a = { role: x.role || e.localName };
          if (path) a.frame = path;
          if (x.name) a.name = norm(x.name).slice(0, 200);
          if (x.testId) a.testId = x.testId;
          const t = x.text ? norm(x.text).slice(0, 200) : '';
          if (t && t !== a.name) a.text = t;
          if (!x.states.secure && x.value != null && String(x.value) !== '' && /^(textbox|searchbox|combobox|spinbutton|slider)$/.test(x.role || '')) a.value = norm(x.value).slice(0, 200);
          for (const s of ['checked', 'selected', 'expanded', 'pressed', 'disabled']) if (x.states[s] === true) a[s] = true;
          out.push(a);
        }
        if (path.split('>').length >= 4) return;
        let k = 0;
        for (let i = 0; i < doc.n; i++) {
          const f = doc.els[i];
          if (f.localName !== 'iframe' && f.localName !== 'frame') continue;
          const here = (path ? path + '>' : '') + (f.getAttribute('name') || f.id || String(k));
          k++;
          if (crossOrigin(f)) {
            if (!(doc.frameHidden || doc.node(i).states.hidden)) { fr.push(f); cross.push({ fi: fr.length - 1, path: here }); }
            continue;
          }
          let inner = null;
          try { inner = f.contentWindow ? readDoc(f.contentWindow, attr, doc, f) : null; } catch (e) { if (!(e && e.omlLocate)) throw e; }
          if (inner) collect(inner, here);
        }
      };
      collect(readDoc(window, attr, null, null), prefix || '');
      return cross.length ? { url: location.href, anchors: out, cross } : { url: location.href, anchors: out };
    },

    // The point (x, y) of the frame window.__omlqaFrames[fi] holds, in this window's viewport: where the frame's content starts here
    // (dx, dy), the part of it that shows (clip), and what covers the point (a hit test through same-origin frames). x null: no hit
    // test. gone: the frame element left the document.
    frameAt(fi, x, y) {
      const f = (window.__omlqaFrames || [])[fi];
      if (!f || !f.isConnected) return { gone: true };
      const { dx, dy, clip } = frameOrigin(f);
      if (x === null || x === undefined) return { dx, dy, clip };
      const px = x + dx, py = y + dy;
      if (px < clip.l || px >= clip.r || py < clip.t || py >= clip.b)
        return { x: px, y: py, dx, dy, clip, covered: Object.assign(describe(f), { outside: 'the point is outside the shown part of the frame' }) };
      let d = document, lx = px, ly = py, at = null;
      for (let k = 0; k < 8; k++) {
        at = deepAt({ doc: d }, lx, ly);
        if (!at || at === f || (at.localName !== 'iframe' && at.localName !== 'frame') || crossOrigin(at) || !at.contentDocument) break;
        const c = contentBox(at);
        lx -= c.x; ly -= c.y; d = at.contentDocument;
      }
      return { x: px, y: py, dx, dy, clip, covered: at && at !== f ? describe(at) : undefined };
    },

    // Whether the frame window.__omlqaFrames[fi] holds the focus of this window (through the same-origin frames between).
    frameFocused(fi) {
      const f = (window.__omlqaFrames || [])[fi];
      for (let e = f; e;) {
        const d = e.ownerDocument;
        let a = d.activeElement;
        const closed = d.defaultView[CLOSED];
        for (let k = 0; a && a !== e && k < 32; k++) { const s = a.shadowRoot || (closed && closed.get(a)); if (!s || !s.activeElement || s.activeElement === a) break; a = s.activeElement; }
        if (a !== e) return false;
        if (d.defaultView === window) return true;
        e = d.defaultView.frameElement;
      }
      return false;
    },

    // Every iframe of this document and of its same-origin iframes, with a frame locator for each ("frame:#pay >> frame:[name=x]")
    // and whether it is of another origin (oml reads that one in its own document). The elements stay in window.__omlqaFrames.
    frames(prefix) {
      const fr = window.__omlqaFrames = [], out = [];
      const q = s => '"' + String(s).replace(/["\\]/g, '\\$&') + '"';
      const visit = (doc, path, depth) => {
        for (const f of cssAll({ doc }, 'iframe,frame')) {
          if (fr.length >= 50) return;
          const sel = f.id ? '#' + CSS.escape(f.id) : f.getAttribute('name') ? f.localName + '[name=' + q(f.getAttribute('name')) + ']'
            : f.getAttribute('src') ? f.localName + '[src=' + q(f.getAttribute('src')) + ']' : f.localName;
          const here = (path ? path + ' >> ' : '') + 'frame:' + sel, cross = crossOrigin(f);
          fr.push(f);
          out.push({ fi: fr.length - 1, frame: here, cross });
          if (!cross && f.contentDocument && depth < 4) visit(f.contentDocument, here, depth + 1);
        }
      };
      visit(document, prefix || '', 1);
      return out;
    },

    // The boxes of a locator's shown matches (see boxes): what regions does for one locator, from a hand-off into this frame.
    boxes(spec, opts) { return boxes(spec, opts); },

    // What expect checks read of the element the last locate found (window.__omlqaLast), by the reader's own projection: role,
    // accessible name and description, states (checked as 'true' | 'false' | 'mixed' | null), the one attribute asked for, and how
    // much of its box is inside the window. A secure (password) field is flagged and its value, text and attributes are not read.
    // null when the element is gone.
    facts(testIdAttribute, attrName) {
      const e = window.__omlqaLast;
      if (!e || !e.isConnected) return null;
      const win = e.ownerDocument.defaultView;
      const x = readerOf(win)(e, { testIdAttribute: testIdAttribute || 'data-testid', secureFieldSelector: 'input[type="password" i]', mode: { kind: 'node' } });
      const st = x.states || {};
      const secure = !!st.secure;
      const native = e.localName === 'input' && (e.type === 'checkbox' || e.type === 'radio');
      const aria = e.getAttribute('aria-checked');
      const mixed = native ? e.type === 'checkbox' && e.indeterminate : aria === 'mixed';
      const checked = mixed ? 'mixed' : st.checked === true ? 'true' : st.checked === false ? 'false' : null;
      const out = { role: x.role || null, name: x.name ? norm(x.name) : '', secure, hidden: !!st.hidden,
        disabled: !!st.disabled, checked, selected: st.selected, expanded: st.expanded, focused: !!st.focused, readonly: st.readonly };
      // The description: what aria-describedby points at, else aria-description.
      const ids = (e.getAttribute('aria-describedby') || '').split(/\s+/).filter(Boolean);
      const root = e.getRootNode();
      const parts = ids.map(id => root.getElementById ? root.getElementById(id) : null).filter(Boolean).map(d => norm(d.textContent || ''));
      out.description = parts.length ? parts.join(' ') : norm(e.getAttribute('aria-description') || '');
      if (!secure) {
        out.empty = st.empty;
        if (attrName) out.attribute = e.getAttribute(attrName);
      }
      // The share of the box inside the window, through every iframe that holds it.
      let r = e.getBoundingClientRect();
      let left = r.left, top = r.top, right = r.right, bottom = r.bottom, clipL = 0, clipT = 0, clipR = win.innerWidth, clipB = win.innerHeight;
      for (let w = win; w.frameElement; w = w.frameElement.ownerDocument.defaultView) {
        const f = w.frameElement, b = f.getBoundingClientRect(), s = f.ownerDocument.defaultView.getComputedStyle(f);
        const dx = b.left + f.clientLeft + (parseFloat(s.paddingLeft) || 0), dy = b.top + f.clientTop + (parseFloat(s.paddingTop) || 0);
        left += dx; right += dx; top += dy; bottom += dy; clipL += dx; clipT += dy; clipR += dx; clipB += dy;
        const pw = f.ownerDocument.defaultView;
        clipL = Math.max(clipL, 0); clipT = Math.max(clipT, 0); clipR = Math.min(clipR, pw.innerWidth); clipB = Math.min(clipB, pw.innerHeight);
      }
      const area = Math.max(0, right - left) * Math.max(0, bottom - top);
      const seen = Math.max(0, Math.min(right, clipR) - Math.max(left, clipL)) * Math.max(0, Math.min(bottom, clipB) - Math.max(top, clipT));
      out.viewport = area > 0 ? { share: seen / area, any: seen > 0 } : { share: 0, any: false };
      // The box and the clip in this window's viewport: oml maps them on through parents of another origin (CdpEngine.Facts).
      if (window !== window.top) { out.rect = { l: left, t: top, r: right, b: bottom }; out.clip = { l: clipL, t: clipT, r: clipR, b: clipB }; }
      return out;
    },

    // The screen as an indented list of its elements with a role, a name or a test id, one line each (hidden ones left out), for
    // trace.md. Password values never. total: how many such elements the page has; the list stops at max lines.
    tree(testIdAttribute, max) {
      const attr = testIdAttribute || 'data-testid';
      const doc = readDoc(window, attr, null, null);
      const KEEP = new Set([...ANCHOR_TAGS, 'main', 'nav', 'header', 'footer', 'aside', 'form', 'table', 'ul', 'ol', 'fieldset', 'article', 'label']);
      const lines = [];
      let total = 0;
      const ends = [];
      for (let i = 0; i < doc.n; i++) {
        while (ends.length && ends[ends.length - 1] <= i) ends.pop();
        const e = doc.els[i];
        if (!(e.hasAttribute('role') || e.hasAttribute(attr) || KEEP.has(e.localName))) continue;
        const x = doc.node(i);
        if (x.states.hidden || !(x.role || x.testId)) continue;
        total++;
        ends.push(doc.end[i]);
        if (lines.length >= max) continue;
        let line = '  '.repeat(ends.length - 1) + '- ' + (x.role || e.localName);
        if (x.name) line += ' "' + norm(x.name).slice(0, 120) + '"';
        if (x.testId) line += ' [testid=' + x.testId + ']';
        for (const s of ['checked', 'selected', 'expanded', 'pressed', 'disabled', 'focused']) if (x.states[s] === true) line += ' [' + s + ']';
        if (!x.states.secure && x.value != null && String(x.value) !== '' && /^(textbox|searchbox|combobox|spinbutton|slider)$/.test(x.role || '')) line += ' value="' + norm(x.value).slice(0, 120) + '"';
        else if (x.states.secure) line += ' (secret field)';
        lines.push(line);
      }
      return { url: location.href, total, lines };
    },
  };
}
