---
name: oml-ui
description: Load before you add or change Reactive screens, blocks, widgets, screen actions, theme or block CSS, JavaScript or OutSystems UI patterns in a module. UI traps, checks and the spec keys to use.
---
# UI

The 11 rules, golden rule 1 (preview first) and the Standard loop in SKILL.md apply. Read `oml doc ui-checklist`, `ui-reactive` and `osui-patterns`. Large screen: `oml tree <m> <Screen> --depth 2`. Design reviews: `oml doc frontend`.

Spec keys: `screens`, `blocks`, `themes`, `scripts`. Recipes: web-screen, list-detail-screens, list-search-paging, loading-empty-error-states, block-popup-event, dropdown-from-static, form-with-validation (client part). Touch Common and Layouts only when the user says so.

## Must
- With a URL: `oml browser try <url> --css <file> --screenshot <file.png>`, then look at the screenshot. Without one, report "pending visual check".
- Theme variables, never literal colors. Styles scoped to your own class.
- Empty, loading and error states. Labels and aria-label.
- Listeners removed in OnDestroy. Every mandatory block input set.

## Traps
- Reactive drops `--var` from the style attribute: use setProperty.
- Absolute and canvas children need a parent height.
- Restyle a platform widget with its OSUI selector plus your class.
- A pattern block needs OutSystemsUI in the references: tell the user; never run `references` yourself.
- No server calls in OnInitialize or OnRender. Never style body, html or `*`. No new libraries.
