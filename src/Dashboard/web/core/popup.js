// One popup for every page: a title, a body with its own scroll (a long text never stretches the page), a close button.
// Esc, the close button and a click on the backdrop close it; leaving the page closes it too.
import { h, icon } from './dom.js';
import { onLeave } from './lifecycle.js';

let count = 0;

// body: a node (or a list); opts.actions: buttons for the foot; opts.wide: a wider box; opts.onClose().
// Returns { dialog, body, close }.
export function popup(title, body, opts = {}) {
  const id = 'popup-title-' + (++count);
  const close = h('button', { class: 'icon-button small', type: 'button', 'aria-label': 'Close', title: 'Close (Esc)' }, icon('close'));
  const content = h('div', { class: 'popup-body' }, body);
  const dialog = h('dialog', { class: 'popup' + (opts.wide ? ' wide' : ''), 'aria-labelledby': id },
    h('div', { class: 'popup-head' }, h('h2', { id }, title), close), content,
    opts.actions ? h('div', { class: 'popup-foot' }, opts.actions) : null);
  close.addEventListener('click', () => dialog.close());
  // A click on the backdrop (the dialog itself, outside its box) closes it.
  dialog.addEventListener('click', e => { if (e.target === dialog) dialog.close(); });
  dialog.addEventListener('close', () => { dialog.remove(); if (opts.onClose) opts.onClose(); });
  document.body.append(dialog);
  dialog.showModal();
  onLeave(() => { if (dialog.open) dialog.close(); });
  return { dialog, body: content, close: () => dialog.close() };
}

// A long text, comfortable to read: wrapped, in the body font, scrolling inside the popup.
export function textPopup(title, text) {
  return popup(title, h('div', { class: 'popup-text', text: String(text ?? '') }));
}

// A long value in a table cell: its first line only, and "More" that opens the whole text in a popup. Short one-line
// texts show as they are, with no button.
export function oneLine(text, title) {
  const t = String(text ?? '').trim();
  if (!t) return '';
  const first = t.split(/\r?\n/)[0];
  const long = t.length > 90 || t.includes('\n');
  return h('span', { class: 'one-line-wrap' }, h('span', { class: 'one-line' }, first),
    long ? h('button', { class: 'link-button tiny more', type: 'button', 'aria-label': 'Read all of ' + (title || 'this text'), onclick: () => textPopup(title || 'Full text', t) }, 'More') : null);
}

// A popup with a form: fields, then Save and Cancel. save() returns true to close, false to stay open (it shows its error).
export function formPopup(title, fields, saveLabel, save) {
  const status = h('div', { 'aria-live': 'polite' });
  const ok = h('button', { class: 'button primary', type: 'button' }, saveLabel);
  const cancel = h('button', { class: 'button', type: 'button' }, 'Cancel');
  const form = h('form', { class: 'stack-tight', method: 'dialog' }, fields, status);
  const p = popup(title, form, { actions: [cancel, ok] });
  cancel.addEventListener('click', () => p.close());
  const submit = async e => {
    e.preventDefault();
    ok.disabled = true;
    try { if (await save(status)) p.close(); } finally { ok.disabled = false; }
  };
  form.addEventListener('submit', submit);
  ok.addEventListener('click', submit);
  return p;
}
