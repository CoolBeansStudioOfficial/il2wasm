#!/bin/bash
# Send one message:  bash <coord-worktree>/send.sh <your-name> <thread> "<to>" <message-file>
#   <to>: comma-separated names and groups (impl-2-core,design-lead-2 | shift-2 | design-leads | implementers | lead | all)
#   <message-file>: line 1 is "TAG: one sentence"; the body follows. send.sh inserts "To: <to>" as line 2.
# Writes coord/<thread>/<UTC YYYYMMDD-HHMMSS>-<name>.md on origin/coord, retrying on races. Run inside any clone.
set -e
me="$1"; thread="$2"; to="$3"; msg="$4"
tmp=$(mktemp); { head -1 "$msg"; echo "To: $to"; tail -n +2 "$msg"; } > "$tmp"
name="coord/$thread/$(date -u +%Y%m%d-%H%M%S)-$me.md"
blob=$(git hash-object -w "$tmp"); rm -f "$tmp"
tag=$(head -1 "$msg" | cut -d: -f1)
export GIT_INDEX_FILE=$(mktemp -u)
for i in 1 2 3 4 5 6; do
  git fetch -q origin coord 2>/dev/null || { sleep 2; continue; }
  parent=$(git ls-remote origin refs/heads/coord | cut -f1); [ -n "$parent" ] || { sleep 2; continue; }; git cat-file -e "$parent" 2>/dev/null || git fetch -q origin coord 2>/dev/null
  git read-tree "$parent"
  git update-index --add --cacheinfo 100644 "$blob" "$name"
  tree=$(git write-tree)
  c=$(printf 'coord: %s %s\n\nCo-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>\n' "$thread" "$tag" | git commit-tree "$tree" -p "$parent")
  if git push -q origin "$c:refs/heads/coord" 2>/dev/null; then echo "sent $name to $to"; rm -f "$GIT_INDEX_FILE"; exit 0; fi
  sleep 2
done
rm -f "$GIT_INDEX_FILE"; echo "send failed"; exit 1
