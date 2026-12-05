import { h, add } from './dom.js';
import { errorBox } from './ui.js';
import { runCleanups } from './lifecycle.js';
import { state, setModule } from './state.js';

let renderId = 0;
let moved = false;
// Pages that were removed or merged: an old link or bookmark opens where the thing is now.
const RENAMED = { assets: '#/tools?tool=images', review: '#/home', openapi: '#/check', explorer: '#/check', prompt: '#/agents', server: '#/home', lifetime: '#/home', afk: '#/activity?tab=session' };

// Render the page for the current hash, or Home. `pages` is the registry, `ctx` is passed to each page's render.
export async function route(pages, ctx) {
  runCleanups();
  const root = document.documentElement;
  let id = (location.hash.match(/^#\/([\w-]+)/) || [])[1] || 'home';
  // Pages that moved: an old link opens where the thing is now.
  const target = RENAMED[id];
  if (target) { history.replaceState(null, '', target + (location.hash.includes('?') && !target.includes('?') ? '?' + location.hash.split('?')[1] : '')); id = target.match(/^#\/([\w-]+)/)[1]; }
  // #/check?module=C:\Work\Orders.oml opens that module: a link a person can keep.
  const linked = new URLSearchParams(location.hash.split('?')[1] || '').get('module');
  if (linked && linked !== state.module) setModule(linked);
  const p = pages.find(x => x.id === id) || pages[0];
  const mine = ++renderId;
  document.querySelectorAll('.nav-link[data-id]').forEach(a => { if (a.dataset.id === p.id) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current'); });
  // A page under the closed "More" opens it, so the current page is always visible in the sidebar.
  const current = document.querySelector(`.nav-more .nav-link[data-id="${p.id}"]`);
  if (current) current.closest('details').open = true;
  document.getElementById('page-title').textContent = p.title;
  document.getElementById('page-desc').textContent = p.description || '';
  document.title = p.title + ' · oml dashboard';
  const main = document.getElementById('page');
  main.replaceChildren();
  root.dataset.page = p.id;
  delete root.dataset.ready;
  document.getElementById('nav').classList.remove('open');
  document.getElementById('menu-toggle').setAttribute('aria-expanded', 'false');
  if (moved) document.getElementById('page-title').focus({ preventScroll: true });
  moved = true;
  window.scrollTo(0, 0);
  // One entrance per page change (CSS: a short fade and rise, none with reduced motion).
  main.classList.remove('enter'); void main.offsetWidth; main.classList.add('enter');
  // The page's code loads on first use; the browser keeps it for the next visit.
  try { const mod = await p.load(); if (mine === renderId) await mod.default.render(main, ctx); }
  catch (e) { add(main, errorBox(e)); }
  if (mine === renderId) root.dataset.ready = p.id;
}
