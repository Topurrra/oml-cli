// The page registry: what the sidebar, the title bar and the router need to know about each page, without loading it.
// A page's code loads on first use (load()); its module exports { render(main, ctx) }. Order: sidebar order (nav.js).
// Descriptions: one short line, no closing period.
export const PAGES = [
  { id: 'home', group: 'Start', title: 'Home', icon: 'home', description: 'What changed and what needs you', load: () => import('./home.js') },
  { id: 'modules', group: 'Module', title: 'Get modules', icon: 'modules', description: 'The modules the other pages work on', load: () => import('./modules.js') },
  { id: 'check', group: 'Module', title: 'Check a module', icon: 'check', description: 'Findings and the fix for each. Read only', load: () => import('./check.js') },
  { id: 'prove', group: 'Module', title: 'Formal proofs', icon: 'check', description: 'Prove rules and diff action behavior with OMLean', load: () => import('./prove.js') },
  { id: 'impact', group: 'Module', title: 'Impact', icon: 'impact', description: 'Who uses an element, what breaks, what to test', load: () => import('./impact.js') },
  { id: 'architecture', group: 'Module', title: 'Architecture', icon: 'architecture', description: 'Applications, layers and dependencies on one page', load: () => import('./architecture.js') },
  { id: 'agents', group: 'Agents', title: 'Work with agents', icon: 'prompt', description: 'Ready prompts and change walkthroughs', load: () => import('./agents.js') },
  { id: 'activity', group: 'Agents', title: 'Agent activity', icon: 'activity', description: 'What agents ran, and the last session', load: () => import('./activity.js') },
  { id: 'learned', group: 'Agents', title: 'Memories', icon: 'learned', description: 'What agents learned about this project', load: () => import('./learned.js') },
  { id: 'watch', group: 'Environment', title: 'What changed', icon: 'watch', description: 'What the team published since you last looked', load: () => import('./watch.js') },
  { id: 'tools', group: 'Tools', title: 'Developer tools', icon: 'tools', description: 'Images, fonts and text tools, on this computer', load: () => import('./tools.js') },
  { id: 'config', group: 'Settings', title: 'Settings', icon: 'settings', description: 'What agents do, skip and ask', load: () => import('./config.js') },
  // Not in the sidebar: Work with agents shows them as tabs. Still reachable by URL: #/recipes, #/dif. (#/afk opens the
  // Last session tab of Agent activity, which loads afk.js.)
  { id: 'recipes', group: 'Agents', title: 'Ready prompts', icon: 'recipes', description: 'Copy a prompt into your agent', load: () => import('./recipes.js') },
  { id: 'dif', group: 'Agents', title: 'Change walkthrough', icon: 'dif', description: 'Read what an agent changed, comment, copy your notes back', load: () => import('./dif.js') },
];
