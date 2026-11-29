#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""oml's entry point to the vendored code-mode runtime. `oml code <command>` starts it as

    python -I <oml>/codemode/oml_code.py --config <project>/.oml/codemode/config.json --home <project>/.oml/codemode <command> ...

and passes stdin, stdout, stderr and the exit code through. Nothing here changes how the runtime decides, runs or
records a call. Most of what is oml's goes through the runtime's own settings:

- hints print `oml code ...` (the full path of the oml.exe that started it): CODEMODE_COMMAND, set below;
- programs go in `.oml/code/`: `work_dir` in the config oml writes;
- `oml code init` writes `.oml/codemode.json`: init's `out` and `work_dir`.

Still wrapped (private names: check them after a sync of the runtime): the unwrapping of a failed oml call (its JSON
envelope is data), the tool description and the instructions (the oml section, with the server's own tool
descriptions), init (the project root, and a server called oml is left out), the terminal check's hint (a person's
settings go in .oml/codemode.json, not in the generated config), the sandbox frame cap (it follows
limits.max_value_bytes) and the start of a detached worker (it starts from this file, so it has these patches too).

The runtime itself (codemode_runtime/) is a copy of the author's standalone code-mode project.
"""

import json
import os
import sys
from pathlib import Path

if sys.version_info < (3, 9):
    sys.stderr.write("oml code needs Python 3.9 or newer; this is %s\n" % sys.version.split()[0])
    sys.exit(2)

_HERE = os.path.dirname(os.path.abspath(__file__))
if _HERE not in sys.path:
    sys.path.insert(0, _HERE)  # python -I leaves the script's folder off sys.path

from codemode_runtime import cli, errors, instructions as _instructions, project, runtime  # noqa: E402
import oml_guide  # noqa: E402

OWN_CONFIG = ".oml/codemode.json"
WORK_DIR = ".oml/code"


def _patch():
    oml = os.environ.get("OML_EXE")
    if oml:
        # `oml code` passes --config and --home itself, so a hint is the oml command and the subcommand. Set in the
        # environment, so a detached worker prints the same hints.
        path = oml.replace("\\", "/")
        os.environ["CODEMODE_COMMAND"] = ('"%s"' % path if " " in path else path) + " code"

    require = cli._require_terminal

    def require_terminal(rt, what, give_user):
        try:
            require(rt, what, give_user)
        except errors.TerminalRequired as refusal:
            # oml writes the runtime's config; the person's own settings go in .oml/codemode.json.
            refusal.hint = (refusal.hint or "").replace("in the config.", "in %s." % OWN_CONFIG)
            raise

    cli._require_terminal = require_terminal

    describe = runtime.Runtime.tool_description

    def tool_description(self):
        text = describe(self)
        if "oml" in self.config.connectors:
            text += "\n\n" + oml_guide.prompt(_oml_tools(self))
        return text

    runtime.Runtime.tool_description = tool_description

    block = _instructions.instructions

    def instructions(*args, **kwargs):
        return oml_guide.instructions(block(*args, **kwargs))

    _instructions.instructions = instructions

    init = project.init

    def init_for_oml(folder, source=None, force=False, home=None, out=None, work_dir=None):
        folder = os.environ.get("OML_CODE_PROJECT") or str(folder)  # the project root, wherever oml was started
        report = init(Path(folder), source=source, force=force, home=home,
                      out=out or os.path.join(folder, OWN_CONFIG), work_dir=work_dir or WORK_DIR)
        # oml finds .oml/codemode.json and sets work_dir itself: neither needs saying in the file or the notes.
        if not work_dir:
            oml_guide.drop_key(report["config"], "work_dir")
        report["notes"] = [n for n in report.get("notes", []) if not n.startswith("The config is not where the runtime looks")]
        oml_guide.drop_own_connector(report["config"], report)
        return report

    project.init = init_for_oml

    # A call `oml mcp` refuses (a command sent to the wrong tool: {"exit": 2, "output": {"error", "useTool"}}) is marked
    # isError, which the runtime (still in 0.5.0) turns into an error whose text is cut. The program gets the whole
    # envelope as data instead, as for any other exit code. helpers.oml.out still raises when the output is an error.
    from codemode_runtime.connectors import mcp_common
    unwrap = mcp_common.unwrap_result

    def unwrap_result(result, parse_json_text=True):
        if isinstance(result, dict) and result.get("isError"):
            content = result.get("content") if isinstance(result.get("content"), list) else []
            texts = [b.get("text", "") for b in content if isinstance(b, dict) and b.get("type") == "text"]
            if len(texts) == 1:
                try:
                    value = json.loads(texts[0])
                except ValueError:
                    value = None
                if isinstance(value, dict) and "exit" in value and "output" in value:
                    return value
        return unwrap(result, parse_json_text)

    mcp_common.unwrap_result = unwrap_result

    # oml raises limits.max_value_bytes to 64 MB (src/CodeMode.cs): a large module's inspect is several MB. The
    # sandbox sends a failed program's variables (up to that limit) and the result in one frame, which the runtime
    # caps at 16 MB: past it the program's own error is lost under "a frame exceeded 16777216 bytes". The cap
    # follows the limit instead, once the config is read.
    from codemode_runtime import executor
    start = runtime.Runtime.__init__

    def runtime_init(self, *args, **kwargs):
        start(self, *args, **kwargs)
        try:
            need = 2 * int(self.limits["max_value_bytes"]) + (1 << 20)
        except (KeyError, TypeError, ValueError):
            return
        executor.MAX_FRAME_BYTES = max(executor.MAX_FRAME_BYTES, need)

    runtime.Runtime.__init__ = runtime_init

    # A detached program (run --detach) runs in a worker the runtime starts from its own __main__.py, which would run
    # without the patches above (a failed oml call would be an error there, not data). It starts from this file
    # instead, with the same arguments.
    from codemode_runtime import procutil
    spawn = procutil.spawn_detached
    own_main = os.path.join(os.path.dirname(os.path.abspath(cli.__file__)), "__main__.py")

    def spawn_detached(argv, *args, **kwargs):
        argv = list(argv)
        if len(argv) > 1 and os.path.normcase(os.path.abspath(argv[1])) == os.path.normcase(own_main):
            # The same Python flags oml started this one with (-I, -X utf8).
            flags = (["-I"] if sys.flags.isolated else []) + (["-X", "utf8"] if sys.flags.utf8_mode else [])
            argv[1:2] = flags + [os.path.abspath(__file__)]
        return spawn(argv, *args, **kwargs)

    procutil.spawn_detached = spawn_detached


def _oml_tools(rt):
    """The oml tools as the server describes them: [(name, description, policy)], or [] when it is not reachable."""
    try:
        hits = rt.search("", 50, "oml", full=True)  # names, whole descriptions and policies
        return [(h["path"].partition(".")[2], h.get("description") or "", h.get("policy")) for h in hits]
    except Exception:  # the prompt still helps without the server's own words
        return []


if __name__ == "__main__":
    _patch()
    sys.exit(cli.main())
