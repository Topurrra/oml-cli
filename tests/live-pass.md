# Live pass: what only a real Service Studio can show

The regress units use stand-ins (a fake launcher, a copy of ping.exe named ServiceStudio.exe, the Studio mock). These
claims rest on Service Studio itself and are checked by hand, on the test account, before a release that touches them.
Write the date, the Service Studio build and the result after each line.

## Launch guard (src/Shared/Studio/StudioLaunch.cs)

1. A .oml file opened while Service Studio already runs opens in that Service Studio, in no new window and no new
   ServiceStudio.exe process. Rule 3 counts nothing for such an open, so the guard rests on this claim. Check: start
   Service Studio, note its process id (`Get-Process ServiceStudio`), run `oml publish <module>.oml` from your own terminal,
   and confirm that the module opens as a tab of the same window and that no second ServiceStudio.exe appears. Repeat with
   a batch publish (`oml publish --in <folder> --order <order.json>`) of 3 or more modules.
   - 2026-12-04, Service Studio 11.55.99.65464, 2.4.0 (b7cf207): single file passed. `oml references JsLab-copy.oml`
     (same open path as publish: Studio.cs OpenFile) from the user's terminal with Studio running (pid 9340, 1 window,
     3 tabs) opened JsLab as a 4th tab of that window; still one ServiceStudio.exe (pid 9340), 1 window. A file whose
     module name was already open was refused before any open.
   - 2026-12-04, same build: batch passed. `oml publish --in <folder> --order <order.json>` of Oml222Flows, Oml222Theme,
     Oml222Trad (fresh `oml studio pull --app`, order from `oml architecture --publish-order`) from the user's terminal,
     Studio running with no tab open (pid 9340): 3 of 3 published (server versions 2, 4, 2), the three opened as tabs
     of the one window, still one ServiceStudio.exe (pid 9340). The same command from an agent shell was refused (exit
     2) before anything opened.
2. The same while Service Studio is busy (a publish running) or shows a dialog: the file still goes to the running
   instance, or oml waits and times out; a second instance never starts.
3. A first open with no Service Studio running starts one and counts one start in the launch record
   (%ProgramData%\oml-cli\oml-studio-launch.txt).

Not live, by design: the project setting outsystems.openWaitSeconds shortens rule 2's hold and the hidden --open-with option picks the folder rule 3 looks
in; release builds read both (see "What is not caught" in src/Shared/Studio/StudioLaunch.cs).

## Publish record and studio permit (2026-12-04, Service Studio 11.55.99.65464, o24-int 2deb63a, add-on with forgetKept)

- An agent's publish under `oml studio permit` (test account) opened the file in the running Service Studio (one
  process, pid 29100), counted 1 launch and wrote the permit log line. Passed.
- A successful publish carries no version-0 warning (an unchanged file: "upload skipped", the true warning). Passed.
- After publishing Oml222Trad v3, `oml studio versions Oml222Trad` without --refresh showed v3 (forgetKept dropped the
  list kept from before the publish). Passed. A kept list now says its real age (31 s with cacheNote, was 0). Passed.
- `oml studio tabs`, `focus` and `close` with Service Studio running and no tab open: exit 0 with windows 1; focus
  brings the empty window forward; close of a module not open exits 2. Passed (two text bugs noted: no `"tabs": []`
  key; the close message ends with "Close its tab").
