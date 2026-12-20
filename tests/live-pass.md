# Service Studio integration checks

Use these checks when a change affects the launch guard, publishing, version history or tab management. The automated tests use stand-ins for these interactions. Run live checks only with an authorized test account, disposable modules and approval to publish to the test environment. Record the build numbers and results in the team’s test report.

## Launch guard

1. With Service Studio running, note its process ID and window count. Open a test module through the CLI. Confirm it opens as a tab in the existing window without starting a second process. Repeat with a batch of three or more approved test modules.
2. Repeat while Studio is busy or showing a dialog. The CLI should use the existing instance or time out without starting another instance.
3. Close Studio after saving your work. Open a test module through the CLI. Confirm one start in `%ProgramData%\oml-cli\oml-studio-launch.txt` and one new Studio process.

Check [the safety gates](../docs/tech/safety-and-gates.md) before testing changes to launch limits or approvals.

## Publishing and version history

- Verify that an agent without a permit cannot publish. For an authorized test with `oml studio permit`, check that the permit log records the operation and that Studio reuses its existing window.
- Publish an approved change and check `oml studio versions <Module>` without `--refresh`. The newest version should appear immediately. If Studio skips an unchanged upload, confirm the message explains why.
- When the CLI returns a cached version list, check the reported age against the time of the last refresh.

## Tab management

With Studio running and no module open, check that `oml studio tabs` reports the window and `oml studio focus` brings it forward. A request to close a module that is not open should return exit code 2.
