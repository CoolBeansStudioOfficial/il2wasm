#!/bin/bash
# The dataflow A/B (docs/design/SHIFT-6.md 8): compile time and module size of the default reach against the dataflow engine
# (IL2WASM_DATAFLOW=1 IL2WASM_DATAFLOW_CHECK=log), over one fixed program set, and whether the two modules print the same.
# It is the gate for shift 6's "no compile-time regression beyond a few percent". Measurement only: it builds nothing but the
# test host (and the framework when it is missing) and changes no file outside tests/out/dataflow-ab.
# usage: bash tools/dataflow-ab.sh [--runs N] [items...]
#   items: hello42 hello t021 t022 f07 f177 f178 f193 bench (default: all). --runs: compiles per mode (default 3; the best counts).
# Run it on a quiet machine: the header gives nproc and the load average at the start and the end.
cd "$(dirname "$0")/.."
runs=3
if [ "$1" = "--runs" ]; then runs=$2; shift 2; fi
items=${*:-hello42 hello t021 t022 f07 f177 f178 f193 bench}
export DOTNET_GCHeapHardLimit=0x300000000
out=tests/out/dataflow-ab; mkdir -p $out/def $out/df
[ -f artifacts/framework/System.Private.CoreLib.dll ] || node tools/build-corelib.mjs > /dev/null 2>&1
dotnet build tests/Il2Wasm.IL.Tests -c Release -v q -nologo 2>&1 | grep -E " error " | head -3
export IL2WASM_FRAMEWORK="$(pwd -W 2>/dev/null || pwd)/artifacts/framework"
T=tests/Il2Wasm.IL.Tests/bin/Release/net11.0/Il2Wasm.IL.Tests.dll
FP=tests/Il2Wasm.IL.Tests/FrameworkPrograms; TP=tests/Il2Wasm.IL.Tests/ThreadPrograms
printf 'using System;\nclass P { static int Main() { Console.WriteLine("hello"); return 0; } }\n' > $out/hello.cs

src() {
  case $1 in
    hello42) echo tools/hello42.cs ;;
    hello) echo $out/hello.cs ;;
    t021) echo $TP/t021_threads.cs ;;
    t022) echo $TP/t022_threadpool.cs ;;
    f07) echo $FP/f07_boxed_structs.cs ;;
    f177) echo $FP/f177_make_generic_from_names.cs ;;
    f178) echo $FP/f178_canonical_box.cs ;;
    f193) echo $FP/f193_canonical_partial_forms.cs ;;
    bench) echo tools/bench/Programs.cs ;;
  esac
}
# compile <item> <out.wasm> <log>: one compile, the probe's lines in the log. (Both modes write <mode>/<item>.wasm: the program's
# assembly name comes from the output's file name, so two names would make two modules.)
compile() {
  if [ $1 = bench ]; then
    node -e "
      import('./tools/il-build.mjs').then(({ ilBuild }) => {
        const { join, resolve } = require('node:path');
        const root = resolve('.');
        ilBuild(root, { sources: [join(root, 'tools', 'bench', 'Programs.cs')], main: 'static class IlMain { static void Main() => Bench.RunAll(); }', out: resolve('$2'), build: false });
      });" > $3 2>&1
  else
    dotnet $T framework $IL2WASM_FRAMEWORK $(src $1) $2 > $3 2>&1
  fi
}
ms() { echo $(( $(date +%s%N) / 1000000 )); }

echo "dataflow-ab commit $(git rev-parse --short=8 HEAD) ($(git rev-parse --abbrev-ref HEAD)), $runs runs per mode"
echo "machine: nproc $(nproc), loadavg at start $(cut -d' ' -f1-3 /proc/loadavg)"
printf '%-8s %9s %9s %7s %10s %10s %7s  %-6s %s\n' program "def ms" "df ms" "time" "def B" "df B" "size" "same" "dataflow probe (df)"
for it in $items; do
  [ -n "$(src $it)" ] || { echo "$it: unknown item"; continue; }
  best_d=; best_f=
  for ((i = 0; i < runs; i++)); do
    t0=$(ms); compile $it $out/def/$it.wasm $out/def/$it.log; t1=$(ms)
    IL2WASM_DATAFLOW=1 IL2WASM_DATAFLOW_CHECK=log compile $it $out/df/$it.wasm $out/df/$it.log; t2=$(ms)
    d=$((t1 - t0)); f=$((t2 - t1))
    [ -z "$best_d" ] || [ $d -lt $best_d ] && best_d=$d
    [ -z "$best_f" ] || [ $f -lt $best_f ] && best_f=$f
  done
  if [ ! -f $out/def/$it.wasm ] || [ ! -f $out/df/$it.wasm ]; then
    echo "$it: a compile failed (see $out/def/$it.log, $out/df/$it.log)"; continue
  fi
  bd=$(stat -c %s $out/def/$it.wasm); bf=$(stat -c %s $out/df/$it.wasm)
  # (both modules run under the host; their stdout and exit code are compared with each other)
  node host/run.mjs $out/def/$it.wasm > $out/def/$it.out 2>/dev/null; echo "exit $?" >> $out/def/$it.out
  node host/run.mjs $out/df/$it.wasm > $out/df/$it.out 2>/dev/null; echo "exit $?" >> $out/df/$it.out
  # (bench prints timings, which differ run to run: its check= values and names are what must agree)
  if [ $it = bench ]; then
    same=$(cmp -s <(sed -E 's/best_us=[0-9]+ first_us=[0-9]+ //; /peak_bytes|memory/d' $out/def/$it.out) <(sed -E 's/best_us=[0-9]+ first_us=[0-9]+ //; /peak_bytes|memory/d' $out/df/$it.out) && echo yes || echo NO)
  else
    same=$(cmp -s $out/def/$it.out $out/df/$it.out && echo yes || echo NO)
  fi
  probe=$(grep -h "^dataflow: [0-9]" $out/df/$it.log | tail -1 | sed -E 's/^dataflow: ([0-9]+ methods \([0-9]+ live\)).*(, [0-9]+ nodes not monotone)(, [0-9]+ value rises)?.*/\1\2\3/')
  printf '%-8s %9d %9d %+6.1f%% %10d %10d %+6.2f%%  %-6s %s\n' $it $best_d $best_f "$(echo "scale=3; ($best_f - $best_d) * 100 / $best_d" | bc)" $bd $bf "$(echo "scale=4; ($bf - $bd) * 100 / $bd" | bc)" $same "${probe:-(no probe line)}"
done
echo "machine: loadavg at end $(cut -d' ' -f1-3 /proc/loadavg)"
