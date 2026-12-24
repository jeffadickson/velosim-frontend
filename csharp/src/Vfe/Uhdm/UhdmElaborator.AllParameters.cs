using System.Globalization;
using Vfe.Parsing;
using Vfe.Text;
using Vfe.Syntax;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Text and array parameters are folded into their uses and normally leave no declaration in the graph. A VPI
        // application can still ask for them by name (ElaborationOptions.DeclareAllParameters).
        private void DeclareRemainingParameters(ScopeContext scope, UhdmNode owner, IEnumerable<MemberSyntax> members,
            ParameterPortListSyntax? header, SourceManager sm)
        {
            if (!options.DeclareAllParameters) return;
            if (header is not null)
                foreach (var item in header.Declarations.Nodes)
                    if (item is ParameterDeclarationSyntax pd) Declare(pd);
            foreach (var member in members)
                if (member is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax pd }) Declare(pd);

            void Declare(ParameterDeclarationSyntax pd)
            {
                foreach (var decl in pd.Declarators.Nodes)
                    if (!owner.GetFieldList("Parameters").Any(p => p.Name == decl.Name.ValueText))
                        DeclareParameter(scope, owner, pd, decl, sm);
            }
        }

        private void DeclareParameter(ScopeContext scope, UhdmNode owner, ParameterDeclarationSyntax pd, DeclaratorSyntax decl, SourceManager sm)
        {
            string name = decl.Name.ValueText;
            bool local = pd.Keyword.Kind == TokenKind.LocalParamKeyword;
            // The helpers below also bind the name for later lookups. That already happened in the real scope.
            var unused = new ScopeContext { Parent = scope, ScopeNode = owner, HierPath = scope.HierPath };
            if (scope.ConstArrays.TryGetValue(name, out var array))
            {
                if (array.Dims.Length != 1) return;
                var type = ResolveDataType(pd.Type, scope, owner, sm);
                Emit(ArrayType(type, array.Dims[0].Left, array.Dims[0].Right), Pattern(array.Elems.Select(e => MakeBitsConst(e))));
            }
            else if (pd.Type.Kind == SyntaxKind.StringType && decl.Dimensions.Items.Length == 1)
            {
                if (EvalDimRange(decl.Dimensions.Items[0], scope) is not (long left, long right) ||
                    TextElements(decl.Initializer?.Expr, Math.Abs(left - right) + 1) is not { } texts) return;
                Emit(ArrayType(ResolveDataType(pd.Type, scope, owner, sm), left, right), Pattern(texts.Select(TextConstant)));
            }
            else if (scope.StringParams.TryGetValue(name, out var text) || scope.FormatParams.TryGetValue(name, out text))
            {
                if (pd.Type is ImplicitTypeSyntax)
                {
                    var bits = StringToConstBits(text);
                    EmitParameter(unused, owner, pd.Type, decl, name, bits.ToI64(), local, false, sm, bits);
                }
                else Emit(ResolveDataType(pd.Type, scope, owner, sm).Typespec, TextConstant(text));
            }
            else if (scope.RealParams.TryGetValue(name, out double real))
                EmitRealParameter(unused, owner, pd.Type, decl, name, real, local, false, sm);
            else if (scope.WideParams.TryGetValue(name, out var wide))
                EmitParameter(unused, owner, pd.Type, decl, name, wide.ToI64(), local, false, sm, wide);

            UhdmNode TextConstant(string value)
            {
                var c = db.Create(UhdmObjectType.Constant);
                c.SetInt("VpiConstType", UhdmVpi.VpiStringConst);
                c.SetString("VpiValue", "STRING:" + value);
                c.SetInt("VpiSize", Math.Max(1, value.Length) * 8L);
                return c;
            }
            UhdmNode Pattern(IEnumerable<UhdmNode> elements)
            {
                var op = db.Create(UhdmObjectType.Operation);
                op.SetInt("VpiOpType", UhdmVpi.VpiAssignmentPatternOp);
                foreach (var e in elements)
                {
                    e.Parent = op;
                    op.AddListRef("Operands", e);
                }
                return op;
            }
            UhdmNode ArrayType(TypeInfo element, long left, long right)
            {
                var ts = db.Create(UhdmObjectType.ArrayTypespec);
                ts.Parent = owner;
                var range = db.Create(UhdmObjectType.Range);
                range.Parent = ts;
                foreach (var (field, bound) in new[] { ("Left_expr", left), ("Right_expr", right) })
                {
                    var c = MakeUIntConst(bound, 32, true);
                    c.Parent = range;
                    range.SetRef(field, c);
                }
                ts.AddListRef("Ranges", range);
                if (element.Typespec is not null) ts.SetRef("Elem_typespec", WrapRefTypespec(element.Typespec, ts));
                return ts;
            }
            void Emit(UhdmNode? type, UhdmNode value)
            {
                var p = db.Create(UhdmObjectType.Parameter);
                p.Parent = owner;
                SetLoc(p, decl, sm);
                p.SetString("VpiName", name);
                p.SetString("VpiFullName", scope.HierPath + "." + name);
                p.SetBool("VpiLocalParam", local);
                if (value.GetFieldString("VpiValue") is { Length: > 0 } literal) p.SetString("VpiValue", literal);
                if (type is not null) p.SetRef("Typespec", WrapRefTypespec(type, p));
                value.Parent = p;
                p.SetRef("Expr", value);
                var assign = db.Create(UhdmObjectType.ParamAssign);
                assign.Parent = owner;
                SetLoc(assign, decl, sm);
                assign.SetRef("Lhs", p);
                assign.SetRef("Rhs", value);
                owner.AddListRef("Param_assigns", assign);
                owner.AddListRef("Parameters", p);
            }
            // A positional, replicated or default pattern of texts, left bound first.
            List<string>? TextElements(ExpressionSyntax? value, long count)
            {
                if (value is not AssignmentPatternExpressionSyntax { Pattern: { } pattern } || count > 65536) return null;
                IEnumerable<ExpressionSyntax>? items = pattern switch
                {
                    SimpleAssignmentPatternSyntax s => s.Items.Nodes.ToArray(),
                    ReplicatedAssignmentPatternSyntax r when EvalConst(r.CountExpr, scope) is long n && n >= 0 && n <= count =>
                        Enumerable.Repeat(r.Items.Nodes.ToArray(), (int)n).SelectMany(x => x),
                    StructuredAssignmentPatternSyntax s when s.Items.Nodes.ToArray() is [{ Key.Kind: SyntaxKind.DefaultPatternKeyExpression } d] =>
                        Enumerable.Repeat(d.Expr, (int)count),
                    _ => null,
                };
                if (items is null) return null;
                var texts = new List<string>();
                foreach (var item in items)
                {
                    if (EvalParamText(item, scope, owner, sm) is not { } element) return null;
                    texts.Add(element);
                }
                return texts.Count == count ? texts : null;
            }
        }

        // Packages elaborate on first use, and $unit appears only when it holds storage. An application sees both always.
        // C code calls and defines the DPI functions of a package (IEEE 1800-2023 35.5.4) whether or not the design uses it.
        private void DeclareAllPackages(UhdmNode design)
        {
            foreach (var (name, package) in packages.ToArray())
                if (options.DeclareAllParameters || package.Syntax.Members.Items.Any(m => m is DPIImportSyntax or DPIExportSyntax))
                    EnsurePackageElaborated(name);
            if (!options.DeclareAllParameters) return;
            var unit = design.GetFieldList("AllPackages").FirstOrDefault(p => p.Name == "$unit");
            foreach (var tree in trees)
            {
                if (tree.Root is not CompilationUnitSyntax { Members: var members } ||
                    !members.Items.Any(m => m is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax })) continue;
                if (unit is null)
                {
                    unit = db.Create(UhdmObjectType.Package);
                    unit.Parent = design;
                    unit.SetString("VpiName", "$unit");
                    unit.SetString("VpiFullName", "$unit");
                    unit.SetBool("VpiUnit", true);
                    design.AddListRef("AllPackages", unit);
                }
                DeclareRemainingParameters(rootScope, unit, members.Items, null, tree.SourceManager);
            }
        }

        // An array of nets has the same node type as an array of variables. VPI tells the two apart.
        private void MarkNetArray(UhdmNode array)
        {
            if (!options.DeclareAllParameters) return;
            var mark = db.Create(UhdmObjectType.Attribute);
            mark.Parent = array;
            mark.SetString("VpiName", "vfe.net.1");
            mark.SetString("VpiValue", "1");
            array.AddListRef("Attributes", mark);
        }
    }
}
