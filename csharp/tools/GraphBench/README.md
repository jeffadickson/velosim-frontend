# UHDM graph allocation benchmark

This console program measures C# elaboration with .NET 11. It parses a
fresh tree before each measurement and serializes only after the last
measurement. The allocation counter includes worker threads. Each process
runs three warmups and five measured iterations per input. The arithmetic
case has 2,000 assignments. The other four are VeloSim native probes.

Run from the csharp directory. Use a separate output directory per build.
The program writes or replaces five .uhdm files in the working directory.

```sh
dotnet build tools/GraphBench -c Release
bench=$PWD/tools/GraphBench/bin/Release/net11.0/GraphBench.dll
inputs=$PWD/../../VeloSim/tests/native
out=$(mktemp -d)
(cd "$out" && DOTNET_PROCESSOR_COUNT=1 DOTNET_TieredCompilation=0 taskset -c 2 dotnet "$bench" "$inputs" >samples.csv)
```

Use an available core in place of 2. On Windows run the same DLL with
the two environment variables and set process affinity separately.
For an older revision without this tool, copy the benchmark output
directory and replace Vfe.dll there with the older Release assembly.
Compare each packed graph with its counterpart using cmp or fc /b.

## Linux x86-64 measurements

Baseline 7f97ca3, VeloSim e8cb63de, .NET 11.0.100, Xeon Platinum 8573C.
Ran baseline, candidate, candidate, baseline on one pinned CPU.
Medians of ten samples per version. All five packed graphs matched
byte for byte. Timing ranges overlapped on every workload, so use
the allocation figures for decisions. For example, manyprocesses
took 416–980 ms before and 407–1059 ms after.

| Design | Bytes before | Bytes after | Saved | Median ms before | Median ms after |
|---|---:|---:|---:|---:|---:|
| math | 7,502,968 | 7,214,904 | 3.84% | 31.45 | 27.92 |
| recordrows | 856,208 | 846,144 | 1.18% | 5.89 | 3.37 |
| gatedclocks | 41,849,976 | 39,895,056 | 4.67% | 273.95 | 176.18 |
| bigregs | 39,640,352 | 38,056,840 | 3.99% | 266.43 | 167.60 |
| manyprocesses | 107,567,328 | 104,570,480 | 2.79% | 675.61 | 650.98 |

The baseline field occupancy profile counted set bits in UhdmNode.present
and compared them with slots.Length after elaboration. In manyprocesses,
41,627 of 41,627 RefObj nodes and 26,015 of 26,016 Operation nodes used
two of three slots. All 5,210 RefTypespec nodes used one. Conversely
5,201 of 5,204 LogicVar nodes used seven slots after growth through
three, six and nine. All 4,400 ports in gatedclocks used eight.
The new capacities target these counts on the first write. Nodes can
still grow to the schema limit. These results cover allocated bytes,
not retained heap size or simulator throughput.
