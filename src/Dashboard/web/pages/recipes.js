// The four ready prompts (prompts/ next to the skill): First prompt, Update, Continue and Compact. One line each
// on when to use it, Copy, and the whole text in a popup.
import { h, add, icon } from '../core/dom.js';
import { api } from '../core/api.js';
import { copyButton, errorBox } from '../core/ui.js';
import { textPopup } from '../core/popup.js';

const WHEN = {
  first: 'A new project made by oml create: the agent learns it and saves what it learns',
  update: 'After you update oml: the agent learns what is new',
  compact: 'Paste into the agent before compaction or as the focus for /compact where supported',
  continue: 'A new agent session in a project it already knows',
};
const TITLE = { compact: 'Compact prompt', first: 'First prompt', update: 'Update prompt', continue: 'Continue prompt' };

export default {
  async render(main) {
    let data;
    try { data = await api('prompts'); } catch (e) { add(main, errorBox(e)); return; }
    add(main, h('section', { class: 'prompt-cards', 'aria-label': 'Ready prompts' }, (data.prompts || []).map(p => {
      const title = TITLE[p.id] || p.title;
      if (p.missing) return h('article', { class: 'card prompt-card', 'data-prompt': p.id }, h('h3', {}, title), h('p', { class: 'message warn' }, p.fix));
      return h('article', { class: 'card prompt-card', 'data-prompt': p.id, 'aria-label': title },
        h('h3', {}, title), h('p', { class: 'muted small' }, WHEN[p.id] || p.intro),
        h('div', { class: 'row' }, copyButton(p.text, 'Copy', title, 'Copy the ' + title),
          h('button', { class: 'button small', type: 'button', onclick: () => textPopup(title, p.text) }, icon('eye'), 'Read')));
    })));
  },
};
