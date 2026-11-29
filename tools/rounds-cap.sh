#!/bin/bash
# What the late rounds buy: the module size and the compile time of a program at each round cap (IL2WASM_IL_ROUNDS).
# usage: bash tools/rounds-cap.sh <name: cm | roslyn | path> "<caps>" [heap gb, default 12] [watch gb, default 14]
# (one line per cap: "cap <n>: <bytes> B, <seconds> s"; run it through tools/hl-detach.sh on the homelab)
cd "$(dirname "$0")/.."
mkdir -p tests/out/cb
NAME=${1:?name}; CAPS=${2:-"3 4 5 8"}; GB=${3:-12}; WGB=${4:-14}
for c in $CAPS; do
  S=$(date +%s)
  IL2WASM_IL_ROUNDS=$c IL2WASM_IL_ROUNDS_TRACE=0 IL2WASM_IL_PHASES=0 bash tools/compile-bench.sh "$NAME" $GB 9000 $WGB > tests/out/cb/cap-$NAME-$c.log 2>&1
  E=$(date +%s)
  B=$(grep -E "^-rw" tests/out/cb/cap-$NAME-$c.log | tail -1 | awk '{print $5}')
  echo "cap $c: $B B, $((E - S)) s, $(grep -E '^\[watch\]' tests/out/cb/cap-$NAME-$c.log | tail -1)"
done
