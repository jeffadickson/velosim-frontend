# velosim-frontend

Multi-language, zero-dependency SystemVerilog (IEEE 1364-1995 through IEEE 1800-2023) parsing frontend for the VeloSim ecosystem, featuring lossless concrete syntax trees (CST), full preprocessing, 4-state `SVInt` arithmetic, and CST JSON serialization.

## Repository Layout

```text
velosim-frontend/
├── data/               # Shared SystemVerilog token, trivia, CST, and diagnostic schemas
├── scripts/            # Schema code generators
│   ├── gen_rust.py     # Generates rust/src/{parsing,syntax,diagnostics}/*.rs
│   └── gen_csharp.py   # Generates csharp/src/Slang/{Parsing,Syntax,Diagnostics}/*.g.cs
├── rust/               # Zero-dependency Rust library (`slang`) & CLI (`slang-rs`)
└── csharp/             # Zero-dependency .NET 11 / C# 15 library (`Slang`), CLI (`slang-cs`), & tests
```

## Features (Shared Across Implementations)

- **Lexer & Keyword Versions**: IEEE 1364-1995/2001/2005 and IEEE 1800-2005/2009/2012/2017/2023 keyword tables, escaped identifiers, SV 2023 triple-quoted strings, time/real/4-state numeric literals, lossless trivia attachment.
- **Preprocessor**: `` `define `` / `` `undef `` / `` `undefineall ``, object & function-like macros with default arguments, token pasting (`` `` ``), stringification (`` `" ``), `` `ifdef `` / `` `ifndef `` / `` `elsif `` / `` `else `` / `` `endif `` (including SV 2023 boolean expressions), `` `include ``, `` `timescale ``, `` `default_nettype ``, `` `begin_keywords `` / `` `end_keywords ``, `` `line ``, `` `pragma ``, `` `__FILE__ `` / `` `__LINE__ ``.
- **Lossless Recursive-Descent CST Parser**: 391 concrete syntax node kinds covering modules, interfaces, modports, packages, classes, constraints, covergroups, clocking blocks, SVA properties/sequences, generates, UDPs, specify blocks, configs, DPI, and lossless error recovery.
- **4-State Numeric & Source Infrastructure**: Arbitrary-width 4-state `SVInt` (`0`/`1`/`X`/`Z`), `SourceManager` with lazy line tables and macro expansion tracking, diagnostic formatting with source snippets, lossless `SyntaxPrinter`, and CST JSON serialization (`full`, `no-whitespace`, `simple-trivia`, `no-trivia`, `simple-tokens`).

---

## Rust (`rust/`)

Zero external crate dependencies.

```bash
cd rust

# Run all 42 unit and differential CST tests
cargo test

# Build release CLI (thin LTO)
cargo build --release

# Parse and emit CST JSON
./target/release/slang-rs --parse-only --cst-json - --cst-json-mode full design.sv

# Preprocess only / lossless round-trip check
./target/release/slang-rs -E -I include/ -D WIDTH=16 design.sv
./target/release/slang-rs --roundtrip design.sv
```

---

## C# / .NET 11 (`csharp/`)

Zero external NuGet dependencies, 100% NativeAOT compatible (`<IsAotCompatible>true</IsAotCompatible>`), leveraging C# 15 / .NET 11 features:

- **Closed class hierarchies (`public closed class`)** across `SyntaxNode` and all 45 intermediate CST bases for exhaustive compiler-checked pattern matching.
- **Type unions (`public union`) & generic unions**: `TokenValue`, `TriviaPayload`, `DiagArg`, `BufferEntry`, `SyntaxChild`, and `SyntaxElement<T>`.
- **Extension blocks & C# 15 extension indexers**, collection expression arguments (`[with(capacity: ...)]`), and labeled `break`/`continue`.
- **Streaming zero-reflection UTF-8 `FastJsonWriter`** with lazy pre-quoted UTF-8 caches.

```bash
cd csharp

# Build library, CLI, and test runner
dotnet build -c Release Slang.slnx

# Run all 43 unit, C# 15 feature, and differential CST tests
dotnet run -c Release --project tests/Slang.Tests/Slang.Tests.csproj

# Run CLI (JIT)
dotnet run -c Release --project src/Slang.Cli/Slang.Cli.csproj -- --parse-only --cst-json - --cst-json-mode full design.sv

# Publish a self-contained NativeAOT binary (~4.9 MB, zero JIT startup)
dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:OptimizationPreference=Speed src/Slang.Cli/Slang.Cli.csproj -o out-aot
./out-aot/slang-cs --parse-only --cst-json - --cst-json-mode full design.sv
```

---

## Regenerating Code from Schemas

```bash
python3 scripts/gen_rust.py
python3 scripts/gen_csharp.py
```

Set `SLANG_UPSTREAM_BIN=/path/to/slang` when running tests to enable live differential CST JSON checks against an external `slang` oracle binary.

## Benchmarks (`large_rtl.sv` — 1.26 MB, 51,600 lines, 34.4 MB full CST JSON)

Measured on a 2 vCPU Intel Xeon @ 2.30 GHz:

| Implementation | Binary | CLI `--parse-only` | Peak RSS | CLI `--cst-json full` | Peak RSS |
|---|---:|---:|---:|---:|---:|
| **Rust (`rust/`)** | 3.2 MB | 205.4 ms | 81.1 MB | 401.7 ms | 199.4 MB |
| **C# NativeAOT (`csharp/`)** | 4.9 MB | 159.7 ms | 51.2 MB | 277.0 ms | 52.7 MB |
| **C# JIT (.NET 11)** | — | 514.6 ms | 75.2 MB | 1,060.9 ms | 83.9 MB |
