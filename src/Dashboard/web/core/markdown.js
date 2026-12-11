import { h, add } from './dom.js';

function esc(s) { return String(s).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]); }
const unesc = s => s.replace(/&amp;|&lt;|&gt;|&quot;|&#39;/g, e => ({ '&amp;': '&', '&lt;': '<', '&gt;': '>', '&quot;': '"', '&#39;': "'" })[e]);

// Code spans are set aside first, so **bold text with `code` inside** still works. The result is markup of our own
// making (only strong, em, a and code tags, all text escaped); inlineNodes turns it into nodes. Nothing is parsed
// as HTML.
function inline(text) {
  const codes = [];
  let s = esc(String(text).replace(/`([^`]+)`/g, (m, c) => { codes.push(c); return `\u0000${codes.length - 1}\u0000`; }));
  s = s.replace(/\*\*(.+?)\*\*/g, '<strong>$1</strong>');
  s = s.replace(/(^|[\s(])\*([^*\s][^*]*?)\*(?=[\s).,:;]|$)/g, '$1<em>$2</em>');
  s = s.replace(/\[([^\]]+)\]\(([^)\s]+)\)/g, (m, label, href) =>
    /^https?:\/\//.test(href.replace(/&amp;/g, '&')) ? `<a href="${href}" target="_blank" rel="noopener noreferrer">${label}</a>` : label);
  return s.replace(/\u0000(\d+)\u0000/g, (m, n) => '<code>' + esc(codes[+n]) + '</code>');
}

// The inline markup above as nodes: a stack for the four tags we generate, every text through textContent.
function inlineNodes(markup) {
  const root = document.createDocumentFragment();
  const stack = [root];
  const top = () => stack[stack.length - 1];
  const text = s => { if (s) top().appendChild(document.createTextNode(unesc(s))); };
  const re = /<(\/?)(strong|em|code|a)\b([^>]*)>/g;
  let last = 0, m;
  while ((m = re.exec(markup))) {
    text(markup.slice(last, m.index));
    last = re.lastIndex;
    if (m[1]) {
      // A closing tag closes what is still open inside it; well-formed markup closes only itself.
      for (let k = stack.length - 1; k > 0; k--) if (stack[k].nodeName.toLowerCase() === m[2]) { stack.length = k; break; }
    } else if (m[2] === 'a') {
      const href = /href="([^"]*)"/.exec(m[3]);
      const a = h('a', { href: href ? unesc(href[1]) : '', target: '_blank', rel: 'noopener noreferrer' });
      top().appendChild(a); stack.push(a);
    } else {
      const el = document.createElement(m[2]);
      top().appendChild(el); stack.push(el);
    }
  }
  text(markup.slice(last));
  return root;
}

export function markdown(text) {
  const lines = String(text).replace(/\r/g, '').split('\n');
  const div = h('div', { class: 'doc' });
  let i = 0;
  while (i < lines.length) {
    const line = lines[i];
    if (/^```/.test(line)) {
      const code = []; i++;
      while (i < lines.length && !/^```/.test(lines[i])) code.push(lines[i++]);
      i++; add(div, h('pre', {}, h('code', { text: code.join('\n') }))); continue;
    }
    const head = /^(#{1,4})\s+(.*)$/.exec(line);
    if (head) { const n = Math.min(head[1].length + 1, 4); add(div, h('h' + n, {}, inlineNodes(inline(head[2])))); i++; continue; }
    if (/^\s*\|/.test(line)) {
      const rows = [];
      while (i < lines.length && /^\s*\|/.test(lines[i])) rows.push(lines[i++]);
      const cells = r => r.trim().replace(/^\||\|$/g, '').split('|').map(c => c.trim());
      const body = rows.filter((r, n) => !(n === 1 && /^[\s|:-]+$/.test(r)));
      const thead = h('thead', {}, h('tr', {}, cells(body[0]).map(c => h('th', {}, inlineNodes(inline(c))))));
      const tbody = h('tbody', {}, body.slice(1).map(r => h('tr', {}, cells(r).map(c => h('td', {}, inlineNodes(inline(c)))))));
      add(div, h('div', { class: 'table-wrap' }, h('table', {}, thead, tbody)));
      continue;
    }
    const item = /^(\s*)([-*]|\d+\.)\s+(.*)$/.exec(line);
    if (item) {
      const ordered = /\d/.test(item[2]);
      const items = [];
      while (i < lines.length) {
        const m = /^(\s*)([-*]|\d+\.)\s+(.*)$/.exec(lines[i]);
        if (m) { items.push(m[3]); i++; continue; }
        if (/^\s{2,}\S/.test(lines[i]) && items.length) { items[items.length - 1] += ' ' + lines[i].trim(); i++; continue; }
        break;
      }
      add(div, h(ordered ? 'ol' : 'ul', {}, items.map(t => h('li', {}, inlineNodes(inline(t))))));
      continue;
    }
    if (!line.trim()) { i++; continue; }
    const para = [];
    while (i < lines.length && lines[i].trim() && !/^(#{1,4}\s|```|\s*\||\s*([-*]|\d+\.)\s)/.test(lines[i])) para.push(lines[i++].trim());
    add(div, h('p', {}, inlineNodes(inline(para.join(' ')))));
  }
  return div;
}

// Light colouring for describe text and JSON(C): keywords, strings, comments, numbers.
export function colorCode(text, kind) {
  const pre = h('pre', { class: 'code-view' });
  const code = h('code');
  const pattern = kind === 'json'
    ? /(\/\/[^\n]*|\/\*[\s\S]*?\*\/)|("(?:[^"\\\n]|\\.)*")(\s*:)?|\b(-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?|true|false|null)\b/g
    : /(^\s*(?:Block|Screen|ScreenAction|ServerAction|ClientAction|ServiceAction|Entity|Structure|locals|inputs|outputs|if|else|for each|end|set|call|javascript|aggregate|sql|navigate|raise|exception|OnRender|OnReady|OnInitialize|Container|Expression|Link|Button|Text|Input|List|If)\b)|("(?:[^"\\\n]|\\.)*")|\b(\d+(?:\.\d+)?|True|False|NullIdentifier\(\))\b/gm;
  let last = 0, m;
  while ((m = pattern.exec(text))) {
    if (m.index > last) add(code, text.slice(last, m.index));
    if (kind === 'json') {
      if (m[1]) add(code, h('span', { class: 'c', text: m[1] }));
      else if (m[2]) { add(code, h('span', { class: m[3] ? 'k' : 's', text: m[2] })); if (m[3]) add(code, m[3]); }
      else add(code, h('span', { class: 'n', text: m[4] }));
    } else {
      if (m[1]) add(code, h('span', { class: 'k', text: m[1] }));
      else if (m[2]) add(code, h('span', { class: 's', text: m[2] }));
      else add(code, h('span', { class: 'n', text: m[3] }));
    }
    last = pattern.lastIndex;
    if (m[0].length === 0) pattern.lastIndex++;
  }
  add(code, text.slice(last));
  add(pre, code);
  return pre;
}
