# Review with Gemini 4 Neon

The pre-PR review procedure in the root `AGENTS.md` names Gemini 4 Neon as one of the two independent reviewers. This is how to run it.

Run it in a fresh clone outside the working directory, never in the working directory itself. Needs `agy` (`winget install Google.AntigravityCLI`) signed in once interactively.

1. Clone the branch and write the diff to a file: `git clone --no-hardlinks --branch <branch> <repository> <copy>`, then in the copy `git diff origin/master...HEAD > branch.diff`. Check that the diff is not empty.
2. In the copy run `agy -p "<prompt>" --mode plan --sandbox --model gemini-4-neon-high --print-timeout 25m --new-project`. Never use `--dangerously-skip-permissions` here; the factory's isolated VM is the only place where a less restricted mode may be configured (see [factory/workflow.md](factory/workflow.md)).
3. The prompt says: read AGENTS.md and its code review priorities; review `branch.diff` and the code it touches; report only defects the branch introduces, with severity P0–P3, file and line, a failing scenario and why the tests miss it, or "No defects found."; change no files; **use only the file viewing and search tools, never the terminal** (a denied command ends the headless run with exit code 0 and no answer).
4. Check that the answer is not empty and that `git status` in the copy shows only `branch.diff`.
