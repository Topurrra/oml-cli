"""Run with the Developer and Analyst executable paths, in that order."""
from pathlib import Path
import os
import subprocess
import sys
import tempfile

instructions = {1: "CLAUDE.md", 2: ".github/copilot-instructions.md", 3: "AGENTS.md",
                4: "GEMINI.md", 5: ".cursor/rules/oml.mdc", 7: "QWEN.md"}
hooks = {1: ".claude/settings.local.json", 2: ".github/hooks/oml.json",
         3: ".codex/hooks.json", 4: ".gemini/settings.json"}
dev, analyst = map(Path.resolve, map(Path, sys.argv[1:]))
with tempfile.TemporaryDirectory() as temp:
    root = Path(temp).resolve()
    for exe in (analyst, dev):
        def run(*args, answers="", ok=True):
            result = subprocess.run([exe, *args], cwd=root, capture_output=True, input=answers,
                                    text=True, timeout=60, env=dict(os.environ, PATH=str(root)))
            assert (result.returncode == 0) == ok, (args, result.stdout[:1000], result.stderr[:300])

        for trial, pick in enumerate([*range(8), 3]):
            name = f"workspace-{exe == dev}-{trial}".lower()
            project = root / name
            supported = {1, 2, 3} if exe == analyst else set(hooks)
            selected = set(instructions) if pick == 6 else {pick}
            enabled = selected & supported
            answers = [name, "Shop_"] if exe == analyst else [name, "", "", "Analyst"]
            answers.append(str(pick))
            if enabled:
                decline = trial == 8
                answers.append("n" if decline else "y")
                if decline:
                    enabled.clear()
            options = [] if exe == analyst else ["--no-doctor", "--no-library"]
            run("create", "--ask", *options, answers="\n".join(answers + ["y", ""]))
            for phase in ("create", "refresh"):
                if phase == "refresh":
                    run("project", "refresh", "--dir", str(project))
                assert (project / "skill/SKILL.md").is_file()
                for files, wanted in [(instructions, selected), (hooks, enabled)]:
                    for key, file in files.items():
                        assert (project / file).exists() == (key in wanted), (exe, phase, pick, file)
        run("create", "--ask", answers="cancelled\n", ok=False)
        assert not (root / "cancelled").exists()
print("Both wizards passed agent selection, hooks, refresh and cancellation.")
