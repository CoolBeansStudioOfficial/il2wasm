# Code size of the back end (work/size-code, 2026-12-05)

Passes in `src/Il2Wasm/Wasm` (and DestroyDepth's shared cases in lowering) that make every program's code smaller
without slowing it. Each has a switch that turns it off. Code-section bytes, built with `tools/il-build.mjs`
(bench: tools/bench, frames: tools/frames, hello: tools/hello42.cs):

| Step | Switch (off) | bench | frames | hello |
|---|---|---:|---:|---:|
| main before this work | | 460,294 | 259,427 | 164,214 |
| branch/block tidy after ColdExits (Branches.cs) | IL2WASM_NO_BRANCH_TIDY | 428,828 | | |
| releases of, and zeros into, locals that hold zero (Locals.Nulls.cs) | IL2WASM_NO_NULL_LOCALS | 424,798 | | |
| types with alike cases share one in rt.destroy, rt.retain_contents, rt.array_* (Lower/DestroyDepth.cs) | IL2WASM_NO_SHARED_CASES | 411,687 | 231,333 | 146,604 |
| copy-aware coalescing; self-copies and identity pairs of parallel moves go (Locals.cs) | IL2WASM_NO_COPY_COALESCE | 405,004 | 226,787 | 143,320 |
| sinking: a value stored and read once later in straight-line code moves to its read, or the store becomes a tee (Locals.Sink) | IL2WASM_NO_SINK | 389,745 | 215,911 | 136,352 |
| ConstBranches once more after the late passes | IL2WASM_NO_LATE_CONST | 388,481 | 214,850 | 135,317 |
| `i32.const 0; i32.eq` is `i32.eqz` (Peephole.FinalTidy) | IL2WASM_NO_TIDY_EQZ | 385,583 | 213,117 | 134,144 |
| ShareConstants: functions of no generic family share through the table as a family does | IL2WASM_SHARE_CROSS=0 | 378,993 | 212,504 | 133,686 |
| code after a construct whose end nothing reaches (Branches.DeadEnds) | IL2WASM_NO_DEAD_ENDS | 373,716 | 209,842 | 131,701 |
| handlers' release lists through shared unwind functions (Unwind.cs) | IL2WASM_NO_UNWIND_HELPERS | 372,624 | 209,498 | 131,514 |

Speed: `node tools/bench-ab.mjs --rounds 7 on= off=<every switch above>`: off takes 1.024x on's time (geometric mean
of the best times; no benchmark is slower with them on beyond noise).

Measured with binaryen (`wasm-opt`, measuring only, never a build dependency): on the final bench module what is left
is merge-similar-functions (about 8.6 KB; binaryen passes callees as typed function references and ignores trace
frames), code-folding (about 4.8 KB: tails of arms that end in a return or a throw), optimize-instructions (3.4 KB,
mostly multiplications by powers of two and compares of its own tree form). Its simplify-locals and coalesce-locals
gains are now mostly the locals its own stack-to-tree conversion makes (a round trip alone adds 15 KB).

Tried and dropped: a second identical-body merge after coalescing (56 B); a sinking round after coalescing (66 B);
`<compare>; i32.eqz` to the opposite compare (2 B); one throw block per function for its null and range checks (about
1.2 KB on bench, a branch to an outer block in hot code and lines of traces to keep apart).
