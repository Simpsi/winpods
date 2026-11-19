# Dispatcher loop

The main Claude Code session acts as **dispatcher**. Developers are subagents with a fixed role
(`.claude/agents/*.md`). GitHub is the task board.

## Labels

`area:core` · `area:windows` · `area:ui` · `area:driver` · `area:ci` · `contract` · `priority:high` ·
`in-progress` · `blocked` · `review`

## One iteration

1. **Sync**: `git fetch`, `git checkout main && git pull`.
2. **Harvest**: for every open PR — `gh pr checks <n>`.
   - green → read the diff, check it stays in its area and matches the contract → `gh pr merge <n> --squash --delete-branch`.
   - red → read the failing log (`gh run view --log-failed`), send the error to the developer who owns it
     (SendMessage if still alive, otherwise a new developer agent on that branch with the log).
   - merge conflict → developer rebases on `main`.
3. **Plan**: list open issues without `in-progress`/`blocked`. Pick at most **one per area**, `priority:high` first,
   respecting dependencies noted in the issue body. If the backlog has < 3 ready issues, write new ones from
   `docs/ROADMAP.md` (small, testable, one area each).
4. **Dispatch**: label the issue `in-progress`, spawn the matching developer agent (background, `isolation: worktree`)
   with: issue number + body, branch name, acceptance criteria, and "open a PR with Closes #n".
5. **Review UI**: after a UI PR merges, schedule a `ui-reviewer` pass (ui-ux-designer skill) that files findings as issues.
6. **Report**: one short status line (merged / in review / dispatched / blocked).

Rules: never more than 3 developers at once; never two agents in the same area; contract changes are done by the
dispatcher itself in a dedicated PR before dependent work is dispatched.
