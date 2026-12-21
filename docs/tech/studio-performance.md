# Studio metadata benchmark

Measured on macOS arm64 using Release builds immediately before and after the metadata and library changes. Both builds reported oml 2.10.0. To repeat, save the original bridge DLL before building the new one and run the same harness separately against each.

```sh
dotnet run --file tests/bench/StudioMetadata.cs -- "$PWD/studio/src/bin/Release/net10.0/ServiceStudioBridge.dll"
```

The harness invokes the bridge cache and server gate with an in-process provider that waits 100 ms per call. Results are medians of five runs after initialization. Concurrent time covers all three callers. Pull measures only listing and resolving the same list for download. No OML files are transferred.

| Operation | Before (ms) | After (ms) | Foreground calls before → after |
|---|---:|---:|---:|
| Pull metadata | 202.68 | 101.26 | 2 → 1 |
| Three concurrent list refreshes | 303.81 | 101.39 | 3 → 1 |
| Version lookup after idle time | 203.03 | 0.03 | 2 → 0 |

The version scenario invokes the warm-up directly with a single matching module. Warm-up took a median 303 ms for three background requests including the application list. The idle delay is excluded. Prefetch can increase total server work, especially for modules never queried. The harness also checks invalidation, recovery after failure and account isolation.

Separate wall-clock measurements of `oml version` alternated executable order over 15 runs after warm-up. Median startup outside a project went from 124 to 126 ms. Inside a temporary project with monthly updates enabled and no check due, it went from 126 to 133 ms. Small differences include process startup noise.

## Live results

On Service Studio 11.55.102.15, each run used three pairs of fresh and cached module listings followed by three simultaneous `oml studio modules --limit 1 --refresh` processes. Times include CLI startup. The updated bridge was loaded after a Studio restart.

| Wall time in milliseconds | Before | After |
|---|---:|---:|
| Fresh listing, median of three | 1985 | 1348 |
| Cached listing, median of three | 123 | 119 |
| Three concurrent listings, time until all finished | 4231 | 1675 |

The three concurrent processes finished in 1337, 2905 and 4231 ms before the change and 1668, 1675 and 1675 ms afterward. The updated bridge recorded one 1542 ms GetModules request and two coalesced callers. The batch finished 2.53 times as fast (60.4% less elapsed time). This is one live batch per build. Network and server variation can affect timings, especially individual fresh reads. This run did not measure file downloads or prefetch.

### Full application pulls

A saved pre-change CLI and the updated CLI used the same restarted bridge and signed-in environment. The earlier CLI omits the snapshot argument, exercising the fallback download path. Six pulls used separate empty output directories in the order A, B, B, A, A, B. Each downloaded all three modules (5,674,435 bytes total). The SHA-256 digest of each file matched across all six runs.

| CLI | Full pull times (ms) | Median (ms) | Module listings per pull |
|---|---|---:|---:|
| A, previous | 8644, 7171, 6767 | 7171 | 2 |
| B, updated | 6159, 5400, 5658 | 5658 | 1 |

Median elapsed time fell by 1.513 seconds (21.1%). The snapshot reuse counter increased once per updated pull and stayed unchanged for the earlier CLI. Both paths still checked each module's versions and downloaded its file. The saving depends on listing latency and file size. The test used the updated bridge throughout, so it isolates the CLI's use of snapshot reuse. Other server timings varied between runs.

### Live prefetch

Three paired trials used the updated CLI and bridge. Each trial cleared cached metadata before each condition and ran three sequential `oml studio versions` commands, one per module. For the warm condition, an isolated project enabled prefetch and ran `oml studio status` followed by 12 uninterrupted seconds before measurement. Each trial used a different prefix matching the same application to avoid the five-minute per-prefix cooldown. All nine version histories matched their cold counterparts.

| Trial | Cold reads (ms) | Warm reads (ms) | Background server work (ms) |
|---|---:|---:|---:|
| 1 | 3847 | 358 | 3108 |
| 2 | 2708 | 382 | 2968 |
| 3 | 3375 | 358 | 3228 |

Median foreground time fell from 3375 to 358 ms (89.4%). This assumes idle time has already elapsed. The status command took 151–156 ms. After the idle delay the bridge made five requests for modules, applications and three version histories. The cold version commands needed only four requests. Prefetch is useful when the user is already doing something else. Waiting for it deliberately adds latency.

Before the idle detection fix, polling performance about twice per second kept the bridge active until the 30-second prefetch window expired. The updated bridge excludes status requests from foreground activity. The benchmark harness checks that repeated diagnostics preserve the idle interval and a foreground tool ends it.

Live retest after restarting Service Studio 11.55.102.15 with an empty cache and only a project prefix configured succeeded. The CLI polled `oml studio performance` 14 times with a maximum gap of 561 ms. Prefetch finished by 7.119 seconds, warming both lists and three version histories. Reading those histories took 387 ms total with three version cache hits and zero additional server calls. Before the fix, comparable polling yielded zero entries after 30.381 seconds.
