# velosim-frontend

Multi-language, zero-dependency SystemVerilog (IEEE 1364-1995 through IEEE 1800-2023) parsing and elaboration frontend for the VeloSim ecosystem, featuring lossless concrete syntax trees (CST), full preprocessing, 4-state `SVInt` arithmetic, CST JSON serialization, and a **clean-room elaborated UHDM layer with wire-compatible Cap'n Proto `.uhdm` serialization**.

## Repository Layout

```text
velosim-frontend/
├── data/               # Shared SystemVerilog token, trivia, CST, diagnostic, and UHDM schemas
│   ├── uhdm_schema.txt # Pinned UHDM 231-class / 208-factory Cap'n Proto layout table
│   └── uhdm_vpi.txt    # 471 VPI / SV-VPI / UHDM constants and 209 UhdmObjectType values
├── scripts/            # Schema code generators
│   ├── gen_cpp.py      # Generates cpp/{include,src}/slang/{parsing,syntax,diagnostics}/*.g.{hpp,cpp}
│   ├── gen_rust.py     # Generates rust/src/{parsing,syntax,diagnostics}/*.rs
│   ├── gen_csharp.py   # Generates csharp/src/Vfe/{Parsing,Syntax,Diagnostics}/*.g.cs
│   └── gen_uhdm.py     # Generates UHDM schema & VPI bindings for C++26, Rust, and C#
├── cpp/                # Zero-dependency C++26 library (`vfe_cpp`), CLI (`vfe-cpp`), & tests
├── rust/               # Zero-dependency Rust library (`slang`) & CLI (`vfe-rs`)
├── csharp/             # Zero-dependency .NET 11 / C# 15 library (`Slang`), CLI (`vfe-cs`), & tests
└── CPP-RUST-PARITY-PLAN.md # Phased C++ and Rust parity plan against `csharp/` (issue #58)
```

> **Parity Plan:** `cpp/` and `rust/` are paused at `58cce485` (`VFE-M10-INTERVAL-016`/`017`) while M10 closure completes on `csharp/`. See [CPP-RUST-PARITY-PLAN.md](CPP-RUST-PARITY-PLAN.md) and issue [#58](https://github.com/jeffadickson/velosim-frontend/issues/58) for the phased catch-up roadmap (`#1`–`#58`).

## Features (Shared Across Implementations)

- **Lexer & Keyword Versions**: IEEE 1364-1995/2001/2005 and IEEE 1800-2005/2009/2012/2017/2023 keyword tables, escaped identifiers, SV 2023 triple-quoted strings, time/real/4-state numeric literals, lossless trivia attachment.
- **Preprocessor**: `` `define `` / `` `undef `` / `` `undefineall ``, object & function-like macros with default arguments, token pasting (`` `` ``), stringification (`` `" ``), `` `ifdef `` / `` `ifndef `` / `` `elsif `` / `` `else `` / `` `endif `` (including SV 2023 boolean expressions), `` `include ``, `` `timescale ``, `` `default_nettype ``, `` `begin_keywords `` / `` `end_keywords ``, `` `line ``, `` `pragma ``, `` `__FILE__ `` / `` `__LINE__ ``.
- **Lossless Recursive-Descent CST Parser**: 391 concrete syntax node kinds covering modules, interfaces, modports, packages, classes, constraints, covergroups, clocking blocks, SVA properties/sequences, generates, UDPs, specify blocks, configs, DPI, and lossless error recovery.
- **4-State Numeric & Source Infrastructure**: Arbitrary-width 4-state `SVInt` (`0`/`1`/`X`/`Z`), `SourceManager` with lazy line tables and macro expansion tracking, diagnostic formatting with source snippets, lossless `SyntaxPrinter`, and CST JSON serialization (`full`, `no-whitespace`, `simple-trivia`, `no-trivia`, `simple-tokens`) with **bit-for-bit identical output across C++26, Rust, and C#**.
- **Clean-Room Elaborated UHDM & Cap'n Proto `.uhdm` Codec**:
  - Zero-dependency Cap'n Proto packed stream (`0x00`/`0xFF`/bitmap packing), multi-segment reader, and single-segment writer wire-compatible with `chipsalliance/UHDM` (pinned `7c42de40`) and `VeloSim.Uhdm` (`UhdmDatabase.Load`, `UhdmInspector`, `UhdmNormalizer`, `UhdmRtlLowerer`).
  - Full 231-class / 208-factory in-memory `UhdmDatabase` & `UhdmNode` with VPI-compatible traversal (`one`, `many`, `get_int`, `get_bool`, `get_string`).
  - Elaborator (`UhdmElaborator`) performing module hierarchy unrolling, **single-unit multi-file compilation (`--single-unit`)** for cross-file macro sharing (e.g., OpenTitan `prim_assert.sv`), **top-module parameter overrides (`-G`/`--param NAME=VAL`)**, **IEEE 1800 `parameter type` & type parameter overrides**, **string parameters & conditional string expressions**, **auto-elaboration of portless IEEE 1800 / OpenTitan / JasperGold bind-wrapper modules (`*_bind_fpv`) alongside `--top`**, **flattening of multi-dimensional unpacked arrays into 1D memories with linearized indexing**, **multi-dimensional packed arrays with constant & dynamic slice lowering (`logic [3:0][7:0]`)**, **native Yosys `always @($global_clock)` support** (synthesizing a deduplicated `(* gclk *) logic __vf_gbl_clk`), **arbitrary-width IEEE 1800 constant-folding for pure constant user function calls (`!is_sys`)** (with wide bit-vector arithmetic, local 1D/2D unpacked arrays, element/bit/part-select reads & writes, concat/replicate, nested `for`/`while`/`repeat`/`do..while`/`if`/`case` control flow — folding Alex Forencich's 200-line `verilog-ethernet/rtl/lfsr.v` `lfsr_mask()` matrix generator directly to exact-width UHDM `VpiHexConst` constants at elaboration time), constant evaluation (`$clog2`, `$bits`, `$left`/`$right`/`$high`/`$low`/`$size`/`$increment`, `$signed`/`$unsigned`, `$countones`/`$onehot`/`$onehot0`, Power `**` folding, dynamic `2 ** x -> 1 << x` lowering, and constant `if`-branch short-circuiting), safe zero-width/zero-count concat & replicate (`{0{...}}`), `generate` `for`/`if`/`case` expansion, package wildcard & selective imports (`import pkg::SYM;`), enum name ranges (`RUN[3] = 2`), compilation-unit `typedef` resolution (packed structs/unions/enums, unpacked arrays/memories), ANSI port default value binding, `inside` / `case (...) inside` lowering, packed & field-reordered assignment patterns (`s_t'{...}`), streaming concatenation (`{>> ...}` / `{<< N {...}}`), continuous assigns, procedural blocks (`always_ff`/`always_comb`/`always_latch`/`initial`/`final`), loops & control flow (`for`/`foreach`/`while`/`do..while`/`repeat`/`forever`/`break`/`continue`/`return`), immediate assertions (`assert`/`assume`/`cover`), IEEE 1800 qualifiers & attributes (`unique`/`priority`/`(* full_case *)`/`(* parallel_case *)`/`(* gclk *)`/`(* anyconst *)`/`(* anyseq *)` on modules, statements, ports, nets, and variables), functions/tasks, and expressions — verified end-to-end against `VeloSim`'s RTL lowerer with **100% identical lowered RTL across C++26, Rust, and C#**.

---

## C++26 (`cpp/`)

Zero external dependencies (standard C++26 only — no Boost, no fmtlib, no Cap'n Proto runtime, no third-party JSON library):

- **C++26 Contracts & Language Features**: Compiler-enforced `pre`/`post`/`assert` contracts (`-fcontracts`, forward-compatible with P2900) across `Arena`, `ParserBase`, `FastJsonWriter`, `SVInt`, `UhdmNode`/`UhdmDatabase`, Cap'n Proto wire helpers, and all SIMD kernels (`cpp/include/vfe/util/contracts.hpp`), alongside P2741R3 user-generated `static_assert` messages, P2169R4 `_` placeholder variables, and `std::unreachable()`.
- **Portable Standard `std::simd` Acceleration**: Zero-intrinsic SIMD scanning kernels (`cpp/include/vfe/util/simd.hpp`, supporting C++26 `<simd>` and libstdc++ `<experimental/simd>` with `-march=native` 256-bit AVX2 codegen) accelerating lexer whitespace/comment/identifier/string/disabled-branch scanning, `SourceManager` line-table construction, `FastJsonWriter` JSON escape scanning, Cap'n Proto packed tag/zero-word run encoding, and wide 4-state `SVInt` unknown detection.
- **Zero-vtable, bump-allocated CST**: All 391 CST structs, `Token`, and `Trivia` are `std::is_trivially_destructible_v` and allocated in a slab `Arena` with O(#slabs) bulk teardown; generated jump-table switches dispatch JSON serialization, lossless printing, and token bounds.
- **Compile-time tables**: `constexpr` open-addressed keyword lookup table, flat quoted-JSON pools, static `.rodata` common whitespace/newline trivia spans, and a 64 KB streaming `FastJsonWriter`.

```bash
# Configure and build library, CLI, and test runner (Release, requires C++26 compiler e.g. GCC 14+)
cmake -S cpp -B cpp/build -G Ninja -DCMAKE_CXX_COMPILER=g++-14 -DCMAKE_BUILD_TYPE=Release
cmake --build cpp/build

# Run all 72 unit, UHDM, IEEE 1800 compliance, C++26 Contracts/std::simd, and differential CST JSON parity tests
ctest --test-dir cpp/build --output-on-failure

# Parse and emit CST JSON
./cpp/build/vfe-cpp --parse-only --cst-json - --cst-json-mode full design.sv

# Elaborate to a VeloSim-compatible .uhdm binary (with --single-unit and -G parameter overrides)
./cpp/build/vfe-cpp --single-unit --uhdm design.uhdm --top my_top -G WIDTH=16 --uhdm-dump macros.svh design.sv

# Preprocess only / lossless round-trip check
./cpp/build/vfe-cpp -E -I include/ -D WIDTH=16 design.sv
./cpp/build/vfe-cpp --roundtrip design.sv
```

---

## Rust (`rust/`)

Zero external crate dependencies.

```bash
cd rust

# Run all 62 unit, UHDM, IEEE 1800 compliance, and differential CST tests
cargo test

# Build release CLI (thin LTO)
cargo build --release

# Parse and emit CST JSON
./target/release/vfe-rs --parse-only --cst-json - --cst-json-mode full design.sv

# Elaborate to a VeloSim-compatible .uhdm binary (with --single-unit and -G parameter overrides)
./target/release/vfe-rs --single-unit --uhdm design.uhdm --top my_top -G WIDTH=16 --uhdm-dump macros.svh design.sv

# Preprocess only / lossless round-trip check
./target/release/vfe-rs -E -I include/ -D WIDTH=16 design.sv
./target/release/vfe-rs --roundtrip design.sv
```

---

## C# / .NET 11 (`csharp/`)

Zero external NuGet dependencies, 100% NativeAOT compatible (`<IsAotCompatible>true</IsAotCompatible>`), leveraging C# 15 / .NET 11 features:

- **Closed class hierarchies (`public closed class`)** across `SyntaxNode` and all 45 intermediate CST bases for exhaustive compiler-checked pattern matching.
- **Type unions (`public union`) & generic unions**: `TokenValue`, `TriviaPayload`, `DiagArg`, `BufferEntry`, `SyntaxChild`, `SyntaxElement<T>`, and `UhdmFieldValue`.
- **Extension blocks & C# 15 extension indexers** (including `UhdmNode[int vpiRelation]`, `IsScope`, `IsSignal`, `UhdmObjectType.IsConcrete`/`ClassName`), collection expression arguments (`[with(capacity: ...)]`), and labeled `break`/`continue`.
- **Zero-reflection high-throughput runtime**: streaming UTF-8 `FastJsonWriter`, SIMD `Vector64<byte>` Cap'n Proto packing with direct single-segment serialization, zero-boxing flat `UhdmSlot[]` nodes with `FrozenDictionary` + `AlternateLookup<ReadOnlySpan<char>>`, and 16-byte zero-GC-reference `ConstBits` (register-passed inline 64-bit fast path + thread-local wide pool).

```bash
cd csharp

# Build library, CLI, and test runner
dotnet build -c Release Vfe.slnx

# Run all 63 unit, C# 15 feature, UHDM, IEEE 1800 compliance, and differential CST tests
dotnet run -c Release --project tests/Vfe.Tests/Vfe.Tests.csproj

# Run CLI (JIT) — CST JSON or VeloSim-compatible .uhdm
dotnet run -c Release --project src/Vfe.Cli/Vfe.Cli.csproj -- --parse-only --cst-json - --cst-json-mode full design.sv
dotnet run -c Release --project src/Vfe.Cli/Vfe.Cli.csproj -- --single-unit --uhdm design.uhdm --top my_top -G WIDTH=16 --uhdm-dump macros.svh design.sv

# The standard build for use: vfe-cs as a native program of about 12 MB. It needs no .NET and starts at once.
dotnet publish -c Release src/Vfe.Cli -o out
./out/vfe-cs --single-unit --uhdm design.uhdm --top my_top -G WIDTH=16 macros.svh design.sv

# The same as vfe-cs.dll, which needs .NET to run but no native compiler to build
dotnet publish -c Release -p:EnableAot=false src/Vfe.Cli -o out-dll
```

Publishing the native program needs a linker: clang or gcc on Linux, Xcode's command line tools on a Mac, and Visual Studio's
"Desktop development with C++" on Windows. Without one, `dotnet publish` warns and makes `vfe-cs.dll` with its starter `vfe-cs`.
It builds for the system it runs on. Both kinds write the same files.
Starting .NET takes 0.5 seconds or more for each design, which the native program saves. On designs that take half a minute, both
are about equally fast.

---

## Regenerating Code from Schemas

```bash
python3 scripts/gen_cpp.py
python3 scripts/gen_rust.py
python3 scripts/gen_csharp.py
python3 scripts/gen_uhdm.py
```

Set `SLANG_UPSTREAM_BIN=/path/to/slang` when running tests to enable live differential CST JSON checks against an external `slang` oracle binary.

## Benchmarks (`large_rtl.sv` — 1.26 MB, 51,600 lines, 123.6 MB pretty CST JSON)

Measured on a 2 vCPU Intel Xeon @ 2.30 GHz (all three clean-room frontends produce bit-for-bit identical 123,567,475-byte CST JSON):

| Implementation | Binary | CLI `--parse-only` | Peak RSS | CLI `--cst-json full` | Peak RSS |
|---|---:|---:|---:|---:|---:|
| **C++23 (`cpp/`)** | 1.8 MB | **89.9 ms** | **42.3 MB** | **216.0 ms** | **42.7 MB** |
| **C# NativeAOT (`csharp/`)** | 4.9 MB | 158.9 ms | 51.1 MB | 269.3 ms | 52.5 MB |
| **Rust (`rust/`)** | 3.2 MB | 214.0 ms | 81.1 MB | 409.2 ms | 199.4 MB |
| **C# JIT (.NET 11)** | — | 514.6 ms | 75.2 MB | 1,060.9 ms | 83.9 MB |

## Cross-port qualification

Run the [sv-tests adapter and UHDM differential checks](scripts/svtests/README.md)
to compare C++, C# and Rust independently of simulator regression results.
