// oml site: theme toggle, copy buttons, task filter. No dependencies, no tracking.
(() => {
  const root = document.documentElement;
  const status = document.getElementById('copy-status');

  // Theme. The inline script in <head> sets data-theme before first paint.
  const toggle = document.getElementById('theme-toggle');
  const savedTheme = () => {
    try { return localStorage.getItem('oml-theme'); } catch { return null; }
  };
  const updateToggle = () => {
    const next = root.dataset.theme === 'dark' ? 'light' : 'dark';
    toggle.setAttribute('aria-label', `Switch to ${next} theme`);
    toggle.title = `Switch to ${next} theme`;
  };
  toggle.addEventListener('click', () => {
    root.dataset.theme = root.dataset.theme === 'dark' ? 'light' : 'dark';
    try { localStorage.setItem('oml-theme', root.dataset.theme); } catch {}
    updateToggle();
  });
  matchMedia('(prefers-color-scheme: dark)').addEventListener('change', event => {
    const saved = savedTheme();
    if (saved !== 'dark' && saved !== 'light') {
      root.dataset.theme = event.matches ? 'dark' : 'light';
      updateToggle();
    }
  });
  updateToggle();

  // Syntax colors. Only spans are added: textContent, and so what Copy copies, stays the same.
  const tok = (kind, s) => { const span = document.createElement('span'); span.className = 't-' + kind; span.textContent = s; return span; };
  // A shell line: oml, its subcommands (lowercase words right after it), flags, placeholders, paths, strings.
  const shell = line => {
    if (/^\s*#/.test(line)) return [tok('com', line)];
    const nodes = []; let index = 0, inSub = false;
    for (const [, space, str, hole, word] of line.matchAll(/(\s+)|("[^"]*"|'[^']*')|(<[^<>]+>)|([^\s"'<]+)/g)) {
      if (space) { nodes.push(space); continue; }
      let kind;
      if (str) kind = 'str';
      else if (hole) kind = 'ph';
      else if (index === 0) { kind = word === 'oml' ? 'cmd' : 'bin'; inSub = word === 'oml'; }
      else if (inSub && /^[a-z][a-z-]*$/.test(word)) kind = 'sub';
      else if (/^--?[a-z]/i.test(word)) kind = 'flag';
      else if (/^\$/.test(word)) kind = 'var';
      else if (/^[=,;|]$/.test(word)) kind = 'punc';
      else if (/^\d[\d.]*$/.test(word)) kind = 'num';
      else if (/[\\/.:]/.test(word)) kind = 'path';
      else kind = 'arg';
      if (index > 0 && kind !== 'sub') inSub = false;
      nodes.push(tok(kind, str || hole || word));
      index++;
    }
    return nodes;
  };
  const json = text => {
    const nodes = [];
    const re = /("(?:[^"\\]|\\.)*")(\s*:)?|\b(true|false|null)\b|(-?\d+(?:\.\d+)?)|([{}[\],:])|([^"{}[\],:\d]+)/g;
    let last = 0, m;
    while ((m = re.exec(text))) {
      if (m.index > last) nodes.push(text.slice(last, m.index));
      const [, str, colon, kw, num, punc, rest] = m;
      if (str) { nodes.push(tok(colon ? 'key' : 'str', str)); if (colon) nodes.push(tok('punc', colon)); }
      else if (kw) nodes.push(tok('kw', kw));
      else if (num) nodes.push(tok('num', num));
      else if (punc) nodes.push(tok('punc', punc));
      else nodes.push(rest);
      last = re.lastIndex;
      if (m[0].length === 0) re.lastIndex++;
    }
    if (last < text.length) nodes.push(text.slice(last));
    return nodes;
  };
  const python = text => {
    const nodes = [];
    const re = /(#.*)|("(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*')|\b(for|in|if|else|elif|def|return|import|from|as|and|or|not|None|True|False|lambda|with|while)\b|\b([A-Za-z_]\w*)(?=\()|(\b\d+\b)|([\s\S])/g;
    let last = 0, m;
    while ((m = re.exec(text))) {
      if (m.index > last) nodes.push(text.slice(last, m.index));
      const [, com, str, kw, fn, num, other] = m;
      if (com) nodes.push(tok('com', com));
      else if (str) nodes.push(tok('str', str));
      else if (kw) nodes.push(tok('kw', kw));
      else if (fn) nodes.push(tok('fn', fn));
      else if (num) nodes.push(tok('num', num));
      else nodes.push(other);
      last = re.lastIndex;
      if (m[0].length === 0) re.lastIndex++;
    }
    if (last < text.length) nodes.push(text.slice(last));
    return nodes;
  };
  document.querySelectorAll('pre code.lang-sh').forEach(code => {
    const frag = document.createDocumentFragment();
    code.textContent.split('\n').forEach((line, n) => {
      if (n) frag.appendChild(document.createTextNode('\n'));
      const ln = document.createElement('span');
      ln.className = 'ln';
      ln.append(...shell(line));
      frag.appendChild(ln);
    });
    code.replaceChildren(frag);
  });
  document.querySelectorAll('pre code.lang-json').forEach(code => { code.replaceChildren(...json(code.textContent)); });
  document.querySelectorAll('pre code.lang-py').forEach(code => { code.replaceChildren(...python(code.textContent)); });
  // The task table's commands: colored, each in a small terminal frame with its own Copy button.
  document.querySelectorAll('#job-table td code').forEach(code => {
    const text = code.textContent;
    const frame = document.createElement('div');
    frame.className = 'code cmd';
    const inner = document.createElement('code');
    inner.append(...shell(text));
    const pre = document.createElement('pre');
    pre.appendChild(inner);
    const button = document.createElement('button');
    button.className = 'copy';
    button.type = 'button';
    button.setAttribute('aria-label', 'Copy: ' + text);
    button.textContent = 'Copy';
    frame.append(pre, button);
    code.replaceWith(frame);
  });
  // Text between two commands in a cell (", then") is dropped; the frames stack instead.
  document.querySelectorAll('#job-table td').forEach(td => {
    if (!td.querySelector('.cmd')) return;
    [...td.childNodes].forEach(n => { if (n.nodeType === Node.TEXT_NODE) n.remove(); });
  });

  // Copy buttons: copy the text of the <code> in the same .code block.
  const copyText = async text => {
    if (navigator.clipboard && window.isSecureContext) {
      try {
        await navigator.clipboard.writeText(text);
        return;
      } catch {
        // Permission denied or no focus: try the older way below.
      }
    }
    const field = document.createElement('textarea');
    field.value = text;
    field.setAttribute('readonly', '');
    field.className = 'sr-only';
    document.body.append(field);
    field.select();
    const ok = document.execCommand('copy');
    field.remove();
    if (!ok) throw new Error('Copy unavailable');
  };
  document.querySelectorAll('.copy').forEach(button => {
    let timer;
    button.addEventListener('click', async () => {
      const code = button.closest('.code').querySelector('pre code');
      try {
        await copyText(code.textContent.replace(/\n+$/, ''));
        button.textContent = 'Copied';
        button.classList.add('done');
        status.textContent = 'Copied to the clipboard.';
      } catch {
        button.textContent = 'Select it';
        status.textContent = 'Copy is not available here. Select the text and copy it yourself.';
        const range = document.createRange();
        range.selectNodeContents(code);
        const selection = getSelection();
        selection.removeAllRanges();
        selection.addRange(range);
      }
      button.focus();
      clearTimeout(timer);
      timer = setTimeout(() => {
        button.textContent = 'Copy';
        button.classList.remove('done');
      }, 2000);
    });
  });

  // "I want to..." filter: every word must appear in the row.
  const search = document.getElementById('job-search');
  const rows = [...document.querySelectorAll('#job-table tbody tr')];
  // What a row is about: its task and commands, not the Copy buttons.
  const rowText = new Map(rows.map(row => {
    const clone = row.cloneNode(true);
    clone.querySelectorAll('button').forEach(b => b.remove());
    return [row, clone.textContent.toLowerCase()];
  }));
  const count = document.getElementById('job-count');
  const empty = document.getElementById('job-empty');
  const table = document.getElementById('job-table');
  const filter = () => {
    const words = search.value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    let shown = 0;
    rows.forEach(row => {
      const text = rowText.get(row);
      row.hidden = !words.every(word => text.includes(word));
      if (!row.hidden) shown++;
    });
    count.textContent = words.length
      ? `${shown} of ${rows.length} tasks`
      : `${rows.length} tasks`;
    empty.hidden = shown !== 0;
    table.hidden = shown === 0;
  };
  search.addEventListener('input', filter);
  search.addEventListener('keydown', event => {
    if (event.key === 'Escape' && search.value) {
      search.value = '';
      filter();
    }
  });
  filter();

  // The static list is also the fallback without JavaScript or with reduced motion.
  const marquee = document.querySelector('.marquee');
  const motionButton = document.querySelector('.motion-toggle');
  if (marquee && motionButton) {
    const reduced = matchMedia('(prefers-reduced-motion: reduce)');
    const copy = marquee.querySelector('.marquee-track').cloneNode(true);
    copy.setAttribute('aria-hidden', 'true');
    copy.inert = true;
    function syncMotion() {
      motionButton.hidden = reduced.matches;
      marquee.classList.toggle('moving', !reduced.matches);
      if (reduced.matches) copy.remove();
      else marquee.append(copy);
    }
    motionButton.addEventListener('click', () => {
      const paused = marquee.classList.toggle('paused');
      motionButton.textContent = paused ? 'Resume animation' : 'Pause animation';
    });
    reduced.addEventListener('change', syncMotion);
    syncMotion();
  }
})();
