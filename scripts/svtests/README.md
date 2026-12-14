# Three-port frontend qualification

VFE-M10-SVTESTS-001 and VFE-M10-UHDM-AXES-001 supplement the original
2,238-driver simulator gate. No parsing or elaboration result earns
simulation credit. The baseline used frontend 7e152d3.

## Dependencies and scope

The [sv-tests runner](https://github.com/chipsalliance/sv-tests/tree/cbdc38b61af0cfb86d8f572c41d60ebc7eb1d8e8)
already interprets test modes, timeouts, compatibility, include paths,
defines and UVM libraries. The Python BaseRunner plugin invokes each
existing CLI in its own upstream scratch directory. Use Linux or WSL
because the upstream runner uses POSIX resource accounting. Keep
sv-tests, UVM and their licenses in the upstream checkout. Do not
vendor them. Its 1,028 tracked named fixtures comprise 831 chapter
cases and 197 others. Generated cores and generators are outside this
inventory. The pinned UVM submodules are needed even for chapter 18.

[Surelog](https://github.com/chipsalliance/Surelog) 1.87 produces UHDM.
The independent [UHDM library](https://github.com/chipsalliance/UHDM/tree/7c42de4057d0a7e2ef14048b8ee570c7ac3db94b)
1.87 reads all four binary models. [Slang](https://github.com/MikePopoloski/slang/releases/tag/v12.2)
12.2.0+1130e4d42 supplies an independent typed JSON AST. The comparison
uses ordered top-level ANSI logic ports, their names, direction, sign,
storage width and each declared packed range. Requiring the references
to agree prevents silently choosing one when they differ. Equality of
these facts says nothing about body expressions, scheduling or full
UHDM equivalence. All reference tools are external test dependencies
only. This avoids introducing a second parser or production dependency.

## Reproduction

Run in Bash from the frontend root with the three built executable
paths in VFE_CPP, VFE_CS and VFE_RS, Slang in SLANG, and a writable
existing Linux scratch directory in WORK. Use distinct new result
directories for each revision. Point DOTNET_ROOT at the .NET 11 runtime
for vfe-cs. The differential helper uses the .NET 10 SDK and runtime.
Use pkg-config for the UHDM installation, including its Cap'n Proto libs.
The example checks that the suite checkout is clean and at the pinned
commit before running. Initialize dependencies in an independent clone.

```bash
set -eu
test -d scripts/svtests && test -d "${WORK:?}" || exit 1
test -x "${VFE_CPP:?}" && test -x "${VFE_CS:?}" && test -x "${VFE_RS:?}" || exit 1
test -x "${SLANG:?}" || exit 1
suite="$WORK/sv-tests"
if ! test -d "$suite"; then
  git clone https://github.com/chipsalliance/sv-tests.git "$suite"
  git -C "$suite" checkout --detach cbdc38b61af0cfb86d8f572c41d60ebc7eb1d8e8
  git -C "$suite" submodule update --init --depth 1 third_party/tests/uvm third_party/tests/uvm-1.2
fi
test -d "$suite/tools" || exit 1
if ! test -d "$WORK/env"; then uv venv "$WORK/env"; fi
py="$WORK/env/bin/python"
uv pip install --python "$py" psutil==7.1.3 coverage==7.10.7
src=scripts/svtests
PYTHONPATH="$suite/tools" "$py" -m coverage run --branch "$src/test_matrix.py"
"$py" "$src/matrix.py" "$suite" "$WORK/results" --jobs 2 \
  --cpp "$VFE_CPP" --cs "$VFE_CS" --rs "$VFE_RS"
clang++-19 -std=c++20 -O0 -fprofile-instr-generate -fcoverage-mapping \
  "$src/ports.cpp" $(pkg-config --libs --cflags UHDM) -o "$WORK/ports"
dotnet build "$src/Differential.cs" -c Release -o "$WORK/diffbin"
LLVM_PROFILE_FILE="$WORK/ports-%p.profraw" dotnet "$WORK/diffbin/Differential.dll" \
  "$src" "$WORK/diff" "$WORK/ports" "$SLANG" "$VFE_CPP" "$VFE_CS" "$VFE_RS"
```

Use --chapter 18 or --scope chapters / extras for focused runs.
The matrix returns nonzero on infrastructure failure or abnormal exit.
Inspect results.jsonl for rejected positives, missed negatives and
rejections requiring diagnostic review. A zero exit is a completed
inventory, not a qualification verdict. A nonempty artifact is only
a transport check. The differential command fails on any mismatch,
missing model or unresolved comparison. Keep its diff.jsonl and logs.

## Baseline findings

The six directed designs include ascending, descending, scalar, signed,
parameterized and multidimensional ports. The pre-fix two- and
three-axis designs exposed flattened typespecs on all ports. C++ retained
the original axes separately on the variable, so a consumer reading
the variable first could miss this difference. No general simulation
failure follows from that observation alone. The chapter 10 assignment
negative also exposed a missing elaboration diagnostic across all ports.
See [issue 36](https://github.com/jeffadickson/velosim-frontend/issues/36).

## Busy host limits

The plugin records declared_timeout and timeout in each upstream log.
The effective wall-clock limit is the greater of 300 seconds and three
times the declared value. The differential driver limits each producer
and extractor to 300 seconds. A timeout cannot satisfy an expected
failure. For historical comparison the older baseline began on upstream
deadlines. Inspect declared_timeout to distinguish updated invocations.

## Random production and specialization checks

VFE-M10-RS-001 reuses the existing UHDM begin, repeat, conditional and
weighted case nodes. This avoids introducing a second scheduler or a
new packed schema. Expansion is bounded to 32 active productions and a
budget of 4096 calls, production elements and actions. Recursive rules,
production ports, rand join, production case, local break/return and
unsupported actions require further work. A runtime draw still belongs
to the simulator. No statistical distribution is qualified here.

For each new CLI, use a separate empty output directory. Set SRC to
this scripts/svtests directory, CLI to the absolute executable, OUT
to the existing output directory and LIB to the built C++ frontend
archive. Set INCLUDE to the corresponding cpp/include. In Bash run

```bash
test -d "$SRC" && test -d "$INCLUDE" && test -d "$OUT" || exit 1
test -f "$LIB" && test -x "$CLI" && test ! -e "$OUT/actions.uhdm" || exit 1
clang++-19 -std=c++26 -DNDEBUG -I"$INCLUDE" "$SRC/sequence_graph.cpp" "$LIB" -pthread -o "$OUT/check" || exit 1
timeout 300 "$CLI" --single-unit --no-skip-identical --uhdm "$OUT/actions.uhdm" "$SRC/sequence_actions.sv" || exit 1
"$OUT/check" "$OUT/actions.uhdm" || exit 1
rc=0
timeout 300 "$CLI" --single-unit --no-skip-identical --uhdm "$OUT/cycle.uhdm" "$SRC/sequence_cycle.sv" >"$OUT/cycle.log" 2>&1 || rc=$?
test "$rc" = 1 && grep -F VFE_UNSUPPORTED_RANDSEQUENCE "$OUT/cycle.log" || exit 1
```

Also check both missing-variable negatives in chapter 18.17.2.
Use the regular matrix with --chapter 18 for all 134 cases per port.
The structural reader checks counts and required links. The separate
compiled fixture must print `sequence actions 10` without a stop.
Build scalar_identity.cpp in the same manner and pass the UHDM from
VeloSim verification/m10/scalar_identity.sv. It compares method target
identity in source order. See [issue 38](https://github.com/jeffadickson/velosim-frontend/issues/38)
for unresolved C# and Rust calls and [issue 37](https://github.com/jeffadickson/velosim-frontend/issues/37)
for packed specializations.
