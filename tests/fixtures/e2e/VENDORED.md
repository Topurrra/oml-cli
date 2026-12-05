# Fixtures of tests/browser-e2e-check.ps1

- `assets/`: Microsoft Playwright's test pages (`apps/testbed/app/playwright/assets` of e2e, commit 8cec56d3c), copied
  unchanged: frames/, shadow.html, grid.html, grid-iframe-in-shadow.html, dom.html, empty.html, input/{button,checkbox,select,textarea}.html.
  Playwright's `LICENSE` and `NOTICE` (Apache-2.0) sit beside this file.
- `cases/*.json`: cases ported from e2e's `apps/testbed/tests/*.e2e.ts` (themselves adapted from Playwright's specs) and e2e's
  `packages/web/tests` reader tests. Each case names its source in `from`. HTML in a case is served as Playwright's
  `page.setContent` (the test script's `/content?html=<base64url>` route). `*-pending.json` files hold cases where oml still
  differs from e2e (each has a `known` field); they are not run.
- `pages/probe.html`: oml's own, used to see whether a DevTools browser exists.
- `pages/xframe*.html` and `cases/*xframes.json`: oml's own, for iframes of another origin (served on a second port, as
  127.0.0.1 and as localhost).
