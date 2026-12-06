#!/bin/bash
# (scratch tool of backlog 20261206-023254: one self-compile of a commit in its own worktree, as .github/workflows/selfhost.yml does, with phases)
# selfrun.sh <commit>: worktree at the commit, build the CLI, self-compile as selfhost.yml does (+ IL2WASM_IL_PHASES=1)
SP=${SP:-/tmp/selfbisect}; mkdir -p $SP/p3; c=$1; W=$SP/bis-$c
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/node24/bin:$HOME/.dotnet:$PATH DOTNET_CLI_TELEMETRY_OPTOUT=1
[ -d $W ] || git -C "$(git rev-parse --show-toplevel)" worktree add -q --detach $W $c
cd $W && dotnet build -c Release src/Il2Wasm.Cli --nologo -v q 2>&1 | grep -E " error " | head -3
start=$(date +%s)
DOTNET_GCHeapHardLimit=0x320000000 IL2WASM_MEM_TRACE=1 IL2WASM_GROUPS_TRACE=1 IL2WASM_IL_PHASES=1 timeout 3600 bash tools/peak-rss.sh dotnet src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll src/Il2Wasm.Cli/bin/Release/net11.0/il2wasm.dll -o $SP/p3/self-$c.wasm --max-pages 65536 --framework "${IL2WASM_FRAMEWORK:?set IL2WASM_FRAMEWORK}" > $SP/p3/self-$c.txt 2>&1
echo "$c: $(( $(date +%s) - start )) s, $(grep '^\[peak-rss\]' $SP/p3/self-$c.txt), $(grep -c '^mem: solved' $SP/p3/self-$c.txt) solves, $(stat -c %s $SP/p3/self-$c.wasm 2>/dev/null) bytes"
