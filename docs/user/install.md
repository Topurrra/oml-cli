# Install oml

[Back to the guide](README.md)

Install oml on Windows and check that it can find Service Studio. Choose the ZIP for a manual install or the .NET tool if your team maintains a package feed.

## You need

- Windows x64.
- Service Studio 11. oml uses its model files, so it must be installed on the same PC.
- The .NET 10 runtime. Use `oml doctor --install --text` to check what is available.
- Python 3.9 or newer if you plan to use [Code Mode](code-mode.md).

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

The first read may take a few seconds. If subsequent reads are also slow, run `oml warm` to check worker availability.

## Check a fresh install

```powershell
oml doctor --install --text
```

This checks .NET, whether the `oml` on your PATH is the one you mean, Service Studio, the Service Studio add-on, Python, and whether `oml mcp` starts. It changes nothing. Each problem line says the one fix.

## Read the result

Read the `[warn]` lines first. A warning about Studio’s MCP server does not block local reads. See [Service Studio](service-studio.md) before using live commands.

## Troubleshooting

- If PowerShell cannot find `oml`, open a new window and run `where.exe oml`. Check that the extracted `bin` folder is on your user `PATH`.
- Two copies of oml: `where.exe oml` lists them. The first one wins. `oml doctor --install` warns when the one on PATH is not the one you ran.
- More fixes: [Troubleshooting](troubleshooting.md).

Continue with [Getting started](getting-started.md).
