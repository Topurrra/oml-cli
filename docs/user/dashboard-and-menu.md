# Dashboard and menu

[Back to the guide](README.md)

Use oml without remembering flags: a local web page, and a menu in the terminal.

## The common case

```powershell
oml dashboard
oml menu
```

## The dashboard

`oml dashboard` opens a web page in your browser. It listens on `127.0.0.1` only, with a random key, so only your PC can reach it. It does not install, publish or approve anything.

What you find, by menu group:

| Group | Pages |
|---|---|
| Start | Home: setup status, commands run today, programs waiting for your approval, what changed since you last looked. |
| Your module | Modules (explorer), Check, Impact, Architecture. Reports for the module you pick. |
| Agents | Ready prompts and Change walkthrough; Activity (what agents ran, the last session); Learned (lessons from the usage log). |
| Environment | Watch: the reports of `oml watch`. |
| Tools | Small developer tools: JSON, Base64, URL, regex, diff, contrast, image and font converters, and more. |
| Settings | Every project setting, each saved at once with `oml config set`. |

Options: `--module <file.oml>` opens with a module chosen, `--port N` picks a port, `--no-open` prints the address and opens no browser.

A **change walkthrough** shows an agent's change with call stacks, flows, links to elements and the review, and lets you write comments to send back. Start it from a Markdown file the agent wrote:

```powershell
oml dashboard --change changes\walkthrough.md
```

## The menu

`oml menu` opens a keyboard menu in the terminal: Up and Down to move, Enter to run, Esc to go back. Before it runs a task it prints the exact `oml` command, so you learn the commands as you go. `oml menu explorer` is for browsing a module's structure. Agents never use the menu.

## Explorer right-click entries

```powershell
oml menu explorer
oml menu explorer --status
oml menu explorer --remove
```

Adds right-click entries for the current Windows user: fonts to WOFF2, image tools, actions for `.oml` files (OpenAPI, dashboard) and an architecture report for folders. No admin rights. This changes your Windows shell settings, so it runs only when you ask.

## If it fails

- The page does not open: run `oml dashboard --no-open` and open the printed address yourself.
- Settings do not save: pick a project first. Settings are saved in a project's own `.oml/oml-config.json`.
- A command you want is a gated one (install, publish, pull): the dashboard shows the command and you run it yourself. See [Config and gates](config-and-gates.md).

Next: [Config and gates](config-and-gates.md).
