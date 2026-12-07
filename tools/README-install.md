# oml test package: install by hand, try it as a plugin

For a Windows PC with no repository and no build. Every step is one command. Run them in PowerShell, from the folder you unzipped.

What is in the folder: `oml\` (the program), `plugin\` (the plugin for GitHub Copilot and Claude Code), `install.ps1`, this file.

## 1. Install oml

See what it will do first (changes nothing):

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -DryRun
```

Install (copies to `%LOCALAPPDATA%\Programs\oml`, adds that folder to your user Path, checks the .NET 10 runtime):

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

Options: `-Target <folder>` another place, `-NoPath` leaves your Path alone. Running it twice is safe.

If it says the .NET 10 runtime is missing:

```powershell
winget install Microsoft.DotNet.Runtime.10
```

Open a NEW terminal, then check:

```powershell
oml version
```

Service Studio 11 is needed only for commands that open a module (`inspect`, `describe`, `apply`, ...). `oml doc`, `oml memory`, the plugin and its helper agents work without it. `oml code` (Python programs over many oml calls) needs Python 3.9 or newer (`py -3 --version`).

### Another way: as a .NET global tool (the `.nupkg`, if it came with the zip)

```powershell
dotnet tool install --global oml --add-source <folder with oml.<version>.nupkg>
```

It needs the .NET 10 SDK or runtime. Update with `dotnet tool update --global oml --add-source <folder>`. The plugin below works the same way: `oml mcp` is on PATH.

## 2. Use it as a plugin in Claude Code

Register the folder as a marketplace, then install (replace the path if you used `-Target`):

```powershell
claude plugin marketplace add "$env:LOCALAPPDATA\Programs\oml\plugin"
claude plugin install oml@oml-local
```

Or for one session only, without installing:

```powershell
claude --plugin-dir "$env:LOCALAPPDATA\Programs\oml\plugin\oml"
```

Check inside Claude Code: `/mcp` lists `plugin:oml:oml`, `/agents` lists `oml-parser`, `oml-search`, `oml-memory`, `oml-codemode`, and the skill is `outsystems-oml`. After a change run `/reload-plugins`.

## 3. Use it as a plugin in GitHub Copilot (CLI)

```powershell
copilot plugin marketplace add "$env:LOCALAPPDATA\Programs\oml\plugin"
copilot plugin install oml@oml-local
```

Or straight from the folder:

```powershell
copilot plugin install "$env:LOCALAPPDATA\Programs\oml\plugin\oml"
```

Check: `copilot plugin list`.

## 4. Let the installer do step 2 and 3 (optional)

It first copies every Claude Code and Copilot config file it may touch to `<Target>\backup-<time>`, then runs the commands above for each tool that is installed:

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1 -RegisterPlugin -DryRun
powershell -ExecutionPolicy Bypass -File .\install.ps1 -RegisterPlugin
```

## 5. Make your own plugin folder (team rules, extra skills and agents)

The `plugin\` folder is what `oml plugin export` writes. To include your team rules (`oml team-rules`), a folder of extra skills and a folder of extra agents:

```powershell
oml plugin export --out "$env:USERPROFILE\oml-plugin\oml" --marketplace "$env:USERPROFILE\oml-plugin" --skills <skills folder> --agents <agents folder>
```

It prints the commands to register it. It never overwrites an earlier export unless you add `--force`.

## Uninstall

The plugin (only the tools you registered it in):

```powershell
claude plugin uninstall oml@oml-local
claude plugin marketplace remove oml-local
copilot plugin uninstall oml
copilot plugin marketplace remove oml-local
```

oml itself: delete the install folder, and take it off your user Path (Windows Settings, search "environment variables", Path, remove the oml line; `<Target>\path-backup.txt` holds the old Path):

```powershell
Remove-Item -Recurse -Force "$env:LOCALAPPDATA\Programs\oml"
```

If you installed the global tool: `dotnet tool uninstall --global oml`.

oml keeps its own notes in `%LOCALAPPDATA%\oml-cli` (usage log, company skills). Delete that folder too for a clean machine.
