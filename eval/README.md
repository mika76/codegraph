# Evaluating what agents are told

The MCP server's instructions and tool descriptions, and the skills in `claude-setup/`, are prompts: a change to
them can make an agent answer better, worse or at a different cost, and reading the text does not tell which.
This folder holds a small, repeatable check: the same questions with known answers, asked through the MCP server
by several models, once per **variant** (one `codegraph.exe`, e.g. the build before and after a change).

## What is where

| Path | In git | What |
|---|---|---|
| `run-eval.ps1` | yes | Runs the questions and scores the answers. |
| `questions.example.json` | yes | The shape of a questions file, with neutral names. |
| `local/questions.json` | no | Your questions: real names from your own graph. |
| `local/results/<date>-<what>/` | no | One pass: `runs/*.json` (raw answers with turns, tokens, cost), `scores.csv`, `summary.md` and a `report.md` you write. |

`local/` is git-ignored because questions and answers name your own code.

## A pass

1. **Questions.** Six to ten, each with an answer you checked in the graph *and* the source, covering different
   tools: who writes a table, the chain behind an API endpoint, a name that matches several things, totals from
   `impact`, mentions the graph could not link, whether the graph is stale. `expect` lists the strings a correct
   answer must contain (case and `\` vs `/` are ignored). Avoid an expected string that is part of a wrong answer
   too. Note in `checked` how you verified it; answers that move with the repos (staleness) need refreshing.
2. **Variants.** Build the "before" exe in a worktree of the older commit
   (`git worktree add .claude/worktrees/eval-old <commit>`, then `.\publish.ps1` there). The "after" exe is
   `.\publish\codegraph.exe`. Both serve the same `codegraph-out\graph.json`, so only the text differs.
3. **Run** (PowerShell 7, from the repository root):

   ```powershell
   ./eval/run-eval.ps1 -Questions eval/local/questions.json -Out eval/local/results/2026-01-31-what-changed -Variants @{ old = '.claude\worktrees\eval-old\publish\codegraph.exe'; new = '.\publish\codegraph.exe' }
   ```

   Each run is a headless `claude -p` in an empty folder with only the codegraph MCP server and its read-only
   tools (no `remember`, no file or shell tools, no `CLAUDE.md`, no skills), so the server's own text is what is
   compared. Finished runs are kept: running the command again only does what is missing. `-Models`, `-Only`
   (question ids), `-Parallel` and `-MaxUsd` (per run) narrow or widen it; `-ScoreOnly` scores again.
4. **Read the wrong answers** before believing a score (`runs/<question>__<variant>__<model>.json`, field
   `result`): the expectation may be too strict, or the question unclear.
5. **Write `report.md`** in the pass's folder: what changed between the variants (commits), the summary table,
   what the wrong answers had in common, and what you decided. Later passes are compared with it.

## Reading the numbers

- One run per cell says little: models vary from run to run. Compare a variant over all questions, and repeat a
  pass (a new output folder) before acting on a small difference.
- Cost and turns usually move before correctness does. Judge a change on both.
- Every run uses real quota. Six questions x two variants x three models is 36 runs.
- Runs call `claude` with your own sign-in. Another vendor's agent can be compared the same way by hand, but its
  runs send your questions and the code it reads to that vendor.
