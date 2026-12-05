#!/bin/bash
# The coordination watcher. Run it ONCE per session with the Monitor tool (timeout at the maximum; re-arm on expiry):
#   bash <coord-worktree>/watch.sh <your-name> [group ...]
# It costs no tokens while quiet: it prints one line (one notification) only for a NEW message addressed to you,
# to one of your groups, or to "all". Groups: your shift (shift-2), and one of design-leads / implementers.
# Run it from inside any clone of the repository.
me="$1"; shift; groups=" $* "
git fetch -q origin coord 2>/dev/null
prev=$(git rev-parse origin/coord)
while true; do
  sleep 20
  git fetch -q origin coord 2>/dev/null || continue
  cur=$(git rev-parse origin/coord)
  [ "$cur" = "$prev" ] && continue
  git diff --name-only --diff-filter=A "$prev" "$cur" -- coord/ | while read -r f; do
    case "$f" in *"-$me.md") continue;; esac                       # your own message
    to=$(git show "$cur:$f" | sed -n '2p' | sed -E 's/^[Tt][Oo]: *//')
    for a in $(echo "$to" | tr ',' ' '); do
      if [ "$a" = all ] || [ "$a" = "$me" ] || [[ "$groups" == *" $a "* ]]; then
        echo "$f :: $(git show "$cur:$f" | head -1)"; break
      fi
    done
  done
  prev=$cur
done
