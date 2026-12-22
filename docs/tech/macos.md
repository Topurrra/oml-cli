# OML CLI on macOS

The development build supports local OutSystems 11 modules. It was tested on Apple
silicon with Service Studio 11.55.102.15, SDK 11.0.101 and .NET runtime 10.0.16.
Use an SDK and runtime matching the architecture of the inner Studio app.
ODC Studio uses a different model.

## Build and run

From the checkout root, run these commands in Terminal.

```sh
dotnet build src/OmlCli.csproj -c Release
export PATH="$PWD/src/bin/Release/net10.0:$PATH"
oml version
oml doctor --text
oml inspect tests/golden/fixtures/a.oml --stats --own
oml query tests/golden/fixtures/a.oml 'Root { Entities { Name } }'
```

The query returns Customer and Order. The first model command runs a self-test.
Studio can stay closed for offline inspection, validation, staged edits and review.
Run the test suite with `dotnet run --project tests/OmlCli.Tests -c Release`.

The default app is `/Applications/ServiceStudio.app`, with a fallback to
`~/Applications/ServiceStudio.app`. For another installation, set the absolute
path before building and keep it set when running oml. Use only a trusted O11
bundle because the CLI loads its assemblies and runs its tools.

```sh
export OML_STUDIO_APP="/Volumes/Tools/ServiceStudio.app"
bash scripts/inspect-studio-macos.sh "$OML_STUDIO_APP"
```

Inside the outer launcher, the CLI uses
`Contents/Resources/app/ServiceStudio.app/Contents/MacOS`, the adjacent XML
`Info.plist`, the managed plugins, native dylibs, Node and the architecture-specific
ModelQL executable. Vendor libraries stay in the app.

## Local package

Run `bash scripts/package-macos.sh` on the target Mac. The script checks the inner
Studio signature and architecture, builds a framework-dependent CLI and runs
fixture checks. It writes an archive and checksum under `dist`. On Apple silicon,
extract into an empty directory and add its bin folder to the shell path.

```sh
cd dist
shasum -a 256 -c oml-osx-arm64.tar.gz.sha256
mkdir -p local
tar -xzf oml-osx-arm64.tar.gz -C local
export PATH="$PWD/local/bin:$PATH"
oml doctor --install --text
```

## Remaining qualification

This is a full CLI development build with local write commands. It includes the
Studio bridge and is unsuitable for distribution as a read-only edition.
Code Mode needs Python 3.9+ on PATH and /usr/bin/sandbox-exec. Run `oml code doctor`
in a developer workspace, then try `echo 'return 6 * 7' | oml code run - --json`.
The native host and the Python host used by serve launch restricted Python guests.
Use OML helpers for project reads. The guest cannot directly read workspace files,
write files, start other programs or connect to the network. The host still applies
its own tool permissions. Custom guest commands are unsupported on Mac. If the
platform sandbox is unavailable, use direct OML commands.
Explorer, Start menu integration, Windows UI Automation and the Windows MCP
parent-process approval check are unavailable. Launch approval remains required.

The launcher targets the inner Studio executable. Live integration still requires
an interactive test of `oml studio start` and `oml studio` with an authorized
test account. Check the startup hook and the loopback connection, then verify
single and bulk pulls, local edit preservation, publishing and recovery on a
disposable environment. Leave Studio signed and unchanged. The separate
read-only edition needs an independently restricted bridge.

## Distribution and acceptance

Replace the win-x64 assumptions in `release.ps1` with a platform and edition matrix.
Use separate staging directories and checksums. Package an executable named `oml`, preserve
its executable mode and omit Windows launchers. Start with framework-dependent .NET 10
builds. On Mac runners sign the binaries with Developer ID, notarize the distribution, and
test the downloaded archive under Gatekeeper on a clean account. Run each architecture
against a matching supported Studio installation before advertising it. An Intel launcher
alone does not establish that a compatible Intel Studio exists.

| Gate | Pass condition |
| --- | --- |
| Launcher | Native version, help and offline documentation work without Studio |
| Core | Matching model and plugin assemblies load, fixture and diagram checks pass |
| Pull | Authorized bridge downloads the expected versions and makes no write calls |
| Read-only edition | Forbidden operations fail through all exposed entry points |
| Full edition | Separate approvals, backups, file changes and publish recovery pass on Mac |

See [.NET runtime identifiers](https://learn.microsoft.com/en-us/dotnet/core/rid-catalog)
and [Apple notarization](https://developer.apple.com/documentation/security/notarizing-macos-software-before-distribution).
