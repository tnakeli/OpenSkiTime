# Factory workflow

## Issue to pull request

```text
issue ──(needs-triage)──> triage ──> proposed work order ──(/factory approve … sha256:…)──> approved
approved ──> developing ──> verifying ──> publishing ──> reviewing ──┬──> awaiting_ci ──> ready (maintainer merges) ──> merged
                ▲                                                    │
                └──────── findings or failed checks (iteration limit)┘
with several VMs: developing ──> publishing ──> checking (verify ∥ review) ──> awaiting_ci
any state ──(/factory revoke)──> cancelled          failures beyond limits ──> blocked (needs-human)
```

1. **Discovery.** Issues labelled `needs-triage` are triaged. With `triage.auto = true`, new issues opened after `triage.since` without factory labels are triaged too. `agent:ignore` excludes an issue. A failing `ci.yml` run on `master` opens one `Master CI failing at <sha>` issue that goes through the same path; no repair starts without approval.
2. **Triage.** When an allowlisted maintainer wrote the issue and nobody else has commented (factory comments excluded), the issue title and text become the work order's `specification`: it is shown in the proposal, frozen by the approved hash, and given to the developer and the reviewer, so the implementation follows exactly what the maintainer wrote. Other issues stay untrusted input that only the triage agent sees. A work order can allow image files (for example icons) by listing their types in `allow_binary_extensions`; without it, binary content in a patch blocks the task. In both cases, a read-only agent assesses the issue (problem, reproducibility, product alignment, value, duplicates, complexity, risk, components, questions) and proposes a minimal work order. The factory validates it, stores it write-once and posts the exact JSON with its SHA-256. `needs_info`, `reject` and `duplicate` recommendations are posted for the maintainer; the factory never closes issues.
3. **Approval.** The maintainer posts a new comment whose entire text is the command shown in the proposal.
4. **Start.** The factory checks the approval and hash again. It waits only while another open task has already changed a file that this work order names explicitly in `allowed_paths`. Folders and changelog files never make a task wait, so tasks in the same folder run in parallel. It then picks a developer family that leaves at least one independent reviewer, creates `factory/ost-NNNN-rR` from the latest `master` with an empty start commit and opens a **Draft PR** as the visible claim.
5. **Develop.** The developer works in the VM on real Windows, builds and runs the relevant tests, and reports in a fixed JSON format. The factory validates the patch; a policy violation blocks the task without retry.
6. **Verify.** In a fresh VM restore the factory applies the patch, restores packages (NuGet only), then builds and runs the full test suite with no network. Changes under `src/OpenSkiTime.Desktop/`, or a work order with `desktop_e2e`, also run the real-window FlaUI suite in the VM's interactive session. When tests fail, the failed tests run again on the commit without the patch in the same VM. If a failed test cannot be selected by name, the whole suite runs again. Failures that also happen there are the environment's, are listed in the ready summary, and do not count against the change. The real-window suite follows the same rule: when it fails, it runs again without the patch, and the failure is the environment's only when the unpatched run fails with the same kind of failure (numbers such as the racer are ignored, because the failure point varies in the VM); the ready summary then says that the suite did not verify the change. A suite that does not compile is never the environment's. When the commit without the patch cannot run the suite at all (it does not build), the failure is the environment's only if it is the same kind of failure that an earlier verification of the same task already established. Only new failures return the work to the developer, with the log as untrusted data. Build-time downloads that the repository caches under `obj/` (the OCR model) come from verified copies in the golden image.
7. **Publish.** The trusted clone applies the patch, re-validates it, commits with a factory-written message (`Work-Order`, `Factory-Run`, `Co-authored-by` trailers) and pushes.
8. **Review.** A reviewer from another model family reviews the exact pushed commit in a fresh VM, with the branch diff as a file, and the factory posts `OpenSkiTime factory review: <family> at <sha>` with its findings. Gemini reviews use file tools only. A new commit invalidates earlier reviews. Valid critical, high or medium findings, or a change request, go back to the developer, up to `max_review_iterations`. A later review by the same family is a follow-up round: it gets its earlier findings and the diff since the commit it reviewed, checks whether each finding is fixed, reviews the new change in full and reports new findings in unchanged code only when they are critical or high.

   **Parallel check.** With more than one VM the order of steps 6 to 8 changes: a policy-valid patch is published to the draft PR first (state `checking`), then verification and the review of the published commit run at the same time in two VMs. Verification tests the whole change since the last commit that passed verification (at first the start of the branch), so a commit that failed is never the baseline that explains a failure away. When both are in, a failed verification returns the work to the developer together with the review findings of the same commit; otherwise the review decides as above. The draft PR is marked ready only after both passed.
9. **CI.** All required checks must pass on the head commit, and the branch must still point at the reviewed commit. A failure goes back to the developer within the same iteration limit; a branch moved outside the factory blocks the task.
   - **Master sync.** While a task waits for CI or for the maintainer, the factory checks every ten minutes whether GitHub reports its pull request as conflicting with master, which happens when another change was merged first. If it does, the factory merges master into the task branch. Changelog files merge with git's union driver, so both sides' entries stay. The merged branch is validated against master like a patch, and the factory pushes it, posts what it did and waits for CI on the new commit. Any other conflict blocks the task for the maintainer.
10. **Ready.** The factory marks the PR ready, labels it `needs-human` and posts a summary naming the developer, the reviewers and the reviewed commit, the manual checks from the work order and proposed learnings. The maintainer merges, requests changes or revokes. Once the pull request is merged, the work order becomes `merged` and the factory stops polling it.

## Commands

Only allowlisted maintainer IDs, as a new, unedited comment on the source issue, with nothing else in the comment:

| Command | Effect |
|---|---|
| `/factory approve OST-0042 revision:1 sha256:<64 hex>` | Approves exactly that presented revision. |
| `/factory revoke OST-0042` | Cancels the work order, also during a run or after the PR is ready. Branch and PR are left as they are. |
| `/factory retriage OST-0042` | Starts triage again (not while a task is active; also after a revoke). |
| `/factory retry OST-0042` | Continues a blocked task from the step that stopped, under its existing approval (attempt counters reset). A proposal that was blocked while waiting for approval goes back to waiting for approval. |
| `/factory propose OST-0042` followed by a ```` ```json ```` block | Presents a maintainer-written revision; it still needs an approve with its hash. |

Rejected approvals from the maintainer get a short reply. Commands from anyone else are ignored and audited.

## Labels

Labels mirror the local state and never authorize anything. Create them once with `factory.py labels --apply`.

| Label | State |
|---|---|
| `needs-triage` | Waiting for triage |
| `needs-info` | Triage asked the reporter for information |
| `needs-approval` | A proposed work order waits for approval |
| `agent:ready` | Approved, queued |
| `agent:working` | Developing, verifying or publishing |
| `agent:review` | Independent review or CI |
| `agent:blocked` | Stopped; see the latest factory comment |
| `agent:ignore` | Never processed |
| `needs-human` | A maintainer action is needed now |
| `priority:P0`–`priority:P3` | Set by the maintainer |

## Families and roles

| Family | Default roles | Notes |
|---|---|---|
| Claude | develop, triage | Not in the AGENTS.md reviewer list. |
| Codex | develop, review, triage | |
| Gemini | review, triage | Add `develop` after the headless edit mode is verified in the VM. |

Reviewers come from `reviewers` (default Codex, Gemini, as in AGENTS.md), never from a family that contributed code to the branch. A change that touches sensitive files (timing, rules, results, persistence, device input, audit) is reviewed by every available independent reviewer; a reviewer that is unavailable (usage limit, budget) is named in the pull request as missing instead of stopping the work. The risk level of a work order is informative and never blocks it. A reviewer is pinned per task and replaced only when it is unavailable (usage limit), never because of its findings. A provider that reports a usage limit is paused for its cooldown, and other families continue. A family that has not yet contributed can be replaced as developer.

## Limits

Per-role timeouts, `max_attempts` per step, `max_verify_failures`, `max_review_iterations`, per-family daily runs and minutes, a global daily run limit, a daily triage limit and a CI wait limit all end in `blocked` (with a comment) rather than a loop. The factory does not invent work: when nothing qualifies it is idle.

## Relation to the AGENTS.md pre-PR review

| AGENTS.md rule | Factory behavior |
|---|---|
| Run builds and tests | Developer runs them; the factory re-runs build and full tests independently; CI is the gate. |
| Review the complete branch diff | The reviewer reviews `factory-base...HEAD` of the exact pushed commit. |
| Independent reviewer: Codex or Gemini; both for timing or persistence | Reviewer pool `codex, gemini`; changes to sensitive files get every available reviewer, and a missing one is named in the pull request. |
| A review counts only if it ended normally with findings or an explicit "none" | Only schema-valid, completed reviews count; interrupted runs are retried. |
| Never change the reviewer because of what it found | Reviewers are pinned; replaced only when unavailable. |
| Name the reviewer and the reviewed commit | Every review comment and the ready summary name both. |
| No PR while Critical/High defects remain | The Draft PR is only a visible claim. It is marked ready only without open critical or high findings. |
| No unrelated changes, secrets, personal data | Enforced by patch validation before publishing. |

## Operating

```text
python factory.py status | agents | queue | history [--work-order OST-0042]
python factory.py pause | resume
python factory.py stop          # finish the current step, then exit
python factory.py stop --now    # cancel the running VM job, restore the VM, exit
```

`start` takes a single-instance lock, restores the VM once at startup (crash recovery) and resumes every task from its persisted state. Each step is repeatable: a publish interrupted after the push is detected through the `Factory-Run` trailer. A run cancelled by `stop --now` does not count as a failed attempt, and GitHub, git transport or network outages never block a work order. Other step errors block a work order only when they repeat on consecutive attempts; a new approval or a re-triage starts the count again.

### Diagnosing a step

`python factory.py replay OST-0042 verify|review [--family codex] [--patch file] [--e2e|--no-e2e]` runs one step of a work order again in the VM, exactly as the pipeline builds it, and saves the outputs and a summary under `staging/replay/`. It changes nothing: no state, attempts, branch, pull request or GitHub comment. `verify` uses the pending patch or, after publication, the branch's whole change on its base commit; `review` refuses a family that contributed code. Agent runs still count against the provider's budget and trigger cooldowns. The factory must be stopped first, because a replay needs the VM; use it to reproduce a blocked step in minutes instead of waiting for the next full pipeline round.

## Learnings

Developers may report learnings; they appear in the ready summary. The maintainer curates useful ones into [learnings.md](learnings.md). Prefer turning a lesson into a regression test, a validation rule or a clearer acceptance criterion over adding prompt text. Changes to trusted instructions (`AGENTS.md`, `factory/prompts`) always go through a normal maintainer-reviewed pull request; the factory cannot make them.
