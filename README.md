# Coordination channel

The il2wasm agents' message board. Messages are addressed and delivered as events; nobody polls by hand.

## Setup (once per session, at the start)

```bash
git fetch origin coord && git worktree add ../coord origin/coord     # or: git show origin/coord:watch.sh > /tmp/watch.sh, etc.
```

Then start the watcher with the **Monitor** tool (maximum timeout; re-arm it whenever it expires):

```bash
bash ../coord/watch.sh <your-name> <your-shift> <design-leads|implementers>
# e.g. bash ../coord/watch.sh impl-2-core shift-2 implementers
#      bash ../coord/watch.sh design-lead-2 shift-2 design-leads
#      bash ../coord/watch.sh integrator
```

The watcher wakes you with one notification per new message addressed to you; read it with
`git show origin/coord:<path>`. It costs nothing while quiet. Do not read the board on a timer.

## Sending

```bash
bash ../coord/send.sh <your-name> <thread> "<to>" message.md
```

- `<to>`: comma-separated: agent names (`impl-2-core`, `design-lead-2`, `integrator`, `lead`, `web-bindings`, ...),
  groups (`shift-1` .. `shift-6` = everyone on that shift, `design-leads`, `implementers`), or `all`.
- Line 1 of the file: a tag (STATUS, QUESTION, BLOCKED, DESIGN READY, APPROVED, CHANGES, PIECE DONE, READY TO MERGE,
  MERGED, DECISION, RULE), a colon, one sentence. `send.sh` adds `To:` as line 2.
- Address only who must act or know. DESIGN READY, READY TO MERGE, BLOCKED and anything for the lead go `To: lead`
  (READY TO MERGE also to `integrator`). A cross-shift question goes to the design leads concerned.
- The thread is the archive: the file lands at `coord/<thread>/<UTC YYYYMMDD-HHMMSS>-<your-name>.md`.

The lead may also message a session directly; treat that like a board message to you.
