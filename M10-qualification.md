# M10 packed member lowering

The three ports store member identity in VpiStructMember and preserve the
member type through the PartSelect Typespec reference. A raw bit range still
has unsigned interpretation. The serialization regression
`packed_member_sign_survives_select_roundtrip` failed before the change in
each port. It now passes in all three. The paired VeloSim compiler bf5926b
prints signed -2 for the stored four-bit field. The earlier C++ recursive
JSON fixture build change affects only libstdc++ template instantiation.
C# and Rust have independent JSON implementations and built their tests.

| Port | Commands from the repository root | Result |
|---|---|---|
| C++ | Build vfe_cpp_tests in the paired Release CMake tree and run the binary | 86 passed |
| C# | Build csharp/tests/Vfe.Tests/Vfe.Tests.csproj in Release and run Vfe.Tests.dll with .NET 11 | 91 passed |
| Rust | cargo nextest run --manifest-path rust/Cargo.toml --locked --build-jobs 3 --test-threads 2 | 86 passed, zero skipped |

The C# package fallback failed NU1101. A separate sibling RailwayForge
checkout at 13cd00e3342683d21f19229c272b2dfc9bebfd7d enabled the repository's
existing project references. The first C# implementation wrapped an existing
type reference twice. The failing round trip caught it. The fix unwraps before
creating a new reference. Rust reuses the existing reference. The tests
compare semantic sign information after serialization. They do not require
identical wire bytes or prove graph-wide parity.

Build directories were private. The C++ build used Clang 19.1.1 and
libstdc++ 14 in Ubuntu 24.04. .NET SDK 11.0.100 and cargo-nextest 0.9.152
ran on Windows. The exFAT incremental Rust cache fell back to copies.
Per-port line and branch coverage remains unmeasured for this change.

## Nested inheritance

VFE-M10-CLASS-001 addresses two 30-second generation timeouts in
t_class_virtual and t_class_extends_this at Verilator v5.050. The C++
elaborator reused an inherited same-name class as its own derived
definition. Both GDB samples were in elaborate_class_decl. Scope ownership
and identity now gate reuse. The ancestor walk rejects repeated nodes,
and definition locations replace missing forward placeholder locations.
A package lookup keeps its temporary symbol table alive until the base
type is consumed.

Use the paired VeloSim adeb51e Release build with VELOSIM_VFE_CPP_DIR
pointing at this cpp directory. Run vfe_cpp_tests under a 30 second
timeout. The nested class identity test verifies the loaded packed graph.
Negative cases check direct and indirect cycles. All 89 C++ tests passed.
For the first reproducer in [issue 1](https://github.com/jeffadickson/velosim-frontend/issues/1),
run velosim_cc --cc --top top --Mdir NEW nested.sv with a fresh output
path under an existing writable directory. Before the fix it exceeded
three seconds. Now generation succeeds. Removing the owner guard in a
private source copy causes the valid input to report a false cycle.

An independent Clang 19 -O0 LLVM coverage build of elaborator.cpp over
six inputs measured 10.83% line and 9.84% branch coverage. Those inputs
were the nested reproducer, two upstream cases, direct and indirect
cycles and package-qualified inheritance. No new randomized or fuzz
campaign was run. The reviewed C# and Rust elaborators lack equivalent
class lowering. Both are deferred to issue 1. Neither was modified or
tested for this change.

## VFE-M10-CLASS-002

At f0b12f7 the new formal_defaults_roundtrip failed on all three ports.
After lowering initializer expressions onto IoDecl.Expr the packed round
trip distinguishes absence, literal 42 and explicit zero by presence.
The paired simulator tests the value 42. Repeat the commands above with
the sibling RailwayForge checkout. C# passed 92/92 and Rust passed 87/87
with zero skips. The instrumented C++ suite passed 91/91.

C++ previously emitted arguments (4,2) for both new(.b(4)) and new(,4)
with defaults a=1 and b=2. Both must bind (1,4). The C++ negative test
reject_lossy_constructor_arguments now requires a diagnostic before emission.
[Issue 2](https://github.com/jeffadickson/velosim-frontend/issues/2) tracks
full binding and missing C# and Rust class lowering.

Clang 19 -O0 -fprofile-instr-generate -fcoverage-mapping with llvm-cov-19
measured elaborator.cpp at 67.04% lines and 47.18% branches across the
91 tests, eight constructor argument probes and the paired typed_new input.
The probes included malformed new( and excess arguments. C# and Rust
coverage and randomized fuzzing were unmeasured. StrictDoc export passed.

## VFE-M10-CLASS-003

Before the change at dd6cb40, interface_class_edges_roundtrip lost both
direct interface references and reject_concrete_implements accepted a
concrete target. After the change both passed with the other 91 C++ tests.
Repeat with the paired CMake vfe_cpp_tests binary. StrictDoc export passed.

The C++ graph stores vfe.interface_class as a scope attribute to distinguish
an interface from an ordinary virtual class. The Class_typespecs list
starts with the canonical self type, followed by references to canonical
direct interface types in source order. Their owning parent stays unchanged.
The first interface Extends link remains for legacy readers. A concrete class
retains its own storage base in Extends. The schema and packed format did
not change. Use a fresh elaboration to avoid graphs missing this metadata.

[Issue 3](https://github.com/jeffadickson/velosim-frontend/issues/3) tracks
C# and Rust. Neither port has equivalent class elaboration, and neither
was modified or rerun here. Qualified examples use previously defined,
nonparameterized interfaces. Unresolved or duplicate targets are diagnosed.
Clang 19 -O0 source coverage of elaborator.cpp across 93 tests, four
positive generation cases and five negatives measured 68.43% lines and
48.16% branches. The negative set included malformed syntax. No new
randomized campaign or frontend mutation run was performed.

## VFE-M10-INDEX-001

The three negative_index_roundtrip tests select bits[-5] and require
INT:-5 on VpiIndex after serialization. C++ and C# failed at 2f757da.
Both now retain a negative folded index as signed, matching Rust's existing
make_uint_const logic. The paired compiler previously used 4294967291
as the map key. It now returns -5 as the first of {-5, 2, 9}.

Repeat the frontend commands at the top of this file. C++ passed 94/94
in the instrumented build, C# 93/93 and Rust 88/88. StrictDoc exported.
Clang 19 -O0 llvm-cov measured 68.31% lines and 48.72% branches of
elaborator.cpp over those C++ tests and nine paired generation probes.
The probes included a malformed method call. No C# or Rust coverage
or randomized fuzzing ran. Folded indices outside 32 bits and arbitrary
packed key types remain unqualified.

## VFE-M10-INDEX-002

At 447e032 class_index_roundtrip failed because the graph recorded only
an integer key marker. The C++ declaration now stores the resolved
ClassTypespec through ArrayTypespec.Index_typespec. The int element
remains separate. Re-elaborate class-keyed inputs before generating code.
The paired Release vfe_cpp_tests ran 95/95 successfully. StrictDoc exported.
The matching simulator exercises key insertion, membership, lookup,
deletion, equality and handle identity.

C# and Rust mark unpacked declarations as static arrays in the inspected
paths. Neither port was changed or tested for this class feature.
[Issue 4](https://github.com/jeffadickson/velosim-frontend/issues/4)
tracks those ports. The C++ Clang 19 -O0 llvm-cov run measured 67.63%
line and 47.74% branch coverage of elaborator.cpp across 95 tests and
seven paired generation probes, including malformed syntax. No new fuzz
campaign or frontend mutation run was performed.

## VFE-M10-INDEX-003

At e0d0316 the two added tests failed and 95 existing tests passed.
C++ now uses the existing tagged_pattern schema after the explicit
pairs. No serialized schema change is needed. Re-elaborate old inputs
because previous graphs cannot recover discarded expressions. Pair
this change with a simulator that consumes the trailing tag.

On WSL Ubuntu 24.04, compile tests/test_main.cpp and src/uhdm/elaborator.cpp
with clang++-19 -std=c++26 -O0 -march=native -Iinclude from cpp. Add
-fprofile-instr-generate -fcoverage-mapping to elaborator.cpp. Link the
two objects before the e0d0316 Release libvfe_cpp.a with clang++-19
-fprofile-instr-generate. The changed elaborator object replaces the
archive member. Run with LLVM_PROFILE_FILE=test.profraw and use
llvm-profdata-19 merge -sparse and llvm-cov-19 report on that executable.
97 tests passed. elaborator.cpp measured 67.34% line and 47.45% branch
coverage. This included a negative duplicate test and packed reload.
No new fuzz or independent mutation campaign ran for the frontend.

The inspected C# UhdmElaborator.Expressions.cs and Rust elaborator.rs
structured pattern paths collapse non-identifier keys. Their associative
target recognition also needs work. Neither was modified or executed.
[Issue 5](https://github.com/jeffadickson/velosim-frontend/issues/5)
tracks both ports and the shared reproducer.

## VFE-M10-INDEX-004

At 866a3e6 string_foreach_roundtrip failed and 97 prior tests passed.
The 32-bit element bounds had produced a nonterminating unsigned
countdown for foreach on a string map. C++ emits ForStmt with local
string cursor, first initialization and next increment. A 3-second
bounded simulation of an empty map timed out before the fix. Afterwards
the model printed empty=0, a 2, c 4, first=a and outer=42. This checks
continue, break, iteration order and preservation of the outer integer.

Repeat the VFE-M10-INDEX-003 instrumented build using 866a3e6 as
the archive base. All 98 tests passed. elaborator.cpp had 67.49% line
and 47.51% branch coverage. No new mutation or fuzz campaign ran.
C# UhdmElaborator.Statements.cs and Rust elaborator.rs still derive
integer bounds from the array or element. [Issue 6](https://github.com/jeffadickson/velosim-frontend/issues/6)
tracks both untested ports. The scope excludes hierarchical and
multidimensional arrays.

## VFE-M10-INDEX-005

The new packed_map_index_roundtrip failed against a5ec569 (98 passed,
1 failed). With the new elaborator all 99 C++ tests passed. Used WSL
Ubuntu 24.04, clang++-19 -O0 -march=native -std=c++26 with the new
test and elaborator objects linked ahead of libvfe_cpp.a. Instrument
the elaborator with -fprofile-instr-generate -fcoverage-mapping and
link with -fprofile-instr-generate. LLVM 19 reported 67.48% line and
47.56% branch coverage for elaborator.cpp only. This checks packed
reload metadata. Simulator storage requires separate verification.
C# and Rust remain open in [issue 7](https://github.com/jeffadickson/velosim-frontend/issues/7).

## VFE-M10-INDEX-006

Declaration lowering lost structured keys by falling through to the
scalar default. The new associative_initializer_roundtrip failed with
9928b56 (99 passed, 1 failed). After the fix all 100 C++ tests passed
in the same Clang 19 instrumented object configuration as INDEX-005.
LLVM 19 reported 67.53% line and 47.61% branch coverage for
elaborator.cpp. Pair with the simulator's assoc_init.sv to check
static lifetime. [Issue 8](https://github.com/jeffadickson/velosim-frontend/issues/8)
tracks C# and Rust parity.

## VFE-M10-INDEX-007

A sequential block with automatic empty and seeded maps and a
static control exposed a missing lifetime flag on the empty map.
The new associative_lifetime_roundtrip failed with acd100c
(100 passed, one failed). All 101 C++ tests passed with the change,
using the instrumented Clang 19 object procedure in INDEX-005.
LLVM coverage for elaborator.cpp was 67.62% lines and 47.75%
branches. The downstream test is assoc_auto.sv.
[Issue 9](https://github.com/jeffadickson/velosim-frontend/issues/9)
tracks the missing C# and Rust parity checks.

## VFE-M10-INDEX-008

The map_function_domain_roundtrip test failed on 843c222 at the
associative return check. The other 101 tests passed. Factoring
declaration and return dimension handling through tag_array_domain,
distinguishing wildcard dimensions and retaining explicit function
lifetime produced 102 passing tests. Clang 19 instrumented objects
as in INDEX-005 gave 67.88% line and 48.12% branch coverage for
elaborator.cpp. Fixed unpacked returns and implicit module lifetimes
are outside this test. [Issue 10](https://github.com/jeffadickson/velosim-frontend/issues/10)
tracks C# and Rust behavior.

## VFE-M10-INDEX-009

The new preserve_container_call packed reload test failed on c9af3f3
while 102 tests passed. Declining scalar folding of a named unpacked
return produced 103 passing C++ tests. With the Clang 19 setup in
INDEX-005, elaborator.cpp line coverage was 67.97% and branch coverage
was 48.21%. Simulator negative coverage requires the map_mismatch
probe in patterns.cmake to report an incompatible result at the call.
See [issue 11](https://github.com/jeffadickson/velosim-frontend/issues/11)
for the C# and Rust checks.

## VFE-M10-INDEX-010

Against 576ed0e the new packed roundtrip test failed at ++y.y with
103 other passes. All 104 passed with the fallback to runtime. Using
INDEX-005 instrumentation on elaborator.cpp measured 68.08% lines
and 48.57% branches. With VeloSim 8e7e162 and function_effects.sv
the earlier output was 0, 0, 7 with a missing display. Observed after
the change were 1, -1, effect, 7 in order. C# and Rust follow-up is
[issue 12](https://github.com/jeffadickson/velosim-frontend/issues/12).
This does not implement member mutation in constant-only contexts.

## VFE-M10-INDEX-011 and 012

Both new roundtrip checks failed against cd61573. The 104 existing
tests passed. With lifetime metadata, a static declaration folding guard
and fixed result ranges, all 106 C++ tests passed. INDEX-005 coverage
procedure measured 68.08% lines and 48.66% branches in elaborator.cpp.
Check function_counter.sv and function_row.sv in VeloSim for behavior.
Method qualifiers remain distinct from module function lifetimes.
The packed test covers a single fixed dimension. Multidimensional
simulation and unresolved parameter dimensions are unqualified.
[C# and Rust issue 13](https://github.com/jeffadickson/velosim-frontend/issues/13).

## VFE-M10-INDEX-013

On b1fbb4a both new tests failed with 106 other passes. The updated
C++ suite passed 108/108. The packed reload checks descending bounds.
Negative cases cover a repeated key, a key beyond the range, a missing
element and a runtime variable used as the key. INDEX-005 instrumentation
on elaborator.cpp measured 68.15% line and 48.79% branch coverage.
VeloSim indexed_pattern.sv additionally checks ascending packed sizing,
negative indices, default fill and aliasing. The implementation applies
to direct assignments to simple names and expands at most 65,536
elements. Declaration initializers, type keys, nested patterns and
constant evaluation need additional work. See
[issue 14](https://github.com/jeffadickson/velosim-frontend/issues/14)
for C# and Rust.

## VFE-M10-INDEX-014

The compiler opts into checked_multidim_indices. When array flattening
is enabled, the index expression is a synthetic FuncCall named
`$vfe$checked_index` without a Function binding. Tf_call_args repeats
(selector, signed 64-bit low, unsigned 64-bit length) for every axis.
A consumer must validate each coordinate before using a linear address.
Existing consumers retain the old arithmetic by default and can still
alias neighboring rows. Rebuild consumers after the options change.

Disabling the new branch in a separate build failed the new packed
roundtrip and passed 108 other tests. All 109 C++ tests passed with
the branch enabled for the new test. The INDEX-005 instrumentation
measured 68.19% lines and 48.81% branches in elaborator.cpp.
See VeloSim checked_index.sv for both modes. C# and Rust
[issue 15](https://github.com/jeffadickson/velosim-frontend/issues/15)
tracks the unchecked arithmetic in both ports.

## VFE-M10-INDEX-015

The C++ port emits nested ArrayVar nodes under Variables when an
outer queue or dynamic dimension has inner axes. Each simple pattern
has its own operation node. An empty sequence declaration has zero
operands. Consumers must walk to the leaf for element type information.
Compile-time rank queries count the declaration axes. Runtime extents
remain for the consumer. This does not implement general nested access.

On Ubuntu 24.04, build the VeloSim integration target vfe_cpp_tests
with Clang 19 and run bin/vfe_cpp_tests. The old elaborator failed
nested_sequence_roundtrip and passed 109 tests. A disposable mutation
lowering only levels above rank one also failed the row length check.
The final suite passed all 112 tests. With elaborator.cpp compiled
at -O0 -fprofile-instr-generate -fcoverage-mapping, llvm-profdata-19
merge -sparse and llvm-cov-19 report measured 8,319/12,173 lines
and 4,622/9,424 branches. The new pattern helper covered 15/15 lines
and 7/10 branches. No new parser fuzz campaign. The native integration
case is VeloSim tests/native/nested_sequences.cmake.

C# and Rust currently use different dimension lowering. Both remain
open under [issue 16](https://github.com/jeffadickson/velosim-frontend/issues/16).

## VFE-M10-TYPE-016 — class member typedefs

The C++ elaborator retains the canonical class and creates a separate
member type table for each use of a supported specialization. A copied
alias retains its table index. The member types, including packed
structures, are resolved before module override binding. This targets
simple integer width arguments in signed 32-bit range and type arguments.
It does not provide full typed integral conversion, inherited classes,
package specializations, class-body parameters or method dispatch.
[C# and Rust parity](https://github.com/jeffadickson/velosim-frontend/issues/17)
remains open. Their scoped type argument paths currently consult packages.

Use the configured Ubuntu 24.04 Clang 19 integration build. Build
vfe_cpp_tests with cmake --build and run bin/vfe_cpp_tests. Before
correction, specialized_class_typedefs read 1 instead of 16. An intermediate
build accepted bad arguments. The instrumented run passed 115 tests
including malformed arguments and 24 generated packed-width cases using
std::mt19937 seed 2238. Forcing all specializations to use table 1
failed the test with 10 instead of 16. This is one mutation, not a
mutation score. No general parser fuzz campaign was run.

Compile elaborator.cpp at -O0 with -fprofile-instr-generate and
-fcoverage-mapping. Merge profiles for the tests and --cc generation
of v5.050 t_mod_param_class_typedef1 through 5 with llvm-profdata-19.
llvm-cov-19 report measured 8,559/12,301 lines and 4,784/9,550 branches.
specialize_types covered 83/86 lines and 46/66 branches. class_member_type
covered 12/13 lines and 12/18 branches. These metrics exclude the ports
and do not establish language conformance.

## VFE-M10-TYPE-017 — interface instance members

The C++ elaborator exports types after evaluating local constants and
nested interfaces. Actual paths are rebound to formal names before
body typedef registration. Ordered connections preserve ordinary port
positions. Whole-array parameter transport assumes the shared overrides
of one declaration. This does not resolve arbitrary forward references,
per-element parameter differences or unpacked array members in patterns.
Only directly identified interface types are checked for mismatches.
C# and Rust still need equivalent handling in their module elaborators,
tracked in [issue 18](https://github.com/jeffadickson/velosim-frontend/issues/18).

Run bin/vfe_cpp_tests after building the vfe_cpp_tests target in the
Ubuntu 24.04 Clang 19 integration build. Initially the first instance
produced 0 instead of 60806. An intermediate version lost the second
instance after an ordinary port (0 instead of 141614) and accepted an
unrelated interface. The release and instrumented suites each passed
118 tests after correction. The forwarded-width property exercised 20
widths from std::mt19937 seed 2238. Disabling bound type installation
in a disposable source copy failed both positive tests with 10106
instead of 60806 and 106 instead of 210. This was a targeted mutation,
not a general fuzz campaign or a mutation score.

Instrument elaborator.cpp at -O0 with -fprofile-instr-generate and
-fcoverage-mapping. Merge frontend test profiles and --cc
--verilator-compat --timing generation for t_lparam_dep_iface0 through
16 with llvm-profdata-19 merge -sparse. llvm-cov-19 report measured
8750/12392 lines and 4946/9628 branches. The ANSI interface port routine
covered 95/109 lines and 35/56 branches. The target port collector
covered 58/61 lines and 44/66 branches. These metrics exclude other ports.

## VFE-M10-SVA-018 concurrent failure actions

At 458f7b4 the C++ concurrent_action_schema regression caught an
invalid_argument writing Else_stmt to assume. Rust and C# failed the
assertion preservation check. The pinned data/uhdm_schema.txt assigns
Else_stmt to assert_stmt alone among concurrent assertions. All ports
now use that slot only for assert_stmt and diagnose the unsupported
failure action on assume. Plain assume and immediate assertions retain
their existing representation. Supporting assume failure actions still
requires transport and runtime qualification. This is a crash and
silent-loss correction only.

* Ubuntu 24.04 Clang 19 Release, build target vfe_cpp_tests and run
  bin/vfe_cpp_tests. Before 118 passed and one failed. After 119 passed,
  including the packed round trip. Recompile elaborator.cpp at -O0 with
  -fprofile-instr-generate -fcoverage-mapping, relink the tests and merge
  the profile with llvm-profdata-19 merge -sparse. Instrumented 119 passed.
  llvm-cov-19 reported 8642/12395 lines and 4846/9628 branches for the
  translation unit. LCOV lines 9507–9553 covered 37/40 lines and 30/42
  branches. Replacing the new object-kind guard with false in a scratch
  copy failed concurrent_action_schema.
* Windows cargo nextest run --manifest-path rust/Cargo.toml --locked
  --test uhdm_tests passed 39/39 including packed transport. Windows
  dotnet test csharp/tests/Vfe.FuzzTests --filter FullyQualifiedName~ConcurrentActionTests
  passed 1/1 with SDK 11.0.101. C# checks the in-memory graph only.
  Rust and C# coverage and mutation scores were not measured.
* VeloSim 9622e5e integration with --cc --verilator-compat rejected all
  24 single-line assume property failure actions at line 1. Bash 5.2.21
  RANDOM seed 2238, draw increment 1+RANDOM%31 then use negedge for odd
  RANDOM and posedge otherwise, body n <= n + increment. An omitted
  statement after else produced parser errors and status 1. This is a
  bounded input variation check. No general fuzz campaign ran.
  Pinned v5.050 t_property_fail_1 and t_property_sexpr now stop with
  elaboration status 1 at t_property.v line 40 and t_property_sexpr.v
  lines 134 and 139. Neither receives qualification credit.

## VFE-M10-INDEX-019 shared update lvalues

At 940069b all three indexed update tests failed. C++ and C# built a
second LHS for the implicit read. Rust also encoded a compound statement
on Assignment.VpiOpType. It now uses the explicit binary RHS operation
used by the other ports. Consumers must follow the operation and recognize
the assignment-owned first operand by identity. Do not reparent that
operand to the binary operation. The schema is unchanged. Old serialized
trees without sharing must be regenerated. No parity claim for arbitrary
assignment expressions in the managed or Rust compiler.

Run bin/vfe_cpp_tests in the Ubuntu Clang 19 Release build (120/120),
cargo nextest run --manifest-path rust/Cargo.toml --locked --test uhdm_tests
(40/40), and dotnet test csharp/tests/Vfe.FuzzTests --filter
FullyQualifiedName~IndexedUpdateTests (1/1, SDK 11.0.101). C++ and Rust
verify the packed round trip. C# checks the in-memory graph. Instrumenting
elaborator.cpp as in SVA-018, 120 tests passed with 8644/12396 lines
and 4849/9628 branches. LCOV lines 10235–10272 covered 35/35 lines
and 18/18 branches. Rust and C# coverage was unmeasured. See VeloSim
verification/m10/indexed-updates.json for the two-state consumer,
mutation check and runtime limits.

## VFE-M10-FORK-020 parallel block identity

At e321424 the three new regressions failed. The C++ and C# graphs lost
join_none and Rust generated sequential blocks. All three elaborators now
read the terminator. The C++ CMake target advertises VFE_UHDM_FORK_JOIN_MODES
to dependent builds. Regenerate old graphs because the old missing field
is indistinguishable from an ordinary zero-valued join. Rust explicitly
checks the in-memory value before the packed reader defaults missing
zero fields. This change preserves metadata only.

Ubuntu Clang 19 Release bin/vfe_cpp_tests passed 121/121. Rebuilding
elaborator.cpp with -O0 -fprofile-instr-generate -fcoverage-mapping
and linking the Release test object and library passed 121/121.
LLVM 19 measured 8650/12401 lines and 4863/9634 branches in that file.
Windows cargo nextest run --manifest-path rust/Cargo.toml --locked
--test uhdm_tests --no-fail-fast passed 41/41. SDK 11.0.101 dotnet test
csharp/tests/Vfe.FuzzTests --no-restore --filter FullyQualifiedName~ForkJoinTests
passed 1/1 in memory. XPlat Code Coverage collector unavailable.
Rust and C# coverage and C# packing unmeasured. No new fuzz campaign.

## VFE-M10-FORK-021 child controls

The expanded FORK-020 case failed on f86cbc0 in all three ports because
the child controls were missing. C++ and Rust verify both nodes after
packing and C# verifies the in-memory graph. This checks identity only.
Location and parent are assigned but lack independent assertions.

The Windows commands above passed 41/41 Rust UHDM tests and 1/1 filtered
C# test. The Ubuntu test_main.cpp and elaborator.cpp built with Clang 19
-O0 -DNDEBUG -march=native -std=c++26 linked against the remaining
Release library. All 121 passed. With -fprofile-instr-generate and
-fcoverage-mapping on elaborator.cpp, LLVM 19 measured 8659/12404
lines and 4870/9642 branches. Rust and C# coverage remains unmeasured.
Rebuild consumers with VFE_UHDM_FORK_CONTROLS from the vfe_cpp target.
Regenerate packed trees from source. Dropped controls cannot be restored
by changing the downstream scheduler.

## VFE-M10-WAIT-022 conditional wait

At 54bbd3e each new regression failed to find the two WaitStmt nodes.
All three ports now preserve the predicate and body using the existing
schema. Regenerate previously elaborated inputs. Missing statements
cannot be recovered by a consumer. The C++ and Rust tests check packed
reload and C# checks the in-memory graph. Empty bodies may be represented
by a null statement or an absent body. The WaitStmt itself is required.

Windows cargo nextest run --manifest-path rust/Cargo.toml --locked
--test uhdm_tests --no-fail-fast passed 42/42. SDK 11.0.101 dotnet test
csharp/tests/Vfe.FuzzTests --no-restore --filter FullyQualifiedName~ConditionalWaitTests
passed 1/1. Ubuntu Clang 19 test_main.cpp and elaborator.cpp built with
-O0 -DNDEBUG -march=native -std=c++26 against the remaining Release
library passed 122/122. With -fprofile-instr-generate and -fcoverage-mapping
on elaborator.cpp, LLVM 19 measured 8669/12414 lines and 4875/9646
branches. C# packed reload and Rust and C# coverage remain unmeasured.
No independent frontend fuzz campaign. See VeloSim VSIM-M10-QUAL-063
for the runtime contract.

## VFE-M10-STREAM-023 packed reverse streaming

Baseline 5434d8d emitted zero of six required PartSelect nodes on all
three ports. Regenerate packed databases. Ascending and offset ranges
need translated indices even when groups divide evenly. Source widths
that cannot be resolved, nonpositive constant sizes, more than 64 groups
and unsupported partial expressions now fail single-source reversal
with VFE_STREAM_SLICE. Do not consume a database with errors.

Ubuntu Clang 19 Release vfe_cpp_tests passed 124/124 including packed
reload. Instrumenting elaborator.cpp alone at -O0 with LLVM 19 measured
8700/12445 lines and 4892/9660 branches. Windows cargo-nextest 0.9.152
cargo nextest run --manifest-path rust/Cargo.toml --locked --test uhdm_tests
--no-fail-fast passed 44/44. .NET SDK 11.0.101 dotnet test
csharp/tests/Vfe.FuzzTests --no-restore --filter FullyQualifiedName~PartialStreamTests
passed 2/2. Rust checked packed reload and C# checked the in-memory graph.
No Rust or C# coverage measurement or independent parser fuzz campaign.
Both StrictDoc exports passed. See VeloSim VSIM-M10-QUAL-066 and
verification/m10/partial-stream.json for runtime and mutation evidence.
Multiple operands, multidimensional and negative ranges, nonconstant
sizes, expression side effects and four-state runtime remain unqualified.

## VFE-M10-PKG-024 self-qualified package aliases

At 69f0994 a 12-bit alias of P::word_t declared within P became a single
bit in C++ and C#. The Rust test process aborted with stack overflow
0xc00000fd. Consult earlier declarations directly while the package
is under construction. Preserve existing typespec names on reuse.
The Rust package parameter cache also marks construction in progress.
Re-elaborate affected inputs. Missing aliases report VFE_PACKAGE_TYPE
at the package location. Cyclic cross-package references remain unqualified.

Ubuntu clang++-19 Release vfe_cpp_tests passed 126/126. LLVM 19
instrumentation on elaborator.cpp alone measured 8707/12452 lines and
4905/9674 branches. Lines 5624 through 5636 hit 11/11 lines and 11/14
branches. Windows cargo nextest run --manifest-path rust/Cargo.toml
--locked --test uhdm_tests --no-fail-fast passed 46/46 after switching
the package location to its name token. SDK 11.0.101 dotnet test
csharp/tests/Vfe.FuzzTests --no-restore --filter FullyQualifiedName~PackageSelfTypeTests
passed 2/2. C# and Rust coverage unmeasured. No randomized parser fuzz.
See VeloSim VSIM-M10-QUAL-068 for the finite width sweep and mutation.

C++ also handles a nonparameterized class alias in this scope.
[C# and Rust class parity](https://github.com/jeffadickson/velosim-frontend/issues/19)
is open. Qualified parameterized classes still require specialization.

## VFE-M10-STATIC-025 — class specialization and lifetime

C++ elaboration now retains the declaring property in Actual_group and
uses the specialized graph for calls and inherited lookups. A static
method has no implicit receiver. Its ordinary local data still has
automatic lifetime. VFE_UHDM_METHOD_LOCAL_LIFETIME advertises this
distinction to consumers. Use the paired VeloSim generator from
VSIM-M10-QUAL-069.

On Ubuntu 24.04 the original graph aliased distinct Bank arguments.
The instrumented C++ test executable passed 127/127 after the change,
including class_static_identity with packed reload. From a configured
CMake build with the C++ tests enabled, build and run vfe_cpp_tests.
VeloSim compiler_static_identity exercises live properties and rejects
an instance property accessed without an object. LLVM 19 coverage of
elaborator.cpp from that directed simulator test alone was 1861/12601
lines and 1287/9888 branches. See verification/m10/static-identity.json
in VeloSim for hashes, commands and integration evidence.

Scope includes one signed int or inferred signed 32-bit parameter on
simple compilation-unit classes and positional class-valued arguments
with class defaults on eligible declarations. Mixed lists, primitive
type specialization and extern body replay remain open. For example,
One#(string)::create previously used an integer field. This now reports
VFE_STATIC_TYPE. C# and Rust parity is tracked at
https://github.com/jeffadickson/velosim-frontend/issues/20.

## VFE-M10-EXTERN-026 — specialized extern methods

The C++ elaborator retains out-of-line definitions by declaring class
and binds each body to its specialized prototype. Scalar string has one
type identity. Matching int defaults and class-valued arguments retain
their own identities. The single integral argument path converts byte,
shortint, integer, int, bit and logic formals up to 32 bits before
looking up the class. Module-local declarations participate in replay.

Rebuild vfe_cpp_tests in the paired CMake tree and run it. Ubuntu 24.04,
Clang 19.1.1 Release passed 128/128, including class_extern_specialization
after packed reload. VeloSim compiler_extern_specialization verifies live
data and rejects an unsupported real argument. The instrumented directed
test covered 1529/12654 lines and 1064/9936 branches in elaborator.cpp
under LLVM 19. A 512-observation byte oracle exercised 256 distinct
keys and 256 seeded aliases. See VeloSim verification/m10/extern-specialization.json.

This does not qualify late extern definitions that appear after a
specialization was already requested, arbitrary module captures,
type arguments with unpacked dimensions, general primitive conversions
or four-state constant evaluation. The C# and Rust elaborators lack the
corresponding class replay. Track their tests and implementation in
https://github.com/jeffadickson/velosim-frontend/issues/21.

## VFE-M10-DEFAULTS-027

The C++ elaborator binds trailing defaults in declaration order and
reuses the same class graph for explicit and implicit arguments.
Scalar real and virtual interface arguments have identity keys only.
A supported interface has no parameters or one int with a constant
value. The default expression resolves outside the calling class.
Using these arguments for runtime data remains unsupported.
Package-scope extern definitions now populate their class methods.

On Ubuntu 24.04 with Clang 19.1.1 the release vfe_cpp_tests executable
passed 129/129 including dependent_class_defaults after packed reload.
VeloSim compiler_dependent_types checks the live task and static counts.
LLVM 19 instrumented coverage of elaborator.cpp from this directed
test was 1538/12758 lines and 1066/10038 branches. For the commands
and limits see VeloSim verification/m10/dependent-types.json.
The C# and Rust elaborators still lack this class path. Port work is
tracked at https://github.com/jeffadickson/velosim-frontend/issues/22.

## VFE-M10-DRIVER-028

The net schema lacks a dedicated delay slot. Store a DelayControl in
Exprs on each logic net, and a separate DelayControl in ContAssign.Delay.
A declaration initializer is identified by VpiNetDeclAssign. Consumers
must distinguish this from a separate driver. Regenerate old databases
to recover previously discarded delay syntax.

driver_delay_slots checks both controls and malformed schema use in
C++, C# and Rust. Before guarding array nets the first replay threw an
invalid_argument for an array_var Exprs write. All three ports now reject
that case. C++ also checks the packed reload. C++ release passed 130/130
on Ubuntu 24.04. Windows .NET 11 passed 94/94 and cargo-nextest passed
47/47 UHDM tests. LLVM 19 covered 9180/12784 lines and 5246/10052 branches
of C++ elaborator.cpp. Coverlet 10.1.0 covered 16370/33463 lines and
10115/31538 branches of Vfe. cargo-llvm-cov 0.9.3 reported 16556/50730
lines across the Rust run with no branch data. These scopes differ.
See VeloSim verification/m10/inertial.json for commands and limitations.

## VFE-M10-RAND-029

C++ labels class definitions with vfe.random_fields version 1. Rebuild
older databases before enabling object randomization. Field VpiRandType
is 1 for ordinary, 2 for rand, 3 for randc. Named blocks carry source in
vfe.unsolved_constraint on the Constraint node. These are opaque blocks.
An empty Constraint_items list cannot be interpreted as true.
VFE_UNSUPPORTED_INLINE_CONSTRAINT rejects a previously dropped with
block in either a statement or expression. Zero-argument class function
statements now retain the function binding across packed reload. A task
slot lost the reference on reload during initial testing.

C++ release passed 132/132 tests including random_field_metadata and
class_statement_calls. LLVM 19 measured 9258/12821 lines and 5280/10068
branches of elaborator.cpp in the instrumented test run. See VeloSim
verification/m10/object-random.json for reproduction commands. C# and
Rust lack the equivalent class elaboration path. Both defects are tracked
at https://github.com/jeffadickson/velosim-frontend/issues/23.

## VFE-M10-CONSTRAINT-030

The two former timeouts t_constraint_operators and
t_constraint_global_randmode_subobj now reach an explicit unsupported
constraint solver diagnostic. t_constraint_extern also stops at generation.
These are failures. Packed C++ prototype ownership prevents an unconstrained
draw for externally defined constraints. C# and Rust metadata remain open
in [issue 23](https://github.com/jeffadickson/velosim-frontend/issues/23).

Three ports exercise nested sets, concatenations and malformed items.
Clang 19 Ubuntu 24.04 C++ 133/133, Windows .NET 11.0.101 C# 95/95,
Windows nextest parser tests 13/13. Covered lines and branches respectively
were 1874/2365 and 891/1390 for parser_members.cpp, 9260/12823 and
5284/10072 for elaborator.cpp (LLVM 19), 16432/33472 and 10136/31554
for Vfe (Coverlet 10.1.0), 10865/50765 lines for Rust (cargo llvm-cov
0.9.3, no branches reported). These scopes differ. The C++ libFuzzer
harness cpp/tests/constraint_fuzz.cpp with parser_members.cpp instrumented
completed 1000 inputs at seed 8501, max_len 24, timeout 3 seconds.
This checks termination on sampled inputs, not grammar conformance.
See VeloSim verification/m10/object-random.json for command records.

## VFE-M10-CONSTRAINT-031

The C++ packed contract vfe.hard_intervals.1 labels complete blocks of
simple field comparisons against nonnegative signed int decimal constants.
Constraint_items stores ordered operations. Unsupported terms, prototypes
and soft constraints keep the entire source opaque. C# and Rust parity
is tracked in [issue 23](https://github.com/jeffadickson/velosim-frontend/issues/23).

Ubuntu 24.04 Clang 19 release and LLVM-instrumented vfe_cpp_tests
each passed 133/133, including random_field_metadata after packed reload.
LLVM 19 elaborator.cpp coverage was 9325/12893 lines and 5323/10140
branches. VeloSim object_random.cmake also rejected mixed and oversized
declarations. See VeloSim verification/m10/intervals.json for commands.

## VFE-M10-RAND-032

Random cases use CaseStmt with VpiRandType 2, no controlling expression,
and one expression and action per CaseItem. Empty actions are NullStmt.
The first attempt preserved these nodes but t_randcase still stopped at
line 30. The constant function interpreter had treated unknown statements
as no-ops. Refusing that fold let the function execute at runtime.
Unsupported randsequence now produces VFE_UNSUPPORTED_RANDSEQUENCE.

Ubuntu Clang 19 release and instrumented vfe_cpp_tests both passed
134/134. LLVM 19 elaborator.cpp coverage was 9353/12926 lines and
5331/10150 branches. See VeloSim verification/m10/weighted-choice.json
for commands and the directed executable. C# and Rust follow-up for
both statement lowering and constant evaluation is in
[issue 23](https://github.com/jeffadickson/velosim-frontend/issues/23).

## VFE-M10-CTOR-033

With a=1 and b=2 defaults, the old pair emitted (1,2) for extends
B(.b(4)) and (4,0) for super.new(.b(4)). Both should bind (1,4).
The frontend now rejects these forms, omitted slots and
super.new(default) before lossy serialization. Ordered extends
arguments survive packed reload. The paired compiler executes
positional super calls and trailing literal defaults.

Ubuntu 24.04 Clang 19 release and LLVM-instrumented vfe_cpp_tests
each passed 135/135. LLVM 19 elaborator.cpp coverage was 9401/12936
lines and 5348/10146 branches. See VeloSim verification/m10/constructors.json
for commands. Full named binding and C# and Rust class elaboration
remain open in [issue 2](https://github.com/jeffadickson/velosim-frontend/issues/2).

## VFE-M10-IFACE-034

C++ generic ANSI formals use the actual instance's interface definition
before port expansion. Parameter and typedef forwarding reuse the
existing typed interface path. The packed test binds different concrete
definitions to the same relay and checks 7 and 13 separately. Direct
procedural and continuous writes are checked by declaration identity.
Indirect targets, multidimensional arrays, implicit connections and
method forwarding are not covered by this result. C# and Rust parity
is tracked in [issue 18](https://github.com/jeffadickson/velosim-frontend/issues/18).

Ubuntu Clang 19 release and instrumented suites each passed 136/136.
LLVM 19 elaborator.cpp coverage was 9438/12977 lines and 5383/10184
branches. Clearing generic bindings in an isolated copy failed
generic_interface_binding, 135/136 passed. The intermediate version
accepted t_interface_generic_modport_bad2. The final build diagnosed
the write at line 17. See VeloSim verification/m10/generic-interfaces.json
for command records and limitations.

## VFE-M10-IFACE-035 — forwarded interface calls

Clang 19.1.1 Linux release vfe_cpp_tests passed 138/138. The packed
round trip checks both owners. Five negative examples require
VFE_INTERFACE_CALL. LLVM 19 instrumented elaborator.cpp at -O0 with
the same tests passed 138/138 and measured 9570/13087 lines (73.13%)
and 5478/10280 branches (53.29%). This is whole-file coverage.
VeloSim verification/m10/interface-calls.json records replay commands,
32 visibility cases and a wrong-receiver mutation. C# and Rust remain
unverified and tracked under issue #18 comment 7692661858.

Scope is explicit scalar connections, simple named imports and ordered
input arguments. No claim for array dispatch, prototypes, default
arguments, output/ref copyback or suspending tasks. A named argument
is diagnosed even where legal in SystemVerilog.

## VFE-M10-BITS-036 — class property widths

C++ frontend Linux Clang 19.1.1 release vfe_cpp_tests passed 140/140,
including packed database checks for 35, 13 and 71 and negatives for
a missing member, string and parameterized layout. Subtracting one
from the returned width in a disposable elaborator caused exactly
class_property_bits to fail (139/140 passed). LLVM 19 -O0 instrumentation
of elaborator.cpp with all 140 tests measured 9633/13135 lines (73.34%)
and 5543/10332 branches (53.65%). class_property_bits itself measured
33/34 lines and 30/40 branches excluding the diagnostic lambda.

The lookup reads declared VpiSize for simple integral properties.
VFE_CLASS_BITS reports the handle declaration location. The use site remains unavailable.
Specialized layouts, other property types and longer member chains
remain outside the demonstrated scope. See VeloSim verification/m10/
class-widths.json for reproduction and pinned differential checks.
C# and Rust parity remains open on #18 comment 7694295176.

## VFE-M10-VIF-037 — virtual interface identity

Clang 19.1.1 Linux release vfe_cpp_tests passed 141/141. The packed UHDM
round trip distinguishes a plain definition, a restricted view and an
explicit specialization. LLVM 19 -O0 elaborator.cpp with 141/141 passing
measured 9637/13139 lines (73.35%) and 5551/10344 branches (53.66%).
The consumer rejects restricted and unbound views. The original consumer
accepted a write to an input-only view when this metadata was absent.
See VeloSim verification/m10/virtual-inputs.json. No runtime handle
storage, modport access implementation or specialization records are
claimed here. C# and Rust remain open under #18 comment 7696072636.

## VFE-M10-EVENT-038 — named event triggers

The earlier elaborator dropped -> and ->>. A model with an armed stop
and a nonblocking trigger generated a binary that exited zero. The
corrected elaborator rejects both forms and delayed ->> instead of
emitting an executable with no trigger. This is a diagnostic-only
change. Named event storage, aliasing and wakeups remain open.

Linux Clang 19.1.1 vfe_cpp_tests passed 142/142 in release and LLVM 19
instrumented runs. The O0 elaborator.cpp run covered 9653/13151 lines
(73.40%) and 5560/10350 branches (53.72%). Removing the cases in an
isolated copy caused only named_event_trigger_diagnostic to fail.
C# and Rust parity remains open on #18 comment 7699335196. See VeloSim
verification/m10/armed-waits.json for commands and cases.

## VFE-M10-CONSTRAINT-040

A supported object randomize invocation owns a Constraint in With.
The receiver remains in Prefix for both task and function calls. The
same complete-block check as VFE-M10-CONSTRAINT-031 runs before
publishing terms. A nonempty variable selection, explicit scope list,
soft item, expression outside the hard interval subset or unsupported
receiver form cannot silently discard the constraint. Field eligibility
and static visibility are checked by the paired VeloSim backend under
VSIM-M10-QUAL-094. Consumers predating that backend may ignore With.
Use the paired versions in VeloSim verification/m10/inline-intervals.json.

The previous frontend library failed the new random_field_metadata
check. The instrumented frontend passed 144 tests. LLVM 19 coverage of
elaborator.cpp was 9823/13319 lines and 5650/10470 branches in that run.
The token harness cpp/tests/inline_constraint_fuzz.cpp completed 2048
libFuzzer runs with seed 2238 and max_len 24. Only the harness was
compiled with fuzzer instrumentation. This is bounded testing, with no
sanitizer claim. C# and Rust parity remains open in
[issue 25](https://github.com/jeffadickson/velosim-frontend/issues/25).

## VFE-M10-CONSTRAINT-041 (C++ port)

The new hard_membership_ranges transport test failed against the prior
library. The membership_missing_operand regression also covers the
previously accepted dangling comma. The instrumented suite passed
146/146. LLVM 19 line and branch coverage was 73.90% and 54.05% for
elaborator.cpp and 77.71% and 63.76% for parser_expressions.cpp.
Both StrictDoc exports succeeded. See VeloSim verification/m10/constant-membership.json
for commands, the finite enumeration oracle and downstream negative checks.
C# and Rust parity remains open in [issue 26](https://github.com/jeffadickson/velosim-frontend/issues/26).

## Singleton unpacked concatenations (VFE-M10-CONSTRAINT-042)

The packed round-trip test failed with the prior library. The instrumented
and release C++ runs each passed 147/147. LLVM 19 measured 73.98% lines
and 54.11% branches of elaborator.cpp in the frontend suite. The new
sequence_fuzz.cpp harness ran 4,096 libFuzzer inputs with seed 2238,
maximum length 24. Fuzzer instrumentation is limited to the harness.
See VeloSim verification/m10/singleton-sequence.json for exact commands,
reference limitations and downstream tests. [Issue 27](https://github.com/jeffadickson/velosim-frontend/issues/27)
tracks C# and Rust parity.

## Array constraint terms (VFE-M10-CONSTRAINT-043)

The new packed-graph test failed on the prior library. Both instrumented
and release suites passed 148/148 after the change. LLVM 19 measured
74.39% line and 54.30% branch coverage in elaborator.cpp. The libFuzzer
array_constraint_fuzz.cpp harness ran 4,096 inputs, seed 2238, maximum
length 24. Fuzzer instrumentation covers the harness. No sanitizer claim.

Version 3 retains array targets as internal SysFuncCall nodes with names
vfe.array.size, vfe.array.each, vfe.array.at and vfe.array.last. The first
argument references the field. A second argument is the index for at or
the unsigned hex literal width for each. Bounded queues lack the positive
vfe.unbounded_sequence.1 attribute. A consumer must reject unknown shapes
and unsupported relations. See VeloSim verification/m10/array-constraints.json
for downstream verification and [issue 28](https://github.com/jeffadickson/velosim-frontend/issues/28)
for C# and Rust parity.

## Reduction operands (VFE-M10-CONSTRAINT-044)

The packed transport test failed against cd2dcc6. The instrumented and release C++ suites then passed 149/149. LLVM 19 measured 74.47% line and 54.43%
branch coverage in elaborator.cpp. Expanded array_constraint_fuzz.cpp
ran 4,096 libFuzzer inputs, seed 2238 and maximum length 24 with fuzz
instrumentation on the harness. StrictDoc HTML export succeeded.

The vfe.array.sum, product, and, or and xor selectors retain one field
reference. A resolved single fixed dimension has the vfe.fixed_sequence.1
attribute. Unknown selectors must be rejected by older consumers.
See VeloSim verification/m10/array-reductions.json and
[issue 29](https://github.com/jeffadickson/velosim-frontend/issues/29)
for pending C# and Rust parity.

## Three-port sv-tests and packed typespecs, 2026-12-14

See [reproduction and scope](scripts/svtests/README.md) for
VFE-M10-SVTESTS-001 and VFE-M10-UHDM-AXES-001. Before (7e152d3),
12/18 port-probe comparisons matched, with all three readers showing
flat typespecs on packed.sv and origins.sv. After, all 18 matched.
The extra range on a C++ variable did not repair a flattened typespec
for readers inspecting types. Preserve both. VeloSim extract_range reads
variable ranges first and ts_width multiplies all dimensions.

A rollback of just C++ on packed.sv produced one mismatch with the two
unchanged ports matching. A malformed port declaration produced zero
matches. Surelog exited 139 on that input, recorded as unresolved
reference evidence. See baseline.jsonl, verified.jsonl and negative.jsonl
under scripts/svtests. This is a finite structural comparison.

C++ frontend tests 154/154. C++ libFuzzer harness packed_fuzz.cpp
completed 4096 executions, seed 2238, lengths up to four, with a two-byte
seed 10 30 hex. Only the harness had fuzzer instrumentation. Three Python
contract tests passed. The revised matrix also ran the two chapter 26
fixtures on all ports with six acceptances. The all-fixture baseline
runs separately on pre-fix binaries with no simulator credit.

Coverage is line/branch percent within each listed scope. LLVM 19
measured 75.28/54.52 in elaborator.cpp for the C++ unit binary alone
and 92.75/68.52 for ports.cpp in the initial comparison. The combined
CLI profile had mismatched functions and is excluded. dotnet-coverage
18.12.0 measured 91.57/68.57 in Differential and 8.59/4.46 in Vfe on
the final six probes. coverage.py 7.10.7 measured 109/115 statements
and 42/50 branches across matrix.py and Vfe.py with the tests and the
chapter 26 sample. Rust coverage unmeasured. Dedicated C# and Rust
unit suites and extended named-type permutations remain to be checked.
No solver or simulator qualification is inferred.

## sv-tests secondary baseline and diagnostic review

On the 2575509 compiler sources, cargo test --offline --test uhdm_tests
passed all 47 Rust cases and the C# Vfe.Tests Release executable
passed 95/95. The final matrix adapter records managed DLL hashes and
selects the first error ahead of incidental warnings. Three adapter tests
and six chapter 26 invocations passed. coverage.py measured 116/122
statements and 45/54 branches of the two adapter files for those runs.

The 197 extras per port used the older 7e152d3 producers. See
scripts/svtests/extras-summary.json. Each missed four negatives and
rejected one negative requiring review. C++ accepted 181 positives and
rejected 11 UVM testbenches. C# and Rust accepted 192 positives each.
The first C++ error on all eleven was an unsupported class type argument
at uvm_misc.svh line 308. The other ports accepting that source does
not establish that they elaborated the specialization correctly.
Baseline Vfe.dll SHA-256 was
eb654b3b9c010ce026ba6e1d06730c4f474fd6b61003f8d6ac387f86c67ce10f.
The chapter baseline is separate. No simulation passes are inferred.

## Packed integral type arguments (VFE-M10-CLASS-PACKED-001)

C++ class replay keys now use the integral state domain, signedness
and ordered bounds for explicitly dimensioned bit and logic types.
The matching key shares one instance across aliases. Unpacked arrays,
struct elements and unresolved scalar placeholders are excluded.
The new packed_class_type_identity test failed on 2575509 with an
unsupported specialization and passed after correction. The entire
C++ binary passed 155/155. LLVM 19 measured 75.29% lines and 54.55%
branches for elaborator.cpp on the new unit binary alone. StrictDoc
HTML export passed. No general UVM qualification is inferred.
[C# and Rust parity](https://github.com/jeffadickson/velosim-frontend/issues/37)
remains open.

## Busy-host execution

With expanded deadlines the four adapter contracts passed. Coverage.py
measured all 35 Vfe.py statements and 17 of 18 branches. The six directed
probes on 2575509 matched on all 18 comparisons under the revised helper.
dotnet-coverage measured 91.57% lines and 68.57% branches in Differential.
The isolated sv-tests baseline adopted the new plugin for subsequent
processes at 21:17 UTC, approximately 659 chapter rows into the run.
Use per-test headers for exact provenance.

## 2026-12-14 — VFE-M10-RS-001 and VFE-M10-CLASS-SCALAR-001

All three ports agree on the direct elaboration exits of the 16 pinned
chapter 18.17 fixtures. Six positives accepted, six unsupported. Four
negatives rejected, of which the two 18.17.2 missing-variable cases
report VFE_RS_GUARD at line 23. No diagnostic credit for the others.
Do not infer full chapter parity. Production guards currently check
bare identifiers, not every subexpression. A bounded expansion can
reject valid deeper or recursive designs.

The previous C# and Rust CLIs returned success with only initialization
in sequence_actions.sv and accepted sequence_cycle.sv. The new models
contain all eight assignments, a repeat, a weighted choice and a
conditional, and the cycle is rejected. Deleting the final action
made the reader fail on all three ports. Duplicate and undefined
productions were rejected. VeloSim ran the directed model to 10.
See scripts/svtests/README.md and VeloSim VSIM-M10-QUAL-108.

C++ resolved ten scalar method calls with the expected identity groups.
C# and Rust still resolved zero in the independent reader. See
[issue 38](https://github.com/jeffadickson/velosim-frontend/issues/38).
The UVM resource database scalar argument errors disappeared on
18.10--dynamic-constraint-modification_0.sv. That test remains rejected.

Ubuntu-24.04, Clang 19, C++ unit tests 156/156. LLVM source coverage
for elaborator.cpp on these units was 75.35% lines and 54.36% branches.
Coverlet 10.1.0 on sequence_actions.sv alone hit 152/510 lines and
143/504 branches in UhdmElaborator.Statements.cs. Rust coverage was
not collected. These are different scopes. No fresh full C# or Rust unit
run, fuzz campaign or distribution qualification in this checkpoint.
StrictDoc exported both draft requirement sets.

## 2026-12-14 — VFE-M10-CLASS-CALLBACK-001

The C++ static type cache already publishes each class before lowering
methods. Checking only the active template incorrectly rejected a
reference from Family#(Row,Derived) to Family#(Row,Root). Reuse the
published tuple, reject an unpublished matching tuple, and limit
nested type replays to 32. Value-parameter recursion is unchanged.

On b91d890 the new nested_callback_type_identity test alone failed.
With the change 157/157 C++ tests passed. LLVM 19 instrumented
elaborator.cpp at 75.36% lines and 54.38% branches for this suite.
StrictDoc exported the draft. In an empty build directory run
`velosim_cc --binary --top t --Mdir model --verilator-compat callback_identity.sv`
with the fixture from scripts/svtests. The 01d170d backend and new
frontend produced model/Vt and printed callback identity 5.
The original chapter 18.10 dynamic constraint and 18.13.1 urandom_1
replays each lost the 18 recursive callback errors. Both still fail.

C# and Rust on b91d890 had zero of the five top-level resolved
method calls in reloaded models. See [issue 39](https://github.com/jeffadickson/velosim-frontend/issues/39).
No new fuzz or mutation campaign or full managed or Rust suite for
this C++ change. Depth exhaustion is not independently exercised.

## VFE-M10-IFACE-ALIAS-001

All three parsers accept dotted type parameter defaults. C++ resolves
the actual instance before its consumers and uses a uniform element
specialization indexed over the formal range. This does not qualify
mixed-specialization arrays, late defparams or forward value references.
Rust and C# diagnose the unimplemented binding (issue 40). With
`--uhdm-dump scripts/svtests/interface_alias.sv` both exited 1 with
VFE_INTERFACE_TYPE at lines 12 and 5. Rust used cargo build -j 1
--locked --offline. C# used dotnet build src/Vfe.Cli -c Release
-m:1 -p:UseSharedCompilation=false -p:NuGetAudit=false on .NET 11.
No line or branch coverage measured for those two ports.

Instrumented Clang 19 C++ tests passed 158/158 including the packed
round trip, different declared bounds and unknown member negative.
LLVM coverage on that run gave lines/branches 75.50%/54.61% for
elaborator.cpp and 80.03%/64.97% for parser_members.cpp. No new
mutation or fuzz results. StrictDoc exported the draft successfully.
Before the final header diagnostic, on the original Verilator v5.050
Python drivers with VeloSim 969eb8a
all 24 t_lparam_assign_iface cases simulated and passed. The initial
scalar implementation failed the second array test. Propagating the
specialization to formal indices recovered it in a fresh group.
The first setup attempt missing upstream_host.cpp was discarded as
infrastructure failure. See VeloSim verification/m10/interface-alias.json.

A separate header probe with `module t #(parameter type T = x.data_t) (); endmodule`
was rejected by all ports. C++ reran all 158 tests with this guard.
The cross-port probes check diagnostic rejection only.

## VFE-M10-IFACE-ALIAS-002

C++ delays transitively dependent named aliases, packed struct and
union declarations until the body pass. Validate with vfe_cpp_tests
including interface_dependent_struct_width. Clang 19 with LLVM
instrumentation passed 159/159, with elaborator.cpp line coverage
75.65% and branch coverage 54.72%. No new mutation or fuzz run.
This covers preceding local declarations, with the same limitations
on forward parameters and late defparam as VFE-M10-IFACE-ALIAS-001.
No C# or Rust credit pending issue 41.

## VFE-M10-PROC-PRED-001

The integer parameter evaluator replaced a false five-bit shift
comparison with unconditional $stop on line 3. With backend ee67ae6
the before model exited 1. The updated model exited zero and printed
predicate widths verified. Replay scripts/svtests/procedural_conditions.sv
with --binary --verilator-compat --top t in separate fresh directories.
An intermediate removal of all pruning failed the EN override unit test.
Direct identifier pruning was retained in all three final ports.

C++ passed 160/160 including packed reload. Clang 19 LLVM profile of
elaborator.cpp measured 75.64% lines and 54.61% branches. Rust passed
48/48 via cargo test --test uhdm_tests -j1 --locked --offline --
--test-threads=1. C# passed 96/96 via dotnet run --project
tests/Vfe.Tests -c Release on .NET 11. Each port checks three retained
branches after reload. No Rust or C# source coverage, fuzz or mutation
score for this change. The added structure can expose previously hidden
unsupported operations. Other constant-folding contexts remain unqualified.

## VFE-M10-DIST-001

The C++ elaborator now emits vfe.dist.1 on a single hard scalar
distribution with a simple target. Ordered Constraint_items are
SysFuncCall records named vfe.dist.each (:= or implicit) and
vfe.dist.range (:/). Tf_call_args holds the target RefObj, inclusive
low and high Constant and either a weight Constant or field RefObj.
Unsized or unsigned sized decimal literals must be nonnegative and fit
their stated width and INT_MAX. No source string reparsing. The backend
checks field types, overlap and domain compatibility before sampling.

Ubuntu Clang 19, -std=c++26 -march=native -O0 -fprofile-instr-generate
-fcoverage-mapping for elaborator.cpp and test_main.cpp, linked with
the unchanged frontend objects from 3ec77bb Release. 163/163 tests
passed, including scalar_distribution through packed reload, mixed,
dependent, truncating and soft cases. Linked array_constraint_fuzz.cpp
with -fsanitize=fuzzer and the same elaborator and archive. Ran
-seed=2238 -max_len=24 -runs=4096 -rss_limit_mb=0, no failed invariants.
Only the harness had fuzzer instrumentation. LLVM 19 combined coverage
for elaborator.cpp was 76.29% lines and 55.16% branches. A VeloSim
model mutation substituting per-value for per-range mass stopped at
dist.sv line 25. No independent frontend mutation score.

C# Parser.Expressions.cs and Rust parser_expressions.rs both parse
dist, but neither has parity for the prerequisite class constraint
metadata. [Issue 43](https://github.com/jeffadickson/velosim-frontend/issues/43)
tracks the typed distribution contract and tests alongside issue 23.
Do not claim cross-port support.

## VFE-M10-DIST-002

The packed vfe.dist.2 contract adds signed unsized decimal lower and
upper bounds, simple endpoint references, and foreach selectors.
A vfe.dist.foreach.each or vfe.dist.foreach.range target is emitted only
for an exact match of array name and binder. Dynamic bounds are RefObj
nodes. Existing nonnegative scalar terms retain vfe.dist.1. The combined
entry point is now lower_distribution. Rust parser_expressions.rs and
C# Parser.Expressions.cs parse distributions but do not have the same
constraint metadata. [Issue 44](https://github.com/jeffadickson/velosim-frontend/issues/44)
tracks the extension. Scalar parity remains open in issue 43.

Using the same Ubuntu Clang 19 instrumentation as VFE-M10-DIST-001,
164/164 C++ tests passed, including packed reload of negative and live
bounds and three malformed iterator cases. Initial seed 2238 fuzzing
found a stale harness assertion on bytes 88 00 (minus zero). The old
oracle required v1 for every accepted distribution. The revised harness
validates both tags and scalar target and argument invariants. The saved
input and 4096 runs at max length 24 then passed. No product change to
bypass this case. LLVM 19 coverage of elaborator.cpp was 76.36% lines
and 55.29% branches. The consumer detected changing the range multiplier
to per-value on the four-element distribution at line 30.

## VFE-M10-DIST-003

C++ lower_distribution emits vfe.dist.3 for a scalar if/else with
matching ordered singleton values and positive literal masses. Each
term extends the four distribution operands with the guard RefObj
and false-arm mass. The fourth operand holds the true-arm mass.
Consumers must check the selector type and reject unsupported graphs.
The C# and Rust ports lack the tag. See [issue 45](https://github.com/jeffadickson/velosim-frontend/issues/45).

Clang 19 O0 instrumented C++ test_main passed 164/164. The initial
distribution_domains run failed because separated list size counted
commas. Tests now cover packed round trips, both length mismatches,
different values and an absent else. llvm-cov-19 measured elaborator.cpp
76.45% lines and 55.33% branches on the final unit run. The existing
array_constraint_fuzz ran 4096 inputs with seed 2238, max_len 24.
It does not specifically fuzz conditional arms. In the consumer,
inverting selector polarity in the generated model triggered the
seeded conditional test at line 21. StrictDoc HTML export passed.

## VFE-M10-DIST-004

For a guarded foreach, vfe.dist.4 adds one to 32 ordered guard
RefObjs to the four operands of each vfe.dist.foreach term. Both
constraint arrows and parenthesized expression arrows contribute
antecedents. An if without else can also contribute a named condition
or equality to 1'b1. Consumers must validate that the referenced
fields are stable one-bit values. [Issue 46](https://github.com/jeffadickson/velosim-frontend/issues/46)
covers the C# and Rust ports.

Clang 19 O0 coverage build of test_main passed 164/164 including
packed round trips, captured iterator and else rejection. llvm-cov-19
measured elaborator.cpp at 76.54% lines and 55.44% branches.
array_constraint_fuzz with seed 2238 ran 4096 inputs, max_len 24.
This existing array harness does not specifically fuzz guard syntax.
StrictDoc HTML export included VFE-M10-DIST-004.

## VFE-M10-DELAY-002

The C++ procedural delay path now prints preprocessed tokens without
trivia. With ae3910a, a timed task backend still rejected the macro
at line 52 of t_timing_delay_callstack. After this change the driver
passed and both elapsed-time and counter guards ran in a separate
replay. No change to driver delay lowering. [Issue 47](https://github.com/jeffadickson/velosim-frontend/issues/47)
tracks C# and Rust verification.

Clang 19 instrumented test_main passed 165/165 including packed
macro expansion and comment handling. llvm-cov-19 measured elaborator.cpp
76.69% lines, 55.55% branches. Existing array_constraint_fuzz ran
4096 inputs, seed 2238, max_len 24. This does not fuzz timing.
No dedicated include or frontend mutation run. StrictDoc HTML export
passed.

## VFE-M10-QUEUE-001

The C++ ArrayVar builder emits vfe.bounded_queue.1 if any queue
dimension has a maximum. The marker allows consumers to reject
unsupported growth. It does not encode or enforce capacity. Earlier
packed graphs cannot establish boundedness and must be regenerated.
[C# and Rust tracking](https://github.com/jeffadickson/velosim-frontend/issues/48)
includes flat and nested reproductions.

Clang 19 instrumented test_main passed 166/166 including queue_bounds
round trips. llvm-cov-19 measured elaborator.cpp at 76.70% lines and
55.58% branches. Existing array_constraint_fuzz ran 4096 inputs with
seed 2238 and max_len 24. This harness does not target bounded queues.
StrictDoc HTML export passed. No frontend mutation run.

## December 15, 2026 • VFE-M10-QUEUE-002

C++ queue_outer_domains covers packed round-trip for fixed and
associative outer domains. Ubuntu clang++-19 instrumented O0 test_main
(outer196) passed 167/167. llvm-cov-19 elaborator.cpp 76.71% lines,
55.62% branches. array_constraint_fuzz -seed=2238 -max_len=24 -runs=4096
completed without a crash (general array checks). StrictDoc export passed.
See VeloSim outer-queues.json for consumer replay. Re-elaborate existing
inputs. [Issue 49](https://github.com/jeffadickson/velosim-frontend/issues/49)
tracks C# and Rust parity. No cross-port closure claimed.

## VFE-M10-QUEUE-003 • December 15, 2026

The original nested queue input failed at procedural singleton rows
after the backend first accepted class storage. Lower declarations,
direct assignments and queue pushes using the remaining unpacked rank.
In Ubuntu clang++-19 O0 with -fprofile-instr-generate -fcoverage-mapping
the cpp/tests/test_main.cpp suite passed 168/168 (shape201).
llvm-cov-19 elaborator.cpp 76.74% lines and 55.66% branches.
array_constraint_fuzz -seed=2238 -max_len=24 -runs=4096 completed.
The fuzz target exercises array constraints, not all row constructions.
StrictDoc export passed. Re-elaborate affected source. C# and Rust
[issue 50](https://github.com/jeffadickson/velosim-frontend/issues/50)
extends issue 16. Procedural targets requiring hierarchical type lookup
remain outside the direct declaration path. See VeloSim shape-owners.json.

## VFE-M10-QUEUE-004 • December 15, 2026

In Ubuntu clang++-19 O0, iter204 cpp/tests/test_main.cpp passed
169/169. llvm-cov-19 elaborator.cpp 76.82% lines and 55.68% branches.
array_constraint_fuzz -seed=2238 -runs=4096 -max_len=24 completed.
StrictDoc HTML export passed. VeloSim nested_sequences.cmake exercises
the actual generated module, class and descending row loops. A
shadowing example previously compiled with the wrong j and stopped.
The corrected probe passed. Removing live row lengths from a generated
copy tripped the directed check. See VeloSim iterator-owners.json.

Direct nested ArrayVar graphs only. Unpacked dimensions flattened
before lowering, multi-key associative iteration and solver predicates
need separate work. [Issue 51](https://github.com/jeffadickson/velosim-frontend/issues/51)
tracks C# and Rust, both of which still read only the first iterator.

## VFE-M10-INTERVAL-004 • December 15, 2026

Named and inline hard blocks containing known sized scalar RHS operands
use vfe.hard_intervals.4. INT and UINT encode sign, VpiSize encodes
literal width, payload is the width-masked bit pattern. An older reader
must reject the version. Keep range endpoints and iterator constraints
on their existing paths. The previous frontend 3b0e37a rejected both
inline calls of t_randomize_prepost_with_baseref.

Ubuntu clang++-19 O0 instrumented typed207 passed 170/170 tests including
packed reload, unknown digits and unsupported width. llvm-cov-19 measured
elaborator.cpp 76.86% lines and 55.74% branches. The updated
inline_constraint_fuzz.cpp completed -seed=2238 -max_len=24 -runs=4096.
StrictDoc HTML export passed. C# and Rust lack this block encoding,
tracked in [issue 52](https://github.com/jeffadickson/velosim-frontend/issues/52).
See VeloSim sized-constraints.json for driver controls.

## VFE-M10-INTERVAL-005 • December 15, 2026

The C++ elaborator stores RefObj.Actual_group pointing at the EnumConst
for an unqualified scalar RHS label of width 1–32 in == or !=. Consumers
must check receiver visibility and membership by declaration identity.
Reject unresolved initializers and incomplete expanded label sets for
random fields. Older readers must reject the vfe.hard_intervals.5 tag.
2fcafb7 rejected t_randomize_prepost.v:85 before elaboration completed.

Ubuntu clang++ 19.1.1 -O0 -fprofile-instr-generate -fcoverage-mapping
on the changed elaborator and test translation units with the prior
Release library passed 171/171 including packed reload and rejections.
llvm-cov-19 measured elaborator.cpp lines 11786/15325 (76.91%) and
branches 6715/12024 (55.85%). The token harness inline_constraint_fuzz.cpp
linked with -fsanitize=fuzzer ran -seed=2238 -max_len=24 -runs=4096
-rss_limit_mb=0 with initial input hex 16 01 17 03. Only the harness
had fuzzer instrumentation. No full-library sanitizer claim.
See VeloSim verification/m10/enum-constraints.json for paired tests.
C# and Rust do not yet encode these blocks. Track the missing lowering,
shadowing and parity regressions in
[issue 53](https://github.com/jeffadickson/velosim-frontend/issues/53).

## VFE-M10-INTERVAL-006 • December 15, 2026

C++ marks explicit local::input scalar equality with vfe.hard_intervals.6.
The RHS uses the caller IoDecl, even if the receiver has a same-name field.
Existing tags retain their meanings. Earlier readers must reject version 6.
A fixed unpacked formal originally survived the scalar check in separate
port declarations and extern methods. Both now produce a located rejection.

Ubuntu clang++ 19.1.1 -O0 -fprofile-instr-generate -fcoverage-mapping
on the elaborator and test translation units with build214 Release library
passed 172/172 including packed reload and nine invalid forms.
llvm-cov-19 measured elaborator.cpp lines 11858/15375 (77.13%) and
branches 6780/12088 (56.09%). The token harness linked with
-fsanitize=fuzzer ran -seed=2238 -max_len=24 -runs=4096 -rss_limit_mb=0
with initial hex seeds 16011703 and 0001191a1b03. Only the harness had
fuzzer instrumentation. No sanitizer or complete syntax coverage claim.
See VeloSim verification/m10/caller-constraints.json. Scoped-name handling
in C# and Rust still lacks this call-local contract, tracked in
[issue 54](https://github.com/jeffadickson/velosim-frontend/issues/54).

## VFE-M10-SCOPE-001 • December 15, 2026

The explicit std:: form lowers to a vfe.std.randomize.1 method node.
Prefix.Actual_group identifies storage, not a randomized object.
Constraint selectors refer to the same declaration. A sequence read in
an inside set is distinct from a target. Ordinary dynamic membership
retains VpiInsideOp to avoid wildcard comparison against a whole array.

Ubuntu clang++ 19.1.1 instrumented the changed elaborator and test
translation units at -O0 with -fprofile-instr-generate -fcoverage-mapping
and linked the build218 Release library. 173/173 tests passed including
packed reload and seven rejections. llvm-cov-19 measured elaborator.cpp
lines 11973/15490 (77.30%) and branches 6891/12234 (56.33%). The
inline_constraint_fuzz.cpp harness ran 4096 cases with -seed=2238
-max_len=24 -rss_limit_mb=0 and initial hex inputs 16011703,
0001191a1b03, 78000b0c1c0d03 and 711d091c1e201f0a1c1e201f052103.
Only the harness used -fsanitize=fuzzer. No sanitizer claim.
See VeloSim verification/m10/scope-constraints.json for end-to-end
checks. [Issue 55](https://github.com/jeffadickson/velosim-frontend/issues/55)
tracks missing C# and Rust behavior.

## VFE-M10-SCOPE-002 • December 15, 2026

The three selected_scope_draws tests exercise the same SV source and
packed reload checks. Before implementation C++ rejected elaboration,
C# and Rust produced zero of three MethodFuncCall nodes. All three
now retain the root declaration, ordered member path, subscript argument,
shared Prefix and inside operand for the three cases. Four negatives
cover index mismatch, reversed ranges, unbound sources and soft constraints.
The protocol vfe.std.randomize.2 carries terminal indices in Tf_call_args
and member names in HierPath.Path_elems. A single plain reference with
a plain set still uses version 1. This is a graph contract. Class storage,
array lifetime and simulator execution were checked on C++ only.
[Issue 55](https://github.com/jeffadickson/velosim-frontend/issues/55)
remains open for the broader scope contract.

* C++ Clang 19 instrumented test and elaborator units linked with the
  Release library from 02f4422 passed 174/174. LLVM line and branch
  coverage on elaborator.cpp was 77.55% and 56.51%. The inline token
  harness ran 4,096 inputs with seed 2238, max_len 24 and rss_limit_mb 0.
  Initial bytes were 612322251e201f0b0c1e0224071f0d03,
  612322251e071f0b0c1e0724021f0d03 and 78000b0c2322250d03.
  Only the harness used fuzzer instrumentation.
* C# .NET SDK 11.0.101 Release passed 97/97. Coverlet console 10.1.0
  on Vfe with Vfe.Tests.dll measured 49.23% lines and 32.27% branches.
  Same RailwayForge reference as the packed member test.
* Rust 1.99.1 cargo nextest and cargo llvm-cov nextest --json --summary-only
  each passed 100/100. elaborator.rs covered 7,686/11,606 lines (66.22%).
  Stable Rust supplied no branch counts. Tests used --locked --build-jobs 2
  --test-threads 2. The exFAT cache fell back to file copies.
* StrictDoc 0.33.1 exported M10-requirements.sdoc. See VeloSim
  verification/m10/selected-constraints.json for the matching simulator
  and mutation evidence.

## VFE-M10-SCOPE-003 • December 15, 2026

All three selected_dimensions tests failed on the missing axes before
the fix. With flattening, each resolved fixed axis has an ordered
vfe.fixed_axis.1 attribute containing signed decimal left:right. Physical
Ranges stays flat. The original 4:3 and 1:3 ranges survive packed reload,
as do both arguments. Constant storage is rejected. The shared
vfe.object.selection.1 example retains r.child.d and one index.
Object calls require separate downstream checks for active random
variables and class behavior. They do not grant write access to d.

Using the SCOPE-002 toolchain and coverage commands with the new tests,
C++ passed 175/175 (elaborator.cpp 77.65% lines, 56.59% branches),
C# passed 98/98 (Vfe assembly 49.28% lines, 32.34% branches) and Rust
passed 101/101 (elaborator.rs 7736/11637 lines, 66.48%, branches
unmeasured). The C++ inline token harness ran another 4096 inputs with
the same three seeds and options. StrictDoc 0.33.1 export passed.
See VeloSim verification/m10/member-constraints.json for mutations,
runtime limitations and reference comparisons. Issue 55 stays open.

## VFE-M10-SCOPE-004 • December 15, 2026

The joint_scope_draws fixture failed in all three ports before the
change. It now checks the packed reload of vfe.std.joint.1 with a local
and a dotted target, a caller bound and a dependent equality. Prefix
holds target zero, Tf_call_args the remaining targets in source order,
and With the enabled constraint. Negative cases include a duplicate,
a predicate without a target and a soft constraint. Code generation must
validate writable storage, signedness and supported arithmetic separately.

With the SCOPE-002 commands C++ passed 176/176 (elaborator.cpp 77.78%
lines, 56.72% branches), C# 99/99 (Vfe 49.36% lines, 32.52% branches)
and Rust 102/102 (elaborator.rs 7816/11709 lines, 66.75%, branch data
unavailable). The same C++ libFuzzer smoke test completed 4096 runs,
seed 2238. These are scoped graph checks. Only the C++ frontend ran the
original simulator drivers. Broader scope parity remains open in #55.
See VeloSim verification/m10/joint-constraints.json for finite enumeration
and two generated-model mutation checks.

## VFE-M10-SCOPE-005 • December 15, 2026

guarded_scope_draws initially failed on all three ports. After adding
the vfe.std.guarded.1 operation, checking only the comparison, range
and exclusion passed but missed a defect. Checking the receiver of
b.q[i].n then failed on C# and Rust, which emitted a bare field. They
now reuse the C++ HierPath shape for a non-dotted receiver after the
typed struct case. All three tests check packed reload of the bound
index, queue, field and operations. Prefix is the target, Tf_call_args
contains the guard and With holds the hard block. Backend validation
is still required before this graph can be simulated.

The SCOPE-002 test and coverage procedures measured C++ 177/177
(elaborator.cpp 77.86% lines and 56.80% branches), C# 100/100 (Vfe
49.40% lines and 32.60% branches) and Rust 103/103 (elaborator.rs
7846/11732 lines, 66.88%, branches unavailable). The same C++ inline
token harness passed 4096 runs with seed 2238. StrictDoc 0.33.1
exported the requirements. See VeloSim verification/m10/guarded-constraints.json
for C++ host simulation and two killed mutations. Other class paths
and simulation via the other two ports remain unverified.

## VFE-M10-INTERVAL-007 • December 15, 2026

object_path_inputs failed on the old C++ writer and produced zero
method calls on the old C# and Rust writers. All three now check the
same packed graph. A qualified target retains its full path and the
receiver's declaration. Explicit local:: module int inputs retain
Actual_group, while bare receiver inputs do not bind in caller scope.
A different receiver must be rejected. The versioned constraint
attribute is vfe.hard_intervals.7. Broader object randomization metadata
and unsupported shapes remain outside this shared graph test.

SCOPE-002 procedures with the paired f2cca9f Release library passed
178/178 C++ tests (elaborator.cpp 77.94% lines and 56.90% branches),
101/101 C# tests (Vfe 49.49% lines and 32.72% branches) and 104/104
Rust tests (elaborator.rs 7935/11828 lines, 67.09%, branches unavailable).
C++ inline token fuzz completed 4096 runs with seed 2238. StrictDoc
0.33.1 export passed. See VeloSim verification/m10/receiver-inputs.json
for C++ simulator results and two killed generated-model mutations.

## VFE-M10-INTERVAL-008 • December 15, 2026

A lone inline if without else can now retain two ordered operations in
vfe.hard_intervals.8. Only the second comparison constrains the target,
and only when the first is true. Both left operands must be relative
fields or match the exact receiver. The selector compares to an unsigned
decimal spelling within signed int range. The consequent compares to
such a literal, receiver input or explicit local:: module int. Consumers
must reject unsupported tags. Do not flatten this pair into a conjunction.

Before the change object_path_inputs failed in all three writers. After
packed reload, all retained three guarded and three ordinary calls in
that fixture. Using SCOPE-002 commands against the existing Release
support library, C++ passed 178/178 (elaborator.cpp 77.98% lines,
56.92% branches), C# 101/101 (Vfe 49.53% lines, 32.76% branches) and
Rust 104/104 (elaborator.rs 7970/11863 lines, 67.18%, branches unavailable).
Rust used exFAT incremental cache copies after hard link warnings.
C++ inline token fuzz completed 4096 runs, seed 2238. StrictDoc 0.33.1
export passed. See VeloSim verification/m10/guarded-members.json for
native execution using the C++ writer. The other ports were verified
at packed graph level only.

## VFE-M10-INTERVAL-009 • December 15, 2026

A single inline foreach over an unqualified sequence on a simple
object receiver can carry a block of hard comparisons on scalar
members. The vfe.handle_foreach.1 attribute identifies a ConstrForeach
whose Variable is the sequence name, VpiLoopVars contains one int
binder and Constraint_exprs lists the comparisons in source order.
Within this contract each left RefObj denotes a member of the current
element. Every source subscript must match the same binder. Right
operands are nonnegative decimal int literals. Reject unknown tags,
other selectors and unsupported terms. Run handle_foreach in all
three suites. It checks collection, iterator, member and literal after
packed reload, plus rejection when the second term changes its index.

The test failed before implementation in all three ports. Using SCOPE-002
procedures and the 56698d6 support library the C++ suite passed 179/179
(elaborator.cpp 78.07% lines and 56.95% branches), C# passed 102/102
(Vfe 49.65% lines and 32.83% branches), Rust passed 105/105 (elaborator.rs
8052/11953 lines, 67.36%, branch measurement unavailable). Rust used
incremental cache copies on exFAT. StrictDoc export passed. The existing
C++ inline token harness ran 4096 cases, seed 2238, without claiming
comprehensive generation of this new shape. See VeloSim handle-foreach.json
for C++ host results. Executing C# and Rust graphs remains unverified.

## VFE-M10-INTERVAL-010 selected handle comparisons

The handle_slot packed reload tests failed on all ports before the change.
C++ 180/180, C# 103/103 and Rust 106/106 passed after it. All writers
recognize both identifier selectors and subscripts after member access.
The tests retain 8'd3 and reject a different receiver index. Clang 19
inline token libFuzzer completed 4096 runs with seed 2238. LLVM line and
branch coverage on elaborator.cpp was 78.24% and 56.98%, Coverlet on Vfe
49.75% and 32.94%, Rust elaborator.rs 67.58% line (branches unavailable).
StrictDoc export passed. See VeloSim verification/m10/selected-solves.json
for the C++ consumer and reference observations. One slot only.

## VFE-M10-INTERVAL-011 receiver bounds

All ports rejected the new positive example before implementation.
Receiver_bounds now survives packed reload and 8'dx fails. Full suites
passed C++ 181, C# 104 and Rust 107. LLVM elaborator.cpp measured 78.25%
lines and 56.98% branches, Coverlet Vfe 49.86% and 33.09%, and Rust
elaborator.rs 67.71% lines (no branches). Inline libFuzzer completed
4096 runs, seed 2238. StrictDoc exported. See VeloSim receiver-bounds.json.
The shared test covers a receiver plus unsigned decimal comparisons.
Full ClassDefn metadata including declared inside ranges remains tracked
in [23](https://github.com/jeffadickson/velosim-frontend/issues/23) and
[52](https://github.com/jeffadickson/velosim-frontend/issues/52).

## VFE-M10-INTERVAL-012 one explicit property

The external explicit_field test failed on all ports before changes.
The former C++ rejection of randomize(x) with { x == 1; } is now
required to preserve the argument and predicate in the packed graph.
The soft variant still must be rejected. C++ 182, C# 105 and Rust
108 tests passed. LLVM elaborator.cpp measured 78.29% line and 56.97%
branch, Coverlet Vfe 49.90% and 33.15%, Rust elaborator.rs 67.81%
line (branches unavailable). The inline fuzz target completed 4096
runs at seed 2238. StrictDoc export passed. Class method bodies and
implicit this in C# and Rust remain dependent on issue 23. See VeloSim
verification/m10/explicit-field.json for execution and mutation checks.

## VFE-M10-INTERVAL-013 implicit input equalities

The implicit_formals test failed on 7c8cc3c. C++ 183/183 passed after
preserving this and both input identities on packed reload. Unresolved
input is a negative control. LLVM 19 measured 78.34% lines and 57.01%
branches in elaborator.cpp. Inline libFuzzer ran 4096 inputs with seed
2238. StrictDoc export passed. See VeloSim input-capture.json. Class
method lowering is still missing in C# and Rust, now explicitly tracked
in [issue 56](https://github.com/jeffadickson/velosim-frontend/issues/56).
Neither port was changed or requalified for this case.

## VFE-M10-INTERVAL-014 strict field ordering

The field_order regression failed on all ports before the change.
C++ 184, C# 106 and Rust 109 passed after packed reload checks with a
same-named caller local and an unknown-digit negative control. LLVM
elaborator.cpp measured 78.41% line and 57.09% branch, Coverlet Vfe
49.90% line and 33.18% branch, Rust elaborator.rs 67.84% line (branch
unmeasured). Inline libFuzzer ran 4096 cases at seed 2238. StrictDoc
export passed. See VeloSim field-order.json for C++ execution evidence.
Class declaration support in C# and Rust remains tracked in issue 23.

## VFE-M10-INTERVAL-015, specialized class bounds

C++ lower_hard_intervals uses the checked specialization's signed 32-bit value for a declared comparison. class_bound_specialization failed before the change (184/185) and passed afterward (185/185), including default, positive override and negative override. Clang 19 LLVM coverage of elaborator.cpp reached 78.44% lines and 57.16% branches. Inline token libFuzzer ran 4,096 inputs with seed 2238. StrictDoc 0.33.1 exported the requirements. VeloSim state-bounds.json records the separate two-state simulation checks and t_randomize_param_with. C# and Rust class definition lowering remains open in [issue 57](https://github.com/jeffadickson/velosim-frontend/issues/57).

## VFE-M10-INTERVAL-016, decimal exclusion

decimal_exclusion failed in all three ports before the writer changes. With the changes C++ passed 186/186 (Clang 19), C# passed 107/107 (Release) and Rust passed 110/110 (nextest). Each packed graph retained two operations and the signed INT:1000 endpoint with width 32. The mixed soft expression failed closed. C++ inline token libFuzzer completed 4,096 runs with seed 2238. StrictDoc 0.33.1 exported the requirements.

Line and branch coverage were 78.46% and 57.17% for C++ elaborator.cpp, 49.92% and 33.21% for the Coverlet Vfe assembly. Rust cargo llvm-cov measured 8,281/12,198 lines (67.89%) of elaborator.rs with no branch measure. The tests cover the inline graph. Full class declaration parity remains open. See VeloSim inherited-modes.json for execution on the C++ graph.

## VFE-M10-INTERVAL-017 | C# packed graph qualification

Only the C# source frontend changed. Use .NET SDK 11.0.101 and
RailwayForge 13cd00e3342683d21f19229c272b2dfc9bebfd7d alongside this checkout.
The existing native frontend already supported inheritance, scalar
specialization, dynamic class sequences and explicit var lists in the
earlier driver campaign. C++ and Rust filtered-order parity is deferred
under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).
Do not apply their pending patches or infer parity from these results.

The C# writer now establishes canonical class and method declarations
before resolving bodies, follows inherited scope without copying storage
and rejects cycles. It preserves discarded method returns and bare system
tasks. The previous C# output for a bare stop could run the next display
and exit successfully. The negative test now stops at the source line.
A runtime sequence uses its current size. Filtered order operands in
`vfe.field_order.2` distinguish receiver fields from signed 32-bit caller
inputs by declaration identity. A named integer specialization is restricted
to one signed int parameter with a nonnegative int decimal default or
override and scalar int properties. Unsupported bodies and argument forms
must not be counted as passing.

### Reproduce on Windows

Run in the frontend checkout with an existing writable artifact root.
Use a fresh output tree, then pass the resulting DLL to VeloSim's
`compiler_csharp_packed` CTest as described in its M10 qualification notes.

```powershell
foreach ($dir in @('csharp/src/Vfe.Cli','csharp/tests/Vfe.Tests','csharp/tests/Vfe.FuzzTests',$env:CODEX_ARTIFACT_ROOT)) {
    if (!(Test-Path -LiteralPath $dir -PathType Container)) { throw $dir }
}
$out = Join-Path $env:CODEX_ARTIFACT_ROOT ("vfe-" + [guid]::NewGuid())
if (Test-Path -LiteralPath $out) { throw $out }
New-Item -ItemType Directory -Path $out | Out-Null
if (!(Test-Path -LiteralPath $out -PathType Container)) { throw $out }
foreach ($project in 'csharp/src/Vfe.Cli','csharp/tests/Vfe.Tests') {
    dotnet build $project -c Release --artifacts-path $out -m:2
    if ($LASTEXITCODE) { throw $project }
}
if (!(Test-Path -LiteralPath "$out/bin/Vfe.Tests/release" -PathType Container)) { throw $out }
dotnet "$out/bin/Vfe.Tests/release/Vfe.Tests.dll"
if ($LASTEXITCODE) { throw 'frontend tests' }
$env:VFE_FUZZ_ITER = '256'
dotnet test csharp/tests/Vfe.FuzzTests -c Release --artifacts-path "$out/fuzz" -m:2 --filter FullyQualifiedName~ClassConstraintTests --results-directory $out
if ($LASTEXITCODE) { throw 'class properties' }
```

Release passed 113/113 plus the CsCheck property with PCG stream 1,
seed 266005 and one worker. Its 256 samples vary shadowing, spelling,
permutation and malformed duplicate names. An isolated mutation inverted
the caller filter membership check and was detected. Nine shrinks gave
`(1, 2, False)` with replay seed `dtXveqGbjIm1`. Coverlet.Console 10.1.0
with `--include '[Vfe]*' --format cobertura` on Vfe.Tests measured Vfe
50.41% lines and 33.86% branches. The Impl entry in
UhdmElaborator.Classes.cs measured 70.62% and 55.89%. Coverage excludes
the xUnit property and simulation runs. StrictDoc 0.33.1 exported both
documents. See VeloSim verification/m10/csharp-packed.json for the nine
standalone executions, two shared-source driver variants and seven
remaining rejected inputs.

## VFE-M10-INTERVAL-018 | C# inherited caller identity

A caller and target can share one base field declaration and have
different stored values. The C# writer now binds an explicit local::
reference to the caller declaration inside an instance method. A bare
name is resolved against the receiver first. Static methods, static
properties and unsupported property types fail closed. The native
consumer independently checks the active class and field identity.
C++ and Rust writer parity remains deferred under
[issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

Run the same Release, CsCheck and Coverlet commands as INTERVAL-017.
114/114 tests passed. Both ClassConstraintTests passed with 256 samples
each, one worker and PCG stream 1. Seed 268001 varied qualification,
field spelling and inheritance depth 0 through 6. Seed 266005 retained
the duplicate-filter and shadowing tests. Vfe measured 50.47% line and
33.94% branch coverage. The Impl entries for Classes.cs and Expressions.cs
measured 73.61/57.97% and 80.65/66.19% respectively. Removing the first
local:: from the directed simulator input triggered the source check
at line 23. No new Stryker score. See VeloSim csharp-caller.json for
execution evidence. Two original input diagnostics were removed at
t_randomize_method_with_scoping line 62 and t_randomize_method_with
line 58. Both inputs still contain unsupported predicates.

## INTERVAL-019 | Joint signed constraints over nested objects

Run the INTERVAL-017 Release and Coverlet commands. 115/115 tests
passed. Vfe measured 50.60% lines and 34.15% branches. ObjectGraph.cs
measured 92.10% and 74.54%. Negative tests include unrelated receiver,
unknown endpoint, unknown member and a soft conjunct. The first
implementation accepted a foreign path. The pre-existing object_path_inputs
test caught it and the writer now resolves inline paths against the
receiver before producing a block. Slang accepted the new graph fixture.
C++ and Rust remain deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).
VeloSim csharp-graph.json records the two focused driver runs.

## INTERVAL-020 | Packed alignment and enum guards

Class-local packed aliases and enum tags now survive serialization. Vfe.Tests Release on SDK 11.0.101 passed 116/116, including six rejected edits and identity, width and opcode checks in alignment_declarations_and_pins. Coverlet 10.1.0 measured 100% lines and 74.13% branches on UhdmElaborator.Alignment.cs, 50.78% and 34.39% on Vfe. Four of the 18 source entries still fail elaboration. Use the CLI and test commands from INTERVAL-019. The C# graph through the VeloSim reader passed the original t_constraint_shift_width driver. Other frontend ports deferred under issue 58.

## INTERVAL-021 | Fixed array and member scope draws

Run the INTERVAL-017 commands with SDK 11.0.101. Release passed 117/117, plus all three ClassConstraintTests at 256 samples each. New iterator property used PCG stream 1 state 273001 across widths 3..128 and valid or alternate index references. This tests packed identity and rejection, not simulation of every width. Coverlet 10.1.0 measured 50.93% line and 34.65% branch overall for Vfe, 95.04% and 73.93% for ScopeTuple. Fifteen source entries elaborate, three still reject. C++/Rust parity deferred under issue 58.

## INTERVAL-022 | Scoped predicates and queue initialization

Use the INTERVAL-017 Release commands with SDK 11.0.101. Vfe.Tests passed 118/118, including three negative edits. Coverlet measured 51.13% lines and 34.95% branches across Vfe. The two entries for ScopedPredicate had line/branch rates of 100/74.41 and 83.6/72.22 percent. Sixteen entries elaborate. The two remaining rejected sources are t_randomize and t_randomize_method_with. Parity tracked under issue 58.

## INTERVAL-023 | Ordered distributions and dependent predicates

Use the INTERVAL-017 Release commands. Vfe.Tests passed 119/119 including five malformed variants. Coverlet 10.1.0 measured Vfe at 51.55% lines and 35.36% branches and Ordered at 95.38% and 72.63%. Seventeen entries elaborate. Remaining blocker is t_randomize_method_with. Other frontends deferred under issue 58.

## INTERVAL-024 | Unsigned state bounds and class emission

UhdmElaborator.UnsignedRelations.cs and the class, statement and expression visitors preserve the modulo tree, distinguish unsigned targets from signed state, and retain local aliases. Run the INTERVAL-017 C# procedure including unsigned_state_bound_operands. SDK 11.0.101 Release passed 120/120 including four malformed variants. With VFE_FUZZ_ITER=256 the three ClassConstraintTests passed separately (CsCheck, stream 1, states 266005, 268001, 273001). Coverlet console 10.1 measured 51.68% lines and 35.56% branches for Vfe, 85.88% and 64.17% for UnsignedRelations. C# only. See VeloSim QUAL-175 and verification/m10/csharp-unsigned.json for pinned driver hashes. C++ and Rust parity remains open in issue 58.

## INTERVAL-025 | Module-local classes and weighted distributions

Use the INTERVAL-017 procedure on .NET SDK 11.0.101 Release. Vfe.Tests passed 122/122 including packed_weighted_distributions and module_class_identity_across_instances. Six negative edits challenge bin overlap, altered support, invalid range, truncation and iterator binding. All four ClassConstraintTests passed with VFE_FUZZ_ITER=256. New CsCheck stream 1 state 278001 varies iterator identity, weights, upper endpoint and per-value versus shared mass. In a separate MSBuild output, inverting bin.Shared failed with replay seed 3fzf-pY5s7Z1 after three shrinks to (12, 1, False, False). Manual mutant only. Coverlet console 10.1.0 measured Vfe at 51.90% lines and 35.89% branches. The primary Distribution.cs entry measured 91.42% and 74.09%, Classes.cs 84.32% and 69.10%, Modules.cs 77.19% and 67.54%. See VeloSim QUAL-177. C++ has distribution tags and module declarations, Rust parity unverified. Follow [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## INTERVAL-026 | Constraint projections on one-dimensional sequences

Use the INTERVAL-017 Release and coverage procedure. SDK 11.0.101 passed 124/124 with sequence_projection_and_shape and reject_unresolved_array_dimensions. Before the correction the latter failed on color_t. Keys color_t, int, string, missing and class count zero now reject. [1] and [0:0] are valid singleton controls. Retain legacy zero-count module graph behavior for uhdm_corpus_400_parity_regressions. That convention is not evidence of correct zero-element simulation. ClassConstraintTests passed 5/5 with 256 CsCheck examples each. New PCG stream 1 state 279001 varies element width, queue versus dynamic shape, names and wrong iterator. Coverlet console 10.1.0 on Vfe.Tests measured Vfe at 52.12% lines and 36.26% branches, primary Sequence.cs entry 84.76% and 66.53%. See VeloSim QUAL-178 for the generated checksum mutation, driver hashes and replay. Existing C++ selector and pattern tags reused. Rust behavior unverified. Follow [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## INTERVAL-027 | Typed associative arrays and membership sets

C# only. Declare compilation-unit class identities first and populate fields after resolving typedefs. Bind one typed dimension through separate Index_typespec and Elem_typespec references. Lower procedural foreach to first and next with a shared typed cursor and the increment on the loop. Preserve decimal membership unions in the existing interval graph for nested receivers. No schema change. The sparse reader already supports first/next, so no new runtime dependency was needed. Other frontend targets remain deferred under issue #58.

Repeat INTERVAL-017 with SDK 11.0.101 Release, Vfe.Tests and ClassConstraintTests with VFE_FUZZ_ITER=256. Unit suite 125/125. All six CsCheck properties passed, 1,536 examples on PCG stream 1 with states 266005, 268001, 273001, 278001, 279001 and 280001. Unresolved bounds and unsupported ranks are negative cases. Coverlet.Console 10.1.0 on Vfe.Tests measured Vfe at 52.20% lines and 36.34% branches, UhdmElaborator.Associative.cs at 88.57% and 52.32%. In an isolated MSBuild source substitution, using the element type for Index_typespec failed the new property with seed cysF_iP3VLC1, shrunk to a four-bit unsigned key and six-bit element. This was a directed mutation, no Stryker run. See VSIM-M10-QUAL-179 for original driver, simulation and replay evidence. Nested dimensions, selected key constraints and general alias resolution remain open.

## INTERVAL-028 | Wide map selections and constrained entries

Reuse ConstBits.Concat on complete unsigned bit pairs and the native wide sparse map. Preserve axis widths in vfe.paired_key.1. Reject partial selectors and unresolved uses, since a flattened pair cannot be queried as a row. vfe.array.map_pin carries the declaration, exact key and equal-width value. Known literal equality only, with two axes limited to bit-vector keys and class bit values up to 32 bits. No dynamic nested row operations or other frontend ports claimed. Track parity under issue #58.

Repeat INTERVAL-017 and INTERVAL-027 with SDK 11.0.101 Release. Unit suite 126/126, including five negative cases. Seven ClassConstraintTests at VFE_FUZZ_ITER=256 passed 1,792 cases, adding PCG stream 1 state 281001. Independent BigInteger shifts validate packed indices and constraints. Swapping the axes with an isolated MSBuild source mutation failed at seed 4Lv9OC_5YcO1, shrunk to (17,66,9). Coverlet 10.1.0 on Vfe.Tests measured Vfe 52.51% lines and 36.62% branches, primary MapPins.cs type 100% and 85.41%, compiler-generated type 100% and 64.28%. No Stryker campaign.

## INTERVAL-029 | Keyed assignment patterns and map entry relations

Build and run as INTERVAL-017/027 on SDK 11.0.101 Release. Reuse assignment-pattern operations with explicit key/value operands and the existing consumer's staged map construction. Use a fixed-width hexadecimal inner prefix on literal string rows so separators in the outer name do not alias another row. Complete selectors only. Materialize absent fixed siblings for blocking writes in the supported two-state subset, bounded to 64 cells. General nested iteration, partial selection, dynamic keys for paired maps and arbitrary defaults remain open. C++ and Rust parity deferred under issue #58.

127/127 unit tests including duplicate pattern, unknown key, out-of-bound cell and nonblocking row negatives. All eight ClassConstraintTests passed 256 CsCheck examples each (2,048), adding PCG stream 1 state 282001. Removing the duplicate key check in an isolated MSBuild substitution failed with seed 9ZuXG9vnic21, shrunk to a 7-bit key, initial 85, alias true. No Stryker run. Coverlet.Console 10.1.0 on Vfe.Tests measured Vfe 52.73% lines and 36.81% branches, primary MapEntries type 96.27% and 67.94%.

## INTERVAL-030 | Projected reductions and class method lifetime

Reuse the reader's existing projection operations, counting, mask and index-scaled domains. Recursively lower only recognized iterator syntax, with no fallback to caller names. On the first three-driver run after projection support, t_constraint_array_sum_with stopped at line 60. The emitted count map lived in the model, accumulating earlier calls. Default method locals now have VpiAutomatic independently of the receiver. A static local retains its explicit lifetime. Other frontend ports deferred under issue #58.

SDK 11.0.101 Release, commands as INTERVAL-017/027. 129 unit tests passed. Nine ClassConstraintTests passed 256 examples each (2,304), adding PCG stream 1 state 283001. The invalid iterator cases include wrong roots and member names. A source substitution swapping binary operand order failed with seed 4vlvnk1Rsbr1, shrunk to (0,24,true,false). No Stryker campaign. Coverlet.Console 10.1.0 with Vfe.Tests measured Vfe line/branch coverage of 52.81/36.84%, primary Iterator type 68.80/30.39%, Sequence 85.02/70.26%, Modules 77.40/67.98%.

## INTERVAL-031 | Class handle arrays and queue construction

Reuse the class typespec for the element and carry the alias range separately to the variable. Preserve unpacked concatenations using the resolved destination, including the same dotted class walk used for associative foreach. The automatic initializer runs after earlier declarations in that block. Direct assignment alone had passed the upstream examples but missed a member replacement in the new directed case. C++ and Rust parity deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 commands. 130 unit tests passed including bad dimensions. Ten ClassConstraintTests passed 256 samples each (2,560), adding PCG stream 1 state 284001. An isolated MSBuild source substitution replacing evalRanges.Add(inherited) by a singleton failed with seed 6A2gHrUDqnz1 and reduced to (30, False, False). No Stryker campaign. Coverlet.Console 10.1.0 on Vfe.Tests measured line/branch percentages of 52.86/36.91 for Vfe overall, 72.44/52.31 Statements, 77.49/68.14 Modules and 93.84/60.00 Associative.

## INTERVAL-032 | String random state and bare procedure calls

Strings used to fall through the scalar path, preventing object random state restore. Resolve both ordinary strings and associative string keys through one type rule. A second issue dropped a bare hash initializer, causing the seeded comparison to fail on line 114 even with identical draws. Bind bare calls after method registration, rejecting unknown names rather than returning NullStmt. C++ and Rust parity tracked by issue #58.

SDK 11.0.101 Release, INTERVAL-017/027 commands. 131 unit tests passed. Eleven ClassConstraintTests passed 256 samples each (2,816), adding PCG stream 1 state 285001. Replacing the bare call name by an empty string in an isolated MSBuild compilation failed with seed 70gFXeDJGIk1, reduced to (False, False, 32). No Stryker campaign. Coverlet.Console 10.1.0 on Vfe.Tests measured line/branch percentages of 52.88/36.96 overall, 87.16/76.57 Types, 72.44/53.57 Statements and 93.65/61.11 Associative.

## INTERVAL-033 | Package collection aliases and membership

Resolve dimensions once at definition and store the shape on the alias. Bind package-scoped classes through the scoped class pass before exporting types. An automatic local initializer uses a blocking assignment at the declaration point. The whole-sequence membership operation uses the same declaration walk for local and dotted array sources. C++ and Rust parity remains deferred under issue #58.

SDK 11.0.101 Release, INTERVAL-017/027. 132 units passed including bounded queue, missing bound, zero count and multidimensional negatives. Twelve ClassConstraintTests passed 256 examples each (3,072), adding PCG stream 1 state 286001. An isolated mutation using VpiWildEqOp for collection operands failed with seed e8fnQw4VG871, reduced to (0, True, 2). No Stryker campaign. Coverlet.Console 10.1.0 on Vfe.Tests measured Vfe line/branch coverage of 52.91/37.03%, primary Classes 84.70/70.96%, Expressions 82.41/67.90%, Modules 77.49/68.19%, Statements 72.68/54.87% and Types 87.45/77.30%.

## INTERVAL-034 | Runtime weighted statements and production arguments

Lower randcase to the weighted UHDM CaseStmt used for finite productions. The first attempt still stopped in t_randcase at line 30. Its function call had folded to zero because the constant interpreter treated unknown statements as successful no-ops. Abort that fold, leaving the runtime function intact. Expansion frames bind arguments in caller scope and execute bodies in lexical scope. Other ports deferred under issue #58.

SDK 11.0.101 Release, INTERVAL-017/027. 133 units passed with negative controls for missing and excessive arguments, output ports and recursion. Thirteen ClassConstraintTests passed 256 samples each (3,328), adding PCG stream 1 state 287001. Restoring the old constant interpreter default in an isolated build failed with seed dklEA_-_HyA1, reduced to (8, True, 4). No Stryker campaign. Coverlet.Console 10.1.0 on Vfe.Tests measured Vfe line/branch coverage of 53.25/37.36%, primary ConstEval 60.87/49.23% and Statements 82.50/64.45%.

## INTERVAL-035 | Finite production dispatch and interleaving

Moved finite expansion from the statement switch to UhdmElaborator.Productions. The weighted choice stays in the graph. A single iteration creates a local exit target only when the production can return. The interleaver accepts two nonempty, argument-free, expression-block streams with at most eight blocks total and literal bias representable in millionths. The first pick is uniform. Later picks retain the source with the bias probability and otherwise draw uniformly again, following the repick model of pinned V3RandSequence.cpp. This bounds graph growth and uses the existing statement budget. Defer other ports under issue #58.

SDK 11.0.101 Release, INTERVAL-017/027. 134 unit tests passed, including malformed dispatch, excessive expansion, unsupported bias and arity. Fourteen ClassConstraintTests passed 256 samples each (3,584), adding PCG stream 1 state 288001. The shuffle property enumerates expected bit masks independently for each sampled pair of lengths 1 through 3 and endpoint bias. Reversing the same-stream comparison in an isolated build failed with seed eu5Xi-Ohn671 on (2, 1, True). No Stryker campaign. Coverlet.Console 10.1.0 measured Vfe.Tests line/branch percentages of 53.42/37.57 for Vfe, 80.41/62.41 Productions and 85.63/67.84 Statements.

## INTERVAL-036 | Typed bounds and randomization hooks

Shared SizedBound accepts exact unsigned values through 32 bits, with the existing narrower endpoint consumers limited to 31. Unknowns, signed forms and overflow are excluded. Receiver/caller resolution precedes bare enum label matching. Class hook signatures require instance void functions with no arguments. Defer other ports under issue #58.

SDK 11.0.101 Release, INTERVAL-017/027. 135/135 unit tests and 15 ClassConstraintTests passed 256 samples each (3,840), adding PCG stream 1 state 290001. An isolated source mutation replacing the radix multiplier with ten failed with seed 9WjMnTlujOT1 reduced to (14,0,5402). Stopped Stryker.NET 5.2.0 after --mutate **/UhdmElaborator.Expressions.cs{312..313} produced compile errors in unrelated files despite the test filter. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were Vfe 53.49/37.70, Alignment 100/76, Classes 86.16/72.34, Expressions 82.67/68.15 and Sequence 87.65/73.63.

## INTERVAL-037 | Ordered enum constraints and finite cyclic draws

Release SDK 11.0.101, INTERVAL-017/027 procedure. The new unit first failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (135 passed, 1 failed). Extending EnumPins alone passed that unit but CsCheck seed 8gLdm83bvDa1 reduced a lost Actual_group to (2,0,0), the predicate x < LOW. Give class label lookup precedence over state bounds, leaving explicit scoped inline resolution unchanged. After correction 136/136 units and 16 ClassConstraintTests with 256 samples each passed (4,096, new PCG stream 1 state 292001). An isolated mutation forcing equality in EnumPins failed with seed 62x7M3z-fu61 reduced to (1,1,0). No Stryker score. Coverlet.Console 10.1.0 on Vfe.Tests measured line/branch percentages of Vfe 53.50/37.75, Alignment 100/83.97 and Classes 86.47/72.72. C++ and Rust frontend parity deferred under issue #58.

## INTERVAL-038 | Scope foreach draws and dynamic rows

Release SDK 11.0.101 and INTERVAL-017/027 procedure. The new queue unit first failed with VFE_UNSUPPORTED_SCOPE_RANDOMIZE (136 passed, 1 failed). The first preview with element constraints still failed two unconstrained draws. Reuse whole-sequence replacement for both paths. The previous fixed-array property failed with seed 4ulu6-6rtLN1 at (4,7,False), so restrict the new selector binding to queues and dynamic arrays. Rank-two uninitialized class storage uses two ArrayVar nodes above a bit, logic or int leaf through 64 bits. Reject mixed and higher dynamic ranks. Multidimensional solver support remains separate.

138/138 units and 17 ClassConstraintTests passed at 256 samples each (4,352), adding PCG stream 1 state 294001. An isolated selector mutation clearing Actual_group failed with seed fgChNPCjoSw1 reduced to (30,761,True). No Stryker score. Coverlet.Console 10.1.0 on Vfe.Tests line/branch percentages were Vfe 53.57/37.90, Expressions 82.68/68.19, Modules 77.73/68.90, ScopeTuple 95.19/76.73 and Sequence 87.98/71.61 for primary types. Defer parity under issue #58.

## INTERVAL-039 | Independent soft scalar preferences

The previous C# writer rejected both scalar and range declarations in the new unit (138 passed, 1 failed). The new vfe.soft_intervals.4 tag carries one comparison or closed interval. The original source text stays in VpiValue. Multi-term soft blocks and conjunctions remain outside this subset. Cross-object relaxation requires additional support. Other ports deferred under issue #58.

SDK 11.0.101 Release and INTERVAL-017/027. 139/139 units and 18 ClassConstraintTests with 256 samples each passed (4,608, new PCG stream 1 state 295001). An isolated replacement of the soft comparison tag by the hard tag failed at seed dcDzOZiwEuI1 reduced to (3,4). No Stryker score. Vfe.Tests Coverlet.Console 10.1.0 line/branch percentages were 53.58/37.95 for Vfe and 86.53/73.23 for Classes, 82.71/68.48 for Expressions primary types.

## INTERVAL-040 | Class-qualified static access

The old writer lost class declaration references and classified discarded functions as tasks (139 passed, 1 failed with the new positive test). Bind the lexical type to its Class_defn before looking up a simple member name. A discarded function stays a FuncCall. A module reference to an instance member with no receiver gives VFE_INSTANCE_REQUIRED. Directly declared members only. Other ports deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 140/140 unit tests and 19 ClassConstraintTests with 256 samples each passed (4,864 examples, new PCG stream 1 state 297001). Removing the static Actual_group assignment in an isolated build failed at seed 65XO-mcxZKF1 reduced to (1,0). No Stryker score. Vfe.Tests Coverlet.Console 10.1.0 line/branch percentages were 53.62/38.05 for Vfe and 87.05/73.29 for Classes, 82.78/68.92 for Expressions and 85.95/68.61 for Statements primary types.

## INTERVAL-041 | Side-effect-free bit predicates

Prior writer rejected the new countbits unit (140 passed, 1 failed). BitPredicate emits the ordinary expression graph under vfe.bit_predicate.1. Require declared random fields, decimal or exact sized literals, size casts, addition, equality and whitelisted built-ins. Count argument nodes only, since the syntax list includes commas. The first preview counted delimiters and rejected both valid two-argument controls. The packed reader independently bounds candidate search. Other ports deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 141/141 units, including five negative forms, and 20 ClassConstraintTests with 256 examples each passed (5,120 cases, new PCG stream 1 state 298001). An isolated one-argument-only replacement failed at seed 1BcBzBaSDcE1 reduced to (1,0). No Stryker score. Coverlet.Console 10.1.0 on Vfe.Tests reported 53.66/38.16 percent line/branch for Vfe and 87.66/74.29 for the Classes primary type.

## INTERVAL-042 | Process handles and shallow copies

The old graph failed the new unit (141 passed, 1 failed). Give the built-in process class one declaration per design with vfe.process.1. A lexical typedef takes precedence. Emit vfe.process.self as a system function and reject extra arguments. Preserve new followed by an object expression through the existing __copy_new__ call contract. The first process-only preview left the copy as null and failed its first dereference. C++ and Rust writers remain deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 142/142 units and 21 ClassConstraintTests with 256 samples each passed (5,376 examples, new PCG stream 1 state 299001). Removing process type reuse in isolation failed seed bgJmFHr6c3c1 reduced to (3,1). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 53.74/38.25 overall for Vfe and 88.17/74.37 for Classes, 87.50/77.53 for Types and 82.92/69.22 for Expressions primary types.

## INTERVAL-043 | Membership conjunctions for scoped draws

The former writer rejected a set mixed with a comparison (142 passed, 1 failed with the new test). Retain existing single-range handling. For hard scalar literal sets use the sequence interval representation, with an explicit declaration on every scalar reference. No new packed format or dependencies. C++ and Rust parity deferred under issue #58.

SDK 11.0.101 Release, INTERVAL-017/027 procedure. 143/143 units and 22 ClassConstraintTests with 256 samples each passed (5,632 examples, new PCG stream 1 state 301001). Replacing the scalar declaration with null in an isolated build failed seed 2xH9x5ZajgE1 reduced to (4,1) after four shrinks. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 53.76/38.32 for Vfe and 94.87/78.07 for ScopeTuple and 88.51/73.84 for Sequence primary types.

## INTERVAL-044 | Function dependencies

The new unit failed before implementation (143 passes, one VFE_UNSUPPORTED_CLASS_CONSTRAINT). The C# writer recognizes an already declared instance function with an integral input list, one direct return or assignment to the function name and an optional bitwise AND or OR with a sized constant. Store the resolved function and all arguments in vfe.function_bounds.1. The reader checks operand types and dependency depth. This excludes side effects, virtual dispatch, non-input ports, reads through other variables and calls requiring implicit conversions. C++ and Rust writers remain deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 144/144 units and 23 ClassConstraintTests of 256 samples each passed (5,888 examples, new PCG stream 1 state 302001). Substituting the destination for the call in isolation failed seed 2P7v61PnN0S1 after four shrinks at (2,2). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 53.81/38.43 for Vfe and 88.86/73.69 for Classes primary type.

## INTERVAL-045 | Parameterized base identity

The old graph rejected the new unit (144 passed, one failed). Index template metadata by declaration. Type parameters use the existing type parameter emitter. Bind int defaults, forwarding of int and concrete class handles on direct bases. Keep a shared class definition for each specialization. Imported bases retain their own members and the derived class keeps its surrounding lexical context. No general multi-parameter or recursive specialization claim. C++ and Rust writers deferred under issue #58.

SDK 11.0.101 Release, INTERVAL-017/027 procedure. 145/145 units and 24 ClassConstraintTests of 256 samples passed (6,144 examples, new PCG stream 1 state 303001). Forcing the default type failed seed cF_l3PP3GUb1 after two shrinks at (3,2). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 53.86/38.52 for Vfe, 88.85/72.61 for Classes and 87.06/77.15 for Types primary implementations.

## INTERVAL-046 | Mixed class parameters and explicit input binding

The first unit failed with VFE_UNSUPPORTED_CLASS_TEMPLATE and VFE_UNSUPPORTED_INLINE_CONSTRAINT (145 passed, one failed). Separated syntax lists include punctuation in Count. Enumerate nodes for the declaration list. Resolve actuals in the caller, specialize in the declaring environment and emit both parameter declarations through existing emitters. Reuse vfe.hard_intervals.6 for explicit local:: method inputs, keeping implicit shadow checks in .9. Supported actuals are bounded decimal and forwarded integer widths plus the INTERVAL-045 type subset. C++ and Rust writers remain deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 146/146 units and 25 ClassConstraintTests with 256 examples each passed (6,400 examples, new PCG stream 1 state 304001). Replacing a forwarded width with the template default failed seed 8ce66-30RTK1, reduced to (3,2) after three shrinks. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.02/38.70 for Vfe, 95.12/75.51 for Classes and 82.93/69.36 for Expressions primary implementations.

## INTERVAL-047 | Empty scope tuple

The new unit failed with the old writer (146 passed and one failed) and the reader reported an unresolved std::randomize function. After resolving scope identity, require an empty argument list without a with clause before emitting vfe.std.empty.1. User methods and implicit class draws keep their existing dispatch. Invalid empty calls with predicates remain unsupported. C++ and Rust writers are deferred under issue #58.

SDK 11.0.101 Release, INTERVAL-017/027 procedure. 147/147 units and 26 ClassConstraintTests of 256 samples passed (6,656 examples, new PCG stream 1 state 305001). Allowing a one-argument draw to use the empty contract failed seed 00033vOgRo91 on arity one without shrinking. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.03/38.72 for Vfe and 95.16/78.01 for ScopeTuple.

## INTERVAL-048 | Preserve validation-only activation

The first unit failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (147 passed, one failed). Preserve inclusive member comparisons in vfe.member_bounds.1 and tag the null argument vfe.check_only.1 before constant folding can conflate it with integer zero. Bare calls require instance scope and no user-declared randomize. The consumer handles matching integral predicates only. C++ and Rust writers deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 148/148 units and 27 ClassConstraintTests with 256 examples each passed (6,912 examples, new PCG stream 1 state 306001). Marking integer literals as validation requests failed seed 9xSdt60M7ta1, reduced to zero after four shrinks. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.06/38.79 for Vfe, 95.52/75.84 for Classes and 82.95/69.57 for Expressions primary implementations.

## INTERVAL-049 | Explicit unique elements

The first unit failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (148 passed, one failed). Reuse the ordered factor emitter for a standalone explicit unique list. The separate vfe.unique_elements.1 tag avoids implying a weighted solve. Retain every selected operand even for an alias. Native validation handles array shape, bounds and feasibility. C++ and Rust producers deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 149/149 units and 28 ClassConstraintTests with 256 examples each passed (7,168 examples, new PCG stream 1 state 307001). Substituting zero for every subscript failed seed 9uiiDS4zdHV1, reduced to (0,1) after three shrinks. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.07/38.81 for Vfe, 95.53/75.89 for Classes and 95.58/73.23 for Ordered primary implementations.

## INTERVAL-050 | Inherited sequence shape and element projections

The first unit failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT for all three clauses (149 passed, one failed). Use vfe.array.size_div, when_index and index_product selectors under the sequence contract. Conditional iteration does not create an element or imply a minimum size. C++ and Rust writers remain deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 150/150 units and 29 ClassConstraintTests with 256 examples each passed (7,424 examples, new PCG stream 1 state 308001). Replacing the divisor with one failed seed 3_kUa5ugnnb1 reduced to (2, False) after four shrinks. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.11/38.93 for Vfe and 89.47/77.55 for the primary Sequence implementation.

## INTERVAL-051 | Preserve X fills for two-state reset

The existing C# literal lowering already distinguished unbased X from zero. Add packed regression coverage for the fill and destination type and width. The missing reset behavior was in the two-state consumer. No change to the production C# emitter, C++ or Rust.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 151/151 units and 30 ClassConstraintTests with 256 examples each passed (7,680 examples, new PCG stream 1 state 309001). Replacing a fill with zero failed seed ao83GRpySO11 reduced to (1, False) after four shrinks. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.11/38.93 for Vfe and 82.95/69.57 for the primary Expressions implementation.

## INTERVAL-052 | Prototypes, inherited obligations and class ownership

The first executable unit failed on the pure declaration and the empty rule (151 passed, one failed). Retain unresolved names as vfe.pure_constraint.1 attributes on virtual classes. Require a successful definition with that name in a concrete descendant. The explicit empty conjunction uses vfe.empty_constraint.1. An implicit prototype with no body retains vfe.implicit_constraint.1 metadata. Bind unit-scope class definitions before emitting free functions. Reuse the normal class constraint path and schedule external void method bodies after class identities resolve. External support is limited to compilation-unit classes, supported constraint expressions and ordinary argument-free instance void functions. Other producers deferred under issue #58.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 152/152 units and 31 ClassConstraintTests with 256 examples each passed (7,936 examples, new PCG stream 1 state 310001). Clearing all obligations after any valid body failed seed earrmjdX_SO1 reduced to (3, True) after five shrinks. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.28/39.10 for Vfe, 88.32/75.15 for the main implementation, 95.29/76.03 for Classes and 78.15/69.05 for Modules.

## INTERVAL-053 | Mode ownership and ordered conjunctions

QUAL-209 blocked t_randomize at line 66 by emitting the generic empty marker in a family of ordered factors. Select ordered lowering first, including for a neutral factor. A static constraint was rejected in the failing unit (152 passed, one failed). Encode static declarations with VpiAllocScheme 3 (vpiOtherScheme, VpiAutomatic clear), instance declarations with 2 (vpiDynamicScheme). This is a producer/consumer convention using the existing packed field. Unannotated legacy nodes retain local activation. Class properties independently use VpiAutomatic. See issue #58 for deferred ports.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 153/153 units and 32 ClassConstraintTests passed with 256 examples each (8,192 examples, new PCG stream 1 state 311001). Reversing the allocation values failed seed 8jN4Mkh6Hs-1 after six shrinks to mask 0 and bound 1. No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.29/39.11 for Vfe and 95.32/76.12 for Classes.

## INTERVAL-054 | Fork ownership verification

No change to the C# producer. Sibling scopes and both join kinds survive serialization. The reader skipped fork locals during declaration collection. SDK 11.0.101 Release with INTERVAL-017/027 procedure. 154/154 units and 33 ClassConstraintTests passed with 256 examples each (8,448 examples, new PCG stream 1 state 312001, two through seven sibling blocks). Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.30/39.13 for Vfe and 86.89/69.89 for Statements. Parent-restoration mutation recorded in QUAL-211. No .NET mutation score.

## INTERVAL-055 | Live guards

The initial unit failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (154 passed, one failed). Module classes were populated before the queue existed. Separate declaration from binding, retaining package order. For a supported if and optional true-else conditional, vfe.guarded_pin.1 stores one or two guards as comparisons to zero, then the terminal equality. Use explicit references for state, random selectors and the prefix of size(). Reject pop_back, unresolved receivers and arguments to size. Further restrictions on widths and companion fields are checked by the consumer. See #58 for deferred parity.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 155/155 units and 34 ClassConstraintTests with 256 examples each passed (8,704 examples, new PCG stream 1 state 313001). Substituting pop_back for the allowed name size failed seed 60EDqIcLaig1 after five shrinks to (0, True). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.39/39.26 for Vfe, 95.71/76.42 for Classes, 78.17/69.10 for Modules and 87.63/77.72 for Types.

## INTERVAL-056 | Bounded integer powers

The initial unit failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (155 passed, one failed). The relation carries an inside interval followed by an equality to an explicit sized VpiPowerOp in vfe.bounded_power.1. Check both declaration identities before lowering. Preserve signed decimal endpoints and keep the cast separate from exponentiation. This avoids losing a signed exponent in a shift rewrite. Positive unsized decimal bases only. See issue #58 for deferred parity.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 156/156 units and 35 ClassConstraintTests passed with 256 examples each (8,960 examples, new PCG stream 1 state 314001). Removing the exponent-name check failed seed 6yzGDorsgvB1 after three shrinks to (2, True). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.46/39.33 for Vfe and 96.12/76.03 for Classes.

## INTERVAL-057 | Nested comparison and interval in one constraint

The initial packed round-trip failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (156 passed, one failed). Preserve the complete conjunction in vfe.object_graph.1, including a dotted membership destination, signed range endpoints and source order. Use the same decimal parser as bounded powers. Reject reversed, variable and multi-range endpoints in this contract. See issue #58 for deferred parity.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 157/157 units and 36 ClassConstraintTests passed with 256 examples each (9,216 examples, new PCG stream 1 state 315001). Reversing the endpoint comparison failed seed btrGt5si-KJ1 after four shrinks to (1, False). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.48/39.37 for Vfe and 93.75/78.35 for ObjectGraph.

## INTERVAL-058 | Unweighted solve order

The initial unit failed on the conditional block (157 passed, one failed). The first implementation stole the queue projection contract, failing sequence_projection_and_shape. Limit this representation to scalar bit declarations. Keep weighted distributions and sequence projections separate. Bind every solve edge to both declarations and retain conditional subtrees under vfe.solve_chain.1. See issue #58 for deferred parity.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 158/158 units and 37 ClassConstraintTests passed with 256 examples each (9,472 examples, new PCG stream 1 state 316001). Replacing the before reference with the after reference failed seed 2coLfp4juHh1 after four shrinks to (1, False). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.53/39.45 for Vfe, 96.13/76.29 for Classes and 96.57/73.70 for Ordered.

## INTERVAL-059 | Fixed aggregate members

The initial unit failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (158 passed, one failed). The schema has a Boolean VpiRandType on TypespecMember. Retain the explicit rand bit and mark only supported scalar layouts with vfe.scalar_layout.1. For member equalities, sets, ranges and constant part selects, preserve declaration identity, path elements and operand widths in vfe.member_domains.1. Unpacked arrays inside structs are outside the layout contract. See issue #58 for deferred parity.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 159/159 units and 38 ClassConstraintTests passed with 256 examples each (9,728 examples, new PCG stream 1 state 317001). Removing the member rand markers failed seed 81EzoV8yYiU1 after two shrinks to (1, False). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.63/39.61 for Vfe, 96.16/76.46 for Classes, 87.81/78.66 for Types and 90.85/75.22 for ObjectGraph.

## INTERVAL-060 | Whole-array uniqueness and indexed bounds

The initial unit failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (159 passed, one failed). Bind vfe.unique_array.1 to a single fixed declaration, including comparisons inside singleton concatenations. Preserve the index constants rather than assuming the first comparison applies to all entries. A predicate on another array is not interchangeable. See issue #58 for deferred parity.

SDK 11.0.101 Release with INTERVAL-017/027 procedure. 160/160 units and 39 ClassConstraintTests passed with 256 examples each (9,984 examples, new PCG stream 1 state 318001). Removing the array name check failed seed 76o2rS8Q9q31 after three shrinks to (0, True). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.69/39.65 for Vfe, 96.17/76.50 for Classes and 97.33/71.64 for Ordered.

## INTERVAL-061 | Handle arrays and queue iterators

The two new tests first failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (160 passed). Preserve both fixed array references, field identity and the index-zero exclusion for predecessor constraints. Bind each queue iterator to a fresh declaration even when siblings reuse the same name. An intermediate implementation left an extra Constraint on a guarded scalar pin. Resolve existing scalar forms before trying QueueBounds. See issue #58 for deferred parity.

SDK 11.0.101 Release via INTERVAL-017/027. 162/162 units and 41 ClassConstraintTests passed (10,496 examples, 256 each, new PCG stream 1 states 319001 and 320001). Three isolated source mutations were detected. Allowing a nonzero predecessor guard failed dSLT8_Dzzx_1 (2, True). Binding every identifier failed dJW9PNNHNhR1 (0, False). Accepting undeclared indices failed 5SKKpa5KM4u1 (0, True). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.85/39.85 for Vfe and 96.18/76.57 for Classes, 91.18/70.91 for ObjectGraph, 89.87/77.85 for Sequence (main entries).

## INTERVAL-062 | Guarded shift limits

The new positive unit initially failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (162 passed). Resolve the live count by declaration and retain both original expressions in vfe.shift_limit.1. The two-element concatenation uses Nodes.Count() because the separated syntax list also counts its comma. Parity tracked by issue #58.

SDK 11.0.101 Release via INTERVAL-017/027. 163/163 units passed. ClassConstraintTests passed 42 properties times 256 (10,752 examples, new PCG stream 1 state 321001). Removing the common declaration check failed seed f-Vl-8I4NZN1, four shrinks to (0, True). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.91/39.92 for Vfe and 96.25/75.63 for Classes (main entry).

## INTERVAL-063 | Nested hard and soft pins

The new positive unit first failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT for both declarations (163 passed). The vfe.object_pins.1 and vfe.soft_pins.1 markers distinguish nested hard and soft predicates, preserving left-hand paths and source order. The packed reader resolves fields in their declaring scope and checks supported types. See issue #58 for deferred parity.

SDK 11.0.101 Release via INTERVAL-017/027. 164/164 units and 43 ClassConstraintTests passed (11,008 generated examples, 256 per property, new PCG stream 1 state 322001). Allowing mixed priority in one block failed seed 3hEVgY3MqbE1 after seven shrinks to (0, True). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 54.97/40.04 for Vfe and 96.26/75.87 for Classes, 91.31/73.75 for ObjectGraph (main entries).

## INTERVAL-064 | Array predecessors and class contracts

The first two new tests failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT and VFE_UNSUPPORTED_CLASS_MEMBER (164 passed). Emit vfe.array.previous only for the declared array and binder. Carry a signed 32-bit lexical parameter through an inclusive scalar bound. Share function signature lowering between pure virtual prototypes and concrete methods. Preserve vfe.interface_class, all declared parents, the first Extends link and a MethodTaskCall for super.new. The first interface-only preview exposed lost constructor arguments at all three derived levels. See issue #58 for deferred parity.

SDK 11.0.101 Release via INTERVAL-017/027. 166/166 units and 45 ClassConstraintTests passed (11,520 generated examples, 256 per property, new PCG stream 1 states 323001 and 324001). Accepting an unrelated subscript failed seed 7eDVqjXAqtF1 after four shrinks to (1, True). Allowing duplicate direct parents failed eVWn_L7Nogu1 after two shrinks to (0, True). No Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.08/40.25 for Vfe, 95.97/75.60 for Classes, 78.20/69.10 for Modules, 90.69/80.75 for Sequence and 87.02/70.59 for Statements (main entries).

## INTERVAL-065 | Width specialization and packed iteration

Two new tests failed before the change (166 passed). The required int and implicit parameter templates were both rejected and the reduction was unrepresentable. Preserve per-specialization methods and width-dependent fields. Tag ordinary equality and unary operations as vfe.reduction_pin.1 with resolved declarations. A descending foreach reached unsigned index >= zero after wrap in generated C++. Compare each fixed int index to the one-past-end bit pattern instead. Runtime sizes retain their strict less-than bound. See issue #58 for deferred parity.

SDK 11.0.101 Release via INTERVAL-017/027. 168/168 units passed. 47 ClassConstraintTests passed with 256 cases each (12,032 generated examples, new PCG stream 1 states 325001 and 326001). Bypassing the bare use check failed seed 9aB_ouupzeA1 with two shrinks to (2, True). Always adding one to the right endpoint failed aLeLYaq4sxx1 with one shrink to (0, -4). These were isolated source mutations, no Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.13/40.37 for Vfe, 95.88/76.05 for Classes, 87.92/78.74 for Types and 87.22/71.65 for Statements (main entries).

## INTERVAL-066 | Whole-structure draws

The new nested enum test failed before the change with no layout marker (168 other units passed). vfe.struct_value.1 identifies a complete unqualified integral structure in a class without declared constraints. Keep the existing vfe.scalar_layout.1 for partial layouts. A consumer needs the type of each leaf to distinguish a sparse enum from an ordinary bit vector. The compatibility reference is pinned Verilator v5.050 src/V3Randomize.cpp newRandStmtsp. This is a two-state Verilator comparison. No claim for all IEEE member qualifier combinations. See issue #58 for parity.

SDK 11.0.101 Release via INTERVAL-017/027. 169/169 units passed. All 48 ClassConstraintTests passed with 256 examples each (12,288 generated, new PCG stream 1 state 330001). Omitting the member qualifier guard failed seed 0lY1VFPIxqI1 with three shrinks to (1, True). Isolated source mutation only, no Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.15/40.44 for Vfe, 95.91/76.24 for Classes and 88.26/79.76 for Types (main entries).

## INTERVAL-067 | Implications and live distribution lists

Both new unit tests failed before implementation (169 passed). A first attempt passed the new tests but failed the existing mismatched branch-support negative in packed_weighted_distributions. Restrict vfe.dist.5 to explicit implication trees. Preserve all conditions as pairs of field references and expected truth values after the four bin arguments. vfe.dist.bundle.1 groups independent tables under one rule, with vfe.dist.members referring to actual storage. Class positional patterns preserve declaration order. See issue #58 for parity.

SDK 11.0.101 Release via INTERVAL-017/027. 171/171 units passed. All 50 ClassConstraintTests passed with 256 examples each (12,800 generated, new PCG stream 1 states 332001 and 333001). Forcing a zero test true failed seed 9GwhHakugKu1 with five shrinks to (5, True). Bypassing duplicate target detection failed cyhL_hHletZ1 with six shrinks to (2, True). Isolated source mutations only, no Stryker score. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.28/40.65 for Vfe, 95.94/76.50 for Classes and 95.04/77.94 for Distribution (main entries).

## INTERVAL-068 | Sequence exits and direct tail calls

The new packed unit failed with VFE_UNSUPPORTED_RANDSEQUENCE before the change (171 passed). SDK 11.0.101 Release via INTERVAL-017/027 passed 172/172. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.31/40.69 for Vfe and 82.12/64.45 for Productions (main entry). ClassConstraintTests passed 51/51 at 256 examples each (13,056 generated). New PCG stream 1 state 336001. Dropping the final-position check failed seed 0s1vyV7Eqkn1 with four shrinks to (3, True). Isolated mutation only. No Stryker score. Direct tail calls reuse one loop, production return breaks that loop, sequence break targets its enclosing NamedBegin. See issue #58 and VSIM-M10-QUAL-225.

## INTERVAL-069 | Field disjunctions and negative inline pins

The new packed test failed before implementation with VFE_UNSUPPORTED_CLASS_CONSTRAINT and VFE_UNSUPPORTED_INLINE_CONSTRAINT (172 passed). The vfe.equality_choice.1 representation preserves ordinary VpiLogOrOp and VpiEqOp operands. For example, a == c || c == b retains a,c,c,b. The typed comparison reader expects the raw signed pattern of -7 as INT:4294967289 with VpiSize 32. VpiDecompile retains -7.

SDK 11.0.101 Release via INTERVAL-017/027 passed 173/173 units and all 52 ClassConstraintTests at 256 examples each (13,312 generated). New PCG stream 1 state 340001. Duplicating the first arm failed seed ePg_CuFTje01 with two shrinks to (116, True). Isolated mutation only. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.36/40.74 for Vfe, 95.95/76.53 for Classes, 83.23/69.95 for Expressions and 92.03/73.72 for ObjectGraph (main entries). Other ports tracked by #58.

## INTERVAL-070 | Row identity and size relations

The new test initially failed with VFE_UNSUPPORTED_ARRAY_SHAPE and VFE_UNSUPPORTED_CLASS_CONSTRAINT (173 passed). A directed row of length one also exposed scalar concatenation folding. Preserve each axis as an ArrayVar with its own kind, positional rows as VpiAssignmentPatternOp and the live minimum as the right operand of the size comparison. Recognize bare array.size before class hierarchy processing.

SDK 11.0.101 Release via INTERVAL-017/027 passed 174/174 units and all 53 ClassConstraintTests at 256 examples each (13,568 generated). New PCG stream 1 state 345001. Substituting the outer axis for the inner one failed seed 000362iV6zU1 at (1, False) without shrinking. Isolated mutation only. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.38/40.79 for Vfe, 78.26/69.30 for Modules, 90.80/81.11 for Sequence, 92.07/73.35 for ObjectGraph and 87.52/71.93 for Statements (main entries). Other ports tracked by #58.

## INTERVAL-071 | Fixed grids and predecessor edges

Before the fix the new test failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT on Matrix.shape, 174 passed and 1 failed. Keep a ConstrForeach for the owning ArrayVar with ordered VpiLoopVars. In a vfe.grid.1 block each strict edge has the array, the bound index and an optional sized offset as operands. Lower procedural loops separately, preserving lexical visibility of enclosing indices.

SDK 11.0.101 Release via INTERVAL-017/027 passed 175/175 units and 54 ClassConstraintTests with 256 examples each (13,824 examples). Grid_BindsPreviousAxis uses PCG stream 1 state 350001 including mismatched guard cases. Replacing the axis reference with index zero failed seed 5X8x2IiNTix1 at (2, True, False), zero shrinks. Isolated mutation only. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.48/40.90 for Vfe, 95.96/76.65 for Classes, 91.74/76.51 for Sequence and 87.00/72.69 for Statements (main entries). Other ports tracked by #58.

## INTERVAL-072 | Fatal projected reduction size limit

Vfe.Cli accepts --constraint-array-limit N with --uhdm or --uhdm-dump. With no option the existing behavior is unchanged. Compare the single unpacked extent after binding a supported direct projected fold in a class sequence relation. A plain reduction and the exact limit remain legal. On excess the default API reports VFE_CONSTRAINT_ARRAY_LIMIT. The CLI formats the source line and exact method span as fatal CONSTRAINTIGN, with LF for Windows-to-WSL transport. This is a rejection path only. The Verilator help trailer describes that reference tool. No lint suppression or simulation of ignored constraints is implemented.

A pre-change test detected the missing option (175 passed and 1 failed). SDK 11.0.101 Release via INTERVAL-017/027 passed 176/176 units and all 55 ClassConstraintTests at 256 examples each, 14,080 generated. New PCG stream 1 state 355001 varies size, bound and direction. Rejecting equality instead of accepting it failed acd_aHx0QpG1, shrinking once to (5, 5, True). Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.53/41.01 for Vfe and 92.17/75.70 for Sequence (main entry). Separate Vfe.Cli coverage with --include-test-assembly on t_constraint_array_limit.v at limit 16 was 39.13/29.52 for vfe-cs (expected exit 1). See QUAL-230 for cache and malformed option checks. Other frontend ports tracked by #58.

## INTERVAL-073 | Packed sets on later declarations

Defer class constraint blocks until all properties and enum labels are bound. Ordering alone still failed all four blocks on Cls.A through D. Preserve the target declaration and enum identity in vfe.packed_set.1 and reject unions over different properties.

The pre-change packed_constraints_bind_later_properties_and_enum_declarations test failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT on both rules. SDK 11.0.101 Release via INTERVAL-017/027 passed 177/177 units and all 56 ClassConstraintTests at 256 examples each, 14,336 generated. PackedUnion_BindsOneTarget uses PCG stream 1 state 358001. Removing same-target validation failed seed 9pQEretr3cB1 at (3, True, True) after five shrinks. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages were 55.60/41.19 for Vfe and 95.43/76.68 for Classes (main entry). See QUAL-231 for runtime checks. Other ports tracked by #58.

## INTERVAL-074 | Ragged rows and individual cell domains

Preserve explicit empty queues, singleton queue concatenations and mixed dimensions. A zero extent in the elaboration table means a runtime bound. Bind the inner loop to the row at the outer iterator. Fixed axes next to queues are ascending and zero-based. Dynamic outer arrays of fixed rows remain rejected. The vfe.row_domain.1 operation operands are the declaration reference and a 32-bit rank followed by row coefficient, column coefficient and constant. A rank of zero instead introduces two coordinates and the literal restriction values. Only ordered selectors and bounded nonnegative coefficients are accepted.

SDK 11.0.101 Release via INTERVAL-017/027. The new unit initially failed with shape, constraint and iteration diagnostics. An overbroad preview also accepted [][3] and failed dynamic_class_rows_preserve_both_dimensions. The corrected build passed 178/178 units and 57 ClassConstraintTests at 256 examples each (14,592 generated). RowDomain_RequiresBoundSelectors uses PCG stream 1 state 360001. Accepting either index at each position failed seed 00036AuqSEb1 at (2, True, False), zero shrinks. Coverlet.Console 10.1.0 on Vfe.Tests measured line/branch percentages Vfe 55.65/41.32, Classes 95.44/76.70, Expressions 83.28/69.98, Modules 78.33/69.73, Sequence 92.30/75.58 and Statements 85.35/71.77 (main entries). Other ports tracked by #58.

## INTERVAL-075 | Implications and state-dependent cancellation

Preserve guarded consequence trees in vfe.guard_tree.1. Bind scalar and enum selector references, validate iterator identity, record the two arms of if/else separately and represent supported modulo powers of two as masks. Allow same-call sized literal and enum equality pins. Keep disable soft as SoftDisable nodes in vfe.state_pins.1 with source order, state declaration identity and the selected member path.

SDK 11.0.101 Release via INTERVAL-017/027. Before changes the new unit failed at Gate.cases and State.override_c, leaving 178/179. After changes 179/179 units passed and 58 ClassConstraintTests at 256 examples each passed (14,848 generated). GuardTree_BindsArrayIndex uses PCG stream 1 state 364001. Removing subscript identity failed aELn-f3qOx_1 at (1, True, False) after three shrinks. Coverlet.Console 10.1.0 Vfe.Tests line/branch percentages Vfe 55.73/41.37, Alignment 96.69/85.88, Classes 95.45/76.75, ObjectGraph 91.87/73.01 (main entries only). See QUAL-233 for execution evidence. Other ports tracked by #58.

## INTERVAL-076 | Fixed array and struct solve order

Bind endpoint declarations, typed constant coordinates or iterator references, and packed or unpacked bit member names in vfe.element_order.1 and vfe.record_sequence.1. Require explicit rand on supported unpacked members. Keep both mode branches.

SDK 11.0.101 Release via INTERVAL-017/027. The new unit failed on C.c before the fix (179/180). Afterward all 180 units passed and 59 ClassConstraintTests with 256 examples each passed (15,104 generated). ElementOrder_ValidatesFixedCoordinate uses PCG stream 1 state 368001. Allowing the first past-end index failed 00000001pS41 at (1, True) after zero shrinks. Coverlet.Console 10.1.0 Vfe.Tests main entries measured Vfe 55.77/41.41, Classes 95.49/77.02 and Ordered 97.70/71.39 percent line/branch. See QUAL-234 for integration. Other ports tracked by #58.

## INTERVAL-077 | String paths and array shapes

Mark supported all-string associative dimensions with vfe.string_axes.1. The packed graph preserves each component of __vfe_string_path__ and each actual declaration used by first and next. Reject incomplete, repeated or mistyped selectors. A class-local unpacked record with one supported fixed rand array retains its ArrayTypespec and a single backing field. Resolve the selected fixed axis of nested foreach loops. Preserve whole-word record randomization only for represented bit and int layouts. Expand literal defaults using the selected dimensions and count syntax nodes without comma tokens.

SDK 11.0.101 Release via INTERVAL-017/027. The previous graph rejected m and its foreach (180/181). The correction passed 181/181 units and 60 ClassConstraintTests with 256 examples each (15,360). StringAxes_RejectsMissingComponent uses PCG stream 1 state 376001. Accepting short paths failed seed 9-ndEW2N-U11 at (2, True) after three shrinks. Coverlet.Console 10.1.0 Vfe.Tests main entries measured line/branch percentages Vfe 55.76/41.44, Associative 96.11/69.16, Classes 94.08/76.37, Expressions 83.11/69.89, MapPins 98.86/84.82, Modules 78.36/69.92, Statements 80.48/62.79, Types 87.09/79.65. See QUAL-235 for integration. Other ports tracked by #58.

## INTERVAL-078 | Signed literals and integral predicate classes

LowerVectorLiteral previously encoded signed hexadecimal minus one as an unsigned exponent. Preserve radix digits and add a signed LogicTypespec. Select vfe.word_predicates.1 for scalar comparisons with direct identifier powers and literal exponents. Keep hard expressions, implication, nested conditions and both arms. Leave ordinary class solvers in place for other predicates. The shared consumer rechecks operand types, arity, supported operations and side effects.

SDK 11.0.101 Release via INTERVAL-017/027. Before correction 181/182 passed with both blocks rejected. After correction 182/182 units and 61 ClassConstraintTests at 256 examples each passed (15,616). WordPredicate_ExponentSignedness uses PCG stream 1 state 387001. Removing signed marking failed seed 13ocpiaZbaF1 at (2, True, False) after three shrinks. Coverlet.Console 10.1.0 Vfe.Tests main entries measured Vfe 55.80/41.48, Classes 94.14/76.52 and Expressions 83.17/69.92 percent line/branch. See QUAL-236 including the upstream check disagreement. Other ports deferred via #58.

## INTERVAL-079 | Handle array member and size identity

Preserve dynamic array or queue declaration identity in both size equality and iteration. Lower one declared member loop, optionally with a literal size equality, as vfe.handle_members.1. Identify the child member through the element's class typespec. Keep the existing inline representation separate.

SDK 11.0.101 Release via INTERVAL-017/027. The new unit failed before correction (182/183) at C.c. Afterward 183/183 units and 62 ClassConstraintTests at 256 examples each passed (15,872). HandleMembers_RequireSameDeclaration uses PCG stream 1 state 391001. Removing the size receiver check failed 73Y5Yvihucs1 at (1, True) after three shrinks. Coverlet.Console 10.1.0 Vfe.Tests main entries measured line/branch percentages Vfe 55.84/41.59, Classes 94.15/76.54 and Expressions 83.53/70.81. See QUAL-237 for execution and Slang comparisons. Other ports tracked by #58.

## INTERVAL-080 | Nested record column ownership

Project supported class-local unpacked bit/int members onto ordinary typed arrays. The parent record identity, member name, index order and rand flag must agree across declarators, foreach lists, member expressions, constraints and procedural updates. Use vfe.record_columns.1 for projected outer collections. The class declaration owns the physical columns. The local type marker is for binding, not a complete standalone record typespec. Whole record value copies remain unsupported.

The initial unit failed with VFE_UNSUPPORTED_CLASS_CONSTRAINT (183/184). The first negative fixture accidentally renamed both binder and use to k, a valid alpha-renaming. Corrected it to change only the use. Final SDK 11.0.101 Release via INTERVAL-017/027 passed 185/185 and all 63 ClassConstraintTests at 256 examples each (16,128). RecordColumns_BindOuterAndInner uses PCG stream 1 state 401001. Removing outer owner identity failed d1168t2bZn01 with (2, True) after one shrink. Coverlet.Console 10.1.0 Vfe.Tests measured Vfe 56.19/42.10 percent line/branch. Main entries were Columns 95.77/75.22, Classes 93.65/76.56, Expressions 83.67/71.10, Modules 78.65/70.38, Associative 96.15/68.54 and Statements 80.40/62.84. See QUAL-238 for simulation and mutation evidence. Other ports deferred in #58.

## INTERVAL-081 | Keyed packed identifier export

For scalar classes, use --protect-ids with a nonblank VFE_PROTECT_KEY environment value and a fresh --uhdm destination. Cache reuse, CST output, round trips, dumps and preprocessor-only output are incompatible. The CLI stages protected bytes beside a new destination. In memory, ToIdentifierProtectedBytes leaves the source graph untouched. This is deterministic source-name obfuscation only. Literal program data, tool paths, errors during compilation and caller-chosen output filenames can remain visible. Unsupported metadata fails export. No claim for protected libraries or arbitrary SV.

The pinned v5.050 src/V3File.cpp VIdProtectImp and src/V3String.cpp digestSymbol define the prefix alphabet and collision behavior. Use the target framework's SHA256.HashData and Convert.ToBase64String with the compatible two-character substitution. No new package or solver dependency. Short name collisions lengthen the next name in three-character increments. The two colliding reference names in the unit check exercise this. The projection uses a private per-export dictionary and a dedicated marker for supported predicate text.

SDK 11.0.101 Release via INTERVAL-017/027 passed 186/186 units and 64 ClassConstraintTests at 256 examples each (16,384). ProjectedIdentifiers_DistinguishNames uses PCG stream 1 state 405001. Returning an unprojected name on first insertion failed aoDp_oj8RPO1 with (541, 1856) after five shrinks. Coverlet.Console 10.1.0 unit coverage in percent line/branch was Vfe 56.22/42.22, ProtectedNames 95.74/84.00 and UhdmDatabase 75.00/61.96. The isolated single protected CLI invocation measured vfe-cs 36.84/27.70. Missing key, stale destination, dump combination and duplicate request exited 1. The preexisting output hash did not change. See VeloSim QUAL-239 for driver, sanitizer and differential evidence. Other ports tracked in #58.

## INTERVAL-082 | Wildcard class arrays and binary64 values

For a single class int dimension [*], write assoc_wildcard with an element type but no fabricated Index_typespec. Exclude it from typed pattern binding and reject a wildcard foreach cursor. For an associative or unresolved hierarchical selection retain the expression itself. A previous fold through an int lost the high word of 64'h1000000ff. Applying the change to every fixed index then broke the normalized decimal storage identities in joint tuple constraints. The final version retains the fixed-slot convention.

Negative key testing exposed a second defect. A real literal used as an index had fallen back to integer zero, and a real declaration had become one bit. Both were also corrupting previously accepted regression drivers. Real and realtime now serialize as RealVar with RealTypespec and width 64. Real literals use the lexer value, finite and parsing checks and invariant round-trip formatting. Unsupported binary32 shortreal storage and nonfinite literals fail explicitly. The runtime support and limitations are in VeloSim QUAL-240.

Reproduce with INTERVAL-017 and 027 using SDK 11.0.101 and Release. Initial units failed at bag.sv line 2 and later reported zero real variables instead of two. Final 188/188 units, 66 ClassConstraintTests with 256 examples each (16,896). New PCG stream 1 states 406001 and 406002 cover neighbors, malformed shapes and exact dyadic decimal values. The first test build reported xUnit2031. Using the predicate overload fixed it and all 66 passed again without that warning.

Coverlet.Console 10.1.0 line/branch percentages on Vfe.Tests were Vfe 56.28/42.31, Associative 96.49/71.91, Expressions 83.84/71.24, Modules 78.67/70.43 and Types 87.24/79.88. In separate MSBuild source substitutions, a fabricated wildcard index type failed 6higBZcA9rs1 at (9, False, False) after four shrinks on the wildcard preview. Replacing the serialized real value with zero failed fgeYM-lllD71 at (255, False) after three shrinks on the binary64 revision. These are targeted mutations with no overall mutation score.

The C++ source already has wildcard recognition, RealTypespec and real literals. Rust has wildcard syntax and real type handling in the elaborator. Full parity was not tested. Other frontend work remains deferred in [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## INTERVAL-083 | Selected row sizes and live signed state

The unmodified t_randomize_method_types_unsup source previously failed C# elaboration at 20 and 25. With both changes in UhdmElaborator.Sequence.cs it serializes two calls. A selected row uses vfe.array.row_size with the field and signed int subscript under vfe.hard_intervals.3. The limit remains a separate operand. vfe.field_order.3 retains an addition whose left RefObj.Actual_group is the state declaration. Only a single strict int comparison per such declaration block is supported. Other state arithmetic, variable row indices and argument-bearing size calls remain outside this slice.

Use the INTERVAL-082 Release commands with fresh pinned342 outputs and .NET SDK 11.0.101. The new packed round-trip regression started red with both constraints rejected, 188/189. After the fix 189/189 units passed. ClassConstraintTests passed 67/67 with VFE_FUZZ_ITER=256, including both spellings and malformed calls under PCG(1,407001). Coverlet.Console 10.1.0 over Vfe.Tests measured Vfe 56.32% lines and 42.39% branches. Sequence.cs Impl measured 94.01% and 75.64%. CLI coverage was not collected.

An isolated MSBuild substitution changed the serialized row index to zero. RaggedSizes_PreserveSubscriptAndLimit killed it at seed aOyRV8uKi4q1 with (36,28,True,False) after three shrinks. No overall mutation score. Both other elaborators emit vfe.field_order.1. Their extensions remain deferred in [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58). Native behavior and the still open error golden are recorded in VSIM-M10-QUAL-241.

## INTERVAL-084 | Signed windows on nested receivers

The INTERVAL-083 matcher admitted a single strict comparison with addition. A window combining subtraction and an inclusive upper bound failed at the declaration. The new packed round-trip test failed on that case, with 189/190 units passing. The updated vfe.field_order.3 representation binds each offset explicitly to its own state field. It preserves +, -, <, >, <= and >= for signed instance int targets and non-random signed instance int state. Unsupported variable, unsigned and random endpoints remain outside this slice.

Use the preceding Release procedure with fresh pinned343 paths and SDK 11.0.101. Vfe.Tests passed 190/190 and ClassConstraintTests 68/68 with VFE_FUZZ_ITER=256. StateWindows_KeepIndependentOperands uses PCG(1,408001) including malformed unresolved names. Coverlet.Console 10.1.0 on Vfe.Tests measured 56.33% lines and 42.41% branches in Vfe and 94.09% and 76.05% in Sequence.cs Impl. The CLI was unmeasured. Replacing StepOp with unconditional VpiAddOp in an isolated MSBuild substitution failed at seed aKOeC4n36L01, shrunk twice to (305,True,True,False). No overall mutation score. Both C++ and Rust have vfe.field_order.1. Their extended port work is deferred in [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58). See QUAL-242 for the consumer, tests and limitations.

### INTERVAL-085 | Handle identity and associative index updates

Class keys reference their declared Class_defn through Index_typespec. Complete unsigned bit or logic tuples may now occur outside classes. The paired key concatenates outer then inner. Nonnegative decimal literals use the existing scalar conversion through 64 bits per axis. Wider axes require exact sized literals. Prefix and postfix expressions reuse the statement update and its lvalue reference. Reader storage and operation codes are unchanged. Class cursor traversal, dynamic tuple keys and partial rows remain outside this scope.

Run the Release Vfe.Tests entry point and ClassConstraintTests as in INTERVAL-084 with VFE_FUZZ_ITER=256. The new packed test initially failed both shapes, then passed with all 191 units. All 69 properties passed. TypedMap_SeparateAxesAndCursorEffects uses PCG(1,409001) and UInt128 arithmetic. Reversing the tuple in an isolated build failed after two shrinks, seed 0_mAl8_ZZIZ1, widths 22 and 52, values 1521 and 1313. Coverlet.Console 10.1.0 measured Vfe.Tests against Vfe at 56.33% lines and 42.43% branches. No Stryker score. See VeloSim QUAL-243 for runtime checks. C# only under issue 58.

### INTERVAL-086 | Declared map aliases and fallback patterns

A block typedef with a dimension was silently skipped. A structured default was treated as an ordinary key. Bind a one-axis alias in the defining scope and preserve its typespec independently of the element. Use the reader's existing terminal TaggedPattern convention. Empty replacement is an explicit Verilator compatibility case. Nested aliases and default rows of flattened tuples are unsupported.

The new packed test initially found no array. Vfe.Tests then passed 192/192. ClassConstraintTests passed 70/70 with VFE_FUZZ_ITER=256. The new PCG(1,410001) property varies width, a shadowing declaration, key truncation, default position and malformed duplicates. Omitting the tag failed at seed f5QAVkp87lv1 after two shrinks (2,467,true,false). Coverlet.Console 10.1.0 measured Vfe.Tests against Vfe at 56.36% lines and 42.46% branches. Directed mutation only. C# scope, parity deferred in issue 58. See VeloSim QUAL-244 for reference disagreement.

### INTERVAL-087 | Fixed declaration initialization

The array branch of EmitSignalDecl returned without an initializer. The new packed test initially failed with a missing Expr. The directed simulation stopped at line 10. For integral module variables the writer now requires complete literal rows for positional patterns and concatenations. It places reversed axes into numeric-low-first storage only after flattening. Rank-one still uses declaration order. No reordering of expression side effects. This change does not implement dynamic or class initializer handling.

Vfe.Tests passed 193/193. ClassConstraintTests passed 71/71 with VFE_FUZZ_ITER=256. PCG(1,411001) includes malformed rows. Dropping axis reversal failed on a two by two case (false,true,false), seed 6L3Od49Qi2L1 after four shrinks. Coverlet.Console 10.1.0 measured 56.40% lines and 42.52% branches against Vfe, 79.20% and 70.60% for Impl in Modules. Directed mutation only. See VeloSim QUAL-245 and issue 58.

## INTERVAL-088 | Array method projections

An array method with an expression used to lose its predicate. A packed ownership check failed on fc97e77 and the directed sort stopped at line 11. The writer now emits With and call-owned automatic declarations for the value and position or integral map key. The receiver and captured scalars keep their original declarations. Brace constraints still use SelectedDraw. The module initializer path preserves concatenated string literals in rank-one queues and dynamic arrays.

Release Vfe.Tests passed 194/194. ClassConstraintTests passed 72/72 at VFE_FUZZ_ITER=256. ArrayMethod_IteratorOwnership used CsCheck PCG(1,412001), including foreign indices, explicit names, both index spellings, static and dynamic storage. Replacing the index binding with the value in an isolated MSBuild source substitution failed as expected after six shrinks at (1,False,False,False,False), seed exMO0pyspXv1. Directed mutation only. Coverlet.Console 10.1.0 on Vfe.Tests measured 56.48% lines and 42.55% branches in Vfe and 89.13% and 43.55% in ArrayMethods Impl.

Bounds include integral elements through 64 bits, zero-based ascending fixed sequences, queues, dynamic arrays and integral map keys through 32 bits. String projections are limited to literal equality or inequality in index locators. Struct, class, array-valued and side-effecting projections still need separate support. See issue 58 and VeloSim QUAL-247 for execution evidence.

## INTERVAL-089 | Generic interface binding

With e18db88 the new packed test read parameters 0 and 0 instead of 7 and 13. The simulation probe reported non-struct access. The definition is now bound separately per actual before member expansion. Forwarded widths follow the existing parameter path. Ordered connections include ordinary scalar slots. Method tables reference the concrete instance. Each generic formal intersects visible routines with its named modport imports. The design follows the C++ binding approach in elaborator.cpp. C++ and Rust were inspected only. No new dependency.

Before method binding the probe still rejected read_data and write_reply. With the correction Vfe.Tests passed 195/195, ClassConstraintTests 73/73 with VFE_FUZZ_ITER=256. GenericInterface_ForwardsParameterWidths used CsCheck PCG(1,413001), alternating named and ordered ports, swapped actuals and malformed scalar connections. An isolated mutation dropping forwarded overrides was killed on the data-binding revision before the routine extension. After three shrinks (2,False,False,False) produced 1 and 1 instead of 2 and 3, seed 2c052bZzcf41. Coverlet.Console on the final Vfe.Tests measured 56.59% lines and 42.66% branches in Vfe, 66.66% and 58.33% in InterfaceCalls Impl. No exhaustive mutation claim.

Named imports and direct writes are covered. General view propagation, prototypes, explicit modport expressions, multidimensional shapes and task argument directions need further work. See VeloSim QUAL-248 and issue 58.

## INTERVAL-090 | Interface arrays, views and member widths

The generic array initially failed at binding. Previously only the first axis expanded. The new shape carries axis lengths and ordered suffixes. Rightmost varies fastest. Reject a dimension product above 4096 before expansion. Preserve the common parameter set on an array. Each element owns its concrete methods. A full-array reference supplies no single method target.

A control group caught two regressions in INTERVAL-089. An explicit typed port had an empty method table. The focused test reproduced VFE_INTERFACE_CALL. The actual and formal now each narrow imported methods. The independent class member width check follows the class declaration for fixed integral fields without evaluating a null handle. The prior submodule parameter was emitted as zero.

Vfe.Tests 197/197 and ClassConstraintTests 74/74 passed at VFE_FUZZ_ITER=256 on the combined changes. Coverlet.Console 10.1.0 measured Vfe at 56.64% lines and 42.75% branches, Types Impl at 87.58% and 80.98%, Modules Impl at 79.61% and 70.85%, ConstEval Impl at 61.42% and 49.84%. CsCheck PCG(1,414001) varied directions, negative indices, sizes and shape errors. Mapping every position to zero was killed on the array iteration before the view change, seed aBIQtDVxrTA1, two shrinks to (2,2,False,False,False). Directed substitution only. No claim for instance-dependent overrides per array element, inherited class fields, dynamic paths or complete modport visibility. See issue 58 and QUAL-249.

## INTERVAL-091 | Child array storage

On f5209ae the packed probe found zero child array bindings instead of two. Each completed instance now contributes its own scope to its parent. Resolve the first name lexically and subsequent names only inside the selected instance. Pass its shape to the existing selector lowering while preserving caller lookup for subscript expressions. Forward instantiation order, partial slices and generate scopes still need work.

Vfe.Tests passed 198/198 and ClassConstraintTests 75/75 with VFE_FUZZ_ITER=256. Coverlet.Console measured 56.66% lines and 42.78% branches for Vfe, 83.73% and 70.99% for Expressions Impl. CsCheck PCG(1,416001) varied extents, sibling and relay selection. Replacing nested lookup with null was killed after two shrinks to (2,False,True), seed 9tqLjt-UdZ21. Directed mutation only. See issue 58 and QUAL-250.

## INTERVAL-092 | Integral enumeration labels

Inventory B rejected the PADTYPE_GPIO enumerator at t_param_array.v line 49. The new packed test and directed simulation initially failed with VFE_UNSUPPORTED_ARRAY_INITIALIZER. Reuse scalar enum lowering after checking visibility and a supported base width. This retains the physical order handling introduced in INTERVAL-087. The negative controls reject storage reads and updates.

Vfe.Tests passed 199/199. ClassConstraintTests passed 76/76 with VFE_FUZZ_ITER=256. Coverlet.Console measured Vfe at 56.67% lines and 42.81% branches, Modules Impl at 79.66% and 71.59%. CsCheck PCG(1,417001) varied the explicit base value and order. Removing the enumerator allowance was killed after four shrinks to (11,False,False), seed 1XgbT5cpifM1. Directed mutation only. The local-parameter typedef and constant function returning an unpacked array in t_param_array9 remain unresolved. See issue 58 and QUAL-251.

## INTERVAL-093 | Nested interfaces

ea0883b produced zero ports instead of four. The directed reader rejected both b[0][1].inner.data and a bit-select placeholder. Reuse interface expansion for unrestricted scalar child interfaces, pass their resolved parameters, retain component boundaries through packing and guard recursive expansion. Qualified indices now use the owner for array lookup and the caller for constant evaluation. Named modport expressions, nested array instances and runtime selection of an interface instance remain outside this change.

Vfe.Tests passed 200/200 and ClassConstraintTests 77/77 with VFE_FUZZ_ITER=256. Coverlet.Console 10.1.0 measured Vfe at 56.69% lines and 42.85% branches, Types Impl at 87.28% and 80.95%, ConstEval Impl at 61.71% and 50.15%. CsCheck PCG(1,418001) varied shapes and child widths, including unsupported nested arrays. Removing the child name from the high connection was killed after three shrinks to (2,3,5,False), seed 6YozGYTYlj91. Directed mutation only. See issue 58 and QUAL-252.

## VFE-M10-INTERVAL-094 | Wildcard map literals and declaration lifetime

At 6fe138f the new regression failed both the block alias and the direct declaration. The first implementation incorrectly accepted a random string class property. The existing negative caught it. Restored the class restriction for direct and alias declarations. Reused ConstBits, MapPattern and the existing sparse map reader. The supported wildcard domain is at most 64 significant bits. Dynamic string indices and wildcard cursors remain unsupported.

Release .NET SDK 11.0.101 passed 201/201 Vfe.Tests and 78/78 ClassConstraintTests at VFE_FUZZ_ITER=256. Coverlet.Console 10.1.0 on Vfe.Tests measured 56.82% lines and 42.99% branches for Vfe. MapEntries Impl measured 96.95% and 74.75%. CsCheck PCG(1,421001) varied byte pairs, aliases and duplicates. In an isolated MSBuild substitution, reducing the normalized key width to eight failed after five shrinks at (65,69,False,False), seed 8E5LE8qqC3u1. Expected 16709, got 69. Directed mutation only. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-095 | Static associative tables indexed by enumerators

2ca2ee8 failed the packed test with VFE_UNSUPPORTED_CLASS_ARRAY_INITIALIZER. The new code checks Enum_consts ownership before constructing a bit constant. It reuses the existing associative assignment pattern, with a model-owned lifetime. Release .NET SDK 11.0.101 passed 202/202 Vfe.Tests and 79/79 ClassConstraintTests at VFE_FUZZ_ITER=256. Coverlet.Console 10.1.0 measured Vfe at 56.83% lines and 43.02% branches. MapEntries Impl measured 97.04% and 74.31%. CsCheck PCG(1,422001) varied origins, order and foreign labels. Removing the owner test in an isolated build failed after three shrinks at (-1,True,True), seed 6LM7JPeuybr1. Directed mutation only. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-096 | Record projections, sparse indices and wide reductions

The regression failed on a01414e at wildcard shape and typed unique_index. A first fix compared the syntax list length including commas. Counting nodes instead preserves the two int fields. The supported layout is a scalar record up to 64 bits with int members. Named reduction calls require an int return and one matching input. Literal membership uses a single call operand. Invalid members and wildcard indices are negative controls.

Release SDK 11.0.101 passed 203/203 Vfe.Tests and 80/80 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet.Console 10.1.0 measured 56.90% lines and 43.17% branches in Vfe. ArrayMethods Impl measured 92.51% and 59.87%. CsCheck PCG(1,423001) exercised shadowing, key kinds, field order and malformed names. Forcing zero as the lower slice bound was detected after three shrinks, seed 1HK-LRLLe5m1 at (8,False,True,False). Directed mutation only. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-097 | Class handles in typed associative arrays

The new unit case failed on the prior template binding. A subsequent IoDecl schema error revealed that the compatibility text belongs on ArrayVar only. ArrayTypespec now carries the index on input formals. Class aliases share the class definition without renaming it. Negative cases cover duplicate keys and unknown types.

Release .NET 11.0.101 passed 204/204 Vfe.Tests and 81/81 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet.Console measured Vfe at 56.95% lines and 43.28% branches, Classes at 93.17% and 76.45%. CsCheck PCG(1,424001) varied names, declaration order and unknown types. Removing the specialization argument in an isolated MSBuild override failed in seven shrinks at seed d3QShzNZEM-1, sample (41, True, False), expected B41 but got A41. Directed mutation only. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-098 | Sequence deletion and sparse address preservation

On fb7beb8 the signed-key case failed to elaborate. The original foreach deletion driver advanced past a shifted entry. Size changes during iteration are a Verilator and UVM compatibility convention, outside the defined IEEE loop result. Compare before and after sizes in each individual loop. Keep the increment on the continue path, with step zero only after shrink. Indirect calls can mutate the container. Restrict the extra reads to a simple variable and leave nested receiver evaluation alone. The old class_sequence_graph structural check expected a single size call and failed. It now requires exactly three calls, all bound to the same declared array, and the new test verifies capture and increment identities on packed reload.

SDK 11.0.101 Release passed 205/205 Vfe.Tests and 82/82 ClassConstraintTests at VFE_FUZZ_ITER=256. Coverlet.Console measured Vfe at 56.95% lines and 43.28% branches, Statements at 80.06% and 63.70% and MapEntries at 97.07% and 72.76%. CsCheck PCG(1,425001) varied signed spellings and collisions. Reverting signed normalization in an isolated MSBuild mutation was detected after five shrinks, seed een5yOiitwA1 and sample (182,False). No Stryker score. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-099 | Interface call positional arity

On d6f9337 both calls failed to elaborate. The separated syntax list includes commas. Count nodes and continue to reject empty or named arguments in this positional implementation. Slang accepted the single and double input controls and rejected the missing operand. A missing operand, a gap, excess arguments and unsupported named calls have explicit negative checks.

Release .NET 11.0.101 passed 206/206 Vfe.Tests and 83/83 ClassConstraintTests at VFE_FUZZ_ITER=256. CsCheck PCG(1,427001) varied arity, omissions and extra arguments. Restoring separator counting in an isolated build failed at (2,2,False), seed 6GdSZWNfuq_1 after one shrink. Directed mutation only. Coverlet.Console measured Vfe at 56.96% lines and 43.28% branches, InterfaceCalls Impl at 100% and 95.83%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-100 | Interface array port slices

Before correction, the new generic slice failed to resolve its actual. The concrete upstream ports were compared to an unparsed expression. Carry typed axes, widen endpoint arithmetic to Int128, and take a contiguous window of suffixes in declaration order. Resolve parameters before expanding the child. Keep full scalar selections on their original bindings. Supported syntax here is a directly named array, fixed prefix and optional terminal range.

Release .NET 11.0.101 passed 207/207 Vfe.Tests and 84/84 ClassConstraintTests. Coverlet.Console measured Vfe at 57.01% lines and 43.34% branches, Types Impl at 87.42% and 80.92%. CsCheck PCG(1,428001), VFE_FUZZ_ITER=256 exercised both directions, negative labels, singleton and wider spans. A directed mutation forcing the lower endpoint first failed after two shrinks at (2,0,True,False) with seed eOQA3qAynWM1. Invalid widths, mismatched shape, reversed bounds, nonconstant indices and overshoots are negative controls. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-101 | Typed casts and associative index conversions

C# previously lost the handle declaration and lowered a declared target as a default bit. The new packed test failed at the missing ChandleVar (207/208). The declaration now supplies the type to both folding and lowering. Only integral targets fold here. Unsupported expression targets give VFE_UNSUPPORTED_TYPE_REFERENCE. A 64-bit opaque handle slot does not establish DPI interoperability.

Release .NET 11.0.101 passed 208/208 units and 85/85 ClassConstraintTests. Coverlet.Console measured Vfe at 57.04% lines and 43.42% branches. Types Impl measured 87.85% and 81.75%, ConstEval Impl 62.46% and 50.78%. CsCheck PCG(1,429001), VFE_FUZZ_ITER=256 varied width and signedness. Substituting TypeInfo.Default for the target failed after three shrinks at (2,True), seed 9zyJ2fQzhu01. This was a directed mutation. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-102 | Queue results of integral array locators

Before correction the new test saw one call instead of three. Nonparenthesized locators used a hierarchical path and the return type was missing. Both forms now share MethodCall and refer to the same declared element type. Explicit queue and dynamic array initialization retains unpacked positional operands. An unsupported default pattern receives VFE_UNSUPPORTED_ARRAY_INITIALIZER.

Release .NET 11.0.101 passed 209/209 units and 86/86 ClassConstraintTests. Coverlet.Console measured Vfe 57.07% lines and 43.48% branches, Classes Impl 93.16% and 76.36%, Expressions Impl 84.08% and 71.04%, Modules Impl 79.84% and 71.54%. CsCheck PCG(1,430001) ran 256 samples varying key, width and spelling. A directed substitution of dynamic array for queue was detected after five shrinks at (2,False,False), seed 8mPbcwHAeS71. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-103 | Null handles and discarded dynamic casts

The red test recorded zero system function calls instead of one. An isolated literal-only correction restored t_cast_class but t_castdyn failed on the discarded cast at line 80. Emit a located 64-bit zero payload with VpiDecompile set to null. Route the discarded system cast through expression lowering so its result can be ignored independently from its store. Bare calls remain SysTaskCall.

Release .NET 11.0.101 passed 210/210 units and 87/87 ClassConstraintTests. Coverlet.Console measured Vfe at 57.09% lines and 43.53% branches, Expressions Impl 84.13% and 71.07%, Statements Impl 80.17% and 63.72%. CsCheck PCG(1,431001), VFE_FUZZ_ITER=256 varied spelling, whitespace and call context. Replacing the null spelling with zero failed after three shrinks at (False,True,0), seed 399NzkDFkvC1. No general Stryker score. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-104 | Inclusive queue bounds and observable arguments

Before correction [$:N] failed VFE_UNSUPPORTED_ARRAY_SHAPE (210/211 units). Enabling the range also exposed lost argument effects. The new function test failed before the constant frame correction (211/212). Refuse to fold writes outside this frame or unknown expression statements. Preserve local arithmetic. Negative bounds, unknown bits, variables and out-of-range maxima retain located diagnostics. Class, formal and nested shapes remain outside this change.

Release SDK 11.0.101 passed 212/212 Vfe.Tests and 88/88 ClassConstraintTests, VFE_FUZZ_ITER=256 with PCG(1,433001) for the new property. A directed mutation incrementing the serialized maximum failed after two shrinks at (1897, False), seed c5lTY-4o6Rw1. No aggregate Stryker score. Coverlet.Console 10.1.0 measured Vfe 57.17% lines and 43.68% branches, Modules Impl 79.95% and 71.65%, ConstEval Impl 64.08% and 53.34%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-105 | Declaration order for dependent enum constants

Inventory D lost t_enum_value_assign. The new test reproduced VFE_UNRESOLVED_ENUM_VALUE for Low, Both and FromType (212/213). A trial moving parameters ahead of ports broke five earlier width checks and still rejected a concatenation. Instead keep callable indexing early and resolve body typedefs in the existing ordered storage and parameter pass. Use the existing ConstBits interpreter and destination coercion for representable explicit values. Retain the missing-label diagnostic. This is not a check for all illegal enum encodings or overflows.

Release SDK 11.0.101 passed 213/213 units and 89/89 ClassConstraintTests. VFE_FUZZ_ITER=256 with PCG(1,435001) for the label property. Adding one to explicit labels failed after two shrinks at (0,1) seed dr3RlBiceYA1. No Stryker score. Coverlet.Console 10.1.0 measured Vfe 57.18% lines and 43.70% branches, Modules Impl 79.95% and 71.65%, Types Impl 87.90% and 81.85%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-106 | Packed arrays of enum elements

Before the change 213/214 units passed. The new test found no packed vector storage. Emit PackedArrayTypespec with the enum as Elem_typespec. Preserve outer declaration order, retaining the element dimensions in selection metadata. Missing and oversized dimensions fail VFE_UNSUPPORTED_PACKED_ENUM. Flat labels remain attached to the element enum.

Windows .NET 11.0.101 Release passed 214/214 units and 90/90 ClassConstraintTests. VFE_FUZZ_ITER=256. CsCheck PCG(1,436001) varies width, count and direction. Swapping left and right in the selection metadata failed after five shrinks at (1,2,False) seed 7En8mNaB1Qa1. No Stryker score. Coverlet.Console measured 57.21% lines and 43.72% branches for Vfe, Types Impl 88.37% and 81.35%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-107 | Live queue bounds and value slices

The first red test found zero size calls instead of two. Bind the end index as signed size minus one at the closest queue, even inside another index. Reject an unbound $ with VFE_UNBOUND_QUEUE_END. A second red test found no pattern nodes for the two singletons. Preserve shape at both whole-queue and slice destinations. A static string queue was empty in the reader. Keep its pattern on the declaration across block reentry.

Release .NET 11.0.101 passed 216/216 units and 91/91 ClassConstraintTests. CsCheck PCG(1,437001), VFE_FUZZ_ITER=256. Changing the decrement from one to zero during endpoint work failed after three shrinks at (0,False) seed f1HxYmVRZL_1. No aggregate mutation score. Coverlet.Console final Vfe 57.25% lines and 43.76% branches, Expressions Impl 84.38% and 71.42%, Statements Impl 80.36% and 63.80%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-108 | Dynamic outer axes and declared row direction

The first directed graph failed VFE_UNSUPPORTED_ARRAY_SHAPE, 216/217 units passed. Share the existing class row representation with uninitialized module or static-lifetime procedural integral declarations up to 64 bits. Runtime outer and inner axes carry no fixed bounds. A constant inner axis retains both endpoints in the range and foreach metadata. This slice supports nonnegative endpoints under 65536 and keeps automatic nested blocks unsupported.

Windows SDK 11.0.101 Release passed 217/217 units and 92/92 ClassConstraintTests. VFE_FUZZ_ITER=256 with PCG(1,438001). Swapping the serialized fixed row endpoints was detected after one shrink at (1,0,True), seed 2oyO_auABjx1. No aggregate Stryker score. Coverlet.Console measured Vfe 57.26% lines and 43.84% branches, Modules Impl 80.07% and 72.46%, Statements Impl 80.30% and 64.21%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-109 | Live bounds on named runtime sequences

The previous unit suite plus the new test failed 217/218, finding no live size calls instead of three. Keep constant answers for static shape queries and lower extent-dependent operations through the typed receiver. The signed cast preserves negative empty indices. This path covers direct named queues and dynamic arrays. Nested live row queries and arbitrary member expressions are outside its scope.

Release SDK 11.0.101 passed 218/218 units and 93/93 ClassConstraintTests with VFE_FUZZ_ITER=256 and PCG(1,439001). Replacing subtraction by addition failed at (5,0,False) after nine shrinks with seed 9fb_lliSDqH1. No Stryker score. Coverlet.Console measured 57.31% lines and 43.92% branches on Vfe, 64.09% and 53.42% on ConstEval Impl, 84.76% and 71.82% on Expressions Impl. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-110 | Runtime rows under fixed and typed indices

The initial run passed 218/219 with VFE_UNSUPPORTED_ARRAY_SHAPE at nested.sv lines 2 through 6. Release SDK 11.0.101 passed 219/219 and ClassConstraintTests 94/94 including 256 samples with PCG(1,440001). Substituting LowerExpr for RowPattern failed after four shrinks at (0,False,False) with seed 3WwBW30KJmz1. Directed mutation only. Coverlet.Console lines and branches measured 57.32% and 43.97% Vfe, 80.21% and 72.99% Modules Impl, 80.36% and 64.35% Statements Impl. No graph extension. Bounded inner queues and arbitrary outer offsets remain excluded. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-111 | Module string tuples and selected-row iteration

Two 219/220 runs exposed the missing module axes at paths.sv:3,6 and a synthetic size bound for a selected descending row. The fixed Release CLI passed 220/220. ClassConstraintTests passed 95/95 including 256 draws at PCG(1,441001). Accepting shorter paths failed at (2,True), seed 0003c5v3kBJ1 with zero shrinks. No Stryker score. Coverlet.Console measured 57.32% lines and 43.99% branches Vfe, 93.91% and 76.23% Associative Impl, 80.21% and 72.99% Modules Impl and 80.36% and 64.35% Statements Impl. Unconnected local variables only for this extension. No port or partial prefix support. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-112 | Runtime row typedefs and per-call initializers

The first unit run passed 220/221. alias.sv:4,6 exposed unsupported aliases and local lifetimes. Release SDK 11.0.101 passed 221/221 and 96/96 ClassConstraintTests including PCG(1,442001) at VFE_FUZZ_ITER=256. Forcing inherited queues to dynamic arrays failed at (1,False,True) after five shrinks with seed 7RYTyK9dlXf1. Directed mutation only. Coverlet.Console lines and branches measured 57.34/44.07% Vfe, 80.32/73.55% Modules Impl, 80.32/64.41% Statements Impl, 93.18/76.50% Classes Impl. Only compatible scalar row types and explicit subroutine activation are covered. Mismatched typed row casts and nested static task locals require further support. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-113 | Dynamic row values and keyed lifetimes

Two red runs passed 221/222. rows.sv:2-4 exposed unbound domains and replicated initialization. The record probe found no r.a array. Reuse the column path for direct unpacked module records with independent integral members. This does not implement general nested records, aliases, record assignment or user-defined conversions. Preserve explicit keys and the vfe.pattern.repeat_one tag in packed UHDM. SDK 11.0.101 Release passed 222/222 units and 97/97 ClassConstraintTests including PCG(1,443001) with VFE_FUZZ_ITER=256. Decrementing the repetition count failed at (2,0) after five shrinks, seed 06J6o6l71jD1. Directed mutation only. Coverlet.Console lines and branches measured 57.41/44.23% Vfe, 96.18/76.30% Columns Impl, 64.11/53.41% ConstEval Impl, 85.11/72.13% Expressions Impl, 80.34/73.98% Modules Impl and 80.94/65.31% Statements Impl. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-114 | Fresh allocation and source preservation

Before the change 222/223 units passed. The graph was missing the declaration allocation. The first corrected CLI still lost automatic allocation before the first class cast. Use a blocking assignment in the block on each activation. Release SDK 11.0.101 passed 223/223 units and 98/98 ClassConstraintTests including PCG(1,444001) with VFE_FUZZ_ITER=256. Restoring scalar lowering for a positional source failed at (0,0) after two shrinks with seed 0PbItlLo3Gf1. Directed mutation only. Coverlet.Console lines and branches measured 57.43/44.27% Vfe, 85.28/72.42% Expressions Impl, 80.38/74.18% Modules Impl and 80.97/65.14% Statements Impl. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-115 | Array values in constant function calls

The previous code emitted INT:0 instead of INT:510. The first completeness check missed optimized assignments and rejected both valid calls, also 223/224. Route both optimized index forms and the general selector through StoreElement. Stage the result, reject incomplete frames or mismatched extents and issue VFE_CONST_ARRAY_CALL at the module parameter. This is a one-dimensional int subset with a named fixed return typedef and positional formals. Explicit array return statements, partial writes, named arguments and general multidimensional constant functions remain outside the subset.

SDK 11.0.101 Release passed 224/224 units and 99/99 ClassConstraintTests including PCG(1,445001) at VFE_FUZZ_ITER=256. Using the actual bounds for a dynamic formal failed at (2,4,True) after five shrinks with seed c-kMtpzoKNj1. No Stryker score. Coverlet.Console Vfe lines and branches 57.53/44.36%, ConstEval Impl 65.84/54.26%, Modules Impl 80.73/74.52%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-116 | Queue values with fixed unpacked rows

The earlier frontend rejected both aliases in csharp_fixedrows and t_queue_unpacked. The old reader rejected the repaired graph at lines 23 and 55. Store the fixed range on the inner ArrayVar. The alias subset has static module or procedural storage, one unbounded queue axis and one fixed nonnegative row. Class and port aliases remain unsupported.

SDK 11.0.101 Release passed 225/225 units and 100/100 ClassConstraintTests. QueueRow_Domain used PCG(1,447001) and 256 samples. Swapping bounds failed at (74,3,False), seven shrinks, seed 65IQLWBxv7a1. Directed mutation only. Coverlet.Console Vfe lines and branches 57.56/44.42%, Associative Impl 97.40/79.24%, Modules Impl 80.85/74.69%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-117 | Typed string records through class queues

The first implementation counted separators as operands, failing one of 226 units. Count syntax nodes when matching positional fields. The corrected SDK 11.0.101 Release run passed 226/226 units and 101/101 ClassConstraintTests. PCG(1,448001) sampled 256 layouts. Removing the string type check was killed with seed 00WN0Es-xMi1 at (2,True,False) after three shrinks. Directed mutation only. Coverlet.Console Vfe line and branch coverage 57.58/44.47%, Classes Impl 93.23/76.68%, Modules Impl 80.97/74.56%. This subset covers untyped positional patterns with at least two scalar string fields and input-only class methods. No general mixed struct support. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-118 | Eight scope randomization targets

The free scope path counted comma tokens against its eight-destination limit. The earlier eight-scalar reproducer reached reader exit 4 on std::randomize. JointDraw already used a list of destinations. ScopeTuple now checks the target list during enumeration, before any call is published. This remains a bounded subset.

SDK 11.0.101 Release passed 227/227 units and 101/101 ClassConstraintTests. Expanded ScopeDraws_PreserveArity to zero through eight targets, PCG(1,305001) over 256 samples. Mutating the limit to four failed at five, seed 00000001atI1 with zero shrinks. Directed mutation only. Coverlet.Console Vfe lines and branches 57.59/44.48%, ScopeTuple Impl 95.34/79.91%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-119 | Fixed unpacked patterns and constant slices

Before the new plan, selected slices and row assignments failed generation. Limit expansion to two dimensions, 4,096 elements, known fixed ranges and blocking writes of side-effect-free literals or separate module arrays. This does not establish semantic coverage of aliasing, NBA writes, side effects or recursive arbitrary types. Preserve the existing paths for other expressions.

Release SDK 11.0.101 passed 228/228 units and 102/102 ClassConstraintTests including 256 PCG(1,450001) generated layouts. Forcing low-to-high traversal failed on (2,1,True,False), four shrinks, seed aJKIiBuEUiA1. Directed mutation only. Coverlet.Console Vfe lines and branches 57.63/44.47%, FixedPatterns Impl 65.60/38.42%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-120 | Declared packed pattern lanes and keyed array calls

Pinned381 lost numeric keys before the reader and rejected the whole array assignment in the paired probe. PackedFields now constructs sized operands before generic expression lowering. The two-state consumer stages fixed-array calls before replacement. Scope is limited to bit and logic declarations with explicit ranges up to 4,096 bits and at most one leading selected packed dimension. Keyed unpacked calls require explicit complete keys on a static vector array and a blocking assignment. Type-key patterns and side effects inside defaults remain unqualified.

Release SDK 11.0.101 passed 229/229 units including five malformed shapes and 103/103 ClassConstraintTests. CsCheck PCG(1,451001) generated 256 examples. Forcing low-to-high key lookup was killed with seed cwRu8HG4y961 after seven shrinks at (7,5,True,0). Directed mutation only. Coverlet.Console 10.1.0 Vfe line/branch coverage 57.68/44.53%, PackedFields Impl 81.70/58.90%. Both positive directed examples also passed standalone Verilator v5.050 and Slang 12.2.0 elaboration. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-121 | Portless constant functions returning fixed int arrays

Pinned382 reported VFE_CONST_ARRAY_CALL twice in the directed example. Count arguments and ports by syntax nodes, inspect the body for non-ANSI declarations and use the existing initialized-result bitmap. In the array evaluator explicit static int local declarations receive fresh default values at elaboration. Slang 12.2.0 confirmed both zero and nonzero static initializers were skipped with warnings. The checked-in zero-initializer example passed Verilator v5.050. Whole-array comparisons here require matching signedness, one dimension and two-state int leaves. Implicit lifetime inference, body port support and non-int static initialization are outside this evidence.

Windows Release SDK 11.0.101 passed 230/230 units including excess arguments, old-style port and missing-write negatives. ClassConstraintTests passed 104/104 including 256 PCG(1,452001) equality comparisons. A directed mutant accepting an unequal element failed on (1,True,3), seed 3WigJFqunHO1 after two shrinks. No Stryker score. Coverlet.Console 10.1.0 Vfe lines/branches 57.73/44.57%, ConstEval Impl 66.96/54.66%, Expressions Impl 85.07/72.33%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-122 | Instance-specific int array parameters

Named and positional array actuals survive to instance specialization. Evaluate shape in the child and element expressions in the caller. Reuse the selected-receiver path for direct child parameters. Invalid expressions or unsupported element shapes fail with VFE_ARRAY_ACTUAL. The subset covers explicit one-dimensional integral declarations and simple positional or replicated values. Reverse-direction binding follows declaration order as in Slang. Verilator 5.050 reverses the actual in the mixed-direction diagnostic. The same-direction control agrees across both tools.

SDK 11.0.101 Release passed 231/231 units and 105/105 ClassConstraintTests including 256 layouts at PCG(1,454001). A directed reversal mutant failed at (6,False,False,1) after four shrinks with seed 5f1l9hdZVtv1. No Stryker score. Coverlet.Console Vfe lines/branches 57.77/44.61%, ArrayActuals Impl 75.51/55.71%, Modules Impl 81.26/74.67%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-123 | Typed constant array leaves across module parameters

Pinned385 rejected string and struct overrides with VFE_ARRAY_ACTUAL. A new scope table preserves string values and selection order separately from numeric constant arrays. Equal nominal packed structs share a layout. Runtime text selection is bounded to 1,024 elements and a simple index variable. Repeating a side-effecting selector would change behavior, so complex dynamic string indices are rejected. Scalar string literals retain their contextual typing. Requires a reader recognizing explicit string typespecs for comparisons.

SDK 11.0.101 Release passed 232/232 units and 106/106 ClassConstraintTests. CsCheck PCG(1,456001) generated 256 string length and direction combinations. Keeping only eight trailing characters was killed at (0,False,True) after two shrinks with seed 9pjnbFUZcFI1. Directed mutation only. Coverlet.Console Vfe line and branch coverage 57.78/44.67%, TextArrays Impl 56.06/58.62%, ArrayActuals Impl 76.00/55.26%. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-124 | Fixed-array function results in declaration order

Release SDK 11.0.101 pinned387 passed 233/233 console cases including four rejection variants and 107/107 xUnit cases with VFE_FUZZ_ITER=256. ArrayReturn_OrderedValues uses CsCheck PCG(1,457001). Reversing result order was detected at (2,true,0), seed caHOe_a8XVV1. Directed mutation only. Coverlet 10.1.0 console line/branch 57.79/44.73%, ArrayReturn 83.78/60.34%, ConstEval 66.09/54.43%, Expressions 85/72.45%. This bounded constructor subset excludes incomplete writes, arguments, external writes and unsupported destinations. See VSIM-M10-QUAL-284 for replay. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-125 | Specialized interface member types and constants

Release SDK 11.0.101 pinned389 passed 235/235 console cases with five malformed path variants and 108/108 xUnit cases at VFE_FUZZ_ITER=256. InterfaceTypes_SiblingWidths uses CsCheck PCG(1,458001). The pinned388 intermediate implementation failed the sibling property when both receivers were forced to the first instance, minimized to (3,2,3) seed dm9FD7H2WEy1. Directed mutation only. Coverlet 10.1.0 console line/branch 57.89/44.88%, InterfaceTypes 85.36/75%, Modules 82.63/76.12%, Types 88.72/82.19%, ConstEval 66.13/54.49%, InterfaceCalls 100/95.83%. Dotted formal aliases agree with Slang on t_lparam_assign_iface_array_typedef2. Slang rejects the direct nested instance references accepted by Verilator on csharp_iftype.sv. See VSIM-M10-QUAL-285. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-126 | Shape-checked multidimensional parameter overrides

Release SDK 11.0.101 pinned390 passed 236/236 console cases with six negative variants and 109/109 xUnit cases at VFE_FUZZ_ITER=256. ArrayActuals_MatrixOrdinals uses CsCheck PCG(1,460001). Changing every stride to one produced 3 instead of 2 on (2,2,false), seed dwXNsuv27YI1. Directed mutation only. Coverlet 10.1.0 console line/branch 57.93/44.93%, ArrayActuals 83.72/59.67%, ConstEval 67.05/55.22%. Limit 32 unpacked dimensions and 131072 elements. Exact count checks apply to overrides. Default initializer handling outside this path remains separate. See VSIM-M10-QUAL-286. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-127 | Inherit interface headers and size concatenations

Release SDK 11.0.101 pinned391 passed 237/237 console cases with an unrelated-interface negative and 110/110 xUnit cases at VFE_FUZZ_ITER=256. InterfaceTypes_ConcatWidth uses CsCheck PCG(1,461001). Replacing accumulation by the last width gave 3 instead of 10 at (3,4), seed cNtZbIVrHA51. Directed mutation only. Coverlet 10.1.0 console line/branch 57.94/44.96%, Modules 82.54/75.86%, InterfaceTypes 87.75/79.54%, ConstEval 67.09/55.35%. Direct references to instance parameters in constant expressions follow Verilator compatibility. See VSIM-M10-QUAL-287. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-128 | Preserve fill literals in explicit integral contexts

Release SDK 11.0.101 pinned392 passed 238/238 console cases and 111/111 xUnit cases at VFE_FUZZ_ITER=256. Casts_FillWidth uses CsCheck PCG(1,462001). Restoring scalar resize for the numeric cast produced 1 instead of 3 at width 2, seed aH7sOUDi0Wb1. Directed mutation only. Coverlet 10.1.0 console line/branch 57.94/44.96%, ConstEval 67.09/55.35%. Numeric mask tests use known two-state values only. The malformed-expectation simulation stopped at line 12. See VSIM-M10-QUAL-288. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-129 | Fixed array members in record constants and transitive interface types

C# .NET 11.0.101 Release pinned394 on Windows passed 240/240 units including malformed shapes and unknown alias, and 113/113 ClassConstraintTests. See constant_record_members_keep_fixed_array_shape and nested_typedef_does_not_rename_actual. CsCheck RecordArrays_LeftEdge and InterfaceTypes_AliasChain use 256 trials with PCG(1,465001) and PCG(1,466001). A directed reversed-lane mutant failed with seed 5e_z5rjICIT1, minimized (2, False, 4), expected 4 vs 5. No new Stryker campaign. Unit Coverlet line/branch 58/45.05% overall and 87.50/64% RecordArrays. Implementation spans UhdmElaborator.RecordArrays, Types, ConstEval, Expressions and Modules. RecordArrays caches one fixed unpacked dimension on supported constant fields, with the first declared element at the high end. Variable record updates and arbitrary nested array shapes remain outside this check. See VSIM-M10-QUAL-289 for packed simulations and commands. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-130 | Preserve interface storage through modports and generate scopes

Release pinned396 (.NET 11.0.101) passed 242/242 units (including hidden member and input-write negatives) and 115/115 ClassConstraintTests. New properties InterfaceView_RegionWidth and InterfaceView_OuterScope, 256 trials PCG(1,467001) and PCG(1,468001). Removing region flattening failed with seed 1u0_rOom82p1 at width 2. The preliminary 395 fuzz build overlapped the edit and exposed an implicit net at one generated receiver, seed 0CLRGmV-NG21. Only the isolated 396 run is counted. Coverlet unit line/branch 58.04/45.10% overall, Modules 82.61/75.99%, Types 90.35/83.91%, Expressions 84.70/72.44%. See VSIM-M10-QUAL-290 for the packed consumer, reference probes and scope. Explicit modport expression aliases remain unsupported. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-131 | Element and slice widths of unpacked record fields

Pinned397 Release passed 243/243 units including reversed and oversized selects, missing constants and wrong pattern length. All 116 ClassConstraintTests passed. CsCheck RecordArrays_Subscript exercised 256 draws with PCG(1,469001). A single-bit stride mutant failed after nine shrinks with seed dRNT7CToS7G1, (3,6,True,2), offset 3 instead of 9. Coverlet unit lines/branches 58.10/45.18%, RecordArrays 92.75/72.91%, Expressions 85.04/72.72% and Statements 82.13/66.99%. See VSIM-M10-QUAL-291 for negative bounds and native storage checks. Dynamic field indices, signed element arithmetic and multidimensional unpacked fields require separate evidence. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-132 | Size packed struct patterns before concatenation

Pinned398 .NET 11.0.101 Release passed 244/244 units and 117/117 ClassConstraintTests. These are frontend checks, distinct from the historical upstream failure set. PackedRecord_KeyOrder used 256 trials PCG(1,470001). A forced one-bit cast mutant failed after seven shrinks at (3,4,True), seed 4CYLqE24sUl1. Negative cases include missing, duplicate, excess and unknown fields, duplicate default and wrong replication count. Coverlet unit lines/branches 58.13/45.23%, PackedFields 85.95/64.28%, Modules 82.61/76.01% and Statements 82.15/66.95%. No complete Stryker run. Type keys and nested aggregate context remain open. See VSIM-M10-QUAL-292 for packed consumer results. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-133 | Bind integral unpacked struct defaults in the declaring instance

Windows .NET 11.0.101 Release pinned399 passed 245 units and 118 ClassConstraintTests. New CsCheck RecordDefaults_Initializer used PCG(1,472001), 256 trials. A zero-for-omitted-field mutant failed at 25 after three shrinks, replay 50hEELAXMt81, expected 6417, got 17. Unknown initializer references failed VFE_RECORD_DEFAULT. Coverlet unit lines/branches 58.19/45.31%, RecordDefaults 86.84/62.50%, Modules 83.11/76.94%, Types 90.36/83.91%, ConstEval 67.90/56.05%. Direct mutation only. Missing named constant fields are a Verilator compatibility behavior. Slang rejects that partial pattern. Four-state defaults and record pretty-printing remain outside this check. See VSIM-M10-QUAL-293. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-134 | Specialized interface widths through nested receivers

UhdmElaborator.InterfaceTypes.cs, Modules.cs and ConstEval.cs share the receiver with typedef imports. Probe interface_type_bits_uses_bound_receiver checks shadows and missing types. InterfaceTypes_Bits (CsCheck PCG(1,473001), 256 samples) compares direct, imported and signal widths across specializations. Reproduce as INTERVAL-133. Slang rejects the hierarchical queries in the cross-repository probe. Verilator 5.050 folds a doubly nested signal localparam to 3 despite inline width 12. This extension intentionally retains the specialized 11+1. See VSIM-M10-QUAL-294 for measured results. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-135 | Resolve integral record pattern type keys

UhdmElaborator.PackedFields.cs and ConstEval.cs share BindAtomKeys. Reproduce record_type_key_precedence (including malformed patterns) and RecordKeys_LastMatch with PCG(1,476001), VFE_FUZZ_ITER=256 as INTERVAL-134. Test both layouts. See VSIM-M10-QUAL-295 for end-to-end evidence. Nested and real-valued records remain separate. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-136 | Place constant array keys and spliced ranges

PatternPlacement.cs and ConstEval.cs, constant_array_pattern_placement and ArrayKeys_Ordinal. Reproduce per INTERVAL-135 with PCG(1,479001), 256 samples. Check against Verilator 5.050. Slang rejects arrays in scalar positions. No general language claim for this extension. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-137 | Resolve class member types in the selected specialization

Classes.cs and Types.cs route class-scoped type requests through ClassMemberType. Unit class_member_types_follow_specialization and ClassTypes_Width PCG(1,480001), 256 samples as INTERVAL-136. Compare Slang AST constants 14,6,16,10,1 and separate Verilator 5.050 outcome. See VSIM-M10-QUAL-297. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-138 | Canonicalize caller class arguments

Classes.cs and Types.cs use the caller for integer parameter lookup and vector layout. Check class_actuals_cache_by_value_and_vector_shape and ClassActuals_Distinct with PCG(1,481001), 256 samples per INTERVAL-137. See VSIM-M10-QUAL-298 for differential simulation. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-139 | Keep full packed record values in class specialization identity

ValueTemplate in Classes.cs uses EmitParameter to distribute packed values and fields. Types.cs routes specialized uses. Unit class_record_parameters_preserve_all_bits and ClassRecord_HighBits PCG(1,482001), 256 samples as INTERVAL-138. See VSIM-M10-QUAL-299. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-140 | Bind static members to concrete class specializations

Classes.cs ClassReceiver supplies Expressions.cs and Statements.cs. Reproduce static_member_uses_actual_class and StaticClass_Receiver per INTERVAL-139 with PCG(1,483001) and VFE_FUZZ_ITER=256. Check direct, parameterized and aliased class receivers. See VSIM-M10-QUAL-300 for end-to-end results. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-141 | Select the declaring class through nested scopes

Classes.cs ClassReceiver, static_member_resolves_qualified_owner and QualifiedClass_Static. Use PCG(1,484001), 256 trials as INTERVAL-140. Test both declaration orders against the graph and verify the independent directed result per VSIM-M10-QUAL-301. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-142 | Distinguish type template declarations from executable defaults

UhdmElaborator.cs and Classes.cs publish the executable root list after module elaboration. Check default_template_only_executable_when_reached and ClassRoots_Default PCG(1,485001), 256 samples as INTERVAL-141. See VSIM-M10-QUAL-302. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-143 | Required type actuals across specialized class bases

UhdmElaborator.Classes.cs binds required type formals and guards recursive specialization at 64 levels. Run required_class_actual_forwarded_to_concrete_base and RequiredActual_Base in Release with VFE_FUZZ_ITER=256. Pin 413 passed 255/255 units and 128/128 property methods (new PCG 1,486001). Coverlet [Vfe]* 58.52% lines and 45.83% branches, Classes.cs Impl 93.65% and 77.67%. A directed break-to-return mutation initially survived. Adding an ordinary class after the required declarations exposed the lost field at n=1 with seed 3qa0momJIup1. Slang accepted the companion forwardtype probe and Verilator 5.050 and VeloSim both printed FORWARDTYPE_OK. VeloSim QUAL-303 records the original drivers. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-144 | Vector class actuals as typed associative keys

UhdmElaborator.Classes and Types now resolve explicit actuals independently of the default in the use-site scope. MapEntries and MapPins convert literal keys for int-valued maps. Run class_vector_formal_is_the_associative_index and ClassMap_KeyShape / ClassMap_LiteralConversion. Release pin 414 passed 256/256 units and 130/130 ClassConstraintTests with VFE_FUZZ_ITER=256. New PCG streams (1,487001) and (1,487002). Replacing signed extension with zero extension failed at (9,true), seed 9Fm_4KFhlZ41. Coverlet [Vfe]* 58.51% lines, 45.87% branches. Impl lines/branches by file Classes 93.64/78.25, Types 90.94/84.49, MapEntries 97.10/73.24, MapPins 98.92/86.29 percent. See VeloSim QUAL-304 including the independent wide-key probe. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-145 | Nominal enum specialization and inherited labels

UhdmElaborator.Classes and Expressions bind the enum typespec by its graph identity. enum_class_actuals_use_nominal_identity, EnumActual_DeclarationIdentity and EnumLabel_Inherited exercise aliases, distinct labels, a malformed default and lexical collisions. Release 416 passed 257/257 units and 132/132 ClassConstraintTests with VFE_FUZZ_ITER=256, new PCG (1,488001) and (1,489001). The directed width-for-identity mutant failed at n=2, seed bwKrHBRRtRt1. Coverlet [Vfe]* 58.54% lines and 45.89% branches, Classes Impl 93.63/78.19 and Expressions Impl 85.12/72.73 percent. See QUAL-305 for packed evidence. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-146 | Enum declaration order for simple variables

UhdmElaborator.Expressions and ConstEval share EnumOrder for simple bound enum variables. Unit enum_order_is_declaration_order verifies numeric endpoints, name and malformed count. CsCheck EnumOrder_Endpoints uses PCG (1,490001). Pin 417 passed 258/258 units and 133/133 ClassConstraintTests with VFE_FUZZ_ITER=256. Swapping first and last failed with seed 5WLp3xI7nay1 at n=1. Coverlet [Vfe]* 58.57% lines and 45.95% branches. Expressions Impl 85.35/72.87 and ConstEval Impl 68.12/56.84 percent. Dynamic value navigation and constant-function frames remain separate. See VeloSim QUAL-306. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-147 | Enum methods in constant-function frames

UhdmElaborator.ConstEval carries enum declarations in the evaluation frame. Unit constant_function_enum_type_survives_chains covers sparse wrapping and malformed calls. Pin 418 passed 259/259 units and 134/134 ClassConstraintTests with VFE_FUZZ_ITER=256. FrameEnum_Wrap PCG (1,491001) caught the reversed direction mutant at (1045,false), seed cUSZ-v9YcyS1. Coverlet [Vfe]* 58.65% lines and 46.06% branches, ConstEval Impl 69.05/57.84 percent. See QUAL-307 for packed checks. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-148 | Typed runtime enum paths

UhdmElaborator.Expressions constructs typed method prefixes and shares packed field selection. Unit enum_method_chains_keep_declared_field_type includes invalid argument forms. Pin419 passed 260/260 units and 135/135 ClassConstraintTests at VFE_FUZZ_ITER=256. EnumPath_FieldIdentity PCG (1,492001) caught the zero-offset mutant at (1,false) after four shrinks, seed 4Vk_QtPSkbf1. Coverlet [Vfe]* 58.69% lines and 46.14% branches, Expressions Impl 86.04/73.44 percent. See QUAL-308 for simulation. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-149 | Integral sequence input formals and defaults

BindFormalType in UhdmElaborator.Modules keeps the sequence axis separate from the packed element. Unit sequence_input_keeps_default_cardinality exercises an empty dynamic value, a singleton queue and malformed axes. Pin420 passed 261/261 units and 136/136 ClassConstraintTests at VFE_FUZZ_ITER=256. SequenceFormal_Shape PCG (1,493001) killed the scalar folding mutant at (1,1), seed 18bgSOhtNTC1. Coverlet [Vfe]* 58.71% lines and 46.16% branches, Modules Impl 83.46/76.77 percent. See QUAL-309. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-150 | Enum labels and assignment patterns

UhdmElaborator.Expressions attaches each literal's nominal type. Unit literal_format_keeps_enum_declaration includes an equal-valued ordinary number. Pin421 passed 262/262 units and 137/137 ClassConstraintTests at VFE_FUZZ_ITER=256. EnumLiteral_Domain PCG (1,494001) rejected the integer-for-enum mutant at n=0 after five shrinks, seed 1oIyMQuL0VK1. Coverlet [Vfe]* 58.72% lines and 46.16% branches, Expressions Impl 86.06/73.40 percent. See QUAL-310. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-153 | Modport aliases for scalar paths

UhdmElaborator.Types uses a visible port name on the consumer and the concrete path or forwarded name on the high connection. Unit modport_alias_keeps_storage_path rejects computed expressions and input writes. Pin423 passed 263/263 units and 138/138 ClassConstraintTests with VFE_FUZZ_ITER=256. ModportAlias_Forward PCG (1,496001) caught replacing the forwarded name with the storage path, seed f5dIGCERRFs1, n=18 after seven shrinks. Coverlet [Vfe]* 58.78% lines and 46.19% branches, Types Impl 90.80/83.85 percent. See QUAL-313. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-154 | Connect each arrayed interface instance to its actuals

UhdmElaborator.Modules.cs shares ConnectInstancePorts across scalar and array paths. Pin 424, Windows .NET 11.0.101 Release. Vfe.Tests 264/264 including array_instance_connections_share_scalar_rules and its invalid width. Coverlet 10.1.0 [Vfe]* 58.82% lines and 46.24% branches, Modules.cs Impl 83.28% and 76.82%. ClassConstraintTests 139/139 at VFE_FUZZ_ITER=256. InterfaceLanes_DeclarationOrder uses PCG(1,498001), 1..9 bits per port and 2..6 elements. Deliberately reversing the lane formula failed this property, shrunk to (1,2,false,false) seed 9oUkD53Rfw91, expected index 5, received 4. Targeted mutation only. See VSIM-M10-QUAL-314 for native checks and commands from QUAL-270. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-155 | Keep separate module array scopes and connect unpacked words

Pin425 Windows .NET 11.0.101 Release. UhdmElaborator.Modules.cs, ConstEval.cs and ScopeContext. Vfe.Tests 265/265 including module_instances_are_distinct_and_indexed and wrong-depth rejection. Coverlet 10.1.0 [Vfe]* 58.84/46.27% lines/branches, Impl in Modules 83.26/76.96% and ConstEval 69.11/57.90%. ClassConstraintTests 140/140 with VFE_FUZZ_ITER=256. ModuleLanes_KeepArrayDirection seed PCG(1,499001). Forcing positive stride failed after shrinking to (2,1,true,true), replay 4F4PL2LELK41, expected 6 and got 8. Targeted mutation only. See VSIM-M10-QUAL-315 and QUAL-270 for integration and reproduction. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-156 | Distribute aligned part-selects and concatenated output ports

Pin426, Windows .NET 11.0.101 Release. UhdmElaborator.Modules.cs BindSelectedLane and PackedPortRange. Vfe.Tests 266/266 with array_connection_rejects_bad_slices. Coverlet 10.1.0 [Vfe]* lines/branches 58.91/46.31%, Modules Impl 84.27/76.30%. ClassConstraintTests 141/141 with VFE_FUZZ_ITER=256. PackedPortSlices_MirrorEquivalent PCG(1,500001) failed the deliberate -: lower endpoint off-by-one, minimized (1,2,false,false), replay biP6nAje02D1, expected 4 received 3. Single targeted mutation. See VSIM-M10-QUAL-316 and QUAL-270 for native checks and reproduction. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-157 | Evaluate unpacked array parameter slices in declaration order

Pin427, Windows .NET 11.0.101 Release. UhdmElaborator.ArrayActuals.cs CopyArraySlice and ConstEval.cs use declaration order separately from the numeric pattern splice extension. Vfe.Tests 267/267 including seven invalid bounds in parameter_slice_cannot_default_on_bad_bounds. Coverlet 10.1.0 [Vfe]* lines/branches 58.91/46.33%, Impl ArrayActuals 75.00/62.96%, ConstEval 69.19/57.92%. ClassConstraintTests 142/142 with VFE_FUZZ_ITER=256. ConstArraySlice_KeepDeclarationOrder PCG(1,501001) detected reversed endpoint choice, minimized (3,1,false,true) replay 4re2h1y0qHA1. Targeted mutation only. See VSIM-M10-QUAL-317 for reference disagreement and QUAL-270 commands. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-158 | Preserve packed word boundaries under unpacked braces

Pin430 Windows .NET 11.0.101 Release. UhdmElaborator.Modules.cs BindFixedInitializer and Statements.cs LowerExprAsStmt. Vfe.Tests 268/268 with unsized, unresolved and X/Z rejection inside literal concatenations. Coverlet 10.1.0 [Vfe]* lines/branches 58.94/46.36%, Impl Modules 84.35/76.34%, Statements 82.40/66.73%. ClassConstraintTests 144/144 at VFE_FUZZ_ITER=256. PackedInitializer_PreservesWords PCG(1,502001) detected reversed concatenation on intermediate pin428, replay 8fztVhq7B6k1, minimized (3,4,2,24). ArrayAssignments_KeepPackedBoundaries PCG(1,504001) detected bypassed fixed-array handling on pin430, replay cIuil4afF8Q1, minimized to a singleton. Two targeted mutations. See VSIM-M10-QUAL-318 and QUAL-270 for native evidence. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-160 | Bind generated memory banks before lowering their consumers

Pin433 Windows .NET 11.0.101 Release. UhdmElaborator.Modules.cs, ConstEval.cs, Expressions.cs and ScopeContext.ArrayChild. Vfe.Tests 270/270 with a forward declaration and two independent anonymous wrappers. Coverlet 10.1.0 [Vfe]* line/branch 58.98/46.36%, Impl Modules 85.33/76.23%, ConstEval 69.21/58.01%, Expressions 86.11/73.44%. ClassConstraintTests 145/145 with VFE_FUZZ_ITER=256. GeneratedBanks_IndexIdentity PCG(1,506001) detected storing iterations under the common name, shrunk to (2,false), replay 3NtmatVzh0q1. Targeted mutation only. See VSIM-M10-QUAL-320 and QUAL-270 for reproduction. The short wrapper path is an explicit Verilator compatibility extension. Slang rejects that spelling in the upstream source. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-163 | Scoped integral class specializations and factory returns

Pin436 (.NET 11.0.101 Release, Vfe.dll SHA256 874259c8e8ef8948468043bf0bae9d8eb8319ec23931d8ff35abc064e2593df5) passed 271/271 units after value_class_identity_in_lexical_scope failed on 970d5bd9. Coverlet 10.1.0 measured [Vfe]* lines/branches 59.01/46.39%, Classes.cs Impl 93.67/78.01%, Types.cs Impl 90.78/83.96%. All 146 ClassConstraintTests passed with VFE_FUZZ_ITER=256. ScopedValueClass_TruncatesBeforeInterning PCG(1,510001) killed an isolated removal of formal conversion, reduced to (7,18) at seed 19Ime3X-PhD1. Includes unknown-bit, missing, bad name, extra argument and unsupported expression negatives. No full Stryker sweep.

The new csharp_factory.sv failed on pin433. Slang 12.2.0+1130e4d42 accepted it, Verilator 5.050 and the C# graph through build412 both printed SCOPED_FACTORY_OK. ASan/UBSan clean with Vt.h lines/branches 56.17/32.00%. Packed factory, enumdraw and genbank passed together. Focused cs436factory passed 42/43, retaining all 39 K simulations with parameterized class declarations in their same-name .v sources and adding the three t_uvm_return_type variants. t_class_nested_link reaches the native reader and fails on the compilation-unit calls variable. No full inventory credit. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-164 | Resolve dependent class constants through concrete owners

Pin437 (.NET 11.0.101 Release, Vfe.dll SHA256 6b867a2e591c7ad4d5cf8270978556992fc7b32fb227055b887b2d98e7bf9fe7) passed 272/272 units. typed_class_constant_owners failed on 10cc9b05. Missing members, unbound actuals and extra getter arguments now fail closed. The earlier arithmetic negative now uses an unknown operand because literal addition is supported. Coverlet 10.1.0 [Vfe]* lines/branches 59.04/46.47%, Impl in Classes.cs 93.30/78.09%, ConstEval.cs 69.29/58.16%, Modules.cs 85.35/76.23% and UhdmElaborator.cs 88.36/76.41%. 147/147 ClassConstraintTests passed at VFE_FUZZ_ITER=256. ClassConstants_SpecializedSum PCG(1,511001) caught isolated substitution of zero for an owned constant. CsCheck reduced it to (20,5), seed a8zfXLiHeHj1. No full Stryker sweep.

csharp_classconst.sv failed elaboration with pin436. Slang 12.2.0+1130e4d42 accepted it and Verilator 5.050 printed CLASS_CONSTANTS_OK. Pin437 and build412 matched under ASan/UBSan with Vt.h lines/branches 18.92/23.08%. Packed classconst, factory and enumdraw passed. Focused cs437classconst accepted all 16 simulations with original test contracts. t_class_lparam_chain and t_class_localparam_dotref gained seven and fifteen executed checks respectively. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-165 | Forward class layouts and render the dynamic integral object

Pin439 (.NET SDK 11.0.101 Release, Vfe.dll SHA256 28916f77c0c7e1d9f21b5dce9e4d91bc3abe2593c81ff70071d977006aec01a7) passed 274/274 units and 148/148 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* lines/branches 59.06/46.51%, Classes.cs Impl 92.88/77.68%, Types.cs Impl 90.80/84.03%. ClassForwarding_LateLocal PCG(1,512001) caught removal of local parameter ordering, reduced to width 2 with seed 4USXNFtV6nd1. The unit cases class_forwarding_uses_applied_base and package_class_actuals_see_caller include malformed, unknown and cyclic uses. No full Stryker campaign.

csharp_classforward.sv failed on pin437. Verilator 5.050 printed CLASS_FORWARD_OK while Slang 12.2.0+1130e4d42 rejected use of LAST before its declaration. Later class-local binding is an explicit Verilator compatibility decision. Independent csharp_classpattern.sv passed Slang and Verilator but failed the null check with reader build412. With pin439 the old reader reached simulation and failed the original %p checks on all three t_class_param_mod, pkg and extends drivers. The instrumented reader with virtual integral display passed those three in cs439fmtprobe. These preliminary probes carry no inventory credit. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-166 | Bind multiple class type ports in declaration order

Pin440 (.NET 11.0.101 Release Vfe.dll SHA256 f6960bc7aa2b834dd7651fd0c0a0d47ae17c233f323bdbf15b18b1898ab7b6a3) passed 275/275 units and 149/149 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* lines/branches 59.13/46.59%, Classes.cs Impl 92.90/78.02%. class_type_pairs_are_ordered checks defaults, identity and malformed arguments. TypePair_Layout PCG(1,514001) detected reversing named argument slots, reduced to (1,1), seed 42B8rpp9LJi1. No full Stryker campaign.

Pin439 rejected the two-port Pair declaration. Slang 12.2.0+1130e4d42 accepted both spellings. Verilator 5.050 rejected assignment from a derived object to an equivalent named-formal base handle with reversed argument spelling. It accepted positional assignment and reversed named dispatch in the committed csharp_classpair.sv, printing CLASS_PAIR_OK. Both spellings remain covered for graph identity. Build415 and pin440 passed ASan/UBSan with generated Vt.h lines/branches 53.19/32.14%. The packed group passed classpair, classforward, classpattern, classconst and factory. Original drivers in cs440typepairs accepted 22/24, including seven new simulations beyond the previous focused groups. Two still failed at elaboration on inherited static lookup and bases supplied by type parameters. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-167 | Resolve bases supplied by a formal class type and inherited static slots

Pin441 (.NET 11.0.101 Release, Vfe.dll SHA256 0bc80279e5ec5c1822a4235adff6c8b5f93a78bf4d9129de65bdfae8b7e813fd) passed 276/276 units. Coverlet 10.1.0 [Vfe]* lines/branches 59.14/46.63%, Classes.cs Impl 92.93/78.47%. formal_base_precedes_lexical_name checks shadowing, the original static slot and invalid integral bases. Passed all 150 ClassConstraintTests with VFE_FUZZ_ITER=256. FormalBase_InheritedStorage PCG(1,515001) killed disabling ancestor traversal. CsCheck reduced to depth 1 at seed 78SLS_ClIWg1. No full Stryker campaign.

csharp_formalbase.sv failed on pin440. Slang 12.2.0+1130e4d42 accepted it. Verilator 5.050 and pin441/build415 printed FORMAL_BASE_OK. ASan/UBSan passed with Vt.h lines/branches 57.67/32.00%. Packed formalbase, classpair, classforward, classpattern, classconst and factory passed together. Both original drivers t_class_param_type and t_class_param_extends3 failed elaboration on pin440 and passed on pin441. The latter does not call the add method that contains its stop, so it cannot independently establish runtime correctness there. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-168 | Ordered type and integral class formals

UhdmElaborator.Classes.cs replaces the special two-port path with typed binding in declaration order. Explicit actuals see caller scope and omitted ones see earlier converted parameters. The mask bound check is specific to direct integer property and method dimensions. The existing single-value path now accepts signed literals and simple integral casts. Windows .NET 11.0.101 Release pin443 passed 277/277 Vfe.Tests including mixed_class_formals_converted_in_declaration_order and 151/151 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.15% lines and 46.65% branches, Classes.cs Impl 93.09% and 79.08%. MixedFormals_ConvertedIdentity PCG(1,517001) killed a forced unsigned forwarding mutation at 128, replay c6Z6zsBH8P_1. Includes six malformed bindings. The packed mixed probe failed before with VFE_UNSUPPORTED_CLASS_TEMPLATE and now emits MIXED_OK. See VSIM-M10-QUAL-328 for the independent reference disagreement and original driver results. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-169 | Declaration scope for associative aliases and integral class defaults

Pin443 rejected the two VeloSim probes. Pin444 accepted integral defaults but failed the int Key[2] negative because unit typedefs discarded dimensions. Pin445 routes both the unit and package passes to ResolveAlias, reusing module semantics. UhdmElaborator.Classes.cs compares the same canonical integral descriptors for defaults and overrides. Windows .NET 11.0.101 Release passed 278/278 Vfe.Tests including typedef_key_default_scope_and_identity, and 152/152 ClassConstraintTests at VFE_FUZZ_ITER=256. MapKey_AliasWidth PCG(1,518001) killed forced equal-key identity at n=0, replay 5erfUN_di0Q1. Coverlet 10.1.0 [Vfe]* 59.15% lines and 46.66% branches. Impl in UhdmElaborator.cs 88.10/75.96%, Types.cs 90.67/83.90%, Classes.cs 93.18/79.20%. See VSIM-M10-QUAL-329 for both sanitized simulations and driver scope. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-170 | Reachable class applications through helper typedefs

UhdmElaborator.Classes.cs adds instantiated class applications to the existing conditional publication set. Windows .NET 11.0.101 Release pin446 passed 279/279 Vfe.Tests including only_referenced_template_helpers_are_published and 153/153 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.15% lines and 46.67% branches, Classes.cs Impl 93.18/79.25%. TemplateReach_StaticCall PCG(1,520001) killed the inverted specialization guard at n=2, replay 37f8mqlAFhL1. The graph retained Leaf#(1) under mutation. See VSIM-M10-QUAL-330 for both packed outcomes and t_class_param_typedef. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-171 | Qualified class application with independent actual scope

UhdmElaborator.Classes.cs and Types.cs carry a resolved package declaration independently of the caller through the same recursion guard as unqualified applications. Windows .NET 11.0.101 Release pin447 passed 280/280 Vfe.Tests including package_class_vector_uses_caller_and_lexical_defaults and 154/154 ClassConstraintTests at VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.15% lines and 46.67% branches, Classes.cs Impl 93.19/79.29%, Types.cs Impl 90.67/83.90%. PackageClass_FormalWidths PCG(1,521001) killed removal of the resolved definition at n=2, replay fjayeDSmcNn1. See VSIM-M10-QUAL-331 for C# packed and original driver results. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-172 | Pure method contracts on virtual classes

C# UhdmElaborator.Classes.cs reuses the signature binder. Class attributes named vfe.pure_method.1 identify the declaring class's pure method by name. Use the VeloSim reader implementing VSIM-M10-QUAL-332 or later with these graphs. Older readers can emit bodies for declarations. Windows .NET 11.0.101 Release pin448 passed 281/281 Vfe.Tests including abstract_method_prototype_retains_class_actual, and 155/155 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.17% lines and 46.71% branches, Classes.cs Impl 93.48/79.77%. PurePrototype_ArgumentWidth PCG(1,522001) killed removal of the marker via rename at width 1, replay 8l-0f0FFgj_1. Negative inputs include concrete and duplicate prototypes. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-173 | Qualified nested bases and lexical class types

UhdmElaborator.Classes.cs resolves qualified base types through ClassMemberType and follows the base chain for member imports. Windows .NET 11.0.101 Release pin449 passed 282/282 Vfe.Tests including qualified_inner_base_and_lexical_type and 156/156 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.19% lines and 46.75% branches, Classes.cs Impl 93.56/79.72%. NestedBase_DeclaringScope PCG(1,523001) caught replacing qualified selection by short-name lookup at n=2, replay 72IbX1goLW81. See VSIM-M10-QUAL-333 for reference and packed execution. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-174 | Applied bases under an enclosing class

UhdmElaborator.Classes.cs separates the nested declaration's storage index from its enclosing lexical environment. Qualified and applied bases share member projection over actual inheritance edges. Windows .NET 11.0.101 Release pin450 passed 283/283 Vfe.Tests including inner_applied_base_preserves_outer_formals and 157/157 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.20% lines and 46.77% branches, Classes.cs Impl 93.96/80.22%. NestedBase_OuterWidth PCG(1,524001) killed replacement of the nested lexical scope by the compilation unit at width 2, replay 08ZVt6I4lyK1. See VSIM-M10-QUAL-334 for packed and driver results. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-175 | Whole constant array drivers

Pin451 .NET 11.0.101 Release. UhdmElaborator.FixedPatterns.cs emits constant cell drivers through FixedCell. ConstEval checks positional cardinality before publishing integral parameter arrays. Modules dispatches after implicit net resolution. Scope includes the unit SourceManager. See constant_array_drives_follow_destination_order for packed graph, shadow and four invalid cases. 284 unit tests and 158 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* unit coverage 59.26% lines and 46.87% branches. Impl FixedPatterns 73.91/49.68, ConstEval 69.58/58.47, Modules 85.36/76.25 percent. ConstantDrive_Position PCG(1,525001) killed the isolated reversed Elems[^(i+1)] mutation. Seed faXo4aYynBg1 shrank to 0, expected 51 got 7. Use prior pin recipe with pin451. Targeted mutation only. Limit 4096 destinations, 32-bit indices, elements at most 64 bits. See VSIM-M10-QUAL-335. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-176 | Forward class method binding

Pin452 .NET 11.0.101 Release. UhdmElaborator.Classes.cs now declares each class group before draining pending bodies. The unit and later groups share BindClassBodies. The detached list supports nested package discovery. See forward_static_method_keeps_package_identity, including a task-as-function rejection. All 285 units and 159 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* unit coverage 59.27% lines and 46.88% branches, Classes Impl 94.00/80.31 percent. ForwardStatic_Target PCG(1,526001) killed the isolated ownsBatch=false mutation. Seed 9gwmeEngVFQ1 shrank to 0, actual Function edge null. Reuse previous commands with pin452. Targeted mutation only. See VSIM-M10-QUAL-336. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-178 | Inherited class type lookup

Pin455 .NET 11.0.101 Release. UhdmElaborator.Classes.cs MemberAlias follows actual Extends edges. Demand local classes once, ahead of module data that need a type. qualified_inherited_type_does_not_escape_to_lexical_scope covers shadowing, lexical isolation and a missing intermediate name. 286 units and 160 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.29% lines, 46.92% branches, Classes Impl 94.06/80.48 percent. On preliminary pin454, InheritedType_Width PCG(1,528001) killed the mutation stopping lookup after the original owner. Seed 85n7ktciWCX1 shrank to width 2, actual 1. That prompted an additional negative case. B::Missing::word_t emitted scalar storage on pin454. Pin455 returns VFE_CLASS_TYPE at line 1 without a graph. See VSIM-M10-QUAL-338. Targeted mutation only. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-179 | Out-of-block integral class methods

Pin456 .NET 11.0.101 Release. UhdmElaborator.cs collects complete owner paths. Classes.cs checks integral signatures and reuses ElaborateFunctionBody. external_methods_validate_signatures_and_owners includes five invalid definitions. 287 units and 161 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* line and branch 59.31/46.95 percent, Classes Impl 94.14/80.20. ExternalMethod_PortWidth PCG(1,530001) killed removal of the formal syntax comparison. Seed 4Nsvz1SUQiT1 shrank to width 3. Targeted mutation only. Multiple nested :: owner definitions are a Verilator compatibility extension and fail Slang 12.2.0. See VSIM-M10-QUAL-339. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-180 | External constructor and result specialization

Pin458 .NET 11.0.101 Release. UhdmElaborator.cs retains external definitions. Classes.cs validates type owner and constructor form. Modules.cs resolves the declared signature in the receiver environment. external_constructor_binds_each_specialization uses separate definition and declaration sources and tests wrong owner and return type. 288 units and 162 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* line and branch 59.34/47.01 percent, Classes Impl 94.20/80.23, Modules Impl 85.38/76.27. ExternalType_ReturnWidth PCG(1,531001) detected replacing the declared prototype with the implementation prototype. Seed 08rqsbeIh0l1 shrank to width 2, actual 32. Targeted mutation only. See VSIM-M10-QUAL-340. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-182 | Unsigned class keys and external factories

Pin460 .NET SDK 11.0.101 Release. UhdmElaborator.Classes.cs resolves word arguments, canonicalizes signs and checks the enclosing type application before binding the declaration. Pin459 exposed the prior unsupported unsigned alias expectation. Replaced that boundary and explicit unsigned/base boundaries with positive packed identity and traversal checks plus unsupported array alias and shortint controls. external_factory_return_preserves_word_sign, unsigned_typedef_default_and_explicit_map_key, 290/290 units and 163/163 ClassConstraintTests with VFE_FUZZ_ITER=256 passed. Coverlet 10.1.0 [Vfe]* 59.36% lines, 47.04% branches, Classes Impl 94.12/80.32 percent. Factory_ReturnIdentity PCG(1,533001) killed removal of the owner comparison, seed 7GRBm17m52r1 minimized to width 2 with Other::T accepted. Targeted mutation only. See VSIM-M10-QUAL-342 for runtime and reference results. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-183 | Compilation-unit package types in modules

Pin461 .NET 11.0.101 Release, unit_imports_follow_source_order_and_visibility, 291/291 units and 164/164 ClassConstraintTests passed at VFE_FUZZ_ITER=256. UhdmElaborator.cs captures per-module import prefixes, Modules.cs links a lexical parent, Types.cs filters direct declarations, Classes.cs accepts scoped actuals. Coverlet 10.1.0 [Vfe]* 59.38/47.09 percent line/branch, Types Impl 90.26/83.33, Classes Impl 94.07/80.31, Modules Impl 85.38/76.27. UnitImport_Shadow PCG(1,535001) detected broken lookup (seed 4ASBTMy3TBn1, width 2). Negating the direct-name match survived the first mixed-package property. Splitting the key into a single-declaration package and testing private re-export killed that mutant (seed 3QAk5kgismV1, width 2). Reran all 164 properties after strengthening. Targeted mutations only. See VSIM-M10-QUAL-343. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-184 | Package bases and external methods

Pin462 .NET SDK 11.0.101 Release. UhdmElaborator.Types.cs registers package methods before class specialization. Classes.cs selects the qualified base, binds external definitions and preserves the declaring package. UhdmElaborator.cs checks for orphan definitions after module elaboration. 292/292 units including package_external_is_owned_and_checked and 165/165 ClassConstraintTests passed, VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.40/47.13 percent line/branch, Classes Impl 94.10/80.41, Types Impl 90.54/83.99. PackageMethod_Orphan PCG(1,536001) detected disabling the orphan check, seed 0003i3g7tkT1 shrank to width 2. Targeted mutation only. See VSIM-M10-QUAL-344. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-185 | Typed allocation and extends inputs

Pin463 .NET 11.0.101 Release. Classes.cs retains Extends.Arguments separately from Expressions.cs MethodFuncCall.Tf_call_args and Prefix.Actual_group. 293/293 units including typed_allocation_selects_derived_constructor and 166/166 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.42/47.18 percent line/branch, Classes Impl 94.12/80.45, Expressions Impl 86.30/73.79. Constructor_Edges PCG(1,537001) detected dropping the edge argument, seed 9puwVDKwa_y1 shrank to 11 with allocator value 12. Targeted mutation only. See VSIM-M10-QUAL-345. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-186 | External constructor defaults and real type arguments

Pin464 .NET 11.0.101 Release. Classes.cs registers real formals, distinguishes RealTypespec from int and checks constructor literals before resolving the in-class signature. 294/294 units including external_constructor_defaults_come_from_prototype and 167/167 ClassConstraintTests passed, VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.43/47.20 percent line/branch, Classes Impl 94.16/80.33. ExternalDefault_Literal PCG(1,538001) killed replacing exact default equality with a nonempty check, seed 6PDq-fv8EIQ1 shrank to defaults 1 and 2. Targeted mutation only. See VSIM-M10-QUAL-346. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-188 | Mixed declaration axes in procedural foreach

Pin466 .NET SDK 11.0.101 Release. UhdmElaborator.Statements.cs binds declared ranges before filtering empty iterator slots. Pin465 rejected all-omitted lists, corrected after checking t_foreach_noivar and independent tools. 295/295 units including foreach_skips_positions_without_flattening_packed_axes and 168/168 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* line/branch 59.47/47.23 percent, Statements Impl 82.54/67.47. Foreach_DeclaredPosition PCG(1,539001) detected always taking packed dimension 0, seed elpav1rmRPQ1 shrank to 3. Targeted mutation only. See VSIM-M10-QUAL-348. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-190 | Declared axes of nested packed members

Pin467 .NET 11.0.101 Release. UhdmElaborator.Types.cs records packed dimensions by member identity. Statements.cs resolves simple fixed selectors and member chains before axis lowering. 296/296 units including foreach_nested_record_preserves_member_axes and 169/169 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* line/branch 59.50/47.29 percent, Statements Impl 83.26/68.33, Types Impl 90.57/84.12. Foreach_MemberDirection PCG(1,541001) caught swapped bounds at seed 1wT2WsYt64F1 minimized to 3. Targeted mutation only. See VSIM-M10-QUAL-350. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-191 | Whole-loop foreach break and string iteration

Pin468 .NET 11.0.101 Release. UhdmElaborator.Statements.cs creates one resettable exit flag only on a break targeting a multi-axis loop. Scalar string bounds use len(). 297/297 units including foreach_break_targets_entire_loop and 170/170 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.55/47.33 percent line/branch, Statements Impl 84.61/68.76. Foreach_BreakRank PCG(1,542001) caught removing the reset, seed 2RjBoY7Es1K1 minimized to rank 2. Targeted mutation only. See VSIM-M10-QUAL-351. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-192 | Fixed axes in constant functions

Pin469 .NET 11.0.101 Release. UhdmElaborator.ConstEval.cs and Modules.cs. 298/298 units including constant_foreach_folds_bounds_and_restores_shadow and 171/171 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* lines/branches 59.59/47.38 percent, ConstEval Impl 70.25/58.79, Modules Impl 85.43/76.36. Foreach_ConstSum PCG(1,543001) caught stopping at the first coordinate, seed 6QcC7Z1bfdx1 minimized to 2, observed 3 instead of 12. Targeted mutation only. See VSIM-M10-QUAL-352. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-193 | Local string bounds and elaboration observations

Pin470 .NET 11.0.101 Release. UhdmElaborator.ConstEval.cs, UhdmGraph.cs and CLI Program.cs. 299/299 units including constant_foreach_reports_elaboration_displays_once and 172/172 ClassConstraintTests passed, VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* lines/branches 59.62/47.43 percent, ConstEval Impl 70.56/59.31, UhdmDatabase 75.17/61.96. Isolated CLI copy, coverlet.console.dll vfe-cs.dll --target dotnet --targetargs 'vfe-cs.dll --no-skip-identical --uhdm graph.uhdm csharp_consttext.sv' --include-test-assembly --format cobertura --include '[vfe-cs]*' gave vfe-cs 36.91/26.51. The first attempt excluded the CLI. Foreach_ConstText PCG(1,544001) caught including the one-past-end index, seed 3ArIjcYro3u1 shrank to one byte. Targeted mutation only. See VSIM-M10-QUAL-353. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-194 | Constant record patterns and selected member iteration

Pin471 .NET 11.0.101 Release. UhdmElaborator.ConstEval.cs and Statements.cs. 300/300 units including constant_foreach_nested_record_order and 173/173 ClassConstraintTests passed, VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* line/branch 59.69/47.53 percent, ConstEval Impl 71.91/60.15, Statements Impl 84.65/69.86. Foreach_ConstRecord PCG(1,545001) detected reversed lanes at seed ckADLZX6gEs1 minimized to 1, observed 1 instead of 256. Targeted mutation only. See VSIM-M10-QUAL-354. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-195 | Fixed class record matrices and explicit receivers

Pin472 .NET 11.0.101 Release. UhdmElaborator.Types.cs, Classes.cs, Columns.cs and Statements.cs. 301/301 units including explicit_this_matrix_bypasses_local and 174/174 ClassConstraintTests passed, VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* lines/branches 59.71/47.60 percent, Types Impl 90.48/84.07, Classes 94.12/80.30, Columns 97.29/76.74, Statements 84.80/70.00. Foreach_ClassMatrix PCG(1,546001) detected retaining the selected dimension, seed eSJZnaEjsjl1 shrank to 3. Targeted mutation only. See VSIM-M10-QUAL-355. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-197 | Unsigned associative record row traversal

Pin474 .NET 11.0.101 Release. UhdmElaborator.SparseRows.cs with Types, Modules, Columns, Expressions and Associative. 302/302 units including sparse_record_binds_nested_cursor with negative checks and 175/175 ClassConstraintTests passed, VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* line/branch 59.81/47.70 percent. Impl SparseRows 100/74.44, Types 90.53/83.74, Modules 85.37/76.42, Columns 97.29/76.73, Expressions 86.35/74.06, Associative 97.41/84.11. Foreach_SparseWords PCG(1,547001) caught reversed key order with seed cflS742nkj_1 shrunk to 9, observed 0 instead of 9. Targeted mutation only. Pin473 passed the initial case. Pin474 also checks incomplete or effectful access. See VSIM-M10-QUAL-357. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-198 | Named string results and constant formatting

Pin475 .NET 11.0.101 Release. UhdmElaborator.ConstEval.cs uses invariant decimal conversion, matching the existing C++ constant formatter subset, and Modules.cs guards direct calls. 303/303 units including constant_string_result_is_published_only_on_success and 176/176 ClassConstraintTests passed, VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* line/branch 59.85/47.79 percent, ConstEval Impl 72.37/60.82 and Modules Impl 85.26/76.41. ConstString_Signed PCG(1,549001) detected swapped decimal signedness at seed 0dtbTMyQE671 shrunk to -516. Targeted mutation only. See VSIM-M10-QUAL-358. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-199 | Independent sparse record member traversal

UhdmElaborator.SparseRows.cs, sparse_seek_checks_zero_then_successor and Foreach_SparseSeek. Pin475 rejected independent member loops. Release SDK 11.0.101 pin476 Vfe.dll 1f28fa4dc5b397bc91d3311686aeb52383620d1429ff5e24b07a562ef1080b73. 304 unit tests passed. Coverlet 10.1.0 [Vfe]* 59.86% lines / 47.81% branches, SparseRows.cs 100% / 76.85%. 177 ClassConstraintTests passed at VFE_FUZZ_ITER=256. Replaced a Where filter with the xUnit predicate overload after an analyzer warning. Rebuild retried a testhost DLL copy. CsCheck PCG(1,550001) caught a targeted seek from one instead of zero, seed ez079crQI2X1 minimized to 31. No full mutation campaign. C# packed and sanitizers printed SPARSE_SEEK_OK. Slang 12.2.0 accepted. Verilator 5.050 passed ordering then counted 12 instead of 8 after sparse reads. See IEEE 1800-2017 7.8.6 and 7.8.7. Native missing-entry warning still absent. The 17 selected original drivers all passed under C# two-state. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-200 | Literal conversion for fixed unpacked bytes

UhdmElaborator.Modules.cs ByteLiteral and Statements.cs reuse assignment patterns. IEEE 1800-2017 5.9 [string literal rules](https://fpga.mit.edu/6205/_static/F25/documentation/1800-2017.pdf#page=78). Pin476 failed csharp_byteliteral line 10. Pin477 Vfe.dll 2e38ed03bc28be46f5495df95ed90bb7e7c4a6671b25e1b7380b2cad31b9ed95 with build422 passed declaration order but stopped at 16 due to sign-extension of unsigned 255. Instrumented reader correction passed both csharp_byteliteral and csharp_atomsign under ASan and UBSan. Verilator 5.050 failed the first at 10 and passed the second. Slang 12.2.0 accepted both, with separate localparam AST confirming 65 66 67 0 and 87 88 for the destination sizes. SDK 11.0.101 Release 305 unit tests passed including byte_array_literal_uses_declaration_order, negative rank and bound. Coverlet 10.1.0 [Vfe]* lines 59.89% branches 47.85%. Modules 85.45/76.57%, Statements 84.84/70.34%. 178 ClassConstraintTests passed at VFE_FUZZ_ITER=256. UnpackedByte_Literal PCG(1,551001) caught space padding mutation seed 2ILi_uivUDA1 shrunk to length 11. No full mutation campaign. t_string simulated and passed on build422. t_string_byte expects incompatible leading zero, keep failing. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-202 | Separate literal and dynamic text widths

UhdmElaborator.ConstEval.cs, Expressions.cs, Modules.cs, Statements.cs and ScopeContext. quoted_parameter_width_depends_on_destination and DynamicText_Width. SDK 11.0.101 Release pin480 7b79e0646f5d62184c98bedc1d527a5c5ef9a53f97f57dc8d01beb1caf0d69dd. 306 unit tests and 179 ClassConstraintTests passed at VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 59.92% lines / 47.87% branches. Pin479 property mutation replacing NUL by ? caught with PCG(1,553001), seed 0nwQJmlQbNi1 shrunk to length 0. No Stryker sweep. The initial csharp_textwidth case failed on pin477 at 10. Expanded version failed at 11 on pin479 before sharing the equality rule. Slang 12.2.0 accepted. Verilator 5.050 and pin480 C# with ASan/UBSan printed TEXT_WIDTH_OK. t_string_size now finishes but still fails its output golden. No credit. Typedefs, package scope, wide Unicode text and arbitrary dynamic string expressions remain unqualified. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-204 | Packed byte fields and dynamic string formatting

Pin481 Release SDK 11.0.101 Vfe.dll 698b7b50049e56a3b432ee1a93284c5969262029d7a227cd631ca68a5f3eea8c. UhdmElaborator.Expressions.cs, text_parameter_formatting_keeps_dynamic_identity, TextConstant_Domain. Passed 307 unit tests and 180 ClassConstraintTests with VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* lines/branches 59.92%/47.88%, Expressions 86.37%/74.08%. Targeted inverse type test caught via CsCheck PCG(1,555001), seed dqkx7Zsg74k1 reduced to zero characters. No full Stryker sweep. Slang 12.2.0 accepted csharp_fmtzero.sv. Verilator 5.050 and instrumented native C# consumer produced identical twelve-line outputs including embedded NUL and runtime zero. Pin480 printed AB without spacing and discarded leading zero bytes. See VSIM-M10-QUAL-364. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-205 | Sparse associative owner and cell queries

SDK 11.0.101 Release pin483. Pin481 rejected csharp_sparsequery.sv. Probe round-trip, five malformed or unsupported variants and CsCheck complementary selector pairs PCG(1,556001) passed with 308 units and 181 ClassConstraintTests at VFE_FUZZ_ITER=256 per preceding procedure. Coverlet 10.1.0 [Vfe]* 59.95/47.92 percent lines/branches, SparseRows 100/77.01, Expressions 86.38/74.14. Reversing domains failed SparseQuery_WordOrder with seed 6VMcsIT4koo1 reduced to 10. Targeted mutation only. vfe.sparse_rows.1 distinguishes the 32,32 split from plain longint storage and vfe.sparse.1 operations identify axis and query. One member, no independent empty owner creation or deletion. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-206 | Sparse associative cursors and missing values

Windows SDK 11.0.101 Release pin484. Pin483 rejected the navigation probe. Vfe.Tests 309 passed including eight invalid or unsupported forms. VFE_FUZZ_ITER=256 passed 182 ClassConstraintTests. CsCheck PCG(1,558001) detected dispatching all navigation to first, seed 0vOE_yMR1-O1 reduced to 499. Targeted mutation only. Coverlet 10.1.0 [Vfe]* 59.96/47.96 percent lines/branches, SparseRows 100/79.72. A cursor occupies the final argument with Actual_group bound to the original declaration, after any owner selector. Signed and narrow cursor adaptation remains open. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-207 | Nominal enum selections and full-width label values

SDK 11.0.101 Release pin486. The prior label path truncated W96B to 1 and emitted unresolved bit selections. Pin485 preserved nominal map and conditional types. Pin486 also retains ConstBits through enum construction and class/package lookups with a scalar view for older consumers. 311 units including mixed domain and malformed input and 184 ClassConstraintTests passed at VFE_FUZZ_ITER=256. Coverlet 10.1.0 [Vfe]* 60.00/48.03% lines/branches, Expressions 86.54/74.58, Types 90.60/83.83, ConstEval 72.56/60.87 and Classes 94.12/80.30. CsCheck PCG(1,559001) on pin485 killed equating distinct enum declarations (bgt9HZE1RI11 shrank to 57). PCG(1,560001) on pin486 killed truncating high limbs (f4IYpOao6DC1 shrank to 746). Targeted mutations only. Constant label selections cover canonical descending zero-based ranges, with no general claim on enum overflow, wide randomization or dynamic indices. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-209 | Text locator results and conditional iterator keys

Windows Release pin487 Vfe.dll cad958ac9dfc1de1c62c9a57300761c5696df2cfe504cd0805715261384aaed9, SDK 11.0.101. Previous pin486 rejected all eight new projection sites in csharp_textlocator.sv. C# round-trip tests including malformed and effectful forms passed 312/312, VFE_FUZZ_ITER=256 passed 185/185 ClassConstraintTests. Coverlet 10.1.0 [Vfe]* line/branch 60.03/48.13%, ArrayMethods 94.11/71.42%. CsCheck PCG(1,561001) killed replacing StringVar with IntVar in the allowed key test (eR-NyRFeucb1 reduced to 1026). Targeted mutation only. The key is returned intact. Expressions explicitly using the string index still reject, as do unimplemented string predicates. Both Slang and Verilator accepted the positive probe. t_array_query_with now elaborates but its implicit no-argument class function reference remains unresolved. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-210 | Local query initialization and iterator predicates

SDK 11.0.101 Release pin488 Vfe.dll dd90ffda04ec95c6a48305ba2a90093eafca42d10fcf482ad52e660ef68103fc. Before pin487 rejected bare enabled in csharp_queryinit.sv and get_true in t_array_query_with at the reader. Slang 12.2 accepted with implicit-static warnings and Verilator 5.050 printed QUERY_INIT_OK. The C# packed graph now runs both under instrumented readers. Repeated calls exercise persisted changes and fresh storage. 313/313 units, 186/186 ClassConstraintTests (VFE_FUZZ_ITER=256), including malformed predicates. Coverlet [Vfe]* 60.07/48.21% line/branch, ArrayMethods 94.92/73.44%, Expressions 86.36/74.50%, Modules 85.73/76.79% and Statements 84.89/70.39%. CsCheck PCG(1,562001) detected replacing AutomaticLocals = scope.AutomaticLocals with false via isolated CustomAfterMicrosoftCommonTargets. Replay eqk_kquU1pj1 shrank to 51. Stryker unmeasured. Only bounded scalar predicates with one return and no external reads. No general effectful callbacks or interleaved initializer ordering claim. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-211 | Projected scalar casts and fixed-axis folds

SDK 11.0.101 Release pin489 final Vfe.dll 3b2f3e3a707b204c18da1ccb50bd065671a564f69a19cb9b50591063ee1ece28. Slang 12.2 accepted and Verilator 5.050 printed PROJECT_FOLD_OK. Pin488 rejected five sites. First revision passed graph checks but the reader rejected the block matrix extent. After using FixedPatternStores the ASan/UBSan consumer and t_with passed. 314 units and 187 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet [Vfe]* 60.10/48.25% line/branch, ArrayMethods 95.13/71.09%, FixedPatterns 74.69/51.75%. CsCheck PCG(1,563001) detected deleting the matching operator check via isolated CustomAfterMicrosoftCommonTargets. Replay e7bsdAGvPdz1 shrank to 141. No Stryker. The equivalence is limited to associative integral operators at one width with no index access or effects. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-212 | Single evaluation of class membership subjects

Windows SDK 11.0.101 Release pin490 Vfe.dll 5ab8abc443916f946a8de1554d1c49ee7673b05c1ea8f050357bf8666eab45a7. Pin489 rejected the two find sites on class arrays. Slang 12.2 accepted, Verilator 5.050 and ASan/UBSan emitted HANDLE_FIND_OK including negative bounds, direct calls and an aliased queue. Instrumented t_inside3 passed. 315 units and 188 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet [Vfe]* 60.14/48.29%, ArrayMethods 95.88/71.77%, Expressions 86.37/74.52% line/branch. Duplicating the membership subject via isolated CustomAfterMicrosoftCommonTargets failed CsCheck PCG(1,564001), replay 9gMhOy1-Yd21 shrank to 424. No Stryker. Only signed int, decimal sets and ranges, no-argument instance method in this probe. t_inside_impure_unsized does not check call counts and ordinary function range subjects still repeat. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-213 | Single evaluation of integral function membership

Windows SDK 11.0.101 Release pin491 Vfe.dll 77501a31b85651d63b2325637f71929174ceaed5cb0a329c622c8f0a05437044. t_inside_impure_unsized accepted a duplicated call. With a counter the old reader and pin490 stopped at first: 2. Slang 12.2 accepted the stronger probe, Verilator 5.050 and the updated instrumented C# path printed CALL_SET_OK. 316 units, 189 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet [Vfe]* 60.15/48.30% line/branch, ArrayMethods 96.05/71.61%, Expressions 86.37/74.52%. Limiting the call path to 16 bits via isolated CustomAfterMicrosoftCommonTargets failed CsCheck PCG(1,565001), seed eJiSfq7NExu1 shrank to 146. No Stryker. Other impure expressions still need a broader evaluation-once contract. C++ and Rust deferred under issue 58.

## VFE-M10-INTERVAL-214 | Text and unequal-width sequence membership

Windows SDK 11.0.101 Release pin492 Vfe.dll e1074884df45dd60c874a460fc1492207ac31c9e5448e8bcb93d65b0d36daaed. Before, t_inside_dyn and t_inside_queue_elem failed in the native reader and function string patterns were lost. C# now keeps all elements. Slang 12.2 evaluated the four numeric comparisons as 0110. Verilator 5.050 narrowed 3 to 1 and stopped at line 11. The VeloSim ASan/UBSan probe printed SEQUENCE_SET_OK. This difference is retained. 317 units, 190 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet [Vfe]* 60.16/48.31%, Modules 85.88/76.82%. Skipping the first literal via isolated CustomAfterMicrosoftCommonTargets failed CsCheck PCG(1,566001), replay fyNnkmw-Dj41 shrank to 252. Stryker not run. No claim for general text expressions or four-state membership. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-216 | Full text projection keys and integral iterator selections

Windows SDK 11.0.101 Release pin493 Vfe.dll 70636511d905226c0805df5e13aa775d798aa8dea5a787b3d573fd35fd3ed71e. Pin492 rejected text uniqueness, string transforms, numeric text projections and bit selects. Slang 12.2 accepted the directed probe and Verilator 5.050 and ASan/UBSan printed TEXT_FOLD_OK. 318 units and 191 ClassConstraintTests passed with VFE_FUZZ_ITER=256. Coverlet [Vfe]* 60.17/48.37%, ArrayMethods 91.23/72.64% line/branch. Forcing tolower via isolated CustomAfterMicrosoftCommonTargets killed by CsCheck PCG(1,567001), replay dBSz8umszqB1 shrank to 172. No Stryker. Only literal sets of up to 32 string members and scalar implicit-range iterator bit selects. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-217 | Class key projection and index identity

SDK 11.0.101 Release pin494 Vfe.dll b2e75a97f86cb423a2b5c16a1158b464c9197103085afca216c8a325b43d18c0. Repeat INTERVAL-216 with 494. 319 unit tests passed including malformed projections. Coverlet Vfe line/branch 60.19/48.40%, ArrayMethods 91.66/73.27%. ClassConstraintTests 192 passed at VFE_FUZZ_ITER=256. CsCheck ClassKey_Identity PCG(1,568001) detects replacing MakeRefObj fieldDecl with value. Isolated source mutant shrank to Key76, replay 7TTnPZUe4NY1. Targeted mutation only. Pin492 rejected three sites of csharp_objectkey.sv, Slang accepted, Verilator 5.050 and the C# consumer printed OBJECT_KEY_OK. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-218 | Nested packed record locators

SDK 11.0.101 Release pin495 Vfe.dll 4124ecdafb25648cdbf5c9a1fea57153aa38ea42e36076f777060acc3c765fdd. Repeat INTERVAL-216 with 495. 320 unit tests passed including malformed member paths. Coverlet Vfe line/branch 60.20/48.43%, ArrayMethods 92.43/74.50%. ClassConstraintTests 193 passed at VFE_FUZZ_ITER=256. CsCheck RecordIterator_Offsets PCG(1,569001) detects replacing lo+=range.Lo with lo=range.Lo in an isolated copy. Shrunk n=112, expected 32 got 0, replay 72kZ6sQr9ZY1. Targeted mutation only. Pin493 rejected all three selections of csharp_recordfind.sv, Slang accepted, Verilator 5.050 and the C# consumer printed RECORD_FIND_OK. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-219 | Typed associative results at automatic declarations

SDK 11.0.101 Release pin496 Vfe.dll c12f4a4f3cb10a078218955229ee8a5f2855075864a83ca4c0448570e54eb6c4. Repeat INTERVAL-216 with 496. 321 units passed including four invalid domains. Coverlet Vfe line/branch 60.22/48.49%, Modules 86.04/76.87%, Statements 84.89/70.53%, ConstEval 72.56/60.88%. ClassConstraintTests 194 passed at VFE_FUZZ_ITER=256. MapReturn_Domain PCG(1,570001) detects removing automatic inheritance from for loops. Isolated mutant n=36, replay 8Wt2fpY4IXG1. Targeted mutation only. Pin495 rejected both initializers, Slang accepted, Verilator 5.050 and C# printed MAP_INIT_CALL_OK. Limits include later-declared functions whose signature has not yet been populated and unsupported key types. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-220 | Array result shape on loop entry

SDK 11.0.101 Release pin497 Vfe.dll f9d05509e45907ca549e879e5fe17d32adff397cbda05dcc3b8c34b8803367ff. Repeat INTERVAL-216 with 497. 322 units passed including four invalid shapes. Coverlet Vfe line/branch 60.25/48.56%, Modules 86.22/76.61%, Statements 84.82/71.27%, ArrayReturn 84.41/61.53%. ClassConstraintTests 195 passed at VFE_FUZZ_ITER=256. ArrayReturn_Activation PCG(1,571001) detects dropping the fixed return range. Isolated mutant n=1, replay 2JRN3mdMsR91. Targeted mutation only. Pin495 failed the length check, Slang accepted, Verilator 5.050 and C# printed ARRAY_INIT_CALL_OK. Limited to recognized module function return shapes available at the declaration site. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-221 | Automatic scalar re-entry and static locals

SDK 11.0.101 Release pin498 Vfe.dll 118a8d2883f2a12ea8f08d1462b0d59b77113511196c949b58d498b38383ebfa. Repeat INTERVAL-216 with 498. 323 units passed. Coverlet Vfe line/branch 60.26/48.59%, Modules 86.31/76.75%, Statements 84.84/71.32%, ConstEval 72.59/60.93%. ClassConstraintTests 196 passed at VFE_FUZZ_ITER=256. LocalLifetime_Overrides PCG(1,572001) detects inverting the module default. Isolated mutant n=1326, replay eX9_peAQ19y1. Targeted mutation only. Pin496 failed lifetime, Slang accepted, Verilator 5.050 and C# printed LOOP_LIFETIME_OK. The vfe.static_local.1 marker on explicit module routine statics requires the accompanying reader. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-222 | Explicit static function result identity

SDK 11.0.101 Release pin499 Vfe.dll 688b166999d4628e08c6ccd9f7381dca16c3a419f456227549f4a2d346bc5290. Repeat INTERVAL-216 with 499. 324 units passed. Coverlet Vfe line/branch 60.27/48.59%, Modules 86.37/76.40%, ConstEval 72.60/60.98%. ClassConstraintTests 197 passed at VFE_FUZZ_ITER=256. StaticResult_Identity PCG(1,573001) detects inverting the static fold guard. Isolated mutant n=887, replay 1Rl22MEDVn_1. Targeted mutation only. Pin498 failed shared storage. Slang accepted, C# printed RETURN_STORAGE_OK. Verilator 5.050 and Icarus 12.0 disagree across distinct call sites, see QUAL-382. Explicit static scalar functions now conservatively decline constant folding, including in some constant contexts. Fixed table interpretation remains separate. The vfe.static_result.1 marker needs the corresponding consumer. C++ and Rust verification deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-223 | Force/release, MinTypMax and honest procedural statement diagnostics

SDK 11.0.101 Release pin500 Vfe.dll 22a5b6bb652cc7c17e9d8df02485ef224bceb1d90c1b1a3e80731c74516b5824. 326/326 Vfe.Tests passed (`force_release_and_mintypmax_lowering` and `unsupported_procedural_statements_fail_cleanly`). Coverlet Vfe total line/branch/method 60.45/48.70/71.86%. ClassConstraintTests 198/198 passed at VFE_FUZZ_ITER=256 (`ForceReleaseAndMinTypMax_LoweringAndHonestRejections`, seed PCG(1,574001)). Four targeted isolated compiled mutants killed (`EvalConstInner` Typ->Min, `TryEvalConstBits` Typ->Min, `LowerExpr` Typ->Max, and removing `VFE_UNSUPPORTED_EVENT_TRIGGER`). Procedural `assign`/`deassign`, blocking/nonblocking event triggers (`->`/`->>`), `wait_order` and malformed `force` statements now diagnose honestly instead of degrading to `NullStmt`; `MinTypMaxExpressionSyntax` evaluates `.Typ` instead of returning 0; `force`/`release` lower to UHDM `Force`/`Release`. NetAliasSyntax (`alias`) remains tracked separately. C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-224 | Named block scopes, labeled forks, disable statements and constant-function recursion/static guards

SDK 11.0.101 Release pin501 Vfe.dll `3fd76446b6126d17367150004f711e6ca121599b3068eaf93383fffc212cd5c4`. 328/328 Vfe.Tests.dll passed (adding `named_blocks_labeled_forks_and_disable_lowering`, `constant_function_non_ansi_recursion_block_reinit_and_static_runtime_guard`, and negative checks `VFE_UNRESOLVED_DISABLE` for missing targets and IEEE 1800 23.6 skipped named procedural ancestors). ClassConstraintTests 199/199 passed at `VFE_FUZZ_ITER=256` (`NamedBlockForkDisableAndConstRecursionRoundTrip`, seed PCG(1,575001), which independently caught a depth-limit regression at `n=13` before separating `constCallDepth` from AST expression `depth`). Merged Coverlet `[Vfe]*` line/branch/method coverage 60.86/49.56/72.14%. Three isolated compiled mutants killed 3/3 (`M1_isFork_guard`, `M2_runtimeOpportunisticFold_static_local`, `M3_anonymous_ancestor_propagation`). Named blocks propagate through anonymous ancestors for dotted `block.var` and `Disable` resolution without exposing submodule internals; `Disable` lowers to `UhdmObjectType.Disable`; `NamedFork` retains pre-spawn queue initializers on `ArrayVar.Expr` and `vfe.static_local.1` tags; `ConstEval` evaluates constant calls to `function static` while keeping runtime calls unfolded. Dynamic non-synchronous fork/disable runtime cancellation remains open for Interval 226. C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-225 | Priority B forward signatures, named/default calls, net aliases, supply nets, $unit storage, unbounded bounds, implication/equivalence, ConstEval context widths and AST audit

SDK 11.0.101 Release `pin502` `Vfe.dll` SHA-256 `9f8feb0ceea68e3dd1a460ed566e91cc0419c2821b8ef2d7dd39207f5c41f670` (`vfe-cs.dll` `81405689312cd18b295e0a320b09d390bd0afab977149e01257cc2030f617111`). `332/332` `Vfe.Tests.dll` passed (adding `ast_exhaustiveness_audit` covering 44 sealed `ExpressionSyntax`, 27 `StatementSyntax`, 8 `PrimaryExpressionSyntax` and 78 `MemberSyntax` subclasses; `net_alias_and_supply_nets_lowering`; `forward_calls_named_empty_and_dynamic_defaults` with `CF_ADD2`/`CF_ADDL`/`CF_EQW` `HEX:2`/`HEX:2`/`HEX:1`; and `unit_storage_for_comma_imply_and_unbounded` plus `VFE_INVALID_CALL_ARGUMENT` and `VFE_UNSUPPORTED_NET_ALIAS` negative checks). `ClassConstraintTests` `200/200` passed at `VFE_FUZZ_ITER=256` (`PriorityBNamedDefaultAliasAndUnboundedRoundTrip`, seed `PCG(1,576001)`, `Diagnostics.Count == 0`, `U_FLAG` `HEX:1`). Merged Coverlet `[Vfe]*` line/branch/method coverage `61.11%` (`26,591/43,516`) / `49.82%` (`24,327/48,825`) / `72.23%` (`3,677/5,091`), up from `60.87%` / `49.57%` / `72.13%`. Three targeted isolated compiled mutants killed `3/3` (`for_comma_type_inheritance`, `named_call_invalid_diag`, `inside_unbounded_bounds`). Preserved module source declaration order with two-pass lazy signature pre-population, aligned named/positional/empty/dynamic-default call binding, lowered `NetAliasSyntax` (`VpiValue="alias"` `ContAssign` chains) and `supply0`/`supply1` drivers, emitted compilation-unit globals/aliases onto a synthetic `Package` (`VpiUnit = true`, `VpiName = "$unit"`) in `AllPackages` via `Instance_items`, allowed module/package/fork array-return declaration initializers, folded/lowered `->`/`<->` and `$isunbounded`/`[$:hi]`/`[lo:$]`/`[$:$]`, inherited `for` comma-declarator types, rejected omitted required constant formals without substituting zero, and propagated IEEE 1800 §11.6.1 `contextWidth` through `ConstEval` (`+`, `-`, `~`, comparisons, `?:`, assignments, variable initializers, returns; resolving `t_func_defaults:34`). Dynamic non-synchronous coroutine/cancellation fork/disable runtime remains open for Interval 226. C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-226 | Forward named-block pre-registration and IEEE 1800 12.7.1 automatic for-loop variables

SDK `11.0.101` Release `pin503` `Vfe.dll` SHA-256 `e4edcf0b45db9360fca7dc8c52c63d19545affbddabcbe69a8f465be237ba244`, `vfe-cs.dll` SHA-256 `571ec9d33f45dc8f54159ed035ee63e4edd0a986e395bba52feee3b9af7bdf00`. `333/333` `Vfe.Tests.dll` passed (adding `forward_named_block_disable_and_for_automatic_lifetime` covering forward sibling `disable begin_blk`, cross-`initial` `disable later_blk`, `ForStmt` `VpiAutomatic`, and negative `VFE_UNRESOLVED_DISABLE` when skipping a named procedural ancestor). `ClassConstraintTests` `201/201` passed at `VFE_FUZZ_ITER=256` (`ForwardNamedDisableAndAutoForRoundTrip`, seed `PCG(1,577001)`). Merged Coverlet `[Vfe]*` line/branch/method coverage `61.17%` / `49.91%` / `72.26%`, and `2/2` isolated compiled mutants killed. C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-227 | Priority C event iff, unique0 tagging, impure inside single-eval, inline assignment, LHS/wide/multi-item streaming, and honest statement rejection

SDK `11.0.101` Release `pin504` `Vfe.dll` SHA-256 `e9781a3011c8c1c1daa2b0d4663be9d67a9dda9e1422dab913da04817732c774`, `vfe-cs.dll` SHA-256 `8cecb7ade8293c531297251cfa944810399622adf9697398d71066cbe7cb2ef2`. `335/335` `Vfe.Tests.dll` passed (including `impure_inside_inline_assign_and_lhs_stream` and updated streaming coverage). `Vfe.FuzzTests` (`PartialStreamTests|ClassConstraintTests`) passed `205/205` at `VFE_FUZZ_ITER=256` (adding `WideAndMultiItemStreamRL` and `EventIffUnique0AndStreamRLRoundTrip` at seed `PCG(1,578001)`). Merged Coverlet `[Vfe]*` line/branch/method coverage `61.27%` / `49.98%` / `72.39%`, and `2/2` isolated compiled mutants killed (`IsPureReadExpr` bypass -> `334/335`, inline assignment bypass -> `334/335`). C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-228 | Wave 228 CLI library search flags, parser constructs, events, builtin IPC classes, shortreal, program blocks, net delays, SVA assume, unpacked streaming, and type(expr)

Release `pin505` built and published with `0 Warning(s), 0 Error(s)`: `Vfe.dll` SHA-256 `24ee8e26874c398a498beeaf5305be42fbaadc50151799a7937611584cdfc10c`, `vfe-cs.dll` SHA-256 `c8b8e51600f3ca43a6354b659141644b3a607a2b8a967337c3d8966262eb889e`, `RailwayForge.dll` SHA-256 `3a5e6d71d41915188c5ef47af6250fd30ce58692d38414f8ff67f538f6eff1b`. Test execution (`Vfe.Tests`, `Vfe.FuzzTests`), Coverlet coverage collection, and mutation checks are explicitly deferred to the next verification pass per user instruction. C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-229 | Wave 229 CLI -v/--top, defparam, clocking blocks, virtual interface modports, SVA case_property/proc clock, cycle delays, $typename, and ConstEval nonlocal scalars

SDK `11.0.101` Release `pin506` built and published cleanly with `0 Warning(s), 0 Error(s)` (`/home/antigravity/work/pins/pin506`): `Vfe.dll` SHA-256 `4f27f5f7b21fc196563c009d98d018720b2fcbaf91098f38cd227a6db5b7bda7`, `vfe-cs.dll` SHA-256 `5d85875e02ac1d3949f2c727721fc5115c1dca8c2445e399783e6653d2c3ce54`, `RailwayForge.dll` SHA-256 `3a5e6d71d41915188c5ef47af6250fd30ce58692d38414f8ff67f538f6eff1b`; `Vfe.Tests` and `Vfe.FuzzTests` compiled cleanly (`0 Warning(s), 0 Error(s)`). Implemented Wave 229 features across `Vfe.Cli/Program.cs`, `Parsing/LexerFacts.cs`, and `UhdmElaborator.{cs,Classes.cs,ConstEval.cs,Expressions.cs,InterfaceCalls.cs,Modules.cs,Statements.cs,Sva.cs,Types.cs}` (`-v` library source files, `--top`/`--top-module`, `VAMS-2.3` + VAMS math builtins, `defparam`, `ClockingBlock`/`ClockingIoDecl`, `vfe.cycle_delay.1`, `CaseProperty`, `currentProcClock` SVA clocking inheritance, modport `import`/`export` subroutines + `vfe.vif_modport.1`, non-ANSI port merge, `wreal`, `ResolveTypenameString`/`vfe.typename.1`, `UnsizedVectorLiteralWidth`, and `AllowNonLocalScalars`). NO tests, Coverlet coverage runs, or mutation checks were executed (all deferred per user instruction). C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-230 | Wave 230 language extensions, macro expansion/stringification, timescale, package/$unit vars, mixed-string structs, gates/UDPs, and ConstEval %p

SDK `11.0.101` Release `pin507` built and published cleanly with `0 Warning(s), 0 Error(s)` (`/home/antigravity/work/pins/pin507`): `Vfe.dll` SHA-256 `54dc91120b77c819fdeaea34e79ce075af9c633467b165ba084363aef3a40aad`, `vfe-cs.dll` SHA-256 `ac8ceaf8a6cdc17983e3379f23bb571af7b838ede530954c05bc243c96759ea0`, `RailwayForge.dll` SHA-256 `3a5e6d71d41915188c5ef47af6250fd30ce58692d38414f8ff67f538f6eff1b`; `Vfe.Tests` and `Vfe.FuzzTests` compiled cleanly (`0 Warning(s), 0 Error(s)`). Implemented Wave 230 features across `Vfe.Cli/Program.cs`, `Parsing/Preprocessor.cs`, `Syntax/{SyntaxPrinter.cs,SyntaxTree.cs}`, `Uhdm/{UhdmBuildCache.cs,UhdmElaborator.cs,UhdmElaborator.ConstEval.cs,UhdmElaborator.Expressions.cs,UhdmElaborator.Modules.cs,UhdmElaborator.Statements.cs,UhdmElaborator.Types.cs}`, plus new tests in `Vfe.Tests/Program.cs` (`wave230_langext_macro_and_timescale`, `wave230_pkg_unit_vars_and_mixed_string_struct`, `wave230_gates_udp_and_const_p_struct`) and `Vfe.FuzzTests/UhdmInteropTests.cs` (`Wave230ParityTests`). Covers per-file `+...ext+` language/keyword mapping (`UhdmCacheKey`), macro recursion guard + defined-macro pre-paste expansion + `` `"..."` ``/`` `"""..."""` `` stringification, directive/CU/local timescale propagation and validation (`VpiTimeUnit`/`VpiTimePrecision`/`vfe.timescale.1`/`EvalTimeLiteral`), `$unit::` and package variable/net elaboration and resolution, mixed string+integral unpacked struct `HierPath` preservation (`StructHasStringMember`, `UnwrapRefTypespec`), built-in gates and UDPs (`Gate`, `UdpDefn`, `Udp`, `PrimTerm`), and constant `%p` struct formatting. NO runtime tests, Coverlet coverage runs, or mutation checks were executed (all deferred per user instruction). C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-231 | Select $bits widths, virtual interface modport VpiName, static class field lookups, pure-integral EvalConstReal guard, $typename Constant lowering, and pin511 verification

SDK `11.0.101` Release `pin511` (`/home/antigravity/work/pins/pin511`) built and published cleanly with `0 Warning(s), 0 Error(s)`: `Vfe.dll` SHA-256 `12cbb45066c28b6b2d675fc6ace171248e079c0ab0349624483f401c20621827`, `vfe-cs.dll` SHA-256 `f5d3bc54bc42ae5d6663549a34a21159ca0b2662271ea3275eec03b2f230877c`, `RailwayForge.dll` SHA-256 `3a5e6d71d41915188c5ef47af6250fd30ce58692d38414f8ff67f538f6eff1b`. Implemented fixes across `UhdmElaborator.{Classes,ConstEval,Expressions,Modules,Statements,Types}.cs` (`$bits` element/slice widths on multidimensional arrays and record fields, `EvalConstReal` real-operand guard preventing integer parameter promotion to `RealParam`, `$typename` lowering directly to `Constant` without invalid `Attributes`, `InterfaceTypespec` modport `VpiName` metadata, `DoubleColon` static class field lookups across `Extends`, `!unitCall` / `ClassNameSyntax` scoping guards, and `wor`/`trior`/`wand`/`triand`/`tri0`/`tri1`/`tri`/`trireg`/`uwire` `MapNetType` mappings) plus four new unit tests in `Vfe.Tests/Program.cs` (`virtual_interface_modport_preserves_metadata`, `bits_of_record_array_and_multidim_selects`, `untyped_int_localparam_arithmetic_stays_integral`, `typename_sysfunc_lowers_to_string_const_without_crash`). Full verification passed: `Vfe.Tests.dll` `342/342`, `Vfe.FuzzTests.dll` `233/233` at `VFE_FUZZ_ITER=256`, merged Coverlet `[Vfe]` `62.44%` line / `50.5%` branch / `75.52%` method (standalone `Vfe` `60.93%` / `48.74%` / `74.23%`), and `4/4` isolated C# mutants killed. Paired with VeloSim Inventory W (`cs2238w511`, `1,384` `driver_ok`, `+198` simulated, `0` lost); C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-232 | Wave 231 CLI path/ext resolution, #1step/intra-assign timing, config/multi-top, modport export, const power, named interface calls, output var initializers, 1-D packed param selects, clocking Input_skew, and 4-state X/Z parameters

SDK `11.0.101` Release `pin512` (`/home/antigravity/work/pins/pin512`) built and published cleanly: `Vfe.dll` SHA-256 `745759b5e759978e1ae04304743c315d7d71e9308cee7e3ffc027faa5c498a74`, `vfe-cs.dll` SHA-256 `0a32dc2580435a714d0f9916a51ac641387f0148cc6c85a08c51d670e5eee836`, `RailwayForge.dll` SHA-256 `3a5e6d71d41915188c5ef47af6250fd30ce58692d38414f8ff67f538f6eff1b`. Implemented Wave 231 Phase 1–3 changes across `Vfe.Cli/Program.cs` (`ResolveInputPath` with `-I`/`+libext+`), `UhdmElaborator.ConstBits.cs` (`ConstBits.Pow`), `UhdmElaborator.ConstEval.cs`, `UhdmElaborator.Expressions.cs`, `UhdmElaborator.InterfaceCalls.cs` (IEEE 1800 §13.5.4 positional + `NamedArgumentSyntax` + formal `Expr` defaults), `UhdmElaborator.Modules.cs` (ANSI/non-ANSI output variable port initializers, `defaultInputSkew` / `Input_skew` `DelayControl` on `ClockingIoDecl`, `TryLowerFourStateParamConst` + `EmitParameter` `rawConstRhs`, and `ParamPackedDims` `>= 1`), `UhdmElaborator.Statements.cs` (`#1step` and intra-assignment `Delay_control`/`Event_control` including `vfe.cycle_delay.1`), `UhdmElaborator.Types.cs`, and `UhdmElaborator.cs` (`config` single/multi-top resolution). Verification passed with zero failures: `Vfe.Tests.dll` `352/352`, `Vfe.FuzzTests.dll` `233/233` (`VFE_FUZZ_ITER=256`, `Duration: 45 s`). Note: Coverlet and mutation checks were not re-run in this interval. Paired with VeloSim `VSIM-M10-QUAL-394` (`40/44` focused Verilator v5.050 drivers); C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-233 | Wave 232 real/out-of-order params, non-ANSI refinements, const real calls, type compare, clocking skew, negative select signedness, unpacked struct array members, $unit imports, concat LHS, and packed struct array swaps

SDK `11.0.101` Release `pin513` (`/home/antigravity/work/pins/pin513`) built and published cleanly (`0 Warning(s), 0 Error(s)`): `Vfe.dll` SHA-256 `c3d024af44fe8a0c95cff321a3bda8d6186a2d3144bdc6e5317f6957f777b66e`, `vfe-cs.dll` SHA-256 `94e94b68d389838871b92311c2a346562c18cda04168e464be36da6efc1f6a25`, `RailwayForge.dll` SHA-256 `3a5e6d71d41915188c5ef47af6250fd30ce58692d38414f8ff67f538f6eff1b`. Implemented Wave 232 changes across `UhdmElaborator.{cs,ConstEval.cs,Expressions.cs,Modules.cs,Statements.cs,Types.cs}`: out-of-order body parameters and nullable `ResolveExplicitParamType`/`CoerceParamBits`, named/ordered real parameter overrides (including `pendingDefParamsByParent` and int-to-double coercion for `isRealType`), hierarchical `RealParams` lookup, `AddFunctionNonAnsiPorts`/`ApplyFunctionNonAnsiPortRefinements`, `TryEvalConstRealBool`/`TryFoldConstRealCall`, `TryCompareTypeRefs`/`TypesMatch` (expression and `case` folding), `FormatClockingSkew`/`defaultOutputSkew` evaluation, signed `MakeUIntConst(..., isSigned: v < 0)` on negative select bounds, nested `ArrayTypespec` wrapping for unpacked struct fixed-array members, `packedDimsByTs` for 1-D packed arrays of structs, non-typedef `$unit` package import propagation in `ModuleTypeParent` (lazy `UnitType = Resolve`), `EvalConstStructParam` guard for packed array-of-struct typedefs (`ElemStructTs != null`), local `DeclTypes` `packedDimsForBase` in `TryEvalSelectChainBits`, full `TypeInfo` in `BindLocalType`, `ApplyConstStructSelector` with `IdentifierSelectNameSyntax` in `ResolveConstStructLhs`, and `TryGetLhsWidth`/`ExecLhsAssign` LSB-to-MSB concatenation LHS splitting in `ExecAssignExpr`. Added 8 tests in `csharp/tests/Vfe.Tests/Program.cs` (`wave232_out_of_order_body_params_and_signed_implicit_typespec`, `wave232_nansi_port_and_function_formal_refinement`, `wave232_const_real_call_type_compare_cast_width_and_clocking_output_skew`, `wave232_real_parameter_overrides_named_and_unparenthesized`, `wave232_clocking_skew_evaluates_macro_and_param`, `wave232_negative_select_bounds_preserve_signedness`, `wave232_unpacked_struct_fixed_array_members_wrap_array_typespec`, `wave232_unit_pkg_import_const_concat_lhs_and_packed_struct_array_swap`). Verification passed with zero failures: `Vfe.Tests.dll` `360/360`, `Vfe.FuzzTests.dll` `233/233` (`VFE_FUZZ_ITER=256`). Note: Coverlet and mutation checks were not re-run in this interval. Paired with VeloSim `VSIM-M10-QUAL-395` (`34/34` focused Wave 232 Verilator v5.050 drivers); C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-234 | Wave 233 pure-int ternary param guard, clocking inout skews, 2-state decimal literal typing, and innermost packed dimension normalization

SDK `11.0.101` Release `pin514` (`/home/antigravity/work/pins/pin514`) built and published cleanly (`0 Warning(s), 0 Error(s)`): `Vfe.dll` SHA-256 `7e93094488a9ddecf763729e98891ab2a75f17e0aa8de5037ac6574cba7bd856`, `vfe-cs.dll` SHA-256 `60572744389cf9a8382610f46a04c1ae3a758d950cc4d18e0fb06170a79ab088`, `RailwayForge.dll` SHA-256 `3a5e6d71d41915188c5ef47af6250fd30ce58692d38414f8ff67f538f6eff1b`. Implemented Wave 233 changes across `UhdmElaborator.{ConstEval,Expressions,Modules,Types}.cs`: evaluate both `cond.Left`/`cond.Right` for realness in `EvalConstReal` (`ConditionalExpressionSyntax`, returning `null` if neither is real — `t_mod_recurse`), detect `TokenKind.InOutKeyword` on `ClockingItemSyntax` direction to emit `VpiInout` with both `Input_skew` and `Output_skew` (`t_clocking_inout`, `t_clocking_react`), mark `SyntaxKind.IntegerLiteralExpression` `isTwoState: true` in `TryInferExprType` (`t_type_expression_compare`), and extend `LowerSelectorsOnDecl` to normalize the innermost packed dimension when `Right != 0 || Left < Right` (`t_bitsel_struct2`). Added 4 tests in `csharp/tests/Vfe.Tests/Program.cs` (`wave233_pure_int_ternary_param_stays_integral`, `wave233_clocking_inout_emits_vpi_inout_and_skews`, `wave233_type_compare_int_plus_decimal_literal`, `wave233_multidim_packed_struct_member_inner_nonzero_range`). Verification passed with zero failures: `Vfe.Tests.dll` `364/364`, `Vfe.FuzzTests.dll` `233/233` (`VFE_FUZZ_ITER=256`, `28 s`). Note: Coverlet and mutation checks were not re-run in this interval. Paired with VeloSim `VSIM-M10-QUAL-396` (`36/36` focused Wave 233 Verilator v5.050 drivers); C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).


## VFE-M10-INTERVAL-236 | Waves 236–241 C# frontend fixes (compile-verified, tests deferred)

Committed Waves 236–241 on `codex/m10-completion` across `UhdmElaborator.{cs,ArrayMethods.cs,ArrayReturn.cs,Classes.cs,ConstEval.cs,Expressions.cs,Modules.cs,Statements.cs,Sva.cs,Types.cs}` and added 30 regression tests in `csharp/tests/Vfe.Tests/Program.cs` (`wave236_*` [11], `wave237_*` [4], `wave238_*` [3], `wave239_*` [3], `wave240_*` [5], `wave241_*` [4]). Highlights include Wave 236–239 semantic/type/interface/streaming/checker fixes, Wave 240 per-scope generate numbering, whole const-array ports, hierarchical struct parameters, package `localparam type`, and classes in generate blocks, plus Wave 241 `PrepareGenerateDefParams` across `generate`/`for`/`if`/`case` (`t_gen_defparam`), ANSI `output wire` `VpiNetDeclAssign` tieouts (`t_var_tieout`), continuous unpacked array concatenation (`t_concat_unpack`), and `RealTypespec` width in `TypespecWidth` (`t_union_unpacked`). Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime test execution (`Vfe.Tests`, `Vfe.FuzzTests`, Coverlet, mutation checks) is deferred per user direction. C++ and Rust parity deferred under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-237 | Wave 242 genvar compound assignments and packed-dim type parameter overrides (compile-verified, tests deferred)

Extended `ElaborateLoopGenerate` in `UhdmElaborator.Modules.cs` for `*=`, `/=`, `%=`, `&=`, `|=`, `^=`, `<<=`, `<<<=`, `>>=`, and `>>>=` with divide-by-zero and shift-range guards (`t_gen_inc`). Extracted `WrapPackedTypeSelectors` and extended `TryResolveTypeExpr` in `UhdmElaborator.Types.cs` for `IdentifierSelectNameSyntax`, `$unit::`, `pkg::sym[...]`, and chained `ElementSelectExpressionSyntax` (`t_type_param`). Added `wave242_genvar_compound_assignments` and `wave242_type_param_override_packed_dims` in `csharp/tests/Vfe.Tests/Program.cs`. Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-238 | Wave 243 omitted positional sys args, unconnected_drive, packed select width barrier, and multi-dim packed const-eval return (compile-verified, tests deferred)

Preserved `EmptyArgumentSyntax` placeholders as `VpiNullOp` for `$fread`/`$readmemh`/`$readmemb`/`$writememh`/`$writememb` (`UhdmElaborator.Expressions.cs`, `UhdmElaborator.Statements.cs`, `t_sys_fread`). Tracked `` `unconnected_drive pull0|pull1 ``, `` `nounconnected_drive ``, and `` `resetall `` per module (`UhdmElaborator.cs`) and tied unconnected input ports in `ConnectInstancePorts` (`UhdmElaborator.Modules.cs`) after explicit port defaults (`t_unconnected`). Added self-determined untyped `VpiCastOp` barrier in `LowerFlattenedArrayIndex` and `LowerSelectChain` (`UhdmElaborator.Expressions.cs`, `t_select_mul_extend`). Extended `ExecSelectAssign` and `TryGetLhsWidth`/`assignCtxW` in `UhdmElaborator.ConstEval.cs` for multi-dimensional packed variable slice assignment and fill widths (`t_gen_self_return`). Added `wave243_fread_omitted_start_arg`, `wave243_unconnected_drive_directives`, `wave243_packed_select_index_width_barrier`, and `wave243_const_func_multidim_packed_return` in `csharp/tests/Vfe.Tests/Program.cs`. Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-239 | Wave 244 multi-dim indexing/part-selects, top/arrayed primitives, ranged real params, and time/enum array inits (compile-verified, tests deferred)

Updated `UhdmElaborator.{cs,Expressions.cs,Modules.cs,Types.cs}`: per-axis bounds checking and `vfe.md_index` emission for multi-dimensional unpacked arrays in `LowerFlattenedArrayIndex` (`t_mem_multidim`, `t_mem_multidim_trace`), element-stride dynamic `+:`/`-:` `IndexedPartSelect` on multi-dimensional packed arrays in `LowerSelectChain` (`t_math_insert_bound`), `SynthesizeTopUdpModule` for standalone top-level UDPs (`t_udp_binary`), `explicitWs is null` guard and away-from-zero real rounding for ranged parameters (`t_math_yosys`), `TimeVar`/`EnumVar` array initializer support in `EmitSignalDecl` (`t_scheduling_initial_event`), and gate/UDP instance-array expansion (`t_gate_array`, `t_tri_array_bufif`). Added 5 tests in `csharp/tests/Vfe.Tests/Program.cs` (`wave244_multidim_packed_indexed_part_select`, `wave244_multidim_unpacked_md_index`, `wave244_gate_array_and_top_udp`, `wave244_ranged_localparam_real_rounding`, `wave244_time_array_fixed_initializer`). Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-240 | Wave 245 real/shortreal cast guards and packed typedef per-level signedness (compile-verified, tests deferred)

Updated `UhdmElaborator.{cs,ConstEval.cs,Expressions.cs,Types.cs}`: rejected `ShortRealVar` in the `TypeReferenceSyntax` cast guard and `RealVar`/`ShortRealVar`/`ClassVar`/`ChandleVar` in the `TryResolveTypeExpr` cast guard in `TryEvalConstBits` (`t_math_real`); added `TypeInfo.PackedLevelSigned`, populated it in `ApplyPackedDims`, propagated it through `WrapPackedTypeSelectors`, and set `VpiSigned=true` on terminal `PartSelect`/`IndexedPartSelect` selections in `LowerSelectorsOnDecl` when the inner packed level is signed (`t_array_packed_sign`, IEEE 1800-2023 §7.4.1). Confirmed existing `StaticArrayQuery` / `TryResolveStaticQueryAxes` already covers dynamic-dimension array queries (`t_array_packed_sysfunct`). Added 3 tests in `csharp/tests/Vfe.Tests/Program.cs` (`wave245_real_cast_preserves_signed_and_wide`, `wave245_dynamic_dim_array_query`, `wave245_packed_typedef_level_signedness`). Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-241 | Wave 246 SVA forward named-event clocking and nested parameterized properties (compile-verified, tests deferred)

Confirmed `UhdmElaborator.{Modules.cs,Statements.cs,Sva.cs}` cleanly lower forward-declared `NamedEvent` SVA clocking (`@(e)` before `event e;`, `t_assert_pre`) and parameterized/named properties with `var int`/`signed [31:0]` formals and nested `disable iff` into nested `PropertySpec`/`ClockedProperty` nodes (`t_property_named`). Added 2 regression tests in `csharp/tests/Vfe.Tests/Program.cs` (`wave246_sva_forward_event_clocking`, `wave246_sva_named_property_disable_merge`). Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-242 | Wave 247 package struct param member folding and tristate/pull net type tests (compile-verified, tests deferred)

Updated `UhdmElaborator.Types.cs` (`ElaboratePackage` records `pscope.DeclTypes[pname] = pti` for explicitly typed struct parameters across `EvalConstStructParam`, `EvalConstBits`, and fallback paths) and `UhdmElaborator.Expressions.cs` (`ResolveExprStructTypespec` consults `pkgDeclTypes` for `ScopedNameSyntax`; `LowerExpr` folds `MemberAccessExpressionSyntax` on package-scoped parameters via `EvalConstBits`/`MakeWideOrIntConst` instead of emitting `HierPath(<constant>, field)`, `t_package_dot`). Added 2 regression tests in `csharp/tests/Vfe.Tests/Program.cs` (`wave247_package_struct_param_member_access`, `wave247_tristate_inout_pullup_net_types`). Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-243 | Wave 248 SVA nested abort, nonconsec, unbounded AND, and _gclk verification (compile-verified, tests deferred)

Verified `UhdmElaborator.{Modules.cs,Sva.cs}` cleanly lower nested `reject_on`/`accept_on`, `a[=2] |-> d`, unbounded `(a ##[1:$] b) and (d ##1 b)`, `global clocking`, and all 10 IEEE 1800-2023 §16.9.4 `_gclk` functions (`$future_gclk`..`$changed_gclk`). Added `wave248_sva_nested_abort_and_nonconsec` and `wave248_sva_gclk_future_sysfuncs` in `csharp/tests/Vfe.Tests/Program.cs`. Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-244 | Wave 249 SVA local variables, sequence match items, and checker/program/named-begin verification (compile-verified, tests deferred)

Added `LowerSvaLocalVars` and `LowerPropertyDeclWithLocals` in `UhdmElaborator.Sva.cs` (wired into `SequenceDeclarationSyntax` and `PropertyDeclarationSyntax` in `UhdmElaborator.Modules.cs`) attaching SVA local variables to `PropertyDecl.Variables`/`SequenceDecl.Variables` (never `PropertySpec`), wrapping property invocations/refs with local variables in `PropertyInst -> PropertyDecl -> PropertySpec`, and wrapping non-empty `ParenthesizedSequenceExprSyntax.MatchList` items in `Operation(VpiListOp)` with attribute `vfe.sva.match_item="1"` (`t_sequence_local_var`, `t_property_local_var_delay`). Verified checker/program `ModuleInst` and `NamedBegin`/`ImmediateAssert` lowering (`t_timescale_nobackwards`, `t_final_assert`, `t_var_nonamebegin`). Added `wave249_sva_property_local_vars`, `wave249_checker_program_method_calls`, and `wave249_immediate_assert_and_named_begin_scope` in `csharp/tests/Vfe.Tests/Program.cs`. Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-245 | Wave 250 force/release target selector verification (compile-verified, tests deferred)

Verified `UhdmElaborator.Statements.cs` cleanly lowers `ProceduralForceStatement`/`ProceduralReleaseStatement` on unpacked fixed arrays (including real elements and bit/part-selects), wide (>64-bit) part-selects, unpacked struct/mixed-record fields, and partial packed-struct live forces (`t_force`, `t_force_unpacked`, `t_force_unpacked_bitsel`, `t_force_unpacked_struct`, `t_force_struct_partial`, `t_force_forceable_rhs_ref`). Added `wave250_force_release_unpacked_and_wide_slices` and `wave250_force_release_unpacked_struct_and_partial_live` in `csharp/tests/Vfe.Tests/Program.cs`. Compile-only verification passed (`dotnet build -c Release --no-restore`, exit `0`, `0 Warning(s), 0 Error(s)`); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-246 | Wave 251 coroutine/process lowering verification (compile-verified, tests deferred)

Verified C# frontend lowering for non-task function ``fork...join_none`` (``t_timing_func_join``), ``initial`` blocks with local queues/variables and ``#0`` delays (``t_stream_queue``), and virtual-interface ``@(posedge vif.data)`` / ``output`` member actuals (``t_interface_virtual_if``). Added ``wave251_function_fork_join_none_and_initial_local_delay`` and ``wave251_initial_vif_edge_and_output_arg`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-247 | Wave 252 rise/fall Delay3Syntax and dynamic realtime delay lowering (compile-verified, tests deferred)

Extended ``AttachDriverDelay`` in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Modules.cs`` to lower ``Delay3Syntax`` ``#(rise, fall[, turnoff])`` into ``Operation(VpiListOp)`` under ``DelayControl.Delay`` (``t_risefall_delay``), preserving dynamic ``realtime`` delay expressions (``t_timing_osc``) and verifying array bit-select inertial assigns and mixed edge/level sensitivity (``t_timing_intra_assign``, ``t_order``, ``t_clk_latch_edgestyle``, ``t_interface_virtual_sched_act``). Added ``wave252_risefall_and_dynamic_realtime_delays`` and ``wave252_array_bitsel_inertial_and_mixed_sensitivity`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-248 | Wave 253 drive strength lowering on ContAssign, NetDeclaration, Gate & supply drivers (compile-verified, tests deferred)

Added ``ParseStrengthValue``, ``AttachDriveStrength``, and ``CopyDriveStrength`` using IEEE 1800 ``vpi_user.h`` strength integers (``1/2/4/8/16/32/64/128``) in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Modules.cs`` and wired them across ``ContinuousAssignSyntax``, module/gen-block/interface/compilation-unit ``NetDeclarationSyntax`` + ``VpiNetDeclAssign`` ``ContAssign``, ``EmitSupplyDriver``, and ``Gate`` (including ``pullup``/``pulldown`` defaults) (``t_strength_buf_not``, ``t_strength_equal_strength``, ``t_strength_strongest_constant``). Added ``wave253_drive_strength_gates_and_cont_assigns`` and ``wave253_net_decl_drive_strengths`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-249 | Wave 254 inout struct/interface tristate ports and always_comb task call verification (compile-verified, tests deferred)

Verified C# frontend lowering for unpacked/packed struct ``inout`` ports (``t_tri_struct``, ``t_tri_struct_packed``), interface net ``inout`` / ``HierPath`` bindings (``t_interface_inout_tristate``, ``t_interface_tristate_hier``), and nested task call chains inside ``always_comb`` (``t_multidriven_simple``). Added ``wave254_inout_struct_and_interface_tristate_ports`` and ``wave254_always_comb_task_call_deps`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-250 | Wave 255 non-ANSI const function array args, %p format params, class-only top synthesis & function-local params (compile-verified, tests deferred)

Bound non-ANSI ``PortDeclarationSyntax`` formals (including ``arrayArgs`` skip) in ``EvalConstFuncBits`` (preserving IEEE 1800-2023 §7.6 left-to-right range mapping; honest disagreement noted with ``t_param_avec.v:49``), added ``FormatParams`` / ``TryEvalConstFormatParam`` for genuine IEEE 1800-2023 §21.2.1.7 compile-time ``%p`` formatting of queue/dynamic/associative/struct parameters (without hardcoding ``t_display_p_elab.v:39,48`` ``"x"`` placeholders), synthesized ``__vfe_unit_top`` for valid class-only/package-only compilation units (``t_class_reference_name_colision``), and extended ``ElaborateFunctionBody`` for function-local array/struct/type/format parameters (``t_param_func2``). ``ByteLiteral`` (``VFE-M10-INTERVAL-200``) is preserved unchanged (honest divergence with ``t_string_byte.v``). Added 5 tests in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-251 | Wave 256 verification of MDA sub-arrays, conditional array ternaries, class queues, 2D struct patterns, ref queues & dynamic mixed-record args (compile-verified, tests deferred)

Verified C# frontend lowering for ``t_array_mda``, ``t_mem_cond``, ``t_slice_cond_side_effect``, ``t_slice_cond_2d_side_effect``, ``t_queue_unknown_sel``, ``t_struct_pat``, ``t_func_complex``, and ``t_cast_string``; added 4 regression tests in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-252 | Wave 257 inherited class param types, covergroup stubs & tracing_off pragma attrs (compile-verified, tests deferred)

Inherited ``lastValType`` / ``lastIsString`` across comma-separated class parameter groups in ``UhdmElaborator.Classes.cs`` (``t_param_type5``; keeping IEEE 1800-2023 ``"logic"`` instead of Verilator's ``"MEMBERDTYPE 'a'"``), stubbed ``CovergroupDeclarationSyntax`` as a ``ClassDefn`` with ``new()`` and no-op coverage methods in ``DeclareScopedClasses`` (``t_assert_cover_off``), and added ``ScanTracingPragmas`` / ``vfe.tracing_off.1`` attribute tagging for ``/* verilator tracing_off */`` / ``/* verilator tracing_on */`` (``t_trace_empty``). Added 3 tests in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-253 | Wave 258 net port type preservation (compile-verified, tests deferred)

Passed ``NetTypeFromToken(nph.NetType.Kind)`` into ``EmitSignalDecl`` / ``Expose`` across ``AnsiPortListSyntax``, ``PortDeclarationSyntax``, and ``ElaborateInterfaceAnsiPort`` so ``tri0``/``tri1``/``wand``/``wor`` net ports preserve their exact ``VpiNetType`` (``t_tri_gen``, ``t_tri_inout2``, ``t_tri_various``, ``t_interface_tristate_plain_xhier``). Added 2 tests in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).


## VFE-M10-INTERVAL-254 | Wave 259 modport clocking block VpiRef scope ports (compile-verified, tests deferred)

Added ``ExtractModportClockings`` and emitted ``VpiRef`` interface-scope ``Port`` nodes (``memberPath = []``) wired in ``WireInterfacePortConn`` whenever a modport exports clocking blocks or has zero flattened signal ports (``t_mod_interface_clocking``). Added 2 tests in ``csharp/tests/Vfe.Tests/Program.cs`` covering clocking modports and interface packed-struct array hierarchical references. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-255 | Wave 260 $setuphold/$recrem delayed passthrough & verilator timing_off/timing_on (compile-verified, tests deferred)

Emitted deduplicated passthrough ``ContAssign`` nodes for ``$setuphold``/``$recrem`` delayed ref/data arguments (skipping ``VpiInput`` ports) in ``UhdmElaborator.Modules.cs`` (``t_setuphold``), and added ``ScopeContext.TimingOff`` / ``ScanTimingPragmas`` dropping delays, event controls, ``wait``, and intra-assignment delays while lowering ``fork...join*`` as sequential ``Begin`` under ``verilator timing_off`` (``t_timing_off``). Added 2 tests in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-256 | Wave 261 synopsys full_case/parallel_case comment pragmas (compile-verified, tests deferred)

Scanned ``synopsys``/``synthesis``/``pragma`` comment trivia on ``CaseStatementSyntax`` for word-boundary ``full_case`` and ``parallel_case`` directives and emitted ``vfe.synth_full_case.1`` / ``vfe.synth_parallel_case.1`` attributes on ``CaseStmt`` (``t_assert_synth_full``, ``t_assert_synth_parallel``). Added ``wave261_synopsys_case_pragmas`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-257 | Wave 262 static class array return & nested streaming cast tests (compile-verified, tests deferred)

Verified ``generalTd`` class dynamic-array typedefs, ``pendingFuncSigs``/``EnsureFunctionSignature`` for static class methods returning dynamic arrays, and ``ArrayTypespec``/``VpiQueueArray`` wrapping on ``VpiCastOp`` inside streaming concatenations (``t_static_function_in_class``, ``t_stream_crc_example``). Added ``wave262_static_class_array_return`` and ``wave262_nested_stream_cast`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-258 | Wave 263 IEEE 1800-2023 §33 config/libraries & libmap (compile-verified, tests deferred)

Added ``--work``/``-libmap`` CLI options, libmap parsing, ``modulesByLib`` indexing, ``ConfigDeclarationSyntax`` rule resolution (``default liblist``, ``instance``, ``cell``), ``VpiLibrary`` and ``<lib>@<def>`` ``VpiDefName`` emission, and ``ProtectedNames.Qualified`` prefix preservation (``t_config_work``, ``t_config_default``). Added ``wave263_config_work_liblist`` and ``wave263_config_libmap`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-259 | Wave 264 gate array widths, IEEE §27.6 genblk numbering & default disable iff hoisting (compile-verified, tests deferred)

Extended ``InferPrimTermWidth`` for unpacked bit-select element widths and ``MultipleConcatenationExpressionSyntax`` (``t_gate_array``), fixed IEEE 1800-2023 §27.6 ``GenBlockCounter`` allocation across ``GenerateBlockSyntax``/``LoopGenerateSyntax``/``IfGenerateSyntax`` (with ``inheritedGenNum`` on ``else if``)/``CaseGenerateSyntax`` (``t_gen_genblk``), and hoisted ``default disable iff`` across ``GenerateRegionSyntax`` in ``ElaborateScopeBehavior`` (``t_default_disable_iff_generate_iface``). Added 3 tests in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-260 | Wave 265 DPI-C Part 1 (compile-verified, tests deferred)

Added ``VoidTypespec`` for ``SyntaxKind.VoidType``, ``ElaborateDpiImport`` / ``ApplyDpiExport`` helpers (emitting ``VpiDPIPure``, ``VpiDPIContext``, ``VpiDPICIdentifier``, ``vfe.dpi_import.1``, ``vfe.dpi_export.1``, ``vfe.dpi_cname``, ``vfe.void_return.1``), and wired ``DPIImportSyntax`` / ``DPIExportSyntax`` in ``$unit`` (deferred export resolution for ``t_dpi_export_unpack``), modules/programs, and packages (exporting via ``pfuncNodes``). Added ``wave265_chandle_and_dpi_import_export`` and ``wave265_dpi_export_unpack`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-261 | Wave 266 DPI-C Part 2 (generate/interface scopes & open arrays) (compile-verified, tests deferred)

Extended ``DPIImportSyntax`` / ``DPIExportSyntax`` to ``ElaborateInterfacePrototype`` and ``ElaborateGenItem``, and updated ``BindFormalType`` to emit ``vfe.dpi_open_array.1`` for 1D/multi-dim unsized DPI formals and allow unpacked struct/union DPI formals without ``VFE_SEQUENCE_FORMAL``. Added ``wave266_dpi_scopes_and_open_arrays`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-262 | Wave 267 configurable replication limit (compile-verified, tests deferred)

Added ``ElaborationOptions.DefaultReplicationLimit`` (``VFE_REPLICATION_LIMIT``, default ``65536``) and ``ReplicationLimit``, CLI ``--replication-limit`` (bypassing cache when explicit), and ``VFE_REPLICATION_LIMIT`` enforcement in both ``MultipleConcatenationExpressionSyntax`` lowering and constant evaluation. Added ``wave267_replication_limit`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-263 | Wave 268 safe Verilator lint-suppression CLI flags (compile-verified, tests deferred)

Updated ``ParseCliOptions`` in ``csharp/src/Vfe.Cli/Program.cs`` to accept and ignore harmless ``-Wall`` and ``-Wno-<CODE>`` flags while keeping ``-Wno-fatal`` and ``-Wno-CONSTRAINTIGN`` rejected as ``VfeError.InvalidOption``. Added ``wave268_lint_flag_cli_acceptance`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-264 | Wave 269 positional/typed/replicated pattern comparisons (compile-verified, tests deferred)

Extended ``LowerPackedStructPatternNode`` for positional ``SimpleAssignmentPatternSyntax`` and ``TryLowerComparisonWithPattern`` for typed packed-struct comparisons, ``ReplicatedAssignmentPatternSyntax`` (``VpiMultiConcatOp`` inside ``VpiAssignmentPatternOp``), and ``ArrayTypespec.Elem_typespec`` fallback on arrays of packed structs (``t_assign_pattern_cmp``); confirmed ``TryLowerConstArraySelect`` already handles 1D constant array parameter slices (``t_unpacked_slice``). Added ``wave269_unpacked_array_cmp_and_const_slice`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-265 | Wave 270 virtual interface prototypes, sub-interfaces, and bind normalization (compile-verified, tests deferred)

Tagged uninstantiated prototype ``InterfaceInst``s with ``vfe.vif_proto.1`` and elaborated nested sub-interface ``HierarchyInstantiationSyntax`` children inside ``EmitInterfacePrototype`` (``t_interface_virtual_unused2``, ``t_interface_virtual_sub_iface``, ``t_interface_virtual_sub_iface_method``), and normalized ``bindEntries`` target matching for library/specialization prefixes and hierarchical suffixes (``t_virtual_interface_param_bind``, ``t_virtual_interface_gen_for_ref``). Added ``wave270_vif_unused_subiface_bind`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).


## VFE-M10-INTERVAL-266 | Wave 271 $typename bounded queue ranges and package/$unit enum prefixes (compile-verified, tests deferred)

Updated ``ResolveTypenameString`` in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Types.cs`` to inspect bounded ``VpiQueueArray`` ``Ranges`` (including ``maxIdx >= 0``) and propagate ``$unit::`` / ``pkg::`` ``hierPrefix`` into ``FormatEnum`` (``t_typename``). Added ``wave271_typename_and_plusargs`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-267 | Wave 272 single-member unpacked struct assignment patterns (compile-verified, tests deferred)

Updated ``AssignmentPatternExpressionSyntax`` lowering in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Expressions.cs`` to preserve an outer ``VpiAssignmentPatternOp`` wrapper for single-member unpacked structs whose sole field is an ``ArrayTypespec`` or ``StructTypespec`` (``t_queue_struct``, ``t_unpacked_str_pair``, ``t_class_null_struct``, ``t_union_unpacked``). Added ``wave272_union_real_and_mixed_struct_returns`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-268 | Wave 273 interface class extends typedefs and MemberAlias BFS (compile-verified, tests deferred)

Updated ``MemberAlias`` (worklist traversal over ``Class_typespecs`` for ``vfe.interface_class``) and ``ImplementsClause`` (inherit ``Typedefs``/``Params``/``Enums`` for ``interface class extends``, keeping ``implements`` non-inheriting) in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Classes.cs`` (``t_implements_typed``). Added ``wave273_class_typedefs_collision_unit_and_gen_class`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-269 | Wave 274 unpacked struct member streaming tag (compile-verified, tests deferred)

Extended the ``MemberAccessExpressionSyntax`` branch of ``IsStreamableUnpackedExpr`` in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Expressions.cs`` to match non-packed ``StructVar`` class fields and non-packed ``StructTypespec`` struct members so ``vfe.stream_unpacked.1`` is emitted consistently (``t_stream_unpacked_struct``, ``t_stream_bitqueue``). Added ``wave274_streaming_unpacked_arrays_and_structs`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-270 | Wave 275 block-local arrays, multi-dim fixed returns, ref ports, function-local params, concat/call selects, and interface array params (compile-verified, tests deferred)

Audited ``t_var_ref``, ``t_bitsel_concat``, ``t_param_func2``, and ``t_interface_parameter_access`` on HEAD: confirmed existing support for multi-dimensional ``VpiStaticArray`` ``AliasDims`` on function returns (``UhdmElaborator.Modules.cs``), ``TryInterfaceConstant`` on bound interface array ports (``UhdmElaborator.InterfaceTypes.cs``), ``VpiRef`` module/subroutine ports, and function-local ``parameter``/``localparam`` evaluation with ``CoerceParamBits``. Added permanent regression ``wave275_block_arrayvar_ref_and_multidim_return`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-271 | Wave 276 checker ports/wiring and $inferred_disable fallback (compile-verified, tests deferred)

Updated ``csharp/src/Vfe/Uhdm/UhdmElaborator.Modules.cs`` to elaborate checker ``PortList`` entries (with IEEE §17.2 direction/type inheritance), ``CheckerDataDeclarationSyntax`` members, and positional/named/wildcard/default port connections (``t_checker``). Updated ``UhdmElaborator.Expressions.cs`` and ``UhdmElaborator.ConstEval.cs`` to return ``1'b0`` / ``0L`` for ``$inferred_disable`` when no ``default disable iff`` is in scope (``t_assert_disable_count``). Added ``wave276_sva_inferred_disable_inside_case_and_checker`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-272 | Wave 277 const-eval unbased fill width and mixed unpacked+packed array query dims (compile-verified, tests deferred)

Updated ``csharp/src/Vfe/Uhdm/UhdmElaborator.ConstEval.cs`` to honor ``contextWidth`` for ``'0``/``'1`` in ``TryEvalConstBitsSlow`` (IEEE 1800-2023 §5.7.1) and to compute ``$dimensions`` / offset packed ``dimIdx`` accurately on unpacked arrays with packed dimensions (returning ``null`` when out of range). Added ``wave277_const_fn_return_and_packed_sysfunct`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-273 | Wave 278 replicated dynamic array patterns, 2D unpacked streaming, and negative-bound unpacked slices (compile-verified, tests deferred)

Audited ``vfe.pattern.repeat_one`` emission (``UhdmElaborator.Expressions.cs``) and negative-bound ``MakeRange`` signedness (``UhdmElaborator.ConstEval.cs``) on HEAD against ``t_stream_dynamic``, ``t_stream_integer_type``, ``t_stream_unpack``, and ``t_unpacked_slice_range``. Added ``wave278_streaming_repeat_and_negative_slice`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-274 | Wave 279 wreal declaration initializers as continuous net assignments (compile-verified, tests deferred)

Updated ``csharp/src/Vfe/Uhdm/UhdmElaborator.Modules.cs`` with ``IsWrealTypeSyntax`` and ``skipScalarInit`` on ``EmitSignalDecl`` so scalar ``wreal`` declarations with initializers emit continuous ``ContAssign`` nodes (``VpiNetDeclAssign = true``) instead of one-time startup ``RealVar.Expr`` initializers in module bodies and ``generate`` blocks (``t_vams_wreal``). Added ``wave279_wreal_cont_init_and_array_port`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-275 | Wave 280 virtual interface array formals and parameterized virtual interface specName parity (compile-verified, tests deferred)

Audited ``ElaborateSignature`` and ``FormatIfaceSpecName``/``EvalIfaceScopeParams`` on HEAD against ``t_interface_dearray``, ``t_interface_array_class_new``, and ``t_interface_virtual_param``. Added ``wave280_vif_dearray_and_param_iface`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-276 | Wave 281 Clsgen#(virtual PBus) and interface-owned class handle assignment (compile-verified, tests deferred)

Audited ``Clsgen #(virtual PBus)`` specialization and ``t.i.m = new`` lowering on HEAD against ``t_interface_virtual``, ``t_interface_virtual_inl``, and ``t_virtual_interface_method_sched``. Added ``wave281_vif_class_field_and_method_sched`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-277 | Wave 282 pure virtual automatic lifetime and gen-class/packed-struct/class-typedef locks (compile-verified, tests deferred)

Updated ``csharp/src/Vfe/Uhdm/UhdmElaborator.Classes.cs`` to allow ``automatic`` lifetime on ``pure virtual`` method prototypes while still rejecting ``static`` (IEEE 1800-2023 §8.21). Verified existing HEAD support for generate-scoped classes (``t_gen_class``), packed struct typedef outer dimensions (``t_class_packed``), and parameterized class unpacked struct typedef ``$size``/``$bits`` folding (``t_class_typedef``). Added ``wave282_gen_class_packed_and_typedef`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-278 | Wave 283 hierarchical array element slicing and basePdims fallback (compile-verified, tests deferred)

Updated ``HierarchicalArraySelect`` and ``LowerSelectorsOnDecl`` in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Expressions.cs`` so hierarchical array element accesses allow trailing packed bit/part-selects (e.g., ``i_memory.mem[0][7:0]``) and fall back to ``basePdims`` when ``scope.LookupDeclType(baseName)`` is null. Added ``wave283_hier_mem_slice_and_static_args`` in ``csharp/tests/Vfe.Tests/Program.cs`` locking ``t_param_mem_attr``, ``t_static_task_args``, ``t_func_complex_noinl``, and ``t_var_ref_noinline``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-279 | Wave 284 reject illegal method declarations inside covergroup bodies (compile-verified, tests deferred)

Added ``ValidateCovergroupMembers`` in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Classes.cs`` emitting ``VFE_COVERGROUP_METHOD`` for method declarations/prototypes inside ``covergroup`` bodies across ``$unit``, scoped module/generate blocks, and classes (``t_covergroup_func_override_bad``, ``t_covergroup_new_override_bad``). Added ``wave284_covergroup_illegal_methods`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-280 | Wave 285 net alias chain and generate-scope lowering lock (compile-verified, tests deferred)

Audited ``LowerNetAlias`` in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Modules.cs`` against 2-net/3+ net ``alias`` chains and generate-scoped aliases (``t_force_release_net_trace``, ``t_trace_timing1``). Added ``wave285_net_alias_chains`` in ``csharp/tests/Vfe.Tests/Program.cs`` locking positive chain/generate emission and ``VFE_UNSUPPORTED_NET_ALIAS`` rejection for mismatched-width and non-net aliases. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-281 | Wave 286 packed-vs-untyped real parameter lock and shortreal conversion tests (compile-verified, tests deferred)

Audited ``ResolveExplicitParamType`` and ``ElaborateBodyValueParam`` against ``t_math_yosys`` (``localparam [7:0] P1 = 123.45`` integral rounding vs untyped ``localparam P4 = 123.45`` real value) and ``t_math_shortreal`` (``$realtobits``/``$bitstoreal``/``$shortrealtobits``/``$bitstoshortreal``). Added ``wave286_real_param_and_shortreal`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-282 | Wave 287 virtual interface array member, proto array var, bind, and iface array param locks (compile-verified, tests deferred)

Audited ``CollectBindsInMembers`` in ``csharp/src/Vfe/Uhdm/UhdmElaborator.cs`` (runs across all ``moduleOrder`` definitions before top/child elaboration), ``EmitInterfacePrototype`` (emitting uninstantiated ``AllInterfaces`` including ``Array_vars``), and ``TryInterfaceConstant`` / ``CollectDottedPartsEval`` for constant-indexed interface-array port parameters (``t_interface_virtual``, ``t_interface_virtual_inl``, ``t_interface_virtual_unused2``, ``t_interface_parameter_access``, ``t_virtual_interface_param_bind``, ``t_virtual_interface_gen_for_ref``). Added ``wave287_vif_proto_bind_and_iface_array_params`` in ``csharp/tests/Vfe.Tests/Program.cs``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-283 | Wave 288 unpacked continuous concat replication, ArrayNet guard, and tristate locks (compile-verified, tests deferred)

Updated continuous-assignment lowering in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Modules.cs`` to accept ``ArrayNet`` in ``isFixed1dUnpackedTarget`` and preserve unflattened inner packed concats in ``MultipleConcatenationExpressionSyntax`` via ``QueueValues`` (``t_concat_unpack``). Added ``wave288_xhier_tri_and_cont_concat_unpack`` in ``csharp/tests/Vfe.Tests/Program.cs`` covering ``t_concat_unpack``, replicated unpacked concat, ``t_interface_tristate_plain_xhier``, and ``t_tri_pull01``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-284 | Wave 289 signed offset/stride constants on multi-dim packed IndexedPartSelect and array-query/type-param locks (compile-verified, tests deferred)

Updated multi-dim packed ``IndexedPartSelect`` lowering in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Expressions.cs`` to emit signed 32-bit ``r0``, ``elemW``, and ``elemW - 1`` constants (preventing silent zero-extension of narrow signed indices while preserving ``WrapSelfDetermined`` unsigned wrap). Added ``wave289_packed_sysfunct_type_param_and_select`` in ``csharp/tests/Vfe.Tests/Program.cs`` covering ``t_array_packed_sysfunct``, ``t_select_mul_extend``, ``t_type_param``, and ``t_select_plus``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-285 | Wave 290 $inferred_disable, per-scope genblk numbering, gate instance arrays, and signed5 locks (compile-verified, tests deferred)

Audited ``$inferred_disable`` (``UhdmElaborator.Expressions.cs`` / ``UhdmElaborator.Sva.cs``), per-scope ``parent.GenBlockCounter`` (superseding X514's global counter), and ``LowerPrimTermBit`` (comma-separated gate arrays with scalar broadcast) in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Modules.cs``. Added ``wave290_inferred_disable_genblk_and_signed5`` in ``csharp/tests/Vfe.Tests/Program.cs`` covering ``t_assert_disable_count``, ``t_gen_genblk`` / ``t_gen_genblk_noinl``, ``t_gate_array``, and ``t_math_signed5``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-286 | Wave 291 covergroup ClassDefn stub new() preservation, always @* process::self(), and vif event locks (compile-verified, tests deferred)

Audited ``DeclareScopedClasses`` in ``csharp/src/Vfe/Uhdm/UhdmElaborator.Classes.cs`` confirming covergroup declarations already emit ``ClassDefn`` stubs with ``new``/``sample``/``start``/``stop``/``set_inst_name``/``get_coverage``/``get_inst_coverage`` (preserving ``VFE_COVERGROUP_METHOD`` and ``wave257_covergroup_stub_and_tracing_off_attr`` rather than downgrading handles to scalar ``LogicVar``). Added ``wave291_covergroup_new_and_vif_sched`` in ``csharp/tests/Vfe.Tests/Program.cs`` covering ``t_assert_cover_off``, ``t_wait_iface_vif``, ``t_interface_virtual_sched_nba``, and ``t_interface_virtual_timing``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-287 | Wave 292 four-state packed range mapping, indexed part-select, and cast UHDM locks (compile-verified, tests deferred)

Added ``wave292_four_state_select_and_cast`` in ``csharp/tests/Vfe.Tests/Program.cs`` locking UHDM roundtrip metadata for ``[7:4]``, ``[0:7]``, and ``[-1:-4]`` bit/part/indexed-part reads and writes, 4-state ``X``/``Z`` literal casts, and multi-dim packed ``logic [7:0][30:0]`` selects. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-288 | Wave 293 real/shortreal/string/named-typedef cast const-fold fix and ConstBits.ToDouble() (compile-verified, tests deferred)

Added exact multi-word two's-complement ``ConstBits.ToDouble()`` in ``UhdmElaborator.ConstBits.cs`` (wired into ``EvalConstReal`` including ``$itor``) and guarded ``TryEvalConstBits`` ``CastExpressionSyntax`` in ``UhdmElaborator.ConstEval.cs`` so non-integral casts and ``NamedTypeSyntax`` typedef casts (e.g. ``real'(4'sb1111)``, ``real'(96'h...)``, ``bit_q_t'(4'he)``) are never mis-folded to truncated integers. Added ``wave293_real_and_typedef_cast_const_eval``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-289 | Wave 294 ANSI output net port initializers and unconnected_drive audit (compile-verified, tests deferred)

Emitted ``ContAssign`` driving ANSI ``output wire``/net port initializers in ``UhdmElaborator.Modules.cs`` (``t_var_tieout``) and verified ``unconnectedDriveByInst`` (commit ``53d2435``) binds ``pull0``/``pull1`` constants onto omitted ``VpiInput`` ports (``t_unconnected``). Added ``wave294_ansi_output_net_init_and_unconnected_drive``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-290 | Wave 295 IEEE %u/%z unformatted binary I/O and autoflush UHDM locks (compile-verified, tests deferred)

Added ``wave295_unformatted_uz_and_autoflush_locks`` in ``csharp/tests/Vfe.Tests/Program.cs`` locking ``$fwrite``/``$sformatf``/``$fscanf`` ``%u``/``%z`` elaboration (paired with native ``fmt_append_uz`` and ``--autoflush`` runtime support in ``VeloSim``). Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-291 | Wave 296 dynamic/queue ternary, NBA fixed-array slice store, and bounded queue UHDM locks (compile-verified, tests deferred)

Added ``wave296_dynamic_queue_ternary_and_bounded_queue`` locking dynamic/queue ternary, nonblocking ``a[1:3] <= b[0:2]``, and ``int qi[$:5]`` ``[0:5]`` range emission (IEEE 1800-2023 §7.10.1 vs ``t_queue_slice.v:131``). Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-292 | Wave 297 class/method name collision and class member event trigger UHDM locks (compile-verified, tests deferred)

Confirmed ``ClassReceiver`` resolves class qualifiers via ``LookupTypedef`` (avoiding collision with sibling method names such as ``setup_coefficients()``). Added ``wave297_class_method_name_collision_and_event_trigger`` locking class-only ``t_class_reference_name_colision`` and ``always @(drv.my_event)`` / ``@(drv.my_event or sig)`` UHDM emission. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-293 | Wave 298 $unit-in-package, interface array port params, and mixed-record queue locks (compile-verified, tests deferred)

Added ``wave298_pkg_unit_iface_array_param_and_struct_queues`` locking ``t_package_using_dollar_unit`` (distinct ``Actual_group`` targets for ``my_pkg::my_class_a`` vs ``overwriting_pkg::my_class_a``), ``t_interface_parameter_access`` (folded ``intf_array[0].FOO``/``BAR``), and ``t_queue_struct`` (``bar.b.push_back(i)`` and ``q[0].v++``). Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-294 | Wave 299 IEEE language specs, keyword scoping, and safe CLI warning/define flags (compile-verified, tests deferred)

Added ``LexerFacts.ParseLanguageSpec`` (9 IEEE standards), wired ``--language``/``-language`` into ``PreprocessorOptions.InitialKeywordVersion`` in ``Vfe.Cli/Program.cs``, added ``--Wall``/``-Wpedantic``/``--Wpedantic``/``--Wno-*`` (still rejecting ``fatal`` and ``CONSTRAINTIGN``)/``-Wwarn-*``/``--Wwarn-*``/``--D``, and added ``wave299_language_versions_and_cli_options``. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## VFE-M10-INTERVAL-295 | Wave 300 M10 consolidation lock across Waves 278-300 (INTERVAL-273..295, compile-verified, tests deferred)

Added ``wave300_m10_consolidation_lock`` consolidating Waves 278–300 (``VFE-M10-INTERVAL-273..295``): replicated dynamic patterns, ``wreal`` initializers, virtual interface arrays & interface-owned ``ClassVar``, pure virtual automatic lifetimes, covergroup illegal method rejection, net alias chains, multi-dim packed indexed part-selects, ``inferred_disable``/per-scope ``genblk``/gate arrays, covergroup stubs & ``process::self()``, 4-state packed range mapping, ``ConstBits.ToDouble()``/typedef casts, ANSI ``output wire`` initializers, ``%u``/``%z`` binary I/O, bounded queues (IEEE §7.10.1), class/method name collision & member events, ``$unit``-in-package/interface-array-params/struct queues, and 9 IEEE language specs / safe CLI flags. Compile-only verification passed (``dotnet build -c Release --no-restore``, exit ``0``, ``0 Warning(s), 0 Error(s)``); runtime tests and Inventory Y deferred per user direction. C++ and Rust parity tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## Case directives, computed cycle delays and pragma placement

- The CLI accepts a Verilator configuration file (`.vlt`) whose `full_case` and `parallel_case` directives name a file and optional lines. They act like the synthesis comments. Any other directive that could change results is refused.
- A `// synopsys full_case` comment is also found when a compiler directive follows it.
- Bounds of `##` and `##[a:b]` are folded, so `##(1+2)` and `##N` reach the reader as constants.

C++ and Rust parity is deferred and tracked under [issue 58](https://github.com/jeffadickson/velosim-frontend/issues/58).
