using Vfe.Syntax;
using Vfe.Parsing;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // The reader keeps larger automatic arrays in model storage.
        private const long MaxActivationArray=65536;

        // A fixed array whose whole shape is held by one declaration. Rows with
        // a runtime extent keep their own initializer lowering.
        private bool IsFixedArray(UhdmNode variable) =>
            variable.ObjectType==UhdmObjectType.ArrayVar && !sequenceAxes.ContainsKey(variable) &&
            variable.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray;

        // Also an argument or the result of a function, whose dimensions are part of its type.
        private bool HoldsFixedArray(UhdmNode variable) => IsFixedArray(variable) ||
            variable.ObjectType!=UhdmObjectType.ArrayVar && UnwrapRefTypespec(variable.GetFieldRef("Typespec")) is {ObjectType:UhdmObjectType.ArrayTypespec} type &&
            type.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray;

        // What one element of an array holds. The type of an argument describes the whole array.
        private static TypeInfo ElementOf(TypeInfo array)
        {
            if (array.AliasKind==UhdmVpi.VpiStaticArray) (array.AliasKind,array.AliasRange,array.AliasDims)=(null,null,null);
            return array;
        }

        private bool HasActivationStorage(UhdmNode variable,ScopeContext scope) =>
            !IsFixedArray(variable) || scope.LookupArrayDims(variable.Name) is not { } shape ||
            shape.TotalDepth<=MaxActivationArray;

        // IEEE 1800-2023 6.21. An automatic array takes its initial value each time
        // its scope is entered, so the value becomes the first store to it. A static
        // one takes it once, before the simulation starts. Returns true when the
        // value became a statement of the scope.
        private bool InitializeArray(UhdmNode variable,DeclaratorSyntax decl,bool automatic,
            ScopeContext scope,UhdmNode block,SourceManager sm)
        {
            bool map=variable.ObjectType==UhdmObjectType.ArrayVar && variable.GetFieldInt("VpiArrayType")==UhdmVpi.VpiAssocArray;
            if (!map && !IsSequence(variable) || decl.Initializer?.Expr is not { } value ||
                variable.GetFieldRef("Expr") is not null) return false;
            if (automatic && block.ObjectType is not (UhdmObjectType.ForkStmt or UhdmObjectType.NamedFork))
            {
                InitializeByStatement(decl,scope,block,sm);
                return true;
            }
            if (map && !nestedAxes.ContainsKey(variable))
            {
                if (HasMapDomain(variable) && StripParens(value) is AssignmentPatternExpressionSyntax {Type:null} pattern &&
                    MapValue(pattern,variable,scope,variable,sm) is { } entries)
                {
                    variable.SetRef("Expr",entries);
                    return false;
                }
                if (StripParens(value) is NameSyntax && LowerExpr(value,scope,variable,sm) is { } source &&
                    LookupContainer(value,scope)?.GetFieldInt("VpiArrayType")==UhdmVpi.VpiAssocArray)
                {
                    variable.SetRef("Expr",source);
                    return false;
                }
                AddError($"VFE_UNSUPPORTED_MAP_PATTERN {variable.File}:{variable.LineNo} expected keyed initializer for {variable.Name}");
                return false;
            }
            // Items of a fork initialize in order before it starts any process.
            BindArrayValue(variable,value,scope,sm);
            return false;
        }

        private void InitializeByStatement(DeclaratorSyntax decl,ScopeContext scope,UhdmNode block,SourceManager sm)
        {
            var store=MakeAssignment(new IdentifierNameSyntax(decl.Name),decl.Initializer!.Expr,decl.Name.Location);
            if (LowerStmt(store,scope,block,sm) is { } lowered) block.AddListRef("Stmts",lowered);
        }

        // Later initializers of the same scope may read an array that a statement
        // fills, so they have to follow it.
        private static DeclaratorSyntax WithoutInitializer(DeclaratorSyntax decl) =>
            new(decl.Name,decl.Dimensions,null);

        // Values other than constant patterns are evaluated by the reader in
        // declaration order.
        private void BindArrayValue(UhdmNode variable,ExpressionSyntax value,ScopeContext scope,SourceManager sm)
        {
            UhdmNode initial;
            value=OrderedPattern(value,scope,sm);
            if (nestedAxes.TryGetValue(variable,out var levels))
            {
                TypePatterns(value,ElementType(variable),levels.Length,sm);
                initial=NestedValue(value,variable,0,scope,variable,sm);
            }
            else if (sequenceAxes.ContainsKey(variable))
            {
                if (StripParens(value) is not AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax} rows)
                {
                    AddError($"VFE_UNSUPPORTED_ARRAY_INITIALIZER {variable.File}:{variable.LineNo} expected positional rows for {variable.Name}");
                    return;
                }
                initial=RowPattern(rows,scope,variable,sm,variable);
            }
            else if (IsFixedArray(variable))
                initial=ByteLiteral(variable,value,scope,variable,sm) ??
                    FixedArrayPattern(variable,value,scope,variable,sm) ?? LowerExpr(value,scope,variable,sm);
            else initial=SequenceValue(value,ElementType(variable),scope,variable,sm);
            variable.SetRef("Expr",initial);
        }

        // The value of an array port, or of an array in an interface, can be written in a scope that doesn't know the shape.
        private readonly Dictionary<UhdmNode,(ArrayDimInfo Shape,TypeInfo Element)> arrayShapes=new(ReferenceEqualityComparer.Instance);

        // IEEE 1800-2023 10.9.1. One operand per element of each unpacked dimension,
        // in declared order, with every element lowered in the context of its type.
        // Returns null for shapes the caller has to lower another way.
        // The first `selected` dimensions already have an index, as in a[i] = '{default: 0}.
        private UhdmNode? FixedArrayPattern(UhdmNode array,ExpressionSyntax value,ScopeContext scope,
            UhdmNode parent,SourceManager sm,int selected=0)
        {
            if (!HoldsFixedArray(array) || StripParens(value) is not AssignmentPatternExpressionSyntax {Type:null} ||
                (arrayShapes.TryGetValue(array,out var known) ? known.Shape : scope.LookupArrayDims(array.Name)) is not { TotalDepth: >=1 and <=MaxActivationArray } shape ||
                (arrayShapes.ContainsKey(array) ? known.Element : scope.LookupDeclType(array.Name)) is not { } declared) return null;
            var element=ElementOf(declared);
            bool record=UnwrapRefTypespec(element.Typespec)?.ObjectType==UhdmObjectType.StructTypespec;
            int count=(int)shape.TotalDepth;
            for (int i=0;i<selected;i++) count/=(int)shape.Dims[i].Length;

            // Patterns made here from a plain default. An element takes its value whole, but '{default: v} written
            // for an element that is a packed array fills the parts of the element.
            HashSet<ExpressionSyntax> spread=new(ReferenceEqualityComparer.Instance);

            // Select the items before creating any node, so a refusal leaves no trace.
            ExpressionSyntax?[]? Items(AssignmentPatternExpressionSyntax pattern,ArrayDim axis)
            {
                var items=new ExpressionSyntax?[axis.Length];
                switch (pattern.Pattern)
                {
                    case SimpleAssignmentPatternSyntax list:
                        items=[.. list.Items.Nodes];
                        return items.Length==axis.Length ? items : null;
                    case ReplicatedAssignmentPatternSyntax repeat when EvalConst(repeat.CountExpr,scope) is > 0 and <=MaxActivationArray and long count:
                    {
                        ExpressionSyntax[] group=[.. repeat.Items.Nodes];
                        if (count*group.Length!=axis.Length) return null;
                        for (int i=0;i<items.Length;i++) items[i]=group[i%group.Length];
                        return items;
                    }
                    case StructuredAssignmentPatternSyntax keyed:
                    {
                        ExpressionSyntax? fallback=null;
                        foreach (var item in keyed.Items.Nodes)
                        {
                            if (item.Key.Kind==SyntaxKind.DefaultPatternKeyExpression)
                            {
                                if (fallback!=null) return null;
                                // A plain default reaches every nested element, whose
                                // members it also fills when they form a structure.
                                fallback=item.Expr;
                                if (StripParens(item.Expr) is not AssignmentPatternExpressionSyntax)
                                    spread.Add(fallback=new AssignmentPatternExpressionSyntax(null,new StructuredAssignmentPatternSyntax(keyed.OpenBrace,
                                        new SeparatedSyntaxList<AssignmentPatternItemSyntax>([item]),keyed.CloseBrace)));
                                continue;
                            }
                            if (EvalConst(item.Key,scope) is not { } index) return null;
                            long position=axis.Left<=axis.Right ? index-axis.Left : axis.Left-index;
                            if (position<0 || position>=items.Length || items[position]!=null) return null;
                            items[position]=item.Expr;
                        }
                        for (int i=0;i<items.Length;i++)
                            if ((items[i]??=fallback)==null) return null;
                        return items;
                    }
                    default: return null;
                }
            }

            static ExpressionSyntax? OnlyDefault(ExpressionSyntax expr) =>
                StripParens(expr) is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax {Items.Count:1} keyed} &&
                keyed.Items.FirstNode is {Key.Kind:SyntaxKind.DefaultPatternKeyExpression} item ? item.Expr : null;

            // One name or number that fills every element needs no operand per element. A single element
            // still needs the array form, or its value would look like one for the whole target. So does
            // an operation: {a, b} alone reads as the elements a and b.
            if (count>1 && selected==0 && !record && element.VarKind!=UhdmObjectType.StringVar && OnlyDefault(value) is { } broadcast &&
                IsPlainValue(StripParens(broadcast))) return null;

            List<ExpressionSyntax> leaves=[];
            bool Collect(ExpressionSyntax item,int level)
            {
                if (level==shape.Dims.Length)
                {
                    leaves.Add(!record && spread.Contains(item) ? OnlyDefault(item)! : item);
                    return true;
                }
                if (StripParens(item) is not AssignmentPatternExpressionSyntax {Type:null} pattern ||
                    Items(pattern,shape.Dims[level]) is not { } items) return false;
                foreach (var next in items)
                    if (!Collect(next!,level+1)) return false;
                return true;
            }
            if (!Collect(value,selected) || leaves.Count!=count || leaves.Any(leaf=>!IsKnownName(leaf,scope))) return null;

            // An element that is a packed array gives each item the width of its part.
            UhdmNode Leaf(ExpressionSyntax leaf,UhdmNode owner) => record ? LowerTyped(leaf,element.Typespec,scope,owner,sm) :
                LowerTyped(leaf,null,NeedsShape(leaf) ? ShapeOf(element) : null,scope,owner,sm);

            int position=0;
            UhdmNode Build(int level,UhdmNode owner)
            {
                var node=db.Create(UhdmObjectType.Operation);
                node.Parent=owner;
                SetLoc(node,value,sm);
                node.SetInt("VpiOpType",UhdmVpi.VpiAssignmentPatternOp);
                for (long i=0;i<shape.Dims[level].Length;i++)
                    node.AddListRef("Operands",level+1<shape.Dims.Length ? Build(level+1,node) :
                        Leaf(leaves[position++],node));
                return node;
            }
            return Build(selected,parent);
        }

        // Finds the fixed array and the number of indexed dimensions of a[i] or a[i][j] when
        // the rest is still an array. The array can be a member of an interface instance, as in bus.a.
        private (UhdmNode Array,int Selected)? FixedArrayRow(ExpressionSyntax target,ScopeContext scope)
        {
            int selected=0;
            target=StripParens(target);
            while (target is ElementSelectExpressionSyntax {Select.Selector:BitSelectSyntax} element)
            {
                selected++;
                target=StripParens(element.Left);
            }
            var home=scope;
            string name;
            if (target is ScopedNameSyntax {Separator.Kind:TokenKind.Dot} or MemberAccessExpressionSyntax)
            {
                if (target is ScopedNameSyntax {Right:IdentifierSelectNameSyntax member} path)
                {
                    if (!member.Selectors.Items.All<ElementSelectSyntax>(item=>item.Selector is BitSelectSyntax)) return null;
                    selected+=member.Selectors.Count;
                    target=WithoutSelects(path);
                }
                if (MemberHome(target,scope) is not var (owner,signal)) return null;
                (home,name)=(owner,signal);
            }
            else if (target is IdentifierSelectNameSyntax names && names.Selectors.Items.All<ElementSelectSyntax>(item=>item.Selector is BitSelectSyntax))
            {
                selected+=names.Selectors.Count;
                name=names.Identifier.ValueText;
            }
            else if (target is IdentifierNameSyntax id) name=id.Identifier.ValueText;
            else return null;
            return (selected>0 || target is not IdentifierNameSyntax) && home.LookupDecl(name) is { } array && HoldsFixedArray(array) &&
                ShapeKnown(array) is { } shape && selected<shape.Dims.Length ? (array,selected) : null;

            // The caller's scope can hide the name, or not have it.
            ArrayDimInfo? ShapeKnown(UhdmNode array)
            {
                if (home.LookupArrayDims(name) is { } shape && home!=scope && home.LookupDeclType(name) is { } type) arrayShapes.TryAdd(array,(shape,type));
                return home.LookupArrayDims(name);
            }
        }

        // A number, or a variable or part of one, which no reader takes for a list of elements.
        private static bool IsPlainValue(ExpressionSyntax value) => value is LiteralExpressionSyntax or IntegerVectorExpressionSyntax or
            IdentifierNameSyntax or IdentifierSelectNameSyntax or ElementSelectExpressionSyntax {Left:IdentifierNameSyntax or IdentifierSelectNameSyntax};

        private bool IsKnownName(ExpressionSyntax value,ScopeContext scope) =>
            StripParens(value) is not IdentifierNameSyntax name || scope.LookupDecl(name.Identifier.ValueText) is not null ||
            scope.LookupFunction(name.Identifier.ValueText) is not null || EvalConst(name,scope) is not null ||
            scope.LookupWideParam(name.Identifier.ValueText) is not null || EvalConstBits(name,scope,null,0) is not null;

        // Stores a pattern or another array of the same shape into an array local of a
        // constant function. Nothing is stored when any element is not constant.
        private bool FillLocalArray(ExpressionSyntax value,LocalConstArray target,ScopeContext scope,
            ConstEvalFrame frame,int depth,PackedShape? shape=null)
        {
            if (StripParens(value) is IdentifierNameSyntax id)
            {
                if (!frame.Arrays.TryGetValue(id.Identifier.ValueText,out var source) ||
                    source.ElemWidth!=target.ElemWidth || source.IsSigned!=target.IsSigned || !ReferenceEquals(source.ElemStructTs,target.ElemStructTs) ||
                    !source.Dims.Select(axis=>axis.Length).SequenceEqual(target.Dims.Select(axis=>axis.Length))) return false;
                if (unknownFill!=UnknownFill.None)
                    for (int i=0;i<source.Elems.Length;i++) target.Elems[i]=ReadLocal(frame,id.Identifier.ValueText,scope,in source.Elems[i]);
                else source.Elems.CopyTo(target.Elems,0);
                target.Unset=(ConstBits[]?)source.Unset?.Clone();
                return true;
            }
            var next=new ConstBits[target.Elems.Length];
            bool Fill(ExpressionSyntax item,int level,long start,bool filling)
            {
                var pattern=StripParens(item) as AssignmentPatternExpressionSyntax;
                if (level==target.Dims.Length)
                {
                    if (pattern!=null && shape==null || EvalElement(item,target.ElemWidth,in shape,scope,frame,depth+1) is not ConstBits bits) return false;
                    next[start]=bits.Resize(target.ElemWidth,target.IsSigned);
                    return true;
                }
                var axis=target.Dims[level];
                ExpressionSyntax[] group;
                switch (pattern)
                {
                    case {Type:null,Pattern:SimpleAssignmentPatternSyntax list}:
                        group=[.. list.Items.Nodes];
                        if (group.Length!=axis.Length) return false;
                        filling=false;
                        break;
                    case {Type:null,Pattern:ReplicatedAssignmentPatternSyntax repeat}
                        when EvalConstBits(repeat.CountExpr,scope,frame,depth+1) is ConstBits count:
                        group=[.. repeat.Items.Nodes];
                        if (group.Length==0 || count.ToI64()*group.Length!=axis.Length) return false;
                        filling=false;
                        break;
                    case {Type:null,Pattern:StructuredAssignmentPatternSyntax {Items.Count:1} keyed}
                        when keyed.Items.FirstNode is {Key.Kind:SyntaxKind.DefaultPatternKeyExpression} fallback:
                        group=[fallback.Expr];
                        filling=true;
                        break;
                    case {Type:null,Pattern:StructuredAssignmentPatternSyntax indexed}:
                    {
                        ExpressionSyntax? fallback=null;
                        var slots=new ExpressionSyntax?[axis.Length];
                        foreach (var entry in indexed.Items.Nodes)
                        {
                            if (entry.Key.Kind==SyntaxKind.DefaultPatternKeyExpression) fallback=entry.Expr;
                            else if (EvalConstBits(entry.Key,scope,frame,depth+1)?.ToI64() is long key &&
                                key>=axis.Low && key<=Math.Max(axis.Left,axis.Right)) slots[Math.Abs(key-axis.Left)]=entry.Expr;
                            else return false;
                        }
                        for (long i=0;i<slots.Length;i++)
                            if ((slots[i] ?? fallback) is not { } slot || !Fill(slot,level+1,start+i*axis.Stride,slots[i]==null)) return false;
                        return true;
                    }
                    case null when filling:
                        group=[item];
                        break;
                    default: return false;
                }
                for (long i=0;i<axis.Length;i++)
                    // Constant arrays are stored from the left bound of each axis.
                    if (!Fill(group[i%group.Length],level+1,start+i*axis.Stride,filling)) return false;
                return true;
            }
            if (!Fill(value,0,0,false)) return false;
            next.CopyTo(target.Elems,0);
            target.Unset=null;
            return true;
        }
    }
}
