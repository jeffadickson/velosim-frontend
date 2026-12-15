using CsCheck;
using Vfe.Syntax;
using Vfe.Uhdm;

namespace Vfe.FuzzTests;

/// <summary>Exercise the serialized constraint contract through real source input.</summary>
public sealed class ClassConstraintTests
{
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
}
