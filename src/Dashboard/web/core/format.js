// One number format and one time format for every page, and the provenance line under every result.
// Numbers: the browser's grouping (10,229). Times: 24-hour in the browser's language; today "20:03", this week
// "4 Dec 20:03", older "4 Dec 2026".
import { h } from './dom.js';

const nf = new Intl.NumberFormat();
export const num = n => n === null || n === undefined || n === '' || isNaN(Number(n)) ? String(n ?? '') : nf.format(Number(n));

// "1 module", "3 modules": a count with its word.
export const count = (n, word) => `${num(n)} ${word}${Number(n) === 1 ? '' : 's'}`;

const clock =new Intl.DateTimeFormat([], { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
const dayMonth = new Intl.DateTimeFormat([], { day: 'numeric', month: 'short' });
const full = new Intl.DateTimeFormat([], { day: 'numeric', month: 'short', year: 'numeric' });

const asDate = t => t instanceof Date ? t : new Date(t);

// A time a person reads at a glance: the clock for today, the day and clock this week, the date before that.
export function time(t) {
  const d = asDate(t);
  if (t === null || t === undefined || t === '' || isNaN(d)) return String(t || '');
  const now = new Date();
  if (d.toDateString() === now.toDateString()) return clock.format(d);
  if (Math.abs(now - d) < 7 * 864e5) return `${dayMonth.format(d)} ${clock.format(d)}`;
  return full.format(d);
}

// A day only (chart axes, report dates).
export function day(t) {
  const d = asDate(t);
  if (t === null || t === undefined || t === '' || isNaN(d)) return '';
  return Math.abs(new Date() - d) < 300 * 864e5 ? dayMonth.format(d) : full.format(d);
}

export const signed = n => n === null || n === undefined ? '' : (n > 0 ? '+' : n < 0 ? '−' : '±') + num(Math.abs(n));

// The provenance line: where a figure or result came from and when, in muted mono, e.g. "oml check · Orders · 20:02".
// Used under results, figures and reports, nowhere else.
export function prov(...parts) {
  return h('p', { class: 'prov' }, parts.filter(p => p !== null && p !== undefined && p !== '').join(' · '));
}
