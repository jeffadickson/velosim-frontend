# C++ (`cpp/`) and Rust (`rust/`) Frontend Parity Plan

**Repository:** `jeffadickson/velosim-frontend` (branch `codex/m10-completion`)  
**Companion Consumer:** `jeffadickson/VeloSim` (branch `codex/m10-completion`)  
**Master Parity Issue:** `jeffadickson/velosim-frontend#58` (plus open issues `#1`–`#57`)  
**Status:** Planning deliverable — C++ and Rust remain intentionally paused until explicitly re-authorized; C# (`csharp/`) remains the active M10 target.

---

## 1. Executive Baseline & Scope of Divergence

Work on the C++ (`cpp/`) and Rust (`rust/`) frontend ports paused after commit `58cce485008f704f573bf16e904fb2d1de18c3ee` (`2026-12-15`, *"Lower signed decimal field exclusions across all three inline constraint writers"*, corresponding to `VFE-M10-INTERVAL-016` / `VFE-M10-INTERVAL-017`) so engineering effort could focus exclusively on completing Milestone 10 semantics in `csharp/`.

Since `58cce485`, the repository has advanced solely on `csharp/` and M10 documentation/qualification:

| Metric | `csharp/` (Reference) | `cpp/` | `rust/` |
| :--- | :--- | :--- | :--- |
| Verified Baseline Commit (`codex/m10-completion`) | `c647185b29bf6dd584f7959b04905a714ceb8f17` (`VFE-M10-INTERVAL-229`) | Paused at `58cce485008f704f573bf16e904fb2d1de18c3ee` | Paused at `58cce485008f704f573bf16e904fb2d1de18c3ee` |
| Commits Ahead of Pause (`58cce485` → `c647185b`) | **199 commits** | 0 parity commits | 0 parity commits |
| Elaborator Source Structure | **35 files, 27,721 lines** (`UhdmElaborator*.cs`) | **1 file, 15,736 lines** (`elaborator.cpp`) | **1 file, 14,140 lines** (`elaborator.rs`) |
| Unique `vfe.*` Wire Attribute Tokens | **117** | **36** | **15** |
| `VFE_*` Diagnostic Codes | **95** | **34** | **9** |
| Shared Schema & Wire (`data/`, `scripts/`, `CapnpWire`, `UhdmSchema`, `UhdmVpi`) | **0 diffs** since `58cce485` | **0 diffs** since `58cce485` | **0 diffs** since `58cce485` |
| Syntax / Parser / Preprocessor / CLI Changes (`Parsing/`, `Syntax/`, `Vfe.Cli/`) | Updated (`3bab6fb`, `19701cd`, `b20261e`, `ca2629c`, `c647185`) | Paused at `58cce485` | Paused at `58cce485` |
| `UhdmGraph` Deltas | `+55/-5` (`RemoveListRef`, `ParameterDisplays`, `ConstantDisplays`, `ProtectedNames`) | Paused at `58cce485` | Paused at `58cce485` |
| External Dependencies | Zero third-party deps (`.NET 11` / `C# 15`; fuzz runner uses `CsCheck` / Hedgehog test harness) | Zero external deps (`C++26`, `-fcontracts`, `-march=native`, `-Wall -Wextra -Wpedantic`) | Zero `[dependencies]` / `[dev-dependencies]` (Rust `edition = "2024"`) |
| Existing Local Test Baseline | 324 unit + 197 `ClassConstraintTests` + `VFE_FUZZ_ITER=256` (pre-Waves 228–229; 60.27% line / 48.59% branch coverage) | 72 CTests (`vfe_cpp_tests`) | 62 `cargo test` checks |

### Tracked Backlog & Companion Baseline

- **`M10-requirements.sdoc`**: Contains **212** `VFE-M10-INTERVAL-*` requirements spanning `015`–`229` (`146`–`229` added after the pause alongside domain requirements `VFE-M10-CLASS-001` through `VFE-M10-IFACE-ALIAS-002`).
- **GitHub Issue Tracker (`jeffadickson/velosim-frontend`)**: **58 open issues**:
  - **`#1`–`#22`**: Early M10 C#/Rust parity items covering class inheritance, nested classes, constructors, interface classes, associative arrays, container returns, function storage, multidimensional bounds, modport aliases, and specialized interface/class member types.
  - **`#23`–`#57`**: Pre-pause parity gaps where Rust (and parts of C++) already diverged prior to `58cce485` (array constraints, `randsequence`, `std::randomize`, `inside`, `vfe.dist.1`–`4`, procedural net writes `#36`, dependent typedefs `#41`, constant string functions `#42`, macro/include delay text `#47`, bounded/nested queues `#48`–`#51`, enum/signed/inline/`local::`/implicit `randomize` `#52`–`#57`).
  - **`#58`**: Master deferred C++/Rust parity tracker capturing `VFE-M10-INTERVAL-017` through `VFE-M10-INTERVAL-229` (**170 comments** as of `c647185b`).
- **`VeloSim` Baseline**: `d17e4540361c28edee0f2beb7296ec1dc69ac31b` (`VSIM-M10-QUAL-391`). Native integration lives in `VeloSim/CMakeLists.txt` (`VELOSIM_BUILD_COMPILER`, `VELOSIM_VFE_CPP_DIR`, `vfe_cpp_tests`) for direct C++ frontend linking (`velosim_cc`), alongside the packed UHDM reader/codegen pipeline used by `compiler_csharp_packed`.

### Non-Negotiable Architecture & Policy Invariants

1. **Zero-dependency frontends**: `cpp/` (`C++26`) and `rust/` (`edition = "2024"`) must remain completely self-contained with zero external crate/library dependencies.
2. **Identical UHDM wire format**: All three frontends emit the pinned 231-class / 208-factory Cap'n Proto UHDM representation (`data/uhdm_schema.txt`, `data/uhdm_vpi.txt`, 471 VPI/SV-VPI/UHDM constants, 209 `UhdmObjectType` values). Do not break wire compatibility.
3. **Strict two-state and four-state mode fidelity**: Frontends must preserve exact elaboration metadata, X/Z distinctions, types, lifetimes, and source locations so `VeloSim`'s two-state and four-state modes remain distinct and never silently substitute one mode for another.
4. **Honest failure and independent semantic soundness**: Maintain source locations and matching `VFE_*` machine-readable diagnostics; never weaken diagnostics, omit statements, fabricate zero values, introduce test-name-specific logic, or reduce the 2,238-driver regression denominator.
5. **Dual-repo synchronization**: Update `M10-requirements.sdoc`, `M10-qualification.md`, `VeloSim/docs/m10-compatibility.md`, and issue `#58` per phase, using C# (`vfe-cs`) only as the parity baseline while verifying independently against Verilator v5.050 (`848d926ebd4addacacd294dc84e35d9d4ae8078c`), Surelog (`09a23194`), UHDM, Slang (`1130e4d42` / 12.2.0), Icarus Verilog (`12.0`), and `sv-tests`.

---

## 2. Execution Order & Modularization Strategy

### Why `cpp/` Goes First (Within Each Phase or Milestone Sweep), Followed by `rust/`

1. **`cpp/` unlocks `VeloSim`'s direct compiler (`velosim_cc`)**: Updating `cpp/` first allows immediate dual verification of C++ emitted `.uhdm` graphs **both** through `VeloSim`'s packed UHDM path and through `velosim_cc` direct C++ API consumption (`VELOSIM_BUILD_COMPILER` / `VELOSIM_VFE_CPP_DIR`), isolating frontend bugs from reader/codegen bugs.
2. **3-way oracle diffing (`vfe-cs` → `vfe-cpp` → `vfe-rs`)**: Once Phase 0 establishes structural packed-`.uhdm` and diagnostic JSON diffing, every unit/fuzz test in `csharp/` acts as an immediate machine-checked oracle for `cpp/` first and `rust/` second.
3. **Monolithic elaborator decomposition comes first (Phase 0)**:
   - `csharp/` scaled cleanly to 27,721 lines because `UhdmElaborator` is factored across **35 partial files**.
   - `cpp/src/uhdm/elaborator.cpp` (15,736 lines in 1 TU) and `rust/src/uhdm/elaborator.rs` (14,140 lines in 1 module) will cause severe incremental compile bottlenecks in C++26 (`-fcontracts -O3`) and borrow-checker contention over `&mut Elaborator` in Rust if features are added directly into monolithic files.
   - Splitting both elaborators into matching domain submodules **before** landing Phases 1–7 keeps builds fast, diffs reviewable, and ownership boundaries explicit (separate symbol tables, type interner, scope stack, constraint builder, and graph builder).

---

## 3. Port File Mapping (`csharp/` → `cpp/` → `rust/`)

| Functional Layer | `csharp/` (Reference) | `cpp/` Target | `rust/` Target |
| :--- | :--- | :--- | :--- |
| Build & Configuration | `Vfe.csproj`, CLI project | `cpp/CMakeLists.txt` | `rust/Cargo.toml` |
| CLI Driver | `csharp/src/Vfe.Cli/Program.cs` | `cpp/include/vfe/cli/`, `cpp/src/cli/main.cpp` | `rust/src/bin/vfe-rs.rs` |
| Shared Schema & Codegen | `data/{uhdm_schema.txt,uhdm_vpi.txt,...}`, `scripts/gen_csharp.py`, `scripts/gen_uhdm.py` | `scripts/gen_cpp.py`, `scripts/gen_uhdm.py` | `scripts/gen_rust.py`, `scripts/gen_uhdm.py` |
| Lexer, Preprocessor & Text | `csharp/src/Vfe/{Text,Parsing}/Preprocessor.cs`, `Parser*.cs` | `cpp/{include/vfe,src}/{text,parsing}/` | `rust/src/{text,parsing}/` |
| Syntax CST & Metadata | `csharp/src/Vfe/Syntax/AllSyntax.g.cs`, `ParserMetadata.cs` | `cpp/{include/vfe,src}/syntax/` (via `gen_cpp.py`) | `rust/src/syntax/` (via `gen_rust.py`) |
| Diagnostics & Error Codes | `csharp/src/Vfe/Diagnostics/` | `cpp/{include/vfe,src}/diagnostics/` | `rust/src/diagnostics/` |
| Numerics & Widths | `csharp/src/Vfe/Numeric/` | `cpp/{include/vfe,src}/numeric/` | `rust/src/numeric/` |
| Cap'n Proto Wire & VPI Tables | `CapnpWire.cs`, `UhdmSchema.g.cs`, `UhdmVpi.g.cs` | `capnp_wire.cpp`, `uhdm_schema.g.cpp`, `include/vfe/uhdm/` | `src/uhdm/{capnp_wire.rs,schema.rs,vpi.rs}` |
| UHDM Graph, Cache & Protection | `UhdmGraph.cs`, `UhdmBuildCache.cs`, `ProtectedNames.cs` | `uhdm_graph.cpp`, `build_cache.cpp`, plus new `protected_names.{hpp,cpp}` | `src/uhdm/{graph.rs,build_cache.rs}`, plus new `protected_names.rs` |
| Elaborator Core & Domains | `UhdmElaborator.cs` + 34 partial `.cs` files (incl. `UhdmElaborator.Statements.cs`) | `cpp/src/uhdm/elaborator*.cpp` (split from `elaborator.cpp`) + `include/vfe/uhdm/elaborator*.hpp` | `rust/src/uhdm/elaborator/{mod.rs,...}` (split from `elaborator.rs`) |
| Unit, Property & Differential Tests | `csharp/tests/Vfe.Tests/Program.cs`, `csharp/tests/Vfe.FuzzTests/{ClassConstraintTests,ContinuousFuzzCampaignTests,CsCheckFuzzTests,FuzzConfig,HedgehogFuzzTests,SvGrammarGen,UhdmInteropTests}.cs` | `cpp/tests/{test_main.cpp,{array_constraint,constraint,inline_constraint,sequence}_fuzz.cpp}` + new CTest suites | `rust/tests/{differential_tests,lexer_tests,parser_tests,preprocessor_tests,uhdm_tests}.rs` + new property/UHDM suites |

---

## 4. Phased Implementation Roadmap

### Phase 0: Parity Harness & Elaborator Modularization

- **Target Issues / Intervals**: Prerequisite infrastructure across `#1`–`#58` (`VFE-M10-INTERVAL-017`–`229`).
- **C# Reference Files**: `UhdmElaborator.cs` + 34 partial `.cs` files; `csharp/tests/Vfe.FuzzTests/UhdmInteropTests.cs`; `VeloSim/tools/M10Qualification/`.
- **C++ Implementation Items**:
  - Split `cpp/src/uhdm/elaborator.cpp` (15,736 lines) into cohesive compilation units aligned with `csharp/` domains (core/scopes, types/packed layouts, classes/interfaces, modports/packages, statements/forks/lifetimes, arrays/collections/strings, constraints/randomization, timing/assertions, constants/folding).
  - Keep `cpp/CMakeLists.txt` C++26 flags (`-fcontracts`, `-march=native`, `-Wall -Wextra -Wpedantic`) and verify `VeloSim` `vfe_cpp` integration (`VELOSIM_BUILD_COMPILER`, `VELOSIM_VFE_CPP_DIR`).
- **Rust Implementation Items**:
  - Convert `rust/src/uhdm/elaborator.rs` (14,140 lines) into `rust/src/uhdm/elaborator/mod.rs` plus domain submodules, factoring shared mutable state cleanly so Rust sub-borrows compile without lifetime hacks.
  - Extend `rust/tests/differential_tests.rs` (and add an equivalent C++ test tool) to compare packed `.uhdm` graphs (factories, VPI properties, references, `vfe.*` attributes) and JSON diagnostics (`VFE_*` codes, severities, spans) against `vfe-cs` across corpus fixtures.
- **`vfe.*` Attributes & `VFE_*` Diagnostics**: Establish automated diff reporting comparing emitted `vfe.*` and `VFE_*` sets against C#'s 117 `vfe.*` tokens and 95 `VFE_*` codes.
- **Phase Gate & Acceptance Criteria**:
  - Clean refactor commit with **zero behavioral regressions**: `vfe_cpp_tests` (72/72 CTests) and `cargo test` (62/62 checks) pass bit-for-bit on existing baseline fixtures before any semantic changes land.
  - 3-way `.uhdm` + diagnostic comparator runs automatically and fails on structural mismatches.

---

### Phase 1: Schema Generator Alignment, Parser/Preprocessor/CLI & UHDM Graph Core

- **Target Issues / Intervals**: `#47`, `VFE-M10-INTERVAL-017`–`229` syntax/CLI deltas (`3bab6fb`, `19701cd`, `b20261e`, `ca2629c`, `c647185` / `VFE-M10-INTERVAL-228`–`229`).
- **C# Reference Files**:
  - `csharp/src/Vfe.Cli/Program.cs`
  - `csharp/src/Vfe/Parsing/{Parser.cs,ParserBase.cs,Parser.Expressions.cs,Parser.Members.cs,Parser.Statements.cs,ParserMetadata.cs,Preprocessor.cs}`
  - `csharp/src/Vfe/Syntax/AllSyntax.g.cs`
  - `csharp/src/Vfe/Uhdm/{UhdmGraph.cs,UhdmBuildCache.cs,ProtectedNames.cs}`
- **C++ & Rust Implementation Items**:
  - **Fix generator drift from `ca2629c`**: Promote the direct `AssertionItemPortSyntax.VarKeyword` edit (and compatibility constructor overload) out of `AllSyntax.g.cs` back into `data/` schema definitions and `scripts/gen_{cpp,rust,csharp}.py`, then regenerate CST files for all three ports so `data/` remains the single source of truth.
  - Port all `Parsing/` and `Preprocessor` deltas from `3bab6fb`, `19701cd`, `b20261e`, `ca2629c`, and `c647185`, including `#47` macro/include delay text handling and span preservation.
  - Port CLI flags and output/protection options from `csharp/src/Vfe.Cli/Program.cs` to `cpp/src/cli/main.cpp` and `rust/src/bin/vfe-rs.rs`.
  - Port `UhdmGraph.cs` (`+55/-5`) additions to `uhdm_graph.cpp` and `graph.rs`: `RemoveListRef`, `ParameterDisplays`, `ConstantDisplays`, and `ProtectedNames` (`ToIdentifierProtectedBytes` / `TrySaveProtected`), plus audit build-cache replay in `build_cache.cpp` and `build_cache.rs` alongside `UhdmBuildCache.cs` (`ParameterDisplays` / `ConstantDisplays` replay behavior).
- **`vfe.*` Attributes & `VFE_*` Diagnostics**:
  - `vfe.cache.v1`, `vfe.redacted.1`
  - `VFE_PROTECT_KEY`
- **Phase Gate & Acceptance Criteria**:
  - `scripts/gen_{cpp,rust,csharp}.py` and `scripts/gen_uhdm.py` run cleanly with zero manual post-edits in generated files.
  - Bit-identical CST token/node structures and CLI exit codes/outputs across `vfe-cs`, `vfe-cpp`, and `vfe-rs` on parser/preprocessor/protected-name test suites.
  - Malformed protected-key and malformed-syntax negative tests fail with `VFE_PROTECT_KEY` and identical parse diagnostics.

---

### Phase 2: Scopes, Storage Lifetimes, Procedures, Functions, Events & Named Forks

- **Target Issues / Intervals**: `#1`–`#22` (function storage & lifetime items), `#36` (procedural net writes), Priority A named forks & declaration lifetimes, `QUAL-382` return lifetime alignment, `VFE-M10-INTERVAL-017`–`229`.
- **C# Reference Files**: `UhdmElaborator.Statements.cs` and matching declaration/function/event/scope partial `.cs` files in `csharp/src/Vfe/Uhdm/`.
- **C++ & Rust Implementation Items**:
  - Replace partial/guarded assumptions behind `VFE_UHDM_FORK_JOIN_MODES=1`, `VFE_UHDM_FORK_CONTROLS=1`, and `VFE_UHDM_METHOD_LOCAL_LIFETIME=1` with complete elaboration parity in both `cpp/` and `rust/`.
  - Implement named fork lexical scopes (`NamedFork`, `VpiJoinType` for `join`, `join_any`, `join_none`), pre-spawn declaration initialization, automatic vs explicit `static` storage inside named blocks and loop activations, `disable <named_block>`, `disable fork`, and hierarchical references into named block variables (never rewriting named forks into anonymous forks).
  - Implement explicit `static` local variables (`vfe.static_local.1`), implicit static function return storage (`vfe.static_result.1` per `QUAL-382` / Slang lifetime rules), resolution of return signatures for later-declared functions, constant-expression evaluation contexts (`vfe.pure_method.1`), `#42` constant string functions, and rejection of tasks invoked as functions (`VFE_TASK_AS_FUNCTION`).
  - Prevent incorrect scalar constant folding while preserving side effects and initialization on every activation.
  - Implement procedural net write rejection (`#36`), malformed `force` detection (`VFE_MALFORMED_FORCE`), `program` and `process` (`process::self`) lowering, and event trigger / `wait_order` / null-event semantics (`t_disable*`, `t_fork_label_timing`, `t_unroll_automatic_task_fork`, `t_var_init_static_automatic`, `t_func_automatic_clear`, `t_mod_automatic`, `t_func_return_init`).
- **`vfe.*` Attributes & `VFE_*` Diagnostics**:
  - `vfe.static_local.1`, `vfe.static_result.1`, `vfe.pure_method.1`, `vfe.program.1`, `vfe.process.1`, `vfe.process.self`, `vfe.event.init.1`, `vfe.event.init_null.1`, `vfe.event.nbtrigger`, `vfe.event.nbtrigger_ev`, `vfe.event.trigger`, `vfe.event.wait_order`
  - `VFE_TASK_AS_FUNCTION`, `VFE_MALFORMED_FORCE`, `VFE_PROCESS_SELF`, `VFE_UNSUPPORTED_EVENT_TRIGGER` (align with C#)
- **Phase Gate & Acceptance Criteria**:
  - `.uhdm` graphs emitted by `vfe-cpp` and `vfe-rs` match `vfe-cs` on named-fork scopes, automatic loop variables, static locals, implicit return storage, and event triggers.
  - Focused `VeloSim` simulations for `t_disable*`, `t_fork_label_timing`, `t_unroll_automatic_task_fork`, `t_var_init_static_automatic`, `t_func_automatic_clear`, `t_mod_automatic`, `t_func_return_init` match C# outcomes across both `velosim_cc` and packed UHDM paths.

---

### Phase 3: Classes, Inheritance, Constructors, Interface Classes & Object Identity

- **Target Issues / Intervals**: `#1`–`#22` (class inheritance, nested classes, constructors, interface classes, specialized class member types), `VFE-M10-CLASS-001`.., `VFE-M10-INTERVAL-017`–`229`.
- **C# Reference Files**: Class/object elaboration partial `.cs` files in `csharp/src/Vfe/Uhdm/`.
- **C++ & Rust Implementation Items**:
  - Unify class hierarchy elaboration, cycle detection (`VFE_INHERITANCE_CYCLE`), forward/incomplete class resolution (`vfe.incomplete_class`), nested classes, parameterized class specializations, and interface classes (`vfe.interface_class`) across C++ and Rust (note Rust currently lacks `vfe.interface_class` and class parity).
  - Align `extern` method out-of-block lookup (`VFE_EXTERN`), constructor argument resolution (`VFE_UNSUPPORTED_CTOR_ARGUMENT` parity), super/chained constructors, `$typename` (`vfe.typename.1`), and handle-slot / object-graph pinning (`vfe.object.field.1`, `vfe.object.selection.1`, `vfe.object_graph.1`, `vfe.object_pins.1`, `vfe.handle_slot.1`, `vfe.handle_members.1`, `vfe.handle_foreach.1`, `vfe.fixed_objects.1`).
  - Ensure class member projections preserve handle identity rather than copying fields prematurely.
- **`vfe.*` Attributes & `VFE_*` Diagnostics**:
  - `vfe.incomplete_class`, `vfe.interface_class`, `vfe.object.field.1`, `vfe.object.selection.1`, `vfe.object_graph.1`, `vfe.object_pins.1`, `vfe.handle_slot.1`, `vfe.handle_members.1`, `vfe.handle_foreach.1`, `vfe.fixed_objects.1`, `vfe.typename.1`
  - `VFE_INHERITANCE_CYCLE`, `VFE_CLASS_*`, `VFE_EXTERN`, `VFE_UNSUPPORTED_CTOR_ARGUMENT`
- **Phase Gate & Acceptance Criteria**:
  - Full `.uhdm` parity with `vfe-cs` on `ClassConstraintTests` OO fixtures and inheritance/interface-class tests; malformed inheritance cycles fail cleanly with `VFE_INHERITANCE_CYCLE`.

---

### Phase 4: Interfaces, Modports, Packages, Parameters & Packed/Struct Layouts

- **Target Issues / Intervals**: `#1`–`#22` (modport aliases, specialized interface member types), `#41` (dependent typedefs), `VFE-M10-IFACE-ALIAS-002`, `VFE-M10-INTERVAL-017`–`229`.
- **C# Reference Files**: Interface/modport/package/type/struct elaboration partial `.cs` files in `csharp/src/Vfe/Uhdm/`.
- **C++ & Rust Implementation Items**:
  - Implement modport aliases, modport expressions (`VFE_MODPORT_EXPRESSION`), virtual interface modport references (`vfe.vif_modport.1`), and specialized interface member resolution (`VFE_GENERIC_INTERFACE`, `VFE_INTERFACE_*`, `VFE_MODPORT_*`).
  - Implement dependent typedef elaboration (`#41`), package/import ambiguity checks (`VFE_AMBIGUOUS_IMPORT`, `VFE_PACKAGE_*`), string parameter rules (`VFE_UNSUPPORTED_STRING_PARAMETER` alignment), and parameter/constant display tracking.
  - Port packed/unpacked struct value lowering (`vfe.struct_value.1`), scalar layout & alignment (`vfe.scalar_layout.1`, `vfe.alignment.1`), packed set & nested packed record selection beyond 64 bits (`vfe.packed_set.1`, `vfe.record_columns.1`, `vfe.record_sequence.1`, `VFE_PACKED_*`, `VFE_RECORD_*`).
- **`vfe.*` Attributes & `VFE_*` Diagnostics**:
  - `vfe.vif_modport.1`, `vfe.struct_value.1`, `vfe.scalar_layout.1`, `vfe.alignment.1`, `vfe.packed_set.1`, `vfe.record_columns.1`, `vfe.record_sequence.1`
  - `VFE_AMBIGUOUS_IMPORT`, `VFE_GENERIC_INTERFACE`, `VFE_INTERFACE_*`, `VFE_MODPORT_*`, `VFE_MODPORT_EXPRESSION`, `VFE_PACKAGE_*`, `VFE_PACKED_*`, `VFE_RECORD_*`
- **Phase Gate & Acceptance Criteria**:
  - Rust and C++ match C# on nested >64-bit packed record selections, dependent typedefs (`#41`), modport aliases (`VFE-M10-IFACE-ALIAS-002`), and ambiguous-import rejection.

---

### Phase 5: Arrays, Associative Maps, Queues, Strings, Patterns & Streaming

- **Target Issues / Intervals**: `#1`–`#22` (associative arrays, container returns, multidimensional bounds), `#48`–`#51` (bounded & nested queues), `VFE-M10-INTERVAL-017`–`229` (`t_queue_method`, `t_array_query_with`, `t_inside3`, `t_inside_dyn`, `t_inside_queue_elem`, `t_with`).
- **C# Reference Files**: Array, queue, associative map, string, pattern, and streaming partial `.cs` files in `csharp/src/Vfe/Uhdm/`.
- **C++ & Rust Implementation Items**:
  - Replace C++'s legacy `vfe.bounded_queue.1` with C#'s `vfe.queue_bounds.1`, and implement full queue/bounded-queue/nested-queue bounds and methods in Rust (`#48`–`#51`).
  - Implement dynamic & fixed array declaration initializers, multidimensional array bounds, typed associative array keys & returns, wildcard (`[*]`) associative array returns, and array declaration calls before callee body lowering.
  - Implement string iterator projections/normalization (`vfe.string_axes.1`, `vfe.string_record.1`), assignment patterns (`vfe.pattern.positional.1`, `vfe.pattern.repeat_one`, `VFE_FIXED_PATTERN`), iterator projections (`unique`, `unique_index` with projected keys, `with`), `vfe.array.*` annotations, paired keys, reduction pins, and unpacked/ranged streaming operators (`vfe.stream_unpacked.1`, `vfe.stream.with_range`, `VFE_STREAM_SLICE`).
- **`vfe.*` Attributes & `VFE_*` Diagnostics**:
  - `vfe.array.`, `vfe.array.each`, `vfe.array.key`, `vfe.array.key_diff`, `vfe.array.key_sum`, `vfe.array.map_pin`, `vfe.array.size`, `vfe.queue_bounds.1` (superseding `vfe.bounded_queue.1`), `vfe.element_order.1`, `vfe.paired_key.1`, `vfe.paired_key.2`, `vfe.pattern.positional.1`, `vfe.pattern.repeat_one`, `vfe.reduction_pin.1`, `vfe.stream_unpacked.1`, `vfe.stream.with_range`, `vfe.string_axes.1`, `vfe.string_record.1`, `vfe.unique0.1`, `vfe.unique_array.1`, `vfe.unique_elements.1`
  - `VFE_ARRAY_*`, `VFE_ENUM_METHOD`, `VFE_FIXED_PATTERN`, `VFE_MAP_RESULT_TYPE`, `VFE_SEQUENCE_*`, `VFE_STREAM_SLICE`, `VFE_TEXT_ARRAY_INDEX`
- **Phase Gate & Acceptance Criteria**:
  - Recovered simulation fixtures (`t_array_query_with`, `t_inside3`, `t_inside_dyn`, `t_inside_queue_elem`, `t_with`, `t_queue_method`) emit parity `.uhdm` graphs across all three frontends and simulate cleanly through `VeloSim`.

---

### Phase 6: Constrained Randomization, Distributions, IPC Objects & `randsequence`

- **Target Issues / Intervals**: `#23`–`#57` randomization parity gaps (`#52`–`#57` enum/signed/inline/`local::`/implicit `randomize`), `#58`, `QUAL-239`, `QUAL-309`, `VFE-M10-INTERVAL-017`–`229`.
- **C# Reference Files**: Constraint/randomization/IPC partial `.cs` files in `csharp/src/Vfe/Uhdm/`, plus `csharp/tests/Vfe.FuzzTests/{ClassConstraintTests,CsCheckFuzzTests,HedgehogFuzzTests,SvGrammarGen}.cs`.
- **C++ & Rust Implementation Items**:
  - Align C++ legacy `vfe.dist.1` / `vfe.unsolved_constraint` with C#'s full constraint lowering vocabulary (`vfe.dist.5`, `vfe.dist.bundle.1`, `vfe.dist.members`, `vfe.ordered_dist.{1,2}`, `vfe.soft_intervals.4`, `vfe.soft_pins.1`), and build Rust up from its 15-attribute baseline to complete 117-attribute parity.
  - Implement all missing interval/domain/pin lowering rules: sparse tables (`vfe.sparse.1.`, `vfe.sparse_rows.1`), hard interval variants (`vfe.hard_intervals.{1,3..9}`), bit/word predicates, bounded power, shift limits, solve-before chains (`vfe.solve_chain.1`), guarded trees, row domains, scoped/equality choices, pure constraints, `std::randomize` modes (`vfe.std.{empty.1,fixed.1,free.1,guarded.1,joint.1,joint.2,randomize.1,randomize.2}`), mailbox/semaphore lowering (`vfe.mailbox.1`, `vfe.semaphore.1`), and `randsequence` guards (`VFE_RS_GUARD`).
  - Keep solver satisfiability and randomized model selection strictly separated (`QUAL-239`, `QUAL-309`), and maintain honest unsupported diagnostics matching C# (including invalid source/diagnostic cases in `t_randomize_*_unsup*`).
- **`vfe.*` Attributes & `VFE_*` Diagnostics**:
  - `vfe.bit_predicate.1`, `vfe.bounded_power.1`, `vfe.check_only.1`, `vfe.dist.`, `vfe.dist.2`–`5`, `vfe.dist.bundle.1`, `vfe.dist.each`, `vfe.dist.foreach.`, `vfe.dist.members`, `vfe.dist.range`, `vfe.empty_constraint.1`, `vfe.equality_choice.1`, `vfe.field_order.{1,2,3}`, `vfe.fixed_axis.1`, `vfe.fixed_sequence.1`, `vfe.function_bounds.1`, `vfe.grid.1`, `vfe.guarded_pin.1`, `vfe.guard_tree.1`, `vfe.hard_intervals.{1,3..9}`, `vfe.implicit_constraint.1`, `vfe.mailbox.1`, `vfe.member_bounds.1`, `vfe.member_domains.1`, `vfe.ordered_dist.{1,2}`, `vfe.pure_constraint.1`, `vfe.random_fields`, `vfe.row_domain.1`, `vfe.scoped_equality.1`, `vfe.semaphore.1`, `vfe.shift_limit.1`, `vfe.soft_intervals.4`, `vfe.soft_pins.1`, `vfe.solve_chain.1`, `vfe.sparse.1.`, `vfe.sparse_rows.1`, `vfe.state_pins.1`, `vfe.std.*`, `vfe.unbounded_sequence.1`, `vfe.unsigned_bounds.1`, `vfe.word_predicates.1`
  - `VFE_CONSTRAINT_ARRAY_LIMIT`, `VFE_RS_GUARD`, `VFE_UNSUPPORTED_RAND_ENUM`, `VFE_UNSUPPORTED_INLINE_CONSTRAINT`, `VFE_UNSUPPORTED_RANDSEQUENCE`, `VFE_UNSUPPORTED_SCOPE_RANDOMIZE` (align with C#)
- **Phase Gate & Acceptance Criteria**:
  - All 197 `ClassConstraintTests` cases plus property/fuzz suites (`{array_constraint,constraint,inline_constraint,sequence}_fuzz.cpp` and Rust property equivalents with `VFE_FUZZ_ITER=256` seeds) emit matching `.uhdm` attributes across C#, C++, and Rust.
  - Across the 165 randomization drivers in `VeloSim`, `vfe-cpp` and `vfe-rs` match `vfe-cs` outcomes cleanly without fabricating passes on `t_randomize_*_unsup*`.

---

### Phase 7: Timing, Cycle/Net Delays, Assertions & Diagnostic Closure

- **Target Issues / Intervals**: Remaining `VFE-M10-INTERVAL-017`–`229` items and complete closure of all **95** `VFE_*` diagnostics.
- **C# Reference Files**: Assertion, timing, and semantic validation partial `.cs` files in `csharp/src/Vfe/Uhdm/`.
- **C++ & Rust Implementation Items**:
  - Implement cycle delays (`vfe.cycle_delay.1`), net delays (`vfe.net_delay.1`, reconciling `VFE_UNSUPPORTED_NET_DELAY`), concurrent assumptions/assertions (`vfe.assume.1`), `AssertionItemPortSyntax.VarKeyword` semantics, and `VFE_STATIC_ASSERT_MSG` / `VFE_UNSUPPORTED_SVA_ELSE` parity.
  - Sweep every remaining `VFE_*` diagnostic category (`VFE_CONST_*`, `VFE_DUPLICATE_*`, `VFE_INSTANCE_*`, `VFE_INVALID_*`, `VFE_MISSING_*`, `VFE_UNBOUND_*`, `VFE_UNRESOLVED_*`, `VFE_UNSUPPORTED_*`) so C++ and Rust have full **117/117 `vfe.*`** attribute parity and **95/95 `VFE_*`** diagnostic parity with C#.
- **`vfe.*` Attributes & `VFE_*` Diagnostics**:
  - `vfe.assume.1`, `vfe.cycle_delay.1`, `vfe.net_delay.1`
  - All remaining C# `VFE_*` codes (reach **95/95** parity; remove obsolete Rust/C++ divergences only after verifying C# behavior).
- **Phase Gate & Acceptance Criteria**:
  - Differential diagnostic suite verifies 100% matching `VFE_*` error/warning codes, locations, and exit codes across all malformed-input and negative tests in C#, C++, and Rust.

---

### Phase 8: Full Cross-Port, Two-State/Four-State & 2,238-Driver Qualification Gate

- **Target Issues / Intervals**: Close issues `#1`–`#58`; synchronize `M10-requirements.sdoc`, `M10-qualification.md`, and `VeloSim/docs/m10-{compatibility,next-session,development-status,qualification}.md`.
- **Verification Matrix**:
  1. **C++26 Local Verification (`cpp/`)**:
     - Configure & build with `-std=c++26 -fcontracts -march=native -Wall -Wextra -Wpedantic` (zero compiler warnings).
     - Run `ctest` covering all 72 existing `vfe_cpp_tests` plus all new unit, property, differential, and malformed-input suites; verify line/branch coverage and mutation checks match repository standards.
  2. **Rust Local Verification (`rust/`)**:
     - Build with Rust `edition = "2024"` and zero `[dependencies]` / `[dev-dependencies]`.
     - Run `cargo test` covering all 62 existing tests plus new `differential_tests.rs`, parser, preprocessor, UHDM, property, and malformed-input suites with zero warnings (`RUSTFLAGS="-D warnings"`).
  3. **3-Way Cross-Frontend Fuzz & Differential Gate**:
     - Execute `VFE_FUZZ_ITER=256` (and higher) grammar/constraint/UHDM differential fuzzing comparing `vfe-cs`, `vfe-cpp`, and `vfe-rs` outputs bit-for-bit on `.uhdm` graphs and diagnostics, preserving reproducible seeds and minimized counterexamples.
  4. **`VeloSim` Native Packed & Direct-Compiler (`velosim_cc`) Qualification**:
     - Build `VeloSim` with `VELOSIM_BUILD_COMPILER` and `VELOSIM_VFE_CPP_DIR` pointing at updated `cpp/` and run `vfe_cpp_tests`.
     - Run `VeloSim`'s full native packed qualification suite (`303+` probes / `host_contracts.py`) using `vfe-cs`, `vfe-cpp`, and `vfe-rs` `.uhdm` outputs under **both two-state mode and four-state mode**.
     - Run the full **2,238-driver** original Verilator `v5.050` (`848d926ebd4addacacd294dc84e35d9d4ae8078c`) regression via `tools/M10Qualification/velosim_backend.py`, `velosim_results.py`, `velosim_compare.py`, `upstream_host.cpp`, and `velosim_reach.py` (clean initial run + clean reproducibility run, tracking the 1 upstream skip explicitly, zero retries, zero timeouts/kills, zero denominator changes).
- **Completion Sign-Off**:
  - Update `M10-requirements.sdoc`, `M10-qualification.md`, `VeloSim/docs/m10-compatibility.md`, `VeloSim/docs/m10-next-session.md`, and issue `#58` (closing `#1`–`#58` only after verified end-to-end passes across all three ports).

---

## 5. Known Pitfalls & Guardrails

1. **`AllSyntax.g.cs` generator drift (`ca2629c`)**: `AssertionItemPortSyntax.VarKeyword` was hand-edited directly in `AllSyntax.g.cs` with a 7-arg compatibility constructor rather than regenerated from `data/` + `scripts/gen_csharp.py`. **Do not** repeat hand-patching `.g.cpp` or `.rs` files in Phase 1; update the canonical `data/` spec and Python generators first so all three ports stay schema-locked.
2. **Legacy `vfe.*` attribute skew in C++**: `cpp/` still emits `vfe.dist.1`, `vfe.bounded_queue.1`, and `vfe.unsolved_constraint`, which C# replaced or expanded into `vfe.dist.5`, `vfe.queue_bounds.1`, `vfe.ordered_dist.{1,2}`, etc. Auditing all 117 C# `vfe.*` tokens prevents silent mismatch with `VeloSim`'s native UHDM reader (`compiler_csharp_packed`).
3. **`UhdmBuildCache` display metadata replay**: `UhdmGraph.cs` added `ParameterDisplays` and `ConstantDisplays`, which are currently not replayed on cache reload. When porting `UhdmBuildCache.cs` + `UhdmGraph.cs` in Phase 1, keep cache hit/miss outputs identical (and fix or faithfully document cache invalidation invariants across all three ports).
4. **Preprocessor & elaborator compile-time feature macros in `cpp/CMakeLists.txt`**: `vfe_cpp` exposes `VFE_UHDM_FORK_JOIN_MODES=1`, `VFE_UHDM_FORK_CONTROLS=1`, and `VFE_UHDM_METHOD_LOCAL_LIFETIME=1` as `INTERFACE` compile definitions consumed by `VeloSim`. Never flip or delete these definitions until `VeloSim`'s `velosim_cc` consumer expectations are verified in tandem.
5. **Monolithic compile times & Rust borrow checker**: Attempting to land Phases 2–7 inside the unsplit 15,736-line `elaborator.cpp` and 14,140-line `elaborator.rs` will stall iteration. Complete Phase 0 modularization before starting semantic feature commits.
6. **Honest unsupported diagnostics & mode separation**: Never silently fall back from four-state semantics to two-state shortcuts, and never suppress `VFE_*` diagnostics (or rewrite Verilator tool limitations into SystemVerilog language rules) to inflate pass counts.
