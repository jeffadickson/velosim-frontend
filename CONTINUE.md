# How to carry on

For whoever goes on with this work without having seen it. Each commit brings its part up to date. Keep the parts of others that still hold.

## Net driver queries

Use this C# front end with VeloSim's codex/countdrivers branch or its merge.
Rebuild Vfe.slnx in Release and regenerate UHDM. Old graphs lose empty
output slots, so the active count in `$countdrivers(net, , active)` can be
mistaken for the force flag. Expressions now retains VpiNullOp placeholders.
Types and LaterInstances describe the one-bit unsigned return value, including
`$bits($countdrivers(...))` without executing the query. The native compiler
snapshots inputs during resolution and implements the five optional outputs.
Select four-state simulation for X values.

On Linux the direct Vfe.Tests.dll run passed 684 tests including
countdrivers_has_scalar_result_without_running_query. Vfe.FuzzTests passed
236 with VFE_FUZZ_ITER=256. Paired native tristate and netdrivers_4state
probes passed. Windows and ARM untested. The paused C++ and Rust ports
remain tracked in [issue #58](https://github.com/jeffadickson/velosim-frontend/issues/58).
When resumed, port the omitted force slot and scalar width regression.

## Icarus system functions in C#

Pair this change with VeloSim's codex/icarus-functions generator and rebuild
the C# CLI before regenerating UHDM. No schema change. ConstEval folds
two-argument `$min` and `$max` as real even with integral arguments. It
handles the unsigned 32-bit `$sizeof` width alias and the one-bit
`$is_signed` query, including constant-function locals. Types and
LaterInstances describe the new math, time, file, simulation parameter
and legacy MT calls. `$simparam$str` returns 1024 packed bits. The file
and MT results are signed 32-bit values. VeloSim handles runtime calls.

From csharp build Vfe.slnx in Release, run Vfe.Tests.dll directly and
run Vfe.FuzzTests with VFE_FUZZ_ITER=256. Linux passed 683 unit and 236
fuzz tests, including icarus_real_pairs_and_type_queries. The paired
mathformats and files_4state native probes passed. Windows untested.
C++ and Rust remain paused under [issue #58](https://github.com/jeffadickson/velosim-frontend/issues/58).
When resumed, port the pairs test including the signed variable and
real literal queries, then compare the packed result types against C#.

## What this repository is

The SystemVerilog front end of VeloSim. `csharp/` is the port that is worked on; `cpp/` and `rust/` are paused, and what they miss is collected in issue #58
(see `AGENTS.md`). `vfe-cs` parses and elaborates a design and writes a UHDM graph. VeloSim's reader (`native/compiler` in the VeloSim repository)
turns the graph into C++. VeloSim has a CONTINUE.md too, with the method for finding wrong results, the set-up and the state of the generator.

## Real-valued $abs extension

Icarus accepts $abs(-3) / 2 and produces 1.5. Verilator 5.050 rejects
$abs. This is a compatibility extension, with no assumption about Questa.
The C# elaborator infers a signed 64-bit real and folds a single constant
operand through Math.Abs, converting integers to real first. Preserve
nonconstant calls for the VeloSim generator, including their side effects.
Use the matching VeloSim change for runtime evaluation.

Run Vfe.Tests (abs_extension_converts_to_real_before_folding checks
fractions, integer division and a packed width) and the 256-iteration
fuzz suite. Linux Release passed 682 unit tests and 236 fuzz tests. Also
run VeloSim mathformats and the original Verilog-IP devices/fractions.sv
and devices/thermal_tb.sv with ditherdac.v. Both benches passed without
replacing $abs. No change to the graph format or paused frontends.

## C# graph allocation profile

Use .NET 11 Release and VeloSim e8cb63de or newer. See
csharp/tools/GraphBench/README.md for replay commands, samples and
occupancy data. UhdmGraph.cs AddSlot chooses the initial capacity by
node kind. RefTypespec and Begin start with one, RefObj and Operation
two, Constant five, LogicVar seven, Port eight, others three. The
schema cap and later growth rule still apply. Operation operand lists
start at two. No field order, graph encoding or runtime changes.

Linux allocated bytes fell 1.18–4.67% across five designs compared
with 7f97ca3. Compare the packed graphs byte for byte as well as running
Vfe.Tests and the 256-iteration fuzz suite. The regression
operation_keeps_operand_order_across_slot_and_list_growth adds 17
operands and outgrows both arrays before saving and reloading.
Timing was noisy. Repeat on native Windows and profile other workloads
before extending these choices. For traversal costs compare concrete
List iteration and spans on read-only paths. Never hold a span across
structural changes. No ECS dependency was added.

This is a C# storage optimization. C++ uses its own slot array and Rust
uses a vector of field pairs. Both ports remain paused under
[#58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## Task defaults and single evaluation

Pair with VeloSim codex/task-defaults. Update the reader before using
the new C# CLI. UhdmElaborator.Modules.cs AddNamedFormals now permits
a task default to reference an earlier input supplied by a function
call or postincrement. Use the existing vfe.call_default.1 marker and
reuse the already lowered graph node. Output and inout default variables
must remain writable destinations. The reader captures the original
inout value and copies modified formals back when the task returns.

Build Vfe.slnx in Release and run Vfe.Tests and Vfe.FuzzTests. See
task_defaults_share_inputs_and_keep_destinations for graph identity and
VeloSim xvalues_4state and Hunter mixed-records for runtime checks.
For update(i++) with input x, output y = dest, inout z = acc, input d =
x + z and body y = d + x; z = z + d; starting i = 3 and acc = 10, check
i = 4, dest = 16 and acc = 23. Retain this case for the paused C++ and
Rust ports under [issue #58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## Single evaluation of ordinary function and method inputs

Use VeloSim codex/call-defaults or its merge before updating the C# CLI.
AddNamedFormals in UhdmElaborator.Modules.cs reuses the earlier actual
already lowered in the call. Each marker carries formal and value pairs.
For an effectful function or method input the marker is vfe.call_default.1.
This requires the reader to bind the converted value once, including when
the result is discarded. Preserve vfe.constructor_default.1 on constructors
and vfe.default_argument.1 on ordinary pure bindings. Forward references remain invalid.

Run the Release solution build, Vfe.Tests and Vfe.FuzzTests. The function
and method default regression checks graph identity after round trip.
VeloSim xvalues_4state and the Hunter mixed-records seeds check the runtime
counts and results. Reproduce with f(next()) or obj.m(i++) and a second
input defaulting to the first plus a field or constant. Each expression
must run once. Track equivalent lowering and tests for paused C++ and Rust
in [issue #58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## Single evaluation of constructor inputs

Pair with VeloSim codex/ctor-eval-once. Update the reader before using the
new C# CLI. In UhdmElaborator.Modules.cs AddNamedFormals now points to the
already lowered actual for constructors, including super.new and extends.
When a referenced input is a call or has side effects the marker name is
vfe.constructor_default.1. Its pairs still identify earlier formals and
values. The simulator must bind the converted input once and use it in
each default. Never lower or evaluate a second copy of the input.
Ordinary function defaults are covered above.
A default that reads the object being constructed is still refused.

Run the Release solution build, Vfe.Tests and Vfe.FuzzTests. The new
constructor_defaults_share_one_call_input test checks graph identity.
VeloSim xvalues_4state and Hunter mixed-records verify runtime counts.
For example new(take()) with new(int v, int n = v + 5, int sum = v + n)
must call take once. C++ and Rust ports remain paused under
[issue #58](https://github.com/jeffadickson/velosim-frontend/issues/58).
When resumed, check this example and new(counter++) against C# for the
same argument bindings, side-effect count and computed fields.

## Shared record and multidimensional lookups

Pair with VeloSim branch codex/shared-record-tables for nested initializers.
TryLowerConstArraySelect handles a complete, variable-indexed element of an
explicitly dimensioned module or package constant table of int, bit vectors,
packed structs or flat unpacked structs. It checks the declaration identity,
uses DeclareWholeConstant once per table, and points each BitSelect at that
ArrayVar. LowerFlattenedArrayIndex preserves the subscripts as vfe.md_index
operands. The native reader checks each axis and evaluates each operand once.
Constant subscripts still fold. The ordinary path remains for partial rows,
additional selects, dimensions supplied only by a typedef, non-flattened
multidimensional mode and other element types. Non-flat unpacked records
with separate storage already have their own lowering.

Recheck Vfe.Tests multidimensional_constant_tables_share_storage_and_keep_each_index
and constant_record_elements_keep_their_type_for_display after packing. In VeloSim
run recordelements and fourarrays. The C++ and Rust front ends remain paused
under [#58](https://github.com/jeffadickson/velosim-frontend/issues/58).
With the GC measurement below and VeloSim's benchmark setup, 100 assignments
reading 64 entries (each assignment reads one variable-selected element)
allocate 753,048 bytes for a 16x4 int table, 769,192 for 64 packed records,
and 1,003,416 for 16x4 records. On 2c674f5 these were 12,813,464, 8,084,056
and 13,442,328 bytes. The field read is the 16-bit hi member.

## Shared numeric lookup tables

Pair this with the VeloSim branch codex/compact-constant-lookups. Its native
changes initialize tables before dependent variables and return zero for invalid
two-state reads in four-state mode. In TryLowerConstArraySelect, after constant
folding, a dynamic full element read of an explicitly dimensioned one-dimensional
module int or bit array (including signed packed bit vectors) uses DeclareWholeConstant
and LowerSelectorOn. References share one read-only ArrayVar and evaluate the index
once. A[i++] used to increment i fifteen times on a 16-element array starting at 1.
This path also bypasses the 1024-element mux limit. Check Vfe.Tests
dynamic_constant_table_reads_share_one_array, and arrayconstants and fourarrays
in VeloSim. The paused C++ and Rust elaborators still need this work under
[#58](https://github.com/jeffadickson/velosim-frontend/issues/58).

The 100-read test below now allocates 269,496 bytes during elaboration versus
6,990,768 on 4cea51b. Packed output fell from 574,669 bytes to 18,450. The
tradeoff is one fixed array per module instance. Constant indices still fold.
The next change above extends this to records, package tables and multiple axes. Check the last-element
fallback for invalid indices and repeated side effects before extending those paths.

## C# allocation audit

UhdmGraph.AddSlot used to allocate three slots then resize to six on the fourth
field. Constants usually set four fields and a fifth for a type. Reserve five
on the first write to a constant, leaving sparse nodes of other classes alone.
MakeBitsConst and MakeUIntConst reuse the decimal spelling for VpiValue and
VpiDecompile. No caching of nodes or source strings across elaborations.

On Linux x64 .NET 11 Release, compare against b9dfc1f. Parse with SyntaxTree.FromText,
then measure GC.GetTotalAllocatedBytes(true) around ElaborateResult alone (worker
threads matter). Median of five after four warmups, top t, bytes before and after:

- 100 $display(A[i]) reads of a 64-entry localparam int array containing 0..63,
  int i, in one initial block, 7,905,168 to 6,990,768.
- 2,000 repetitions of i = (i+3) ^ (i-1) in an initial block, int i,
  7,791,216 to 7,503,216.
- VeloSim #321 csharp_recordelements.sv, 200,784 to 195,160.

CLI packed output compared byte for byte equal for all three. These measurements
exclude parsing and serialization and say nothing about simulation speed.
Before the shared-table change the lookup case constructed a chain of equality and conditional operations.
Check semantics for out-of-range indices and X values before changing that shape.
This storage optimization is specific to C#.

## Conditional record formatting

The C# front end used to print 120 for `$display("%p", i ? B[1] : B[0])` with i=1
and B[1] an unpacked pair of nibbles 7 and 8. WithElementType now follows enclosing
conditional operations to the system call. ConditionalDomain carries the common
unpacked record or enum declaration to the result, using reference identity.
Packed structs retain vector semantics. Check the serialized type with Vfe.Tests
`constant_record_elements_keep_their_type_for_display` and the actual output with
VeloSim's `recordelements` probe, including nested $sformatf and a 66-bit record.
The paused C++ and Rust ports stay on [#58](https://github.com/jeffadickson/velosim-frontend/issues/58).

## Where things are in `csharp/src/Vfe/Uhdm`

- `UhdmElaborator.*.cs` is one class in parts. `Modules.cs` declares instances, variables and parameters. `Expressions.cs` lowers expressions (`LowerExpr`),
  `Statements.cs` statements, `Classes.cs` classes, `Types.cs` types (`ResolveDataType`, `TryInferExprType`).
- `ConstEval.cs` calculates constants: `EvalConstBits`, `EvalConstString`, `FormatConstText` for `$sformatf` with constant arguments. Its text must be the same as
  what the model prints at run time.
- `StoredConstants.cs`: constant arrays of text, reals and records, queues and maps are variables that nothing can write (`VpiConstantVariable`).
  Constant arrays of numbers are folded into their uses, and get such a variable for eligible indexed reads or when used as a whole (`DeclareWholeConstant`).
- A folded value has lost its type. Where the label or the fields matter (system tasks, `name()`), the constant gets a `Typespec`: `KeepReturnedEnum`, `FieldType`.

## Rules

- Anything not supported must give a clear `VFE_...` error, never a wrong value and never a crash.
- Legal code should run, also where Verilator refuses it. Illegal code should be refused.
- The native build (`dotnet publish` without `-p:EnableAot=false`) must write the same graphs as the .NET one.

## Tests before a merge

In `csharp/`: `dotnet build src/Vfe.Cli -c Debug`, then `dotnet run --project tests/Vfe.Tests -c Debug` (684 pass, about 2 to 5 minutes), and
`dotnet build tests/Vfe.FuzzTests`, then `VFE_FUZZ_ITER=256 dotnet test tests/Vfe.FuzzTests --no-build` (236 pass). Then VeloSim's probes that use the change.
A change that VeloSim needs merges here first, and VeloSim's right after it.

## State on 2026-12-26

Constant arrays of text, reals and records, constant queues and maps, packed rows with `type'{...}`, `foreach (a[, k])` over constant arrays, and labels in
constant text are in. New in the evening: `localparam` arrays of classes become `const static` fields (`SplitConstantArrays`), static class arrays take start
values, fields of a class may be arrays of queues or maps of arrays with a start value (`NestedShape`; a `rand` field keeps the shapes that constraints know),
keyed patterns for maps of arrays (`NestedValue`), maps that start as a copy of another map, and array queries on fields of objects, records and virtual
interfaces (`TryResolveStaticQueryAxes`, `SequenceQuery`).
New at night: class parameters of every type (`UhdmElaborator.ClassParameters.cs`: arrays, reals, records and wide values become a `localparam` of the
specialized class, and equal values name one class), formals that are arrays of arrays (`NestedFormal` declares the type as a hidden variable of the function
with the attribute `vfe.nested_formal.1`, which VeloSim uses as the argument), slices of a row (`vfe.subarray:N` on the row under the range select), and
real constants of packages, classes and the compilation unit (`EvalConstReal`, `RealConstant`, `BasicType` for names of real types). A real constant that can't be
calculated is an error (`VFE_UNRESOLVED_PARAMETER`), it was 0 before. `C::x` outside a class is refused if `C` has parameters (8.25.1), `C#()::x` is right.

The list of legal code that is still refused, in the order to do it, is in VeloSim's CONTINUE.md. Front end parts of it: functions that return arrays of arrays
(`ElaborateSignature`, `VFE_UNSUPPORTED_ARRAY_SHAPE` for the typedef), bounded queues as arguments (`BindFormalType`), a module variable of an unnamed
structure type with a queue inside (`VFE_UNSUPPORTED_RECORD`), `localparam m = e.size()`.

Fixed after that, all found by Hunter: a pattern that goes into a queue of arrays of structures is typed by the innermost element (`TypePatterns` with the number
of levels), expressions in properties, sequences and lets that name later instances are lowered again with their arguments (`AddLateSelect` keeps
`letArgFrames`), and patterns for packed arrays in unpacked structures know their dimensions (`packedFieldAxes`, `MixedRecordPattern`).

New on 2026-12-27: limits that ended silently. A vector whose range can't be calculated became one bit wide without a word. Now `PackedRange` reports `VFE_UNRESOLVED_RANGE`. Legal
code had fallen into that hole and works now: `$bits` of an element of a queue or map, of a signal in an instance that comes later, and of what a function returns
(`UhdmElaborator.LaterInstances.cs`: `LaterSignalWidth`, `ResultWidth`). `let`, sequences and properties that use each other stopped after 16 levels, now `CanExpand` allows 128 and then reports
`VFE_EXPANSION_DEPTH` (recursive properties, 16.12.17, are legal and end there too). Chains of classes and net types may have 100,000 links; a net type at the end of 100
lost its resolution function before. A new limit has to report an error, unless reaching it only costs time.

Night of 2026-12-28: `VFE_UNRESOLVED_RANGE` stopped Caliptra and BlackParrot in the midnight speed run, because two places never took package imports. Names from the
package were unknown there, and vectors that used them had been one bit wide before without a message:
- An interface used through a port (`EvalIfaceScopeParams`). Its imports, in the header or the body, now get a scope of their own around the interface, so that its
  own names go first and `port.NAME` doesn't reach what it imports.
- Generate blocks (`ElaborateGenerateMember`). `$bits` of a structure in such a block could be wrong, not only a declaration.
Tests: `imports_of_interfaces_behind_ports`, `imports_in_generate_blocks`. All 35 designs of VeloSim's speed run elaborate; only the graphs of these two changed.
Imports in the body of a function, task or block, and what turned up beside them, are done since the morning of 2026-12-28 (next paragraph).
To try all designs with a new front end, elaborate each one as `tools/SpeedBench/speed.py` does.

Hunter's seven of 2026-12-27 (the last two, a wrong value of `T[i][1:2]` and `b_t'{4{'{default: 1}}}`, had the same causes), with their neighbors (probes in VeloSim: `innernets`, `constparts`, `typedrows`, `instancelanes`):
- Implicit nets inside brackets, concatenations, repetitions and operators of a port connection (`EnsureImplicitNetExpr`).
- Ranges of unpacked constant arrays and members of constant structures with several dimensions (`IsWholeConstant`, `ConstMatrix`, `ConstantRow`). `%p` of such a
  row printed one large number.
- Patterns with a type for several dimensions, and rows that are variables or repeated (`OrderedPattern`, `OrderedRows`, `WrittenRows`).
- What an array of instances is connected to (`BindInstanceLane`): any value, whole or in parts, a row of an array (`NextUnpackedAxis`), and for outputs also rows of
  packed dimensions and members of packed structures. Still refused: a member of a structure inside a concatenation on an output, and slices of rows, `g[1][0:1]`.
- Still refused: `g == T'{...}` for arrays with two dimensions, `P.e[i].name()` of a constant structure with a variable index. Accepted although illegal: implicit nets
  under `` `default_nettype none ``.

Names in blocks that come later (2026-12-28, Hunter's networks on a chip): `row[y+1].col[x].w` from inside `row[y]`, through two nested loops. `row[1]` has no scope yet,
so `IsInstanceArrayPath` took `col[x]` for a bit of a signal. `UhdmElaborator.LaterBlocks.cs` now asks the source: `ScopesIn` lists the blocks and instances that a list of members
declares (loops, both branches of conditions, cases, unnamed blocks, instances, interfaces), and `ScopeContext.Body` says which list belongs to a scope. `SelectedName` stops at an index
of a block, so elements and fields of variables there are lowered again at the end as before. Calls `row[1].col[2].f(...)` failed for earlier blocks too: `MethodCall` now keeps the
path, and arguments of a routine in a later block wait for it (`IsLaterScope`, `lateArguments`), so that defaults and names of arguments work. Probe `laterblocks` in VeloSim.

Two silent wrong values (2026-12-28, Hunter's 1000018395 and 1000017041):
- `v.y[1][1]` behind a virtual interface, with elements over 64 bits, kept one select for each dimension, which the reader took for bits. `ClassArraySelect` now finds the array with
  `PropertyHome`, so arrays behind virtual interfaces and in objects reached through selects get one flattened index, as class properties did.
- `y[0] = '{f0:1, f1:'1}` for an associative array that is an argument or a result: only the type of an `IoDecl` or of a result says that it is an array, so the pattern became a plain
  concatenation and `'1` one bit. `HoldsOpenArray` recognizes these holders (also queues and dynamic arrays as results), in `RecordTarget`, `ContainerElement`, `ShapeOfTarget` and `PackedFields`.
- Probes `viewarrays` and `mappatterns` in VeloSim. Still refused with a message: aliases of maps of maps and maps of queues (`typedef s_t t[int][int]`), a map in a structure
  that is itself an element of an array, `o.m[1][2]` for a map of maps in an object read from outside, maps as results of class methods.

Items without a size (2026-12-28): `localparam P = 40'hff_0000_0001 ==? 'bx` gave 0. A literal without a size that starts with X or Z fills the whole width (IEEE 1800-2023 5.7.1), one with a size
doesn't; `TryMatchUnknown` now knows the difference. Constants folded in the front end had the right sizes otherwise. Probe `constantsizes` in VeloSim compares both programs' folding.

Morning of 2026-12-28, names and scopes. Most of these gave a wrong value without a message (tests `imports_in_subroutines_and_blocks`, `constant_functions_see_their_own_scope`,
`imports_give_only_what_the_package_gives`, `local_constants_hide_outer_names`; probes in VeloSim: `importlocal`, `importbodies`, `importrules`, `hiddennames`, `calledscope`):
- `import` in the body of a function, a task or a `begin`/`fork` block was dropped, in lowered code and in constant functions. It counts from where it stands to the end of the body.
- `Import(declaration, scope)` is the one way to import. The names go into scopes around the importing one (`ScopeContext.ImportScope`): own names first, then single
  names, then `p::*`, then what is outside (26.3). Before, all went into the scope itself, so the last one won, and `import p::*` replaced earlier declarations.
- `import p::*` gives p's own names and those p exports (26.6, `FinishPackage`), not what p imports itself. `p::name` still finds the latter, although it is illegal.
- `ScopeContext.Outside(name)`: a variable, constant or enum label hides an outer name of any kind. A `localparam` in a block was ignored when the module had a parameter of that name.
- `CalledFunction` gives a function with the scope that declares it. Constant functions took their free names from the place of the call.
- Real parameters in blocks work. A generate loop over a variable instead of a genvar is refused by name (`CountsVariable`).
Checked: 4,038 probes and Verilator drivers give the same models except `t_package_export` without its define (illegal, refused now), and 24 designs of the speed run the same graphs.
Still refused with a message: a constant function with a real `localparam`, and `.name()` of an element of a packed enum array (`w[1].name()`). Two `p::*` that give different things for one name use the last one; the standard wants an error.

Patterns with parentheses, and compared ones (2026-12-28, from random design 72600319 of the 4 AM run). Both gave a wrong value without a message:
- `s = ('{a:v, b:1});` in assignments, declarations, parameters, `return`, class members and clocking drives was a plain concatenation of items with their own sizes. The parser now gives an
  `AssignmentPatternExpressionSyntax` whose `Group` is the group as written; it prints as before, and the elaborator needs no `StripParens` for patterns.
- `s == s_t'{a:1, b:4}` compared 32 bit items. Comparisons use `RecordPattern` now, as everything else does.
- scripts/gen_csharp.py knows `Group`, but its output lacks earlier hand edits of AllSyntax.g.cs (`AssertionItemPortSyntax.VarKeyword`, `EventTriggerStatementSyntax.Name`): don't overwrite that file with it.
Tests: `patterns_in_parentheses`; probes in VeloSim: `parenpatterns`, `patterncompare`. 4,038 probes and drivers give the same models (one writes a zero differently).
Still refused with a message: `u == u_t'{...}` for an unpacked structure, and a parameter whose value compares with a pattern (`localparam K = 1 == s_t'{...}`).

Afternoon of 2026-12-28, four finds of Hunter (1000033111, 1000026771, 1000030083 here, 1000029882 in VeloSim) and their neighbors. All but the refused constant gave a wrong value without a message:
- `{p.in3[0]}` with an array behind an interface port: `TryInferExprType` took the type of the array for that of the element, so the select looked like one bit, and the concatenation
  was dropped with its sign left in. `QualifiedElement` finds the array that a dotted name takes one element of.
- A constant pattern for a structure gave a nested structure the default as a whole. `EvalConstStructByTs` now passes the default and the type keys on to its members (`WithoutFields`, 10.9.2).
- `localparam u_t P = '{2{'{7'sh79, 0, '0}}}` with packed arrays as elements was refused. `EvalElement` gives an element's pattern the shape of its type; `FillConstArrayPattern`, `PlaceConstantPattern` and `FillLocalArray` use it.
- `f('{0, 5})` for an argument that is an unpacked array was folded to 0. `ArrayFormal` makes the array. If the elements are structures the call isn't folded, and a constant that needs it is refused.
- `'{in_t: ..., int: ...}` with a structure, union or enumeration as key took the value as the default (`BindAtomKeys`).
- `E[1][2]` and `E[1][2].a` of a constant array of packed arrays of structures took one bit. `SimpleAxes` gives such elements the structure's bits as their last dimension.
Tests: `array_arguments_and_nested_defaults`; probes in VeloSim: `portsigns`, `nesteddefaults`, `arrayconstants`, `inheritedarrays`. Of 4,038 probes and drivers two give other models, because calls with array arguments are folded now, or no longer folded to 0.
Still refused with a message: overriding a parameter whose type is a typedef of an unpacked array (`parameter a_t Q; sub #(.Q('{2{7}}))`, VFE_UNRESOLVED_PARAMETER), and a constant function with an unpacked array of structures as argument in a constant.

Work stopped here on 2026-12-26 at night, at Jeff's wish, with nothing half done. Only what Hunter finds is still fixed. Otherwise the next step is the first item
of that list.

## Time for Caliptra, and lookups of dotted names (2027-01-02)

The midnight speed run stopped `vfe-cs` on Caliptra after its 300 s. The PC was very busy, but the front end had also become slower: 67 s before #144, 114 s with it (cloud), and on the PC 71 s
and 140 s. Other designs didn't change. Since #144 each step outward in `ScopeContext.LookupDecl` and its like asks seven tables whether the name is hidden there (`Outside`). `HierarchicalOwner`
runs for every dotted name, and called `ClockedSignal` first, which calls it again for the name without its last part, and so on, with all lookups for each part. Now `ClockedSignal`
ends at once until the design has a clocking block (`hasClockingBlocks`, set where `Modules.cs` creates one): 107 to 78 s, with the same graphs for all 35 designs of the speed run.
Left: about 10 s more than before #144, in `Outside`. A design with a clocking block doesn't gain from this. To find such a place, publish `vfe-cs` and take gdb backtraces of all threads while
it runs; the program keeps its function names. When the lookup of names changes, time Caliptra as well, because equal graphs don't show this.

## Messages go through LogForge (since 2026-12-27)

Jeff wants the front end and the generated models to report through LogForge. `csharp/src/Vfe.Cli/Messages.cs` is the only place that writes to stderr, apart from the usage
text; new messages go through it. A LogForge sink prints the text unchanged. `VELOSIM_LOG=<file>` or `tcp://host:port` also writes a JSON record for each message, with
the code, file, line and column of a diagnostic (`DiagnosticEngine.Report`). Logging starts with the first message, because most runs are silent.

- `csharp/external/LogForge.StaticLogger` is an unchanged copy, so no script has to clone another repository. How to update it: `csharp/external/README.md`.
- The native `vfe-cs` grows from 12.0 to 17.2 MB and a small design takes about 1.2 ms longer. `dotnet publish` prints six trimming warnings (IL2026, IL3050) about
  parts of LogForge that `vfe-cs` doesn't use.
- Since 2026-12-27 the copy is commit 1304ab9: LogForge's writer thread makes the JSON, and with `VELOSIM_LOG=tcp://...` a viewer that isn't running holds up the end of the program
  by one attempt (about 2 s on Windows, none on Linux, 3 s at most) instead of up to 12 s.
  Checked: 1,349 sources give the same exit code, output, graph and log records as with the old copy, 75 of them with messages.
- Checked: 1,021 sources give the same exit code, stdout, stderr and graph as before, 33 of them with messages.
- Expected failures were already results of RailwayForge here, so nothing was left to change for it.

VeloSim's side, with the rest of the plan, is in its CONTINUE.md under "C++26, LogForge and RailwayForge". The two don't depend on each other.

### LogForge 7a9765f (2026-12-28)

The C# SDK in `csharp/external` is now LogForge PR 8, unchanged except for the existing local build settings.
Follow the external README to update it. The SDK now runs sinks on its writer thread by default. Keep
`LogSinkThread.Caller` in `Messages.Open` because `s_ending` is thread-local and stderr must stay synchronous.
The wrong thread loses the newline. A file or TCP log uses `LogWhenFull.Wait` so a burst does not drop diagnostics
when the new 4 MiB queue fills. A disconnected viewer can still miss messages.

Build the CLI before running Vfe.Tests. Its `wave268_lint_flag_cli_acceptance` test uses the Release DLL if present,
checks the exact platform newline on stderr and reads the separate JSON message for an invalid option with VELOSIM_LOG.
Run the suites above and pair the same branch in VeloSim for native Windows via `/test windows`. No change to UHDM,
the C++ or Rust ports, or simulator behavior. Deferred frontend work remains in [#58](https://github.com/jeffadickson/velosim-frontend/issues/58).

### Variable indexes into constant arrays of unpacked structures (2026-12-28)

`localparam pair_t B[2] = '{'{5,6}, '{7,8}};` with two four-bit fields and `int i=1;` gave 120 for `$display("%p", B[i])`,
although `B[1]` printed both field names. `TryLowerConstArraySelect` builds a choice of bit patterns for a variable index.
`WithElementType` now keeps the unpacked structure type on that choice for system calls. Only a complete element gets its type.
No change to packed records or the storage of arrays. Test `constant_record_elements_keep_their_type_for_display` reloads the
serialized graph for a module and a package, each with literal and variable indexes. All 676 Release unit tests passed on Linux.
Pair with VeloSim branch `codex/constant-record-print`, where `gen_fmt_list` reads this type and the probe is `recordelements`.
The C++ and Rust elaborators remain paused under [#58](https://github.com/jeffadickson/velosim-frontend/issues/58).
