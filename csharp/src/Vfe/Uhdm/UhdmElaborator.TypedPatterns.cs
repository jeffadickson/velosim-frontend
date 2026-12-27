using Vfe.Syntax;
using Vfe.Text;
using Vfe.Parsing;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Structure patterns whose type comes from an enclosing assignment, argument or
        // sequence. Without it named members would keep their order in the source.
        private readonly Dictionary<AssignmentPatternExpressionSyntax,UhdmNode> patternTypes=new(ReferenceEqualityComparer.Instance);

        // `T'{1:5,default:6}` for a fixed array type T, with its elements in declared order (10.9.1). Array
        // assignments pair elements in that order too, so the keys aren't needed any more.
        private ExpressionSyntax OrderedPattern(ExpressionSyntax value,ScopeContext scope,SourceManager sm)
        {
            if (StripParens(value) is not AssignmentPatternExpressionSyntax {Type:NamedTypeSyntax type} pattern ||
                NamedType(type,scope) is not { } array) return value;
            (long L,long R)[]? dims=array.AliasDims ?? (array.AliasRange is { } only ? [only] : null);
            bool rows=dims is { Length: >1 };
            if (dims is null && array.AliasKind is null || !HasKeys(pattern,Math.Max(1,dims?.Length ?? 1))) return value;
            // Keys of an associative array don't name positions.
            if (array.AliasKind is not null and not UhdmVpi.VpiStaticArray || NestedPattern(in array) is not null) return value;
            if (dims is not null && UnwrapRefTypespec(array.Typespec)?.ObjectType!=UhdmObjectType.StructTypespec &&
                OrderedRows(pattern,dims,0,scope) is { } ordered) return ordered;
            var brace=pattern.FirstToken()?.Location ?? default;
            AddError($"VFE_ARRAY_PATTERN {sm.GetFileName(brace)}:{sm.GetLineNumber(brace)} expected one value for every element of {ExtractNameText(type.Name)}");
            return value;

            // A default for all elements needs no order. A repetition is written out only where it repeats rows.
            bool HasKeys(ExpressionSyntax part,int levels) => levels>0 && (StripParens(part) as AssignmentPatternExpressionSyntax)?.Pattern switch
            {
                StructuredAssignmentPatternSyntax keyed => keyed.Items.Nodes.Any(item=>item.Key.Kind!=SyntaxKind.DefaultPatternKeyExpression || HasKeys(item.Expr,levels-1)),
                SimpleAssignmentPatternSyntax list => list.Items.Nodes.Any(item=>HasKeys(item,levels-1)),
                ReplicatedAssignmentPatternSyntax repeat => rows || repeat.Items.Nodes.Any(item=>HasKeys(item,levels-1)),
                _ => rows && RowElements(part,dims!,dims!.Length-levels,scope) is not null,
            };
        }

        // The elements of a variable that stands for a row, such as `r` in `T'{r,'{1,2}}`.
        private ExpressionSyntax[]? RowElements(ExpressionSyntax part,(long L,long R)[] dims,int level,ScopeContext scope)
        {
            var name=StripParens(part) as NameSyntax;
            var selects=name is IdentifierSelectNameSyntax selected ? selected.Selectors.Items.ToArray() : [];
            if (name is not (IdentifierNameSyntax or IdentifierSelectNameSyntax) || scope.LookupDecl(UnselectedName(name)) is not { } variable ||
                selects.Any(select=>select.Selector is not BitSelectSyntax index || EvalConst(index.Expr,scope) is null) ||
                scope.LookupArrayDims(UnselectedName(name)) is not { } shape || shape.Dims.Length-selects.Length!=dims.Length-level) return null;
            for (int i=level;i<dims.Length;i++)
                if (shape.Dims[selects.Length+i-level].Length!=Math.Abs(dims[i].L-dims[i].R)+1) return null;
            var axis=shape.Dims[selects.Length];
            if (axis.Length>4096) return null;
            var root=name is IdentifierSelectNameSyntax row ? row.Identifier : ((IdentifierNameSyntax)name).Identifier;
            var location=root.Location;
            var elements=new ExpressionSyntax[axis.Length];
            for (int i=0;i<elements.Length;i++)
                elements[i]=new IdentifierSelectNameSyntax(root,new SyntaxList<ElementSelectSyntax>([.. selects,
                    new ElementSelectSyntax(MakeToken(TokenKind.OpenBracket,"[",location),
                        new BitSelectSyntax(MakeInteger(axis.Left<=axis.Right ? axis.Left+i : axis.Left-i,location)),MakeToken(TokenKind.CloseBracket,"]",location))]));
            return elements;
        }

        // Repeated rows and rows of variables in a pattern for a whole array, written out: `m='{2{'{2{0}}}}`, `m='{m[1],r}`.
        private ExpressionSyntax WrittenRows(ExpressionSyntax target,ExpressionSyntax value,ScopeContext scope) =>
            StripParens(value) is AssignmentPatternExpressionSyntax {Type:null,Pattern:ReplicatedAssignmentPatternSyntax or SimpleAssignmentPatternSyntax} pattern && target is IdentifierNameSyntax id &&
                scope.LookupArrayDims(id.Identifier.ValueText) is { Dims.Length: >1 } shape && scope.LookupDeclType(id.Identifier.ValueText) is { AliasKind: null or UhdmVpi.VpiStaticArray } type &&
                UnwrapToStructTypespec(type.Typespec) is null && type.PackedDims is not { Length: >1 }
                ? OrderedRows(pattern,[.. shape.Dims.Select(axis=>(axis.Left,axis.Right))],0,scope) ?? value : value;

        private ExpressionSyntax? OrderedRows(ExpressionSyntax part,(long L,long R)[] dims,int level,ScopeContext scope)
        {
            if (level<dims.Length && RowElements(part,dims,level,scope) is { } elements)
            {
                var location=part.FirstToken()?.Location ?? default;
                part=new AssignmentPatternExpressionSyntax(null,new SimpleAssignmentPatternSyntax(MakeToken(TokenKind.ApostropheOpenBrace,"'{",location),
                    new SeparatedSyntaxList<ExpressionSyntax>([.. elements]),MakeToken(TokenKind.CloseBrace,"}",location)));
            }
            if (level==dims.Length || StripParens(part) is not AssignmentPatternExpressionSyntax row || level>0 && row.Type is not null) return part;
            var (left,right)=dims[level];
            if (Math.Abs((decimal)left-right)>=MaxActivationArray) return null;
            var items=new ExpressionSyntax?[Math.Abs(left-right)+1];
            Token open=default,close=row.Pattern switch
            {
                StructuredAssignmentPatternSyntax keyed => keyed.CloseBrace,
                ReplicatedAssignmentPatternSyntax repeat => repeat.CloseBrace,
                _ => ((SimpleAssignmentPatternSyntax)row.Pattern).CloseBrace,
            };
            if (row.Pattern is StructuredAssignmentPatternSyntax named)
            {
                open=named.OpenBrace;
                AssignmentPatternItemSyntax? fallback=null;
                foreach (var item in named.Items.Nodes)
                {
                    if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression)
                    {
                        if (fallback!=null) return null;
                        fallback=item;
                        continue;
                    }
                    long position=EvalConst(item.Key,scope) is long index ? left<=right ? index-left : left-index : -1;
                    if (position<0 || position>=items.Length || items[position]!=null) return null;
                    items[position]=item.Expr;
                }
                // A default that isn't a row itself goes on to the elements of each row.
                var rest=fallback==null || level+1==dims.Length || StripParens(fallback.Expr) is AssignmentPatternExpressionSyntax ? fallback?.Expr :
                    new AssignmentPatternExpressionSyntax(null,new StructuredAssignmentPatternSyntax(named.OpenBrace,
                        new SeparatedSyntaxList<AssignmentPatternItemSyntax>([fallback]),named.CloseBrace));
                for (int i=0;i<items.Length;i++) items[i]??=rest;
            }
            else if (row.Pattern is ReplicatedAssignmentPatternSyntax repeat)
            {
                open=repeat.OpenBrace;
                var values=repeat.Items.Nodes.ToArray();
                if (values.Length==0 || EvalConst(repeat.CountExpr,scope) is not long times || times*(Int128)values.Length!=items.Length) return null;
                for (int i=0;i<items.Length;i++) items[i]=values[i%values.Length];
            }
            else if (row.Pattern is SimpleAssignmentPatternSyntax list)
            {
                open=list.OpenBrace;
                var values=list.Items.Nodes.ToArray();
                if (values.Length!=items.Length) return null;
                values.CopyTo(items,0);
            }
            for (int i=0;i<items.Length;i++)
                if (items[i] is not { } item || (items[i]=OrderedRows(item,dims,level+1,scope)) is null) return null;
            return new AssignmentPatternExpressionSyntax(null,new SimpleAssignmentPatternSyntax(open,new SeparatedSyntaxList<ExpressionSyntax>([.. items!]),close));
        }

        private TypeInfo? NamedType(NamedTypeSyntax type,ScopeContext scope)
        {
            if (type.Name is IdentifierNameSyntax id) return scope.LookupTypedef(id.Identifier.ValueText);
            if (type.Name is not ScopedNameSyntax {Separator.Kind:TokenKind.DoubleColon,Left:IdentifierNameSyntax package,Right:IdentifierNameSyntax name}) return null;
            EnsurePackageElaborated(package.Identifier.ValueText);
            return pkgTypedefs.TryGetValue(package.Identifier.ValueText,out var types) && types.TryGetValue(name.Identifier.ValueText,out var found) ? found : null;
        }

        private static UhdmNode? RecordOf(UhdmNode? type)
        {
            type=UnwrapRefTypespec(type);
            if (type?.ObjectType==UhdmObjectType.ArrayTypespec) type=UnwrapRefTypespec(type.GetFieldRef("Elem_typespec"));
            return type?.ObjectType==UhdmObjectType.StructTypespec ? type : null;
        }

        private static UhdmNode? ElementRecord(UhdmNode? array)
        {
            while (array?.ObjectType==UhdmObjectType.ArrayVar) array=array.GetFieldList("Variables").FirstOrDefault();
            return RecordOf(array?.GetFieldRef("Typespec"));
        }

        // The type that gives a pattern for one element of an array its order: a structure or a vector.
        private UhdmNode? PatternType(UhdmNode? type)
        {
            if (RecordOf(type) is { } record) return record;
            type=UnwrapRefTypespec(type);
            if (type?.ObjectType==UhdmObjectType.ArrayTypespec) type=UnwrapRefTypespec(type.GetFieldRef("Elem_typespec"));
            return ShapeOf(type) is null ? null : type;
        }

        private UhdmNode? ElementType(UhdmNode? array)
        {
            if (array?.ObjectType==UhdmObjectType.ArrayTypespec) return PatternType(array.GetFieldRef("Elem_typespec")); // a map in a structure
            while (array?.ObjectType==UhdmObjectType.ArrayVar) array=array.GetFieldList("Variables").FirstOrDefault();
            return PatternType(array?.GetFieldRef("Typespec"));
        }

        private bool HoldsRows(UhdmNode? type) => ShapeOf(type) is {Axes.Length:>1} or {Record:not null};

        // Records the type of every element pattern below the given number of
        // unpacked levels. A conditional passes its context to both results.
        private void TypePatterns(ExpressionSyntax value,UhdmNode? element,int levels,SourceManager sm)
        {
            if (element is null) return;
            value=StripParens(value);
            if (value is ConditionalExpressionSyntax choice)
            {
                TypePatterns(choice.Left,element,levels,sm);
                TypePatterns(choice.Right,element,levels,sm);
                return;
            }
            if (levels==0)
            {
                if (element.ObjectType!=UhdmObjectType.StructTypespec)
                {
                    ShapePatterns(value,ShapeOf(element));
                    return;
                }
                if (value is AssignmentPatternExpressionSyntax {Type:null} pattern) patternTypes[pattern]=element;
                RejectConcatenation(value,element,sm);
                return;
            }
            IEnumerable<ExpressionSyntax> items=value switch
            {
                AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax list} => list.Items.Nodes,
                AssignmentPatternExpressionSyntax {Type:null,Pattern:ReplicatedAssignmentPatternSyntax repeat} => repeat.Items.Nodes,
                AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax keyed} => keyed.Items.Nodes.Select(item=>item.Expr),
                ConcatenationExpressionSyntax concat => concat.Expressions.Nodes,
                _ => [],
            };
            foreach (var item in items) TypePatterns(item,element,levels-1,sm);
        }

        // A concatenation is one packed or string value. Only an assignment pattern lists the members of an unpacked structure.
        private void RejectConcatenation(ExpressionSyntax value,UhdmNode? record,SourceManager sm)
        {
            if (StripParens(value) is ConcatenationExpressionSyntax concat && record is {ObjectType:UhdmObjectType.StructTypespec} && !record.GetFieldBool("VpiPacked"))
                AddError($"VFE_STRUCT_CONCATENATION {sm.GetFileName(concat.OpenBrace.Location)}:{sm.GetLineNumber(concat.OpenBrace.Location)} expected '{{...}} for an unpacked structure");
        }

        // The value of a queue or dynamic array. Each item of a pattern or an unpacked
        // concatenation stays one element, also when there is only one.
        private UhdmNode SequenceValue(ExpressionSyntax value,UhdmNode? element,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            TypePatterns(value,element,1,sm);
            return StripParens(value) switch
            {
                AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax} pattern => RowPattern(pattern,scope,parent,sm),
                ConcatenationExpressionSyntax concat => QueueValues(concat,scope,parent,sm),
                _ => AsSequence(value,()=>LowerExpr(value,scope,parent,sm)),
            };
        }

        // A pattern for a whole fixed array of structures or packed rows, with one operand for each element. In the
        // flat form the members of a packed structure would count as elements.
        private UhdmNode? ArrayValue(ExpressionSyntax value,UhdmNode? type,ScopeContext scope,UhdmNode parent,SourceManager sm) =>
            StripParens(value) is AssignmentPatternExpressionSyntax {Type:null} pattern && UnwrapRefTypespec(type) is {ObjectType:UhdmObjectType.ArrayTypespec} array &&
                PatternType(array) is { } element && (element.ObjectType==UhdmObjectType.StructTypespec || HoldsRows(element)) ? MixedArrayPattern(pattern,array,0,scope,parent,sm) : null;

        // `T'{...}` where T is an array of structures or packed rows. Null for other types.
        private UhdmNode? TypedArrayValue(AssignmentPatternExpressionSyntax pattern,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            if (pattern.Type is not NamedTypeSyntax named || NamedType(named,scope) is not { } array || NestedPattern(in array) is not { } element) return null;
            var untyped=new AssignmentPatternExpressionSyntax(null,pattern.Pattern);
            if (array.AliasKind!=UhdmVpi.VpiStaticArray)
                return array.AliasRange is null && pattern.Pattern is SimpleAssignmentPatternSyntax {Items.Count:>0} ? SequenceValue(untyped,element,scope,parent,sm) : null;
            (long L,long R)[]? dims=array.AliasDims ?? (array.AliasRange is { } range ? [range] : null);
            if (dims is not {Length:>0}) return null;
            var type=db.Create(UhdmObjectType.ArrayTypespec);
            type.Parent=parent;
            SetLoc(type,pattern,sm);
            type.SetInt("VpiArrayType",UhdmVpi.VpiStaticArray);
            type.SetRef("Elem_typespec",WrapRefTypespec(array.Typespec!,type));
            foreach (var (left,right) in dims) type.AddListRef("Ranges",MakeRange(left,right,type));
            if (MixedArrayPattern(untyped,type,0,scope,parent,sm) is { } value) return value;
            AddError($"VFE_ARRAY_PATTERN {type.File}:{type.LineNo} expected one value for every element of {ExtractNameText(named.Name)}");
            return null;
        }

        // The type of the elements of an array type, when they are structures or packed rows.
        private UhdmNode? NestedPattern(in TypeInfo array) =>
            array is {AliasKind:UhdmVpi.VpiStaticArray or UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray,FixedRow:null,MapAlias:null,InnerAxes:null} &&
            PatternType(array.Typespec) is { } element && (element.ObjectType==UhdmObjectType.StructTypespec || HoldsRows(element)) ? element : null;

        // An actual argument in the context of its formal.
        private UhdmNode LowerActual(ExpressionSyntax value,UhdmNode formal,ScopeContext scope,UhdmNode call,
            SourceManager sm,Func<ExpressionSyntax,UhdmNode>? other)
        {
            var inner=StripParens(value);
            if (nestedFormals.TryGetValue(formal,out var rows))
                return other==null || inner is AssignmentPatternExpressionSyntax or ConcatenationExpressionSyntax
                    ? NestedActual(value,rows,scope,call,sm) : other(value);
            var type=UnwrapRefTypespec(formal.GetFieldRef("Typespec"));
            bool fixedArray=type?.ObjectType==UhdmObjectType.ArrayTypespec && type.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray;
            var element=type?.ObjectType==UhdmObjectType.ArrayTypespec ? PatternType(type) : null;
            if (element is not null)
            {
                if (sequenceFormals.Contains(formal) && inner is AssignmentPatternExpressionSyntax or ConcatenationExpressionSyntax or ConditionalExpressionSyntax)
                    return SequenceValue(inner,element,scope,call,sm);
                TypePatterns(inner,element,Math.Max(1,type!.GetFieldList("Ranges").Count),sm);
                if (ArrayValue(inner,type,scope,call,sm) is { } elements) return elements;
            }
            if (fixedArray && (Elements(inner,call) ?? EachResult(inner,Elements,scope,call,sm)) is { } items) return items;
            if (element is null && inner is AssignmentPatternExpressionSyntax {Type:null} or ConditionalExpressionSyntax && (RecordOf(type) is not null || ShapeOf(type) is not null))
                return LowerTyped(value,type,scope,call,sm);
            if (other!=null && sequenceFormals.Contains(formal)) return AsSequence(value,()=>other(value));
            return other!=null ? other(value) : LowerTyped(value,formal.GetFieldRef("Typespec"),scope,call,sm);

            // A repeated or keyed pattern names its elements only together with the bounds of the formal.
            UhdmNode? Elements(ExpressionSyntax part,UhdmNode owner) =>
                part is AssignmentPatternExpressionSyntax {Type:null} pattern && (owner!=call || pattern.Pattern is not SimpleAssignmentPatternSyntax)
                    ? MixedArrayPattern(pattern,type!,0,scope,owner,sm) : null;
        }

        // A structure that holds strings, handles or sequences has no packed image. The
        // reader stores one operand for each member, in declaration order.
        private UhdmNode? MixedRecordPattern(AssignmentPatternExpressionSyntax pattern,UhdmNode record,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            var members=record.GetFieldList("Members");
            var values=new ExpressionSyntax?[members.Count];
            if (pattern.Pattern is SimpleAssignmentPatternSyntax list)
            {
                values=[.. list.Items.Nodes];
                if (values.Length!=members.Count) return null;
            }
            else if (pattern.Pattern is StructuredAssignmentPatternSyntax keyed)
            {
                AssignmentPatternItemSyntax? fallback=null;
                foreach (var item in keyed.Items.Nodes)
                {
                    if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression) { fallback=item; continue; }
                    int index=item.Key is IdentifierNameSyntax key ? IndexOf(key.Identifier.ValueText) : -1;
                    if (index<0 || values[index]!=null) return null;
                    values[index]=item.Expr;
                }
                for (int i=0;i<values.Length;i++)
                {
                    if (values[i]!=null) continue;
                    if (fallback==null)
                    {
                        AddError($"VFE_STRUCT_PATTERN {parent.File}:{parent.LineNo} no value for member {members[i].Name}");
                        return null;
                    }
                    // A default reaches the members of a nested structure.
                    values[i]=RecordOf(members[i].GetFieldRef("Typespec")) is not null && StripParens(fallback.Expr) is not AssignmentPatternExpressionSyntax
                        ? new AssignmentPatternExpressionSyntax(null,new StructuredAssignmentPatternSyntax(keyed.OpenBrace,
                            new SeparatedSyntaxList<AssignmentPatternItemSyntax>([fallback]),keyed.CloseBrace)) : fallback.Expr;
                }
            }
            else return null;

            var result=db.Create(UhdmObjectType.Operation);
            result.Parent=parent;
            SetLoc(result,pattern,sm);
            result.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
            for (int i=0;i<values.Length;i++)
            {
                var type=UnwrapRefTypespec(members[i].GetFieldRef("Typespec"));
                bool nested=type?.ObjectType==UhdmObjectType.StructTypespec && !type.GetFieldBool("VpiPacked");
                result.AddListRef("Operands",nested && StripParens(values[i]!) is AssignmentPatternExpressionSyntax {Type:null} inner &&
                    MixedRecordPattern(inner,type!,scope,result,sm) is { } item ? item :
                    type?.ObjectType==UhdmObjectType.ArrayTypespec && StripParens(values[i]!) is AssignmentPatternExpressionSyntax row &&
                    (associativeKeys.ContainsKey(type) ? MapValue(row,type,scope,result,sm) : MixedArrayPattern(row,type,0,scope,result,sm)) is { } elements ? elements :
                    type?.ObjectType==UhdmObjectType.StructTypespec || ShapeOf(type) is not null ? LowerTyped(values[i]!,type,scope,result,sm) : LowerExpr(values[i]!,scope,result,sm));
            }
            return result;

            int IndexOf(string name)
            {
                for (int i=0;i<members.Count;i++)
                    if (members[i].Name==name) return i;
                return -1;
            }
        }
    }
}
