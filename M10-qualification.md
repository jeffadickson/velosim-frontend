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
