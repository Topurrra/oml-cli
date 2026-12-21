# macOS support for OML CLI

Target OutSystems 11 Service Studio for Mac first. ODC Studio has a different model.
Start with the [read-only edition](read-only-release.md). Treat offline module analysis
and Studio downloads as separate capabilities. Neither has been validated on a real Mac yet.

## What has been checked

The .NET 10 launcher cross-published on Linux as Mach-O arm64 and x86_64 executables
with the Studio bridge and startup hook built separately. The experiment omitted
`OmlCli.Core` because its vendor references were unavailable. These are development
outputs only. The inventory script passed synthetic missing, incomplete and complete
bundle cases on Linux. The Mac-specific plist and architecture checks still need a Mac.

## Check the installed app first

Use an O11 installation from [OutSystems downloads](https://www.outsystems.com/downloads/).
Pass its actual application path to the inventory script. For example, drag the app from
Finder into Terminal after typing the script name and a space.

```sh
bash scripts/inspect-studio-macos.sh "/Applications/Service Studio.app"
```

The example path is illustrative. The script reports bundle identity, executable and native
library architectures, runtime configuration paths and the eleven loose DLLs referenced by
`src/Core/OmlCli.Core.csproj`. It does not open Studio, read a module or modify the bundle.
Exit 2 means invalid input, 1 means references are missing and 0 means the names were found.
Record the Studio build and architecture with each result. A positive inventory still needs
a load test. If the model is bundled or incompatible, ask OutSystems for a supported reader
or export API. Keep local documentation and analysis of exported data available independently.

## Port in this order

1. **Discover Studio.** Update `src/Shared/Locations.cs` and `Directory.Build.props`.
   Resolve the O11 bundle under /Applications or ~/Applications and support an explicit
   bundle path for multiple installs. Validate the bundle identity and signature before
   loading code. Resolve its executable from CFBundleExecutable and locate the managed,
   plugin and native directories independently. Use the same paths at build and runtime.
   Keep vendor binaries out of the repository and release packages.
2. **Read files offline.** In `src/Program.cs`, update CoreProblem, RequiredRuntimeMajor
   and ServiceStudioContext. The current loader assumes ServiceStudio.runtimeconfig.json,
   Plugins/ServiceStudio, native DLLs and win-<arch>. Resolve the actual runtime configuration,
   managed DLLs and macOS lib*.dylib files, including Skia, from trusted bundle locations.
   Select osx-arm64 or osx-x64 by process architecture. Verify the native slices match.
   Test module inspection, ModelQL, comparison and diagram rendering with a synthetic O11
   fixture. Compare normalized JSON and graph edges with Windows and verify input hashes.
3. **Qualify pull independently.** The bridge uses reflection and a .NET startup hook.
   Confirm the executable name tested by `studio/src/Hook/StartupHook.cs`, the runtime
   version, the vendor's supported integration method and whether a signed Studio build
   permits it. A successful bridge build alone cannot answer these questions. Keep the app
   signed and unchanged. If the hook is unsupported, use a vendor-supported download API
   if available or leave pull unavailable. Never silently substitute a different version.
   The read-only CLI must use an already provisioned pull-only integration. Do not ship
   the existing unrestricted bridge with it.
4. **Verify the filesystem and transport.** Check that the client and bridge agree on the
   per-user data directory, loopback endpoint and owner-only token. Test paths with spaces,
   Unicode names, case-sensitive APFS, symlinks and a denied output folder. Exercise single,
   app and all pulls, interrupted downloads, repeat pulls and preserved local edits.
   Audit SamePath and receipt path normalization before enabling full-edition publishing.
5. **Keep Windows integrations isolated.** Exclude Explorer, registry setup, UI Automation,
   Win32 mouse hooks and the Windows guest sandbox. Keep arbitrary execution disabled until
   equivalent isolation exists. Qualify full-edition apply and publish separately on a
   disposable test environment after the read-only build passes.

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
