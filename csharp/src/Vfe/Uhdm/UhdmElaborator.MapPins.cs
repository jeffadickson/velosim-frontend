using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Only complete, statically sized keys have this representation.
        // Concatenating fixed-width axes is injective. A row is not a value
        // in this storage model, so reject escaping/partial uses below.
        private readonly Dictionary<UhdmNode,(long Outer,long Inner)> pairedKeys=new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<UhdmNode> completePairAccess=new(ReferenceEqualityComparer.Instance);

        private bool BindPairedKey(DeclaratorSyntax declaration,ScopeContext scope,UhdmNode map,TypeInfo element,SourceManager sm)
        {
            if (declaration.Dimensions.Count!=2 || declaration.Initializer!=null ||
                element.VarKind is not (UhdmObjectType.BitVar or UhdmObjectType.LogicVar) ||
                element.Width is <1 or >32 || element.AliasRange!=null) return false;
            long Width(VariableDimensionSyntax axis)
            {
                if (axis.Specifier is RangeDimensionSpecifierSyntax {Selector:BitSelectSyntax {Expr:IntegerTypeSyntax
                    {Kind:SyntaxKind.IntType or SyntaxKind.IntegerType or SyntaxKind.ByteType or SyntaxKind.ShortIntType or SyntaxKind.LongIntType} fixedType}})
                    return ResolveDataType(fixedType,scope,map,sm).Width;
                if (axis.Specifier is not RangeDimensionSpecifierSyntax {Selector:BitSelectSyntax
                    {Expr:IntegerTypeSyntax {Kind:SyntaxKind.BitType or SyntaxKind.LogicType} bits}} ||
                    bits.Dimensions.Count!=1 || bits.Dimensions.Items.Any(d=>EvalDimRange(d,scope,false)==null)) return 0;
                var type=ResolveDataType(bits,scope,map,sm);
                return type.IsSigned ? 0 : type.Width;
            }
            long outer=Width(declaration.Dimensions[0]),inner=Width(declaration.Dimensions[1]);
            if (outer is <1 or >65535 || inner is <1 or >65535 || outer+inner>65536) return false;
            var bits=db.Create(UhdmObjectType.BitTypespec);
            bits.Parent=map;
            bits.AddListRef("Ranges",MakeRange(outer+inner-1,0,bits));
            var key=new TypeInfo {Typespec=bits,Width=outer+inner,VarKind=UhdmObjectType.BitVar,IsTwoState=true};
            SetAssociativeType(map,element,key,bits);
            pairedKeys.Add(map,(outer,inner));
            var shape=db.Create(UhdmObjectType.Attribute);
            shape.Parent=map;
            shape.SetString("VpiName","vfe.paired_key.1");
            shape.SetString("VpiValue",FormattableString.Invariant($"{outer},{inner}"));
            map.AddListRef("Attributes",shape);
            return true;
        }

        private void ValidatePairedUses()
        {
            if (pairedKeys.Count==0 && stringAxes.Count==0) return;
            var names=pairedKeys.Keys.Concat(stringAxes.Keys).Select(x=>x.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var kind in new[]{UhdmObjectType.RefObj,UhdmObjectType.BitSelect,UhdmObjectType.PartSelect})
            foreach (var use in db.GetFactory(kind))
            {
                if (!names.Contains(use.Name) || completePairAccess.Contains(use)) continue;
                if (use.GetFieldRef("Actual_group") is { } actual && !pairedKeys.ContainsKey(actual) && !stringAxes.ContainsKey(actual)) continue;
                AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {use.File}:{use.LineNo} expected complete typed indices for {use.Name}");
            }
        }

        // Preserve all limbs. EvalConst returns a machine integer, which
        // would alias keys that differ only in a high limb.
        private ConstBits? KeyBits(ExpressionSyntax expr,long width,ScopeContext scope,bool convertIndex=false)
        {
            if (expr is not IntegerVectorExpressionSyntax literal ||
                literal.Value.RawText.IndexOfAny(['x','X','z','Z','?'])>=0 ||
                EvalConstBits(expr,scope,null) is not { } value) return null;
            // A typed associative subscript is assignment-converted. Only
            // the source signedness controls extension. A comparison value
            // or a fixed pair axis still requires an exact width.
            if (convertIndex && width is >=1 and <=65536)
                return value.ResizeWithExt((uint)width,value.IsSigned,false);
            return value.Width==width ? value : null;
        }

        // Convert each runtime index to its own axis before joining them.
        private UhdmNode? RuntimePairKey(UhdmNode map,IReadOnlyList<ElementSelectSyntax> indices,ScopeContext scope,
            UhdmNode parent,SourceManager sm)
        {
            if (!pairedKeys.TryGetValue(map,out var axes) || axes.Outer==0 || axes.Outer+axes.Inner>64 ||
                sparseRows.Contains(map) || fixedMapRows.ContainsKey(map) || indices.Count!=2 ||
                indices[0].Selector is not BitSelectSyntax outer || indices[1].Selector is not BitSelectSyntax inner) return null;
            var location=indices[0].OpenBracket.Location;
            ExpressionSyntax Convert(ExpressionSyntax index,long width) => new CastExpressionSyntax(MakeInteger(width,location),
                MakeToken(TokenKind.Apostrophe,"'",location),new ParenthesizedExpressionSyntax(
                    MakeToken(TokenKind.OpenParenthesis,"(",location),index,MakeToken(TokenKind.CloseParenthesis,")",location)));
            return LowerExpr(new ConcatenationExpressionSyntax(MakeToken(TokenKind.OpenBrace,"{",location),
                new SeparatedSyntaxList<ExpressionSyntax>([Convert(outer.Expr,axes.Outer),MakeToken(TokenKind.Comma,",",location),
                    Convert(inner.Expr,axes.Inner)]),MakeToken(TokenKind.CloseBrace,"}",location)),scope,parent,sm);
        }

        private UhdmNode? LiteralKey(UhdmNode map,IReadOnlyList<ElementSelectSyntax> indices,ScopeContext scope,
            UhdmNode parent,SourceManager sm)
        {
            if (stringAxes.ContainsKey(map) || !associativeKeys.TryGetValue(map,out var type) ||
                type.VarKind==UhdmObjectType.ClassVar || indices.Count==0 ||
                indices[0].Selector is not BitSelectSyntax left) return null;
            if (map.GetFieldList("Variables").FirstOrDefault()?.ObjectType==UhdmObjectType.IntVar)
            {
                if (indices.Count==1) return PatternKey(map,left.Expr,null,scope,parent,sm);
                if (indices.Count==2 && indices[1].Selector is BitSelectSyntax sub)
                    return PatternKey(map,left.Expr,sub.Expr,scope,parent,sm);
                return null;
            }
            ConstBits key;
            if (pairedKeys.TryGetValue(map,out var axes))
            {
                // Decimal literals fit the scalar conversion path. Wide
                // axes still require explicit matching widths on every limb.
                ConstBits? Axis(ExpressionSyntax e,long w) =>
                    w<=64 ? IntegralIndex(e,w,scope) : KeyBits(e,w,scope);
                if (indices.Count!=2 || indices[1].Selector is not BitSelectSyntax right ||
                    Axis(left.Expr,axes.Outer) is not { } a || Axis(right.Expr,axes.Inner) is not { } b)
                    return null;
                key=ConstBits.Concat([a,b]);
            }
            else if (indices.Count!=1) return null;
            else if (type.VarKind==UhdmObjectType.StringVar)
                return left.Expr.Kind==SyntaxKind.StringLiteralExpression ? LowerExpr(left.Expr,scope,parent,sm) : null;
            else if (KeyBits(left.Expr,type.Width,scope) is { } bits) key=bits;
            else return null;
            var result=MakeBitsConst(key);
            result.Parent=parent;
            SetLoc(result,left.Expr,sm);
            return result;
        }

        // The solver binds each pin to the same storage and converted key
        // used by ordinary procedural accesses. Only publish complete blocks.
        private UhdmNode? MapPins(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count==0) return null;
            List<(BinaryExpressionSyntax Expr,IdentifierSelectNameSyntax Target,UhdmNode Map,ConstBits Value)> terms=[];
            foreach (var item in body.Items.Items)
            {
                if (item is not ExpressionConstraintSyntax {Expr:BinaryExpressionSyntax
                    {Kind:SyntaxKind.EqualityExpression,Left:IdentifierSelectNameSyntax selected} expr} row ||
                    !row.Soft.IsEmpty || expr.Attributes.Count!=0 ||
                    scope.LookupDecl(selected.Identifier.ValueText) is not { } map || !associativeKeys.ContainsKey(map) ||
                    map.GetFieldList("Variables").SingleOrDefault() is not { } element ||
                    KeyBits(expr.Right,element.GetFieldInt("VpiSize"),scope) is not { } bits) return null;
                terms.Add((expr,selected,map,bits));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.hard_intervals.3");
            block.AddListRef("Attributes",tag);
            foreach (var (expr,selected,map,value) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                var access=db.Create(UhdmObjectType.SysFuncCall);
                access.Parent=op;
                access.SetString("VpiName","vfe.array.map_pin");
                if (LiteralKey(map,selected.Selectors.Items,scope,access,sm) is not { } key) return null;
                var reference=MakeRefObj(map.Name,map,access);
                completePairAccess.Add(reference);
                access.AddListRef("Tf_call_args",reference);
                access.AddListRef("Tf_call_args",key);
                op.AddListRef("Operands",access);
                var rhs=MakeBitsConst(value);
                rhs.Parent=op;
                op.AddListRef("Operands",rhs);
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }
    }
}
