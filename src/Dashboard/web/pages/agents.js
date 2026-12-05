// Work with agents: the three ready prompts, and the change walkthrough an agent wrote (oml dashboard --change). Each
// tab loads on first use and is kept. What agents may do is on Settings.
import { h, add } from '../core/dom.js';
import { tabs } from '../core/table.js';
import { errorBox } from '../core/ui.js';

const tab = (load, ctx) => box => load().then(m => m.default.render(box, ctx)).catch(e => add(box, errorBox(e)));

export default {
  async render(main, ctx) {
    add(main, tabs([
      { id: 'recipes', label: 'Ready prompts', icon: 'recipes', render: tab(() => import('./recipes.js'), ctx) },
      { id: 'dif', label: 'Change walkthrough', icon: 'dif', render: tab(() => import('./dif.js'), ctx) },
    ], { key: 'agents-tab', label: 'Work with agents' }).el);
  },
};
