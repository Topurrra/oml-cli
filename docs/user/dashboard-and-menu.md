# Dashboard and menu

[Back to the guide](README.md)

Using the read-only edition? Follow the [analyst guide](analyst.md) for setup, dashboard prompts and examples. The steps below use the developer edition.

Choose the dashboard to explore a project in your browser or the terminal menu to run a command and see its flags.

## The dashboard

```powershell
oml dashboard
```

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

Run `oml menu` in a terminal. Use Up and Down to move, Enter to run a task and Esc to go back. The menu shows the exact command before it runs, so you can use it later in a script.

## Explorer right-click entries

```powershell
oml menu explorer
oml menu explorer --status
oml menu explorer --remove
```

Adds right-click entries for the current Windows user: fonts to WOFF2, image tools, actions for `.oml` files (OpenAPI, dashboard) and an architecture report for folders. No admin rights. This changes your Windows shell settings, so it runs only when you ask.

## Troubleshooting

- The page does not open: run `oml dashboard --no-open` and open the printed address yourself.
- Settings do not save: pick a project first. Settings are saved in a project's own `.oml/oml-config.json`.
- A command you want is a gated one (install, publish, pull): the dashboard shows the command and you run it yourself. See [Config and gates](config-and-gates.md).

Continue with [Config and gates](config-and-gates.md).
