using System.Diagnostics;
using Vfe.Syntax;
using Vfe.Uhdm;

namespace Vfe.FuzzTests;

/// <summary>
/// Interop checks against the official C++ UHDM/Surelog toolchain (uhdm-dump, uhdm-lint, velosim-uhdm-normalize, surelog).
/// Runs on Linux or via WSL on Windows when /opt/velosim/bin is installed; otherwise the tests are no-ops.
/// </summary>
public sealed class UhdmInteropTests
{
    private const string Bin = "/opt/velosim/bin";

    private static (int Rc, string Output)? Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "wsl" : exe)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            if (OperatingSystem.IsWindows()) psi.ArgumentList.Add(exe);
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(120_000);
            return (p.ExitCode, o);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool ToolsAvailable() => Run("test", "-x", Bin + "/uhdm-lint") is { Rc: 0 } && Run("test", "-x", Bin + "/velosim-uhdm-normalize") is { Rc: 0 };

    private static string ToToolPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        var full = Path.GetFullPath(path);
        return "/mnt/" + char.ToLowerInvariant(full[0]) + full[2..].Replace('\\', '/');
    }

    private static string WriteUhdm(string dir, string name, string src, string top)
    {
        var tree = SyntaxTree.FromText(src);
        var res = UhdmElaborator.Elaborate(tree, new ElaborationOptions { TopModule = top });
        Assert.True(res.Ok, string.Join("; ", res.Errors));
        var path = Path.Combine(dir, name + ".uhdm");
        File.WriteAllBytes(path, res.Database.ToPackedBytes());
        return path;
    }

    private const string Counter16 = "module counter16(input logic clk, rst_n, output logic [15:0] count);\n  always_ff @(posedge clk) begin\n    if (!rst_n) count <= '0;\n    else count <= count + 1'b1;\n  end\nendmodule\n";
    private const string Counter64 = "module counter64(input logic clk, rst_n, output logic [63:0] count);\n  always_ff @(posedge clk) begin\n    if (!rst_n) count <= '0;\n    else count <= count + 1'b1;\n  end\nendmodule\n";
    private const string SlangCounter = "module slang_counter #(parameter int WIDTH = 8) (\n  input logic clk,\n  input logic rst_n,\n  output logic [WIDTH-1:0] count\n);\n  always_ff @(posedge clk) begin\n    if (!rst_n) count <= '0;\n    else count <= count + 1'b1;\n  end\nendmodule\n";
    private const string Rich = "module sub #(parameter int W = 8) (input logic [W-1:0] a, output logic [W-1:0] y);\n  assign y = a + 1'b1;\nendmodule\nmodule rich_top (input logic clk, input logic rst_n, input logic [7:0] d, output logic [7:0] q);\n  logic [7:0] mem [0:3];\n  logic [7:0] s;\n  sub #(.W(8)) u (.a(d), .y(s));\n  always_ff @(posedge clk or negedge rst_n) begin\n    if (!rst_n) q <= 8'd0;\n    else begin mem[0] <= s; q <= s; end\n  end\nendmodule\n";

    [Theory]
    [InlineData("counter16", Counter16)]
    [InlineData("counter64", Counter64)]
    [InlineData("slang_counter", SlangCounter)]
    [InlineData("rich_top", Rich)]
    public void Official_uhdm_dump_and_lint_accept_vfe_output(string top, string src)
    {
        if (!ToolsAvailable()) return;
        var dir = Path.Combine(Path.GetTempPath(), "vfe_interop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var uhdm = ToToolPath(WriteUhdm(dir, top, src, top));
            var dump = Run(Bin + "/uhdm-dump", uhdm)!.Value;
            Assert.True(dump.Rc == 0, "uhdm-dump failed: " + dump.Output);
            var lint = Run(Bin + "/uhdm-lint", uhdm)!.Value;
            Assert.True(lint.Rc == 0, "uhdm-lint crashed (rc=" + lint.Rc + "): " + lint.Output);
            Assert.DoesNotContain("Internal Error", lint.Output);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("counter16", Counter16)]
    [InlineData("counter64", Counter64)]
    [InlineData("slang_counter", SlangCounter)]
    public void Normalized_uhdm_matches_real_surelog_exactly(string top, string src)
    {
        if (!ToolsAvailable() || Run("test", "-x", Bin + "/surelog") is not { Rc: 0 }) return;
        var dir = Path.Combine(Path.GetTempPath(), "vfe_interop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var svPath = Path.Combine(dir, top + ".sv");
            File.WriteAllText(svPath, src);
            var slDir = Path.Combine(dir, "sl");
            Directory.CreateDirectory(slDir);
            var sl = Run(Bin + "/surelog", "-parse", "-elabuhdm", "-sverilog", "-nobuiltin", "-odir", ToToolPath(slDir), ToToolPath(svPath))!.Value;
            Assert.True(sl.Rc == 0, "surelog failed: " + sl.Output);
            var slJson = Path.Combine(dir, "sl.json");
            var n1 = Run(Bin + "/velosim-uhdm-normalize", ToToolPath(Path.Combine(slDir, "slpp_all", "surelog.uhdm")), ToToolPath(slJson), top)!.Value;
            Assert.True(n1.Rc == 0, "normalize(surelog) failed: " + n1.Output);

            var vfeJson = Path.Combine(dir, "vfe.json");
            var n2 = Run(Bin + "/velosim-uhdm-normalize", ToToolPath(WriteUhdm(dir, top, src, top)), ToToolPath(vfeJson), top)!.Value;
            Assert.True(n2.Rc == 0, "normalize(vfe) failed: " + n2.Output);
            Assert.Equal(File.ReadAllText(slJson), File.ReadAllText(vfeJson));
        }
        finally { Directory.Delete(dir, true); }
    }
}

/// <summary>Checks action transport without depending on external UHDM tools.</summary>
public sealed class ConcurrentActionTests
{
    /// <summary>Preserve assertion actions and report unrepresentable assumption actions.</summary>
    [Fact]
    public void ConcurrentActionSchema()
    {
        var valid = SyntaxTree.FromText("module t(input bit clk); int n; assume property (@(posedge clk) clk); assert property (@(posedge clk) clk) else n++; assume property (@(posedge clk) clk) else n++; endmodule");
        var result = UhdmElaborator.Elaborate(valid, new ElaborationOptions());
        Assert.True(result.Ok);
        var assertions = result.Database.GetFactory(UhdmObjectType.AssertStmt).ToArray();
        Assert.Equal(2, assertions.Length);
        Assert.All(assertions, a => Assert.NotNull(a.GetFieldRef("Else_stmt")));
        Assert.Contains(assertions, a => a.GetFieldList("Attributes").Any(attr => attr.Name == "vfe.assume.1"));
        var bad = SyntaxTree.FromText("module t(input bit clk); int n;\ncover property (@(posedge clk) clk) else n++; endmodule");
        var rejected = UhdmElaborator.Elaborate(bad, new ElaborationOptions());
        var error = Assert.Single(rejected.Errors);
        Assert.StartsWith("VFE_UNSUPPORTED_SVA_ELSE ", error);
        Assert.Contains(":2 ", error);
    }
}

/// <summary>Check explicit identity for updates without merging independent evaluations.</summary>
public sealed class IndexedUpdateTests
{
    /// <summary>Only the three read-modify-write operations should share their LHS.</summary>
    [Fact]
    public void IndexedUpdateIdentity()
    {
        var tree = SyntaxTree.FromText("module t; int a[4]; int i; initial begin a[i]++; --a[i]; a[i] += 3; a[i] = a[i] + 1; end endmodule");
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(result.Ok);
        var assignments = result.Database.GetFactory(UhdmObjectType.Assignment);
        Assert.Equal(4, assignments.Count);
        Assert.Equal(3, assignments.Count(a => ReferenceEquals(a.GetFieldRef("Lhs"),
            a.GetFieldRef("Rhs")!.GetFieldList("Operands")[0])));
    }
}

/// <summary>Parallel blocks must retain their actual barrier policy.</summary>
public sealed class ForkJoinTests
{
    /// <summary>Check both named and anonymous fork nodes.</summary>
    [Fact]
    public void ForkJoinModes()
    {
        var tree = SyntaxTree.FromText("module t; int x; initial fork x=1; join initial fork x=2; join_none initial fork : f x=3; join_any initial begin wait fork; disable fork; end endmodule");
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(result.Ok);
        Assert.Single(result.Database.GetFactory(UhdmObjectType.WaitFork));
        Assert.Single(result.Database.GetFactory(UhdmObjectType.DisableFork));
        var plain = result.Database.GetFactory(UhdmObjectType.ForkStmt);
        var named = result.Database.GetFactory(UhdmObjectType.NamedFork);
        Assert.Equal(new long[] { 0, 1 }, plain.Select(n => n.GetFieldInt("VpiJoinType")));
        Assert.Equal(2L, Assert.Single(named).GetFieldInt("VpiJoinType"));
    }
}

/// <summary>Preserve conditional suspension, including empty bodies.</summary>
public sealed class ConditionalWaitTests
{
    /// <summary>Keep the predicate and controlled assignment on the wait node.</summary>
    [Fact]
    public void ConditionalWait()
    {
        var tree = SyntaxTree.FromText("module t; bit a,b; initial begin wait(a) b=1; wait(b); end endmodule");
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(result.Ok);
        var waits = result.Database.GetFactory(UhdmObjectType.WaitStmt);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, w => Assert.NotNull(w.GetFieldRef("VpiCondition")));
        Assert.NotNull(waits[0].GetFieldRef("VpiStmt"));
    }
}

/// <summary>Check reversed streaming with a short high group.</summary>
public sealed class PartialStreamTests
{
    /// <summary>Never silently accept a slice of no bits. A string can be streamed.</summary>
    [Fact]
    public void PartialStreamErrors()
    {
        var tree = SyntaxTree.FromText("module t; bit [64:0] x,y; string s; bit [3:0] a, b; initial begin y={<<0{x}}; y={<<0{a, b}}; y={<<{s}}; end endmodule");
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.Equal(2, result.Database.Errors.Count);
        Assert.All(result.Database.Errors, msg =>
        {
            Assert.StartsWith("VFE_STREAM_SLICE ", msg);
            Assert.Contains(":1 ", msg);
        });
    }

    /// <summary>Lower wide (>64-slice), partial non-identifier, and multi-item reverse streaming to VpiStreamRLOp.</summary>
    [Fact]
    public void WideAndMultiItemStreamRL()
    {
        var tree = SyntaxTree.FromText("module t; bit [64:0] x,y; bit [3:0] a,b; bit [7:0] z; initial begin y={<<1{x}}; y={<<3{x+x}}; z={<<4{a,b}}; end endmodule");
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(result.Ok, string.Join("\n", result.Database.Errors));
        var ops = result.Database.GetFactory(UhdmObjectType.Operation)
            .Where(o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamRLOp)
            .ToArray();
        Assert.Equal(3, ops.Length);
        Assert.Equal(1L, ops[0].GetFieldInt("VpiSize"));
        Assert.Single(ops[0].GetFieldList("Operands"));
        Assert.Equal(3L, ops[1].GetFieldInt("VpiSize"));
        Assert.Single(ops[1].GetFieldList("Operands"));
        Assert.Equal(4L, ops[2].GetFieldInt("VpiSize"));
        Assert.Equal(2, ops[2].GetFieldList("Operands").Count);
    }

    /// <summary>Preserve declared direction and offset when grouping low bits first.</summary>
    [Fact]
    public void PartialStream()
    {
        var tree = SyntaxTree.FromText("module t; bit [3:0] x; bit [0:3] a; bit [7:4] b; bit [3:0] y; initial begin y={<<3{x}}; y={<<3{a}}; y={<<3{b}}; end endmodule");
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(result.Ok);
        // A reversal stays one stream operator, so a wider target can be left-aligned
        // (IEEE 1800-2023 11.4.14). The operand's declaration keeps its direction.
        var ops = result.Database.GetFactory(UhdmObjectType.Operation);
        Assert.Equal(3, ops.Count);
        string[] names = ["x", "a", "b"];
        for (int i = 0; i < names.Length; ++i)
        {
            Assert.Equal(UhdmVpi.VpiStreamRLOp, ops[i].GetFieldInt("VpiOpType"));
            Assert.Equal(3L, ops[i].GetFieldInt("VpiSize"));
            var operand = Assert.Single(ops[i].GetFieldList("Operands"));
            Assert.Equal(names[i], operand.Name);
            Assert.NotNull(operand.GetFieldRef("Actual_group"));
        }
    }
}

/// <summary>Resolve earlier declarations in the current package.</summary>
public sealed class PackageSelfTypeTests
{
    /// <summary>Do not manufacture a one-bit type for a missing alias.</summary>
    [Fact]
    public void MissingType()
    {
        var tree = SyntaxTree.FromText("package P; typedef P::missing bad_t; endpackage module t; import P::*; bad_t v; endmodule");
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.Contains(result.Database.Errors, e => e.StartsWith("VFE_PACKAGE_TYPE ", StringComparison.Ordinal));
    }

    /// <summary>Qualification must preserve the original packed width.</summary>
    [Fact]
    public void PackageSelfType()
    {
        var tree = SyntaxTree.FromText("package P; typedef logic [11:0] word_t; typedef P::word_t alias_t; endpackage module t; P::alias_t a; endmodule");
        var result = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(result.Ok);
        var variable = Assert.Single(result.Database.GetFactory(UhdmObjectType.LogicVar));
        Assert.Equal("a", variable.Name);
        Assert.Equal(12L, variable.GetFieldInt("VpiSize"));
    }
}

/// <summary>Wave 230 package variables, $unit, mixed-string unpacked structs, gates/UDPs, and timescale round-trips.</summary>
public sealed class Wave230ParityTests
{
    /// <summary>Resolve $unit:: calls/variables and package scalars.</summary>
    [Fact]
    public void PackageAndUnitVarsRoundTrip()
    {
        const string src = "typedef int u_t; int uv = 3; function automatic int uf(int x); return x + 1; endfunction package pkga; int pvar = 5; class C; function int getpvar(); return pvar; endfunction endclass endpackage module t; pkga::C c; initial begin pkga::pvar = $unit::uf($unit::uv); end endmodule";
        var tree = SyntaxTree.FromText(src, "pkgunit.sv");
        var res = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(res.Ok, string.Join("\n", res.Database.Errors));
        var rt = UhdmDatabase.Load(res.Database.ToPackedBytes());
        Assert.Contains(rt.GetFactory(UhdmObjectType.FuncCall), f => f.Name == "uf" && f.GetFieldRef("Function") != null);
        Assert.Contains(rt.GetFactory(UhdmObjectType.RefObj), r => r.Name == "pkga::pvar" && r.GetFieldRef("Actual_group") != null);
    }

    /// <summary>Keep non-packed mixed-string structs out of packed PartSelect slicing.</summary>
    [Fact]
    public void MixedStringStructUsesHierPath()
    {
        const string src = "package pkg; typedef struct { string a, b; struct { bit a, b; } has; } strings; endpackage module t; initial begin pkg::strings s; s.a = \"hi\"; s.has.b = 1'b1; end endmodule";
        var tree = SyntaxTree.FromText(src, "mix.sv");
        var res = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(res.Ok, string.Join("\n", res.Database.Errors));
        var rt = UhdmDatabase.Load(res.Database.ToPackedBytes());
        Assert.Empty(rt.GetFactory(UhdmObjectType.PartSelect));
        Assert.Contains(rt.GetFactory(UhdmObjectType.HierPath), h => h.Name == "s.a");
        Assert.Contains(rt.GetFactory(UhdmObjectType.HierPath), h => h.Name == "s.has.b");
    }

    /// <summary>Lower built-in gates and UDPs to UHDM nodes.</summary>
    [Fact]
    public void GatesAndUdpLowering()
    {
        const string src = "primitive my_udp(output z, input a, input b); table 0 ? : 0; 1 1 : 1; endtable endprimitive module t; logic a, b, y, u; and g(y, a, b); my_udp(u, a, b); endmodule";
        var tree = SyntaxTree.FromText(src, "udp.sv");
        var res = UhdmElaborator.Elaborate(tree, new ElaborationOptions());
        Assert.True(res.Ok, string.Join("\n", res.Database.Errors));
        var rt = UhdmDatabase.Load(res.Database.ToPackedBytes());
        Assert.Single(rt.GetFactory(UhdmObjectType.Gate));
        Assert.Single(rt.GetFactory(UhdmObjectType.UdpDefn));
        Assert.Single(rt.GetFactory(UhdmObjectType.Udp));
    }
}

