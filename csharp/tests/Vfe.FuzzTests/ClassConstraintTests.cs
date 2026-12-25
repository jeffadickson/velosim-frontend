using CsCheck;
using RailwayForge;
using Vfe.Diagnostics;
using Vfe.Syntax;
using Vfe.Uhdm;

namespace Vfe.FuzzTests;

/// <summary>Exercise the serialized constraint contract through real source input.</summary>
public sealed class ClassConstraintTests
{
    /// <summary>A legal constraint without a specialized form belongs to the general solver.</summary>
    private static void AssertGeneralDraw(Result<UhdmDatabase,VfeError> result)
    {
        Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
        var graph=UhdmDatabase.Load(db!.ToPackedBytes());
        Assert.Contains(graph.GetFactory(UhdmObjectType.ClassDefn),
            cls=>cls.GetFieldList("Attributes").Any(tag=>tag.Name=="vfe.general_draw.1"));
    }

    /// <summary>The nodes of a type without those in the second, general form of a specialized constraint.</summary>
    private static List<UhdmNode> SpecializedNodes(UhdmDatabase graph,UhdmObjectType type)
    {
        HashSet<UhdmNode> spare=new(ReferenceEqualityComparer.Instance);
        var open=new Stack<UhdmNode>(graph.GetFactory(UhdmObjectType.SysFuncCall).Where(call=>call.Name=="vfe.c.spare"));
        while (open.TryPop(out var node))
        {
            if (!spare.Add(node)) continue;
            foreach (string list in (string[])["Tf_call_args","Operands","Path_elems"])
                foreach (var child in node.GetFieldList(list)) open.Push(child);
            foreach (string field in (string[])["Prefix","VpiIndex","With"])
                if (node.GetFieldRef(field) is { } child) open.Push(child);
        }
        return graph.GetFactory(type).Where(node=>!spare.Contains(node)).ToList();
    }

    /// <summary>Keep randomized subscripts symbolic, and draw a non-iterator select with the general solver.</summary>
    [Fact]
    public void SequenceSelections_KeepSeparateRoles()
    {
        var gen=Gen.Select(Gen.Int[1,31],Gen.Int[0,999],Gen.Bool,Gen.Bool,
            static (width,key,queue,wrong)=>(width,key,queue,wrong));
        Check.Sample(gen,sample=>
        {
            var (width,key,queue,wrong)=sample;
            var idx=$"index{key}";
            var it=$"cursor{key}";
            var use=wrong ? idx : it;
            string source=$$"""
                class Block;
                  rand bit [{{width-1}}:0] data[{{(queue ? "$" : "")}}];
                  rand int {{idx}};
                  rand bit [{{width-1}}:0] selected;
                  constraint select_c { selected == data[{{idx}}]; }
                  constraint legal { foreach(data[{{it}}]) data[{{use}}] inside {0,1}; }
                endclass
                module t; Block b; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool valid=result.TryGetValue(out var db,out var error);
            if (wrong)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(valid,error?.Message);
            var g=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=Assert.Single(g.GetFactory(UhdmObjectType.ClassDefn));
            Assert.Equal(queue ? UhdmVpi.VpiQueueArray : UhdmVpi.VpiDynamicArray,
                cls.GetFieldList("Variables").Single(v=>v.Name=="data").GetFieldInt("VpiArrayType"));
            var selectors=cls.GetFieldList("Constraints").Select(c=>
                Assert.Single(c.GetFieldList("Constraint_items")).GetFieldList("Operands")[0]).ToArray();
            Assert.Equal("vfe.array.select",selectors[0].Name);
            Assert.Equal(idx,selectors[0].GetFieldList("Tf_call_args")[1].Name);
            Assert.Equal("vfe.array.each",selectors[1].Name);
            Assert.Equal("data",Assert.Single(selectors[1].GetFieldList("Tf_call_args")).Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,279001).ToString(),threads:1);
    }

    /// <summary>Vary per-value versus shared mass, and draw a non-iterator select with the general solver.</summary>
    [Fact]
    public void ForeachDistribution_PreservesWeights()
    {
        var gen=Gen.Select(Gen.Int[1,126],Gen.Int[0,255],Gen.Bool,Gen.Bool,
            static (upper,weight,share,wrong)=>(upper,weight,share,wrong));
        Check.Sample(gen,sample=>
        {
            var (upper,weight,share,wrong)=sample;
            var op=share ? ":/" : ":=";
            var use=wrong ? "other" : "i";
            string source=$$"""
                module t;
                  class Packet;
                    rand bit [7:0] data[4];
                    int other;
                    constraint c { foreach(data[i]) data[{{use}}] dist { [0:{{upper}}] {{op}} {{weight}}, 255 }; }
                  endclass
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool valid=result.TryGetValue(out var db,out var error);
            if (wrong)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(valid,error?.Message);
            var packed=UhdmDatabase.Load(db!.ToPackedBytes());
            var terms=Assert.Single(packed.GetFactory(UhdmObjectType.Constraint)).GetFieldList("Constraint_items");
            Assert.Equal(2,terms.Count);
            Assert.Equal(share ? "vfe.dist.foreach.range" : "vfe.dist.foreach.each",terms[0].Name);
            var args=terms[0].GetFieldList("Tf_call_args");
            Assert.Equal($"INT:{upper}",args[2].GetFieldString("VpiValue"));
            Assert.Equal($"INT:{weight}",args[3].GetFieldString("VpiValue"));
            Assert.Equal("INT:1",terms[1].GetFieldList("Tf_call_args")[3].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,278001).ToString(),threads:1);
    }

    /// <summary>Vary widths and iterator names, including a shadowed module variable.</summary>
    [Fact]
    public void FixedScope_BindsOnlyTheDeclaredIterator()
    {
        var gen=Gen.Select(Gen.Int[3,128],Gen.Int[0,99],Gen.Bool,
            static (width,key,invalid)=>(width,key,invalid));
        Check.Sample(gen,sample=>
        {
            var (width,key,invalid)=sample;
            var index=$"k{key}";
            var use=invalid ? "other" : index;
            string source=$$"""
                module t; bit [{{width-1}}:0] data[3]; int ok,other,{{index}};
                  initial ok=std::randomize(data) with {
                    foreach(data[{{index}}]) data[{{use}}]<{{width}}'d5;
                  };
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],
                new ElaborationOptions { TopModule="t" });
            bool valid=result.TryGetValue(out var db,out var error);
            if (invalid)
            {
                Assert.False(valid);
                Assert.Contains("VFE_UNSUPPORTED_SCOPE_RANDOMIZE",error!.Message);
                return;
            }
            Assert.True(valid,error?.Message);
            var packed=UhdmDatabase.Load(db!.ToPackedBytes());
            var loop=Assert.Single(packed.GetFactory(UhdmObjectType.ConstrForeach));
            var args=Assert.Single(loop.GetFieldList("Constraint_exprs")).GetFieldList("Operands");
            Assert.Equal(width,args[1].GetFieldInt("VpiSize"));
            Assert.Same(Assert.Single(loop.GetFieldList("VpiLoopVars")),
                args[0].GetFieldRef("VpiIndex")!.GetFieldRef("Actual_group"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,273001).ToString(),threads:1);
    }

    // Walk through distinct inheritance depths to exercise lexical lookup
    // independently of the receiver instance.
    [Fact]
    public void LocalQualifier_PreservesInheritedOwnerAcrossPacking()
    {
        var gen=Gen.Select(Gen.Int[1,500],Gen.Int[0,6],Gen.Bool,
            static (key,depth,qualified)=>(key,depth,qualified));
        Check.Sample(gen,sample=>
        {
            var (key,depth,qualified)=sample;
            string name=$"limit{key}";
            string bases=string.Concat(Enumerable.Range(1,depth)
                .Select(i=>$"class B{i} extends B{i-1}; endclass "));
            string rhs=qualified ? "local::"+name : name;
            string source=$$"""
                class B0; int {{name}}; endclass
                {{bases}}
                class R extends B0; rand int x; endclass
                class C extends B{{depth}};
                  R r;
                  function void run();
                    begin
                      if (!r.randomize() with { x=={{rhs}}; }) $stop;
                    end
                  endfunction
                endclass
                module t; C caller; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],
                new ElaborationOptions { TopModule="t" });
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
            var op=Assert.Single(call.GetFieldRef("With")!.GetFieldList("Constraint_items"));
            var captured=op.GetFieldList("Operands")[1].GetFieldRef("Actual_group");
            if (qualified)
            {
                var first=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="B0");
                Assert.Same(Assert.Single(first.GetFieldList("Variables")),captured);
            }
            else Assert.Null(captured);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,268001).ToString(),threads:1);
    }

    /// <summary>Integer arguments never request validation-only semantics.</summary>
    [Fact]
    public void StateChecks_PreserveNull()
    {
        Check.Sample(Gen.Int[0,127],value=>
        {
            string source="class C; rand int a; int limit; constraint hi {a<=limit;} endclass "+
                "module t; C c; int ok; initial begin c=new; ok=c.randomize(null); ok=c.randomize("+value+"); end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var calls=graph.GetFactory(UhdmObjectType.MethodFuncCall).Where(n=>n.Name=="randomize");
            var args=calls.Select(n=>Assert.Single(n.GetFieldList("Tf_call_args"))).ToList();
            Assert.Equal(2,args.Count);
            Assert.Single(args,a=>a.ObjectType==UhdmObjectType.SysFuncCall && a.Name=="vfe.check_only.1");
            Assert.Single(args,a=>a.ObjectType==UhdmObjectType.Constant);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,306001).ToString(),threads:1);
    }

    /// <summary>Check decimal lexer and round-trip export against exactly representable dyadic values.</summary>
    [Fact]
    public void Binary64_ExactFractionAndExponent()
    {
        var gen=Gen.Select(Gen.Int[0,65535],Gen.Bool,static (n,exp)=>(n,exp));
        Check.Sample(gen,sample=>
        {
            var (n,exp)=sample;
            string literal=n+(exp ? ".125e1" : ".125");
            string source="module t; real x; initial x="+literal+"; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var node=Assert.Single(graph.GetFactory(UhdmObjectType.Constant),c=>
                c.GetFieldInt("VpiConstType")==UhdmVpi.VpiRealConst);
            var value=node.GetFieldString("VpiValue");
            Assert.StartsWith("REAL:",value);
            var parsed=double.Parse(value.AsSpan(5),System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal((n*8+1)*(exp ? 10 : 1)/8.0,parsed);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,406002).ToString(),threads:1);
    }

    /// <summary>Nested cells preserve parameter widths and separate connection path components.</summary>
    [Fact]
    public void NestedInterface_PreservesEachPath()
    {
        var gen=Gen.Select(Gen.Int[2,4],Gen.Int[2,4],Gen.Int[5,30],Gen.Bool,
            static (m,n,width,bad)=>(m,n,width,bad));
        Check.Sample(gen,sample=>
        {
            var (m,n,width,bad)=sample;
            string dims=bad ? "[2]" : "";
            string source=$$"""
                interface leaf #(parameter W=2); logic [W-1:0] data; endinterface
                interface bus; leaf #({{width}}) nested{{dims}}(); endinterface
                module sink(bus b[{{m}}][{{n}}]); endmodule
                module t; bus x[{{m}}][{{n}}](); sink s(x); endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var ok=result.TryGetValue(out var db,out var reason);
            if (bad)
            {
                Assert.False(ok);
                Assert.Contains("VFE_INTERFACE_SHAPE",reason!.Message);
                return;
            }
            Assert.True(ok,reason?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var ports=graph.GetFactory(UhdmObjectType.Port).ToDictionary(p=>p.Name);
            Assert.Equal(m*n,ports.Count);
            for (int i=0;i<m;i++)
            for (int j=0;j<n;j++)
            {
                var port=ports[$"b[{i}][{j}].nested.data"];
                Assert.Equal((long)width,port.GetFieldRef("Low_conn")!.GetFieldRef("Actual_group")!.GetFieldInt("VpiSize"));
                var path=port.GetFieldRef("High_conn")!.GetFieldList("Path_elems");
                Assert.Equal(new[]{$"x[{i}][{j}]","nested","data"},path.Select(v=>v.Name).ToArray());
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,418001).ToString(),threads:1);
    }

    /// <summary>Implicit enumeration increments must survive initializer packing.</summary>
    [Fact]
    public void EnumInitializer_UsesDeclaredValue()
    {
        var gen=Gen.Select(Gen.Int[1,1000],Gen.Bool,Gen.Bool,static (n,reverse,live)=>(n,reverse,live));
        Check.Sample(gen,sample=>
        {
            var (n,reverse,live)=sample;
            string a=reverse ? "B" : "A", b=live ? "v" : reverse ? "A" : "B";
            var source=$$"""
                module t;
                  typedef enum int {A={{n}},B} tag_t;
                  int v;
                  const int labels[2]='{ {{a}}, {{b}} };
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var ok=result.TryGetValue(out var db,out var reason);
            Assert.True(ok,reason?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var values=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar)).GetFieldRef("Expr")!.GetFieldList("Operands");
            Assert.Equal("INT:"+(reverse ? n+1 : n),values[0].GetFieldString("VpiValue"));
            // A variable is a legal element. Its value is read when the simulation starts.
            if (live) Assert.Equal("v",values[1].Name);
            else Assert.Equal("INT:"+(reverse ? n : n+1),values[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,417001).ToString(),threads:1);
    }

    /// <summary>Nested lookups must never substitute a same-named local or sibling array.</summary>
    [Fact]
    public void HierarchicalArray_BindsSelectedInstance()
    {
        var gen=Gen.Select(Gen.Int[2,7],Gen.Bool,Gen.Bool,
            static (n,other,relay)=>(n,other,relay));
        Check.Sample(gen,sample=>
        {
            var (n,other,relay)=sample;
            string name=other ? "second" : "first";
            string prefix=relay ? "u." : "";
            string source=$$"""
                module bank; int mem[{{n}}][2]; endmodule
                module mid; bank first(); bank second(); endmodule
                module t;
                  mid u(); bank first(); bank second();
                  int mem[2][2], i,j,x;
                  initial x={{prefix}}{{name}}.mem[i][j];
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],
                new ElaborationOptions {TopModule="t",FlattenMultidimArrays=true});
            Assert.True(result.TryGetValue(out var db,out var reason),reason?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var node=Assert.Single(graph.GetFactory(UhdmObjectType.BitSelect));
            var child=node.GetFieldRef("Actual_group")!.Parent!;
            Assert.Equal(name,child.Name);
            Assert.Equal(relay ? "u" : "t",child.Parent!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,416001).ToString(),threads:1);
    }

    /// <summary>Every formal position must select the corresponding concrete tuple.</summary>
    [Fact]
    public void InterfaceShape_MapsDeclarationOrder()
    {
        var gen=Gen.Select(Gen.Int[2,5],Gen.Int[2,5],Gen.Bool,Gen.Bool,Gen.Bool,
            static (rows,cols,down,right,bad)=>(rows,cols,down,right,bad));
        Check.Sample(gen,sample=>
        {
            var (rows,cols,down,right,bad)=sample;
            static string Range(int n,bool reverse)=>reverse ? $"[{n-2}:-1]" : $"[-1:{n-2}]";
            string actual=Range(rows,down)+Range(cols+(bad ? 1 : 0),right);
            string source=$"interface bus; int v; endinterface module peer(interface p[{rows}][{cols}]); endmodule module t; bus a{actual}(); peer u(a); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var ok=result.TryGetValue(out var db,out var reason);
            if (bad)
            {
                Assert.False(ok);
                Assert.Contains("VFE_INTERFACE_SHAPE",reason!.Message);
                return;
            }
            Assert.True(ok,reason?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var ports=graph.GetFactory(UhdmObjectType.Port).ToDictionary(p=>p.Name);
            Assert.Equal(rows*cols,ports.Count);
            for (int i=0;i<rows;i++)
            for (int j=0;j<cols;j++)
            {
                int x=down ? rows-2-i : i-1, y=right ? cols-2-j : j-1;
                var connection=ports[$"p[{i}][{j}].v"].GetFieldRef("High_conn")!;
                Assert.Equal($"a[{x}][{y}].v",connection.GetFieldString("VpiFullName"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,414001).ToString(),threads:1);
    }

    /// <summary>Interleaved scalar connections cannot shift or replace interface bindings.</summary>
    [Fact]
    public void GenericInterface_ForwardsParameterWidths()
    {
        var gen=Gen.Select(Gen.Int[2,29],Gen.Bool,Gen.Bool,Gen.Bool,
            static (width,named,swap,bad)=>(width,named,swap,bad));
        Check.Sample(gen,sample=>
        {
            var (width,named,swap,bad)=sample;
            string left=swap ? "b" : "a", right=swap ? "a" : "b";
            if (bad) right="bogus";
            string args=named ? $".right({right}),.en(1'b1),.left({left})" : $"{left},1'b1,{right}";
            string source=$$"""
                interface payload #(parameter W=1); logic [W-1:0] data; endinterface
                module sink(interface x); localparam int n=x.W; endmodule
                module hop(interface left, input logic en, interface right);
                  sink l(left); sink r(.x(right));
                endmodule
                module t;
                  int bogus;
                  payload #({{width}}) a(); payload #({{width+1}}) b();
                  hop u({{args}});
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var ok=result.TryGetValue(out var db,out var reason);
            if (bad)
            {
                Assert.False(ok);
                Assert.Contains("VFE_GENERIC_INTERFACE",reason!.Message);
                return;
            }
            Assert.True(ok,reason?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var sizes=graph.GetFactory(UhdmObjectType.Port).Where(p=>p.Name=="x.data")
                .Select(p=>p.GetFieldRef("Low_conn")!.GetFieldRef("Actual_group")!.GetFieldInt("VpiSize")).ToArray();
            Assert.Equal(new long[]{swap ? width+1 : width,swap ? width : width+1},sizes);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,413001).ToString(),threads:1);
    }

    /// <summary>Projection binders shadow scalars but cannot capture an unrelated index.</summary>
    [Fact]
    public void ArrayMethod_IteratorOwnership()
    {
        var gen=Gen.Select(Gen.Int[1,99],Gen.Bool,Gen.Bool,Gen.Bool,Gen.Bool,
            static (n,explicitName,dynamicSize,bad,call)=>(n,explicitName,dynamicSize,bad,call));
        Check.Sample(gen,sample=>
        {
            var (n,explicitName,dynamicSize,bad,call)=sample;
            string name=explicitName ? $"value{n}" : "item";
            string arg=explicitName ? $"({name})" : "";
            string index=(bad ? "other" : name)+".index"+(call ? "()" : "");
            string dim=dynamicSize ? "[]" : $"[{n}]";
            string source=$"module t; int a{dim}, {name}, other, q[$]; initial q=a.find_index{arg} with ({index} < {name}); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var ok=result.TryGetValue(out var db,out var reason);
            if (bad)
            {
                Assert.False(ok);
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_METHOD",reason!.Message);
                return;
            }
            Assert.True(ok,reason?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var method=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
            var operands=method.GetFieldRef("With")!.GetFieldList("Operands");
            Assert.Equal(2,operands.Count);
            for (int i=0;i<2;i++)
            {
                var target=operands[i].GetFieldRef("Actual_group")!;
                Assert.Same(method,target.Parent);
                Assert.Equal(i==0 ? name+".index" : name,target.Name);
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,412001).ToString(),threads:1);
    }

    /// <summary>Every value keeps its declaration position, whichever way each axis runs.</summary>
    [Fact]
    public void FixedInitializer_PreservesMixedDirections()
    {
        var gen=Gen.Select(Gen.Int[2,6],Gen.Int[2,6],Gen.Bool,Gen.Bool,Gen.Bool,
            static (rows,cols,down,right,bad)=>(rows,cols,down,right,bad));
        Check.Sample(gen,sample=>
        {
            var (rows,cols,down,right,bad)=sample;
            static string Range(int n,bool reverse) => reverse ? $"[{n+1}:2]" : $"[2:{n+1}]";
            var data=Enumerable.Range(0,rows).Select(i=>
                "'{"+string.Join(",",Enumerable.Range(1+i*cols,cols-(bad && i==rows-1 ? 1 : 0)))+"}");
            string source="module t; int a"+Range(rows,down)+Range(cols,right)+"='{"+string.Join(",",data)+"}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var ok=result.TryGetValue(out var db,out var reason);
            if (bad)
            {
                Assert.False(ok);
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_INITIALIZER",reason!.Message);
                return;
            }
            Assert.True(ok,reason?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var values=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar)).GetFieldRef("Expr")!.GetFieldList("Operands");
            Assert.Equal(rows*cols,values.Count);
            // Declaration order whatever the bounds: the reader maps each value to
            // its slot from vfe.fixed_axis.1, so a reversed axis stays listed as written.
            for (int i=0;i<rows*cols;i++)
                Assert.Equal("INT:"+(i+1),values[i].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,411001).ToString(),threads:1);
    }

    /// <summary>Alias width comes from its defining scope. The default cannot collide with an explicit key.</summary>
    [Fact]
    public void MapAlias_DefinitionScopeAndDefaults()
    {
        var gen=Gen.Select(Gen.Int[1,15],Gen.Int[0,65535],Gen.Bool,Gen.Bool,
            static (bits,key,first,bad)=>(bits,key,first,bad));
        Check.Sample(gen,sample=>
        {
            var (bits,key,first,bad)=sample;
            var entry=$"{key}:7";
            var fallback="default:4";
            var pairs=first ? fallback+","+entry : entry+","+fallback;
            if (bad) pairs+=",default:3";
            var source=$$"""
                module t;
                  typedef bit [{{bits-1}}:0] key_t;
                  typedef int alias_t[key_t];
                  initial begin
                    typedef bit [30:0] key_t;
                    alias_t data;
                    data='{ {{pairs}} };
                  end
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var accepted=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(accepted);
                Assert.Contains("VFE_UNSUPPORTED_MAP_PATTERN",error!.Message);
                return;
            }
            Assert.True(accepted,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var args=Assert.Single(graph.GetFactory(UhdmObjectType.Operation)).GetFieldList("Operands");
            Assert.Equal(3,args.Count);
            Assert.Equal((long)bits,args[0].GetFieldInt("VpiSize"));
            Assert.Equal(key%(1<<bits),Convert.ToInt32(args[0].GetFieldString("VpiValue")[4..],16));
            Assert.Equal("default",args[2].Name);
            Assert.Equal("INT:4",args[2].GetFieldRef("Pattern")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,410001).ToString(),threads:1);
    }

    /// <summary>Check the full serialized tuple against independent integer arithmetic, including malformed rows.</summary>
    [Fact]
    public void TypedMap_SeparateAxesAndCursorEffects()
    {
        var gen=Gen.Select(Gen.Int[1,32],Gen.Int[1,64],Gen.Int[0,65535],Gen.Int[0,65535],Gen.Bool,
            static (w,h,x,y,bad)=>(w,h,x,y,bad));
        Check.Sample(gen,sample=>
        {
            var (w,h,x,y,bad)=sample;
            var inner=bad ? "" : $"[{y}]";
            var source=$"module t; logic [7:0] grid[logic [{w-1}:0]][bit [{h-1}:0]]; int m[int],i; initial begin grid[{x}]{inner}=1; m[i++]=2; end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var accepted=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(accepted);
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE",error!.Message);
                return;
            }
            Assert.True(accepted,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var keys=graph.GetFactory(UhdmObjectType.BitSelect).ToDictionary(k=>k.Name,k=>k.GetFieldRef("VpiIndex")!);
            Assert.Equal((long)(w+h),keys["grid"].GetFieldInt("VpiSize"));
            var expected=(((UInt128)x % ((UInt128)1<<w))<<h) + (UInt128)y % ((UInt128)1<<h);
            var hex=keys["grid"].GetFieldString("VpiValue");
            Assert.StartsWith("HEX:",hex);
            Assert.Equal(expected,UInt128.Parse(hex.AsSpan(4),System.Globalization.NumberStyles.HexNumber));
            Assert.Equal((long)UhdmVpi.VpiPostIncOp,keys["m"].GetFieldInt("VpiOpType"));
            var operands=keys["m"].GetFieldList("Operands");
            Assert.Equal("i",operands[0].Name);
            Assert.Same(operands[0],operands[1].GetFieldList("Operands")[0]);
            Assert.Equal((long)UhdmVpi.VpiAddOp,operands[1].GetFieldInt("VpiOpType"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,409001).ToString(),threads:1);
    }

    /// <summary>Repeated offsets retain their own signed operator, magnitude and state declaration.</summary>
    [Fact]
    public void StateWindows_KeepIndependentOperands()
    {
        var gen=Gen.Select(Gen.Int[0,9999],Gen.Bool,Gen.Bool,Gen.Bool,static (n,sub,equal,bad)=>(n,sub,equal,bad));
        Check.Sample(gen,sample=>
        {
            var (n,sub,equal,bad)=sample;
            var op=sub ? "-" : "+";
            var cmp=equal ? ">=" : ">";
            var rhs=bad ? "missing" : "s";
            var source=$"class C; rand int x; int s,hi; constraint w {{ x {cmp} {rhs} {op} {n}; x < hi + 1; }} endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var accepted=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(accepted);
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(accepted,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var terms=Assert.Single(graph.GetFactory(UhdmObjectType.Constraint)).GetFieldList("Constraint_items");
            Assert.Equal(2,terms.Count);
            Assert.Equal((long)(equal ? UhdmVpi.VpiGeOp : UhdmVpi.VpiGtOp),terms[0].GetFieldInt("VpiOpType"));
            var expr=terms[0].GetFieldList("Operands")[1];
            Assert.Equal((long)(sub ? UhdmVpi.VpiSubOp : UhdmVpi.VpiAddOp),expr.GetFieldInt("VpiOpType"));
            var args=expr.GetFieldList("Operands");
            Assert.Equal("s",args[0].GetFieldRef("Actual_group")!.Name);
            Assert.Equal("INT:"+n,args[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,408001).ToString(),threads:1);
    }

    /// <summary>Distinguish the selected row from its size limit across both call spellings.</summary>
    [Fact]
    public void RaggedSizes_PreserveSubscriptAndLimit()
    {
        var gen=Gen.Select(Gen.Int[0,127],Gen.Int[1,1024],Gen.Bool,Gen.Bool,static (i,n,call,bad)=>(i,n,call,bad));
        Check.Sample(gen,sample=>
        {
            var (i,n,call,bad)=sample;
            var suffix=bad ? "(0)" : call ? "()" : "";
            var source=$"class C; rand int a[][]; constraint b {{ a[{i}].size{suffix} < {n}; }} endclass module t; C obj; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var accepted=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(accepted);
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(accepted,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var rule=Assert.Single(graph.GetFactory(UhdmObjectType.Constraint));
            var args=Assert.Single(rule.GetFieldList("Constraint_items")).GetFieldList("Operands");
            Assert.Equal("vfe.array.row_size",args[0].Name);
            Assert.Equal("INT:"+i,args[0].GetFieldList("Tf_call_args")[1].GetFieldString("VpiValue"));
            Assert.Equal("INT:"+n,args[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,407001).ToString(),threads:1);
    }

    /// <summary>Only argument nodes consume a positional slot. An empty slot never supplies a value.</summary>
    [Fact]
    public void InterfaceCall_PositionalArity()
    {
        Check.Sample(Gen.Select(Gen.Int[1,6],Gen.Int[0,6],Gen.Bool,static (n,m,gap)=>(n,m,gap)),sample=>
        {
            var (n,m,gap)=sample;
            string formals=string.Join(",",Enumerable.Range(1,n).Select(i=>"input int x"+i));
            string args=string.Join(",",Enumerable.Range(1,m).Select(i=>gap && i==1 ? "" : i.ToString()));
            string source="interface b; task f("+formals+"); endtask endinterface "+
                "module sink(interface p); initial p.f("+args+"); endmodule module t; b bus(); sink s(bus); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool ok=result.TryGetValue(out var db,out var error);
            Assert.Equal(n==m && !gap,ok);
            if (ok)
            {
                var graph=UhdmDatabase.Load(db!.ToPackedBytes());
                var call=Assert.Single(graph.GetFactory(UhdmObjectType.TaskCall));
                Assert.Equal(n,call.GetFieldList("Tf_call_args").Count);
            }
            else Assert.Contains("VFE_INTERFACE_CALL",error!.Message);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,427001).ToString(),threads:1);
    }

    /// <summary>Both indexed syntaxes describe an interval, ordered by the actual interface declaration.</summary>
    [Fact]
    public void InterfaceSlice_MapsAscendingAndDescending()
    {
        Check.Sample(Gen.Select(Gen.Int[1,4],Gen.Int[-5,5],Gen.Bool,Gen.Bool,static (n,start,down,minus)=>(n,start,down,minus)),
            sample=>
            {
                var (n,start,down,minus)=sample;
                int end=start+n-1;
                string actual=down ? $"[{end+1}:{start-1}]" : $"[{start-1}:{end+1}]";
                string part=minus ? $"{end}-:{n}" : $"{start}+:{n}";
                string source=$"interface bus; int v; endinterface module peer(bus p[{n}]); endmodule "+
                    $"module t; bus a{actual}(); peer u(a[{part}]); endmodule";
                var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
                Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
                var graph=UhdmDatabase.Load(db!.ToPackedBytes());
                var ports=graph.GetFactory(UhdmObjectType.Port).ToDictionary(p=>p.Name);
                Assert.Equal(n,ports.Count);
                for (int i=0;i<n;i++)
                {
                    int expected=down ? end-i : start+i;
                    var connection=ports[$"p[{i}].v"].GetFieldRef("High_conn")!;
                    Assert.Equal($"a[{expected}].v",connection.GetFieldString("VpiFullName"));
                }
            },iter:FuzzConfig.IterCount,seed:new PCG(1,428001).ToString(),threads:1);
    }

    /// <summary>Use duplicate-key diagnostics to check signed widening and low-bit truncation.</summary>
    [Fact]
    public void ClassMap_LiteralConversion()
    {
        var gen=Gen.Select(Gen.Int[2,129],Gen.Bool,static (width,signed)=>(width,signed));
        Check.Sample(gen,pair=>
        {
            var (width,signed)=pair;
            string key=signed ? "8'shff" : "8'hff";
            string src="class C #(type K); rand int d[K]; function new; d='{"+key+":1,-1:2}; endfunction endclass "+
                "module t; C#(bit["+(width-1)+":0]) c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions {TopModule="t"});
            bool ok=result.TryGetValue(out var db,out var why);
            if (signed || width<=8)
            {
                Assert.False(ok);
                Assert.Contains("VFE_UNSUPPORTED_MAP_PATTERN",why!.Message);
            }
            else
            {
                Assert.True(ok,why?.Message);
                var graph=UhdmDatabase.Load(db!.ToPackedBytes());
                var slots=Assert.Single(graph.GetFactory(UhdmObjectType.Operation),
                    op=>op.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp).GetFieldList("Operands");
                Assert.NotEqual(slots[0].GetFieldString("VpiValue"),slots[2].GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,487002).ToString(),threads:1);
    }

    /// <summary>Inherited labels use the declaring class even with a conflicting module symbol.</summary>
    [Fact]
    public void EnumLabel_Inherited()
    {
        Check.Sample(Gen.Int[1,255],n=>
        {
            string src="class B; typedef enum int {Tag="+n+"} E; endclass class D extends B; endclass "+
                "module t; typedef enum int {Tag=0} Other; D d; int code; initial code=d.Tag; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var rhs=Assert.Single(graph.GetFactory(UhdmObjectType.Assignment)).GetFieldRef("Rhs")!;
            Assert.Equal(UhdmObjectType.Constant,rhs.ObjectType);
            Assert.EndsWith(":"+n,rhs.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,489001).ToString(),threads:1);
    }

    /// <summary>Changing the function name must not turn a retained return into a folded constant.</summary>
    [Fact]
    public void StaticResult_Identity()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            var src=$"module t; function static int f{n}(); f{n}=f{n}+{n}; endfunction int a; initial a=f{n}(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.FuncCall),c=>c.Name==$"f{n}");
            var ret=call.GetFieldRef("Function")!.GetFieldRef("Return")!;
            Assert.Contains(ret.GetFieldList("Attributes"),a=>a.Name=="vfe.static_result.1");
        },iter:FuzzConfig.IterCount,seed:new PCG(1,573001).ToString(),threads:1);
    }

    /// <summary>Module, function and declaration lifetime qualifiers have decreasing scope.</summary>
    [Fact]
    public void LocalLifetime_Overrides()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            var options=new[]{"","automatic","static"};
            var outer=n%2==0;
            var fn=options[(n/2)%3];
            var local=options[(n/6)%3];
            string src=$"module {(outer?"automatic":"static")} t; function {fn} int f(); {local} int x{n}; return x{n}; endfunction endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var x=Assert.Single(graph.GetFactory(UhdmObjectType.IntVar),a=>a.Name==$"x{n}");
            bool automatic=fn.Length==0 ? outer : fn=="automatic";
            Assert.Equal(automatic,x.Parent!.GetFieldBool("VpiAutomatic"));
            Assert.Equal(local.Length==0 ? automatic : local=="automatic",x.GetFieldBool("VpiAutomatic"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,572001).ToString(),threads:1);
    }

    /// <summary>Automatic array initializers retain the declared result dimension on the return variable.</summary>
    [Fact]
    public void ArrayReturn_Activation()
    {
        Check.Sample(Gen.Int[1,256],n=>
        {
            var dim=n%2==0 ? "[]" : $"[{n}]";
            var src=$"module t; typedef int R{dim}; function automatic R gen(); R x; return x; endfunction "+
                "function automatic void f(); for(int i=0;i<2;i++) begin R dst=gen(); end endfunction endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var dst=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),a=>a.Name=="dst");
            Assert.True(dst.GetFieldBool("VpiAutomatic"));
            var ret=dst.GetFieldRef("Expr")!.GetFieldRef("Function")!.GetFieldRef("Return")!;
            var ts=ret.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
            Assert.Equal(n%2,ts.GetFieldList("Ranges").Count);
            Assert.Equal(dst.GetFieldInt("VpiArrayType"),ts.GetFieldInt("VpiArrayType"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,571001).ToString(),threads:1);
    }

    /// <summary>Map function declarations preserve typed and wildcard indices across serialization.</summary>
    [Fact]
    public void MapReturn_Domain()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            var key=new[]{"int","string","*"}[n%3];
            var src=$"module t; typedef string M[{key}]; function automatic M build{n}(); M m; return m; endfunction "+
                $"function automatic void f(); for(int i=0;i<2;i++) begin M dst=build{n}(); end endfunction endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var dst=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),a=>a.Name=="dst");
            Assert.True(dst.GetFieldBool("VpiAutomatic"));
            var ret=dst.GetFieldRef("Expr")!.GetFieldRef("Function")!.GetFieldRef("Return")!;
            var ts=ret.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
            Assert.Equal(key=="*" ? "assoc_wildcard" : "assoc_"+key,ts.Name);
            Assert.Equal(key=="*",ts.GetFieldRef("Index_typespec")==null);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,570001).ToString(),threads:1);
    }

    /// <summary>Packed iterator fields count from the rightmost bit of the whole value.</summary>
    [Fact]
    public void RecordIterator_Offsets()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            var field=new[]{"z","p.y","p.x"}[n%3];
            var src="module t; typedef struct packed {int x,y;} Pair; typedef struct packed {Pair p; int z;} Entry; "+
                $"Entry q[$]; int r{n}; initial q=q.find_last(r{n}) with (r{n}.{field}==1); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var slice=Assert.Single(graph.GetFactory(UhdmObjectType.PartSelect));
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),f=>f.Name=="find_last");
            Assert.Same(call,slice.GetFieldRef("Actual_group")!.GetFieldRef("Actual_group")!.Parent);
            Assert.EndsWith($":{32*(n%3)}",slice.GetFieldRef("Right_range")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,569001).ToString(),threads:1);
    }

    /// <summary>Renaming the iterator leaves the member's declaring class intact.</summary>
    [Fact]
    public void ClassKey_Identity()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            var src=$"class Key{n}; int id; endclass module t; Key{n} q[$]; int r{n}; "+
                $"initial q=q.unique(r{n}) with (r{n}.id); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),f=>f.Name=="unique");
            var path=call.GetFieldRef("With")!.GetFieldList("Path_elems");
            Assert.Same(call,path[0].GetFieldRef("Actual_group")!.Parent);
            Assert.Equal($"Key{n}",path[1].GetFieldRef("Actual_group")!.Parent!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,568001).ToString(),threads:1);
    }

    /// <summary>String methods bind to the iterator even when a numeric local shadows its name.</summary>
    [Fact]
    public void TextProjection_Receiver()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            string method=n%2==0?"toupper":"tolower";
            string suffix=n%4<2?"()":"";
            string src=$"module t; string q[$]; int k{n}; initial q=q.unique(k{n}) with (k{n}.{method}{suffix}); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),f=>f.Name=="unique");
            var key=call.GetFieldRef("With")!;
            Assert.Equal(method,key.Name);
            var receiver=key.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!;
            Assert.Equal(UhdmObjectType.StringVar,receiver.ObjectType);
            Assert.Same(call,receiver.Parent);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,567001).ToString(),threads:1);
    }

    /// <summary>A text initializer retains every item, even empty strings.</summary>
    [Fact]
    public void TextPattern_Cardinality()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            var items=string.Join(",",Enumerable.Range(0,1+n%12).Select(i=>i%2==0?"\"\"":$"\"value{n}\""));
            var src="module t; string words[$]='{"+items+"}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var array=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),v=>v.Name=="words");
            var pattern=array.GetFieldRef("Expr");
            Assert.NotNull(pattern);
            Assert.Equal(n%12+1,pattern.GetFieldList("Operands").Count);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,566001).ToString(),threads:1);
    }

    /// <summary>Cardinality and subject evaluation are independent of the return width.</summary>
    [Fact]
    public void FunctionMembership_Width()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            int width=1+n%32;
            string src=$"module t; int x; function bit [{width-1}:0] f(); x++; return x; endfunction "+
                $"initial if (f() inside {{1,[2:{n+2}]}}) $display(x); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.FuncCall),c=>c.Name=="f");
            Assert.Equal(width,call.GetFieldRef("Function")!.GetFieldInt("VpiSize"));
            var entries=call.Parent!.GetFieldList("Operands");
            Assert.Equal(3,entries.Count);
            Assert.Same(call,entries[0]);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,565001).ToString(),threads:1);
    }

    /// <summary>Adding alternatives never duplicates the method that produces the subject.</summary>
    [Fact]
    public void MethodMembership_OneSubject()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            var alternatives=string.Join(",",Enumerable.Range(1,n%12+1));
            var src="class C; function int read(); return 2; endfunction endclass "+
                $"module t; C handle{n}; initial if (handle{n}.read() inside {{[-2:0],{alternatives}}}) $display(1); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),c=>c.Name=="read");
            var operands=call.Parent!.GetFieldList("Operands");
            Assert.Equal(n%12+3,operands.Count);
            Assert.Same(call,operands[0]);
            Assert.Equal(UhdmObjectType.Range,operands[1].ObjectType);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,564001).ToString(),threads:1);
    }

    /// <summary>Only complete, identical fold chains can erase a fixed boundary.</summary>
    [Fact]
    public void FoldChain_Compatible()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            string[] methods=["sum","product","and","or","xor"];
            string outer=methods[n%5],inner=methods[(n/5)%5];
            string src=$"module t; byte m[{1+n%7}][{1+n%3}]; int x; initial x=m.{outer} with (item.{inner} with (item)); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            bool ok=result.TryGetValue(out var db,out var why);
            Assert.Equal(outer==inner,ok);
            if (!ok) Assert.Contains("VFE_UNSUPPORTED_ARRAY_METHOD",why!.Message);
            else
            {
                var graph=UhdmDatabase.Load(db!.ToPackedBytes());
                var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
                Assert.Equal(outer,call.Name);
                Assert.Same(call,call.GetFieldRef("With")!.GetFieldRef("Actual_group")!.Parent);
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,563001).ToString(),threads:1);
    }

    /// <summary>Explicit static storage overrides automatic function lifetime at any block depth.</summary>
    [Fact]
    public void QueryBlock_Lifetime()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            var lifetime=n%2==0?"static ":"";
            var src=$"module t; function automatic int f(); begin {lifetime}int a{n}[$]; return a{n}.size(); end endfunction endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var array=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),v=>v.Name==$"a{n}");
            Assert.Equal(n%2!=0,array.GetFieldBool("VpiAutomatic"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,562001).ToString(),threads:1);
    }

    /// <summary>The key type belongs to the map and cannot replace the value iterator.</summary>
    [Fact]
    public void TextLocator_Declaration()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            var method=new[]{"find_index","find_first_index","find_last_index"}[n%3];
            string src=$"module t; int m[string],x{n}; string q[$]; initial q=m.{method}(x{n}) with (x{n}=={n}); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),c=>c.Name==method);
            var iter=call.GetFieldRef("With")!.GetFieldList("Operands")[0].GetFieldRef("Actual_group")!;
            Assert.Same(call,iter.Parent);
            Assert.Equal(UhdmObjectType.IntVar,iter.ObjectType);
            Assert.Equal($"x{n}",iter.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,561001).ToString(),threads:1);
    }

    /// <summary>Vary the high limb independently of the low word of a 96-bit label.</summary>
    [Fact]
    public void WideLabels_HighWord()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            string src=$"module t; typedef enum logic [95:0] {{ A=96'h{n:x}0000000000000001,B }} E; initial $display(B); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var label=Assert.Single(graph.GetFactory(UhdmObjectType.EnumConst),c=>c.Name=="B");
            Assert.EndsWith($"{n:x}0000000000000002",label.GetFieldString("VpiValue"),StringComparison.OrdinalIgnoreCase);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,560001).ToString(),threads:1);
    }

    /// <summary>Equal-width enum arms keep labels only when the declarations agree.</summary>
    [Fact]
    public void EnumChoice_Nominal()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            bool same=(n&1)==0;
            string src=$"module t; typedef enum int {{L=0,H={n}}} E; typedef enum int {{X=0,Y={n}}} F; "+
                "E m[int]; bit b; initial $display(b?m[0]:"+(same ? "H" : "Y")+"); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var choice=Assert.Single(graph.GetFactory(UhdmObjectType.Operation),x=>x.GetFieldInt("VpiOpType")==UhdmVpi.VpiConditionOp);
            Assert.Equal(same,choice.GetFieldRef("Typespec")!=null);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,559001).ToString(),threads:1);
    }

    /// <summary>Navigation retains the declared cursor separately from the read-only owner key.</summary>
    [Fact]
    public void SparseStep_PreservesCursor()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            var method=new[]{"first","last","prev","next"}[n%4];
            string src="typedef struct { int d[int unsigned]; } R; module t; R a[int unsigned]; "+
                $"int unsigned j{n}; initial $display(a[{n}].d.{method}(j{n})); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var calls=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.MethodFuncCall);
            var args=Assert.Single(calls,c=>c.Name=="vfe.sparse.1.cells."+method).GetFieldList("Tf_call_args");
            Assert.Equal($"{n}",args[0].GetFieldString("VpiDecompile"));
            Assert.Equal($"j{n}",args[1].GetFieldRef("Actual_group")?.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,558001).ToString(),threads:1);
    }

    /// <summary>Cell lookup must preserve both selector words, including complementary keys.</summary>
    [Fact]
    public void SparseQuery_WordOrder()
    {
        Check.Sample(Gen.Int[0,65535],n=>
        {
            string src="typedef struct { int d[int unsigned]; } R; module t; R a[int unsigned]; "+
                $"initial $display(a[{n}].d.exists({65535-n})); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var calls=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.MethodFuncCall);
            var words=Assert.Single(calls,c=>c.Name=="vfe.sparse.1.cells.exists").GetFieldList("Tf_call_args");
            Assert.Equal($"{n}",words[0].GetFieldString("VpiDecompile"));
            Assert.Equal($"{65535-n}",words[1].GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,556001).ToString(),threads:1);
    }

    /// <summary>Equal payloads retain different source types across a packed graph round trip.</summary>
    [Fact]
    public void TextConstant_Domain()
    {
        Check.Sample(Gen.Int[0,32],n=>
        {
            string value=new string('Q',n);
            string src="module t; localparam string typed=\""+value+"\"; initial $display(\"%s%s\",typed,\""+value+"\"); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var constants=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constant);
            Assert.Single(constants,c=>c.GetFieldString("VpiValue")=="STRING:"+value &&
                c.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType==UhdmObjectType.StringTypespec);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,555001).ToString(),threads:1);
    }

    /// <summary>Removing embedded zeros changes dynamic string size but leaves packed width intact.</summary>
    [Fact]
    public void DynamicText_Width()
    {
        Check.Sample(Gen.Int[0,24],n=>
        {
            string src="module t; localparam string s=\"\\000"+new string('X',n)+"\\000\"; "+
                "initial $display($bits(s)); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            Assert.Contains(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constant),
                c=>c.GetFieldString("VpiDecompile")==$"{8*n}");
        },iter:FuzzConfig.IterCount,seed:new PCG(1,553001).ToString(),threads:1);
    }

    /// <summary>Vary length and direction without changing the first character's logical position.</summary>
    [Fact]
    public void UnpackedByte_Literal()
    {
        Check.Sample(Gen.Int[1,64],n=>
        {
            string range=n%2==0 ? $"[2:{n+1}]" : $"[{n+1}:2]";
            string src="module t; byte unsigned a"+range+"=\"0123456789\"; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var ops=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Operation);
            var cells=Assert.Single(ops,o=>o.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp).GetFieldList("Operands");
            string expected="0123456789".PadRight(n,'\0')[..n];
            Assert.Equal(expected.Select(c=>((int)c).ToString()),cells.Select(c=>c.GetFieldString("VpiDecompile")));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,551001).ToString(),threads:1);
    }

    /// <summary>A seek must start at the given owner and include low key zero.</summary>
    [Fact]
    public void Foreach_SparseSeek()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            string src="typedef struct { int d[int unsigned]; } R; module t; R a[int unsigned]; int x; "+
                $"initial foreach(a[{n}].d[j]) x+=j; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var ops=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Operation);
            var seek=Assert.Single(ops,o=>o.GetFieldInt("VpiOpType")==UhdmVpi.VpiConcatOp).GetFieldList("Operands");
            Assert.Equal($"{n}",seek[0].GetFieldString("VpiDecompile"));
            Assert.Equal("0",seek[1].GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,550001).ToString(),threads:1);
    }

    /// <summary>Minimal decimal formatting must preserve a signed argument across string assignment.</summary>
    [Fact]
    public void ConstString_Signed()
    {
        Check.Sample(Gen.Int[-100000,100000],n=>
        {
            string src="module t; function automatic string f(input int n); f=\"n=\"; "+
                "f=$sformatf(\"%s%0d\",f,n); endfunction localparam string s=f("+n+"); initial $display(s); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            Assert.Contains(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Constant),
                c=>c.GetFieldString("VpiValue")==FormattableString.Invariant($"STRING:n={n}"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,549001).ToString(),threads:1);
    }

    /// <summary>Flattening must keep both words in owner then member order.</summary>
    [Fact]
    public void Foreach_SparseWords()
    {
        Check.Sample(Gen.Int[1,65535],n=>
        {
            string src="typedef struct { int d[int unsigned]; } R; module t; R a[int unsigned]; "+
                $"initial a[{n}].d[0]=1; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var key=Assert.Single(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.BitSelect));
            var pair=key.GetFieldRef("VpiIndex")!.GetFieldList("Operands");
            Assert.Equal($"{n}",pair[0].GetFieldString("VpiDecompile"));
            Assert.Equal("0",pair[1].GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,547001).ToString(),threads:1);
    }

    /// <summary>Selected rows retain their own upper bound under explicit receiver traversal.</summary>
    [Fact]
    public void Foreach_ClassMatrix()
    {
        Check.Sample(Gen.Int[3,32],n=>
        {
            string src="typedef struct { int d[2]["+n+"]; } R; class C; R r; function void f(); "+
                "foreach(this.r.d[0][j]) this.r.d[0][j]=j; endfunction endclass module t; C c; initial begin c=new; c.f(); end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var loop=Assert.Single(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ForStmt));
            Assert.Equal($"{n}",loop.GetFieldRef("VpiCondition")!.GetFieldList("Operands")[1].GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,546001).ToString(),threads:1);
    }

    /// <summary>Read both packed lanes through a record after assigning their pattern.</summary>
    [Fact]
    public void Foreach_ConstRecord()
    {
        Check.Sample(Gen.Int[1,255],n=>
        {
            string src="module t; typedef struct packed { bit [1:0][7:0] f; } S; "+
                "function automatic int g(); S a[1]; a='{'{'{"+n+",0}}}; g=0; "+
                "foreach(a[i]) foreach(a[i].f[j]) g=256*g+a[i].f[j]; endfunction localparam int p=g(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var pa=Assert.Single(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ParamAssign));
            Assert.Equal($"{n*256}",pa.GetFieldRef("Rhs")!.GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,545001).ToString(),threads:1);
    }

    /// <summary>Elaboration emits one integer observation per byte and none for an empty string.</summary>
    [Fact]
    public void Foreach_ConstText()
    {
        Check.Sample(Gen.Int[0,24],n=>
        {
            string src=$"module t; function automatic int f(); string text=\"{new string('x',n)}\"; "+
                "f=0; foreach(text[i]) begin $display(i); ++f; end endfunction localparam int p=f(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            Assert.Equal(Enumerable.Range(0,n),db!.ConstantDisplays);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,544001).ToString(),threads:1);
    }

    /// <summary>Sum all indices in both directions against a closed triangular sum.</summary>
    [Fact]
    public void Foreach_ConstSum()
    {
        Check.Sample(Gen.Int[1,32],n=>
        {
            string src=$"module t; function automatic int total(); int a[{n}:1][1:{n}]; "+
                "total=0; foreach(a[i,j]) total+=i+j; endfunction localparam int p=total(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var pa=Assert.Single(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ParamAssign));
            Assert.Equal($"{n*n*(n+1)}",pa.GetFieldRef("Rhs")!.GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,543001).ToString(),threads:1);
    }

    /// <summary>A single source break exits all named dimensions in its foreach.</summary>
    [Fact]
    public void Foreach_BreakRank()
    {
        Check.Sample(Gen.Int[2,6],rank=>
        {
            string axes=string.Concat(Enumerable.Repeat("[2]",rank));
            string vars=string.Join(",",Enumerable.Range(0,rank).Select(i=>"i"+i));
            string src=$"module t; int a{axes}; initial foreach(a[{vars}]) break; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            Assert.Equal(rank,graph.GetFactory(UhdmObjectType.BreakStmt).Count());
            Assert.Single(graph.GetFactory(UhdmObjectType.ForStmt),l=>l.GetFieldList("VpiForInitStmts").Count()==2);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,542001).ToString(),threads:1);
    }

    /// <summary>Iteration over a packed field uses its source range, not the owner width.</summary>
    [Fact]
    public void Foreach_MemberDirection()
    {
        Check.Sample(Gen.Int[3,63],n=>
        {
            string src=$"typedef struct packed {{ bit [{n}:{n+1}] bits; }} S; "+
                "module t; S s; int v; initial foreach(s.bits[j]) v=j; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var loop=Assert.Single(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ForStmt));
            Assert.Equal($"{n}",loop.GetFieldRef("VpiForInitStmt")!.GetFieldRef("Rhs")!.GetFieldString("VpiDecompile"));
            Assert.Equal($"{n+2}",loop.GetFieldRef("VpiCondition")!.GetFieldList("Operands")[1].GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,541001).ToString(),threads:1);
    }

    /// <summary>Skipped unpacked axes leave the selected packed declaration bounds intact.</summary>
    [Fact]
    public void Foreach_DeclaredPosition()
    {
        Check.Sample(Gen.Int[3,100],n=>
        {
            var src=$"module t; bit [1:0][{n}:{n-2}] a[5:6]; int v; initial foreach(a[,,k]) v=k; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var loop=Assert.Single(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ForStmt));
            var start=loop.GetFieldRef("VpiForInitStmt")!.GetFieldRef("Rhs")!;
            Assert.Equal($"{n}",start.GetFieldString("VpiDecompile"));
            Assert.Equal($"{n-3}",loop.GetFieldRef("VpiCondition")!.GetFieldList("Operands")[1].GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,539001).ToString(),threads:1);
    }

    /// <summary>The implementation may omit a constructor default but cannot change it.</summary>
    [Fact]
    public void ExternalDefault_Literal()
    {
        Check.Sample(Gen.Int[1,999],n=>
        {
            string src=$"class A; extern function new(int n={n}); endclass "+
                $"function A::new(int n={n}); endfunction module t; A a; endmodule";
            var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
            Assert.True(compile(src).TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var port=Assert.Single(graph.GetFactory(UhdmObjectType.IoDecl));
            Assert.Equal($"{n}",port.GetFieldRef("Expr")!.GetFieldString("VpiDecompile"));
            var bad=compile(src.Replace($"A::new(int n={n}",$"A::new(int n={n+1}"));
            Assert.False(bad.TryGetValue(out _,out _));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,538001).ToString(),threads:1);
    }

    /// <summary>The base and allocator arguments must survive in separate packed lists.</summary>
    [Fact]
    public void Constructor_Edges()
    {
        Check.Sample(Gen.Int[1,999],n=>
        {
            string src=$"class A; function new(int x); endfunction endclass class B extends A({n}); "+
                $"function new(int x); endfunction endclass module t; A a; initial a=B::new({n+1}); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var ctor=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
            var edge=Assert.Single(graph.GetFactory(UhdmObjectType.Extends));
            Assert.Equal($"{n}",Assert.Single(edge.GetFieldList("Arguments")).GetFieldString("VpiDecompile"));
            Assert.Equal($"{n+1}",Assert.Single(ctor.GetFieldList("Tf_call_args")).GetFieldString("VpiDecompile"));
            Assert.Equal("B",ctor.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,537001).ToString(),threads:1);
    }

    /// <summary>Late package elaboration must validate every out-of-block definition.</summary>
    [Fact]
    public void PackageMethod_Orphan()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src=$"package p; class C; extern function int f(input bit [{n-1}:0] x); endclass "+
                $"function int C::f(input bit [{n-1}:0] x); return x; endfunction endpackage module t; p::C c; endmodule";
            var compile=(string text)=>UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
            Assert.True(compile(src).TryGetValue(out _,out var why),why?.Message);
            var bad=compile(src.Replace("endpackage","task C::extra(); endtask endpackage"));
            Assert.False(bad.TryGetValue(out _,out var error));
            Assert.Contains("VFE_UNBOUND_EXTERNAL_MEMBER",error!.Message);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,536001).ToString(),threads:1);
    }

    /// <summary>Qualified and local same-named actuals must keep independent field widths.</summary>
    [Fact]
    public void UnitImport_Shadow()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src=$"package keys; typedef bit [{n-1}:0] Key; endpackage package p; import keys::*; class B #(type T=int); T value; endclass endpackage "+
                "import p::*; module t; typedef bit [63:0] Key; B#(Key) a; B#(keys::Key) b; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var classes=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.ClassDefn).Select(c=>c.Name);
            Assert.Contains("p::B#(bit[63:0])",classes);
            Assert.Contains($"p::B#(bit[{n-1}:0])",classes);
            var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("keys::Key","p::Key"))],
                new ElaborationOptions{TopModule="t"});
            Assert.False(bad.TryGetValue(out _,out _));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,535001).ToString(),threads:1);
    }

    /// <summary>Factory return types retain their enclosing specialization through serialization.</summary>
    [Fact]
    public void Factory_ReturnIdentity()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src="class B #(type T=int unsigned); T v; extern static function B#(T) build(); endclass "+
                "function B#(B::T) B::build(); return null; endfunction "+
                $"module t; B#(logic [{n-1}:0]) b; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn),c=>c.Name==$"B#(logic[{n-1}:0])");
            var ret=Assert.Single(cls.GetFieldList("Task_funcs")).GetFieldRef("Return")!;
            Assert.Same(cls,ret.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn"));
            var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src.Replace("B::T","Other::T"))],
                new ElaborationOptions{TopModule="t"});
            Assert.False(bad.TryGetValue(out _,out _));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,533001).ToString(),threads:1);
    }

    /// <summary>A qualified external return type follows each concrete specialization.</summary>
    [Fact]
    public void ExternalType_ReturnWidth()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src="class C #(type T=int); T data; extern function T read(); endclass "+
                "function C::T C::read(); return data; endfunction "+
                $"module t; C#(bit [{n-1}:0]) a; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var owner=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn),c=>c.Name==$"C#(bit[{n-1}:0])");
            Assert.Equal((long)n,Assert.Single(owner.GetFieldList("Task_funcs")).GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,531001).ToString(),threads:1);
    }

    /// <summary>Vary the input width on both sides of an out-of-block method contract.</summary>
    [Fact]
    public void ExternalMethod_PortWidth()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src=$"class A; extern function int read(bit [{n-1}:0] v); endclass "+
                $"function int A::read(bit [{n-1}:0] v); return v; endfunction module t; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var method=Assert.Single(graph.GetFactory(UhdmObjectType.Function));
            Assert.Equal((long)n,Assert.Single(method.GetFieldList("Io_decls")).GetFieldInt("VpiSize"));
            var mismatch=src.Replace($"A::read(bit [{n-1}:",$"A::read(bit [{n}:");
            var bad=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(mismatch)],new ElaborationOptions{TopModule="t"});
            Assert.False(bad.TryGetValue(out _,out var error));
            Assert.Contains("VFE_INVALID_EXTERNAL_METHOD",error!.Message);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,530001).ToString(),threads:1);
    }

    /// <summary>Follow extends edges for qualified nested types and keep the original element width.</summary>
    [Fact]
    public void InheritedType_Width()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src=$"class A; class Nested; typedef bit [{n-1}:0] word_t; endclass endclass "+
                "class B extends A; endclass class C extends B; endclass "+
                "module t; C::Nested::word_t data; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var module=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst));
            Assert.Equal((long)n,Assert.Single(module.GetFieldList("Variables")).GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,528001).ToString(),threads:1);
    }

    /// <summary>Move the target declaration across its caller and require the same resolved method edge.</summary>
    [Fact]
    public void ForwardStatic_Target()
    {
        Check.Sample(Gen.Int[0,127],n=>
        {
            string user=$"class Caller; function int f(); return Target{n}::id(); endfunction endclass ";
            string target=$"class Target{n}; static function int id(); return {n}; endfunction endclass ";
            string src=$"package P; typedef class Target{n}; "+(n%2==0 ? user+target : target+user)+
                "endpackage module t; import P::*; Caller a; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.FuncCall));
            var method=Assert.Single(graph.GetFactory(UhdmObjectType.Function),f=>f.Name=="id");
            Assert.Same(method,call.GetFieldRef("Function"));
            Assert.EndsWith($"Target{n}",method.Parent!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,526001).ToString(),threads:1);
    }

    /// <summary>Vary destination bounds independently of the constant array's descending domain.</summary>
    [Fact]
    public void ConstantDrive_Position()
    {
        Check.Sample(Gen.Int[0,127],n=>
        {
            int step=n%2==0 ? 1 : -1;
            int left=n+2;
            string src="parameter int P[5:3]='{51,-2,7}; module t; "+
                $"int data[{left}:{left+2*step}]; assign data=P; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var drives=graph.GetFactory(UhdmObjectType.ContAssign).ToArray();
            Assert.Equal(3,drives.Length);
            int[] values=[51,-2,7];
            for (int i=0;i<3;i++)
            {
                var lhs=drives[i].GetFieldRef("Lhs")!;
                Assert.Equal($"UINT:{left+i*step}",lhs.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"));
                Assert.Equal($"INT:{values[i]}",drives[i].GetFieldRef("Rhs")!.GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,525001).ToString(),threads:1);
    }

    /// <summary>Look up type actuals in the outer class even when the base has unrelated type ports.</summary>
    [Fact]
    public void NestedBase_OuterWidth()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src="class Base #(type U); U x; endclass class Owner #(type T=int); "+
                "class Child extends Base#(T); T y; endclass endclass "+
                $"module t; Owner#(bit [{n-1}:0])::Child data; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name==$"Owner#(bit[{n-1}:0])::Child");
            var owner=cls.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
            Assert.Equal((long)n,Assert.Single(owner.GetFieldList("Variables")).GetFieldInt("VpiSize"));
            Assert.Equal((long)n,Assert.Single(cls.GetFieldList("Variables")).GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,524001).ToString(),threads:1);
    }

    /// <summary>A qualified base selected by its enclosing name cannot capture another nested class.</summary>
    [Fact]
    public void NestedBase_DeclaringScope()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src=$"class A; class Item; bit [{n-1}:0] x; endclass endclass "+
                "class B; class Item; int y; endclass endclass "+
                "class C extends B; class Item extends A::Item; int z; endclass endclass module t; C::Item data; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="C::Item");
            var owner=cls.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
            Assert.Equal("A::Item",owner.Name);
            Assert.Equal((long)n,Assert.Single(owner.GetFieldList("Variables")).GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,523001).ToString(),threads:1);
    }

    /// <summary>Pure signatures preserve specialized packed widths without executable bodies.</summary>
    [Fact]
    public void PurePrototype_ArgumentWidth()
    {
        Check.Sample(Gen.Int[1,64],n=>
        {
            string src=$"virtual class Api; pure virtual function int read(bit [{n-1}:0] data); endclass module t; Api a; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var api=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn));
            var method=Assert.Single(api.GetFieldList("Task_funcs"));
            Assert.Null(method.GetFieldRef("Stmt"));
            Assert.Equal((long)n,Assert.Single(method.GetFieldList("Io_decls")).GetFieldInt("VpiSize"));
            Assert.Contains(api.GetFieldList("Attributes"),a=>a.Name=="vfe.pure_method.1" && a.GetFieldString("VpiValue")==method.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,522001).ToString(),threads:1);
    }

    /// <summary>Qualified value vectors resolve actuals before entering their defining package.</summary>
    [Fact]
    public void PackageClass_FormalWidths()
    {
        Check.Sample(Gen.Int[2,64],n=>
        {
            string src="package p; localparam int N=1; class Pair #(int A=1, int B=A); "+
                "bit [A-1:0] x; bit [B-1:0] y; endclass endpackage "+
                $"module t; localparam int N={n}; p::Pair#(.A(N)) val; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var instance=Assert.Single(graph.GetFactory(UhdmObjectType.ClassVar));
            var owner=instance.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
            var fields=owner.GetFieldList("Variables");
            Assert.Equal(2,fields.Count);
            Assert.All(fields,f=>Assert.Equal((long)n,f.GetFieldInt("VpiSize")));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,521001).ToString(),threads:1);
    }

    /// <summary>Only the applied class linked by a static call belongs in the executable graph.</summary>
    [Fact]
    public void TemplateReach_StaticCall()
    {
        Check.Sample(Gen.Int[2,100],n=>
        {
            string src="class Leaf #(int P); static function int read(); return P; endfunction endclass "+
                "class Root #(int A=1, int B=0); typedef Leaf#(A) link; static function int read(); return link::read(); endfunction endclass "+
                $"module t; initial $display(Root#({n},0)::read()); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var classes=graph.GetFactory(UhdmObjectType.Design).Single().GetFieldList("AllClasses").Select(c=>c.Name).ToHashSet();
            Assert.Contains($"Root#({n},0)",classes);
            Assert.Contains($"Leaf#({n})",classes);
            Assert.DoesNotContain("Root",classes);
            Assert.DoesNotContain("Leaf#(1)",classes);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,520001).ToString(),threads:1);
    }

    /// <summary>Default typedef and explicit key share identity without merging unequal widths.</summary>
    [Fact]
    public void MapKey_AliasWidth()
    {
        Check.Sample(Gen.Int[0,126],n=>
        {
            string src=$"typedef bit [{n}:0] Word; class M #(type K=Word); int m[K]; endclass "+
                $"module t; M a; M#(bit [{n}:0]) b; M#(bit [{n+1}:0]) c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var types=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(c=>c.Name);
            Assert.Equal(2,types.Count);
            Assert.True(types.ContainsKey($"M#(bit[{n+1}:0])"));
            var map=Assert.Single(types["M"].GetFieldList("Variables"));
            var key=map.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")!;
            Assert.Equal(UhdmObjectType.BitTypespec,key.ObjectType);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,518001).ToString(),threads:1);
    }

    /// <summary>Named and positional overrides must agree after signed narrowing and forwarding.</summary>
    [Fact]
    public void MixedFormals_ConvertedIdentity()
    {
        Check.Sample(Gen.Int[1,255],n=>
        {
            int signed=unchecked((sbyte)n);
            string src="class V #(int A, byte B, int C=B); endclass "+
                $"module t; V#(.B({n}),.A(0)) p; V#(0,{signed},{signed}) q; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn),c=>c.Name!="V");
            Assert.Equal($"V#(0,{signed},{signed})",cls.Name);
            Assert.Equal(3,cls.GetFieldList("Parameters").Count);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,517001).ToString(),threads:1);
    }

    /// <summary>Each inherited slot points to its original owner through a chain of applied bases.</summary>
    [Fact]
    public void FormalBase_InheritedStorage()
    {
        Check.Sample(Gen.Int[1,6],n=>
        {
            string src="class Root; static int word; endclass "+
                string.Concat(Enumerable.Range(1,n).Select(i=>$"class C{i} extends "+(i==1?"Root":"C"+(i-1))+"; endclass "))+
                $"class Top #(type T) extends T; endclass module t; initial Top#(C{n})::word=11; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var root=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="Root");
            var slot=Assert.Single(root.GetFieldList("Variables"));
            Assert.Contains(graph.GetFactory(UhdmObjectType.RefObj),r=>r.GetFieldRef("Actual_group")==slot);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,515001).ToString(),threads:1);
    }

    /// <summary>Position controls layout even when the same two actuals appear in reverse named order.</summary>
    [Fact]
    public void TypePair_Layout()
    {
        Check.Sample(Gen.Select(Gen.Int[1,32],Gen.Int[1,32],static (a,b)=>(a,b)),sample=>
        {
            var (a,b)=sample;
            string src="class Duo #(type A,type B); A first; B second; endclass "+
                $"module t; Duo#(.B(bit [{b-1}:0]),.A(logic [{a-1}:0])) x; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name.StartsWith("Duo#",StringComparison.Ordinal));
            var fields=cls.GetFieldList("Variables").ToDictionary(f=>f.Name);
            Assert.Equal((long)a,fields["first"].GetFieldInt("VpiSize"));
            Assert.Equal((long)b,fields["second"].GetFieldInt("VpiSize"));
            Assert.Equal(UhdmObjectType.LogicVar,fields["first"].ObjectType);
            Assert.Equal(UhdmObjectType.BitVar,fields["second"].ObjectType);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,514001).ToString(),threads:1);
    }

    /// <summary>A later local constant controls a field specialization independently of the parent's default.</summary>
    [Fact]
    public void ClassForwarding_LateLocal()
    {
        Check.Sample(Gen.Int[2,63],n=>
        {
            string src="class Word #(parameter W=1); bit [W-1:0] data; endclass "+
                "class Store #(int W); Word#(LAST+1) item; localparam LAST=W-1; endclass "+
                $"module t; Store#({n}) value; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var store=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="Store#("+n+")");
            var word=Assert.Single(store.GetFieldList("Variables")).GetFieldRef("Typespec")!
                .GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
            Assert.Equal((long)n,Assert.Single(word.GetFieldList("Variables")).GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,512001).ToString(),threads:1);
    }

    /// <summary>References through aliases and direct class uses must agree independently of other instances.</summary>
    [Fact]
    public void ClassConstants_SpecializedSum()
    {
        Check.Sample(Gen.Select(Gen.Int[0,1024],Gen.Int[1,1024],static (x,y)=>(x,y)),sample=>
        {
            var (x,y)=sample;
            string src="module t; class A #(int N); localparam int K=N; endclass "+
                $"typedef A#({x}) X; typedef X Alias; localparam int P=Alias::K+A#({y})::K+X::K; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var mod=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst));
            Assert.Equal("INT:"+(2*x+y),mod.GetFieldList("Parameters").Single(p=>p.Name=="P").GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,511001).ToString(),threads:1);
    }

    /// <summary>Class actuals differing only in discarded high bits share exactly one specialization.</summary>
    [Fact]
    public void ScopedValueClass_TruncatesBeforeInterning()
    {
        Check.Sample(Gen.Select(Gen.Int[2,12],Gen.Int[1,4095],static (w,n)=>(w,n)),sample=>
        {
            var (width,number)=sample;
            int modulus=1<<width;
            int low=number%modulus;
            string src=$"module t; class Box #(bit [{width-1}:0] P); int x; endclass "+
                $"Box#({low}) a; Box#(.P({low+modulus})) b; Box#({low^1}) c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var vars=graph.GetFactory(UhdmObjectType.ClassVar).ToDictionary(v=>v.Name);
            UhdmNode Owner(string key)=>vars[key].GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
            Assert.Same(Owner("a"),Owner("b"));
            Assert.NotSame(Owner("a"),Owner("c"));
            var parameter=Assert.Single(Owner("b").GetFieldList("Parameters"));
            Assert.Equal((long)width,parameter.GetFieldInt("VpiSize"));
            Assert.False(parameter.GetFieldBool("VpiSigned"));
            Assert.EndsWith("#("+low+")",Owner("b").Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,510001).ToString(),threads:1);
    }

    /// <summary>Forward and backward instance declarations resolve the same bank identities after reload.</summary>
    [Fact]
    public void GeneratedBanks_IndexIdentity()
    {
        Check.Sample(Gen.Select(Gen.Int[2,5],Gen.Bool,static (n,early)=>(n,early)),sample=>
        {
            var (count,early)=sample;
            string proc="initial begin "+string.Join(" ",Enumerable.Range(0,count).Select(i=>$"f.bank[{i}].leaf.d[1]={i};"))+" end ";
            string src="module S; int d[3]; endmodule module F; for(genvar i=0;i<"+count+";i++) begin : bank S leaf(); end endmodule "+
                "module t; "+(early ? "F f(); "+proc : proc+"F f(); ")+"endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var assignments=graph.GetFactory(UhdmObjectType.Assignment).ToArray();
            Assert.Equal(count,assignments.Length);
            for(int i=0;i<count;i++)
            {
                var array=assignments[i].GetFieldRef("Lhs")!.GetFieldRef("Actual_group")!;
                Assert.Equal(UhdmObjectType.ArrayVar,array.ObjectType);
                Assert.EndsWith(".bank["+i+"].leaf",array.Parent!.GetFieldString("VpiFullName"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,506001).ToString(),threads:1);
    }

    /// <summary>Each pair of packed components belongs to its own unpacked element, including singleton arrays.</summary>
    [Fact]
    public void ArrayAssignments_KeepPackedBoundaries()
    {
        Check.Sample(Gen.Int[1,7],n=>
        {
            string src="module t; bit [2:0] words["+n+"]; initial words={"+
                string.Join(",",Enumerable.Range(0,n).Select(i=>"{1'b1,2'd"+(i%4)+"}"))+"}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var rhs=Assert.Single(graph.GetFactory(UhdmObjectType.Assignment)).GetFieldRef("Rhs")!;
            var items=rhs.GetFieldList("Operands");
            Assert.Equal(n,items.Count);
            Assert.All(items,item=>Assert.Equal(2,item.GetFieldList("Operands").Count));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,504001).ToString(),threads:1);
    }

    /// <summary>Compare the serialized words with an independent shift-and-OR oracle.</summary>
    [Fact]
    public void PackedInitializer_PreservesWords()
    {
        var gen=Gen.Select(Gen.Int[1,7],Gen.Int[1,8],Gen.Int[0,255],Gen.Int[0,255],static (w,n,a,b)=>(w,n,a,b));
        Check.Sample(gen,sample=>
        {
            var (w,n,a,b)=sample;
            int upper=a&((1<<w)-1),lower=b&((1<<n)-1);
            string word="{"+w+"'d"+upper+","+n+"'d"+lower+"}";
            string src="module t; bit ["+(n+w-1)+":0] a[2]={"+word+",{1'b0,1'b1}}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var words=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar)).GetFieldRef("Expr")!.GetFieldList("Operands");
            Assert.Equal(2,words.Count);
            Assert.Equal(w+n,words[0].GetFieldInt("VpiSize"));
            Assert.Equal((upper<<n)|lower,Convert.ToInt32(words[0].GetFieldString("VpiValue")[4..],16));
            Assert.Equal(1,Convert.ToInt32(words[1].GetFieldString("VpiValue")[4..],16));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,502001).ToString(),threads:1);
    }

    /// <summary>The first copied word follows the source's left bound even for reversed destination ranges.</summary>
    [Fact]
    public void ConstArraySlice_KeepDeclarationOrder()
    {
        var gen=Gen.Select(Gen.Int[2,8],Gen.Int[1,99],Gen.Bool,Gen.Bool,static (w,v,a,b)=>(w,v,a,b));
        Check.Sample(gen,pair=>
        {
            var (w,v,asc,plus)=pair;
            var dims=asc ? $"[2:{w+3}]" : $"[{w+3}:2]";
            var dst=asc ? $"[{w-1}:0]" : $"[0:{w-1}]";
            var select=plus ? $"3+:{w}" : $"{w+2}-:{w}";
            string src="module t; localparam int a"+dims+"='{"+string.Join(",",Enumerable.Range(v,w+2))+
                "}; localparam int b"+dst+"=a["+select+"]; localparam int R=b[0]; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var top=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),x=>x.Name=="t");
            var value=Assert.Single(top.GetFieldList("Parameters"),p=>p.Name=="R");
            Assert.Equal("INT:"+(asc ? v+w : v+1),value.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,501001).ToString(),threads:1);
    }

    /// <summary>Indexed +: and -: with the same endpoints must yield identical declaration-order lanes.</summary>
    [Fact]
    public void PackedPortSlices_MirrorEquivalent()
    {
        var gen=Gen.Select(Gen.Int[1,5],Gen.Int[2,5],Gen.Bool,Gen.Bool,static (w,n,a,b)=>(w,n,a,b));
        Check.Sample(gen,pair=>
        {
            var (w,n,ascending,positive)=pair;
            int size=w*n;
            int[] bits=Enumerable.Range(3,size).ToArray();
            if(!ascending) Array.Reverse(bits);
            string bounds=ascending ? $"1:{size+4}" : $"{size+4}:1";
            string select=positive ? $"3+:{size}" : $"{size+2}-:{size}";
            string src=$"module Leaf(input bit [{w-1}:0] p); endmodule module t; bit [{bounds}] b; "+
                $"Leaf u[{n}](b[{select}]); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            for(int i=0;i<n;i++)
            {
                var cell=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),x=>x.Name=="u["+i+"]");
                var selectNode=Assert.Single(cell.GetFieldList("Ports")).GetFieldRef("High_conn")!;
                Assert.Equal("b",selectNode.Name);
                Assert.EndsWith(":"+bits[i*w],selectNode.GetFieldRef("Left_range")!.GetFieldString("VpiValue"));
                Assert.EndsWith(":"+bits[(i+1)*w-1],selectNode.GetFieldRef("Right_range")!.GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,500001).ToString(),threads:1);
    }

    /// <summary>Unpacked buses use their own element order, independent of instance numbering.</summary>
    [Fact]
    public void ModuleLanes_KeepArrayDirection()
    {
        var gen=Gen.Select(Gen.Int[2,7],Gen.Int[1,8],Gen.Bool,Gen.Bool,static (n,w,a,b)=>(n,w,a,b));
        Check.Sample(gen,pair=>
        {
            var (n,w,flip,down)=pair;
            var cells=Enumerable.Range(1,n).ToArray();
            var words=Enumerable.Range(6,n).ToArray();
            if(flip) Array.Reverse(cells);
            if(down) Array.Reverse(words);
            string src=$"module Leaf(input bit [{w-1}:0] p); endmodule module t; bit [{w-1}:0] bus[{words[0]}:{words[^1]}]; "+
                $"Leaf u[{cells[0]}:{cells[^1]}](bus); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            for(int i=0;i<n;i++)
            {
                var cell=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),x=>x.Name=="u["+cells[i]+"]");
                var slot=Assert.Single(cell.GetFieldList("Ports")).GetFieldRef("High_conn")!;
                Assert.Equal(UhdmObjectType.BitSelect,slot.ObjectType);
                Assert.EndsWith(":"+words[i],slot.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,499001).ToString(),threads:1);
    }

    /// <summary>Unroll the declared bit order and compare each lane, independent of numeric lower bounds.</summary>
    [Fact]
    public void InterfaceLanes_DeclarationOrder()
    {
        var gen=Gen.Select(Gen.Int[1,9],Gen.Int[2,6],Gen.Bool,Gen.Bool,static (w,n,a,b)=>(w,n,a,b));
        Check.Sample(gen,pair=>
        {
            var (w,n,ascending,reverse)=pair;
            var bits=Enumerable.Range(4,w*n).ToArray();
            var elements=Enumerable.Range(2,n).ToArray();
            if (!ascending) Array.Reverse(bits);
            if (reverse) Array.Reverse(elements);
            string src=$"interface Lane(input bit [{w-1}:0] p); endinterface module t; bit [{bits[0]}:{bits[^1]}] b; "+
                $"Lane u[{elements[0]}:{elements[^1]}](b); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            for(int i=0;i<n;i++)
            {
                var cell=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),x=>x.Name=="u["+elements[i]+"]");
                var value=Assert.Single(cell.GetFieldList("Ports")).GetFieldRef("High_conn")!;
                Assert.Equal(UhdmObjectType.PartSelect,value.ObjectType);
                Assert.EndsWith(":"+bits[i*w],value.GetFieldRef("Left_range")!.GetFieldString("VpiValue"));
                Assert.EndsWith(":"+bits[i*w+w-1],value.GetFieldRef("Right_range")!.GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,498001).ToString(),threads:1);
    }

    /// <summary>Check both halves of a forwarded alias while varying the hidden declaration.</summary>
    [Fact]
    public void ModportAlias_Forward()
    {
        Check.Sample(Gen.Int[1,4096],n=>
        {
            string src="interface I; bit r"+n+"; modport m(input .d(r"+n+")); endinterface "+
                "module leaf(I.m p); endmodule module mid(I.m q); leaf u(q); endmodule module t; I i(); mid v(i.m); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var ports=graph.GetFactory(UhdmObjectType.Port);
            string High(string name)=>Assert.Single(ports,p=>p.Name==name).GetFieldRef("High_conn")!.GetFieldString("VpiFullName");
            Assert.Equal("i.r"+n,High("q.d"));
            Assert.Equal("q.d",High("p.d"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,496001).ToString(),threads:1);
    }

    /// <summary>Every emitted literal must refer to its own enum, even for identical encodings.</summary>
    [Fact]
    public void EnumLiteral_Domain()
    {
        Check.Sample(Gen.Int[0,255],n=>
        {
            string src="module t; typedef enum bit[7:0]{A="+n+"} T; typedef enum bit[7:0]{B="+n+
                "} U; initial $display(\"%p:%p\",B,A); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var args=Assert.Single(graph.GetFactory(UhdmObjectType.SysTaskCall),x=>x.Name=="$display").GetFieldList("Tf_call_args");
            Assert.Equal(new[]{"B","A"},args.Skip(1).Select(x=>x.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!
                .GetFieldList("Enum_consts").Single().Name).ToArray());
        },iter:FuzzConfig.IterCount,seed:new PCG(1,494001).ToString(),threads:1);
    }

    /// <summary>A queue's default arity and its element width are independent.</summary>
    [Fact]
    public void SequenceFormal_Shape()
    {
        var gen=Gen.Select(Gen.Int[1,63],Gen.Int[1,6],static (width,count)=>(width,count));
        Check.Sample(gen,pair=>
        {
            var (width,count)=pair;
            string values=string.Join(",",Enumerable.Repeat("1'b1",count));
            string src="module t;class C;static function int f(input bit ["+(width-1)+":0] q[$]={"+values+
                "}); return q[0]; endfunction endclass endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var io=Assert.Single(graph.GetFactory(UhdmObjectType.IoDecl),x=>x.Name=="q");
            Assert.Equal(width,io.GetFieldInt("VpiSize"));
            Assert.Equal(count,io.GetFieldRef("Expr")!.GetFieldList("Operands").Count);
            var type=io.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
            Assert.Equal(UhdmObjectType.BitTypespec,type.GetFieldRef("Elem_typespec")!.GetFieldRef("Actual_typespec")!.ObjectType);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,493001).ToString(),threads:1);
    }

    /// <summary>Vary the neighbouring field, bit offset and optional parentheses independently.</summary>
    [Fact]
    public void EnumPath_FieldIdentity()
    {
        var gen=Gen.Select(Gen.Int[1,48],Gen.Bool,static (width,useCall)=>(width,useCall));
        Check.Sample(gen,pair=>
        {
            var (width,useCall)=pair;
            string src="module t; typedef enum bit[2:0]{A=5,B=1} T; typedef enum bit[2:0]{X=1,Y=5} U; "+
                "typedef struct packed{U other; T dir; bit["+ (width-1)+":0] pad;} S; S s; "+
                "string label; initial label=s.dir.prev"+(useCall ? "()" : "")+".name; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var prev=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),x=>x.Name=="prev");
            var slice=prev.GetFieldRef("Prefix")!;
            Assert.Equal(UhdmObjectType.PartSelect,slice.ObjectType);
            Assert.EndsWith(":"+width,slice.GetFieldRef("Right_range")!.GetFieldString("VpiValue"));
            Assert.Equal("A",prev.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldList("Enum_consts")[0].Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,492001).ToString(),threads:1);
    }

    /// <summary>Compute navigation against an independent sparse ordinal table.</summary>
    [Fact]
    public void FrameEnum_Wrap()
    {
        var gen=Gen.Select(Gen.Int[0,65535],Gen.Bool,static (step,reverse)=>(step,reverse));
        Check.Sample(gen,pair=>
        {
            var (step,reverse)=pair;
            string op=reverse ? "prev" : "next";
            string src="module t; typedef enum int {A=31,B=3,C=50,D=12,E=7} T; "+
                "function automatic T f(T x); T y; y=x."+op+"("+step+"); return y.next; endfunction "+
                "localparam T out=f(D); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var value=Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),x=>x.Name=="out").GetFieldRef("Expr")!;
            int[] table={31,3,50,12,7};
            int position=(4+(reverse ? -step : step)+65535)%5;
            Assert.EndsWith(":"+table[position],value.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,491001).ToString(),threads:1);
    }

    /// <summary>Permuting the numeric ordering does not change either endpoint name.</summary>
    [Fact]
    public void EnumOrder_Endpoints()
    {
        Check.Sample(Gen.Int[1,999],n=>
        {
            string src="module t; typedef enum int {Hi="+(n+2)+",Lo=0,Mid="+n+"} E; E e; string a,b; int count; "+
                "initial begin a=e.first().name(); b=e.last().name(); count=e.num(); end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var values=UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Assignment)
                .Select(x=>x.GetFieldRef("Rhs")!.GetFieldString("VpiValue")).ToArray();
            Assert.Equal("STRING:Hi",values[0]);
            Assert.Equal("STRING:Mid",values[1]);
            Assert.EndsWith(":3",values[2]);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,490001).ToString(),threads:1);
    }

    /// <summary>Aliases share one enum owner even with unrelated same-width declarations.</summary>
    [Fact]
    public void EnumActual_DeclarationIdentity()
    {
        Check.Sample(Gen.Int[1,128],n=>
        {
            string src=$"typedef enum bit[{n}:0] {{A,B}} E; typedef enum bit[{n}:0] {{C,D}} F; "+
                "class Box #(type T); T field; endclass module t; typedef E Alias; Box#(E) a; Box#(Alias) b; Box#(F) c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var roots=Assert.Single(graph.GetFactory(UhdmObjectType.Design)).GetFieldList("AllClasses");
            Assert.Equal(2,roots.Count);
            var labels=roots.Select(cls=>Assert.Single(cls.GetFieldList("Parameters"))
                .GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldList("Enum_consts")[0].Name);
            Assert.Equal(new[]{"A","C"},labels.Order(StringComparer.Ordinal));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,488001).ToString(),threads:1);
    }

    /// <summary>Opposite ranges and different state domains remain distinct map key layouts.</summary>
    [Fact]
    public void ClassMap_KeyShape()
    {
        Check.Sample(Gen.Int[1,128],n=>
        {
            string[] shapes={"bit["+n+":0]","logic["+n+":0]","bit[0:"+n+"]","bit signed["+n+":0]"};
            string src="class C #(type K=int); int item[K]; endclass module t; "+
                string.Join(" ",shapes.Select((s,i)=>"C#("+s+") v"+i+";"))+" endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var roots=Assert.Single(UhdmDatabase.Load(db!.ToPackedBytes()).GetFactory(UhdmObjectType.Design)).GetFieldList("AllClasses");
            foreach(var shape in shapes)
            {
                var cls=Assert.Single(roots,c=>c.Name=="C#("+shape+")");
                var map=Assert.Single(cls.GetFieldList("Variables")).GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
                var key=map.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")!;
                Assert.Equal(shape.Contains("signed"),key.GetFieldBool("VpiSigned"));
                Assert.Equal(shape.StartsWith("bit",StringComparison.Ordinal),key.ObjectType==UhdmObjectType.BitTypespec);
                var left=Assert.Single(key.GetFieldList("Ranges")).GetFieldRef("Left_expr")!;
                Assert.EndsWith(":"+(shape.Contains("[0:") ? 0 : n),left.GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,487001).ToString(),threads:1);
    }

    /// <summary>Both argument spellings preserve the same concrete inheritance edge.</summary>
    [Fact]
    public void RequiredActual_Base()
    {
        Check.Sample(Gen.Int[1,500],n=>
        {
            string leaf="Leaf"+n;
            string arg=n%2==0 ? ".T("+leaf+")" : leaf;
            string src=$"class {leaf}; endclass class A #(type T); T x; endclass class B #(type T) extends A#(T); endclass class After; int marker; endclass module t; B#({arg}) b; After a; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var roots=Assert.Single(graph.GetFactory(UhdmObjectType.Design)).GetFieldList("AllClasses");
            Assert.Equal("marker",Assert.Single(Assert.Single(roots,c=>c.Name=="After").GetFieldList("Variables")).Name);
            var b=Assert.Single(roots,c=>c.Name=="B#("+leaf+")");
            Assert.Equal("A#("+leaf+")",b.GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!.GetFieldRef("Actual_typespec")!.Name);
            Assert.DoesNotContain(roots,c=>c.Name=="A" || c.Name=="B");
        },iter:FuzzConfig.IterCount,seed:new PCG(1,486001).ToString(),threads:1);
    }

    /// <summary>Indirection through a live class property retains a referenced default.</summary>
    [Fact]
    public void ClassRoots_Default()
    {
        Check.Sample(Gen.Int[1,128],n=>
        {
            bool live=n%2==0;
            string source="class A; endclass class Box #(type T=int); T x; endclass "+
                "class Owner; Box#(A) item; "+(live?"Box#() b;":"")+" endclass module t; Owner o"+n+"; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var roots=Assert.Single(graph.GetFactory(UhdmObjectType.Design)).GetFieldList("AllClasses");
            Assert.Equal(live,roots.Any(c=>c.Name=="Box"));
            Assert.Contains(roots,c=>c.Name=="Box#(A)");
        },iter:FuzzConfig.IterCount,seed:new PCG(1,485001).ToString(),threads:1);
    }

    /// <summary>Package ordering must not conflate like-named classes.</summary>
    [Fact]
    public void QualifiedClass_Static()
    {
        Check.Sample(Gen.Int[1,1024],n=>
        {
            string Package(string p)=>"package "+p+"; class C; static int hits; endclass endpackage ";
            string a="a"+n,b="b"+n;
            string source=((n&1)==0 ? Package(a)+Package(b) : Package(b)+Package(a))+
                "module t; int r; initial r="+a+"::C::hits+"+b+"::C::hits; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            foreach (var name in new[]{a,b})
                Assert.Equal(name+"::C",Assert.Single(graph.GetFactory(UhdmObjectType.RefObj),
                    r=>r.Name==name+"::C::hits").GetFieldRef("Actual_group")!.Parent!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,484001).ToString(),threads:1);
    }

    /// <summary>Literal and parameter spellings must link to one static function declaration.</summary>
    [Fact]
    public void StaticClass_Receiver()
    {
        Check.Sample(Gen.Int[2,128],n=>
        {
            string source="class C #(int W=1); static function int width(); return W; endfunction endclass "+
                "module t; localparam int K="+n+"; int x; initial x=C#(K)::width()+C#("+n+")::width(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var calls=graph.GetFactory(UhdmObjectType.FuncCall).Select(x=>x.GetFieldRef("Function")).ToArray();
            Assert.Equal(2,calls.Length);
            Assert.Same(calls[0],calls[1]);
            Assert.Equal("C#("+n+")",calls[0]!.Parent!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,483001).ToString(),threads:1);
    }

    /// <summary>Record parameters differing only above bit 63 remain distinct.</summary>
    [Fact]
    public void ClassRecord_HighBits()
    {
        Check.Sample(Gen.Int[2,128],width=>
        {
            string source="package p; typedef struct packed { int n; longint k; } cfg_t; endpackage "+
                "class C #(parameter p::cfg_t X); typedef logic [X.n-1:0] T; endclass "+
                "module t; localparam p::cfg_t A='{1,4}, B='{"+width+",4}; typedef C#(A)::T U; typedef C#(B)::T V; "+
                "localparam int N=$bits(V); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            Assert.Equal("INT:"+width,Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),p=>p.Name=="N").GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,482001).ToString(),threads:1);
    }

    /// <summary>Two distinct vectors in the same caller produce independent layouts.</summary>
    [Fact]
    public void ClassActuals_Distinct()
    {
        Check.Sample(Gen.Int[2,127],width=>
        {
            string source="class C #(type T=logic); typedef struct packed {T x,y;} P; endclass module t; "+
                "typedef logic ["+(width-1)+":0] A; typedef logic ["+width+":0] B; typedef C#(A)::P X; typedef C#(B)::P Y; "+
                "localparam int M=$bits(X); localparam int N=$bits(Y); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            foreach (var (symbol,n) in new[]{("M",width),("N",width+1)})
                Assert.Equal("INT:"+(2*n),Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),p=>p.Name==symbol).GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,481001).ToString(),threads:1);
    }

    /// <summary>Alias and direct imports see the same specialized vector.</summary>
    [Fact]
    public void ClassTypes_Width()
    {
        Check.Sample(Gen.Int[1,160],n=>
        {
            string source="class C #(parameter int W=2); typedef logic [W-1:0] U; endclass module t; "+
                "typedef C#("+n+") A; typedef A::U X; typedef C#("+n+")::U Y; localparam int M=$bits(X); localparam int N=$bits(Y); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            foreach (var symbol in new[]{"N","M"})
                Assert.Equal("INT:"+n,Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),p=>p.Name==symbol).GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,480001).ToString(),threads:1);
    }

    /// <summary>Destination order is independent of the source's numeric index order.</summary>
    [Fact]
    public void ArrayKeys_Ordinal()
    {
        Check.Sample(Gen.Select(Gen.Int[1,100],Gen.Bool,Gen.Bool,static (n,a,b)=>(n,a,b)),sample=>
        {
            var (n,descending,sourceDown)=sample;
            string bounds=descending ? "7:4" : "4:7";
            string key=descending ? "6" : "5";
            string src=sourceDown ? "2:1" : "1:2";
            string source="module t; localparam int A["+src+"]='{"+n+",0}; localparam int B["+bounds+"]='{"+key+":A, default:9}; "+
                "localparam int RESULT=B["+(sourceDown==descending?5:6)+"]; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var answer=Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),v=>v.Name=="RESULT");
            Assert.Equal("INT:"+n,answer.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,479001).ToString(),threads:1);
    }

    /// <summary>Explicit keys dominate repeated type keys for both record layouts.</summary>
    [Fact]
    public void RecordKeys_LastMatch()
    {
        Check.Sample(Gen.Select(Gen.Int[1,99],Gen.Bool,Gen.Bool,static (n,x,p)=>(n,x,p)),sample=>
        {
            var (n,first,packed)=sample;
            string items="int:0,default:11,int:"+n;
            items=first ? "a:3,"+items : items+",a:3";
            string source="module t; struct "+(packed?"packed ":"")+"{int a; int b; byte c;} s; initial s='{"+items+"}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var args=Assert.Single(graph.GetFactory(UhdmObjectType.Assignment)).GetFieldRef("Rhs")!.GetFieldList("Operands");
            Assert.Equal("INT:3,INT:"+n+",INT:11",string.Join(",",args.Select(a=>Assert.Single(a.GetFieldList("Operands")).GetFieldString("VpiValue"))));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,476001).ToString(),threads:1);
    }

    /// <summary>Direct and aliased type queries agree on the selected element's specialization.</summary>
    [Fact]
    public void InterfaceTypes_Bits()
    {
        Check.Sample(Gen.Int[2,128],width=>
        {
            string source="interface I #(parameter int W=3)(); typedef logic [W-1:0] T; T payload; endinterface "+
                "module t; I #("+width+") a[2](); localparam int N=$bits(a[1].T); typedef a[1].T U; localparam int M=$bits(U); localparam int K=$bits(a[0].payload); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            foreach (var name in new[]{"N","M","K"})
            {
                var p=Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),v=>v.Name==name);
                Assert.Equal("INT:"+width,p.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,473001).ToString(),threads:1);
    }

    /// <summary>Changing the definition's parameter changes only the initialized lane.</summary>
    [Fact]
    public void RecordDefaults_Initializer()
    {
        Check.Sample(Gen.Int[1,2047],value=>
        {
            string source="module t; parameter int K="+value+"; typedef struct {bit [7:0] x=K;bit [7:0] y;} S; S v; localparam S p='{y:17}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var param=Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),m=>m.Name=="p");
            var variable=Assert.Single(graph.GetFactory(UhdmObjectType.StructVar),m=>m.Name=="v");
            int high=(value%256)*256;
            Assert.Equal(high,Convert.ToInt32(variable.GetFieldRef("Expr")!.GetFieldString("VpiValue")[4..],16));
            Assert.Equal(high+17,Convert.ToInt32(param.GetFieldRef("Expr")!.GetFieldString("VpiValue")[4..],16));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,472001).ToString(),threads:1);
    }

    /// <summary>Key order cannot alter the cast widths of heterogeneous fields.</summary>
    [Fact]
    public void PackedRecord_KeyOrder()
    {
        Check.Sample(Gen.Select(Gen.Int[1,48],Gen.Int[1,48],Gen.Bool,static (a,b,x)=>(a,b,x)),sample=>
        {
            var (a,b,reverse)=sample;
            string items=reverse ? "b:8,a:3" : "a:3,b:8";
            string source="module t; struct packed { bit ["+(a-1)+":0] a; bit ["+(b-1)+":0] b; } s; initial s='{"+items+"}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var args=Assert.Single(graph.GetFactory(UhdmObjectType.Assignment)).GetFieldRef("Rhs")!.GetFieldList("Operands");
            Assert.Equal((long)a,args[0].GetFieldInt("VpiSize"));
            Assert.Equal((long)b,args[1].GetFieldInt("VpiSize"));
            Assert.Equal("INT:3",Assert.Single(args[0].GetFieldList("Operands")).GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,470001).ToString(),threads:1);
    }

    /// <summary>A subscript counts whole elements from the declared right endpoint.</summary>
    [Fact]
    public void RecordArrays_Subscript()
    {
        Check.Sample(Gen.Select(Gen.Int[1,32],Gen.Int[2,8],Gen.Bool,Gen.Int[0,100],static (w,n,f,k)=>(w,n,f,k)),sample=>
        {
            var (width,length,forward,draw)=sample;
            int pos=draw%length, left=forward ? -1 : length-2, right=forward ? length-2 : -1;
            int sub=forward ? left+pos : left-pos;
            string source=$"module t; typedef struct {{logic [{width-1}:0] a[{left}:{right}];}} S; S s; initial s.a[{sub}]=1; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var lhs=Assert.Single(graph.GetFactory(UhdmObjectType.Assignment)).GetFieldRef("Lhs")!;
            int first=width*(length-1-pos);
            Assert.Equal("UINT:"+first,lhs.GetFieldRef("Right_range")!.GetFieldString("VpiValue"));
            Assert.Equal("UINT:"+(first+width-1),lhs.GetFieldRef("Left_range")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,469001).ToString(),threads:1);
    }

    /// <summary>Generated instances use the parent binding while undeclared scalar actuals still infer nets.</summary>
    [Fact]
    public void InterfaceView_OuterScope()
    {
        Check.Sample(Gen.Int[1,8],count=>
        {
            string source="interface B; logic d; endinterface module sink(B p, input logic a); endmodule "+
                "module t; B src(); for(genvar i=0;i<"+count+";i++) begin: stage sink s(src,scalar); end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            Assert.Equal(count,graph.GetFactory(UhdmObjectType.LogicNet).Count(n=>n.Name=="scalar"));
            Assert.DoesNotContain(graph.GetFactory(UhdmObjectType.LogicNet),n=>n.Name=="src");
        },iter:FuzzConfig.IterCount,seed:new PCG(1,468001).ToString(),threads:1);
    }

    /// <summary>Plain generate wrappers preserve member identity and specialized width.</summary>
    [Fact]
    public void InterfaceView_RegionWidth()
    {
        Check.Sample(Gen.Int[2,65],width=>
        {
            string source="interface B #(parameter int W=1)(input logic [W-1:0] r); generate logic [W:0] d; endgenerate modport mp(input r,d); endinterface "+
                "module sink(B.mp p); endmodule module t; B #("+width+") b('0); sink s(b); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            foreach (var (name,size) in new[]{("p.r",width),("p.d",width+1)})
            {
                var port=Assert.Single(graph.GetFactory(UhdmObjectType.Port),p=>p.Name==name);
                Assert.Equal((long)size,port.GetFieldRef("Low_conn")!.GetFieldRef("Actual_group")!.GetFieldInt("VpiSize"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,467001).ToString(),threads:1);
    }

    /// <summary>Nested aliases retain the computed width of the innermost specialization.</summary>
    [Fact]
    public void InterfaceTypes_AliasChain()
    {
        Check.Sample(Gen.Int[2,32],width=>
        {
            string source="interface leaf #(parameter int W=1)(); typedef logic [W-1:0] lane_t; endinterface "+
                "interface hub #(parameter int N=1)(); leaf #(N*3) p(); typedef p.lane_t data_t; endinterface "+
                "module t; hub #("+width+") link(); typedef link.data_t local_t; local_t v; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            Assert.Equal((long)width*3,Assert.Single(graph.GetFactory(UhdmObjectType.LogicVar),v=>v.Name=="v").GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,466001).ToString(),threads:1);
    }

    /// <summary>Read a named constant field at the declared left index in either direction.</summary>
    [Fact]
    public void RecordArrays_LeftEdge()
    {
        Check.Sample(Gen.Select(Gen.Int[2,8],Gen.Bool,Gen.Int[1,127],static (n,x,v)=>(n,x,v)),sample=>
        {
            var (n,x,v)=sample;
            int left=x ? n+3 : 4;
            int right=x ? 4 : n+3;
            string contents=string.Join(",",Enumerable.Range(v,n));
            string source=$"typedef struct {{ int id; byte items[{left}:{right}]; }} S; module t; "+
                "localparam S p='{items:'{"+contents+"},id:3}; localparam int r=p.items["+left+"]; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var param=Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),p=>p.Name=="r");
            Assert.Equal("INT:"+v,param.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,465001).ToString(),threads:1);
    }

    /// <summary>A parameterized sized cast of an unbased one sets every target bit.</summary>
    [Fact]
    public void Casts_FillWidth()
    {
        Check.Sample(Gen.Int[2,30],width=>
        {
            string source="module t; localparam int W="+width+"; localparam int v=W'('1); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var n=Assert.Single(graph.GetFactory(UhdmObjectType.Parameter),p=>p.Name=="v");
            Assert.Equal("INT:"+((1<<width)-1),n.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,462001).ToString(),threads:1);
    }

    /// <summary>Nested concatenations sum the specialized signal widths without evaluating data.</summary>
    [Fact]
    public void InterfaceTypes_ConcatWidth()
    {
        Check.Sample(Gen.Select(Gen.Int[2,32],Gen.Int[2,32],static (x,y)=>(x,y)),sample=>
        {
            var (x,y)=sample;
            string source="interface bus #(parameter int W=1)(); logic [W-1:0] v; endinterface module u(bus a,b); "+
                "localparam int n=$bits({a.v,{b.v,a.v}}); endmodule module t; bus #("+x+") p(); bus #("+y+") q(); u r(.b(q),.a(p)); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var node=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),m=>m.Name=="r");
            var n=Assert.Single(node.GetFieldList("Parameters"),p=>p.Name=="n");
            Assert.Equal("INT:"+(2*x+y),n.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,461001).ToString(),threads:1);
    }

    /// <summary>Check nested row positions independently of target range direction.</summary>
    [Fact]
    public void ArrayActuals_MatrixOrdinals()
    {
        Check.Sample(Gen.Select(Gen.Int[2,5],Gen.Int[2,5],Gen.Bool,static (n,m,x)=>(n,m,x)),sample=>
        {
            var (rows,cols,descending)=sample;
            string rowAxis=descending ? $"[{rows-1}:0]" : $"[0:{rows-1}]";
            string colAxis=descending ? $"[0:{cols-1}]" : $"[{cols-1}:0]";
            string data=string.Join(",",Enumerable.Range(0,rows).Select(i=>"'{" + string.Join(",",Enumerable.Range(1+i*cols,cols))+"}"));
            string source="module u #(parameter int a"+rowAxis+colAxis+"); localparam int r=a[0][0]; endmodule module t; u #('{" +data+"}) p(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var node=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),m=>m.Name=="p");
            var r=Assert.Single(node.GetFieldList("Parameters"),p=>p.Name=="r");
            Assert.Equal("INT:"+(descending ? (rows-1)*cols+1 : cols),r.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,460001).ToString(),threads:1);
    }

    /// <summary>Specializations and packed dimensions survive serialization independently.</summary>
    [Fact]
    public void InterfaceTypes_SiblingWidths()
    {
        Check.Sample(Gen.Select(Gen.Int[2,24],Gen.Int[2,24],Gen.Int[2,4],static (a,b,n)=>(a,b,n)),sample=>
        {
            var (a,b,n)=sample;
            string source="interface bus #(parameter int W=1)(); typedef logic [W-1:0] addr_t; endinterface module t; "+
                $"bus #({a}) p(); bus #(.W({b})) q(); localparam type X=p.addr_t; localparam type Y=q.addr_t[{n-1}:0]; X x; Y y; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var vars=graph.GetFactory(UhdmObjectType.LogicVar);
            Assert.Equal((long)a,Assert.Single(vars,v=>v.Name=="x").GetFieldInt("VpiSize"));
            Assert.Equal((long)b*n,Assert.Single(vars,v=>v.Name=="y").GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,458001).ToString(),threads:1);
    }

    /// <summary>Compare every returned element to its source subscript modulo the leaf width.</summary>
    [Fact]
    public void ArrayReturn_OrderedValues()
    {
        Check.Sample(Gen.Select(Gen.Int[1,10],Gen.Bool,Gen.Int[0,25],static (n,x,v)=>(n,x,v)),sample=>
        {
            var (n,x,v)=sample;
            string axis=x ? $"[{n-1}:0]" : $"[0:{n-1}]";
            string source="module t; typedef logic [3:0] T"+axis+"; function automatic T f(); for(int i=0;i<"+n+
                ";i++) f[i]=i+"+v+"; endfunction T a; initial a=f(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var pattern=Assert.Single(graph.GetFactory(UhdmObjectType.Operation),
                node=>node.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp);
            var elems=pattern.GetFieldList("Operands");
            Assert.Equal(n,elems.Count);
            for (int i=0;i<n;i++)
            {
                string text=elems[i].GetFieldString("VpiValue");
                Assert.StartsWith("HEX:",text);
                Assert.Equal(((x ? n-1-i : i)+v)&15,Convert.ToInt32(text[4..],16));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,457001).ToString(),threads:1);
    }

    /// <summary>Vary length and range direction without allowing a fixed-width suffix to replace a string.</summary>
    [Fact]
    public void ParameterStrings_KeepFullValue()
    {
        Check.Sample(Gen.Select(Gen.Int[0,120],Gen.Bool,Gen.Bool,static (n,x,y)=>(n,x,y)),sample=>
        {
            var (n,x,y)=sample;
            string prefix=new('k',n);
            string range=x ? "[3:2]" : "[2:3]";
            string text="module u #(parameter string s"+range+"='{\"\",\"\"}); initial $display(s["+(y?2:3)+"]); endmodule "+
                "module t; localparam string a[2]='{\""+prefix+"A12345678\",\""+prefix+"B12345678\"}; u #(a) x(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            string wanted=prefix+(x==y ? "B" : "A")+"12345678";
            var value=Assert.Single(graph.GetFactory(UhdmObjectType.Constant),c=>c.GetFieldString("VpiValue")=="STRING:"+wanted);
            Assert.Equal(UhdmObjectType.StringTypespec,value.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.ObjectType);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,456001).ToString(),threads:1);
    }

    /// <summary>Formal bounds belong to the instance, while element order belongs to the actual.</summary>
    [Fact]
    public void ArrayActuals_BindInOrder()
    {
        Check.Sample(Gen.Select(Gen.Int[1,9],Gen.Bool,Gen.Bool,Gen.Int[1,81],static (n,x,y,v)=>(n,x,y,v)),sample=>
        {
            var (n,x,y,v)=sample;
            string axis=x ? $"[{n}:1]" : $"[1:{n}]";
            string source="module u #(parameter int a"+axis+"='{"+n+"{0}}); localparam int R=a[1]; endmodule "+
                "module t; localparam int d"+(y ? $"[{n+3}:4]" : $"[4:{n+3}]")+"='{"+
                string.Join(",",Enumerable.Range(v,n))+"}; u #(.a(d)) x(); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var child=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),m=>m.Name=="x");
            var value=Assert.Single(child.GetFieldList("Parameters"),p=>p.Name=="R");
            Assert.Equal("INT:"+(x ? v+n-1 : v),value.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,454001).ToString(),threads:1);
    }

    /// <summary>Changing a single int element changes equality across opposite range directions.</summary>
    [Fact]
    public void StaticRows_CompareByPosition()
    {
        Check.Sample(Gen.Select(Gen.Int[1,8],Gen.Bool,Gen.Int[1,80],static (n,d,v)=>(n,d,v)),sample=>
        {
            var (n,d,v)=sample;
            var seq=Enumerable.Range(v,n).ToArray();
            string source="module t; localparam int A["+(n-1)+":0]='{"+string.Join(",",seq)+"}; ";
            if (d) seq[v%n]++;
            source+="localparam int B["+n+"]='{"+string.Join(",",seq)+"}; localparam int R=(A==B); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var top=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),m=>m.Name=="t");
            var value=Assert.Single(top.GetFieldList("Parameters"),p=>p.Name=="R");
            Assert.Equal(d ? "INT:0" : "INT:1",value.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,452001).ToString(),threads:1);
    }

    /// <summary>Map one explicit key into the MSB-first operand order independently of its numeric low end.</summary>
    [Fact]
    public void PackedFields_KeyAndWidth()
    {
        Check.Sample(Gen.Select(Gen.Int[2,9],Gen.Int[2,12],Gen.Bool,Gen.Int[0,99],static (n,m,x,k)=>(n,m,x,k)),sample=>
        {
            var (n,m,x,k)=sample;
            int key=k%n+1;
            string range=x ? $"[{n}:1]" : $"[1:{n}]";
            string source="module t; logic "+range+"["+m+":1] a; initial a='{"+key+":1,default:0}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var parts=Assert.Single(graph.GetFactory(UhdmObjectType.Assignment)).GetFieldRef("Rhs")!.GetFieldList("Operands");
            Assert.Equal(n,parts.Count);
            int expected=x ? n-key : key-1;
            for (int i=0;i<n;i++)
            {
                Assert.Equal(m,(int)parts[i].GetFieldInt("VpiSize"));
                var value=Assert.Single(parts[i].GetFieldList("Operands")).GetFieldString("VpiValue");
                Assert.Equal(i==expected ? "1" : "0",value.Split(':').Last());
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,451001).ToString(),threads:1);
    }

    /// <summary>Coordinates map bijectively into low-index-first flattened storage.</summary>
    [Fact]
    public void FixedPatterns_PhysicalSlots()
    {
        Check.Sample(Gen.Select(Gen.Int[1,7],Gen.Int[1,7],Gen.Bool,Gen.Bool,static (n,m,x,y)=>(n,m,x,y)),sample=>
        {
            var (n,m,x,y)=sample;
            string Range(int size,bool reverse)=>reverse ? $"[{size}:1]" : $"[1:{size}]";
            string source="module t; int a"+Range(n,x)+Range(m,y)+"; initial a='{"+n+"{'{"+m+"{3}}}}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var writes=graph.GetFactory(UhdmObjectType.Assignment);
            Assert.Equal(n*m,writes.Count);
            for (int i=0;i<n*m;i++)
            {
                int row=x ? n-1-i/m : i/m;
                int col=y ? m-1-i%m : i%m;
                var lhs=writes[i].GetFieldRef("Lhs")!;
                Assert.Equal("UINT:"+(row*m+col),lhs.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,450001).ToString(),threads:1);
    }

    /// <summary>Only homogeneous unbounded string records receive the queue layout.</summary>
    [Fact]
    public void StringQueue_Members()
    {
        Check.Sample(Gen.Select(Gen.Int[2,10],Gen.Bool,Gen.Bool,static (n,mixed,bound)=>(n,mixed,bound)),sample=>
        {
            var (n,mixed,bound)=sample;
            string fields=string.Join(" ",Enumerable.Range(0,n).Select(i=>(mixed && i==n-1 ? "int " : "string ")+"f"+i+";"));
            string source="typedef struct {"+fields+"} R; class C; R q["+(bound ? "$:2" : "$")+"]; endclass module t; C obj; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions{TopModule="t"});
            if (!result.TryGetValue(out var db,out var why))
            {
                Assert.True(bound && why!.Message.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE"),why?.Message);
                return;
            }
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var q=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),a=>a.Name=="q");
            var attrs=q.GetFieldList("Attributes").Where(a=>a.Name=="vfe.string_record.1");
            if (mixed || bound) Assert.Empty(attrs);
            else Assert.Equal(n.ToString(),Assert.Single(attrs).GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,448001).ToString(),threads:1);
    }

    /// <summary>Row typedefs retain their declared direction and the full packed width.</summary>
    [Fact]
    public void QueueRow_Domain()
    {
        Check.Sample(Gen.Select(Gen.Int[65,320],Gen.Int[1,31],Gen.Bool,static (w,n,desc)=>(w,n,desc)),sample=>
        {
            var (w,n,desc)=sample;
            int left=desc ? n : 0, right=desc ? 0 : n;
            string source=$"module t; typedef bit [{w-1}:0] W; typedef W R[{left}:{right}]; typedef R Q[$]; Q a; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var q=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),v=>v.Name=="a");
            Assert.Empty(q.GetFieldList("Ranges"));
            var row=Assert.Single(q.GetFieldList("Variables"));
            var range=Assert.Single(row.GetFieldList("Ranges"));
            Assert.Equal("UINT:"+left,range.GetFieldRef("Left_expr")!.GetFieldString("VpiValue"));
            Assert.Equal("UINT:"+right,range.GetFieldRef("Right_expr")!.GetFieldString("VpiValue"));
            Assert.Equal((long)w,Assert.Single(row.GetFieldList("Variables")).GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,447001).ToString(),threads:1);
    }

    /// <summary>Reindexing a descending actual for a dynamic formal preserves declaration order.</summary>
    [Fact]
    public void ArrayCall_ValueOrder()
    {
        Check.Sample(Gen.Select(Gen.Int[1,8],Gen.Int[1,100],Gen.Bool,static (n,v,dyn)=>(n,v,dyn)),sample=>
        {
            var (n,v,dyn)=sample;
            string dims="["+(n-1)+":0]";
            string source="module t; typedef int T"+dims+"; localparam int A"+dims+"='{"+
                string.Join(",",Enumerable.Range(v,n))+"}; function automatic T f(int x"+(dyn ? "[]" : dims)+
                "); for (int i=0;i<"+n+";i++) f[i]=x[i]+1; endfunction localparam int B"+dims+
                "=f(A); localparam int R=B[0]; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var top=Assert.Single(graph.GetFactory(UhdmObjectType.ModuleInst),m=>m.Name=="t");
            var value=Assert.Single(top.GetFieldList("Parameters"),p=>p.Name=="R");
            Assert.Equal("INT:"+(dyn ? v+1 : v+n),value.GetFieldRef("Expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,445001).ToString(),threads:1);
    }

    /// <summary>Allocation extent and positional source count are independent, even at zero.</summary>
    [Fact]
    public void Allocation_SourceCardinality()
    {
        Check.Sample(Gen.Select(Gen.Int[0,9],Gen.Int[0,7],static (n,len)=>(n,len)),sample=>
        {
            var (n,len)=sample;
            var values=string.Join(",",Enumerable.Range(1,len));
            string text="module t; int a[]=new["+n+"]('{"+values+"}); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(text)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var array=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),a=>a.Name=="a");
            var alloc=array.GetFieldRef("Expr");
            Assert.NotNull(alloc);
            var args=alloc.GetFieldList("Tf_call_args");
            Assert.Equal(2,args.Count);
            Assert.Equal(len,args[1].GetFieldList("Operands").Count);
            Assert.Equal(UhdmVpi.VpiAssignmentPatternOp,args[1].GetFieldInt("VpiOpType"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,444001).ToString(),threads:1);
    }

    /// <summary>Row repetition preserves an empty or singleton pattern and an explicit count.</summary>
    [Fact]
    public void ReplicatedRows_RetainCount()
    {
        Check.Sample(Gen.Select(Gen.Int[2,45],Gen.Int[0,5],static (n,len)=>(n,len)),sample=>
        {
            var (n,len)=sample;
            var values=string.Join(",",Enumerable.Range(1,len));
            string src="module t; int m[][]='{"+n+"{'{"+values+"}}}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(src)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var init=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),v=>v.Name=="m").GetFieldRef("Expr")!;
            Assert.Equal("vfe.pattern.repeat_one",Assert.Single(init.GetFieldList("Attributes")).Name);
            var ops=init.GetFieldList("Operands");
            Assert.Equal(2,ops.Count);
            Assert.Equal("UINT:"+n,ops[0].GetFieldString("VpiValue"));
            Assert.Equal(len,ops[1].GetFieldList("Operands").Count);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,443001).ToString(),threads:1);
    }

    /// <summary>Adding an outer dimension to a runtime typedef preserves both axes and row arity.</summary>
    [Fact]
    public void AliasRows_PreserveRowArity()
    {
        Check.Sample(Gen.Select(Gen.Int[1,6],Gen.Bool,Gen.Bool,static (len,q,r)=>(len,q,r)),sample=>
        {
            var (len,q,r)=sample;
            var values=string.Join(",",Enumerable.Range(1,len));
            string source="module t; typedef int T["+(r ? "$" : "")+"]; T a["+(q ? "$" : "")+
                "]; initial a='{T'{"+values+"},{9}}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var outer=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),v=>v.Name=="a");
            Assert.Equal(q ? UhdmVpi.VpiQueueArray : UhdmVpi.VpiDynamicArray,outer.GetFieldInt("VpiArrayType"));
            var inner=Assert.Single(outer.GetFieldList("Variables"));
            Assert.Equal(r ? UhdmVpi.VpiQueueArray : UhdmVpi.VpiDynamicArray,inner.GetFieldInt("VpiArrayType"));
            var pattern=Assert.Single(graph.GetFactory(UhdmObjectType.Assignment)).GetFieldRef("Rhs")!;
            var rows=pattern.GetFieldList("Operands");
            Assert.Equal(2,rows.Count);
            Assert.Equal(len,rows[0].GetFieldList("Operands").Count);
            Assert.Single(rows[1].GetFieldList("Operands"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,442001).ToString(),threads:1);
    }

    /// <summary>All module string axes survive packed reload in traversal order.</summary>
    [Fact]
    public void ModuleTuples_RejectPartialKeys()
    {
        Check.Sample(Gen.Select(Gen.Int[2,8],Gen.Bool,static (rank,shorter)=>(rank,shorter)),sample=>
        {
            var (rank,shorter)=sample;
            var keys=Enumerable.Range(0,rank).Select(i=>"k"+i).ToArray();
            string axes=string.Concat(Enumerable.Repeat("[string]",rank));
            string path=string.Concat(keys.Take(shorter ? rank-1 : rank).Select(k=>"["+k+"]"));
            string source=$"module t; int m{axes}; initial foreach (m[{string.Join(",",keys)}]) m{path}=1; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (shorter)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.FuncCall),v=>v.Name=="__vfe_string_path__");
            var next=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),v=>v.Name=="next");
            var cursors=next.GetFieldList("Tf_call_args").Select(a=>a.GetFieldRef("Actual_group")!).ToArray();
            Assert.Equal(keys,cursors.Select(c=>c.Name));
            Assert.Equal(cursors,call.GetFieldList("Tf_call_args").Select(a=>a.GetFieldRef("Actual_group")!));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,441001).ToString(),threads:1);
    }

    /// <summary>Nested patterns retain both queue and dynamic axes, including empty and singleton rows.</summary>
    [Fact]
    public void NestedInitializer_KeepsRows()
    {
        Check.Sample(Gen.Select(Gen.Int[0,7],Gen.Bool,Gen.Bool,static (len,q,r)=>(len,q,r)),sample=>
        {
            var (len,q,r)=sample;
            var values=string.Join(",",Enumerable.Range(1,len));
            string source="module t; int a["+(q ? "$" : "")+"]["+(r ? "$" : "")+"]='{'{"+values+"},'{9}}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var outer=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),v=>v.Name=="a");
            Assert.Equal(q ? UhdmVpi.VpiQueueArray : UhdmVpi.VpiDynamicArray,outer.GetFieldInt("VpiArrayType"));
            var inner=Assert.Single(outer.GetFieldList("Variables"));
            Assert.Equal(r ? UhdmVpi.VpiQueueArray : UhdmVpi.VpiDynamicArray,inner.GetFieldInt("VpiArrayType"));
            var rows=outer.GetFieldRef("Expr")!.GetFieldList("Operands");
            Assert.Equal(2,rows.Count);
            Assert.Equal(len,rows[0].GetFieldList("Operands").Count);
            Assert.Single(rows[1].GetFieldList("Operands"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,440001).ToString(),threads:1);
    }

    /// <summary>Live extent queries cannot depend on a queue's declared capacity or element width.</summary>
    [Fact]
    public void SequenceQuery_RetainsLiveReceiver()
    {
        Check.Sample(Gen.Select(Gen.Int[1,31],Gen.Int[0,127],Gen.Bool,static (width,cap,dyn)=>(width,cap,dyn)),sample=>
        {
            var (width,cap,dyn)=sample;
            var dim=dyn ? "" : "$:"+cap;
            string source=$"module t; bit [{width-1}:0] q[{dim}]; int v; initial v=$right(q); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var size=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
            Assert.Equal("q",size.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.Name);
            Assert.Equal((long)UhdmVpi.VpiSubOp,size.Parent!.GetFieldInt("VpiOpType"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,439001).ToString(),threads:1);
    }

    /// <summary>Row bounds must survive packing in declaration order, regardless of their origin.</summary>
    [Fact]
    public void FixedRow_RetainsDeclaredAxis()
    {
        Check.Sample(Gen.Select(Gen.Int[0,31],Gen.Int[0,31],Gen.Bool,static (left,right,q)=>(left,right,q)),sample=>
        {
            var (left,right,q)=sample;
            string source=$"module t; int a[{(q ? "$" : "")}][{left}:{right}]; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var outer=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),n=>n.Name=="a");
            Assert.Empty(outer.GetFieldList("Ranges"));
            var row=Assert.Single(outer.GetFieldList("Variables"));
            var axis=Assert.Single(row.GetFieldList("Ranges"));
            Assert.Equal("UINT:"+left,axis.GetFieldRef("Left_expr")!.GetFieldString("VpiValue"));
            Assert.Equal("UINT:"+right,axis.GetFieldRef("Right_expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,438001).ToString(),threads:1);
    }

    /// <summary>The queue bound must refer to the selected queue even when assignment targets differ.</summary>
    [Fact]
    public void QueueEnd_RetainsReceiver()
    {
        Check.Sample(Gen.Select(Gen.Int[0,63],Gen.Bool,static (count,other)=>(count,other)),sample=>
        {
            var (count,other)=sample;
            string name=other ? "b" : "a";
            string source=$"module t; int a[$],b[$]; initial a={name}[0:$-{count}]; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var part=Assert.Single(graph.GetFactory(UhdmObjectType.PartSelect));
            var size=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
            Assert.False(part.GetFieldBool("VpiConstantSelect"));
            Assert.Equal(name,size.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!.Name);
            var last=part.GetFieldRef("Right_range")!.GetFieldList("Operands")[0];
            Assert.Equal((long)UhdmVpi.VpiSubOp,last.GetFieldInt("VpiOpType"));
            Assert.Equal("INT:1",last.GetFieldList("Operands")[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,437001).ToString(),threads:1);
    }

    /// <summary>Translate the rightmost lane to bit zero for both directions of a packed enum array.</summary>
    [Fact]
    public void PackedEnum_LaneWidthAndOffset()
    {
        Check.Sample(Gen.Select(Gen.Int[1,16],Gen.Int[2,6],Gen.Bool,static (w,n,asc)=>(w,n,asc)),sample=>
        {
            var (w,n,asc)=sample;
            int left=asc ? 2 : n+1;
            int right=asc ? n+1 : 2;
            string source=$"module t; enum logic [{w-1}:0] {{Key=1}} [{left}:{right}] c; initial c[{left}]=Key; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            Assert.Equal(w*n,Assert.Single(graph.GetFactory(UhdmObjectType.LogicVar),v=>v.Name=="c").GetFieldInt("VpiSize"));
            var part=Assert.Single(graph.GetFactory(UhdmObjectType.PartSelect));
            Assert.Equal("UINT:"+(w*n-1),part.GetFieldRef("Left_range")!.GetFieldString("VpiValue"));
            Assert.Equal("UINT:"+(w*(n-1)),part.GetFieldRef("Right_range")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,436001).ToString(),threads:1);
    }

    /// <summary>Check dependent module enum labels against integers chosen to fit the declared base type.</summary>
    [Fact]
    public void EnumValues_FollowEarlierModuleParameters()
    {
        Check.Sample(Gen.Select(Gen.Int[0,12],Gen.Int[1,7],static (shift,factor)=>(shift,factor)),sample=>
        {
            var (shift,factor)=sample;
            string source=$"module t; parameter int STEP={factor}; localparam logic [15:0] M=STEP<<{shift}; "+
                "typedef enum logic [15:0] {Start=M, Next, EndValue=M+9} code_t; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            int start=factor*(1<<shift);
            foreach (var (name,value) in new[]{("Start",start),("Next",start+1),("EndValue",start+9)})
                Assert.Equal("UINT:"+value,Assert.Single(graph.GetFactory(UhdmObjectType.EnumConst),n=>n.Name==name).GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,435001).ToString(),threads:1);
    }

    /// <summary>Queue bounds are evaluated in declaration scope without converting the maximum into a length.</summary>
    [Fact]
    public void QueueBound_UsesConstantMaximum()
    {
        Check.Sample(Gen.Select(Gen.Int[0,65535],Gen.Bool,static (limit,bad)=>(limit,bad)),sample=>
        {
            var (limit,bad)=sample;
            string expr=bad ? "-N-1" : "N+0";
            string source=$"module t; localparam int N={limit}; int q[$:{expr}]; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool ok=result.TryGetValue(out var db,out var why);
            if (bad)
            {
                Assert.False(ok);
                Assert.Contains("VFE_UNSUPPORTED_QUEUE_BOUND",why!.Message);
                return;
            }
            Assert.True(ok,why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var queue=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar),q=>q.Name=="q");
            var range=Assert.Single(queue.GetFieldList("Ranges"));
            Assert.Equal("UINT:"+limit,range.GetFieldRef("Right_expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,433001).ToString(),threads:1);
    }

    /// <summary>The system function and task differ even if the source expression has the same payload.</summary>
    [Fact]
    public void Cast_SeparatesNullFromZeroAndTaskFromDiscard()
    {
        Check.Sample(Gen.Select(Gen.Bool,Gen.Bool,Gen.Int[0,12],static (discard,handle,space)=>(discard,handle,space)),sample=>
        {
            var (discard,handle,space)=sample;
            string text=handle ? "null" : "0";
            string call=$"$cast(x,{new string(' ',space)}{text})";
            if (discard) call=$"void'({call})";
            string source=$"class Item; endclass module t; Item x; initial {call}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var kind=discard ? UhdmObjectType.SysFuncCall : UhdmObjectType.SysTaskCall;
            var cast=Assert.Single(graph.GetFactory(kind),o=>o.Name=="$cast");
            var arg=cast.GetFieldList("Tf_call_args").Last();
            Assert.Equal(text,arg.GetFieldString("VpiDecompile"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,431001).ToString(),threads:1);
    }

    /// <summary>A locator result always has one queue dimension, independent of key and call spelling.</summary>
    [Fact]
    public void Locator_UsesValueTypeAndQueueShape()
    {
        Check.Sample(Gen.Select(Gen.Int[2,63],Gen.Bool,Gen.Bool,static (width,map,parens)=>(width,map,parens)),sample=>
        {
            var (width,map,parens)=sample;
            string source=$"module t; bit [{width-1}:0] a[{(map ? "string" : "$")}]; string s; initial s=$typename(a.max{(parens ? "()" : "")}); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),o=>o.Name=="max");
            var queue=call.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
            Assert.Equal((long)UhdmVpi.VpiQueueArray,queue.GetFieldInt("VpiArrayType"));
            var receiver=call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group")!;
            var value=Assert.Single(receiver.GetFieldList("Variables"));
            Assert.Equal((long)width,value.GetFieldInt("VpiSize"));
            Assert.Same(value.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec"),
                queue.GetFieldRef("Elem_typespec")!.GetFieldRef("Actual_typespec"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,430001).ToString(),threads:1);
    }

    /// <summary>Type-reference casts depend on the declaration even when the operand has a different width.</summary>
    [Fact]
    public void TypeReference_UsesTargetWidthAndSign()
    {
        Check.Sample(Gen.Select(Gen.Int[2,63],Gen.Bool,static (width,signed)=>(width,signed)),sample=>
        {
            var (width,signed)=sample;
            string sign=signed ? "signed" : "unsigned";
            string source=$"module t; int x; bit {sign} [{width-1}:0] y; initial y=type(y)'(x); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var why),why?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cast=Assert.Single(graph.GetFactory(UhdmObjectType.Operation),o=>o.GetFieldInt("VpiOpType")==UhdmVpi.VpiCastOp);
            Assert.Equal((long)width,cast.GetFieldInt("VpiSize"));
            Assert.Equal(signed,cast.GetFieldRef("Typespec")!.GetFieldBool("VpiSigned"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,429001).ToString(),threads:1);
    }

    /// <summary>Signed and hexadecimal spellings of an int key collide after conversion.</summary>
    [Fact]
    public void SparseKeys_NormalizeBeforeDuplicateCheck()
    {
        Check.Sample(Gen.Select(Gen.Int[1,65535],Gen.Bool,static (n,same)=>(n,same)),sample=>
        {
            var (n,same)=sample;
            uint other=unchecked((uint)(-n+(same ? 0 : 1)));
            string source="module t; int m[int]; initial m='{-"+n+":3,32'h"+other.ToString("x8")+":5}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool ok=result.TryGetValue(out _,out var error);
            Assert.Equal(!same,ok);
            if (same) Assert.Contains("VFE_UNSUPPORTED_MAP_PATTERN",error!.Message);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,425001).ToString(),threads:1);
    }

    /// <summary>Default and explicit handle specializations must not share a field declaration.</summary>
    [Fact]
    public void HandleMap_BindsDefaultsAndOverrides()
    {
        var gen=Gen.Select(Gen.Int[1,999],Gen.Bool,Gen.Bool,static (n,reverse,bad)=>(n,reverse,bad));
        Check.Sample(gen,sample=>
        {
            var (n,reverse,bad)=sample;
            string a="A"+n,b="B"+n;
            var plain="Registry plain;";
            var specific="Registry #("+(bad ? "missing_t" : b)+") specific;";
            string source="class "+a+"; endclass class "+b+"; endclass class Registry #(type T="+a+"); "+
                "T slots[int]; endclass module t; "+(reverse ? specific+plain : plain+specific)+" endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool ok=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(ok);
                Assert.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT",error!.Message);
                return;
            }
            Assert.True(ok,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var slots=graph.GetFactory(UhdmObjectType.ArrayVar).Where(x=>x.Name=="slots").ToList();
            Assert.Equal(2,slots.Count);
            foreach (var map in slots)
            {
                var item=Assert.Single(map.GetFieldList("Variables"));
                var target=item.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
                Assert.Equal(map.Parent!.Name=="Registry" ? a : b,target.Name);
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,424001).ToString(),threads:1);
    }

    /// <summary>Each projection owns its record and signed field slice, including a shadowed iterator.</summary>
    [Fact]
    public void MapIterator_BindsFieldByDeclaration()
    {
        var gen=Gen.Select(Gen.Int[0,511],Gen.Bool,Gen.Bool,Gen.Bool,static (n,last,wild,bad)=>(n,last,wild,bad));
        Check.Sample(gen,sample=>
        {
            var (n,last,wild,bad)=sample;
            var name="it"+n;
            var key=wild ? "*" : "int";
            var field=bad ? "missing" : last ? "right" : "left";
            var source="module t; typedef struct {int left,right;} row_t; int "+name+"; "+
                "initial begin row_t rows["+key+"]; int outq[$]; outq=rows.map("+name+") with ("+name+"."+field+"); end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool ok=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(ok);
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_METHOD",error!.Message);
                return;
            }
            Assert.True(ok,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
            var member=call.GetFieldRef("With")!;
            Assert.Equal(UhdmObjectType.PartSelect,member.ObjectType);
            Assert.Same(call,member.GetFieldRef("Actual_group")!.GetFieldRef("Actual_group")!.Parent);
            Assert.Equal(last ? "INT:0" : "INT:32",member.GetFieldRef("Right_range")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,423001).ToString(),threads:1);
    }

    /// <summary>Changing the enum origin must change the map keys, including implicit successors.</summary>
    [Fact]
    public void EnumDictionary_PreservesKeyOwnership()
    {
        var gen=Gen.Select(Gen.Int[-128,128],Gen.Bool,Gen.Bool,static (origin,reverse,foreign)=>(origin,reverse,foreign));
        Check.Sample(gen,sample=>
        {
            var (origin,reverse,foreign)=sample;
            var first=foreign ? "Other" : "A";
            var entries=reverse ? "B:\"b\","+first+":\"a\"" : first+":\"a\",B:\"b\"";
            var source="class C; typedef enum int {A="+origin+",B} kind_t; typedef enum int {Other=999} another_t; "+
                "static string dict[kind_t]='{"+entries+"}; endclass module t; C obj; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool ok=result.TryGetValue(out var db,out var error);
            if (foreign)
            {
                Assert.False(ok);
                Assert.Contains("VFE_UNSUPPORTED_MAP_PATTERN",error!.Message);
                return;
            }
            Assert.True(ok,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var map=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar));
            var items=map.GetFieldRef("Expr")!.GetFieldList("Operands");
            Assert.Equal(4,items.Count);
            Assert.Equal("INT:"+origin,items[reverse ? 2 : 0].GetFieldString("VpiValue"));
            Assert.Equal("INT:"+(origin+1),items[reverse ? 0 : 2].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,422001).ToString(),threads:1);
    }

    /// <summary>Pack equivalent numeric and text keys once, independent of typedef spelling.</summary>
    [Fact]
    public void WildcardLiteral_PreservesUnsignedBytes()
    {
        var gen=Gen.Select(Gen.Int[65,90],Gen.Int[65,90],Gen.Bool,Gen.Bool,static (a,b,alias,duplicate)=>(a,b,alias,duplicate));
        Check.Sample(gen,sample=>
        {
            var (a,b,alias,duplicate)=sample;
            var bytes=new string([(char)a,(char)b]);
            int packed=(a<<8)|b;
            var declaration=alias ? "typedef string t_dict[*]; t_dict d" : "string d[*]";
            var source="module t; "+declaration+"='{\""+bytes+"\":\"a\",79'd"+(packed+(duplicate ? 0 : 1))+":\"b\"}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool ok=result.TryGetValue(out var db,out var error);
            if (duplicate)
            {
                Assert.False(ok);
                Assert.Contains("VFE_UNSUPPORTED_MAP_PATTERN",error!.Message);
                return;
            }
            Assert.True(ok,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var args=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar)).GetFieldRef("Expr")!.GetFieldList("Operands");
            Assert.Equal(4,args.Count);
            for (int i=0;i<2;++i)
                Assert.Equal((ulong)(packed+i),Convert.ToUInt64(args[2*i].GetFieldString("VpiValue")[4..],16));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,421001).ToString(),threads:1);
    }

    /// <summary>Typed neighbors cannot supply a cursor or index type to a wildcard map.</summary>
    [Fact]
    public void WildcardMap_DistinguishesTypedNeighbors()
    {
        var gen=Gen.Select(Gen.Int[0,1023],Gen.Bool,Gen.Bool,static (n,first,bad)=>(n,first,bad));
        Check.Sample(gen,sample=>
        {
            var (n,first,bad)=sample;
            var name="slot"+n;
            var wild="rand int "+name+(bad ? "[*][*];" : "[*];");
            var typed="rand int typed[string];";
            var source="class C; "+(first ? wild+typed : typed+wild)+" endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            var accepted=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(accepted);
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE",error!.Message);
                return;
            }
            Assert.True(accepted,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var fields=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn)).GetFieldList("Variables");
            Assert.Equal(2,fields.Count);
            foreach(var field in fields)
            {
                var ts=field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
                Assert.Equal(field.Name==name ? "assoc_wildcard" : "assoc_string",ts.Name);
                Assert.Equal(field.Name==name,ts.GetFieldRef("Index_typespec")==null);
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,406001).ToString(),threads:1);
    }

    /// <summary>Keyed projection is injective over a graph and stable for repeated references.</summary>
    [Fact]
    public void ProjectedIdentifiers_DistinguishNames()
    {
        var gen=Gen.Select(Gen.Int[0,65535],Gen.Int[0,65535],static (first,second)=>(first,second));
        Check.Sample(gen,pair=>
        {
            var (first,second)=pair;
            var db=new UhdmDatabase();
            foreach (var text in new[]{"id_"+first,"id_"+second,"id_"+first})
                db.Create(UhdmObjectType.RefObj).SetString("VpiName",text);
            var data=db.ToIdentifierProtectedBytes("p"+second);
            var refs=UhdmDatabase.Load(data).GetFactory(UhdmObjectType.RefObj);
            Assert.Equal(refs[0].Name,refs[2].Name);
            Assert.Equal(first==second,refs[0].Name==refs[1].Name);
            Assert.StartsWith("PS",refs[0].Name);
            Assert.DoesNotContain("_",refs[0].Name);
            Assert.Equal(data,db.ToIdentifierProtectedBytes("p"+second));
            Assert.Equal("id_"+first,db.GetFactory(UhdmObjectType.RefObj)[0].Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,405001).ToString(),threads:1);
    }

    /// <summary>A nested foreach projection must use the declaring record and both lexical indices.</summary>
    [Fact]
    public void RecordColumns_BindOuterAndInner()
    {
        var gen=Gen.Select(Gen.Int[2,32],Gen.Bool,static (count,other)=>(count,other));
        Check.Sample(gen,pair=>
        {
            var (count,other)=pair;
            var name=other?"b":"a";
            var source="class C; typedef struct { rand int row["+count+"]; bit keep; } item_t; "+
                "rand item_t a[3],b[3]; constraint c { foreach(a[i]) foreach("+name+"[i].row[j]) "+
                name+"[i].row[j] inside {17,29}; } endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (other)
            {
                Assert.False(result.TryGetValue(out _,out var diagnostic));
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE",diagnostic!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var items=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items");
            var args=items.Single().GetFieldList("Operands");
            var projection=args[0].GetFieldList("Tf_call_args").Single().GetFieldRef("Actual_group")!;
            Assert.Equal("a.row",projection.Name);
            Assert.Equal("0:"+(count-1),projection.GetFieldList("Attributes").Where(attr=>attr.Name=="vfe.fixed_axis.1")
                .Last().GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,401001).ToString(),threads:1);
    }

    /// <summary>Resizing one sequence must not give another a specialized plan.</summary>
    [Fact]
    public void HandleMembers_BindTheirDeclaration()
    {
        var gen=Gen.Select(Gen.Int[0,64],Gen.Bool,static (count,other)=>(count,other));
        Check.Sample(gen,pair=>
        {
            var (count,other)=pair;
            var name=other?"b":"a";
            var source="class Leaf; rand int x; endclass class C; rand Leaf a[]; rand Leaf b[]; "+
                "constraint c { "+name+".size()=="+count+"; foreach(a[i]) a[i].x>=1; } endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (other)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var items=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items");
            var args=items[1].GetFieldList("Operands");
            Assert.Equal("INT:"+count,args[1].GetFieldString("VpiValue"));
            Assert.Equal("a",args[0].GetFieldList("Tf_call_args").Single().GetFieldRef("Actual_group")!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,391001).ToString(),threads:1);
    }

    /// <summary>Identical radix digits must preserve the declared signedness on disk.</summary>
    [Fact]
    public void WordPredicate_ExponentSignedness()
    {
        var gen=Gen.Select(Gen.Int[2,32],Gen.Bool,Gen.Bool,static (width,signed,upper)=>(width,signed,upper));
        Check.Sample(gen,pair=>
        {
            var (width,signed,upper)=pair;
            var digits=new string('1',width);
            var exponent=width+"'"+(signed?(upper?"S":"s"):"")+"b"+digits;
            var source="class C; rand int x; constraint c { x**"+exponent+"==0; } endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var power=SpecializedNodes(graph,UhdmObjectType.Operation).Single(op=>op.GetFieldInt("VpiOpType")==UhdmVpi.VpiPowerOp);
            var arg=power.GetFieldList("Operands")[1];
            Assert.Equal("BIN:"+digits,arg.GetFieldString("VpiValue"));
            Assert.Equal((long)width,arg.GetFieldInt("VpiSize"));
            Assert.Equal(signed,arg.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldBool("VpiSigned") ?? false);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,387001).ToString(),threads:1);
    }

    /// <summary>Every sparse key component survives serialization. Partial selections cannot alias a leaf.</summary>
    [Fact]
    public void StringAxes_RejectsMissingComponent()
    {
        var gen=Gen.Select(Gen.Int[2,8],Gen.Bool,static (rank,shorter)=>(rank,shorter));
        Check.Sample(gen,pair=>
        {
            var (rank,shorter)=pair;
            string axes=string.Concat(Enumerable.Repeat("[string]",rank));
            string indices=string.Concat(Enumerable.Range(0,shorter?rank-1:rank).Select(i=>"[\"k"+i+"\"]"));
            string source="class C; rand int m"+axes+"; function new(); m"+indices+"=1; endfunction endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (shorter)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var path=graph.GetFactory(UhdmObjectType.FuncCall).Single(c=>c.Name=="__vfe_string_path__");
            var args=path.GetFieldList("Tf_call_args");
            Assert.Equal(rank,args.Count);
            for (int i=0;i<rank;i++) Assert.Equal("STRING:k"+i,args[i].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,376001).ToString(),threads:1);
    }

    /// <summary>A specialized solve edge selects an in-range array element.</summary>
    [Fact]
    public void ElementOrder_KeepsFixedCoordinate()
    {
        var gen=Gen.Select(Gen.Int[1,32],Gen.Bool,static (length,outside)=>(length,outside));
        Check.Sample(gen,pair=>
        {
            var (length,outside)=pair;
            var sub=outside?length:length-1;
            string source="class C; rand int a["+length+"]; rand int y; constraint c { solve a["+
                sub+"] before y; } endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (outside)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var edge=graph.GetFactory(UhdmObjectType.ConstraintOrdering).Single();
            var cell=edge.GetFieldList("Solve_befores").Single();
            Assert.Equal("a",cell.GetFieldRef("Actual_group")!.Name);
            Assert.Equal("INT:"+sub,cell.GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"));
            Assert.Equal("y",edge.GetFieldList("Solve_afters").Single().GetFieldRef("Actual_group")!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,368001).ToString(),threads:1);
    }

    /// <summary>Reject crossed loop variables even under a conditional consequence.</summary>
    [Fact]
    public void GuardTree_BindsArrayIndex()
    {
        var gen=Gen.Select(Gen.Int[1,100],Gen.Bool,Gen.Bool,static (limit,wrong,wrapped)=>(limit,wrong,wrapped));
        Check.Sample(gen,pair=>
        {
            var (limit,wrong,wrapped)=pair;
            string effect="foreach(data[i]) data["+(wrong?"j":"i")+"]<8'd"+limit+";";
            string source="class C; rand bit [1:0] mode; rand bit [7:0] data[3]; constraint c { "+
                "(mode==2'd2) -> "+(wrapped?"{ "+effect+" }":effect)+" } endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (wrong)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var leaf=graph.GetFactory(UhdmObjectType.ConstrIf).Single().GetFieldList("Constraint_exprs").Single();
            Assert.Equal("each_lt",leaf.Name);
            var args=leaf.GetFieldList("Constraint_items").Single().GetFieldList("Operands");
            Assert.Equal("data",args[0].GetFieldRef("Actual_group")!.Name);
            Assert.Equal("UINT:"+limit,args[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,364001).ToString(),threads:1);
    }

    /// <summary>Only selectors in the bound foreach order have affine row semantics.</summary>
    [Fact]
    public void RowDomain_RequiresBoundSelectors()
    {
        var gen=Gen.Select(Gen.Int[1,100],Gen.Bool,Gen.Bool,static (scale,swap,fixedOuter)=>(scale,swap,fixedOuter));
        Check.Sample(gen,pair=>
        {
            var (scale,swap,fixedOuter)=pair;
            string dims=fixedOuter?"[3][$]":"[$][]";
            string select=swap?"[j][i]":"[i][j]";
            string source="class C; rand int q"+dims+"; constraint rows { foreach(q[i,j]) q"+
                select+"==i*"+scale+"+(j+2)*4; } endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (swap)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var op=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items").Single();
            var args=op.GetFieldList("Operands");
            Assert.Equal("q",args[0].GetFieldRef("Actual_group")!.Name);
            Assert.Equal("INT:2,INT:"+scale+",INT:4,INT:8",
                string.Join(",",args.Skip(1).Select(v=>v.GetFieldString("VpiValue"))));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,360001).ToString(),threads:1);
    }

    /// <summary>Union arms must resolve to the same active field regardless of declaration order.</summary>
    [Fact]
    public void PackedUnion_BindsOneTarget()
    {
        var gen=Gen.Select(Gen.Int[1,100],Gen.Bool,Gen.Bool,static (point,early,mixed)=>(point,early,mixed));
        Check.Sample(gen,pair=>
        {
            var (point,early,mixed)=pair;
            string fields="rand logic [47:0] a,b; ";
            string rule="constraint valid { a inside {2,"+point+"} || "+(mixed?"b":"a")+" inside {3,8}; } ";
            string source="class C; "+(early?rule+fields:fields+rule)+"endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (mixed)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var op=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items").Single();
            var values=op.GetFieldList("Operands");
            Assert.Equal(5,values.Count);
            Assert.Equal("a",values[0].GetFieldRef("Actual_group")!.Name);
            Assert.Equal("UINT:"+point,values[2].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,358001).ToString(),threads:1);
    }

    /// <summary>Vary direction and offset independently from the element count.</summary>
    [Fact]
    public void ReductionLimit_UsesElementCount()
    {
        var gen=Gen.Select(Gen.Int[1,32],Gen.Int[1,32],Gen.Bool,static (size,limit,up)=>(size,limit,up));
        Check.Sample(gen,pair=>
        {
            var (size,limit,up)=pair;
            string range=up?"5:"+(size+4):(size+4)+":5";
            string source="class C; rand int data["+range+"]; constraint c { data.sum() with (item) < 1000; } "+
                "endclass module t; C c; endmodule";
            var tree=SyntaxTree.FromText(source);
            var options=new ElaborationOptions { TopModule="t",ConstraintArrayLimit=limit };
            var result=UhdmElaborator.ElaborateResult([tree],options);
            if (size<=limit)
                Assert.True(result.TryGetValue(out _,out var diagnostic),diagnostic?.Message);
            else
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains($"extent {size} exceeds {limit}",error!.Message);
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,355001).ToString(),threads:1);
    }

    /// <summary>A guarded predecessor must move along the bound axis only.</summary>
    [Fact]
    public void Grid_BindsPreviousAxis()
    {
        var gen=Gen.Select(Gen.Int[2,4],Gen.Bool,Gen.Bool,static (size,column,crossed)=>(size,column,crossed));
        Check.Sample(gen,pair=>
        {
            var (size,column,crossed)=pair;
            var axis=column?"j":"i";
            var previous=column!=crossed?"[i][j-1]":"[i-1][j]";
            string source="class D; rand bit [5:0] data[2]["+size+"]; constraint shape { "+
                "foreach(data[i,j]) { if ("+axis+">0) data[i][j]>data"+previous+"; } } "+
                "endclass module t; D d; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (crossed)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var loop=graph.GetFactory(UhdmObjectType.ConstrForeach).Single();
            var edge=loop.GetFieldList("Constraint_exprs").Single();
            Assert.Same(loop.GetFieldList("VpiLoopVars")[column?1:0],
                edge.GetFieldList("Operands")[1].GetFieldRef("Actual_group"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,350001).ToString(),threads:1);
    }

    /// <summary>Mix unbounded queue and dynamic axes. Nested bounded queues remain unsupported.</summary>
    [Fact]
    public void Sequence_RetainsEachAxis()
    {
        var gen=Gen.Select(Gen.Int[0,3],Gen.Bool,static (bits,bounded)=>(bits,bounded));
        Check.Sample(gen,pair=>
        {
            var (bits,bounded)=pair;
            string source="class D; rand int cells"+((bits&1)==0?"[]":"[$]")+
                (bounded?"[$:5]":(bits&2)==0?"[]":"[$]")+"; endclass module t; D d; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bounded)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var axis=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Variables").Single();
            for (int bit=1;bit<=2;bit*=2)
            {
                Assert.Equal(UhdmObjectType.ArrayVar,axis.ObjectType);
                Assert.Equal((long)((bits&bit)==0?UhdmVpi.VpiDynamicArray:UhdmVpi.VpiQueueArray),
                    axis.GetFieldInt("VpiArrayType"));
                axis=axis.GetFieldList("Variables").Single();
            }
            Assert.Equal(UhdmObjectType.IntVar,axis.ObjectType);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,345001).ToString(),threads:1);
    }

    /// <summary>Both source orientations must survive packing, including negative pins.</summary>
    [Fact]
    public void Choice_PreservesOperands()
    {
        var gen=Gen.Select(Gen.Int[1,10000],Gen.Bool,static (n,flip)=>(n,flip));
        Check.Sample(gen,pair=>
        {
            var (n,flip)=pair;
            string source="class D; rand int x,y,z; constraint c { "+
                (flip?"x==z || z==y":"z==x || y==z")+"; } endclass module t; initial begin "+
                "automatic D d=new; if (!d.randomize() with { z == -"+n+"; }) $stop; end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var rule=graph.GetFactory(UhdmObjectType.Constraint).Single(b=>b.Name=="c");
            var arms=rule.GetFieldList("Constraint_items").Single().GetFieldList("Operands");
            Assert.Equal(flip?"xzzy":"zxyz",string.Concat(arms.SelectMany(op=>op.GetFieldList("Operands")).Select(r=>r.Name)));
            var pin=graph.GetFactory(UhdmObjectType.MethodFuncCall).Single(c=>c.Name=="randomize")
                .GetFieldRef("With")!.GetFieldList("Constraint_items").Single().GetFieldList("Operands")[1];
            Assert.Equal("INT:"+(4294967296L-n),pin.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,340001).ToString(),threads:1);
    }

    /// <summary>Direct recursion must have no following continuation.</summary>
    [Fact]
    public void Production_RejectsNonTail()
    {
        var gen=Gen.Select(Gen.Int[1,1024],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string source="module t; int k; initial randsequence(step) step: { k++; if (k=="+n+
                ") break; } step"+(bad?" finish_up":"")+"; finish_up: { k++; }; endsequence endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_RANDSEQUENCE",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            Assert.Single(graph.GetFactory(UhdmObjectType.WhileStmt));
            var target=graph.GetFactory(UhdmObjectType.Disable).Single().GetFieldRef("VpiExpr")!.GetFieldRef("Actual_group");
            Assert.Same(graph.GetFactory(UhdmObjectType.NamedBegin).Single(),target);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,336001).ToString(),threads:1);
    }

    /// <summary>Guard polarity is part of the rule, independent of the selected mass.</summary>
    [Fact]
    public void Distribution_PreservesGuardSense()
    {
        var gen=Gen.Select(Gen.Int[1,127],Gen.Bool,static (n,invert)=>(n,invert));
        Check.Sample(gen,pair=>
        {
            var (n,invert)=pair;
            string source="class D; rand bit g; rand bit [7:0] x; constraint c { "+
                (invert?"(g=='0)":"g")+" -> x dist { 7:="+n+" }; } endclass module t; D o; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var rule=graph.GetFactory(UhdmObjectType.Constraint).Single();
            var args=rule.GetFieldList("Constraint_items").Single().GetFieldList("Tf_call_args");
            Assert.Equal("INT:"+n,args[3].GetFieldString("VpiValue"));
            Assert.Equal("g",args[4].Name);
            Assert.Equal(invert?"INT:0":"INT:1",args[5].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,332001).ToString(),threads:1);
    }

    /// <summary>Two distributions of one target must hold together, so the general solver draws them.</summary>
    [Fact]
    public void Distribution_BindsEachTarget()
    {
        var gen=Gen.Select(Gen.Int[1,127],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string source="class D; rand int x,y; constraint c { x dist { 0:="+n+" }; "+
                (bad?"x":"y")+" dist { 1:=2 }; } endclass module t; D o; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var rows=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items");
            Assert.Equal("INT:"+n,rows[0].GetFieldList("Tf_call_args")[3].GetFieldString("VpiValue"));
            Assert.Equal("y",rows[1].GetFieldList("Tf_call_args")[0].GetFieldRef("Actual_group")!.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,333001).ToString(),threads:1);
    }

    /// <summary>Member qualifiers must prevent an enclosing whole-struct draw.</summary>
    [Fact]
    public void PlainStruct_RejectsMemberModes()
    {
        var gen=Gen.Select(Gen.Int[1,64],Gen.Bool,static (n,partial)=>(n,partial));
        Check.Sample(gen,pair=>
        {
            var (n,partial)=pair;
            string source="typedef struct { "+(partial?"rand ":"")+"bit ["+(n-1)+":0] data; int keep; } T; "+
                "class F; rand T row; endclass module t; F obj; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var field=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Variables").Single();
            Assert.Equal(partial?"vfe.scalar_layout.1":"vfe.struct_value.1",field.GetFieldList("Attributes").Single().Name);
            var members=field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldList("Members");
            Assert.Equal(partial,members[0].GetFieldBool("VpiRandType"));
            Assert.False(members[1].GetFieldBool("VpiRandType"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,330001).ToString(),threads:1);
    }

    /// <summary>Omitting a required actual must never select a fabricated default width.</summary>
    [Fact]
    public void RequiredClassWidth_RejectsOmission()
    {
        var gen=Gen.Select(Gen.Int[1,128],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string source="class C #(parameter int N); randc bit [N-1:0] a; endclass module t; C "+
                (bad?"":"#("+n+")")+" h; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_CLASS_ARGUMENT",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var field=graph.GetFactory(UhdmObjectType.ClassDefn).SelectMany(c=>c.GetFieldList("Variables")).Single();
            Assert.Equal(n,field.GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,325001).ToString(),threads:1);
    }

    /// <summary>Every static foreach stops one step beyond the declared index range.</summary>
    [Fact]
    public void PackedIterations_StopAfterRightBound()
    {
        var gen=Gen.Select(Gen.Int[-32,32],Gen.Int[-32,32],static (left,right)=>(left,right));
        Check.Sample(gen,pair=>
        {
            var (left,right)=pair;
            string source="module t; bit ["+left+":"+right+"] data; int visits; "+
                "initial foreach(data[i]) visits++; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var loop=graph.GetFactory(UhdmObjectType.ForStmt).Single();
            var test=loop.GetFieldRef("VpiCondition")!;
            Assert.Equal(UhdmVpi.VpiNeqOp,test.GetFieldInt("VpiOpType"));
            var end=test.GetFieldList("Operands")[1].GetFieldString("VpiValue");
            int stride=left>right ? -1 : 1;
            int count=Math.Abs(right-left)+1;
            Assert.Equal("INT:"+(left+stride*count),end);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,326001).ToString(),threads:1);
    }

    /// <summary>Reject a predecessor selected by an unrelated identifier.</summary>
    [Fact]
    public void Previous_RequiresBoundIndex()
    {
        var gen=Gen.Select(Gen.Int[1,31],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string source="class F; rand int a[5]; constraint c { foreach(a[i]) a[i]==a["+
                (bad?"j":"i")+"-"+n+"]; } endclass module t; F h; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var row=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items").Single();
            var previous=row.GetFieldList("Operands")[1];
            Assert.Equal("vfe.array.previous",previous.Name);
            Assert.Equal("INT:"+n,previous.GetFieldList("Tf_call_args")[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,323001).ToString(),threads:1);
    }

    /// <summary>Direct interface edges must be distinct even through a diamond.</summary>
    [Fact]
    public void Interfaces_RejectRepeatedParent()
    {
        var gen=Gen.Select(Gen.Int[0,31],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string name="A"+n;
            string source="interface class Root; endclass interface class "+name+" extends Root; endclass "+
                "interface class B extends Root; endclass interface class D extends "+name+","+
                (bad?name:"B")+"; endclass module t; D h; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_INVALID_INTERFACE",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var d=graph.GetFactory(UhdmObjectType.ClassDefn).Single(x=>x.Name=="D");
            Assert.Equal(3,d.GetFieldList("Class_typespecs").Count);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,324001).ToString(),threads:1);
    }

    /// <summary>A soft qualifier must not silently propagate to a hard sibling, which the general solver keeps.</summary>
    [Fact]
    public void Pins_KeepSoftValues()
    {
        var gen=Gen.Select(Gen.Int[0,31],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string source="class F; rand int unsigned v; endclass class R; rand F f; constraint d { soft f.v=="+
                n+"; "+(bad?"":"soft ")+"f.v==42; } endclass module t; R h; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var rows=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items");
            Assert.Equal("INT:"+n,rows[0].GetFieldList("Operands")[1].GetFieldString("VpiValue"));
            Assert.Equal("INT:42",rows[1].GetFieldList("Operands")[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,322001).ToString(),threads:1);
    }

    /// <summary>An unrelated live count has no specialized plan even when both fields have the same type.</summary>
    [Fact]
    public void Shift_KeepsGuardedCount()
    {
        var gen=Gen.Select(Gen.Int[0,31],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string count="size"+n;
            string source="class F; rand logic [63:0] v; int unsigned "+count+",other; constraint c { if(64>"+
                count+") v<(64'h1<<"+(bad?"other":count)+"); } endclass module t; F h; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var guard=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items").Single();
            var shift=guard.GetFieldList("Constraint_exprs").Single().GetFieldList("Operands")[1];
            Assert.Equal(count,shift.GetFieldList("Operands")[1].GetFieldRef("Actual_group")?.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,321001).ToString(),threads:1);
    }

    /// <summary>The predecessor has a specialized plan only with an index-zero exclusion.</summary>
    [Fact]
    public void Objects_PreserveLoopGuard()
    {
        var gen=Gen.Select(Gen.Int[2,16],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string source="class I; rand bit [7:0] v; endclass class P; rand I items["+n+
                "]; constraint c { foreach(items[i]) if(i!="+(bad?1:0)+") items[i].v>items[i-1].v; } endclass module t; P p; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var loop=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items").Single();
            var condition=loop.GetFieldList("Constraint_exprs").Single().GetFieldRef("Condition")!;
            Assert.Equal("INT:0",condition.GetFieldList("Operands")[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,319001).ToString(),threads:1);
    }

    /// <summary>Loop indices must be resolved locally when their names change.</summary>
    [Fact]
    public void Queue_BindOnlyTheDeclaredIndex()
    {
        var gen=Gen.Select(Gen.Int[0,31],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string name="iter"+n;
            string source="class Q; int q[$]; rand int x; constraint c { foreach (q["+name+"]) x>"+
                (bad?"other":name)+"; x<10; } endclass module t; Q p; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var loop=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items")[0];
            var index=loop.GetFieldList("Constraint_exprs").Single().GetFieldList("Operands")[1];
            Assert.Equal(name,index.GetFieldRef("Actual_group")?.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,320001).ToString(),threads:1);
    }

    /// <summary>A specialized comparison refers to the array in the uniqueness group.</summary>
    [Fact]
    public void Unique_KeepsSelectedArray()
    {
        var gen=Gen.Select(Gen.Int[0,7],Gen.Bool,static (n,other)=>(n,other));
        Check.Sample(gen,pair=>
        {
            var (n,other)=pair;
            string source="class C; rand bit [3:0] a[8],b[8]; constraint r {unique {a}; "+
                (other?"b":"a")+"["+n+"]>0;} endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (other)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var terms=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items");
            var sub=terms[1].GetFieldList("Operands")[0];
            Assert.Equal("INT:"+n,sub.GetFieldRef("VpiIndex")?.GetFieldString("VpiValue"));
            Assert.Equal("a",sub.GetFieldRef("Actual_group")?.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,318001).ToString(),threads:1);
    }

    /// <summary>Round-trip rand markers independently for adjacent unpacked members.</summary>
    [Fact]
    public void Member_PreservesRandomQualifiers()
    {
        var gen=Gen.Select(Gen.Int[1,30],Gen.Bool,static (n,first)=>(n,first));
        Check.Sample(gen,pair=>
        {
            var (n,first)=pair;
            string source="typedef struct { "+(first?"rand ":"")+"bit ["+n+":0] a; "+
                (first?"":"rand ")+"int b; } S; class C; rand S entry; endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var members=graph.GetFactory(UhdmObjectType.StructTypespec).Single().GetFieldList("Members");
            Assert.Equal(2,members.Count);
            Assert.Equal(first,members[0].GetFieldBool("VpiRandType"));
            Assert.Equal(!first,members[1].GetFieldBool("VpiRandType"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,317001).ToString(),threads:1);
    }

    /// <summary>Keep solve direction independent of field declaration order.</summary>
    [Fact]
    public void Solve_OrdersDeclarations()
    {
        var gen=Gen.Select(Gen.Int[1,7],Gen.Bool,static (n,rev)=>(n,rev));
        Check.Sample(gen,pair=>
        {
            var (n,rev)=pair;
            string source="class C; rand bit ["+n+":0] a,b; constraint r {solve "+
                (rev?"b before a":"a before b")+"; a<b;} endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var terms=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items");
            Assert.Equal(2,terms.Count);
            var operands=terms[1].GetFieldList("Operands");
            var before=terms[0].GetFieldList("Solve_befores").Single().GetFieldRef("Actual_group");
            Assert.NotNull(before);
            Assert.Same(operands[rev?1:0].GetFieldRef("Actual_group"),before);
            Assert.Equal(rev?"b":"a",before.Name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,316001).ToString(),threads:1);
    }

    /// <summary>Keep nested comparisons and signed ranges together in either source order.</summary>
    [Fact]
    public void Graph_PreservesMixedIntervals()
    {
        var gen=Gen.Select(Gen.Int[1,99],Gen.Bool,static (n,first)=>(n,first));
        Check.Sample(gen,pair=>
        {
            var (n,first)=pair;
            string interval="bound inside {[-"+n+":3]};";
            const string link="bound>child.x;";
            string source="class C; rand int x; endclass class D; rand C child; rand int bound; constraint r {"+
                (first?interval+link:link+interval)+"} endclass module t; D d; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var terms=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items");
            Assert.Equal(2,terms.Count);
            var range=terms[first?0:1].GetFieldList("Operands")[1];
            Assert.Equal("INT:-"+n,range.GetFieldRef("Left_expr")?.GetFieldString("VpiValue"));
            var path=terms[first?1:0].GetFieldList("Operands")[1];
            Assert.Equal("child.x",string.Join(".",path.GetFieldList("Path_elems").Select(x=>x.Name)));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,315001).ToString(),threads:1);
    }

    /// <summary>The exponent of a specialized power is the range declaration.</summary>
    [Fact]
    public void Power_KeepsExponentRange()
    {
        var gen=Gen.Select(Gen.Int[1,30],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string source="class C; rand int exp; rand bit [7:0] y; constraint r {y==8'(3**"+
                (bad?"y":"exp")+"); exp inside {[-"+n+":7]};} endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                AssertGeneralDraw(result);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var term=graph.GetFactory(UhdmObjectType.Constraint).Single().GetFieldList("Constraint_items").First();
            var range=term.GetFieldList("Operands")[1];
            Assert.Equal("INT:-"+n,range.GetFieldRef("Left_expr")?.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,314001).ToString(),threads:1);
    }

    /// <summary>Guards may read live state, never invoke a mutating queue operation.</summary>
    [Fact]
    public void GuardedPin_QueueReadsOnly()
    {
        var gen=Gen.Select(Gen.Int[0,99],Gen.Bool,static (n,bad)=>(n,bad));
        Check.Sample(gen,pair=>
        {
            var (n,bad)=pair;
            string q="pending"+n;
            string source="module t; int "+q+"[$]; class G; rand int x; constraint g {if ("+
                q+(bad?".pop_back()":".size()")+"==0) {x=="+n+";} } endclass G obj; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (bad)
            {
                Assert.False(result.TryGetValue(out _,out var error));
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var diagnostic),diagnostic?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var method=SpecializedNodes(graph,UhdmObjectType.MethodFuncCall).Single();
            Assert.Equal("size",method.Name);
            var decl=method.GetFieldRef("Prefix")?.GetFieldRef("Actual_group");
            Assert.Equal(q,decl?.Name);
            Assert.Equal(UhdmObjectType.ModuleInst,decl?.Parent?.ObjectType);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,313001).ToString(),threads:1);
    }

    /// <summary>Repeated local spellings in sibling processes must retain distinct identities.</summary>
    [Fact]
    public void ForkSiblings_BindLocally()
    {
        var gen=Gen.Select(Gen.Int[2,7],Gen.Int[0,9],static (count,index)=>(count,index));
        Check.Sample(gen,pair=>
        {
            var (count,index)=pair;
            string name="child"+index;
            string children=string.Concat(Enumerable.Range(0,count).Select(i=>
                $"begin process {name}; {name}=process::self(); {name}.srandom({i}); end "));
            string source="module t; initial begin fork "+children+"join end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var blocks=graph.GetFactory(UhdmObjectType.ForkStmt).Single().GetFieldList("Stmts");
            Assert.Equal(count,blocks.Count);
            var seen=new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
            foreach (var block in blocks)
            {
                var local=block.GetFieldList("Variables").Single();
                Assert.True(seen.Add(local));
                Assert.Equal(name,local.Name);
                var statements=block.GetFieldList("Stmts");
                Assert.Same(local,statements.First().GetFieldRef("Lhs")?.GetFieldRef("Actual_group"));
                Assert.Same(local,statements.Last().GetFieldRef("Prefix")?.GetFieldRef("Actual_group"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,312001).ToString(),threads:1);
    }

    /// <summary>Static activation is a per-declaration property independent of declaration order.</summary>
    [Fact]
    public void ClassModes_RoundTrip()
    {
        var gen=Gen.Select(Gen.Int[0,15],Gen.Int[1,10],static (mask,bound)=>(mask,bound));
        Check.Sample(gen,pair=>
        {
            var (mask,bound)=pair;
            string rules=string.Concat(Enumerable.Range(0,4).Select(i=>
                ((mask & (1<<i))!=0 ? "static " : "")+"constraint c"+i+" {x>"+(bound+i)+";} "));
            string source="class C; rand int x; "+rules+"endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var blocks=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="C").GetFieldList("Constraints");
            Assert.Equal(4,blocks.Count);
            for (int i=0;i<4;++i)
            {
                Assert.Equal("c"+i,blocks[i].Name);
                Assert.Equal((mask & (1<<i))!=0 ? 3 : 2,(int)blocks[i].GetFieldInt("VpiAllocScheme"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,311001).ToString(),threads:1);
    }

    /// <summary>Only a matching definition may discharge an inherited pure prototype.</summary>
    [Fact]
    public void ClassContracts_CheckImplementation()
    {
        var gen=Gen.Select(Gen.Int[0,99],Gen.Bool,static (n,wrong)=>(n,wrong));
        Check.Sample(gen,pair=>
        {
            var (n,wrong)=pair;
            string source="virtual class Base; pure constraint required"+n+"; endclass "+
                "virtual class Mid extends Base; endclass class C extends Mid; rand int x; "+
                "constraint required"+(wrong?n+1:n)+" {x==5;} endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (wrong)
            {
                Assert.False(result.TryGetValue(out _,out var diagnostic));
                Assert.Contains("VFE_MISSING_PURE_CONSTRAINT",diagnostic!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var type=graph.GetFactory(UhdmObjectType.ClassDefn).Single(c=>c.Name=="C");
            Assert.Equal("required"+n,type.GetFieldList("Constraints").Single().Name);
            Assert.DoesNotContain(type.GetFieldList("Attributes"),a=>a.Name=="vfe.pure_constraint.1");
        },iter:FuzzConfig.IterCount,seed:new PCG(1,310001).ToString(),threads:1);
    }

    /// <summary>Keep X fill constants distinguishable from explicit bit values across widths.</summary>
    [Fact]
    public void ResetValues_PreserveUnknown()
    {
        var gen=Gen.Select(Gen.Int[1,64],Gen.Bool,static (width,upper)=>(width,upper));
        Check.Sample(gen,pair=>
        {
            var (width,upper)=pair;
            string source="module t; logic ["+(width-1)+":0] data='"+(upper?"X":"x")+"; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var x=Assert.Single(graph.GetFactory(UhdmObjectType.Constant),n=>n.GetFieldString("VpiValue")=="BIN:x");
            Assert.Equal(-1,x.GetFieldInt("VpiSize"));
            var data=Assert.Single(graph.GetFactory(UhdmObjectType.LogicVar),n=>n.Name=="data");
            Assert.Equal(width,data.GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,309001).ToString(),threads:1);
    }

    /// <summary>Zero divisors and mismatched binders must never become specialized queue dimensions.</summary>
    [Fact]
    public void InheritedShapes_PreserveDivisors()
    {
        var gen=Gen.Select(Gen.Int[0,31],Gen.Bool,static (d,wrong)=>(d,wrong));
        Check.Sample(gen,pair=>
        {
            var (d,wrong)=pair;
            string source="class C; rand int n; rand int q[$]; constraint dims {q.size()==n/"+d+
                "; n inside {[0:63]};} constraint values {foreach(q[i]) q[i]=="+(wrong?"k":"i")+
                "*3;} endclass module t; C c; initial begin c=new; if(!c.randomize()) $stop; end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            if (d==0 && !wrong)
            {
                AssertGeneralDraw(result);
                return;
            }
            if (wrong)
            {
                Assert.False(result.TryGetValue(out _,out var diag));
                Assert.Contains("VFE_UNSUPPORTED_CLASS_CONSTRAINT",diag!.Message);
                return;
            }
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var selector=graph.GetFactory(UhdmObjectType.SysFuncCall).Single(n=>n.Name=="vfe.array.size_div");
            Assert.Equal("INT:"+d,selector.GetFieldList("Tf_call_args")[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,308001).ToString(),threads:1);
    }

    /// <summary>Explicit unique lists retain both order and aliases across serialization.</summary>
    [Fact]
    public void UniqueGroups_PreserveIndices()
    {
        var gen=Gen.Select(Gen.Int[0,15],Gen.Int[0,15],static (a,b)=>(a,b));
        Check.Sample(gen,pair=>
        {
            var (a,b)=pair;
            string source="class C; rand int x[16]; constraint rule {unique {x["+a+"],x["+b+"]};} endclass "+
                "module t; C c; initial begin c=new; if (!c.randomize()) $stop; end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var block=graph.GetFactory(UhdmObjectType.ClassDefn).Single().GetFieldList("Constraints").Single();
            Assert.Equal("vfe.unique_elements.1",block.GetFieldList("Attributes").Single().Name);
            var group=block.GetFieldList("Constraint_items").Single().GetFieldList("Operands");
            Assert.Equal(2,group.Count);
            Assert.EndsWith(":"+a,group[0].GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"));
            Assert.EndsWith(":"+b,group[1].GetFieldRef("VpiIndex")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,307001).ToString(),threads:1);
    }

    /// <summary>Only an argument-free call is allowed to encode the empty tuple.</summary>
    [Fact]
    public void ScopeDraws_PreserveArity()
    {
        Check.Sample(Gen.Int[0,8],count=>
        {
            var variables=Enumerable.Range(0,count).Select(i=>"v"+i).ToArray();
            var decl=variables.Length==0 ? "" : "int "+string.Join(",",variables)+"; ";
            string source="module t; int ok; "+decl+"initial ok=std::randomize("+string.Join(",",variables)+"); endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var draw=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
            Assert.Equal(count==0 ? "vfe.std.empty.1" : "vfe.std.free.1",draw.Name);
            var args=draw.GetFieldList("Tf_call_args").ToList();
            if (draw.GetFieldRef("Prefix") is { } first) args.Insert(0,first);
            Assert.Equal(variables,args.Select(a=>a.GetFieldRef("Actual_group")!.Name));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,305001).ToString(),threads:1);
    }

    /// <summary>Input aliases resolve by specialization, including widths different from the default.</summary>
    [Fact]
    public void MixedClassParameters_ForwardWidths()
    {
        var gen=Gen.Select(Gen.Int[1,32],Gen.Int[1,32],static (initial,width)=>(initial,width));
        Check.Sample(gen,sample=>
        {
            var (initial,width)=sample;
            string source="class Item #(type T=int,int W="+initial+"); rand bit [W-1:0] mask; endclass "+
                "class Link #(type U=int,int N="+initial+"); Item #(.W(N),.T(U)) nested; endclass "+
                "module t; Link #(int,"+width+") link; Item #(.W("+width+")) same; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var vars=graph.GetFactory(UhdmObjectType.ClassVar);
            UhdmNode ClassOf(UhdmNode field)=>field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
            var link=ClassOf(Assert.Single(vars,n=>n.Name=="link"));
            var specialization=ClassOf(Assert.Single(link.GetFieldList("Variables")));
            Assert.Same(specialization,ClassOf(Assert.Single(vars,n=>n.Name=="same")));
            Assert.Equal((long)width,Assert.Single(specialization.GetFieldList("Variables")).GetFieldInt("VpiSize"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,304001).ToString(),threads:1);
    }

    /// <summary>Base handle identity follows the actual type across packages and sibling specializations.</summary>
    [Fact]
    public void TypedBases_CanonicalizeHandles()
    {
        var gen=Gen.Select(Gen.Int[1,6],Gen.Int[0,80],static (count,start)=>(count,start));
        Check.Sample(gen,sample=>
        {
            var (count,start)=sample;
            var items=Enumerable.Range(start,count).Select(n=>"Item"+n).ToArray();
            string source="package p; class Base #(type T=int); T data; endclass "+
                string.Join(" ",items.Select(n=>"class "+n+"; int i; endclass class A"+n+
                    " extends Base #("+n+"); endclass class B"+n+" extends Base #(.T("+n+")); endclass"))+
                " endpackage module t; import p::*; A"+items[0]+" c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var classes=graph.GetFactory(UhdmObjectType.ClassDefn).ToDictionary(x=>x.Name);
            UhdmNode BaseOf(string key)=>classes["p::"+key].GetFieldRef("Extends")!.GetFieldRef("Class_typespec")!
                .GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn")!;
            foreach(var item in items)
            {
                var parent=BaseOf("A"+item);
                Assert.Same(parent,BaseOf("B"+item));
                var field=Assert.Single(parent.GetFieldList("Variables"));
                Assert.Same(classes["p::"+item],field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,303001).ToString(),threads:1);
    }

    /// <summary>Bound projection calls preserve the positional order of every input.</summary>
    [Fact]
    public void ConstraintMethods_PreserveArgumentOrder()
    {
        var gen=Gen.Select(Gen.Int[1,6],Gen.Int[0,40],static (count,start)=>(count,start));
        Check.Sample(gen,sample=>
        {
            var (count,start)=sample;
            var fields=Enumerable.Range(start,count).Select(i=>"arg"+i).ToArray();
            var parameters=Enumerable.Range(0,count).Select(i=>"input int p"+i);
            var actual=fields.Reverse().ToArray();
            string source="class C; rand int target,"+string.Join(",",fields)+"; function int pick("+
                string.Join(",",parameters)+"); return p"+(start%count)+"; endfunction "+
                "constraint rule { target==pick("+string.Join(",",actual)+"); } endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn));
            var constraint=Assert.Single(cls.GetFieldList("Constraints"));
            var call=Assert.Single(constraint.GetFieldList("Constraint_items")).GetFieldList("Operands")[1];
            Assert.Same(Assert.Single(cls.GetFieldList("Task_funcs")),call.GetFieldRef("Function"));
            var inputs=call.GetFieldList("Tf_call_args");
            Assert.Equal(count,inputs.Count);
            for(int i=0;i<count;i++)
                Assert.Same(Assert.Single(cls.GetFieldList("Variables"),v=>v.Name==actual[i]),inputs[i].GetFieldRef("Actual_group"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,302001).ToString(),threads:1);
    }

    /// <summary>Set endpoints and operand identity survive packing alongside a comparison.</summary>
    [Fact]
    public void ScopeSets_PreserveBoundsAndIdentity()
    {
        var gen=Gen.Select(Gen.Int[0,100],Gen.Int[1,30],static (lo,size)=>(lo,size));
        Check.Sample(gen,sample=>
        {
            var (lo,size)=sample;
            string source="module t; int x,ok; initial ok=std::randomize(x) with {x>3; x inside {2,["+
                lo+":"+(lo+size)+"]};}; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var draw=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall));
            var decl=draw.GetFieldRef("Prefix")!.GetFieldRef("Actual_group");
            Assert.Equal("x",decl?.Name);
            var terms=draw.GetFieldRef("With")!.GetFieldList("Constraint_items");
            Assert.Equal(2,terms.Count);
            foreach(var term in terms)
                Assert.Same(decl,term.GetFieldList("Operands")[0].GetFieldRef("Actual_group"));
            var range=terms[1].GetFieldList("Operands")[2];
            Assert.Equal("INT:"+lo,range.GetFieldRef("Left_expr")!.GetFieldString("VpiValue"));
            Assert.Equal("INT:"+(lo+size),range.GetFieldRef("Right_expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,301001).ToString(),threads:1);
    }

    /// <summary>All process declarations refer to one built-in class, independent of source names.</summary>
    [Fact]
    public void ProcessHandles_PreserveIdentity()
    {
        var gen=Gen.Select(Gen.Int[1,8],Gen.Int[0,200],static (count,start)=>(count,start));
        Check.Sample(gen,sample=>
        {
            var (count,start)=sample;
            var names=Enumerable.Range(start,count).Select(i=>"p"+i).ToArray();
            string source="module t; process "+string.Join(",",names)+"; initial begin "+
                string.Join(" ",names.Select(n=>n+"=process::self();"))+" end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn));
            Assert.Equal("std::process",cls.Name);
            foreach (var name in names)
            {
                var decl=Assert.Single(graph.GetFactory(UhdmObjectType.ClassVar),v=>v.Name==name);
                Assert.Same(cls,decl.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"));
            }
            Assert.Equal(count,graph.GetFactory(UhdmObjectType.SysFuncCall).Count(n=>n.Name=="vfe.process.self"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,299001).ToString(),threads:1);
    }

    /// <summary>Preserve the control bit and the exact field across packed round trips.</summary>
    [Fact]
    public void CountBits_RetainsControl()
    {
        var gen=Gen.Select(Gen.Int[1,16],Gen.Int[0,1],static (width,control)=>(width,control));
        Check.Sample(gen,sample=>
        {
            var (width,control)=sample;
            string source=$"class C; rand bit [{width-1}:0] q; constraint c {{ $countbits(q,'{control})=={width}; }} endclass module t; C obj; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn));
            var call=Assert.Single(SpecializedNodes(graph,UhdmObjectType.SysFuncCall));
            var args=call.GetFieldList("Tf_call_args");
            Assert.Equal(2,args.Count);
            Assert.Same(Assert.Single(cls.GetFieldList("Variables")),args[0].GetFieldRef("Actual_group"));
            Assert.Equal("BIN:"+control,args[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,298001).ToString(),threads:1);
    }


    /// <summary>Calls and writes must bind to the selected class even when member names collide.</summary>
    [Fact]
    public void StaticMembers_RetainOwner()
    {
        var gen=Gen.Select(Gen.Int[0,255],Gen.Int[0,1],static (n,which)=>(n,which));
        Check.Sample(gen,sample=>
        {
            var (n,which)=sample;
            string selected=$"C{n}_{which}";
            var decls=Enumerable.Range(0,2).Select(i=>
                $"class C{n}_{i}; static int value; static function int getv(); return value; endfunction endclass");
            string source="module t; "+string.Join(" ",decls)+
                $" initial begin {selected}::value={n}; if({selected}::getv()!={n}) $stop; end endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var owner=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn),x=>x.Name=="t::"+selected);
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.FuncCall));
            var use=Assert.Single(graph.GetFactory(UhdmObjectType.RefObj),x=>x.Name==selected+"::value");
            Assert.Same(Assert.Single(owner.GetFieldList("Task_funcs")),call.GetFieldRef("Function"));
            Assert.Same(Assert.Single(owner.GetFieldList("Variables")),use.GetFieldRef("Actual_group"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,297001).ToString(),threads:1);
    }

    /// <summary>Keep preference order, hard flags and scalar endpoints across packed round trips.</summary>
    [Fact]
    public void SoftPins_PreserveSourcePriority()
    {
        var gen=Gen.Select(Gen.Int[0,250],Gen.Int[0,15],static (value,mask)=>(value,mask));
        Check.Sample(gen,sample=>
        {
            var (value,mask)=sample;
            var rules=Enumerable.Range(0,4).Select(i=>
                $"constraint rule{i} {{ {((mask & (1<<i))!=0 ? "soft " : "")}x==8'd{value+i}; }}");
            string source="class C; rand bit [7:0] x; "+string.Join(" ",rules)+" endclass module t; C c; endmodule";
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var blocks=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn)).GetFieldList("Constraints");
            Assert.Equal(4,blocks.Count);
            for (int i=0;i<4;i++)
            {
                var tag=Assert.Single(blocks[i].GetFieldList("Attributes"));
                Assert.Equal((mask & (1<<i))!=0 ? "vfe.soft_intervals.4" : "vfe.hard_intervals.4",tag.Name);
                var rhs=Assert.Single(blocks[i].GetFieldList("Constraint_items")).GetFieldList("Operands")[1];
                Assert.Equal("UINT:"+(value+i),rhs.GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,295001).ToString(),threads:1);
    }

    /// <summary>Check declaration identity and exact literal width for a whole-sequence draw.</summary>
    [Fact]
    public void ScopeEach_BindsEveryOperandToTheSelectedSequence()
    {
        var gen=Gen.Select(Gen.Int[1,32],Gen.Int[0,1_000_000],Gen.Bool,
            static (width,raw,queue)=>(width,raw,queue));
        Check.Sample(gen,sample=>
        {
            var (width,raw,queue)=sample;
            uint value=(uint)((ulong)raw & ((1UL<<width)-1));
            string shape=queue ? "[$]" : "[]";
            string source=$$"""
                module t;
                  bit [{{width-1}}:0] q{{shape}};
                  initial if (!std::randomize(q) with {
                    foreach(q[k]) q[k]>={{width}}'d{{value}} && q[k]<={{width}}'d{{value}};
                  }) $stop;
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(graph.GetFactory(UhdmObjectType.MethodFuncCall),m=>m.Name=="vfe.std.randomize.1");
            var target=call.GetFieldRef("Prefix")!.GetFieldRef("Actual_group");
            Assert.Equal("q",target?.Name);
            var terms=call.GetFieldRef("With")!.GetFieldList("Constraint_items");
            Assert.Equal(2,terms.Count);
            for (int i=0;i<terms.Count;i++)
            {
                Assert.Equal(i==0 ? UhdmVpi.VpiGeOp : UhdmVpi.VpiLeOp,terms[i].GetFieldInt("VpiOpType"));
                var args=terms[i].GetFieldList("Operands");
                Assert.Same(target,Assert.Single(args[0].GetFieldList("Tf_call_args")).GetFieldRef("Actual_group"));
                Assert.Equal(width,args[1].GetFieldInt("VpiSize"));
                Assert.Equal("UINT:"+value,args[1].GetFieldString("VpiValue"));
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,294001).ToString(),threads:1);
    }

    /// <summary>Vary sparse labels and all ordering operators across packed round-trips.</summary>
    [Fact]
    public void OrderedEnum_PreservesTargetAndComparison()
    {
        var gen=Gen.Select(Gen.Int[1,253],Gen.Int[0,3],Gen.Int[0,1],
            static (value,op,target)=>(value,op,target));
        Check.Sample(gen,sample=>
        {
            var (value,index,target)=sample;
            string token=new[]{"<","<=",">",">="}[index];
            string label=target==0 ? "LOW" : "HIGH";
            string source=$$"""
                typedef enum bit [7:0] { LOW={{value}}, HIGH=255 } E;
                class C;
                  randc E x;
                  constraint legal { x {{token}} {{label}}; }
                endclass
                module t; C c; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var cls=Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn));
            var field=Assert.Single(cls.GetFieldList("Variables"));
            var labels=field.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldList("Enum_consts");
            var rule=Assert.Single(cls.GetFieldList("Constraints"));
            var op=Assert.Single(rule.GetFieldList("Constraint_items"));
            long expected=new[]{UhdmVpi.VpiLtOp,UhdmVpi.VpiLeOp,UhdmVpi.VpiGtOp,UhdmVpi.VpiGeOp}[index];
            Assert.Equal(expected,op.GetFieldInt("VpiOpType"));
            Assert.Same(labels[target],op.GetFieldList("Operands")[1].GetFieldRef("Actual_group"));
            Assert.Equal(3L,field.GetFieldInt("VpiRandType"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,292001).ToString(),threads:1);
    }

    [Fact]
    public void SizedBound_PreservesRadixAndWidth()
    {
        var gen=Gen.Select(Gen.Int[1,31],Gen.Int[0,3],Gen.Int[0,1_000_000],
            static (width,index,value)=>(width,index,value));
        Check.Sample(gen,sample=>
        {
            var (width,index,raw)=sample;
            int value=(int)((uint)raw & ((1u<<width)-1));
            int radix=new[]{2,8,10,16}[index];
            string digits=Convert.ToString(value,radix);
            if (digits.Length>1) digits=digits.Insert(1,"_");
            string bound=FormattableString.Invariant($"{width}'{"bodh"[index]}{digits}");
            string source=$$"""
                class C;
                  rand bit [{{width-1}}:0] v;
                  constraint legal { v=={{bound}}; }
                endclass
                module t; C c; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var rule=Assert.Single(graph.GetFactory(UhdmObjectType.Constraint));
            var op=Assert.Single(rule.GetFieldList("Constraint_items"));
            var rhs=op.GetFieldList("Operands")[1];
            Assert.Equal(width,rhs.GetFieldInt("VpiSize"));
            Assert.EndsWith(":"+value,rhs.GetFieldString("VpiValue"));
            Assert.False(rhs.GetFieldBool("VpiSigned"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,290001).ToString(),threads:1);
    }

    [Fact]
    public void JoinedStreams_EnumerateAllOrderPreservingShuffles()
    {
        var gen=Gen.Select(Gen.Int[1,3],Gen.Int[1,3],Gen.Bool,static (a,b,hold)=>(a,b,hold));
        Check.Sample(gen,sample=>
        {
            var (a,b,hold)=sample;
            string source=$$"""
                module t;
                  int x;
                  initial randsequence(main)
                    main: rand join ({{(hold ? "1.0" : "0.0")}}) first second;
                    first: {{string.Concat(Enumerable.Repeat("{x=1;} ",a))}};
                    second: {{string.Concat(Enumerable.Repeat("{x=2;} ",b))}};
                  endsequence
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var choices=graph.GetFactory(UhdmObjectType.CaseStmt);
            var top=Assert.Single(choices,c=>c.Parent!.Parent?.ObjectType!=UhdmObjectType.CaseItem);
            var seen=new List<string>();
            void Paths(UhdmNode choice,string prefix)
            {
                foreach (var arm in choice.GetFieldList("Case_items"))
                {
                    var weight=Assert.Single(arm.GetFieldList("VpiExprs")).GetFieldString("VpiValue");
                    if (weight.EndsWith(":0",StringComparison.Ordinal)) continue;
                    var path=prefix;
                    var items=arm.GetFieldRef("Stmt")!.GetFieldList("Stmts");
                    foreach (var item in items)
                    {
                        if (item.ObjectType==UhdmObjectType.CaseStmt) Paths(item,path);
                        else path+=item.GetFieldRef("Rhs")!.GetFieldString("VpiValue").Split(':')[1];
                    }
                    if (items.Last().ObjectType!=UhdmObjectType.CaseStmt) seen.Add(path);
                }
            }
            Paths(top,"");
            // Independent exhaustive bit masks give all placements of the first stream.
            var expected=new List<string>();
            for (int mask=0;mask<1<<(a+b);++mask)
            {
                string path=new(Enumerable.Range(0,a+b).Select(i=>(mask & (1<<i))!=0 ? '1' : '2').ToArray());
                if (path.Count(c=>c=='1')!=a) continue;
                if (!hold || !path.Contains("12") || !path.Contains("21")) expected.Add(path);
            }
            Assert.Equal(expected.Order().ToArray(),seen.Order().ToArray());
        },iter:FuzzConfig.IterCount,seed:new PCG(1,288001).ToString(),threads:1);
    }

    [Fact]
    public void WeightedFunction_IsNotFoldedPastRuntimeChoice()
    {
        var gen=Gen.Select(Gen.Int[1,999],Gen.Bool,Gen.Int[1,16],static (value,swap,weight)=>(value,swap,weight));
        Check.Sample(gen,sample=>
        {
            var (value,swap,weight)=sample;
            string chosen=FormattableString.Invariant($"{weight}: result={value};");
            string arms=swap ? chosen+" 0: ;" : "0: ; "+chosen;
            string source=$$"""
                module t;
                  function automatic int choose();
                    int result;
                    result=0;
                    randcase {{arms}} endcase
                    return result;
                  endfunction
                  initial if (choose()!={{value}}) $stop;
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            Assert.Single(graph.GetFactory(UhdmObjectType.FuncCall),n=>n.Name=="choose");
            var statement=Assert.Single(graph.GetFactory(UhdmObjectType.CaseStmt));
            var branches=statement.GetFieldList("Case_items");
            Assert.Equal(2,branches.Count);
            Assert.Equal(UhdmObjectType.NullStmt,branches[swap ? 1 : 0].GetFieldRef("Stmt")!.ObjectType);
            var branch=branches[swap ? 0 : 1];
            Assert.Equal(UhdmObjectType.Assignment,branch.GetFieldRef("Stmt")!.ObjectType);
            Assert.EndsWith(":"+weight,Assert.Single(branch.GetFieldList("VpiExprs")).GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,287001).ToString(),threads:1);
    }

    [Fact]
    public void PackageSet_ResolvesAliasAndElementMembership()
    {
        var gen=Gen.Select(Gen.Int[0,2],Gen.Bool,Gen.Int[1,255],static (kind,chain,size)=>(kind,chain,size));
        Check.Sample(gen,sample=>
        {
            var (kind,chain,size)=sample;
            string shape=kind switch {0=>"[$]",1=>"[]",_=>"["+size.ToString(System.Globalization.CultureInfo.InvariantCulture)+"]"};
            int expected=kind switch {0=>UhdmVpi.VpiQueueArray,1=>UhdmVpi.VpiDynamicArray,_=>UhdmVpi.VpiStaticArray};
            string source=$$"""
                package defs;
                  typedef int Base{{shape}};
                  typedef Base Chain;
                  class Packet; {{(chain ? "Chain" : "Base")}} values; endclass
                endpackage
                module t;
                  import defs::*;
                  Packet p;
                  int x;
                  initial if (x inside {p.values}) $stop;
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var array=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar));
            Assert.Equal(expected,array.GetFieldInt("VpiArrayType"));
            if (kind==2)
            {
                var axis=Assert.Single(array.GetFieldList("Ranges"));
                Assert.EndsWith(":"+(size-1),axis.GetFieldRef("Right_expr")!.GetFieldString("VpiValue"));
            }
            else Assert.Empty(array.GetFieldList("Ranges"));
            Assert.Single(graph.GetFactory(UhdmObjectType.Operation),op=>op.GetFieldInt("VpiOpType")==UhdmVpi.VpiInsideOp);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,286001).ToString(),threads:1);
    }

    [Fact]
    public void StringStorage_AndImplicitCallsSurvivePacking()
    {
        var gen=Gen.Select(Gen.Bool,Gen.Bool,Gen.Int[0,999],static (alias,explicitCall,id)=>(alias,explicitCall,id));
        Check.Sample(gen,sample=>
        {
            var (alias,explicitCall,id)=sample;
            string name="run_"+id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string type=alias ? "State" : "string";
            string source=$$"""
                typedef string State;
                class C;
                  function void {{name}}(); endfunction
                  function void test();
                    automatic {{type}} snap;
                    int counter;
                    {{name}}{{(explicitCall ? "()" : "")}};
                  endfunction
                endclass
                module t; {{type}} storage; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var strings=graph.GetFactory(UhdmObjectType.StringVar);
            foreach (string key in new[]{"snap","storage"})
            {
                var text=Assert.Single(strings,x=>x.Name==key);
                Assert.Equal(UhdmObjectType.StringTypespec,
                    text.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.ObjectType);
            }
            Assert.DoesNotContain(strings,x=>x.Name=="counter");
            Assert.Single(graph.GetFactory(UhdmObjectType.TaskCall),x=>x.Name==name);
        },iter:FuzzConfig.IterCount,seed:new PCG(1,285001).ToString(),threads:1);
    }

    [Fact]
    public void ClassAlias_RetainsExtentAndCanonicalElement()
    {
        var gen=Gen.Select(Gen.Int[1,1024],Gen.Bool,Gen.Bool,static (size,chain,bad)=>(size,chain,bad));
        Check.Sample(gen,sample=>
        {
            var (size,chain,bad)=sample;
            string extent=bad ? "UNBOUND" : size.ToString(System.Globalization.CultureInfo.InvariantCulture);
            string source=$$"""
                class Cell; int x; endclass
                typedef Cell Slots[{{extent}}];
                typedef Slots Again;
                module t; {{(chain ? "Again" : "Slots")}} items; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool valid=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(valid);
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE",error!.Message);
                return;
            }
            Assert.True(valid,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var map=Assert.Single(graph.GetFactory(UhdmObjectType.ArrayVar));
            var item=Assert.Single(map.GetFieldList("Variables"));
            Assert.Same(Assert.Single(graph.GetFactory(UhdmObjectType.ClassDefn)),
                item.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!.GetFieldRef("Class_defn"));
            var axis=Assert.Single(map.GetFieldList("Ranges"));
            Assert.EndsWith(":0",axis.GetFieldRef("Left_expr")!.GetFieldString("VpiValue"));
            Assert.EndsWith(":"+(size-1),axis.GetFieldRef("Right_expr")!.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,284001).ToString(),threads:1);
    }

    [Fact]
    public void ProjectedFold_PreservesOperationOrderAndIteratorBinding()
    {
        string[] methods=["sum","product","and","or","xor"];
        var gen=Gen.Select(Gen.Int[0,4],Gen.Int[1,500],Gen.Bool,Gen.Bool,
            static (method,limit,flip,bad)=>(method,limit,flip,bad));
        Check.Sample(gen,sample=>
        {
            var (method,limit,flip,bad)=sample;
            string index=bad ? "wrong.index" : "item.index";
            string projection=flip ? $"item - {index}" : $"{index} - item";
            string source=$$"""
                class C;
                  rand int data[5];
                  constraint test_c { data.{{methods[method]}}() with ({{projection}}) >= -{{limit}}; }
                endclass
                module t; C v; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool valid=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(valid);
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_METHOD",error!.Message);
                return;
            }
            Assert.True(valid,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var call=Assert.Single(SpecializedNodes(graph,UhdmObjectType.SysFuncCall));
            Assert.Equal("vfe.array.index."+methods[method],call.Name);
            var expr=call.GetFieldList("Tf_call_args")[1];
            Assert.Equal((long)UhdmVpi.VpiSubOp,expr.GetFieldInt("VpiOpType"));
            Assert.Equal(index,expr.GetFieldList("Operands")[flip ? 1 : 0].Name);
            Assert.Equal("item",expr.GetFieldList("Operands")[flip ? 0 : 1].Name);
            var rhs=call.Parent!.GetFieldList("Operands")[1];
            Assert.Equal((long)UhdmVpi.VpiSubOp,rhs.GetFieldInt("VpiOpType"));
            Assert.Equal("INT:"+limit,rhs.GetFieldList("Operands")[1].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,283001).ToString(),threads:1);
    }

    [Fact]
    public void MapEntry_DetectsDuplicateConvertedKeys()
    {
        // Numerically distinct decimal keys can name the same stored key.
        var gen=Gen.Select(Gen.Int[1,15],Gen.Int[0,32767],Gen.Bool,static (bits,start,alias)=>(bits,start,alias));
        Check.Sample(gen,sample=>
        {
            var (bits,start,alias)=sample;
            int next=start+(1<<bits)+(alias ? 0 : 1);
            string source=$$"""
                class C;
                  rand int data[bit [{{bits-1}}:0]];
                  function new(); data='{ {{start}}:3, {{next}}:5 }; endfunction
                endclass
                module t; C v; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            bool valid=result.TryGetValue(out var db,out var error);
            if (alias)
            {
                Assert.False(valid);
                Assert.Contains("VFE_UNSUPPORTED_MAP_PATTERN",error!.Message);
                return;
            }
            Assert.True(valid,error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var operands=graph.GetFactory(UhdmObjectType.Operation)
                .Single(n=>n.GetFieldInt("VpiOpType")==UhdmVpi.VpiAssignmentPatternOp).GetFieldList("Operands");
            Assert.Equal(4,operands.Count);
            Assert.NotEqual(operands[0].GetFieldString("VpiValue"),operands[2].GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,282001).ToString(),threads:1);
    }

    [Fact]
    public void WideMapKey_RoundTripsBothAxesAgainstBigInteger()
    {
        // The independent oracle computes the numeric tuple, without
        // using the elaborator's limb operations or hex formatting.
        var gen=Gen.Select(Gen.Int[2,96],Gen.Int[65,160],Gen.Int[0,127],
            static (outer,inner,low)=>(outer,inner,low));
        Check.Sample(gen,sample=>
        {
            var (outer,inner,low)=sample;
            var high=System.Numerics.BigInteger.One << (outer-1);
            var suffix=(System.Numerics.BigInteger.One << (inner-1)) + low;
            string source=$$"""
                class C;
                  rand bit [7:0] grid[bit [{{outer-1}}:0]][bit [{{inner-1}}:0]];
                  constraint c { grid[{{outer}}'h{{high:X}}][{{inner}}'h{{suffix:X}}]==8'hff; }
                  function void init(); grid[{{outer}}'h{{high:X}}][{{inner}}'h{{suffix:X}}]=0; endfunction
                endclass
                module t; C v; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],new ElaborationOptions {TopModule="t"});
            Assert.True(result.TryGetValue(out var db,out var error),error?.Message);
            var graph=UhdmDatabase.Load(db!.ToPackedBytes());
            var index=Assert.Single(SpecializedNodes(graph,UhdmObjectType.BitSelect)).GetFieldRef("VpiIndex")!;
            var pin=graph.GetFactory(UhdmObjectType.SysFuncCall).Single(x=>x.Name=="vfe.array.map_pin");
            foreach (var key in new[]{index,pin.GetFieldList("Tf_call_args")[1]})
            {
                Assert.Equal((long)(outer+inner),key.GetFieldInt("VpiSize"));
                string hex=key.GetFieldString("VpiValue");
                Assert.StartsWith("HEX:",hex);
                var value=System.Numerics.BigInteger.Parse("0"+hex[4..],
                    System.Globalization.NumberStyles.HexNumber,System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal((high << inner)+suffix,value);
            }
        },iter:FuzzConfig.IterCount,seed:new PCG(1,281001).ToString(),threads:1);
    }

    [Fact]
    public void AssociativeKey_DistinguishesSignedKeyFromElementAndUnknownBounds()
    {
        var gen=Gen.Select(Gen.Int[2,63],Gen.Int[1,31],Gen.Bool,Gen.Bool,
            static (bits,element,signed,bad)=>(bits,element,signed,bad));
        Check.Sample(gen,sample=>
        {
            var (bits,element,signed,bad)=sample;
            string sign=signed ? "signed" : "unsigned";
            string high=bad ? "missing" : (bits-1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string source=$$"""
                class C; bit [{{element-1}}:0] table_data[bit {{sign}} [{{high}}:0]]; endclass
                module t; C caller; endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],
                new ElaborationOptions {TopModule="t"});
            bool valid=result.TryGetValue(out var db,out var error);
            if (bad)
            {
                Assert.False(valid);
                Assert.Contains("VFE_UNSUPPORTED_ARRAY_SHAPE",error!.Message);
                return;
            }
            Assert.True(valid,error?.Message);
            var packed=UhdmDatabase.Load(db!.ToPackedBytes());
            var map=Assert.Single(packed.GetFactory(UhdmObjectType.ArrayVar));
            Assert.Equal((long)UhdmVpi.VpiAssocArray,map.GetFieldInt("VpiArrayType"));
            var ts=map.GetFieldRef("Typespec")!.GetFieldRef("Actual_typespec")!;
            var key=ts.GetFieldRef("Index_typespec")!.GetFieldRef("Actual_typespec")!;
            Assert.Equal(signed,key.GetFieldBool("VpiSigned"));
            Assert.Equal((long)element,Assert.Single(map.GetFieldList("Variables")).GetFieldInt("VpiSize"));
            var left=Assert.Single(key.GetFieldList("Ranges")).GetFieldRef("Left_expr")!;
            Assert.EndsWith(":"+(bits-1),left.GetFieldString("VpiValue"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,280001).ToString(),threads:1);
    }

    [Fact]
    public void FilteredOrder_RetainsDeclarationIdentityAndRejectsMalformedFilters()
    {
        var gen = Gen.Select(Gen.Int[1, 500], Gen.Int[0, 3], Gen.Bool,
            static (key, mode, swap) => (key, mode, swap));
        Check.Sample(gen, sample =>
        {
            var (key, mode, swap) = sample;
            string x = $"x{key}", y = $"y{key}", limit = $"lim{key}";
            string filter = mode switch
            {
                0 => $"{x},{x}",
                1 => $"{x},{y}",
                2 => $"{y},{x}",
                _ => $"{x},{y},{limit}"
            };
            string bound = swap ? "local::" + limit : limit;
            string source = $$"""
                class P; rand int {{x}},{{y}}; int {{limit}}; endclass
                module t;
                  function automatic int run(P p,int {{limit}});
                    return p.randomize() with ({{filter}}) { {{x}}>{{bound}}; {{x}}<{{y}}; };
                  endfunction
                endmodule
                """;
            var result=UhdmElaborator.ElaborateResult([SyntaxTree.FromText(source)],
                new ElaborationOptions { TopModule="t" });
            bool valid=result.TryGetValue(out var db,out var error);
            if (mode==0)
            {
                Assert.False(valid);
                Assert.Contains("VFE_UNSUPPORTED_INLINE_CONSTRAINT",error!.Message);
                return;
            }
            Assert.True(valid,error?.Message);
            var packed=UhdmDatabase.Load(db!.ToPackedBytes());
            var items=Assert.Single(packed.GetFactory(UhdmObjectType.MethodFuncCall))
                .GetFieldRef("With")!.GetFieldList("Constraint_items");
            Assert.Equal(2,items.Count);
            var rhs=items[0].GetFieldList("Operands")[1];
            Assert.Equal(limit,rhs.Name);
            // Only a listed, unqualified name resolves inside P.
            Assert.Equal(swap || mode!=3,rhs.GetFieldRef("Actual_group")?.ObjectType==UhdmObjectType.IoDecl);
            Assert.Null(items[1].GetFieldList("Operands")[1].GetFieldRef("Actual_group"));
        },iter:FuzzConfig.IterCount,seed:new PCG(1,266005).ToString(),threads:1);
    }

    [Fact]
    public void ForceReleaseAndMinTypMax_LoweringAndHonestRejections()
    {
        var gen = Gen.Select(Gen.Int[1, 100], Gen.Int[101, 200], Gen.Int[201, 300], Gen.Int[0, 5],
            static (lo, typ, hi, mode) => (lo, typ, hi, mode));
        Check.Sample(gen, sample =>
        {
            var (lo, typ, hi, mode) = sample;
            string unsupportedStmt = (mode % 3) switch
            {
                0 => "assign x[3:0] = y;",
                1 => "deassign x[0];",
                _ => "force x;",
            };
            string expectedErr = (mode % 3) switch
            {
                0 or 1 => "VFE_UNSUPPORTED_PROCEDURAL_ASSIGN",
                _ => "VFE_MALFORMED_FORCE",
            };
            string okSrc = $$"""
                module t;
                  parameter int P = ({{lo}}:{{typ}}:{{hi}});
                  localparam logic [15:0] B = (16'd{{lo}}:16'd{{typ}}:16'd{{hi}});
                  logic [15:0] x, y, z;
                  initial begin
                    force x = ({{lo}}:y + 16'd{{typ}}:{{hi}});
                    force z[3:0] = 4'ha;
                    release z[3:0];
                    release x;
                  end
                endmodule
                """;
            var okRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(okSrc)],
                new ElaborationOptions { TopModule = "t" });
            Assert.True(okRes.TryGetValue(out var okDb, out var okErr), okErr?.Message);
            var packed = UhdmDatabase.Load(okDb!.ToPackedBytes());
            var param = Assert.Single(packed.GetFactory(UhdmObjectType.Parameter), p => p.Name == "P");
            Assert.Equal($"INT:{typ}", param.GetFieldString("VpiValue"));
            var bParam = Assert.Single(packed.GetFactory(UhdmObjectType.Parameter), p => p.Name == "B");
            Assert.Equal($"HEX:{typ:x}", bParam.GetFieldString("VpiValue"));
            var forces = packed.GetFactory(UhdmObjectType.Force).ToArray();
            var releases = packed.GetFactory(UhdmObjectType.Release).ToArray();
            Assert.Equal(2, forces.Length);
            Assert.Equal(2, releases.Length);
            Assert.All(forces, f =>
            {
                Assert.NotNull(f.GetFieldRef("Lhs"));
                Assert.NotNull(f.GetFieldRef("Rhs"));
            });
            Assert.Equal(UhdmObjectType.Operation, forces[0].GetFieldRef("Rhs")!.ObjectType);
            Assert.All(releases, rel => Assert.NotNull(rel.GetFieldRef("Lhs")));

            string badSrc = $"module t; event ev1, ev2; logic x, y; initial begin {unsupportedStmt} end endmodule";
            var badRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badSrc)],
                new ElaborationOptions { TopModule = "t" });
            Assert.False(badRes.TryGetValue(out _, out var err));
            Assert.Contains(expectedErr, err!.Message);
        }, iter: FuzzConfig.IterCount, seed: new PCG(1, 574001).ToString(), threads: 1);
    }

    [Fact]
    public void NamedBlockForkDisableAndConstRecursionRoundTrip()
    {
        var gen =
            from n in Gen.Int[0, 22]
            from step in Gen.Int[1, 7]
            from initVal in Gen.Int[1, 25]
            from useLabelPrefix in Gen.Bool
            from useEndLabel in Gen.Bool
            from dottedDisable in Gen.Bool
            from missingIdx in Gen.Int[0, 999]
            select (n, step, initVal, useLabelPrefix, useEndLabel, dottedDisable, missingIdx);

        gen.Sample(t =>
        {
            var (n, step, initVal, useLabelPrefix, useEndLabel, dottedDisable, missingIdx) = t;
            string blkHeader = useLabelPrefix ? "blk_a : begin" : "begin : blk_a";
            string blkFooter = useEndLabel ? "end : blk_a" : "end";
            string forkHeader = useLabelPrefix ? "fork_a : fork" : "fork : fork_a";
            string forkFooter = useEndLabel ? "join : fork_a" : "join";
            string disableTarget = dottedDisable ? "t.blk_a" : "blk_a";

            string okSrc = $$"""
                module t;
                  function automatic int rec_sum;
                    input int k;
                    static int st_cnt = 10;
                    automatic int loc;
                    if (k <= 0) begin
                      st_cnt = 0;
                      rec_sum = 0;
                    end else begin
                      st_cnt = st_cnt + 1;
                      loc = loc + {{step}};
                      rec_sum = k + rec_sum(k - 1) + loc;
                    end
                  endfunction
                  function int loop_reinit();
                    int out_v = 0;
                    for (int i = 0; i < 3; i++) begin
                      automatic int zeroed;
                      automatic int preset = {{initVal}};
                      zeroed = zeroed + 1;
                      preset = preset + 2;
                      out_v = zeroed + preset;
                    end
                    return out_v;
                  endfunction
                  localparam int R = rec_sum({{n}});
                  localparam int L = loop_reinit();
                  int sink;
                  initial begin
                    {{blkHeader}}
                      automatic int v = {{initVal}};
                      if (v > 0) disable {{disableTarget}};
                      sink = 999;
                    {{blkFooter}}
                    {{forkHeader}}
                      automatic int qa[$] = '{ {{initVal}} };
                      static int qs[$] = '{ {{step}} };
                      begin
                        sink = qa.size() + qs.size() + blk_a.v;
                      end
                    {{forkFooter}}
                  end
                endmodule
                """;
            var okTree = SyntaxTree.FromText(okSrc);
            Assert.Equal(0, okTree.Diagnostics.Count);
            var okRes = UhdmElaborator.ElaborateResult([okTree], new ElaborationOptions { TopModule = "t" });
            Assert.True(okRes.TryGetValue(out var okDb, out var okErr), okErr?.Message);
            var packed = UhdmDatabase.Load(okDb!.ToPackedBytes());

            int expectedR = n * (n + 1) / 2 + n * step;
            int expectedL = 1 + (initVal + 2);
            var rParam = Assert.Single(packed.GetFactory(UhdmObjectType.Parameter), p => p.Name == "R");
            Assert.Equal($"INT:{expectedR}", rParam.GetFieldString("VpiValue"));
            var lParam = Assert.Single(packed.GetFactory(UhdmObjectType.Parameter), p => p.Name == "L");
            Assert.Equal($"INT:{expectedL}", lParam.GetFieldString("VpiValue"));

            var nFork = Assert.Single(packed.GetFactory(UhdmObjectType.NamedFork), f => f.Name == "fork_a");
            Assert.Single(nFork.GetFieldList("Stmts"));
            var qa = Assert.Single(nFork.GetFieldList("Variables"), v => v.Name == "qa");
            var qs = Assert.Single(nFork.GetFieldList("Variables"), v => v.Name == "qs");
            Assert.NotNull(qa.GetFieldRef("Expr"));
            Assert.NotNull(qs.GetFieldRef("Expr"));
            Assert.Contains(qs.GetFieldList("Attributes"), a => a.Name == "vfe.static_local.1");
            Assert.Single(packed.GetFactory(UhdmObjectType.Disable));

            string badSrc = $"module t; initial begin disable nope_{missingIdx}; end endmodule";
            var badRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badSrc)],
                new ElaborationOptions { TopModule = "t" });
            Assert.False(badRes.TryGetValue(out _, out var badErr));
            Assert.Contains("VFE_UNRESOLVED_DISABLE", badErr!.Message);
        }, iter: FuzzConfig.IterCount, seed: new PCG(1, 575001).ToString(), threads: 1);
    }

    [Fact]
    public void PriorityBNamedDefaultAliasAndUnboundedRoundTrip()
    {
        var gen = Gen.Select(
            Gen.Int[-16, 16],
            Gen.Int[-16, 16],
            Gen.Int[0, 3],
            Gen.Int[2, 4],
            static (a, b, mode, chainLen) => (a, b, mode, chainLen));
        Check.Sample(gen, sample =>
        {
            var (a, b, mode, chainLen) = sample;
            string callExpr = mode switch
            {
                0 => $"calc(.x({a}), .y({b}))",
                1 => $"calc(.y({b}), .x({a}))",
                2 => $"calc(.y({b}))",
                _ => $"calc(, {b})",
            };
            int effA = mode <= 1 ? a : 5;
            int expectedCall = effA * 100 + b;
            string netDecls = string.Join(", ", Enumerable.Range(0, chainLen).Select(i => $"w{i}"));
            string aliasChain = string.Join(" = ", Enumerable.Range(0, chainLen).Select(i => $"w{i}"));
            int badPos = (Math.Abs(a) % 3);
            string badCall = badPos switch
            {
                0 => "req(.y(1))",
                1 => "req(.x(1), .x(2))",
                _ => "req(.badname(1))",
            };
            string okSrc = $$"""
                int u_val = {{a}};
                module t;
                  wire [7:0] {{netDecls}};
                  alias {{aliasChain}};
                  supply1 [3:0] s1;
                  parameter int U = $;
                  localparam int CF = {{callExpr}};
                  localparam int FSUM = cf_for();
                  localparam logic U_FLAG = $isunbounded(U);
                  function automatic int calc(int x = 5, int y = 1);
                    return x * 100 + y;
                  endfunction
                  function automatic int cf_for();
                    int sum = 0;
                    for (int p = 1, q = 2; p <= 2; p++, q += 2) sum += p + q;
                    return sum;
                  endfunction
                  int rt;
                  logic ok;
                  initial begin
                    rt = {{callExpr}} + u_val;
                    ok = (rt inside {[{{a}} : $]});
                  end
                endmodule
                """;
            var okTree = SyntaxTree.FromText(okSrc);
            Assert.Equal(0, okTree.Diagnostics.Count);
            var okRes = UhdmElaborator.ElaborateResult([okTree], new ElaborationOptions { TopModule = "t" });
            Assert.True(okRes.TryGetValue(out var okDb, out var okErr), okErr?.Message);
            var packed = UhdmDatabase.Load(okDb!.ToPackedBytes());
            Assert.Equal($"INT:{expectedCall}",
                Assert.Single(packed.GetFactory(UhdmObjectType.Parameter), p => p.Name == "CF").GetFieldString("VpiValue"));
            Assert.Equal("INT:9",
                Assert.Single(packed.GetFactory(UhdmObjectType.Parameter), p => p.Name == "FSUM").GetFieldString("VpiValue"));
            Assert.Equal("HEX:1",
                Assert.Single(packed.GetFactory(UhdmObjectType.Parameter), p => p.Name == "U_FLAG").GetFieldString("VpiValue"));
            Assert.Equal(chainLen - 1,
                packed.GetFactory(UhdmObjectType.ContAssign).Count(c => c.GetFieldString("VpiValue") == "alias"));

            string badSrc = $"module t; function int req(int x, int y = 1); return x + y; endfunction int r; initial r = {badCall}; endmodule";
            var badRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(badSrc)], new ElaborationOptions { TopModule = "t" });
            Assert.False(badRes.TryGetValue(out _, out var badErr));
            Assert.Contains("VFE_INVALID_CALL_ARGUMENT", badErr!.Message);
        }, iter: FuzzConfig.IterCount, seed: new PCG(1, 576001).ToString(), threads: 1);
    }

    [Fact]
    public void ForwardNamedDisableAndAutoForRoundTrip()
    {
        var gen = Gen.Select(
            Gen.Int[1, 12],
            Gen.Bool,
            Gen.Bool,
            static (limit, crossProc, useLabel) => (limit, crossProc, useLabel));
        Check.Sample(gen, sample =>
        {
            var (limit, crossProc, useLabel) = sample;
            string loopHdr = $"for (int idx = 0; idx < {limit}; idx++)";
            string targetBlock = useLabel ? "fwd_lbl : begin x = x + 1; end" : "begin : fwd_lbl x = x + 1; end";
            string callerBody = crossProc
                ? $"initial begin disable fwd_lbl; {loopHdr} x = x + idx; end\n  initial {targetBlock}"
                : $"initial begin : outer fork begin disable fwd_lbl; end {targetBlock} join_none {loopHdr} x = x + idx; end";
            string src = $"module t;\n  int x;\n  {callerBody}\nendmodule\n";
            var tree = SyntaxTree.FromText(src);
            Assert.Equal(0, tree.Diagnostics.Count);
            var res = UhdmElaborator.ElaborateResult([tree], new ElaborationOptions { TopModule = "t" });
            Assert.True(res.TryGetValue(out var db, out var err), err?.Message);
            var packed = UhdmDatabase.Load(db!.ToPackedBytes());
            var fwd = Assert.Single(packed.GetFactory(UhdmObjectType.NamedBegin), b => b.Name == "fwd_lbl");
            var dis = Assert.Single(packed.GetFactory(UhdmObjectType.Disable));
            Assert.Same(fwd, dis.GetFieldRef("VpiExpr")?.GetFieldRef("Actual_group"));
            var iv = Assert.Single(packed.GetFactory(UhdmObjectType.ForStmt).SelectMany(f => f.GetFieldList("Variables")), v => v.Name == "idx");
            Assert.True(iv.GetFieldBool("VpiAutomatic"));

            // Negative: skipping a named procedural ancestor stays unresolved.
            string bad = """
                module t;
                  initial begin : wrap
                    for (int n = 0; n < 2; n++) begin : inner
                      disable t.inner;
                    end
                  end
                endmodule
                """;
            var badRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)], new ElaborationOptions { TopModule = "t" });
            Assert.False(badRes.TryGetValue(out _, out var badErr));
            Assert.Contains("VFE_UNRESOLVED_DISABLE", badErr!.Message);
        }, iter: FuzzConfig.IterCount, seed: new PCG(1, 577001).ToString(), threads: 1);
    }

    [Fact]
    public void EventIffUnique0AndStreamRLRoundTrip()
    {
        var gen = Gen.Select(
            Gen.Int[2, 8],
            Gen.Int[2, 8],
            Gen.Int[1, 6],
            Gen.Int[0, 2],
            static (w0, w1, slice, qk) => (w0, w1, slice, qk));
        Check.Sample(gen, sample =>
        {
            var (w0, w1, slice, qk) = sample;
            string qual = qk == 0 ? "unique" : qk == 1 ? "unique0" : "priority";
            int total = w0 + w1;
            string sv = $$$"""
                module t(input logic clk, input logic en, input logic [{{{w0 - 1}}}:0] a, input logic [{{{w1 - 1}}}:0] b);
                  logic [{{{total - 1}}}:0] y;
                  logic [1:0] hit;
                  always @(posedge clk iff en) begin
                    {{{qual}}} if (en) hit <= 2'd1;
                  end
                  always @(a iff en) begin
                    y <= {<<{{{slice}}}{a, b}};
                  end
                endmodule
                """;
            var res = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(sv)], new ElaborationOptions { TopModule = "t" });
            Assert.True(res.TryGetValue(out var db, out var err), err?.Message);
            var packed = UhdmDatabase.Load(db!.ToPackedBytes());

            // Check event iff preservation
            var ecs = packed.GetFactory(UhdmObjectType.EventControl).ToArray();
            Assert.Equal(2, ecs.Length);
            var posOp = Assert.Single(packed.GetFactory(UhdmObjectType.Operation),
                o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiPosedgeOp);
            Assert.Equal(2, posOp.GetFieldList("Operands").Count);
            var iffOp = Assert.Single(packed.GetFactory(UhdmObjectType.Operation),
                o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiIffOp);
            Assert.Equal(2, iffOp.GetFieldList("Operands").Count);

            // Check unique/unique0/priority attribute tagging
            var ifStmt = Assert.Single(packed.GetFactory(UhdmObjectType.IfStmt));
            Assert.Equal(qk == 2 ? UhdmVpi.VpiPriorityQualifier : UhdmVpi.VpiUniqueQualifier,
                ifStmt.GetFieldInt("VpiQualifier"));
            bool hasUnique0 = ifStmt.GetFieldList("Attributes")
                .Any(at => at.Name == "vfe.unique0.1");
            Assert.Equal(qk == 1, hasUnique0);

            // Check reverse streaming lowers to VpiStreamRLOp whenever total > slice
            if (total > slice)
            {
                var rl = Assert.Single(packed.GetFactory(UhdmObjectType.Operation),
                    o => o.GetFieldInt("VpiOpType") == UhdmVpi.VpiStreamRLOp);
                Assert.Equal(slice, rl.GetFieldInt("VpiSize"));
                Assert.Equal(2, rl.GetFieldList("Operands").Count);
            }

            // Negative: zero slice size on multi-item reverse stream must fail with VFE_STREAM_SLICE
            string bad = $$$"""
                module t(input logic [{{{w0 - 1}}}:0] a, input logic [{{{w1 - 1}}}:0] b);
                  logic [{{{total - 1}}}:0] y;
                  always @* y = {<<0{a, b}};
                endmodule
                """;
            var badRes = UhdmElaborator.ElaborateResult([SyntaxTree.FromText(bad)], new ElaborationOptions { TopModule = "t" });
            Assert.False(badRes.TryGetValue(out _, out var badErr));
            Assert.Contains("VFE_STREAM_SLICE", badErr!.Message);
        }, iter: FuzzConfig.IterCount, seed: new PCG(1, 578001).ToString(), threads: 1);
    }
}


