# Install oml

[Back to the guide](README.md)

Install oml and check that your PC is ready.

## You need

- Windows x64.
- Service Studio 11. oml uses its model files, so it must be installed on the same PC.
- The .NET 10 runtime. Service Studio 11.55.94 and later install it.
- Python 3.9 or newer, only for [code mode](code-mode.md).

## Install from the release zip

1. Download `oml-<version>-win-x64.zip` from [Releases](https://github.com/Topurrra/oml-cli/releases) and unzip it.
2. Add its `bin` folder to your user `PATH` (Windows Settings, then Environment Variables).
3. Open a new PowerShell window and run:

```powershell
oml version
oml doctor
```

`oml version` prints the oml version, the Service Studio build it found and the .NET runtime. `oml doctor` checks the setup and tells you what to fix, one line per problem.

## Install as a .NET tool

If your team hosts the oml package in a folder or an internal feed:

```powershell
dotnet tool install --global oml --add-source <folder-or-feed>
dotnet tool update --global oml --add-source <folder-or-feed>
```

The second line upgrades.

**Repeated commands are fast only with the zip.** With the zip, commands that read modules run in warm background workers and take about 0.1 s after the first one. The dotnet tool does not start these workers yet, because its package has no `oml.exe`, which the workers need. With the tool, each such command pays Service Studio's 2 to 5 s start.

## Check a fresh install

```powershell
oml doctor --install --text
```

This checks .NET, whether the `oml` on your PATH is the one you mean, Service Studio, the Service Studio add-on, Python, and whether `oml mcp` starts. It changes nothing. Each problem line says the one fix.

## What you see

Lines start with `[ok]` or `[warn]`. A warning about Service Studio's MCP server is normal until you start that server: you only need it for `publish` and `references` (see [Service Studio](service-studio.md)).

## If it fails

- `oml` is not recognized: the `bin` folder is not on PATH, or you did not open a new window. `oml doctor` prints the exact `$env:PATH` line for the current session.
- Two copies of oml: `where.exe oml` lists them. The first one wins. `oml doctor --install` warns when the one on PATH is not the one you ran.
- More fixes: [Troubleshooting](troubleshooting.md).

Next: [Getting started](getting-started.md).
