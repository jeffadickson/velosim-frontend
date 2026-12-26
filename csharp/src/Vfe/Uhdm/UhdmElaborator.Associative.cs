using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Never infer an associative key from the element type. The two
        // domains have independent widths, representations and signedness.
        private readonly Dictionary<UhdmNode,TypeInfo> associativeKeys=new(ReferenceEqualityComparer.Instance);

        // All-string paths preserve tuple rank even though the runtime map
        // has a single key. Only complete selections and complete foreach
        // cursors can be expressed with the flat sparse representation.
        private readonly Dictionary<UhdmNode,int> stringAxes=new(ReferenceEqualityComparer.Instance);
        private bool BindStringAxes(DeclaratorSyntax decl,UhdmNode map,TypeInfo element)
        {
            int rank=decl.Dimensions.Count;
            // Module storage uses the same ranked key encoding as class fields.
            // Ports require shape propagation across the instance boundary.
            if (rank is <2 or >8 || map.Parent?.ObjectType is not (UhdmObjectType.ClassDefn or UhdmObjectType.ModuleInst) ||
                element.VarKind!=UhdmObjectType.IntVar || decl.Initializer!=null ||
                !decl.Dimensions.Items.All(axis=>axis.Specifier is RangeDimensionSpecifierSyntax {
                    Selector:BitSelectSyntax {Expr.Kind:SyntaxKind.StringType}})) return false;
            var index=db.Create(UhdmObjectType.StringTypespec);
            index.Parent=map;
            var key=new TypeInfo {Typespec=index,Width=64,IsTwoState=true,VarKind=UhdmObjectType.StringVar};
            SetAssociativeType(map,element,key,index);
            stringAxes.Add(map,rank);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=map;
            attr.SetString("VpiName","vfe.string_axes.1");
            attr.SetString("VpiValue",rank.ToString(System.Globalization.CultureInfo.InvariantCulture));
            map.AddListRef("Attributes",attr);
            return true;
        }

        private UhdmNode? StringPath(UhdmNode map,IReadOnlyList<ElementSelectSyntax> indices,ScopeContext scope,
            UhdmNode parent,SourceManager sm)
        {
            if (!stringAxes.TryGetValue(map,out int rank) || indices.Count!=rank) return null;
            List<ExpressionSyntax> parts=[];
            foreach (var axis in indices)
            {
                if (axis.Selector is not BitSelectSyntax select ||
                    (select.Expr.Kind!=SyntaxKind.StringLiteralExpression &&
                     (select.Expr is not IdentifierNameSyntax id ||
                      scope.LookupDecl(id.Identifier.ValueText)?.ObjectType!=UhdmObjectType.StringVar))) return null;
                parts.Add(select.Expr);
            }
            var key=db.Create(UhdmObjectType.FuncCall);
            key.Parent=parent;
            SetLoc(key,parts[0],sm);
            key.SetString("VpiName","__vfe_string_path__");
            foreach (var expr in parts) key.AddListRef("Tf_call_args",LowerExpr(expr,scope,key,sm));
            return key;
        }

        // Capture the domain in the defining scope. Resolving the key
        // spelling at each use would let a nested typedef change its width.
        private TypeInfo ResolveAlias(TypedefDeclarationSyntax alias,ScopeContext scope,UhdmNode owner,SourceManager sm)
        {
            var element=ResolveDataType(alias.Type,scope,owner,sm);
            if (alias.Dimensions.Count==0) return element;
            if (element.AliasKind==UhdmVpi.VpiStaticArray && element.AliasRange is { } row &&
                alias.Dimensions.Count==1 && alias.Dimensions[0].Specifier is QueueDimensionSpecifierSyntax {MaxSizeClause:null})
            {
                element.FixedRow=row;
                element.AliasRange=null;
                element.AliasKind=UhdmVpi.VpiQueueArray;
                return element;
            }
            if (element.AliasKind==null && alias.Dimensions.Count==1)
            {
                var axis=alias.Dimensions[0];
                if (axis.Specifier is WildcardDimensionSpecifierSyntax && SupportsWildcard(element))
                {
                    // The absence of MapAlias is significant. No cursor type exists.
                    element.AliasKind=UhdmVpi.VpiAssocArray;
                    return element;
                }
                if (AssociativeDomain(axis,scope,owner,sm) is { } key)
                {
                    element.AliasKind=UhdmVpi.VpiAssocArray;
                    element.MapAlias=new AssociativeAlias(key);
                    return element;
                }
                if (EvalDimRange(axis,scope,false) is { } bounds)
                {
                    element.AliasKind=UhdmVpi.VpiStaticArray;
                    element.AliasRange=bounds;
                    return element;
                }
                if (axis.Specifier is null or QueueDimensionSpecifierSyntax {MaxSizeClause:null})
                {
                    element.AliasKind=axis.Specifier==null ? UhdmVpi.VpiDynamicArray : UhdmVpi.VpiQueueArray;
                    return element;
                }
            }
            if ((element.AliasKind == null && alias.Dimensions.Count >= 2 ||
                 element.AliasKind == UhdmVpi.VpiStaticArray && alias.Dimensions.Count >= 1) &&
                alias.Dimensions.Items.All(d => EvalDimRange(d, scope, false) != null))
            {
                var ranges = new List<(long Left, long Right)>(alias.Dimensions.Count);
                foreach (var dim in alias.Dimensions.Items)
                    ranges.Add(EvalDimRange(dim, scope, false)!.Value);
                if (element.AliasKind == UhdmVpi.VpiStaticArray)
                {
                    if (element.AliasDims is { Length: > 0 } innerDims) ranges.AddRange(innerDims);
                    else if (element.AliasRange is { } innerRange) ranges.Add(innerRange);
                }
                element.AliasKind = UhdmVpi.VpiStaticArray;
                element.AliasRange = null;
                element.AliasDims = ranges.ToArray();
                return element;
            }
            AddError($"VFE_UNSUPPORTED_ARRAY_SHAPE {owner.File}:{sm.GetLineNumber(alias.Name.Location)} invalid alias {alias.Name.ValueText}");
            return element;
        }

        private TypeInfo? AssociativeDomain(VariableDimensionSyntax dim,ScopeContext scope,UhdmNode array,SourceManager sm)
        {
            if (dim.Specifier is not RangeDimensionSpecifierSyntax {Selector:BitSelectSyntax bit}) return null;
            TypeInfo? key=null;
            if (bit.Expr is DataTypeSyntax {Kind:SyntaxKind.StringType} text)
                key=ResolveDataType(text,scope,array,sm);
            else if (bit.Expr is IntegerTypeSyntax integral)
            {
                if (integral.Dimensions.Items.Any(d=>EvalDimRange(d,scope,false)==null)) return null;
                key=ResolveDataType(integral,scope,array,sm);
            }
            else if (bit.Expr is IdentifierNameSyntax id)
            {
                // A constant declaration shadows an outer type alias.
                if (EvalConst(id,scope)!=null) return null;
                key=scope.LookupTypedef(id.Identifier.ValueText) ?? (id.Identifier.ValueText=="process" ? ProcessType() : null);
            }
            else if (bit.Expr is NamedTypeSyntax named)
                key=scope.LookupTypedef(ExtractNameText(named.Name));
            if (key is not {Typespec:{ } index} k || k.Width<1 || k.AliasKind!=null) return null;
            // Retain the declared class, including through typedefs. Its
            // handle width is not a numeric key representation.
            if (k.VarKind==UhdmObjectType.ClassVar)
            {
                if (index.ObjectType!=UhdmObjectType.ClassTypespec ||
                    index.GetFieldRef("Class_defn")==null) return null;
            }
            else if (k.VarKind is UhdmObjectType.StructVar or UhdmObjectType.UnionVar)
            {
                if (!index.GetFieldBool("VpiPacked") || k.IsSigned) return null;
            }
            else if (k.VarKind is not (UhdmObjectType.IntVar or UhdmObjectType.IntegerVar or
                UhdmObjectType.ShortIntVar or UhdmObjectType.LongIntVar or UhdmObjectType.ByteVar or
                UhdmObjectType.BitVar or UhdmObjectType.LogicVar or UhdmObjectType.EnumVar or
                UhdmObjectType.StringVar)) return null;
            return k;
        }

        private bool BindAssociativeKey(VariableDimensionSyntax dim,ScopeContext scope,UhdmNode array,
            TypeInfo element,SourceManager sm)
        {
            if (AssociativeDomain(dim,scope,array,sm) is not { } key) return false;
            SetAssociativeType(array,element,key,key.Typespec!);
            return true;
        }

        // [*] stores the unsigned packed value of each index expression.
        // There is no declared cursor type. Keep it out of typed projections
        // and reject iteration instead of silently synthesizing an int key.
        // The native scalar iterator transports at most 64 bits. Each
        // positional int field occupies exactly 32 of those bits.
        private bool IsIteratorRecord(TypeInfo element) =>
            element.VarKind==UhdmObjectType.StructVar && element.Width is >0 and <=64 &&
            element.Typespec is { } layout && scalarLayouts.Contains(layout) &&
            layout.GetFieldList("Members").All(m=>m.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType==UhdmObjectType.IntTypespec);

        private bool SupportsWildcard(TypeInfo element) =>
            (element.VarKind is UhdmObjectType.IntVar or UhdmObjectType.StringVar || IsIteratorRecord(element)) &&
            element.AliasRange==null && element.Typespec!=null;

        private bool BindWildcardKey(DeclaratorSyntax decl,UhdmNode array,TypeInfo element)
        {
            if (decl.Dimensions.Count!=1 || decl.Dimensions[0].Specifier is not WildcardDimensionSpecifierSyntax ||
                !SupportsWildcard(element))
                return false;
            WriteMapType(array,element,"wildcard",null);
            return true;
        }

        private void SetAssociativeType(UhdmNode array,TypeInfo element,TypeInfo k,UhdmNode index)
        {
            WriteMapType(array,element,KeyCategory(k),index);
            associativeKeys.Add(array,k);
        }

        // A structure member that is an associative array, declared as one or with a type that is one. The key type, or null for other members.
        private AssociativeAlias? MapMember(DeclaratorSyntax declaration,TypeInfo element,ScopeContext scope,UhdmNode member,SourceManager sm)
        {
            if (element.Typespec==null) return null;
            var map=declaration.Dimensions.Count switch
            {
                0 when element.AliasKind==UhdmVpi.VpiAssocArray && element.InnerAxes==null => element.MapAlias,
                1 when element.AliasKind==null && AssociativeDomain(declaration.Dimensions[0],scope,member,sm) is { } key => new AssociativeAlias(key),
                _ => null
            };
            if (map==null) return null;
            WriteMapType(member,element,KeyCategory(map.Key),map.Key.Typespec!);
            associativeKeys[UnwrapRefTypespec(member.GetFieldRef("Typespec"))!]=map.Key;
            return map;
        }

        private static string KeyCategory(TypeInfo key)=>key.VarKind switch
        {
            UhdmObjectType.StringVar => "string",
            UhdmObjectType.ClassVar => "class",
            _ => "int"
        };

        private void WriteMapType(UhdmNode array,TypeInfo element,string category,UhdmNode? index)
        {
            // IoDecl carries its domain on ArrayTypespec. Only ArrayVar
            // exposes the additional VpiDecompile compatibility field.
            if (array.ObjectType==UhdmObjectType.ArrayVar) array.SetString("VpiDecompile",category);
            var tspec=db.Create(UhdmObjectType.ArrayTypespec);
            tspec.Parent=array;
            tspec.SetString("VpiName","assoc_"+category);
            tspec.SetInt("VpiArrayType",UhdmVpi.VpiAssocArray);
            if (index!=null) tspec.SetRef("Index_typespec",WrapRefTypespec(index,tspec));
            if (element.Typespec!=null)
                tspec.SetRef("Elem_typespec",WrapRefTypespec(element.Typespec,tspec));
            array.SetRef("Typespec",WrapRefTypespec(tspec,array));
        }

        // Emit for(valid=map.first(key); valid; valid=map.next(key)).
        // The increment remains on the loop so continue advances the cursor.
        private bool AssociativeLoop(ForeachLoopStatementSyntax fe,ScopeContext outer,ScopeContext loop,
            UhdmNode node,TypeInfo intType,string name,SourceManager sm)
        {
            if (SparseLoop(fe,outer,loop,node,intType,name,sm)) return true;
            var map=LookupContainer(fe.LoopList.ArrayName,outer);
            if (map?.GetFieldString("VpiDecompile")=="wildcard")
            {
                AddError($"VFE_UNSUPPORTED_FOREACH {node.File}:{node.LineNo} wildcard map has no declared cursor type");
                return true;
            }
            TypeInfo keyType;
            if (map==null || !associativeKeys.TryGetValue(map,out keyType))
            {
                if (TypeOfOperand(fe.LoopList.ArrayName,outer)?.Map is not { } field) return false;
                keyType=field.Key;
                map=null;
            }
            var variables=fe.LoopList.LoopVariables.Nodes.ToArray();
            int rank=map==null ? 1 : stringAxes.GetValueOrDefault(map,1);
            if (variables.Length!=rank || !variables.All(v=>v is IdentifierNameSyntax) ||
                variables.Select(v=>ExtractNameText(v)).Distinct(StringComparer.Ordinal).Count()!=rank)
            {
                AddError($"VFE_UNSUPPORTED_FOREACH {node.File}:{node.LineNo} expected one cursor per associative dimension");
                return true;
            }
            List<UhdmNode> keys=[];
            foreach (var cursor in variables)
            {
                var key=EmitSignalDecl(loop,node,rank==1 ? name : ExtractNameText(cursor),keyType,false,null,true,sm);
                SetLoc(key,cursor,sm);
                keys.Add(key);
            }
            var valid=EmitSignalDecl(loop,node,"$foreach_valid",intType,false,null,true,sm);
            UhdmNode Advance(string method)
            {
                var assign=db.Create(UhdmObjectType.Assignment);
                assign.Parent=node;
                assign.SetBool("VpiBlocking",true);
                assign.SetRef("Lhs",MakeRefObj(valid.Name,valid,assign));
                var call=db.Create(UhdmObjectType.MethodFuncCall);
                call.Parent=assign;
                SetLoc(call,fe,sm);
                call.SetString("VpiName",method);
                var prefix=map!=null && columns.ContainsKey(map) && fieldAxes[map].Outer==1 ?
                    MakeRefObj(map.Name,map,call) : LowerExpr(fe.LoopList.ArrayName,outer,call,sm);
                call.SetRef("Prefix",prefix);
                if (rank>1) completePairAccess.Add(prefix);
                foreach (var key in keys) call.AddListRef("Tf_call_args",MakeRefObj(key.Name,key,call));
                assign.SetRef("Rhs",call);
                return assign;
            }
            var first=Advance("first");
            var next=Advance("next");
            node.AddListRef("VpiForInitStmts",first);
            node.SetRef("VpiForInitStmt",first);
            node.SetRef("VpiCondition",MakeRefObj(valid.Name,valid,node));
            node.AddListRef("VpiForIncStmts",next);
            node.SetRef("VpiForIncStmt",next);
            if (LowerStmt(fe.Statement,loop,node,sm) is { } body) node.SetRef("VpiStmt",body);
            return true;
        }
    }
}
