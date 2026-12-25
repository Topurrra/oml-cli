// The sidebar: the only place that decides the groups and their order, and which pages appear in each group.
// Remove an id from this list to hide the page; a page not listed here is still reachable by its URL.
// The order here is the order of the sidebar on screen (tests/dashboard-check.ps1 compares them).
// collapsed: the group is a closed "More" at the bottom (it opens by itself while one of its pages is shown).
export const NAV = [
  { group: 'Start', title: 'Start', ids: ['home'] },
  { group: 'Module', title: 'Your module', ids: ['modules', 'check', 'prove', 'impact', 'architecture'] },
  { group: 'Agents', title: 'Agents', ids: ['agents', 'activity', 'learned'] },
  { group: 'Environment', title: 'Environment', ids: ['watch'] },
  { group: 'Tools', title: 'Tools', ids: ['tools'] },
  { group: 'Settings', title: 'Settings', ids: ['config'] },
];
