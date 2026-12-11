// The Regex tester runs here, off the page: a pattern that backtracks for ever only stops this worker, which the page
// ends after a time limit. It gets { pattern, flags, text } and answers { matches: [{ index, text, groups }] } or { error }.
self.onmessage = e => {
  const { pattern, flags, text } = e.data;
  // Checked here too (the page checks first): a bad pattern or flags answers { error }, it never reaches new RegExp.
  if (typeof pattern !== 'string' || pattern.length > 4096) {
    self.postMessage({ error: 'Pattern is too long (max 4096 characters).' }); return;
  }
  const given = String(flags ?? '');
  const fl = [...new Set(given.includes('g') ? given : given + 'g')].join('');
  if (!/^[dgimsuvy]*$/.test(fl)) { self.postMessage({ error: 'Invalid regex flags.' }); return; }
  let re;
  try { re = new RegExp(pattern, fl); }
  catch (err) { self.postMessage({ error: err.message }); return; }
  const matches = [];
  for (const m of text.matchAll(re)) {
    matches.push({ index: m.index, text: m[0], groups: m.slice(1).map(g => g === undefined ? null : g) });
    if (matches.length >= 1000) break;
  }
  self.postMessage({ matches });
};
