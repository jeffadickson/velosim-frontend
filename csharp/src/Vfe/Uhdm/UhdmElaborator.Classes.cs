using System.Globalization;
using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // Keep a single canonical identity for the default and every
        // explicit spelling of the same value specialization.
        private sealed record ValueTemplate(ClassDeclarationSyntax Syntax, ScopeContext Parent, SourceManager Sm,
            string Formal, long? Default, TypeAssignmentSyntax? Derived, IntegralLayout Layout=default,
            ParameterDeclarationSyntax? Record=null);
        private readonly Dictionary<UhdmNode,ValueTemplate> valueTemplates=new(ReferenceEqualityComparer.Instance);

        private ValueTemplate? ValueClass(ScopeContext scope,string name) =>
            scope.LookupTypedef(name)?.Typespec?.GetFieldRef("Class_defn") is { } decl &&
            valueTemplates.TryGetValue(decl,out var template) ? template : null;

        // Assignment conversion precedes interning. A forwarded formal already
        // has a source width and signedness, which control extension.
        private readonly record struct IntegralLayout(uint Width,bool Signed,bool Inferred=false)
        {
            public long? Convert(ExpressionSyntax? expression,ScopeContext? caller)
            {
                ConstBits? bits=expression switch
                {
                    IdentifierNameSyntax id when caller!=null=>caller.LookupWideParam(id.Identifier.ValueText),
                    IntegerVectorExpressionSyntax v when !Inferred && ParseIntText(v.Size.RawText) is >=1 and <=64
                        =>ParseVectorLiteralBits(v),
                    _ when expression!=null && SignedDecimalArgument(expression) is int n=>ConstBits.FromI64(n,32,true),
                    _=>null
                };
                if (bits is not ConstBits source) return null;
                if (Inferred && (source.Width!=32 || !source.IsSigned || source.ToI64()<0)) return null;
                return source.Resize(Width,Signed).ToI64();
            }
        }

        // Only static, explicit ranges are eligible. Unknown bounds must
        // never silently produce a scalar specialization.
        private static IntegralLayout? ValueLayout(DataTypeSyntax type)
        {
            if (type is ImplicitTypeSyntax inferred && inferred.Signing.IsEmpty && inferred.Dimensions.Count==0)
                return new(32,true,true);
            if (type is not IntegerTypeSyntax it) return null;
            if (it.Kind is SyntaxKind.BitType or SyntaxKind.LogicType)
            {
                uint width=1;
                if (it.Dimensions.Count!=0)
                {
                    if (it.Dimensions.Count!=1 || it.Dimensions[0].Specifier is not RangeDimensionSpecifierSyntax
                        {Selector:RangeSelectSyntax {Kind:SyntaxKind.SimpleRangeSelect} r} ||
                        DecimalArgument(r.Left) is not int l || DecimalArgument(r.Right) is not int h ||
                        Math.Abs(l-h)>=64) return null;
                    width=(uint)Math.Abs(l-h)+1;
                }
                return new(width,it.Signing.Kind==TokenKind.SignedKeyword);
            }
            if (it.Dimensions.Count!=0) return null;
            bool signed=it.Signing.Kind!=TokenKind.UnsignedKeyword;
            return it.Kind switch
            {
                SyntaxKind.ByteType=>new(8,signed),
                SyntaxKind.ShortIntType=>new(16,signed),
                SyntaxKind.IntType or SyntaxKind.IntegerType=>new(32,signed),
                _=>null
            };
        }

        private static int? DecimalArgument(ExpressionSyntax? e) =>
            e is LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } n &&
            int.TryParse(n.Literal.RawText,NumberStyles.None,CultureInfo.InvariantCulture,out int value) ? value : null;

        // Class parameters belong to a declaration, not to an unqualified
        // string. An imported package and a local class may share a name.
        private sealed record ClassFormal(string Name,TypeAssignmentSyntax? Type,DeclaratorSyntax? Value,
            DataTypeSyntax? DataType,IntegralLayout Layout,bool IsExtent,bool IsString=false,
            bool IsGeneral=false,bool IsLocal=false)
        {
            public ExpressionSyntax? Default=>Type?.Assignment?.Type ?? Value?.Initializer?.Expr;
        }

        private sealed record TypeTemplate(ClassDeclarationSyntax Syntax, ScopeContext Parent,
            SourceManager Sm, TypeAssignmentSyntax? Formal, DataTypeSyntax? Default, ClassFormal[]? Vector=null);
        private readonly Dictionary<UhdmNode,TypeTemplate> typeTemplates=new(ReferenceEqualityComparer.Instance);

        // Keep the existing bounded width contract for [W-1:0] fields and
        // method signatures. An unrelated integral tag can be zero or negative.
        private static bool IsClassExtent(ClassDeclarationSyntax cls,string name)
        {
            bool UsesWidth(DataTypeSyntax? type)=>type is IntegerTypeSyntax bits && bits.Dimensions.Items.Any(d=>
                d.Specifier is RangeDimensionSpecifierSyntax {Selector:RangeSelectSyntax
                    {Kind:SyntaxKind.SimpleRangeSelect,Left:BinaryExpressionSyntax
                        {Kind:SyntaxKind.SubtractExpression,Left:IdentifierNameSyntax id} sub} range} &&
                id.Identifier.ValueText==name && DecimalArgument(sub.Right)==1 && DecimalArgument(range.Right)==0);
            foreach (var item in cls.Items.Items)
            {
                if (item is ClassPropertyDeclarationSyntax {Declaration:DataDeclarationSyntax data} && UsesWidth(data.Type))
                    return true;
                if (item is ClassMethodDeclarationSyntax method)
                {
                    var prototype=method.Declaration.Prototype;
                    if (UsesWidth(prototype.ReturnType) ||
                        prototype.PortList?.Ports.Nodes.OfType<FunctionPortSyntax>().Any(p=>UsesWidth(p.DataType))==true)
                        return true;
                }
            }
            return false;
        }

        private bool RegisterTypeTemplate(ClassDeclarationSyntax cls,ScopeContext parent,SourceManager sm,bool general=false)
        {
            if (cls.Parameters?.Declarations is not { } list) return false;
            var ports=new List<ClassFormal>();
            DataTypeSyntax? lastValType = null;
            bool lastIsString = false;
            bool local = false;
            foreach (var group in list.Nodes)
            {
                if (!group.Keyword.IsEmpty) local = group.Keyword.Kind==TokenKind.LocalParamKeyword;
                if (local && !general) return false;
                if (group is TypeParameterDeclarationSyntax {TypeRestriction:null} types)
                {
                    lastValType = null;
                    lastIsString = false;
                    foreach (var t in types.Declarators.Nodes)
                        ports.Add(new(t.Name.ValueText,t,null,null,default,false,IsLocal:local));
                }
                else if (group is ParameterDeclarationSyntax values)
                {
                    bool plainImplicit = values.Keyword.IsEmpty &&
                        values.Type is ImplicitTypeSyntax { Signing.IsEmpty: true, Dimensions.Count: 0 };
                    DataTypeSyntax effType = plainImplicit && lastValType != null ? lastValType : values.Type;
                    bool isStringParam = (plainImplicit && lastIsString) ||
                        effType.Kind == SyntaxKind.StringType ||
                        (effType is ImplicitTypeSyntax && values.Declarators.Count > 0 &&
                         values.Declarators.Nodes.All(v => v.Dimensions.Count == 0 &&
                             v.Initializer?.Expr != null && EvalConstString(v.Initializer.Expr, parent) != null));
                    if (!plainImplicit)
                    {
                        lastValType = values.Type;
                        lastIsString = isStringParam;
                    }
                    if (isStringParam)
                    {
                        foreach (var v in values.Declarators.Nodes)
                        {
                            if (v.Dimensions.Count != 0 && !general) return false;
                            ports.Add(new(v.Name.ValueText, null, v, effType, default, false, IsString: v.Dimensions.Count == 0,
                                IsGeneral: v.Dimensions.Count != 0, IsLocal: local));
                        }
                    }
                    else if (ValueLayout(effType) is { } layout)
                    {
                        foreach (var v in values.Declarators.Nodes)
                        {
                            if (v.Dimensions.Count!=0 && !general) return false;
                            var name=v.Name.ValueText;
                            // The type of a parameter without one is that of its value.
                            bool whole=v.Dimensions.Count!=0 || general && layout.Inferred;
                            ports.Add(new(name,null,v,effType,layout,!whole && IsClassExtent(cls,name),IsGeneral:whole,IsLocal:local));
                        }
                    }
                    else if (general)
                    {
                        foreach (var v in values.Declarators.Nodes)
                            ports.Add(new(v.Name.ValueText,null,v,effType,default,false,IsGeneral:true,IsLocal:local));
                    }
                    else return false;
                }
                else return false;
            }
            if (ports.Count>1 || ports.Count==1 && (general || ports[0].IsString || ports[0].Type?.Assignment?.Type is NamedTypeSyntax {Name:ClassNameSyntax}))
            {
                if (ports.Select(x=>x.Name).Distinct(StringComparer.Ordinal).Count()!=ports.Count) return false;
                var owner=parent.Typedefs[cls.Name.ValueText].Typespec!.GetFieldRef("Class_defn")!;
                typeTemplates.Add(owner,new(cls,parent,sm,null,null,ports.ToArray()));
                defaultTemplates.Add(owner);
                if (ports.Any(x=>x.Default==null && !x.IsLocal)) requiredTemplates.Add(owner);
                return true;
            }
            if (ports.Count!=1 || ports[0].Type is not { } formal) return false;
            var initial=formal.Assignment?.Type;
            // Class defaults resolve in the definition scope. An explicit
            // override must instead be resolved in the caller's scope.
            if (initial!=null &&
                initial is not IntegerTypeSyntax {Kind:SyntaxKind.IntType or SyntaxKind.IntegerType or SyntaxKind.ByteType or SyntaxKind.ShortIntType or SyntaxKind.LongIntType,Dimensions.Count:0} &&
                !(initial is IntegerTypeSyntax {Kind:SyntaxKind.LogicType or SyntaxKind.BitType} scalar &&
                  scalar.Dimensions.Count<=2 && scalar.Dimensions.Items.All(d=>EvalDimRange(d,parent,false)!=null)) &&
                initial.Kind is not (SyntaxKind.StringType or SyntaxKind.RealType or SyntaxKind.ShortRealType) &&
                initial is not (NamedTypeSyntax {Name:IdentifierNameSyntax or ScopedNameSyntax} or VirtualInterfaceTypeSyntax or StructUnionTypeSyntax or EnumTypeSyntax or TypeReferenceSyntax))
                return false;
            var decl=parent.Typedefs[cls.Name.ValueText].Typespec!.GetFieldRef("Class_defn")!;
            typeTemplates.Add(decl,new(cls,parent,sm,formal,initial));
            defaultTemplates.Add(decl);
            if (initial==null) requiredTemplates.Add(decl);
            return true;
        }

        private static string BaseKey(NameSyntax name)=>name is ClassNameSyntax use ?
            use.Identifier.ValueText : ExtractNameText(name);

        // A specialization may recursively require more specialized bases or
        // fields. A growing argument list never hits the identity cache.
        private int classUseDepth;
        private TypeInfo? ResolveClassUse(ClassNameSyntax use,ScopeContext scope,SourceManager sm,TypeInfo? definition=null)
        {
            if (classUseDepth>=64) return null;
            ++classUseDepth;
            try { return BindClassUse(use,scope,sm,definition); }
            finally { --classUseDepth; }
        }

        private TypeInfo? BindClassUse(ClassNameSyntax use,ScopeContext scope,SourceManager sm,TypeInfo? definition)
        {
            var name=use.Identifier.ValueText;
            // Qualification fixes only the declaration. Preserve the caller
            // scope and source manager for explicit type and value actuals.
            if ((definition ?? scope.LookupTypedef(name)) is not { } basic ||
                basic.Typespec?.GetFieldRef("Class_defn") is not { } cls ||
                !typeTemplates.TryGetValue(cls,out var template)) return null;
            if (template.Vector!=null) return BindTypeVector(use,scope,sm,basic,cls,template);
            var args=use.Parameters.Parameters;
            if (args.Count==0) return template.Default==null ? null : basic;
            if (args.Count!=1) return null;
            var arg=args.FirstNode switch
            {
                OrderedParamAssignmentSyntax ordered=>ordered.Expr,
                NamedParamAssignmentSyntax named when named.Name.ValueText==template.Formal!.Name.ValueText=>named.Expr,
                _=>null
            };
            if (arg==null || ResolveTypeArgument(arg,scope,sm) is not { } actual ||
                DescribeArgument(actual,template) is not { } identity) return null;
            if (identity.MatchesDefault) return basic;
            string key=name+"#("+identity.Name+")";
            if (!template.Parent.Typedefs.TryGetValue(key,out var result))
            {
                DeclareClass(template.Syntax,template.Parent,rootScope.ScopeNode!,template.Sm,key);
                result=template.Parent.Typedefs[key];
                var decl=result.Typespec!.GetFieldRef("Class_defn")!;
                typeTemplates.Add(decl,template);
                PopulateClass(template.Syntax,template.Parent,template.Parent,template.Sm,key,typeArgument:actual);
            }
            return result;
        }

        private TypeInfo? ResolveTypeArgument(ExpressionSyntax arg,ScopeContext scope,SourceManager sm) =>
            arg switch
            {
                NamedTypeSyntax {Name:IdentifierNameSyntax plain}=>scope.LookupTypedef(plain.Identifier.ValueText),
                NamedTypeSyntax {Name:ScopedNameSyntax path}=>ClassMemberType(path,scope,sm) ?? QualifiedType(path),
                ScopedNameSyntax qualified=>ClassMemberType(qualified,scope,sm) ?? QualifiedType(qualified),
                NamedTypeSyntax {Name:ClassNameSyntax nested}=>ResolveClassUse(nested,scope,sm),
                ClassNameSyntax nested=>ResolveClassUse(nested,scope,sm),
                IdentifierNameSyntax id=>scope.LookupTypedef(id.Identifier.ValueText),
                DataTypeSyntax {Kind:SyntaxKind.StringType or SyntaxKind.RealType or SyntaxKind.ShortRealType or SyntaxKind.CHandleType} scalar=>ResolveDataType(scalar,scope,scope.ScopeNode,sm),
                IntegerTypeSyntax {Kind:SyntaxKind.LogicType or SyntaxKind.BitType} bits
                    when bits.Dimensions.Count<=2 && bits.Dimensions.Items.All(d=>EvalDimRange(d,scope,false)!=null)
                    =>ResolveDataType(bits,scope,scope.ScopeNode,sm),
                IntegerTypeSyntax {Kind:SyntaxKind.ByteType or SyntaxKind.ShortIntType or SyntaxKind.LongIntType or SyntaxKind.IntType or SyntaxKind.IntegerType,Dimensions.Count:0} word
                    =>ResolveDataType(word,scope,scope.ScopeNode,sm),
                VirtualInterfaceTypeSyntax vif=>ResolveDataType(vif,scope,scope.ScopeNode,sm),
                StructUnionTypeSyntax su=>ResolveDataType(su,scope,scope.ScopeNode,sm),
                EnumTypeSyntax en=>ResolveDataType(en,scope,scope.ScopeNode,sm),
                TypeReferenceSyntax tr=>ResolveDataType(tr,scope,scope.ScopeNode,sm),
                _=>null
            };

        private (string Name,bool MatchesDefault)? DescribeArgument(TypeInfo actual,TypeTemplate template)
        {
            if (actual.Typespec is not { } ts) return null;
            var resolved = actual;
            string typeName;
            bool matchesDefault;
            if (ts.GetFieldRef("Class_defn") is { } item)
            {
                if (requiredTemplates.Contains(item)) return null;
                if (resolved.AliasKind==null && resolved.AliasRange==null && resolved.AliasDims==null) typeName=item.Name;
                else if (resolved.AliasKind==UhdmVpi.VpiQueueArray) typeName=item.Name+"[$]";
                else if (resolved.AliasKind==UhdmVpi.VpiDynamicArray) typeName=item.Name+"[]";
                else if (resolved.AliasKind==UhdmVpi.VpiAssocArray &&
                         resolved.MapAlias?.Key.VarKind==UhdmObjectType.StringVar) typeName=item.Name+"[string]";
                else if (resolved.AliasKind==UhdmVpi.VpiAssocArray) typeName=item.Name+"[*]";
                else if (resolved.AliasDims is { Length: > 0 } cdims)
                    typeName = item.Name + string.Concat(cdims.Select(d => FormattableString.Invariant($"[{d.Left}:{d.Right}]")));
                else if (resolved.AliasRange is (long cl, long cr))
                    typeName = item.Name + FormattableString.Invariant($"[{cl}:{cr}]");
                else return null;
                matchesDefault=resolved.AliasKind==null && resolved.AliasRange==null && resolved.AliasDims==null &&
                    template.Default is NamedTypeSyntax original &&
                    template.Parent.LookupTypedef(ExtractNameText(original.Name))?.Typespec==ts;
                return (typeName,matchesDefault);
            }

            if (ts.ObjectType==UhdmObjectType.RealTypespec && resolved.VarKind==UhdmObjectType.RealVar)
            {
                typeName="real";
                matchesDefault=template.Default?.Kind==SyntaxKind.RealType ||
                    template.Default is NamedTypeSyntax realAlias &&
                    template.Parent.LookupTypedef(ExtractNameText(realAlias.Name)) is {AliasKind:null,VarKind:UhdmObjectType.RealVar};
            }
            else if (ts.ObjectType==UhdmObjectType.ShortRealTypespec && resolved.VarKind==UhdmObjectType.ShortRealVar)
            {
                typeName="shortreal";
                matchesDefault=template.Default?.Kind==SyntaxKind.ShortRealType ||
                    template.Default is NamedTypeSyntax srAlias &&
                    template.Parent.LookupTypedef(ExtractNameText(srAlias.Name)) is {AliasKind:null,VarKind:UhdmObjectType.ShortRealVar};
            }
            else if (ts.ObjectType==UhdmObjectType.StringTypespec && resolved.VarKind==UhdmObjectType.StringVar)
            {
                typeName="string";
                matchesDefault=template.Default?.Kind==SyntaxKind.StringType ||
                    template.Default is NamedTypeSyntax aliasName &&
                    template.Parent.LookupTypedef(ExtractNameText(aliasName.Name)) is {AliasKind:null,VarKind:UhdmObjectType.StringVar};
            }
            else if (ts.ObjectType==UhdmObjectType.ChandleTypespec && resolved.VarKind==UhdmObjectType.ChandleVar)
            {
                typeName="chandle";
                matchesDefault=template.Default?.Kind==SyntaxKind.CHandleType ||
                    template.Default is NamedTypeSyntax handleAlias &&
                    template.Parent.LookupTypedef(ExtractNameText(handleAlias.Name)) is {AliasKind:null,VarKind:UhdmObjectType.ChandleVar};
            }
            else if (ts.ObjectType==UhdmObjectType.InterfaceTypespec)
            {
                typeName="vif@" + ts.Name;
                matchesDefault=template.Default is VirtualInterfaceTypeSyntax vifDef && vifDef.Name.ValueText==ts.Name;
            }
            else if (ts.ObjectType==UhdmObjectType.StructTypespec)
            {
                typeName=FormattableString.Invariant($"struct@{ts.UhdmId}");
                matchesDefault=template.Default is NamedTypeSyntax stDef &&
                    template.Parent.LookupTypedef(ExtractNameText(stDef.Name))?.Typespec==ts;
            }
            else if (ts.ObjectType==UhdmObjectType.UnionTypespec)
            {
                typeName=FormattableString.Invariant($"union@{ts.UhdmId}");
                matchesDefault=template.Default is NamedTypeSyntax unDef &&
                    template.Parent.LookupTypedef(ExtractNameText(unDef.Name))?.Typespec==ts;
            }
            else if (ts.ObjectType==UhdmObjectType.EnumTypespec && resolved.VarKind==UhdmObjectType.EnumVar)
            {
                // Typedef aliases can rename a shared typespec. The declaration
                // ID stays unique within this elaboration even for equal layouts.
                typeName=FormattableString.Invariant($"enum@{ts.UhdmId}");
                matchesDefault=template.Default is NamedTypeSyntax enumDefault &&
                    template.Parent.LookupTypedef(ExtractNameText(enumDefault.Name))?.Typespec==ts;
            }
            else if (ts.ObjectType is UhdmObjectType.LogicTypespec or UhdmObjectType.BitTypespec &&
                     resolved.VarKind is UhdmObjectType.LogicVar or UhdmObjectType.BitVar)
            {
                // Include direction and state domain. In particular, a
                // one-bit packed range must not alias an unindexed scalar.
                bool logic=ts.ObjectType==UhdmObjectType.LogicTypespec;
                string dimsText = resolved.PackedDims is { Length: > 0 } pdims
                    ? string.Concat(pdims.Select(d => FormattableString.Invariant($"[{d.Left}:{d.Right}]")))
                    : (resolved.HasExplicitRange ? FormattableString.Invariant($"[{resolved.Left}:{resolved.Right}]") : "");
                typeName=(logic ? "logic" : "bit")+(resolved.IsSigned ? " signed" : "")+dimsText;
                matchesDefault=resolved.PackedDims==null && !resolved.HasExplicitRange && !resolved.IsSigned &&
                    template.Default?.Kind==(logic ? SyntaxKind.LogicType : SyntaxKind.BitType);
            }
            else if (ts.ObjectType is UhdmObjectType.ByteTypespec or UhdmObjectType.ShortIntTypespec or UhdmObjectType.LongIntTypespec)
            {
                string kw = ts.ObjectType switch
                {
                    UhdmObjectType.ByteTypespec => "byte",
                    UhdmObjectType.ShortIntTypespec => "shortint",
                    _ => "longint"
                };
                SyntaxKind sk = ts.ObjectType switch
                {
                    UhdmObjectType.ByteTypespec => SyntaxKind.ByteType,
                    UhdmObjectType.ShortIntTypespec => SyntaxKind.ShortIntType,
                    _ => SyntaxKind.LongIntType
                };
                typeName = kw + (resolved.IsSigned ? "" : " unsigned");
                matchesDefault = template.Default is IntegerTypeSyntax w2 && w2.Kind == sk &&
                    resolved.IsSigned == (w2.Signing.Kind != TokenKind.UnsignedKeyword);
            }
            else if (ts.ObjectType is UhdmObjectType.IntTypespec or UhdmObjectType.IntegerTypespec &&
                     resolved.Width==32)
            {
                bool fourState=ts.ObjectType==UhdmObjectType.IntegerTypespec;
                typeName=(fourState ? "integer" : "int")+(resolved.IsSigned ? "" : " unsigned");
                matchesDefault=template.Default is IntegerTypeSyntax word &&
                    word.Kind==(fourState ? SyntaxKind.IntegerType : SyntaxKind.IntType) &&
                    resolved.IsSigned==(word.Signing.Kind!=TokenKind.UnsignedKeyword);
            }
            else return null;

            // A typedef does not create a distinct integral type. Compare the
            // same canonical keys used for explicit applications. Class and
            // enum identities above remain nominal even with equal spelling.
            if (resolved.AliasKind==null && resolved.AliasRange==null && resolved.AliasDims==null &&
                ts.ObjectType is UhdmObjectType.BitTypespec or UhdmObjectType.LogicTypespec or
                    UhdmObjectType.IntTypespec or UhdmObjectType.IntegerTypespec &&
                template.Default is NamedTypeSyntax alias &&
                template.Parent.LookupTypedef(ExtractNameText(alias.Name)) is {AliasKind:null} declared &&
                declared.Typespec?.ObjectType==ts.ObjectType)
                matchesDefault=DescribeArgument(declared,template with {Default=null})?.Name==typeName;

            if (resolved.AliasKind is not null || resolved.AliasRange is not null || resolved.AliasDims is not null)
            {
                matchesDefault = false;
                if (resolved.AliasKind == UhdmVpi.VpiQueueArray)
                    typeName += "[$]";
                else if (resolved.AliasKind == UhdmVpi.VpiDynamicArray)
                    typeName += "[]";
                else if (resolved.AliasKind == UhdmVpi.VpiAssocArray)
                {
                    string keySuffix = resolved.MapAlias?.Key is { } ak && DescribeArgument(ak, template with { Default = null }) is { } kd
                        ? kd.Name : "*";
                    typeName += $"[{keySuffix}]";
                }
                else if (resolved.AliasDims is { Length: > 0 } adims)
                    typeName += string.Concat(adims.Select(d => FormattableString.Invariant($"[{d.Left}:{d.Right}]")));
                else if (resolved.AliasRange is (long al, long ar))
                    typeName += FormattableString.Invariant($"[{al}:{ar}]");
                else return null;
            }
            return (typeName,matchesDefault);
        }

        // Mixed ports and applied defaults share the single-port
        // type resolver. Supplied arguments use caller scope. Each omitted
        // argument sees only the declaration and earlier resolved formals.
        private readonly record struct BoundPort(TypeInfo? Type,ConstBits? Value,bool Supplied,string? StrValue=null,
            ParameterDeclarationSyntax? General=null);
        private sealed record TypeVector(BoundPort[] Values,string Key,ScopeContext Names);
        private readonly Dictionary<UhdmNode,TypeVector> boundVectors=new(ReferenceEqualityComparer.Instance);

        private TypeVector? TypeArguments(TypeTemplate template,ClassNameSyntax? use,ScopeContext caller,SourceManager sm)
        {
            var ports=template.Vector!;
            var args=new ExpressionSyntax?[ports.Length];
            if (use!=null)
            {
                var assignments=use.Parameters.Parameters;
                bool ordered=assignments.FirstNode is OrderedParamAssignmentSyntax;
                int next=0;
                foreach (var item in assignments.Nodes)
                {
                    while (ordered && next<args.Length && ports[next].IsLocal) next++;
                    if (ordered && item is OrderedParamAssignmentSyntax pos && next<args.Length && pos.Expr!=null)
                        args[next++]=pos.Expr;
                    else if (!ordered && item is NamedParamAssignmentSyntax named && named.Expr!=null)
                    {
                        int index=Array.FindIndex(ports,p=>p.Name==named.Name.ValueText);
                        if (index<0 || ports[index].IsLocal || args[index]!=null) return null;
                        args[index]=named.Expr;
                    }
                    else return null;
                }
            }
            var local=new ScopeContext {Parent=template.Parent,ScopeNode=template.Parent.ScopeNode};
            var keys=new string[ports.Length];
            var values=new BoundPort[ports.Length];
            for (int i=0;i<ports.Length;i++)
            {
                var supplied=args[i];
                var arg=supplied ?? ports[i].Default;
                if (arg==null) return null;
                var site=supplied==null ? local : caller;
                var source=supplied==null ? template.Sm : sm;
                var port=ports[i];
                if (port.Type!=null)
                {
                    var type=ResolveTypeArgument(arg,site,source);
                    if (type==null || DescribeArgument(type.Value,template) is not { } identity) return null;
                    values[i]=new(type,null,supplied!=null);
                    keys[i]=identity.Name;
                    local.Typedefs.Add(port.Name,type.Value);
                }
                else if (port.IsGeneral)
                {
                    if (GeneralArgument(port,arg,site,source,template,local) is not { } bound) return null;
                    values[i]=new(null,null,supplied!=null,General:bound.Declared);
                    keys[i]=bound.Key;
                }
                else if (port.IsString)
                {
                    if (EvalParamText(arg, site, rootScope.ScopeNode!, source) is not string strVal) return null;
                    values[i]=new(null,null,supplied!=null,strVal);
                    keys[i]="\"" + strVal + "\"";
                    local.StringParams.Add(port.Name,strVal);
                }
                else
                {
                    if (ClassArgument(port.Layout,arg,site,source) is not long value ||
                        port.IsExtent && value<1) return null;
                    var bits=ConstBits.FromI64(value,port.Layout.Width,port.Layout.Signed);
                    values[i]=new(null,bits,supplied!=null);
                    keys[i]=value.ToString(CultureInfo.InvariantCulture);
                    local.Params.Add(port.Name,value);
                    local.WideParams.Add(port.Name,bits);
                }
            }
            return new(values,string.Join(",",keys),local);
        }

        private TypeInfo? BindTypeVector(ClassNameSyntax use,ScopeContext scope,SourceManager sm,
            TypeInfo basic,UhdmNode cls,TypeTemplate template)
        {
            var actual=TypeArguments(template,use,scope,sm);
            if (actual==null) return null;
            if (!requiredTemplates.Contains(cls))
            {
                if (!boundVectors.TryGetValue(cls,out var initial))
                {
                    initial=TypeArguments(template,null,template.Parent,template.Sm);
                    if (initial==null) return null;
                    boundVectors.Add(cls,initial);
                }
                if (initial.Key==actual.Key) return basic;
            }
            string key=template.Syntax.Name.ValueText+"#("+actual.Key+")";
            var parent=template.Parent;
            if (!parent.Typedefs.TryGetValue(key,out var result))
            {
                DeclareClass(template.Syntax,parent,rootScope.ScopeNode!,template.Sm,key);
                result=parent.Typedefs[key];
                var decl=result.Typespec!.GetFieldRef("Class_defn")!;
                typeTemplates.Add(decl,template);
                boundVectors.Add(decl,actual);
                PopulateClass(template.Syntax,parent,parent,template.Sm,key);
            }
            return result;
        }

        // A class qualifier is resolved at the use site, but its right hand
        // side must never search the caller's parameters or a homonymous
        // package. Restrict constant calls to a static, zero-argument getter
        // whose single return refers to a member of this specialization.
        private readonly Dictionary<UhdmNode,FunctionDeclarationSyntax> constantGetters=
            new(ReferenceEqualityComparer.Instance);

        private ConstBits? ClassConstant(ExpressionSyntax expression,ScopeContext caller,SourceManager sm)
        {
            var call=expression as InvocationExpressionSyntax;
            if ((call?.Left ?? expression) is not ScopedNameSyntax
                {Separator.Kind:TokenKind.DoubleColon,Right:IdentifierNameSyntax field} path ||
                path.Left is not (IdentifierNameSyntax or ClassNameSyntax) ||
                ClassReceiver(path,caller,sm) is not { } cls) return null;
            var name=field.Identifier.ValueText;
            PopulateLocalClass(cls);
            if (classEnvironments.TryGetValue(cls,out var body))
            {
                if (call==null)
                {
                    if (body.WideParams.TryGetValue(name,out var bits)) return bits;
                    if (body.Params.TryGetValue(name,out var number)) return ConstBits.FromI64(number,32,true);
                    if (body.Enums.TryGetValue(name,out var label))
                        return label.Bits;
                    if (QualifiedText(path,caller,sm) is { } text) return StringToConstBits(text);
                }
                else if ((call.Arguments?.Parameters.Count ?? 0)==0 &&
                    body.Functions.TryGetValue(name,out var method) &&
                    constantGetters.TryGetValue(method,out var getter) &&
                    getter.Items[0] is ReturnStatementSyntax {ReturnValue:IdentifierNameSyntax id} &&
                    body.Params.ContainsKey(id.Identifier.ValueText) &&
                    EvalConstFuncBits(getter,[],body,1) is ConstBits result) return result;
            }
            if (call==null && TryMemberConstant(path,name,caller,out var inherited)) return inherited;
            AddError($"VFE_CLASS_CONSTANT {sm.GetFileName(field.Identifier.Location)}:{sm.GetLineNumber(field.Identifier.Location)} cannot evaluate {cls.Name}::{name}");
            return null;
        }

        // Keep expression evaluation bounded independently of the number of
        // specializations. Re-entering via a nested actual starts a fresh
        // constant evaluation, so the ordinary expression budget is insufficient.
        private long? ClassArgument(IntegralLayout layout,ExpressionSyntax? expression,ScopeContext caller,SourceManager sm)
        {
            if (expression is ScopedNameSyntax && classUseDepth<64)
            {
                ++classUseDepth;
                try { return ClassConstant(expression,caller,sm)?.Resize(layout.Width,layout.Signed).ToI64(); }
                finally { --classUseDepth; }
            }
            bool KnownWord(ExpressionSyntax operand) => DecimalArgument(operand)!=null ||
                operand is IdentifierNameSyntax id && caller.LookupWideParam(id.Identifier.ValueText) is {Width:32,IsSigned:true};
            if (expression is BinaryExpressionSyntax {Kind:SyntaxKind.AddExpression or SyntaxKind.SubtractExpression} b &&
                KnownWord(b.Left) && KnownWord(b.Right))
                return EvalConstBits(b,caller,null)?.Resize(layout.Width,layout.Signed).ToI64();
            // The cast narrows first, then its signedness controls extension
            // into the declared parameter. Never infer a new layout here.
            if (!layout.Inferred && expression is CastExpressionSyntax {Left:IntegerTypeSyntax target} cast &&
                ValueLayout(target) is { } conversion &&
                conversion.Convert(cast.Right.Expression,caller) is long converted)
                return ConstBits.FromI64(converted,conversion.Width,conversion.Signed).Resize(layout.Width,layout.Signed).ToI64();
            return layout.Convert(expression,caller) ??
                (expression != null && EvalConstBits(expression, caller, null) is ConstBits cb &&
                    (!layout.Inferred || cb.Width != 32 || cb.ToI64() >= 0)
                    ? cb.Resize(layout.Width, layout.Signed).ToI64()
                    : null);
        }

        private void RegisterValueTemplate(ClassDeclarationSyntax syntax,ScopeContext parent,SourceManager sm)
        {
            var name=syntax.Name.ValueText;
            var ports=syntax.Parameters!.Declarations;
            var cls=parent.Typedefs[name].Typespec!.GetFieldRef("Class_defn")!;
            // A required parameter has no concrete default layout. Bind
            // member dimensions and methods only at a specialized use.
            // Required record-valued parameters have no concrete body
            // until the caller supplies a packed constant. Delay looking up
            // the package type until packages have been elaborated.
            if (ports.Count==1 && ports.FirstNode is ParameterDeclarationSyntax
                {Type:NamedTypeSyntax,Declarators.Count:1} record &&
                record.Declarators.FirstNode is {Initializer:null,Dimensions.Count:0} configuration &&
                syntax.ExtendsClause==null && syntax.ImplementsClause==null &&
                syntax.Items.Items.All(item=>item is TypedefDeclarationSyntax
                    {Dimensions.Count:0,Type:IntegerTypeSyntax or StructUnionTypeSyntax}))
            {
                valueTemplates.Add(cls,new(syntax,parent,sm,configuration.Name.ValueText,null,null,Record:record));
                return;
            }
            // A local type after the value parameter is derived from it.
            // It is never another overridable argument.
            TypeAssignmentSyntax? derived=null;
            if (ports.Nodes.Count()==2 && ports.Nodes.Last() is TypeParameterDeclarationSyntax
                {Keyword.Kind:TokenKind.LocalParamKeyword,TypeRestriction:null,Declarators.Count:1} local &&
                local.Declarators.FirstNode is {Assignment.Type:IntegerTypeSyntax} declaration)
                derived=declaration;
            if ((ports.Count==1 || derived!=null) && ports.FirstNode is ParameterDeclarationSyntax width &&
                ValueLayout(width.Type) is { } layout &&
                width.Declarators.Count==1 && width.Declarators.FirstNode is { } param &&
                param.Dimensions.Count==0 && syntax.ImplementsClause==null &&
                derived?.Name.ValueText!=param.Name.ValueText &&
                syntax.Items.Items.All(item=>item is ConstraintDeclarationSyntax or ClassMethodDeclarationSyntax ||
                    item is ClassMethodPrototypeSyntax or ConstraintPrototypeSyntax ||
                    item is ClassDeclarationSyntax { Parameters: null } or ForwardTypedefDeclarationSyntax or CovergroupDeclarationSyntax ||
                    item is ParameterDeclarationStatementSyntax {Parameter:ParameterDeclarationSyntax {Keyword.Kind:TokenKind.LocalParamKeyword}} ||
                    item is TypedefDeclarationSyntax {Dimensions.Count:0,Type:IntegerTypeSyntax or StructUnionTypeSyntax or EnumTypeSyntax or NamedTypeSyntax {Name:ClassNameSyntax or ScopedNameSyntax or IdentifierNameSyntax}} ||
                    item.Kind==SyntaxKind.EmptyMember ||
                    item is ClassPropertyDeclarationSyntax { Declaration: DataDeclarationSyntax data } &&
                        data.Declarators.Nodes.All(d=>d.Name.ValueText!=param.Name.ValueText)))
            {
                var initial=ClassArgument(layout,param.Initializer?.Expr,parent,sm);
                if (param.Initializer!=null && initial==null)
                {
                    AddError($"VFE_UNSUPPORTED_CLASS_TEMPLATE {cls.File}:{cls.LineNo} invalid default for {name}");
                    return;
                }
                valueTemplates.Add(cls,new(syntax,parent,sm,param.Name.ValueText,initial,derived,layout));
                if (param.Initializer==null)
                {
                    requiredTemplates.Add(cls);
                    defaultTemplates.Add(cls);
                }
                return;
            }
            if (RegisterTypeTemplate(syntax,parent,sm,general:true)) return;
            AddError($"VFE_UNSUPPORTED_CLASS_TEMPLATE {cls.File}:{cls.LineNo} unsupported class parameter declaration or default");
        }

        // Qualified class uses select a definition in the package, but
        // actual parameter expressions still belong to the enclosing caller.
        private TypeInfo? PackageClassUse(ScopedNameSyntax path,ScopeContext caller,SourceManager sm)
        {
            if (path is not {Separator.Kind:TokenKind.DoubleColon,Left:IdentifierNameSyntax pkg,Right:ClassNameSyntax use})
                return null;
            var source=pkg.Identifier.ValueText;
            var name=use.Identifier.ValueText;
            EnsurePackageElaborated(source);
            if (pkgTypedefs.TryGetValue(source,out var types) && types.TryGetValue(name,out var type) &&
                type.Typespec?.GetFieldRef("Class_defn") is { } owner)
            {
                if (valueTemplates.TryGetValue(owner,out var template))
                    return SpecializeClass(use,template,sm,caller);
                if (typeTemplates.ContainsKey(owner) && ResolveClassUse(use,caller,sm,type) is { } applied)
                    return applied;
            }
            AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {sm.GetFileName(use.Identifier.Location)}:{sm.GetLineNumber(use.Identifier.Location)} cannot bind {source}::{name}");
            return TypeInfo.Default;
        }

        // A class alias can point at a non-default specialization. Resolve
        // relative to that definition's own type table, never the caller's.
        // A qualified lookup can walk base classes, but never the lexical
        // parent of a class. A nearer non-type also hides a base typedef.
        private TypeInfo? MemberAlias(UhdmNode owner,string key)
        {
            var queue = new Queue<UhdmNode>();
            var visited = new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
            queue.Enqueue(owner);
            while (queue.Count > 0)
            {
                var at = queue.Dequeue();
                if (!visited.Add(at) || !classEnvironments.TryGetValue(at, out var env)) continue;
                if (env.Typedefs.TryGetValue(key, out var alias)) return alias;
                if (env.Decls.ContainsKey(key) || env.Functions.ContainsKey(key) ||
                    env.Params.ContainsKey(key) || env.Enums.ContainsKey(key)) return null;
                if (at.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?
                    .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is { } baseCls)
                    queue.Enqueue(baseCls);
                if (at.GetFieldList("Attributes").Any(a => a.Name == "vfe.interface_class"))
                {
                    foreach (var cts in at.GetFieldList("Class_typespecs"))
                        if (cts.GetFieldRef("Class_defn") is { } parentIface && !ReferenceEquals(parentIface, at))
                            queue.Enqueue(parentIface);
                }
            }
            return null;
        }

        private readonly HashSet<(string,int,string)> bareClassUses=[];

        private UhdmNode? ClassReceiver(ScopedNameSyntax path,ScopeContext scope,SourceManager sm)
        {
            if (path.Separator.Kind!=TokenKind.DoubleColon ||
                path.Right is not (IdentifierNameSyntax or KeywordNameSyntax {Kind:SyntaxKind.ConstructorName}))
                return null;
            TypeInfo? owner;
            if (path.Left is ClassNameSyntax named &&
                ValueClass(scope,named.Identifier.ValueText) is { } template)
                owner=SpecializeClass(named,template,sm,scope);
            else if (path.Left is ClassNameSyntax applied &&
                scope.LookupTypedef(applied.Identifier.ValueText)?.Typespec?.GetFieldRef("Class_defn") is { } generic &&
                typeTemplates.ContainsKey(generic))
            {
                owner=ResolveClassUse(applied,scope,sm);
                if (owner==null)
                {
                    AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {sm.GetFileName(applied.Identifier.Location)}:{sm.GetLineNumber(applied.Identifier.Location)} cannot bind {generic.Name}");
                    return null;
                }
            }
            else if (path.Left is ScopedNameSyntax {Right:ClassNameSyntax} packaged)
                owner=PackageClassUse(packaged,scope,sm);
            else if (path.Left is ScopedNameSyntax {Separator.Kind:TokenKind.DoubleColon,Right:IdentifierNameSyntax child} outer)
            {
                // Resolve intermediate classes using the same inheritance
                // rules as the terminal type. Packages remain lexical.
                string key=child.Identifier.ValueText;
                if (ClassReceiver(outer,scope,sm) is { } enclosing)
                {
                    owner=MemberAlias(enclosing,key);
                    // A failed intermediate qualifier cannot become an
                    // implicit one-bit variable in ResolveDataType.
                    if (owner==null)
                        AddError($"VFE_CLASS_TYPE {sm.GetFileName(child.Identifier.Location)}:{sm.GetLineNumber(child.Identifier.Location)} cannot resolve {enclosing.Name}::{key}");
                }
                else if (outer.Left is IdentifierNameSyntax package)
                {
                    string source=package.Identifier.ValueText;
                    EnsurePackageElaborated(source);
                    if (!pkgTypedefs.TryGetValue(source,out var types) ||
                        !types.TryGetValue(key,out var imported)) return null;
                    owner=imported;
                }
                else return null;
            }
            else if (path.Left is ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax { Identifier.ValueText: "std" } } stdPath &&
                     scope.LookupTypedef("std") == null && !packages.ContainsKey("std"))
            {
                owner = stdPath.Right switch
                {
                    IdentifierNameSyntax { Identifier.ValueText: "process" } => ProcessType(),
                    IdentifierNameSyntax { Identifier.ValueText: "semaphore" } => SemaphoreType(),
                    IdentifierNameSyntax { Identifier.ValueText: "mailbox" } => MailboxType(null),
                    ClassNameSyntax { Identifier.ValueText: "mailbox" } mb => ResolveBuiltinMailbox(mb, scope, sm),
                    _ => null
                };
            }
            else if (path.Left is IdentifierNameSyntax alias)
            {
                owner = scope.LookupTypedef(alias.Identifier.ValueText) ?? alias.Identifier.ValueText switch
                {
                    "process" => ProcessType(),
                    "semaphore" => SemaphoreType(),
                    "mailbox" => MailboxType(null),
                    _ => null
                };
                // Outside a class, the bare name of a class with parameters names no class (8.25.1). An alias of it does.
                if (owner?.Typespec?.GetFieldRef("Class_defn") is { } bare && bare.Name.Split("::")[^1]==alias.Identifier.ValueText &&
                    (valueTemplates.ContainsKey(bare) || typeTemplates.ContainsKey(bare)) && !InClass(scope))
                {
                    var place=(sm.GetFileName(alias.Identifier.Location),sm.GetLineNumber(alias.Identifier.Location),bare.Name);
                    // Constants are evaluated without the source first.
                    if (place.Item2>0 && bareClassUses.Add(place))
                        AddError($"VFE_CLASS_TYPE {place.Item1}:{place.Item2} class {alias.Identifier.ValueText} has parameters, write {alias.Identifier.ValueText}#()");
                    return null;
                }
            }
            else if (path.Left is ClassNameSyntax { Identifier.ValueText: "mailbox" } bareMb && scope.LookupTypedef("mailbox") == null)
            {
                owner = ResolveBuiltinMailbox(bareMb, scope, sm);
            }
            else return null;
            var receiver=owner?.Typespec?.GetFieldRef("Class_defn");
            if (receiver!=null && requiredTemplates.Contains(receiver))
            {
                AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {receiver.File}:{receiver.LineNo} missing type argument for {receiver.Name}");
                return null;
            }
            return receiver;
        }

        // A scoped label belongs to the concrete class or one of its
        // bases. Never substitute an unrelated enum from the lexical parent.
        // Restrict dot folding to a simple handle with no receiver side effects.
        private UhdmNode? ClassLabel(ExpressionSyntax path,ScopeContext scope,UhdmNode parent,SourceManager sm)
        {
            UhdmNode? Handle(IdentifierNameSyntax id)=>
                scope.LookupDecl(id.Identifier.ValueText)?.GetFieldRef("Typespec")?
                    .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
            UhdmNode? owner;
            string name;
            switch (path)
            {
                case ScopedNameSyntax {Right:IdentifierNameSyntax member} sc:
                    owner=sc.Separator.Kind==TokenKind.DoubleColon ? ClassReceiver(sc,scope,sm)
                        : sc.Separator.Kind==TokenKind.Dot && sc.Left is IdentifierNameSyntax id ? Handle(id) : null;
                    name=member.Identifier.ValueText;
                    break;
                case MemberAccessExpressionSyntax {Left:IdentifierNameSyntax receiver} access:
                    owner=Handle(receiver);
                    name=access.Name.ValueText;
                    break;
                default: return null;
            }
            // Cyclic bases are rejected when the extends edges are installed.
            while (owner!=null && classEnvironments.TryGetValue(owner,out var env))
            {
                if (env.WideParams.TryGetValue(name,out var parameter))
                    return MakeWideOrIntConst(in parameter,path,parent,sm);
                if (env.Params.TryGetValue(name,out var number))
                {
                    var value=ConstBits.FromI64(number,32,true);
                    return MakeWideOrIntConst(in value,path,parent,sm);
                }
                if (env.Enums.TryGetValue(name,out var label))
                {
                    var bits=label.Bits;
                    return MakeWideOrIntConst(in bits,path,parent,sm);
                }
                if (env.RealParams.TryGetValue(name,out double real)) return RealConstant(real,path,parent,sm);
                if (env.StringParams.ContainsKey(name))
                    return LowerExpr(new IdentifierNameSyntax(path is ScopedNameSyntax {Right:IdentifierNameSyntax text} ? text.Identifier :
                        ((MemberAccessExpressionSyntax)path).Name),env,parent,sm);
                if (env.Decls.ContainsKey(name) || env.Functions.ContainsKey(name) ||
                    env.Typedefs.ContainsKey(name) || env.Params.ContainsKey(name)) return null;
                owner=owner.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?
                    .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn");
            }
            return null;
        }

        // The value of a string constant that a class or package names, as in `Class::NAME`.
        private string? QualifiedText(ScopedNameSyntax path,ScopeContext scope,SourceManager? sm)
        {
            if (path is not {Separator.Kind:TokenKind.DoubleColon,Right:IdentifierNameSyntax field}) return null;
            string name=field.Identifier.ValueText;
            for (var owner=sm==null ? null : ClassReceiver(path,scope,sm);owner!=null && classEnvironments.TryGetValue(owner,out var env);
                 owner=owner.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"))
            {
                if (env.StringParams.TryGetValue(name,out var text)) return text;
                if (env.Decls.ContainsKey(name) || env.Functions.ContainsKey(name) || env.Typedefs.ContainsKey(name) || env.Params.ContainsKey(name)) return null;
            }
            if (path.Left is not IdentifierNameSyntax package) return null;
            EnsurePackageElaborated(package.Identifier.ValueText);
            return pkgStringParams.TryGetValue(package.Identifier.ValueText,out var texts) ? texts.GetValueOrDefault(name) : null;
        }

        private TypeInfo? ClassMemberType(ScopedNameSyntax path,ScopeContext scope,SourceManager sm,bool emitError=true)
        {
            if (path.Right is not IdentifierNameSyntax field || ClassReceiver(path,scope,sm) is not { } cls) return null;
            // A compilation-unit record can demand a default member before
            // the regular class pass. Only instantiate typedef-only bodies
            // here. Guard self-referential aliases against re-entry.
            if (!classEnvironments.ContainsKey(cls) && valueTemplates.TryGetValue(cls,out var early) &&
                early.Default!=null && early.Syntax.Items.Items.All(item=>item is TypedefDeclarationSyntax) &&
                pendingTypeBodies.Add(cls))
            {
                try { PopulateClass(early.Syntax,early.Parent,early.Parent,early.Sm); }
                finally { pendingTypeBodies.Remove(cls); }
            }
            // Module data can reference a self-specializing alias before
            // the normal body pass. A simple type template without a base
            // already has all it needs to build these aliases and fields.
            if (!classEnvironments.ContainsKey(cls) && typeTemplates.TryGetValue(cls,out var typed) &&
                typed.Default!=null && typed.Syntax.ExtendsClause==null && typed.Syntax.ImplementsClause==null &&
                typed.Syntax.Items.Items.All(item=>item is TypedefDeclarationSyntax or ClassPropertyDeclarationSyntax) &&
                pendingTypeBodies.Add(cls))
            {
                try { PopulateClass(typed.Syntax,typed.Parent,typed.Parent,typed.Sm); }
                finally { pendingTypeBodies.Remove(cls); }
            }
            PopulateLocalClass(cls);
            if (MemberAlias(cls,field.Identifier.ValueText) is { } type) return type;
            if (emitError)
                AddError($"VFE_CLASS_TYPE {sm.GetFileName(field.Identifier.Location)}:{sm.GetLineNumber(field.Identifier.Location)} cannot resolve {cls.Name}::{field.Identifier.ValueText}");
            return emitError ? TypeInfo.Default : null;
        }

        // A parameter or a variable of a module can use a type or constant of a class that the module
        // declares, before the ordinary class pass. Each class is filled in at most once. Its methods
        // are bound later, with those of the other classes.
        private readonly Dictionary<UhdmNode,(ClassDeclarationSyntax Syntax,ScopeContext Parent,SourceManager Sm)>
            localClasses=new(ReferenceEqualityComparer.Instance);
        private ScopeContext? PopulateLocalClass(UhdmNode cls)
        {
            if (classEnvironments.ContainsKey(cls) || !localClasses.Remove(cls,out var local)) return null;
            bool ownsBatch=unitBound;
            unitBound=false;
            try { return PopulateClass(local.Syntax,local.Parent,local.Parent,local.Sm); }
            finally { unitBound=ownsBatch; }
        }
        private readonly HashSet<UhdmNode> pendingTypeBodies=new(ReferenceEqualityComparer.Instance);

        private TypeInfo SpecializeClass(ClassNameSyntax use,ValueTemplate template,SourceManager sm,ScopeContext caller)
        {
            // A member can request another specialization of this template.
            // Exact self references hit the cache, growing chains must stop.
            if (classUseDepth>=64)
            {
                AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {sm.GetFileName(use.Identifier.Location)}:{sm.GetLineNumber(use.Identifier.Location)} excessive class specialization depth");
                return TypeInfo.Default;
            }
            ++classUseDepth;
            try { return BindValueClass(use,template,sm,caller); }
            finally { --classUseDepth; }
        }

        private TypeInfo BindValueClass(ClassNameSyntax use,ValueTemplate template,SourceManager sm,ScopeContext caller)
        {
            var parent=template.Parent;
            var name=template.Syntax.Name.ValueText;
            var args=use.Parameters.Parameters;
            if (template.Record is { } parameter)
            {
                var source=args.Count==1 ? args.FirstNode switch
                {
                    OrderedParamAssignmentSyntax position=>position.Expr as IdentifierNameSyntax,
                    NamedParamAssignmentSyntax byName when byName.Name.ValueText==template.Formal
                        =>byName.Expr as IdentifierNameSyntax,
                    _=>null
                } : null;
                var expected=ResolveDataType(parameter.Type,parent,null,template.Sm);
                if (source==null || expected.Typespec is not {ObjectType:UhdmObjectType.StructTypespec} layout ||
                    !layout.GetFieldBool("VpiPacked") ||
                    caller.LookupDeclType(source.Identifier.ValueText)?.Typespec!=layout ||
                    caller.LookupWideParam(source.Identifier.ValueText) is not ConstBits data ||
                    data.Width!=expected.Width)
                {
                    AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {sm.GetFileName(use.Identifier.Location)}:{sm.GetLineNumber(use.Identifier.Location)} expected a constant of the declared packed record type for {name}");
                    return TypeInfo.Default;
                }
                // Include every bit of the record. ToI64 is insufficient
                // even if each individual field fits a host register.
                string recordKey=FormattableString.Invariant($"{name}#({data.Width}'h{data.ToHexString()})");
                if (!parent.Typedefs.TryGetValue(recordKey,out var specialized))
                {
                    DeclareClass(template.Syntax,parent,rootScope.ScopeNode!,template.Sm,recordKey);
                    PopulateClass(template.Syntax,parent,parent,template.Sm,recordKey,configuration:data);
                    specialized=parent.Typedefs[recordKey];
                }
                return specialized;
            }
            // A localparam actual is bound before entering the class. A
            // variable or absent name has no compile-time specialization.
            long? value=args.Count switch
            {
                0 => template.Default,
                1 when args.FirstNode is OrderedParamAssignmentSyntax arg => ClassArgument(template.Layout,arg.Expr,caller,sm),
                1 when args.FirstNode is NamedParamAssignmentSyntax n && n.Name.ValueText==template.Formal =>
                    ClassArgument(template.Layout,n.Expr,caller,sm),
                _ => null
            };
            if (value==null)
            {
                var invalid=db.Create(UhdmObjectType.UnsupportedTypespec);
                SetLoc(invalid,use,sm);
                AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {invalid.File}:{invalid.LineNo} expected one supported integral literal or parameter for {name}");
                return TypeInfo.Default;
            }
            if (value==template.Default) return parent.Typedefs[name];
            string key=FormattableString.Invariant($"{name}#({value})");
            if (!parent.Typedefs.TryGetValue(key,out var result))
            {
                DeclareClass(template.Syntax,parent,rootScope.ScopeNode!,template.Sm,key);
                PopulateClass(template.Syntax,parent,parent,template.Sm,key,value);
                result=parent.Typedefs[key];
            }
            return result;
        }

        // Bind bases before derived bodies even when a forward declaration
        // reverses source order. Walk iteratively so cycles cannot overflow
        // the stack. Inherited declarations retain their original owner.
        private Dictionary<string,(ClassDeclarationSyntax Syntax,SourceManager Sm)> DeclareClasses(ScopeContext root, UhdmNode design)
        {
            Dictionary<string,(ClassDeclarationSyntax Syntax,SourceManager Sm)> classes=[];
            foreach (var tree in trees)
                if (tree.Root is CompilationUnitSyntax unit)
                    foreach (var member in UnitMembers(unit, tree.SourceManager))
                        if (member is ClassDeclarationSyntax cls)
                        {
                            var name=cls.Name.ValueText;
                            if (name.Length==0) { AddUnnamedClass(cls,tree.SourceManager); continue; }
                            if (!classes.TryAdd(name,(cls,tree.SourceManager)))
                            {
                                var first=root.Typedefs[name].Typespec!.GetFieldRef("Class_defn")!;
                                AddError($"VFE_DUPLICATE_CLASS {first.File}:{first.LineNo} duplicate {name}");
                                continue;
                            }
                            DeclareClass(cls,root,design,tree.SourceManager);
                            if (cls.Parameters!=null && !RegisterTypeTemplate(cls,UnitView(cls),tree.SourceManager)) RegisterValueTemplate(cls,UnitView(cls),tree.SourceManager);
                        }
                        else if (member is CovergroupDeclarationSyntax unitCg)
                        {
                            ValidateCovergroupMembers(unitCg, tree.SourceManager);
                        }

            return classes;
        }

        // Parser recovery can leave a class without a name. It has no type to
        // register, so report it here instead of binding an empty name.
        private void AddUnnamedClass(ClassDeclarationSyntax cls,SourceManager sm)
        {
            var loc=cls.ClassKeyword.Location;
            AddError($"VFE_UNNAMED_CLASS {sm.GetFileName(loc)}:{sm.GetLineNumber(loc)} class declaration has no name");
        }

        private void ValidateCovergroupMembers(CovergroupDeclarationSyntax cg, SourceManager sm)
        {
            foreach (var m in cg.Members.Items)
            {
                if (m is FunctionDeclarationSyntax or ClassMethodDeclarationSyntax or ClassMethodPrototypeSyntax)
                {
                    var loc = m.FirstToken()?.Location ?? cg.Name.Location;
                    AddError($"VFE_COVERGROUP_METHOD {sm.GetFileName(loc)}:{sm.GetLineNumber(loc)} illegal method declaration inside covergroup {cg.Name.ValueText}");
                }
            }
        }

        // The short name lives in the enclosing module or package
        // type namespace, while the design
        // indexes all declarations for the packed model consumer.
        private Dictionary<string,(ClassDeclarationSyntax Syntax,SourceManager Sm)> DeclareScopedClasses(
            IEnumerable<MemberSyntax> members,ScopeContext scope,UhdmNode inst,SourceManager sm)
        {
            Dictionary<string,(ClassDeclarationSyntax Syntax,SourceManager Sm)> classes=[];
            foreach (var member in members)
            {
                if (member is CovergroupDeclarationSyntax cg)
                {
                    ValidateCovergroupMembers(cg, sm);
                    if (string.IsNullOrEmpty(cg.Name.ValueText)) continue;
                    WarnUncounted(cg, sm);
                    string cgName = cg.Name.ValueText;
                    if (!scope.Typedefs.ContainsKey(cgName))
                    {
                        var cgCls = db.Create(UhdmObjectType.ClassDefn);
                        cgCls.Parent = rootScope.ScopeNode ?? inst;
                        SetLoc(cgCls, cg, sm);
                        string fullCgName = scope.Is(rootScope) ? cgName : scope.HierPath + "::" + cgName;
                        cgCls.SetString("VpiName", fullCgName);
                        cgCls.SetString("VpiFullName", fullCgName);
                        classDeclarations.Add(cgCls);
                        var cgTs = db.Create(UhdmObjectType.ClassTypespec);
                        cgTs.Parent = cgCls;
                        cgTs.SetString("VpiName", fullCgName);
                        cgTs.SetRef("Class_defn", cgCls);
                        cgCls.AddListRef("Class_typespecs", cgTs);
                        UhdmNode AddStubMethod(string mname, bool isTask, bool returnsReal)
                        {
                            var m = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
                            m.Parent = cgCls;
                            SetLoc(m, cg, sm);
                            m.SetString("VpiName", mname);
                            m.SetString("VpiFullName", fullCgName + "::" + mname);
                            m.SetBool("VpiAutomatic", true);
                            if (!isTask && returnsReal)
                            {
                                var rts = db.Create(UhdmObjectType.RealTypespec);
                                rts.Parent = m;
                                var rv = db.Create(UhdmObjectType.RealVar);
                                rv.Parent = m;
                                rv.SetString("VpiName", mname);
                                rv.SetInt("VpiSize", 64);
                                rv.SetRef("Typespec", WrapRefTypespec(rts, rv));
                                m.SetRef("Return", rv);
                            }
                            var body = db.Create(UhdmObjectType.Begin);
                            body.Parent = m;
                            m.SetRef("Stmt", body);
                            cgCls.AddListRef("Task_funcs", m);
                            return m;
                        }
                        AddStubMethod("new", false, false);
                        AddStubMethod("sample", false, false);
                        AddStubMethod("start", false, false);
                        AddStubMethod("stop", false, false);
                        AddStubMethod("set_inst_name", false, false);
                        AddStubMethod("get_coverage", false, true);
                        AddStubMethod("get_inst_coverage", false, true);
                        scope.Typedefs[cgName] = new TypeInfo
                        {
                            Typespec = cgTs,
                            Width = 64,
                            IsTwoState = true,
                            VarKind = UhdmObjectType.ClassVar,
                        };
                    }
                    continue;
                }
                if (member is not ClassDeclarationSyntax cls) continue;
                var local=cls.Name.ValueText;
                if (local.Length==0) { AddUnnamedClass(cls,sm); continue; }
                if (scope.Typedefs.ContainsKey(local) || !classes.TryAdd(local,(cls,sm)))
                {
                    AddError($"VFE_DUPLICATE_CLASS {inst.File}:{sm.GetLineNumber(cls.Name.Location)} duplicate {local}");
                    continue;
                }
                DeclareClass(cls,scope,rootScope.ScopeNode!,sm);
                if (cls.Parameters!=null && !RegisterTypeTemplate(cls,scope,sm)) RegisterValueTemplate(cls,scope,sm);
                if (scope.Typedefs[local].Typespec?.GetFieldRef("Class_defn") is { } declaration &&
                    ValueClass(scope,local) is not {Default:null} && !requiredTemplates.Contains(declaration))
                    localClasses[declaration]=(cls,scope,sm);
            }
            return classes;
        }

        private void RegisterExternal(string prefix,ScopedNameSyntax path,MemberSyntax member,SourceManager sm)
        {
            string key=prefix+ExtractNameText(path);
            var location=path.Right.FirstToken()!.Location;
            string where=$"{sm.GetFileName(location)}:{sm.GetLineNumber(location)}";
            if (!externalMembers.TryAdd(key,(member,sm,where)))
                AddError($"VFE_DUPLICATE_EXTERNAL_MEMBER {where} {key}");
        }

        // Only plain, fully scoped class names are supported here.
        private static string? ExternalOwner(NameSyntax path)
        {
            while (path is ScopedNameSyntax {Separator.Kind:TokenKind.DoubleColon,Right:IdentifierNameSyntax} nested)
                path=nested.Left;
            return path is IdentifierNameSyntax root ? root.Identifier.ValueText : null;
        }

        // IEEE 1800-2023 8.24: the definition repeats the prototype's formals and types. It
        // may name the class's own types as Owner::T, add a lifetime, and leave out or repeat
        // the defaults. The signature itself is always built from the prototype.
        private bool MatchingExternalSignature(FunctionPrototypeSyntax prototype,FunctionDeclarationSyntax body,
            string owner,ScopeContext scope,SourceManager sm)
        {
            var definition=body.Prototype;
            string Text(SyntaxNode? syntax)
            {
                List<string> words=[];
                if (syntax is not null) SyntaxPrinter.VisitTokens(syntax,token=>
                {
                    if (token.Kind==TokenKind.DoubleColon && words.Count>0 && words[^1]==owner &&
                        (words.Count<2 || words[^2]!="::")) words.RemoveAt(words.Count-1);
                    else words.Add(token.RawText);
                });
                return string.Join(' ',words);
            }
            bool SameType(DataTypeSyntax? declared,DataTypeSyntax? actual)
            {
                if (Text(declared)==Text(actual)) return true;
                if (declared is not (IntegerTypeSyntax or NamedTypeSyntax) || actual is not (IntegerTypeSyntax or NamedTypeSyntax) ||
                    Text(declared).Contains('#') || Text(actual).Contains('#')) return false;
                // The same type can be written with a package name or through an alias.
                var a=ResolveDataType(declared,scope,null,sm);
                var b=ResolveDataType(actual,scope,null,sm);
                if (a.Typespec is null || b.Typespec is null || a.AliasKind!=b.AliasKind) return false;
                return ReferenceEquals(a.Typespec,b.Typespec) || a.AliasKind is null && a.VarKind==b.VarKind && a.Width==b.Width &&
                    a.IsSigned==b.IsSigned && a.Typespec.ObjectType==b.Typespec.ObjectType && IsIntegralTypespec(a.Typespec) &&
                    a.Typespec.ObjectType!=UhdmObjectType.EnumTypespec && a.Left==b.Left && a.Right==b.Right &&
                    (a.PackedDims ?? []).SequenceEqual(b.PackedDims ?? []);
            }
            static bool Omitted(DataTypeSyntax? type)=>type is null or ImplicitTypeSyntax {Signing.IsEmpty:true,Dimensions.Count:0};
            // A formal without a direction or type takes them from the one before it.
            static List<(TokenKind Direction,bool Const,DataTypeSyntax? Type,DeclaratorSyntax Name)>? Formals(FunctionPrototypeSyntax signature)
            {
                List<(TokenKind,bool,DataTypeSyntax?,DeclaratorSyntax)> formals=[];
                var direction=TokenKind.InputKeyword;
                bool isConst=false;
                DataTypeSyntax? type=null;
                foreach (var port in signature.PortList?.Ports.Nodes ?? [])
                {
                    if (port is not FunctionPortSyntax {StaticKeyword.IsEmpty:true} formal) return null;
                    if (!formal.Direction.IsEmpty) (direction,isConst)=(formal.Direction.Kind,!formal.ConstKeyword.IsEmpty);
                    if (!Omitted(formal.DataType) || !formal.Direction.IsEmpty) type=Omitted(formal.DataType) ? null : formal.DataType;
                    formals.Add((direction,isConst,type,formal.Declarator));
                }
                return formals;
            }
            if (prototype.Keyword.Kind!=definition.Keyword.Kind ||
                prototype.Lifetime.Kind==TokenKind.StaticKeyword || definition.Lifetime.Kind==TokenKind.StaticKeyword ||
                prototype.Specifiers.Count!=0 || definition.Specifiers.Count!=0 ||
                !SameType(prototype.ReturnType,definition.ReturnType) ||
                Formals(prototype) is not { } expected || Formals(definition) is not { } supplied || expected.Count!=supplied.Count) return false;
            for (int i=0;i<expected.Count;i++)
            {
                var (a,b)=(expected[i],supplied[i]);
                if (a.Name.Name.ValueText!=b.Name.Name.ValueText || a.Direction!=b.Direction || a.Const!=b.Const || !SameType(a.Type,b.Type) ||
                    !a.Name.Dimensions.Items.Select(Text).SequenceEqual(b.Name.Dimensions.Items.Select(Text)) ||
                    b.Name.Initializer is { } repeated && (a.Name.Initializer is null || Text(repeated.Expr)!=Text(a.Name.Initializer.Expr))) return false;
            }
            return true;
        }

        // Named arguments, and patterns whose fields need a type, are matched to the formals
        // of the constructor, and defaults that name something are evaluated where the constructor
        // is declared. Returns false when the arguments can be lowered in order.
        private bool BindConstructor(UhdmNode call,UhdmNode? owner,ArgumentListSyntax? arguments,ScopeContext scope,SourceManager sm)
        {
            if (owner?.GetFieldList("Task_funcs").FirstOrDefault(f=>f.Name=="new") is not { } constructor) return false;
            var actuals=arguments?.Parameters.Nodes.ToList() ?? [];
            bool named=actuals.Any(a=>a is NamedArgumentSyntax);
            EnsureFunctionSignature(constructor);
            if (!named && !actuals.Any(a=>a is OrderedArgumentSyntax {Expr: { } value} &&
                UnwrapPropExpr(value) is AssignmentPatternExpressionSyntax {Type:null}) &&
                !constructor.GetFieldList("Io_decls").Skip(actuals.Count(a=>a is OrderedArgumentSyntax))
                    .Any(formal=>formalDefaultAst.ContainsKey(formal) && !IsLiteral(formal.GetFieldRef("Expr")))) return false;
            if (!named && constructor.GetFieldList("Io_decls").Any(associativeKeys.ContainsKey)) return false;
            BindCallArguments(call,constructor,arguments,scope,sm);
            return true;
        }

        // The call can only be the first statement of the constructor.
        private static bool CallsBaseConstructor(ClassDeclarationSyntax syntax) => syntax.Items.Items.OfType<ClassMethodDeclarationSyntax>()
            .Any(m=>ExtractNameText(m.Declaration.Prototype.Name)=="new" && m.Declaration.Items.Items.Any(i=>i is ExpressionStatementSyntax
                {Expr:NewClassExpressionSyntax {ScopedNew:ScopedNameSyntax {Left.Kind:SyntaxKind.SuperHandle}}}));

        // Whether a value is made of constants only, so that it means the same in every scope.
        private static bool IsLiteral(UhdmNode? value) => value?.ObjectType==UhdmObjectType.Constant ||
            value?.ObjectType==UhdmObjectType.Operation && value.GetFieldList("Operands").All(IsLiteral);

        private void PopulateClasses(ScopeContext root,Dictionary<string,(ClassDeclarationSyntax Syntax,SourceManager Sm)> classes)
        {
            // A lazy package import or a module can introduce another group
            // after the unit body pass. Register the entire group before
            // resolving calls through forward-declared sibling classes.
            bool ownsBatch=unitBound;
            if (ownsBatch) unitBound=false;
            try { DeclareClassMembers(root,classes); }
            finally { if (ownsBatch) unitBound=true; }
            if (ownsBatch) BindClassBodies();
        }

        // Nested classes whose base had no members yet when they were filled in.
        private readonly List<(ScopeContext Scope,UhdmNode Base,ScopeContext Lexical)> lateBases=[];

        // A base's lexical parent is not necessarily a base. Follow actual extends edges for
        // inheritance and then resume lookup in the enclosing scope.
        private ScopeContext InheritedMembers(UhdmNode baseClass,ScopeContext lexical)
        {
            var members=new ScopeContext { Parent=lexical,ScopeNode=baseClass,HierPath=baseClass.Name };
            for (var at=baseClass; at!=null && classEnvironments.TryGetValue(at,out var env);
                at=at.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?
                    .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"))
            {
                // The shape or the constant belongs to its declaration, so it goes in only together with that.
                void Add<T>(ScopeMap<T> from,ScopeMap<T> to) { foreach (var (key,value) in from) if (!members.Decls.ContainsKey(key)) to.TryAdd(key,value); }
                Add(env.ArrayDims,members.ArrayDims);
                Add(env.Params,members.Params);
                Add(env.WideParams,members.WideParams);
                Add(env.StringParams,members.StringParams);
                Add(env.ParamPackedDims,members.ParamPackedDims);
                Add(env.ConstArrays,members.ConstArrays);
                Add(env.TextArrays,members.TextArrays);
                Add(env.FormatParams,members.FormatParams);
                foreach (var (key,value) in env.Decls) members.Decls.TryAdd(key,value);
                foreach (var (key,value) in env.DeclTypes) members.DeclTypes.TryAdd(key,value);
                foreach (var (key,value) in env.Functions) members.Functions.TryAdd(key,value);
                foreach (var (key,value) in env.Typedefs) members.Typedefs.TryAdd(key,value);
                foreach (var (key,value) in env.Enums) members.Enums.TryAdd(key,value);
            }
            return members;
        }

        private bool bindingBodies;
        private void BindClassBodies()
        {
            // Binding a method can import a package or specialize a class, which
            // adds more methods. The outer loop reaches those too.
            if (bindingBodies || populateDepth!=0) return;
            bindingBodies=true;
            try
            {
                foreach (var (derived,source,lexical) in lateBases)
                    derived.Parent=InheritedMembers(source,lexical);
                lateBases.Clear();
                while (true)
                {
                    if (classInitializers.TryDequeue(out var initial)) initial();
                    else if (classBodies.TryDequeue(out var body)) ElaborateFunctionBody(body.Item1,body.Item2,body.Item3);
                    else break;
                }
            }
            finally { bindingBodies=false; }
        }

        // Scopes of the classes whose members are complete or being added. A class can need a
        // specialization that derives from the class itself, such as a field of type box#(T).
        private readonly Dictionary<UhdmNode,ScopeContext> openEnvironments=new(ReferenceEqualityComparer.Instance);

        // Classes of the current group that nothing has needed yet.
        private readonly Dictionary<UhdmNode,(ClassDeclarationSyntax Syntax,ScopeContext Root,SourceManager Sm)> waitingClasses=new(ReferenceEqualityComparer.Instance);

        // Scopes of derived classes whose base has no members yet, by base. An alias in a package
        // can specialize a class before the package's own classes are read.
        private readonly Dictionary<UhdmNode,List<ScopeContext>> orphanScopes=new(ReferenceEqualityComparer.Instance);

        private ScopeContext? BaseEnvironment(UhdmNode cls)
        {
            if (openEnvironments.TryGetValue(cls,out var scope)) return scope;
            return waitingClasses.Remove(cls,out var info) ? PopulateClass(info.Syntax,info.Root,info.Root,info.Sm) : PopulateLocalClass(cls);
        }

        private void DeclareClassMembers(ScopeContext root,Dictionary<string,(ClassDeclarationSyntax Syntax,SourceManager Sm)> classes)
        {
            Dictionary<string,ScopeContext> scopes=[];
            foreach (var (name,(syntax,sm)) in classes)
                if (ValueClass(root,name) is not {Default:null} && root.Typedefs[name].Typespec!.GetFieldRef("Class_defn") is { } declared &&
                    !requiredTemplates.Contains(declared)) waitingClasses[declared]=(syntax,root,sm);
            foreach (var name in classes.Keys)
            {
                if (scopes.ContainsKey(name)) continue;
                if (ValueClass(root,name) is {Default:null})
                    continue;
                Stack<string> chain=[];
                HashSet<string> path=[];
                string current=name;
                ScopeContext inherited=root;
                while (classes.TryGetValue(current,out var info))
                {
                    // A required formal has no body until bound. The derived
                    // scope resolves the applied base after binding its formals.
                    if (requiredTemplates.Contains(root.Typedefs[current].Typespec!.GetFieldRef("Class_defn")!)) break;
                    if (scopes.TryGetValue(current,out var ready)) { inherited=ready; break; }
                    if (!path.Add(current))
                    {
                        var node=root.Typedefs[current].Typespec!.GetFieldRef("Class_defn")!;
                        AddError($"VFE_INHERITANCE_CYCLE {node.File}:{node.LineNo} cyclic base for {current}");
                        return;
                    }
                    chain.Push(current);
                    if (info.Syntax.ExtendsClause is not { } ext) break;
                    current=BaseKey(ext.BaseName);
                }
                while (chain.TryPop(out var next))
                {
                    var (syntax,sm)=classes[next];
                    var declaration=root.Typedefs[next].Typespec!.GetFieldRef("Class_defn")!;
                    localClasses.Remove(declaration);
                    waitingClasses.Remove(declaration);
                    inherited=classEnvironments.TryGetValue(declaration,out var readyScope)
                        ? readyScope : PopulateClass(syntax,root,inherited,sm);
                    scopes.Add(next,inherited);
                }
            }
        }

        // Keep defaults and specializations in the database for tooling.
        // Only publish those reached by the executable design.
        private readonly List<UhdmNode> classDeclarations=[];
        private readonly HashSet<UhdmNode> defaultTemplates=new(ReferenceEqualityComparer.Instance);

        private readonly HashSet<UhdmNode> requiredTemplates=new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<UhdmNode, List<string>> deferredClassErrors=new(ReferenceEqualityComparer.Instance);

        private void AddClassError(UhdmNode cls, string message)
        {
            if (defaultTemplates.Contains(cls))
            {
                if (!deferredClassErrors.TryGetValue(cls, out var list))
                    deferredClassErrors[cls] = list = [];
                list.Add(message);
                return;
            }
            AddError(message);
        }

        private void PublishClasses(UhdmNode design)
        {
            if (defaultTemplates.Count!=0)
            {
                // Walk before publishing AllClasses, otherwise the index
                // itself makes every default artificially reachable. Follow
                // parent edges too: a static call can point directly to a
                // method without any variable of its declaring class.
                var seen=new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
                var pending=new Stack<UhdmNode>();
                pending.Push(design);
                foreach (var cls in classDeclarations)
                    if (!defaultTemplates.Contains(cls)) pending.Push(cls);
                while (pending.TryPop(out var node) && defaultTemplates.Count!=0)
                {
                    if (!seen.Add(node)) continue;
                    if (requiredTemplates.Contains(node))
                        AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {node.File}:{node.LineNo} missing type argument for {node.Name}");
                    defaultTemplates.Remove(node);
                    if (node.Parent!=null) pending.Push(node.Parent);
                    foreach (ref readonly var slot in node.SetSlots)
                        if (slot.Ref is UhdmNode link) pending.Push(link);
                        else if (slot.Ref is List<UhdmNode> list)
                            foreach (var child in list) pending.Push(child);
                }
            }
            ResolveGeneralConstraints();
            ReportRandomizedRules();
            MarkStaticStorage();
            foreach (var cls in classDeclarations)
            {
                if (defaultTemplates.Contains(cls)) continue;
                if (deferredClassErrors.TryGetValue(cls, out var errs))
                    foreach (var err in errs) AddError(err);
                design.AddListRef("AllClasses",cls);
            }
        }

        // Preserve the identity chain from each class variable to a shared
        // ClassTypespec and ClassDefn. A packed handle is not a logic vector.
        private void DeclareClass(ClassDeclarationSyntax syntax, ScopeContext parent, UhdmNode design, SourceManager sm, string? specialization=null)
        {
            string key=specialization ?? syntax.Name.ValueText;
            string name=parent.Is(rootScope) ? key : parent.HierPath+"::"+key;
            var cls=db.Create(UhdmObjectType.ClassDefn);
            cls.Parent=parent.ScopeNode ?? design;
            SetLoc(cls,syntax,sm);
            cls.SetString("VpiName",name);
            cls.SetString("VpiFullName",name);
            classDeclarations.Add(cls);
            // Building an unused default can itself instantiate other classes.
            // Neither edge of that cycle is an executable root. An actual
            // variable, base or static call will reach the application below.
            if (specialization!=null) defaultTemplates.Add(cls);
            // Mark a contract when registering its name so references to
            // a later declaration resolve without order-dependent lookup.
            if (syntax.VirtualOrInterface.Kind==TokenKind.InterfaceKeyword)
            {
                var marker=db.Create(UhdmObjectType.Attribute);
                marker.Parent=cls;
                marker.SetString("VpiName","vfe.interface_class");
                marker.SetString("VpiValue","1");
                cls.AddListRef("Attributes",marker);
            }
            var ts=db.Create(UhdmObjectType.ClassTypespec);
            ts.Parent=cls;
            ts.SetString("VpiName",name);
            ts.SetRef("Class_defn",cls);
            cls.AddListRef("Class_typespecs",ts);
            parent.Typedefs[key]=new TypeInfo { Typespec=ts, Width=64, IsTwoState=true, VarKind=UhdmObjectType.ClassVar };
        }

        // Every derived class walks its whole ancestry, so the walk reuses its collections.
        private readonly HashSet<UhdmNode> ancestrySeen=new(ReferenceEqualityComparer.Instance);
        private readonly Stack<UhdmNode> ancestryWork=new();

        /// <summary>Whether <paramref name="goal"/> is <paramref name="source"/> or one of its ancestors.</summary>
        private bool Reaches(UhdmNode source,UhdmNode goal)
        {
            ancestrySeen.Clear();
            ancestryWork.Clear();
            ancestryWork.Push(source);
            while (ancestryWork.TryPop(out var node))
            {
                if (node==goal) return true;
                if (!ancestrySeen.Add(node)) continue;
                if (node.GetFieldRef("Extends")?.GetFieldRef("Class_typespec")?
                    .GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn") is { } inheritedClass)
                    ancestryWork.Push(inheritedClass);
                var edges=node.GetFieldList("Class_typespecs");
                for (int i=0;i<edges.Count;i++)
                    if (edges[i].GetFieldRef("Class_defn") is { } next) ancestryWork.Push(next);
            }
            return false;
        }

        // The methods of a class can use members of any class that is being populated, such as
        // its own base. Bind them once the outermost class and everything it needs is complete.
        private int populateDepth;
        private ScopeContext PopulateClass(ClassDeclarationSyntax syntax, ScopeContext parent, ScopeContext inherited, SourceManager sm,
            string? specialization=null,long? argument=null,TypeInfo? typeArgument=null,ConstBits? configuration=null,bool nestedDeclaration=false)
        {
            ScopeContext scope;
            if (inherited==rootScope) inherited=UnitView(syntax);
            if (parent==rootScope) parent=UnitView(syntax);
            ++populateDepth;
            try { scope=PopulateClassMembers(syntax,parent,inherited,sm,specialization,argument,typeArgument,configuration,nestedDeclaration); }
            finally { --populateDepth; }
            if (unitBound && populateDepth==0) BindClassBodies();
            return scope;
        }

        private ScopeContext PopulateClassMembers(ClassDeclarationSyntax syntax, ScopeContext parent, ScopeContext inherited, SourceManager sm,
            string? specialization,long? argument,TypeInfo? typeArgument,ConstBits? configuration,bool nestedDeclaration)
        {
            var keyName=specialization ?? syntax.Name.ValueText;
            var cls=parent.Typedefs[keyName].Typespec!.GetFieldRef("Class_defn")!;
            bool abstractClass=syntax.VirtualOrInterface.Kind==TokenKind.VirtualKeyword;
            cls.SetBool("VpiVirtual",abstractClass || syntax.VirtualOrInterface.Kind==TokenKind.InterfaceKeyword);
            HashSet<string> obligations=new(StringComparer.Ordinal);
            var name=cls.Name;
            var scope=new ScopeContext { ScopeNode=cls, Parent=inherited, HierPath=name };
            openEnvironments[cls]=scope;
            if (orphanScopes.Remove(cls,out var orphans))
                foreach (var orphan in orphans) orphan.Parent=scope;
            var template=syntax.Parameters==null ? null : ValueClass(parent,syntax.Name.ValueText);
            if (template!=null &&
                template.Record is { } recordFormal && configuration is ConstBits packed)
            {
                // Reuse the module parameter path for field extraction,
                // signedness, full-width values and emitted UHDM links.
                EmitParameter(scope,cls,recordFormal.Type,recordFormal.Declarators.FirstNode!,template.Formal,
                    packed.ToI64(),false,true,sm,packed);
            }
            else if (template!=null)
            {
                if ((argument ?? template.Default) is not long actual)
                {
                    AddError($"VFE_UNSUPPORTED_CLASS_ARGUMENT {cls.File}:{cls.LineNo} missing required argument for {name}");
                    return scope;
                }
                var port=(ParameterDeclarationSyntax)template.Syntax.Parameters!.Declarations.FirstNode!;
                if (port.Type is ImplicitTypeSyntax) scope.Params[template.Formal]=actual;
                else EmitParameter(scope,cls,port.Type,port.Declarators.FirstNode!,template.Formal,actual,false,
                    argument.HasValue,sm,ConstBits.FromI64(actual,template.Layout.Width,template.Layout.Signed));
                if (template.Derived is { } derived)
                    EmitTypeParameter(scope,cls,derived,derived.Name.ValueText,
                        ResolveDataType(derived.Assignment!.Type,scope,cls,sm),true,sm);
            }
            List<MemberSyntax> generalParameters=[];
            if (typeTemplates.TryGetValue(cls,out var typeTemplate) && typeTemplate.Vector is { } formals)
            {
                if (!boundVectors.TryGetValue(cls,out var bound))
                {
                    bound=TypeArguments(typeTemplate,null,parent,sm);
                    if (bound==null)
                    {
                        AddClassError(cls,$"VFE_UNSUPPORTED_CLASS_ARGUMENT {cls.File}:{cls.LineNo} invalid type defaults for {name}");
                        return scope;
                    }
                    boundVectors.Add(cls,bound);
                }
                // The base class and the members have to find the values and their parts.
                var general=formals.Where(f=>f.IsGeneral).Select(f=>f.Name).ToHashSet(StringComparer.Ordinal);
                bool Needed(string part)=>part.Contains('#') || general.Contains(part);
                foreach (var (part,number) in bound.Names.Params) if (Needed(part)) scope.Params[part]=number;
                foreach (var (part,bits) in bound.Names.WideParams) if (Needed(part)) scope.WideParams[part]=bits;
                foreach (var (part,characters) in bound.Names.StringParams) if (Needed(part)) scope.StringParams[part]=characters;
                foreach (var (part,number) in bound.Names.RealParams) if (Needed(part)) scope.RealParams[part]=number;
                foreach (var (part,elements) in bound.Names.ConstArrays) if (Needed(part)) scope.ConstArrays[part]=elements;
                foreach (var (part,constant) in bound.Names.StoredConstants) if (Needed(part)) scope.StoredConstants[part]=constant with {Scope=scope};
                for (int i=0;i<formals.Length;i++)
                {
                    var port=formals[i];
                    var actual=bound.Values[i];
                    if (actual.General is { } member)
                    {
                        generalParameters.Add(new ParameterDeclarationStatementSyntax(default,member,default));
                        continue;
                    }
                    if (actual.Type is { } type)
                        EmitTypeParameter(scope,cls,port.Type!,port.Name,type,false,sm);
                    else if (actual.StrValue is { } sv)
                    {
                        EmitTextParameter(scope,cls,port.Value!,port.Name,sv,sm);
                    }
                    else
                    {
                        var bits=actual.Value!.Value;
                        EmitParameter(scope,cls,port.DataType,port.Value!,port.Name,bits.ToI64(),false,actual.Supplied,sm,bits);
                    }
                }
            }
            else if (typeTemplate!=null)
            {
                // Resolve the alias in the declaration scope. Do not let an
                // unknown or unsupported default enter general type recovery.
                if (typeArgument==null && typeTemplate.Default is NamedTypeSyntax named)
                {
                    if (parent.LookupTypedef(ExtractNameText(named.Name)) is not {AliasKind:null} declared ||
                        DescribeArgument(declared,typeTemplate) is null)
                    {
                        AddClassError(cls,$"VFE_UNSUPPORTED_CLASS_ARGUMENT {cls.File}:{cls.LineNo} invalid default {ExtractNameText(named.Name)} for {name}");
                        return scope;
                    }
                    typeArgument=declared;
                }
                EmitTypeParameter(scope,cls,typeTemplate.Formal!,typeTemplate.Formal!.Name.ValueText,
                    typeArgument ?? ResolveDataType(typeTemplate.Default!,parent,cls,sm),false,sm);
            }
            bool contract=syntax.VirtualOrInterface.Kind==TokenKind.InterfaceKeyword;
            bool complete=syntax.Parameters==null || template!=null || typeTemplate!=null;
            if (syntax.ImplementsClause is { } edges)
            {
                var seen=new HashSet<UhdmNode>(ReferenceEqualityComparer.Instance);
                foreach (var edge in edges.Interfaces.Nodes)
                {
                    var edgeResolved = edge switch
                    {
                        ScopedNameSyntax scEdge => ClassMemberType(scEdge, scope, sm) ?? QualifiedType(scEdge),
                        ClassNameSyntax cnEdge => ValueClass(parent, BaseKey(cnEdge)) is { } vcEdge
                            ? SpecializeClass(cnEdge, vcEdge, sm, scope)
                            : ResolveClassUse(cnEdge, scope, sm),
                        IdentifierNameSyntax => parent.LookupTypedef(BaseKey(edge)),
                        _ => null
                    };
                    var link=edgeResolved?.Typespec;
                    var target=link?.GetFieldRef("Class_defn");
                    if (link?.ObjectType!=UhdmObjectType.ClassTypespec || target==null || !seen.Add(target) ||
                        !target.GetFieldList("Attributes").Any(a=>a.Name=="vfe.interface_class") ||
                        edges.Keyword.Kind!=(contract ? TokenKind.ExtendsKeyword:TokenKind.ImplementsKeyword) ||
                        Reaches(target,cls))
                    {
                        AddError($"VFE_INVALID_INTERFACE {cls.File}:{cls.LineNo} {name} invalid parent {BaseKey(edge)}");
                        complete=false;
                        continue;
                    }
                    cls.AddListRef("Class_typespecs",link);
                    if (contract && classEnvironments.TryGetValue(target, out var parentEnv))
                    {
                        foreach (var (tk, tv) in parentEnv.Typedefs) scope.Typedefs.TryAdd(tk, tv);
                        foreach (var (pk, pv) in parentEnv.Params) scope.Params.TryAdd(pk, pv);
                        foreach (var (ek, ev) in parentEnv.Enums) scope.Enums.TryAdd(ek, ev);
                    }
                    // Older readers follow Extends to the first contract.
                    // Keep every parent in Class_typespecs for diamonds.
                    if (contract && seen.Count==1)
                    {
                        var first=db.Create(UhdmObjectType.Extends);
                        first.Parent=cls;
                        SetLoc(first,edge,sm);
                        first.SetRef("Class_typespec",WrapRefTypespec(link,first));
                        cls.SetRef("Extends",first);
                    }
                }
            }
            if (syntax.ExtendsClause is { } clause)
            {
                var baseName=BaseKey(clause.BaseName);
                // The derived formal is already bound here. A bare parent
                // lookup would incorrectly reuse the base's default layout.
                // An unqualified base can itself be a type formal. Look
                // only at bindings introduced by this declaration before
                // falling back to the lexical type namespace.
                TypeInfo? formalBase=clause.BaseName is IdentifierNameSyntax &&
                    scope.Typedefs.TryGetValue(baseName,out var selected) ? selected : null;
                var lexical=nestedDeclaration ? inherited : parent;
                var valueBase=formalBase==null ? ValueClass(lexical,baseName) : null;
                // A nested derived declaration may have the same short name
                // as its base. Select the base through its enclosing owner.
                var qualifiedBase=clause.BaseName as ScopedNameSyntax;
                var resolved=qualifiedBase!=null ? ClassMemberType(qualifiedBase,scope,sm) ?? QualifiedType(qualifiedBase)
                    : clause.BaseName is ClassNameSyntax use
                    ? valueBase!=null ? SpecializeClass(use,valueBase,sm,scope) : ResolveClassUse(use,scope,sm)
                    : formalBase ?? lexical.LookupTypedef(baseName);
                if (clause.DefaultedArg!=null || baseName==name ||
                    resolved?.Typespec is not { ObjectType: UhdmObjectType.ClassTypespec } baseType ||
                    baseType.GetFieldRef("Class_defn") is not { } ancestor || requiredTemplates.Contains(ancestor) ||
                    Reaches(ancestor,cls) || ancestor.GetFieldList("Attributes").Any(a=>a.Name=="vfe.interface_class")==true)
                {
                    AddClassError(cls,$"VFE_UNSUPPORTED_CLASS_BASE {cls.File}:{cls.LineNo} {name} extends {baseName}");
                    complete=false;
                }
                else
                {
                    if (baseType.GetFieldRef("Class_defn") is { } source)
                        foreach (var entry in source.GetFieldList("Attributes"))
                            if (entry.Name=="vfe.pure_constraint.1") obligations.Add(entry.GetFieldString("VpiValue"));
                    if (baseType.GetFieldRef("Class_defn") is { } baseClass &&
                        BaseEnvironment(baseClass) is { } body && (inherited==parent || nestedDeclaration || qualifiedBase!=null || formalBase!=null || valueBase!=null || typeTemplates.ContainsKey(baseClass)))
                    {
                        // A specialization supplies its own member types. For
                        // imported bases, keep the derived lexical namespace.
                        if (!nestedDeclaration && qualifiedBase==null &&
                            (body.Parent==parent || inherited.ScopeNode?.ObjectType==UhdmObjectType.ClassDefn))
                            scope.Parent=body;
                        else
                        {
                            scope.Parent=InheritedMembers(baseClass,lexical);
                        }
                    }
                    else if (inherited==parent && !nestedDeclaration && qualifiedBase==null &&
                        baseType.GetFieldRef("Class_defn") is { } later && !openEnvironments.ContainsKey(later))
                    {
                        if (!orphanScopes.TryGetValue(later,out var waiting)) orphanScopes[later]=waiting=[];
                        waiting.Add(scope);
                    }
                    else if (nestedDeclaration && baseType.GetFieldRef("Class_defn") is { } pending)
                        lateBases.Add((scope,pending,lexical));
                    var ext=db.Create(UhdmObjectType.Extends);
                    ext.Parent=cls;
                    SetLoc(ext,clause,sm);
                    ext.SetRef("Class_typespec",WrapRefTypespec(baseType,ext));
                    // Base constructor inputs live on the inheritance edge,
                    // independently of each allocator's own argument list.
                    // Without arguments and a call of super.new(), that call is implied.
                    if (baseType.GetFieldRef("Class_defn") is { } supplied && (clause.Arguments!=null || !CallsBaseConstructor(syntax)))
                        classInitializers.Enqueue(()=>
                        {
                            if (BindConstructor(ext,supplied,clause.Arguments,scope,sm) || clause.Arguments==null) return;
                            foreach (var item in clause.Arguments.Parameters.Nodes)   // values in order, with no default to fill in
                                if (item is OrderedArgumentSyntax baseArg && UnwrapPropExpr(baseArg.Expr) is { } value)
                                    ext.AddListRef("Arguments",LowerExpr(value,scope,ext,sm));
                                else
                                    AddError($"VFE_UNSUPPORTED_CLASS_NEW {ext.File}:{ext.LineNo} positional base arguments required");
                        });
                    cls.SetRef("Extends",ext);
                }
            }
            // Nested declarations occupy the enclosing type namespace.
            // Fully qualified identities prevent collisions across owners.
            foreach (var item in syntax.Items.Items)
                if (item is ClassDeclarationSyntax nested)
                {
                    string local=nested.Name.ValueText;
                    if (local.Length==0) { AddUnnamedClass(nested,sm); continue; }
                    string qualified=name+"::"+local;
                    if (nested.Parameters!=null || scope.Typedefs.ContainsKey(local) || rootScope.Typedefs.ContainsKey(qualified))
                    {
                        AddError($"VFE_UNSUPPORTED_NESTED_CLASS {cls.File}:{cls.LineNo} {qualified}");
                        continue;
                    }
                    DeclareClass(nested,rootScope,rootScope.ScopeNode!,sm,qualified);
                    scope.Typedefs[local]=rootScope.Typedefs[qualified];
                }
            // Keep every solve edge together with the factors that determine
            // its feasible prefixes. Weighted and unweighted draws differ.
            var rules=syntax.Items.Items.OfType<ConstraintDeclarationSyntax>().ToArray();
            bool wordPredicates=rules.Any(r=>r.Block.Items.Items.Any(i=>i is ExpressionConstraintSyntax
                {Expr:BinaryExpressionSyntax {Left:BinaryExpressionSyntax {Kind:SyntaxKind.PowerExpression,
                    Left:IdentifierNameSyntax} p}} && (DecimalArgument(p.Right)!=null || p.Right is IntegerVectorExpressionSyntax)));
            bool hasOrder=rules.Any(r=>r.Block.Items.Items.Any(i=>i is SolveBeforeConstraintSyntax));
            bool ordered=hasOrder && rules.Any(r=>r.Block.Items.Items.Any(i=>i is ExpressionConstraintSyntax {Expr:ExpressionOrDistSyntax}));
            // Queue projections also have solve edges. Select the bounded
            // scalar representation once, before visiting any clause.
            bool ranked=hasOrder && !ordered && syntax.Items.Items.OfType<ClassPropertyDeclarationSyntax>()
                .All(p=>p.Declaration is DataDeclarationSyntax {Type.Kind:SyntaxKind.BitType} d &&
                    d.Declarators.Nodes.All(decl=>decl.Dimensions.Count==0));
            if (ordered) orderedClasses.Add(cls);
            // A plain prototype, a pure declaration and a body all
            // occupy the same local constraint name.
            HashSet<string> constraintNames=new(StringComparer.Ordinal);
            UhdmNode EmptyRule()
            {
                var empty=db.Create(UhdmObjectType.Constraint);
                empty.Parent=cls;
                empty.SetBool("VpiIsConstraintEnabled",true);
                var marker=db.Create(UhdmObjectType.Attribute);
                marker.Parent=empty;
                marker.SetString("VpiName","vfe.empty_constraint.1");
                empty.AddListRef("Attributes",marker);
                return empty;
            }
            List<FunctionDeclarationSyntax> methods=[];
            List<(FunctionDeclarationSyntax Fd, SourceManager Sm)> bodyMethods=[];
            // Verilator permits a later class localparam to size a member.
            // Bind these before property layouts, then resolve constraints
            // after all property and method signatures. Each pass is stable.
            // A parameter and a type can each be built from the one declared before it.
            var members=syntax.Items.Items.OrderBy(item=>item switch
            {
                ParameterDeclarationStatementSyntax or TypedefDeclarationSyntax=>0,
                ConstraintDeclarationSyntax or ConstraintPrototypeSyntax=>3,
                _=>2
            }).ToList();
            members.InsertRange(0,generalParameters);
            for (int position=0;position<members.Count;position++)
            {
                var member=members[position];
                if (member.Kind==SyntaxKind.EmptyMember) continue;
                if (member is CovergroupDeclarationSyntax cgMem) { ValidateCovergroupMembers(cgMem, sm); WarnUncounted(cgMem, sm); continue; }
                if (member is ForwardTypedefDeclarationSyntax) continue;
                if (member is ClassDeclarationSyntax nested)
                {
                    var local=nested.Name.ValueText;
                    if (scope.Typedefs.ContainsKey(local))
                        PopulateClass(nested,rootScope,scope,sm,name+"::"+local,nestedDeclaration:true);
                    // The name of a covergroup is its variable and, before ::, its type as well.
                    if (local.StartsWith(EmbeddedPrefix,StringComparison.Ordinal) && scope.Typedefs.TryGetValue(local,out var covered))
                    {
                        scope.Typedefs.TryAdd(local[EmbeddedPrefix.Length..],covered);
                        // So are the names of its coverpoints and crosses.
                        if (covered.Typespec?.GetFieldRef("Class_defn") is { } groupClass && classEnvironments.TryGetValue(groupClass,out var inside))
                            foreach (var (item,itemType) in inside.DeclTypes)
                                if (itemType.Typespec?.ObjectType==UhdmObjectType.ClassTypespec) inside.Typedefs.TryAdd(item,itemType);
                    }
                    continue;
                }
                if (member is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax mixed } &&
                    SplitConstantArrays(mixed,scope,cls,sm) is { Count:>0 } parts)
                {
                    members.InsertRange(position+1,parts);
                    continue;
                }
                if (member is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax p } &&
                    p.Keyword.Kind==TokenKind.LocalParamKeyword && p.Type is not ImplicitTypeSyntax && ValueLayout(p.Type) is {Width:32,Signed:true} localLayout)
                {
                    foreach (var decl in p.Declarators.Nodes)
                    {
                        // Only already-bound parameters in this class can
                        // supply a local value. Never capture a parent name.
                        var expr=decl.Initializer?.Expr;
                        if (decl.Dimensions.Count==0 &&
                            (expr is not IdentifierNameSyntax id || scope.Params.ContainsKey(id.Identifier.ValueText)) &&
                            ClassArgument(localLayout,expr,scope,sm) is long value &&
                            !scope.Params.ContainsKey(decl.Name.ValueText))
                            EmitParameter(scope,cls,p.Type,decl,decl.Name.ValueText,value,true,false,sm);
                        else complete=false;
                    }
                    continue;
                }
                // In a class body `parameter` means the same as `localparam` (6.20.4).
                if (member is ParameterDeclarationStatementSyntax { Parameter: ParameterDeclarationSyntax constants })
                {
                    ElaborateParameters(constants,scope,cls,sm);
                    foreach (var decl in constants.Declarators.Nodes)
                        if (constants.Type.Kind==SyntaxKind.StringType && scope.StringParams.TryGetValue(decl.Name.ValueText,out var text))
                            EmitTextParameter(scope,cls,decl,decl.Name.ValueText,text,sm);
                    continue;
                }
                if (member is TypedefDeclarationSyntax alias && alias.Dimensions.Count==1 &&
                    alias.Type is IntegerTypeSyntax && EvalDimRange(alias.Dimensions[0],scope,false) is {Left:0,Right:>=0 and <4096} extent)
                {
                    var elem=ResolveDataType(alias.Type,scope,cls,sm);
                    elem.AliasKind=UhdmVpi.VpiStaticArray;
                    elem.AliasRange=extent;
                    if (!scope.Typedefs.TryAdd(alias.Name.ValueText,elem)) complete=false;
                    continue;
                }
                if (member is TypedefDeclarationSyntax {Dimensions.Count:0,Type:StructUnionTypeSyntax
                    {Kind:SyntaxKind.StructType} columnLayout} columnAlias && columnLayout.Packed.IsEmpty && columnLayout.TaggedOrSoft.IsEmpty &&
                    !SingleArrayRecord(columnLayout,scope) && columnLayout.Members.Items.Any(m=>m.Declarators.Nodes.Any(d=>d.Dimensions.Count!=0)))
                {
                    var resolved=ResolveDataType(columnLayout,scope,cls,sm);
                    if (resolved.Typespec is not null)
                    {
                        resolved.Typespec.SetString("VpiName",columnAlias.Name.ValueText);
                        columnTypes[resolved.Typespec]=columnLayout;
                        if (!scope.Typedefs.TryAdd(columnAlias.Name.ValueText,resolved with {VarKind=UhdmObjectType.StructVar})) complete=false;
                    }
                    else complete=false;
                    continue;
                }
                if (member is TypedefDeclarationSyntax localAlias &&
                    (localAlias is {Dimensions.Count:0,Type:NamedTypeSyntax {Name:ClassNameSyntax}} ||
                     localAlias.Type is NamedTypeSyntax {Name:IdentifierNameSyntax targetName} &&
                     scope.LookupTypedef(targetName.Identifier.ValueText)?.VarKind==UhdmObjectType.ClassVar ||
                     localAlias.Type is IntegerTypeSyntax && localAlias.Dimensions.Count==1 &&
                     localAlias.Dimensions[0].Specifier is RangeDimensionSpecifierSyntax {Selector:BitSelectSyntax {Expr.Kind:SyntaxKind.StringType}}))
                {
                    var aliasType=ResolveAlias(localAlias,scope,cls,sm);
                    if (aliasType.Typespec==null || !scope.Typedefs.TryAdd(localAlias.Name.ValueText,aliasType)) complete=false;
                    continue;
                }
                if (member is TypedefDeclarationSyntax td && td.Dimensions.Count==0 &&
                    (td.Type is IntegerTypeSyntax or EnumTypeSyntax ||
                     td.Type is StructUnionTypeSyntax {Kind:SyntaxKind.StructType} layoutSyntax &&
                     (layoutSyntax.Members.Items.All(m=>m.Declarators.Nodes.All(d=>d.Dimensions.Count==0)) || SingleArrayRecord(layoutSyntax,scope))))
                {
                    var resolved=ResolveDataType(td.Type,scope,cls,sm);
                    if (resolved.Typespec==null || !scope.Typedefs.TryAdd(td.Name.ValueText,resolved)) complete=false;
                    else
                    {
                        resolved.Typespec.SetString("VpiName",td.Name.ValueText);
                        cls.AddListRef("Typespecs",resolved.Typespec);
                    }
                    continue;
                }
                if (member is TypedefDeclarationSyntax generalTd)
                {
                    var resolved = generalTd.Dimensions.Count == 0
                        ? ResolveDataType(generalTd.Type, scope, cls, sm)
                        : ResolveAlias(generalTd, scope, cls, sm);
                    if (resolved.Typespec == null || !scope.Typedefs.TryAdd(generalTd.Name.ValueText, resolved))
                        complete = false;
                    else if (resolved.AliasKind == null && resolved.AliasRange == null && resolved.AliasDims == null &&
                             resolved.Typespec.Parent == cls)
                    {
                        if (resolved.Typespec.Name.Length == 0)
                            resolved.Typespec.SetString("VpiName", generalTd.Name.ValueText);
                        cls.AddListRef("Typespecs", resolved.Typespec);
                    }
                    continue;
                }
                if (contract || abstractClass && member is ClassMethodPrototypeSyntax candidate &&
                    candidate.Qualifiers.Tokens.Any(q=>q.Kind==TokenKind.PureKeyword))
                {
                    if (member is not ClassMethodPrototypeSyntax signature ||
                        signature.Qualifiers.Tokens.Length<2 ||
                        signature.Qualifiers.Tokens[0].Kind!=TokenKind.PureKeyword ||
                        signature.Qualifiers.Tokens[1].Kind!=TokenKind.VirtualKeyword ||
                        // A derived class can implement a protected prototype, so it is legal here.
                        !contract && signature.Qualifiers.Tokens.Skip(2).Any(q=>q.Kind!=TokenKind.ProtectedKeyword) ||
                        contract && signature.Qualifiers.Tokens.Length!=2 ||
                        signature.Prototype.Name is not IdentifierNameSyntax id ||
                        (!signature.Prototype.Lifetime.IsEmpty && signature.Prototype.Lifetime.Kind!=TokenKind.AutomaticKeyword) || signature.Prototype.Specifiers.Count!=0 ||
                        scope.Functions.ContainsKey(id.Identifier.ValueText) ||
                        syntax.Items.Items.OfType<ClassMethodDeclarationSyntax>().Any(m=>
                            ExtractNameText(m.Declaration.Prototype.Name)==id.Identifier.ValueText))
                    {
                        complete=false;
                        continue;
                    }
                    bool function=signature.Prototype.Keyword.Kind==TokenKind.FunctionKeyword;
                    var prototypeNode=db.Create(function ? UhdmObjectType.Function:UhdmObjectType.Task);
                    prototypeNode.Parent=cls;
                    SetLoc(prototypeNode,signature,sm);
                    prototypeNode.SetString("VpiName",id.Identifier.ValueText);
                    prototypeNode.SetString("VpiFullName",name+"::"+id.Identifier.ValueText);
                    prototypeNode.SetBool("VpiAutomatic",true);
                    prototypeNode.SetBool("VpiVirtual",true);
                    // VpiVirtual also marks concrete methods. Keep the pure
                    // declaration explicit rather than inferring it from a
                    // missing statement, which is legal for an empty body.
                    if (!contract)
                    {
                        var marker=db.Create(UhdmObjectType.Attribute);
                        marker.Parent=cls;
                        SetLoc(marker,signature,sm);
                        marker.SetString("VpiName","vfe.pure_method.1");
                        marker.SetString("VpiValue",id.Identifier.ValueText);
                        cls.AddListRef("Attributes",marker);
                    }
                    cls.AddListRef("Task_funcs",prototypeNode);
                    scope.Functions[id.Identifier.ValueText]=prototypeNode;
                    ElaborateSignature(signature.Prototype,function,prototypeNode,id.Identifier.ValueText,scope,sm);
                    continue;
                }
                if (member is ClassMethodPrototypeSyntax proto &&
                    proto.Qualifiers.Tokens.Any(q=>q.Kind==TokenKind.ExternKeyword) &&
                    proto.Qualifiers.Tokens.All(q=>q.Kind is TokenKind.ExternKeyword or TokenKind.StaticKeyword or TokenKind.VirtualKeyword or
                        TokenKind.LocalKeyword or TokenKind.ProtectedKeyword) &&
                    proto.Prototype.Name is IdentifierNameSyntax or KeywordNameSyntax {Kind:SyntaxKind.ConstructorName})
                {
                    var key=ExtractNameText(proto.Prototype.Name);
                    bool scoped=!parent.Is(rootScope);
                    string owner=scoped || syntax.Parameters!=null ? syntax.Name.ValueText : name;
                    string fullName=(scoped ? parent.HierPath+"::" : "")+owner+"::"+key;
                    if (!externalMembers.TryGetValue(fullName,out var source) ||
                        key=="new" && (proto.Qualifiers.Tokens.Any(q=>q.Kind is TokenKind.StaticKeyword or TokenKind.VirtualKeyword) || proto.Prototype.Keyword.Kind!=TokenKind.FunctionKeyword ||
                            proto.Prototype.ReturnType is not ImplicitTypeSyntax) ||
                        source.Member is not FunctionDeclarationSyntax impl ||
                        !MatchingExternalSignature(proto.Prototype,impl,owner,scope,sm) || scope.Functions.ContainsKey(key) ||
                        syntax.Items.Items.OfType<ClassMethodDeclarationSyntax>().Any(m=>ExtractNameText(m.Declaration.Prototype.Name)==key))
                    {
                        AddError($"VFE_INVALID_EXTERNAL_METHOD {cls.File}:{sm.GetLineNumber(proto.Prototype.Name.FirstToken()!.Location)} {name}.{key}");
                        complete=false;
                        continue;
                    }
                    var function=db.Create(impl.Kind==SyntaxKind.TaskDeclaration ? UhdmObjectType.Task : UhdmObjectType.Function);
                    function.Parent=cls;
                    function.SetString("VpiName",key);
                    function.SetString("VpiFullName",name+"::"+key);
                    function.SetBool("VpiAutomatic",proto.Qualifiers.Tokens.All(q=>q.Kind!=TokenKind.StaticKeyword));
                    if (proto.Qualifiers.Tokens.Any(q=>q.Kind==TokenKind.VirtualKeyword)) function.SetBool("VpiVirtual",true);
                    SetLoc(function,impl,source.Sm);
                    cls.AddListRef("Task_funcs",function);
                    scope.Functions[key]=function;
                    boundExternalMethods.Add(fullName);
                    externalSignatures.Add(function,(proto.Prototype,sm));
                    pendingFuncSigs[function]=(impl,scope,source.Sm);
                    bodyMethods.Add((impl,source.Sm));
                    continue;
                }
                if (member is ClassMethodDeclarationSyntax method)
                {
                    var fd=method.Declaration;
                    var key=ExtractNameText(fd.Prototype.Name);
                    var tf=db.Create(fd.Kind==SyntaxKind.TaskDeclaration ? UhdmObjectType.Task : UhdmObjectType.Function);
                    tf.Parent=cls;
                    SetLoc(tf,fd,sm);
                    tf.SetString("VpiName",key);
                    tf.SetString("VpiFullName",name+"::"+key);
                    tf.SetBool("VpiAutomatic",true);
                    foreach (var q in method.Qualifiers.Tokens)
                    {
                        if (q.Kind==TokenKind.StaticKeyword) tf.SetBool("VpiAutomatic",false);
                        if (q.Kind==TokenKind.VirtualKeyword) tf.SetBool("VpiVirtual",true);
                    }
                    // The built-in draw dispatches callbacks on the actual
                    // object even if a base class redeclares both hooks.
                    // Explicit super calls still bind to the named base.
                    if (key is "pre_randomize" or "post_randomize")
                    {
                        if (!tf.GetFieldBool("VpiAutomatic") || fd.Kind!=SyntaxKind.FunctionDeclaration ||
                            fd.Prototype.ReturnType?.Kind!=SyntaxKind.VoidType || (fd.Prototype.PortList?.Ports.Count ?? 0)!=0)
                            AddError($"VFE_INVALID_RANDOM_HOOK {tf.File}:{tf.LineNo} expected instance void function {key} without arguments");
                        else tf.SetBool("VpiVirtual",true);
                    }
                    cls.AddListRef("Task_funcs",tf);
                    scope.Functions[key]=tf;
                    if (!tf.GetFieldBool("VpiAutomatic") && fd.Kind==SyntaxKind.FunctionDeclaration &&
                        fd.Prototype.ReturnType is IntegerTypeSyntax && (fd.Prototype.PortList?.Ports.Count ?? 0)==0 &&
                        fd.Items.Count==1 && fd.Items[0] is ReturnStatementSyntax)
                        constantGetters[tf]=fd;
                    methods.Add(fd);
                    pendingFuncSigs[tf]=(fd,scope,sm);
                    bodyMethods.Add((fd,sm));
                    continue;
                }
                var declaredName=member switch {
                    ConstraintDeclarationSyntax definitionSyntax=>definitionSyntax.Name,
                    ConstraintPrototypeSyntax prototypeSyntax=>prototypeSyntax.Name,
                    _=>null
                };
                if (declaredName!=null && !constraintNames.Add(ExtractNameText(declaredName)))
                {
                    AddError($"VFE_DUPLICATE_CONSTRAINT {cls.File}:{cls.LineNo} {name}.{ExtractNameText(declaredName)}");
                    complete=false;
                    continue;
                }
                if (member is ConstraintPrototypeSyntax prototype && prototype.Qualifiers.Tokens.Length==1 &&
                    prototype.Qualifiers.Tokens[0].Kind==TokenKind.PureKeyword && prototype.Specifiers.Count==0 &&
                    prototype.Name is IdentifierNameSyntax declaration)
                {
                    string required=declaration.Identifier.ValueText;
                    if (!abstractClass || !obligations.Add(required))
                    {
                        AddError($"VFE_INVALID_PURE_CONSTRAINT {cls.File}:{sm.GetLineNumber(prototype.Keyword.Location)} {name}.{required}");
                        complete=false;
                    }
                    continue;
                }
                var rule=member as ConstraintDeclarationSyntax;
                var ruleSource=sm;
                string? externalKey=null;
                if (member is ConstraintPrototypeSyntax external && parent.Is(rootScope) &&
                    external.Specifiers.Count==0 && external.Name is IdentifierNameSyntax ruleId &&
                    (external.Qualifiers.Tokens.Length==0 ||
                     external.Qualifiers.Tokens.Length==1 && external.Qualifiers.Tokens[0].Kind==TokenKind.ExternKeyword))
                {
                    var key=ruleId.Identifier.ValueText;
                    if (!externalMembers.Remove(name+"::"+key,out var source))
                    {
                        // An implicit prototype without a definition has no body.
                        if (external.Qualifiers.Tokens.Length!=0)
                        {
                            AddError($"VFE_MISSING_EXTERNAL_CONSTRAINT {cls.File}:{sm.GetLineNumber(external.Keyword.Location)} {name}.{key}");
                            complete=false;
                        }
                        else
                        {
                            var noBody=db.Create(UhdmObjectType.Attribute);
                            noBody.Parent=cls;
                            noBody.SetString("VpiName","vfe.implicit_constraint.1");
                            noBody.SetString("VpiValue",key);
                            SetLoc(noBody,external,sm);
                            cls.AddListRef("Attributes",noBody);
                        }
                        continue;
                    }
                    if (source.Member is not ConstraintDeclarationSyntax definition)
                    {
                        AddError($"VFE_INVALID_EXTERNAL_CONSTRAINT {cls.File}:{sm.GetLineNumber(external.Keyword.Location)} {name}.{key}");
                        complete=false;
                        continue;
                    }
                    rule=definition;
                    ruleSource=source.Sm;
                    externalKey=key;
                }
                if (rule!=null)
                {
                    bool sharedRule=rule.Qualifiers.Tokens.Length==1 &&
                        rule.Qualifiers.Tokens[0].Kind==TokenKind.StaticKeyword;
                    var block=(rule.Qualifiers.Tokens.Length==0 || sharedRule) && rule.Specifiers.Count==0 ?
                        // Ordered factors share one representation, including
                        // empty ones. A foreign tag breaks the joint solve.
                        wordPredicates ? WordPredicates(rule.Block,scope,cls,ruleSource) ?? PendingRule(rule,cls,ruleSource) :
                        ordered || ranked ? OrderedBlock(rule.Block,scope,cls,ruleSource,ranked:ranked) ?? PendingRule(rule,cls,ruleSource) :
                        rule.Block.Items.Count==0 ? EmptyRule() :
                        WholeUnique(rule.Block,scope,cls,ruleSource) ??
                        UniqueBlock(rule.Block,scope,cls,ruleSource) ??
                        DistributionGroup(rule.Block,scope,cls,ruleSource) ??
                        DistributionBlock(rule.Block,cls,ruleSource) ??
                        GuardedDistribution(rule.Block,cls,ruleSource) ??
                        // Resolve enum declarations before a bare name can
                        // be treated as a numeric or state-variable bound.
                        EnumPins(null,rule.Block,scope,cls,ruleSource,false) ??
                        UnsignedRelations(null,rule.Block,scope,cls,ruleSource,false) ??
                        ReceiverBounds(null,rule.Block,scope,cls,ruleSource,false,declaration:true) ??
                        DeclaredRange(rule.Block,cls,ruleSource,scope,methods) ??
                        ColumnBlock(rule.Block,scope,cls,ruleSource) ??
                        HandleBlock(rule.Block,scope,cls,ruleSource) ??
                        FixedObjects(rule.Block,scope,cls,ruleSource) ??
                        MemberDomains(rule.Block,scope,cls,ruleSource) ??
                        EqualityChoice(rule.Block,cls,ruleSource) ??
                        ObjectGraph(rule.Block,scope,cls,ruleSource) ??
                        Alignment(rule.Block,scope,cls,ruleSource) ??
                        MapPins(rule.Block,scope,cls,ruleSource) ??
                        MapRelations(rule.Block,scope,cls,ruleSource) ??
                        GridBlock(rule.Block,scope,cls,ruleSource) ??
                        ElementOrder(rule.Block,scope,cls,ruleSource) ??
                        SequenceBlock(rule.Block,cls,ruleSource,scope) ??
                        RowDomains(rule.Block,scope,cls,ruleSource) ??
                        PowerRelation(rule.Block,scope,cls,ruleSource) ??
                        ShiftLimit(rule.Block,scope,cls,ruleSource) ??
                        GuardedPin(rule.Block,scope,cls,ruleSource) ??
                        ReductionPin(rule.Block,scope,cls,ruleSource) ??
                        BitPredicate(rule.Block,scope,cls,ruleSource) ??
                        StatePins(rule.Block,scope,cls,ruleSource) ??
                        ObjectPins(rule.Block,cls,ruleSource) ??
                        // Queue lowering allocates loop-local nodes. Try it only after
                        // scalar forms are excluded so they never inherit orphan rules.
                        QueueBounds(rule.Block,scope,cls,ruleSource) ??
                        GuardTree(rule.Block,scope,cls,ruleSource) ??
                        PackedPredicates(rule.Block,scope,cls,ruleSource) ??
                        PendingRule(rule,cls,ruleSource) : null;
                    if (block==null)
                    {
                        AddError($"VFE_UNSUPPORTED_CLASS_CONSTRAINT {ruleSource.GetFileName(rule.Keyword.Location)}:{ruleSource.GetLineNumber(rule.Keyword.Location)} {name}.{externalKey ?? ExtractNameText(rule.Name)}");
                        complete=false;
                        continue;
                    }
                    // vpiDynamicScheme denotes one mode per object. For static
                    // declarations use vpiOtherScheme with VpiAutomatic clear.
                    // Zero stays reserved for older, unannotated graphs.
                    block.SetInt("VpiAllocScheme",sharedRule ? 3 : 2);
                    SetLoc(block,rule,ruleSource);
                    block.SetString("VpiName",externalKey ?? ExtractNameText(rule.Name));
                    block.GetFieldList("Attributes")[0].SetString("VpiValue",ruleSource.GetLineText(rule.Keyword.Location) ?? string.Empty);
                    // Only a successfully elaborated body discharges an inherited prototype.
                    obligations.Remove(block.Name);
                    ruleSites.Add(new(cls,block,rule,scope,ruleSource));
                    cls.AddListRef("Constraints",block);
                    continue;
                }
                if (member is not ClassPropertyDeclarationSyntax { Declaration: DataDeclarationSyntax data } prop)
                {
                    complete=false;
                    continue;
                }
                // sv_vpi_user.h encodes vpiNotRand, vpiRand, vpiRandC as 1..3.
                int kind=1;
                bool shared=false,immutable=false;
                foreach (var token in prop.Qualifiers.Tokens)
                    switch (token.Kind)
                    {
                        case TokenKind.RandKeyword: kind=2; break;
                        case TokenKind.RandCKeyword: kind=3; break;
                        case TokenKind.StaticKeyword: shared=true; break;
                        case TokenKind.ConstKeyword: immutable=true; break;
                    }
                var type=ResolveDataType(data.Type,scope,cls,sm);
                // IEEE 1800-2023 18.4.
                if (UnwrapRefTypespec(type.Typespec) is { } unpacked && !unpacked.GetFieldBool("VpiPacked") &&
                    (kind!=1 && unpacked.ObjectType==UhdmObjectType.UnionTypespec || kind==3 && unpacked.ObjectType==UhdmObjectType.StructTypespec))
                {
                    var at=data.SourceRange.Start;
                    AddError($"VFE_RANDOM_TYPE {sm.GetFileName(at)}:{sm.GetLineNumber(at)} "+(unpacked.ObjectType==UhdmObjectType.UnionTypespec
                        ? "an unpacked union cannot be random" : "an unpacked structure cannot be randc"));
                }
                foreach (var decl in data.Declarators.Nodes)
                {
                    if (type.Typespec!=null && matrixLayouts.TryGetValue(type.Typespec,out var matrices))
                    {
                        if (kind!=1 || shared || immutable || decl.Dimensions.Count!=0 ||
                            !EmitColumns(matrices,decl,type,scope,cls,sm)) complete=false;
                        continue;
                    }
                    // Only random fields need the columns. Any other field holds the structure itself.
                    if (kind!=1 && type.Typespec!=null && columnTypes.TryGetValue(type.Typespec,out var columnsSyntax))
                    {
                        if (kind!=2 || shared || immutable || !EmitColumns(columnsSyntax,decl,type,scope,cls,sm)) complete=false;
                        continue;
                    }
                    if (type.Typespec!=null && arrayRecords.TryGetValue(type.Typespec,out var leaf))
                    {
                        if (kind!=2 || shared || immutable || leaf.Type.Width is <1 or >64 || decl.Dimensions.Count!=0 || decl.Initializer!=null)
                        {
                            complete=false;
                            continue;
                        }
                        var memberName=decl.Name.ValueText+"."+leaf.Decl.Name.ValueText;
                        var array=EmitSignalDecl(scope,cls,memberName,leaf.Type,false,leaf.Decl,false,sm);
                        SetLoc(array,decl,sm);
                        array.SetBool("VpiAutomatic",true);
                        array.SetInt("VpiRandType",kind);
                        array.SetBool("VpiIsRandomized",true);
                        var fixedTag=db.Create(UhdmObjectType.Attribute);
                        fixedTag.Parent=array;
                        fixedTag.SetString("VpiName","vfe.fixed_sequence.1");
                        array.AddListRef("Attributes",fixedTag);
                        recordArrays.Add(array);
                        scope.Decls[decl.Name.ValueText]=array;
                        scope.DeclTypes[decl.Name.ValueText]=type;
                        continue;
                    }
                    // A method called by its bare name can be declared further down, and until then the
                    // name would find an inherited method.
                    bool later=decl.Initializer?.Expr is InvocationExpressionSyntax {Left:IdentifierNameSyntax};
                    // The constraints know only the shapes a random field has without a start value.
                    var field=EmitSignalDecl(scope,cls,decl.Name.ValueText,type,false,
                        later || kind!=1 && decl.Dimensions.Count>1 ? WithoutInitializer(decl) : decl,false,sm);
                    if (later && field.ObjectType!=UhdmObjectType.ArrayVar)
                        classInitializers.Enqueue(()=>field.SetRef("Expr",LowerExpr(decl.Initializer!.Expr,scope,field,sm)));
                    if (field.ObjectType==UhdmObjectType.ArrayVar && decl.Initializer?.Expr is { } initializer)
                    {
                        var arrayKind=field.GetFieldInt("VpiArrayType");
                        // Positional patterns supply elements, in declaration
                        // order. The consumer also checks the fixed extent.
                        bool pattern=initializer is AssignmentPatternExpressionSyntax
                            { Type:null,Pattern:SimpleAssignmentPatternSyntax list } &&
                            list.Items.Nodes.All(x=>DecimalArgument(x)!=null) &&
                            decl.Dimensions.Count==1 && type.VarKind==UhdmObjectType.IntVar &&
                            (arrayKind==UhdmVpi.VpiStaticArray || arrayKind==UhdmVpi.VpiQueueArray &&
                                decl.Dimensions[0].Specifier is QueueDimensionSpecifierSyntax {MaxSizeClause:null});
                        if (kind==1 && arrayKind==UhdmVpi.VpiAssocArray && associativeKeys.ContainsKey(field) &&
                            !nestedAxes.ContainsKey(field) &&
                            initializer is AssignmentPatternExpressionSyntax {Type:null,Pattern:StructuredAssignmentPatternSyntax pairs})
                            field.SetRef("Expr",MapPattern(field,null,pairs,scope,field,sm));
                        else if (nestedAxes.ContainsKey(field) || sequenceAxes.ContainsKey(field) &&
                            StripParens(initializer) is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax})
                            BindArrayValue(field,initializer,scope,sm);
                        else if (shared || !pattern && (arrayKind!=UhdmVpi.VpiQueueArray ||
                            initializer is not ConcatenationExpressionSyntax concat ||
                            concat.Expressions.Nodes.Any(x=>DecimalArgument(x)==null)))
                        {
                            // Anything else is assigned as a statement in the constructor would assign it, or for a static field
                            // as one that runs before the initial blocks.
                            TypePatterns(initializer,ElementType(field),nestedAxes.TryGetValue(field,out var rows) ? rows.Length
                                : scope.LookupArrayDims(field.Name)?.Dims.Length ?? 1,sm);
                            var value=FixedArrayPattern(field,initializer,scope,field,sm) ??
                                LowerAssigned(initializer,new IdentifierNameSyntax(decl.Name),scope,field,sm);
                            if (InvalidClause(value,scope,0)) AddError($"VFE_UNSUPPORTED_CLASS_ARRAY_INITIALIZER {field.File}:{field.LineNo} {field.Name}");
                            field.SetRef("Expr",value);
                        }
                        else field.SetRef("Expr",LowerExpr(initializer,scope,field,sm));
                    }
                    if (kind==2 && !shared && field.ObjectType==UhdmObjectType.ArrayVar &&
                        field.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray && (decl.Dimensions.Count==1 ||
                        options.FlattenMultidimArrays && decl.Dimensions.Count>1 &&
                        field.GetFieldList("Attributes").Count(x=>x.Name=="vfe.fixed_axis.1")==decl.Dimensions.Count) &&
                        field.GetFieldList("Ranges").Count==1)
                    {
                        var axis=db.Create(UhdmObjectType.Attribute);
                        axis.Parent=field;
                        axis.SetString("VpiName","vfe.fixed_sequence.1");
                        field.AddListRef("Attributes",axis);
                    }
                    // A rand packed struct can use its packed word. For
                    // unpacked records require explicit rand on every
                    // member before authorizing a whole-element draw.
                    if (kind==2 && !shared && field.ObjectType==UhdmObjectType.ArrayVar &&
                        (field.GetFieldInt("VpiArrayType")==UhdmVpi.VpiStaticArray && decl.Dimensions.Count==1 ||
                         sequenceAxes.ContainsKey(field)) &&
                        type.VarKind==UhdmObjectType.StructVar && type.Width is >0 and <=64 &&
                        type.Typespec!=null && scalarLayouts.Contains(type.Typespec) &&
                        type.Typespec.GetFieldList("Members").All(m=>
                            (type.Typespec.GetFieldBool("VpiPacked") || m.GetFieldBool("VpiRandType")) &&
                            m.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?.ObjectType is UhdmObjectType.BitTypespec or UhdmObjectType.IntTypespec))
                    {
                        var record=db.Create(UhdmObjectType.Attribute);
                        record.Parent=field;
                        record.SetString("VpiName","vfe.record_sequence.1");
                        field.AddListRef("Attributes",record);
                    }
                    // Do not authorize resizing bounded queues, handle
                    // arrays or nested dimensions as flat scalar sequences.
                    if (kind==2 && !shared && field.ObjectType==UhdmObjectType.ArrayVar &&
                        field.GetFieldInt("VpiArrayType") is UhdmVpi.VpiDynamicArray or UhdmVpi.VpiQueueArray &&
                        decl.Dimensions.Count==1 && decl.Dimensions[0].Specifier is null or QueueDimensionSpecifierSyntax {MaxSizeClause:null} &&
                        type.VarKind!=UhdmObjectType.ClassVar)
                    {
                        var shape=db.Create(UhdmObjectType.Attribute);
                        shape.Parent=field;
                        shape.SetString("VpiName","vfe.unbounded_sequence.1");
                        field.AddListRef("Attributes",shape);
                    }
                    if (kind==2 && !shared && type.Typespec!=null && plainStructures.Contains(type.Typespec) &&
                        field.ObjectType==UhdmObjectType.StructVar &&
                        !syntax.Items.Items.Any(item=>item is ConstraintDeclarationSyntax))
                    {
                        var layout=db.Create(UhdmObjectType.Attribute);
                        layout.Parent=field;
                        layout.SetString("VpiName","vfe.struct_value.1");
                        field.AddListRef("Attributes",layout);
                    }
                    else if (kind==2 && !shared && type.Typespec!=null && scalarLayouts.Contains(type.Typespec) &&
                        field.ObjectType is UhdmObjectType.StructVar or UhdmObjectType.UnionVar)
                    {
                        var layout=db.Create(UhdmObjectType.Attribute);
                        layout.Parent=field;
                        layout.SetString("VpiName","vfe.scalar_layout.1");
                        field.AddListRef("Attributes",layout);
                    }
                    field.SetBool("VpiAutomatic",!shared);
                    if (field.ObjectType!=UhdmObjectType.NamedEvent)
                    {
                        field.SetInt("VpiRandType",kind);
                        field.SetBool("VpiIsRandomized",kind!=1);
                        MarkConstant(field,data);
                        if (immutable) field.SetBool("VpiConstantVariable",true);
                    }
                }
            }
            // Forward unresolved obligations by declaration name, separately
            // from executable predicates. Concrete classes must close all.
            foreach (var required in obligations.Order(StringComparer.Ordinal))
            {
                if (!abstractClass)
                {
                    AddError($"VFE_MISSING_PURE_CONSTRAINT {cls.File}:{cls.LineNo} {name}.{required}");
                    complete=false;
                    continue;
                }
                var obligation=db.Create(UhdmObjectType.Attribute);
                obligation.Parent=cls;
                obligation.SetString("VpiName","vfe.pure_constraint.1");
                obligation.SetString("VpiValue",required);
                cls.AddListRef("Attributes",obligation);
            }
            // Retain inherited lookup for scoped inline constraints.
            classEnvironments[cls]=scope;
            // Register all members and signatures before binding method bodies.
            foreach (var (fd,source) in bodyMethods)
                PreElaborateFunctionSignature(fd,scope,source);
            foreach (var (fd,source) in bodyMethods)
                classBodies.Enqueue((fd,scope,source));
            if (!complete)
                AddClassError(cls,$"VFE_UNSUPPORTED_CLASS_MEMBER {cls.File}:{cls.LineNo} incomplete class {name}");
            // Never certify a partial class as unconstrained.
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=cls;
            tag.SetString("VpiName",complete ? "vfe.random_fields" : "vfe.incomplete_class");
            tag.SetString("VpiValue","1");
            cls.AddListRef("Attributes",tag);
            return scope;
        }

        // Bind by declaration identity. Module-local and imported classes
        // may have different packed names from the source qualifier.
        private UhdmNode? StaticMember(ExpressionSyntax expr, ScopeContext scope, string list, SourceManager sm)
        {
            if (expr is not ScopedNameSyntax {Right:IdentifierNameSyntax member} sc ||
                ClassReceiver(sc,scope,sm) is not { } cls) return null;
            // Look up the nearest declaration before checking staticness.
            // Keep the original node so writes through a derived qualifier
            // alias the base class's single slot.
            UhdmNode? candidate=null;
            var key=member.Identifier.ValueText;
            for (var owner=cls;owner!=null;owner=owner.GetFieldRef("Extends")?
                .GetFieldRef("Class_typespec")?.GetFieldRef("Actual_typespec")?.GetFieldRef("Class_defn"))
            {
                candidate=owner.GetFieldList(list).FirstOrDefault(x=>x.Name==key);
                if (candidate!=null || owner.GetFieldList(list=="Variables" ? "Task_funcs" : "Variables").Any(x=>x.Name==key))
                    break;
            }
            // Do not let an unbound explicit specialization fall through to a
            // module-level function or a class with the default parameters.
            if (candidate==null && sc.Left is ClassNameSyntax or ScopedNameSyntax)
                AddError($"VFE_CLASS_MEMBER {sm.GetFileName(member.Identifier.Location)}:{sm.GetLineNumber(member.Identifier.Location)} unresolved {cls.Name}::{member.Identifier.ValueText}");
            if (candidate==null || !candidate.GetFieldBool("VpiAutomatic")) return candidate;
            if (!InClass(scope))
                AddError($"VFE_INSTANCE_REQUIRED {sm.GetFileName(member.Identifier.Location)}:{sm.GetLineNumber(member.Identifier.Location)} {cls.Name}::{member.Identifier.ValueText} requires an object");
            return null;
        }

        // Only accept representable decimal magnitudes with an optional
        // unary minus. Do not fold arbitrary expressions into graph bounds.
        private static int? SignedDecimalArgument(ExpressionSyntax expr) =>
            expr is PrefixUnaryExpressionSyntax { Kind:SyntaxKind.UnaryMinusExpression } minus
                ? -DecimalArgument(minus.Operand) : DecimalArgument(expr);

        // Keep the power operation explicit until the exponent's signedness
        // and the sized result's truncation have both been checked.
        private UhdmNode? PowerRelation(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count!=2 ||
                body.Items[0] is not ExpressionConstraintSyntax a || !a.Soft.IsEmpty ||
                body.Items[1] is not ExpressionConstraintSyntax b || !b.Soft.IsEmpty) return null;
            if (b.Expr is InsideExpressionSyntax) (a,b)=(b,a);
            if (a.Expr is not InsideExpressionSyntax {Expr:IdentifierNameSyntax name} inside ||
                inside.Ranges.ValueRanges.Count!=1 ||
                inside.Ranges.ValueRanges.FirstNode is not ValueRangeExpressionSyntax range ||
                range.Op.Kind!=TokenKind.Colon || SignedDecimalArgument(range.Left) is not { } lo ||
                SignedDecimalArgument(range.Right) is not { } hi || lo>hi ||
                b.Expr is not BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression,
                    Left:IdentifierNameSyntax result,Right:CastExpressionSyntax cast} eq || eq.Attributes.Count!=0 ||
                DecimalArgument(cast.Left) is not int width || width is <1 or >32 ||
                cast.Right.Expression is not BinaryExpressionSyntax {Kind:SyntaxKind.PowerExpression,
                    Right:IdentifierNameSyntax exponent} pow || pow.Attributes.Count!=0 ||
                DecimalArgument(pow.Left) is not int radix || radix<1 ||
                exponent.Identifier.ValueText!=name.Identifier.ValueText ||
                scope.LookupDecl(name.Identifier.ValueText) is not { } selector ||
                scope.LookupDecl(result.Identifier.ValueText) is not { } target ||
                selector.Parent!=cls || target.Parent!=cls || selector==target ||
                selector.GetFieldInt("VpiRandType")!=2 || target.GetFieldInt("VpiRandType")!=2) return null;

            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.bounded_power.1");
            block.AddListRef("Attributes",tag);
            UhdmNode Op(UhdmNode parent,ExpressionSyntax expr,int kind)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=parent;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",kind);
                return op;
            }
            var membership=Op(block,inside,UhdmVpi.VpiInsideOp);
            membership.AddListRef("Operands",MakeRefObj(selector.Name,selector,membership));
            var span=db.Create(UhdmObjectType.Range);
            span.Parent=membership;
            var left=MakeUIntConst(lo,32,true);
            var right=MakeUIntConst(hi,32,true);
            left.Parent=right.Parent=span;
            span.SetRef("Left_expr",left);
            span.SetRef("Right_expr",right);
            membership.AddListRef("Operands",span);
            block.AddListRef("Constraint_items",membership);
            var pin=Op(block,eq,UhdmVpi.VpiEqOp);
            pin.AddListRef("Operands",MakeRefObj(target.Name,target,pin));
            var size=Op(pin,cast,UhdmVpi.VpiCastOp);
            size.SetInt("VpiSize",width);
            var power=Op(size,pow,UhdmVpi.VpiPowerOp);
            power.AddListRef("Operands",LowerExpr(pow.Left,scope,power,sm));
            power.AddListRef("Operands",MakeRefObj(selector.Name,selector,power));
            size.AddListRef("Operands",power);
            pin.AddListRef("Operands",size);
            block.AddListRef("Constraint_items",pin);
            return block;
        }

        // A guarded pin partitions the solution set by one-bit selectors
        // and read-only state. Keep the declarations, including an external
        // queue, so the consumer can re-evaluate guards on every invocation.
        // Normalize an unsigned 64-bit power-of-two limit only when its
        // live shift count is the same declaration tested by the guard.
        // A leading all-zero extension cannot change an unsigned value.
        private UhdmNode? ShiftLimit(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            static ExpressionSyntax Strip(ExpressionSyntax e)
            {
                while (e is ParenthesizedExpressionSyntax p) e=p.Expression;
                return e;
            }
            static bool Sized(ExpressionSyntax e,string width,string value)=>
                Strip(e) is IntegerVectorExpressionSyntax vector && vector.Size.RawText==width &&
                vector.Base.RawText is "'d" or "'h" && vector.Value.RawText==value &&
                (value=="0" || value=="1" || vector.Base.RawText=="'d");
            UhdmNode? Field(ExpressionSyntax e,bool extend)
            {
                e=Strip(e);
                if (extend && e is ConcatenationExpressionSyntax concat && concat.Expressions.Nodes.Count()==2 &&
                    Sized(concat.Expressions.FirstNode!,"32","0"))
                    e=Strip(concat.Expressions.Nodes.Last());
                if (e is not IdentifierNameSyntax id) return null;
                var field=scope.LookupDecl(id.Identifier.ValueText);
                return field?.Parent==cls && !field.GetFieldBool("VpiSigned") &&
                    field.GetFieldBool("VpiAutomatic") ? field:null;
            }
            if (body.Items.Count!=1 || body.Items[0] is not ConditionalConstraintSyntax {ElseClause:null} branch ||
                Strip(branch.Condition) is not BinaryExpressionSyntax {Kind:SyntaxKind.GreaterThanExpression} guard ||
                guard.Attributes.Count!=0 || (DecimalArgument(Strip(guard.Left))!=64 && !Sized(guard.Left,"64","64")) ||
                Field(guard.Right,true) is not {ObjectType:UhdmObjectType.IntVar} count ||
                count.GetFieldInt("VpiRandType")!=1) return null;
            var row=branch.Constraints;
            while (row is ConstraintBlockSyntax group && group.Items.Count==1) row=group.Items[0];
            if (row is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty ||
                Strip(term.Expr) is not BinaryExpressionSyntax {Kind:SyntaxKind.LessThanExpression} cmp ||
                cmp.Attributes.Count!=0 || Field(cmp.Left,true) is not { } value ||
                value.ObjectType is not (UhdmObjectType.BitVar or UhdmObjectType.LogicVar or UhdmObjectType.IntVar) ||
                value.GetFieldInt("VpiRandType")!=2 ||
                Strip(cmp.Right) is not BinaryExpressionSyntax {Kind:SyntaxKind.LogicalShiftLeftExpression} shift ||
                shift.Attributes.Count!=0 || !Sized(shift.Left,"64","1") || Field(shift.Right,false)!=count)
                return null;
            var rule=db.Create(UhdmObjectType.Constraint);
            rule.Parent=cls;
            rule.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=rule;
            tag.SetString("VpiName","vfe.shift_limit.1");
            rule.AddListRef("Attributes",tag);
            // Retain both original predicates and their source locations.
            var conditional=db.Create(UhdmObjectType.ConstrIf);
            conditional.Parent=rule;
            SetLoc(conditional,branch,sm);
            conditional.SetRef("Condition",LowerExpr(guard,scope,conditional,sm));
            conditional.AddListRef("Constraint_exprs",LowerExpr(cmp,scope,conditional,sm));
            rule.AddListRef("Constraint_items",conditional);
            return rule;
        }

        private UhdmNode? GuardedPin(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            static ExpressionSyntax Strip(ExpressionSyntax e)
            {
                while (e is ParenthesizedExpressionSyntax p) e=p.Expression;
                return e;
            }
            if (body.Items.Count!=1 || body.Items[0] is not ConditionalConstraintSyntax {ElseClause:null} branch)
                return null;
            var row=branch.Constraints;
            while (row is ConstraintBlockSyntax group && group.Items.Count==1) row=group.Items[0];
            if (row is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty) return null;
            ExpressionSyntax result=Strip(term.Expr);
            List<ExpressionSyntax> guards=[Strip(branch.Condition)];
            if (result is ConditionalExpressionSyntax conditional && conditional.Attributes.Count==0 &&
                conditional.Predicate.Conditions.Count==1 &&
                conditional.Predicate.Conditions.FirstNode is {MatchesClause:null} condition &&
                Strip(conditional.Right) is IntegerVectorExpressionSyntax one &&
                one.Size.RawText=="1" && one.Base.RawText=="'b" && one.Value.RawText=="1")
            {
                guards.Add(Strip(condition.Expr));
                result=Strip(conditional.Left);
            }
            if (result is not BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression, Left:IdentifierNameSyntax id} eq ||
                eq.Attributes.Count!=0 || DecimalArgument(eq.Right) is not (>=0 and <=int.MaxValue) ||
                scope.LookupDecl(id.Identifier.ValueText) is not { } field || field.Parent!=cls ||
                field.GetFieldInt("VpiRandType")!=2 || !field.GetFieldBool("VpiAutomatic")) return null;

            List<(UhdmNode Source,bool Size,bool Zero)> inputs=[];
            foreach (var guard in guards)
            {
                var expr=guard;
                bool zero=false;
                if (expr is BinaryExpressionSyntax {Kind:SyntaxKind.EqualityExpression} test &&
                    test.Attributes.Count==0 && DecimalArgument(test.Right)==0)
                {
                    zero=true;
                    expr=Strip(test.Left);
                }
                if (expr is IdentifierNameSyntax input && scope.LookupDecl(input.Identifier.ValueText) is { } source &&
                    source.Parent==cls && source!=field && source.GetFieldBool("VpiAutomatic") &&
                    (source.GetFieldInt("VpiRandType")==1 ||
                     (source.GetFieldInt("VpiRandType")==2 && source.GetFieldInt("VpiSize")==1)))
                    inputs.Add((source,false,zero));
                else if (expr is InvocationExpressionSyntax {Left:MemberAccessExpressionSyntax { Left:IdentifierNameSyntax name,
                    Name.ValueText:"size" }} call && call.Attributes.Count==0 && call.Arguments?.Parameters.Count==0 &&
                    scope.LookupDecl(name.Identifier.ValueText) is { ObjectType:UhdmObjectType.ArrayVar } queue &&
                    queue.Parent?.ObjectType==UhdmObjectType.ModuleInst && queue.GetFieldInt("VpiArrayType")==UhdmVpi.VpiQueueArray)
                    inputs.Add((queue,true,zero));
                else return null;
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.guarded_pin.1");
            block.AddListRef("Attributes",tag);
            for (int i=0;i<inputs.Count;++i)
            {
                var (source,size,zero)=inputs[i];
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,guards[i],sm);
                op.SetInt("VpiOpType",zero ? UhdmVpi.VpiEqOp : UhdmVpi.VpiNeqOp);
                if (size)
                {
                    var read=db.Create(UhdmObjectType.MethodFuncCall);
                    read.Parent=op;
                    SetLoc(read,guards[i],sm);
                    read.SetString("VpiName","size");
                    read.SetRef("Prefix",MakeRefObj(source.Name,source,read));
                    op.AddListRef("Operands",read);
                }
                else op.AddListRef("Operands",MakeRefObj(source.Name,source,op));
                var literal=MakeUIntConst(0,32);
                literal.Parent=op;
                op.AddListRef("Operands",literal);
                block.AddListRef("Constraint_items",op);
            }
            block.AddListRef("Constraint_items",LowerExpr(eq,scope,block,sm));
            return block;
        }

        // Reuse the normal expression graph for side-effect-free bit
        // predicates. Never admit an arbitrary call into a search loop.
        // Keep each reduction as an operator on the actual declaration,
        // including wide operands. A one-bit result does not size its input.
        // Normalize only unsigned predicates that have an exact finite
        // support or a width-independent nonzero test. Retain references
        // to enum constants so the reader can check the defining type.
        private UhdmNode? PackedPredicates(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            static int? Endpoint(ExpressionSyntax e,int depth=0)
            {
                if (DecimalArgument(e) is int n) return n;
                if (depth>=12 || e is not BinaryExpressionSyntax b || b.Attributes.Count!=0 ||
                    b.Kind is not (SyntaxKind.AddExpression or SyntaxKind.MultiplyExpression) ||
                    Endpoint(b.Left,depth+1) is not int left || Endpoint(b.Right,depth+1) is not int right) return null;
                // Width and signedness do not affect positive intermediates
                // representable as signed int. Reject a potential wrap.
                long value=b.Kind==SyntaxKind.AddExpression ? (long)left+right : (long)left*right;
                return value<=int.MaxValue ? (int)value : null;
            }
            UhdmNode? Target(string name)
            {
                var v=scope.LookupDecl(name);
                return v?.Parent==cls && v.GetFieldInt("VpiRandType")==2 && v.GetFieldBool("VpiAutomatic") &&
                    !v.GetFieldBool("VpiSigned") &&
                    v.ObjectType is UhdmObjectType.BitVar or UhdmObjectType.LogicVar or UhdmObjectType.EnumVar ? v:null;
            }
            List<(SyntaxNode Source,UhdmNode Field,long Code,List<(int Value,UhdmNode? Label)> Values)> rows=[];
            foreach (var item in body.Items.Items)
            {
                if (item is not ExpressionConstraintSyntax term || !term.Soft.IsEmpty) return null;
                if (term.Expr is InsideExpressionSyntax || term.Expr.Kind==SyntaxKind.LogicalOrExpression)
                {
                    List<(int,UhdmNode?)> values=[];
                    UhdmNode? target=null;
                    bool Union(ExpressionSyntax arm,int depth=0)
                    {
                        if (depth>16) return false;
                        if (arm is BinaryExpressionSyntax {Kind:SyntaxKind.LogicalOrExpression} either)
                            return either.Attributes.Count==0 && Union(either.Left,depth+1) && Union(either.Right,depth+1);
                        if (arm is not InsideExpressionSyntax {Expr:IdentifierNameSyntax name} set ||
                            Target(name.Identifier.ValueText) is not { } field ||
                            target!=null && target!=field || set.Ranges.ValueRanges.Count==0) return false;
                        target=field;
                        foreach (var entry in set.Ranges.ValueRanges.Nodes)
                        {
                            if (field.ObjectType==UhdmObjectType.EnumVar && entry is IdentifierNameSyntax id &&
                                scope.LookupDecl(id.Identifier.ValueText)==null &&
                                scope.LookupEnum(id.Identifier.ValueText) is { } label &&
                                field.GetFieldRef("Typespec")?.GetFieldRef("Actual_typespec")?
                                    .GetFieldList("Enum_consts").Contains(label.Node)==true)
                                values.Add((0,label.Node));
                            else if (field.ObjectType!=UhdmObjectType.EnumVar && Endpoint(entry) is int value)
                                values.Add((value,null));
                            else return false;
                        }
                        return true;
                    }
                    if (!Union(term.Expr) || target==null || values.Count==0) return null;
                    rows.Add((term.Expr,target,UhdmVpi.VpiInsideOp,values));
                    continue;
                }
                if (term.Expr is not BinaryExpressionSyntax b || b.Attributes.Count!=0) return null;
                if (b.Left is IdentifierNameSyntax key && Target(key.Identifier.ValueText) is { } scalar &&
                    scalar.ObjectType!=UhdmObjectType.EnumVar && Endpoint(b.Right) is int bound &&
                    b.Kind is SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.EqualityExpression)
                    rows.Add((b,scalar,BinaryVpiOp(b.Kind),[(bound,null)]));
                else if (b.Kind==SyntaxKind.EqualityExpression && b.Left is PrefixUnaryExpressionSyntax
                    {Kind:SyntaxKind.UnaryBitwiseOrExpression,Operand:IdentifierNameSyntax operand} reduction &&
                    reduction.Attributes.Count==0 && Target(operand.Identifier.ValueText) is { } bits &&
                    bits.ObjectType!=UhdmObjectType.EnumVar && SizedBound(b.Right) is {Value:1,Width:1})
                    rows.Add((b,bits,UhdmVpi.VpiGtOp,[(0,null)]));
                else if (b.Kind==SyntaxKind.EqualityExpression && b.Left is IdentifierSelectNameSyntax selected &&
                    selected.Selectors.Count==1 && selected.Selectors[0].Selector is RangeSelectSyntax
                        {Kind:SyntaxKind.SimpleRangeSelect} slice &&
                    Target(selected.Identifier.ValueText) is { } vector &&
                    scope.LookupDeclType(vector.Name) is {HasExplicitRange:true,Right:0} type &&
                    DecimalArgument(slice.Left)==type.Left && DecimalArgument(slice.Right) is int lo && lo<31 &&
                    SizedBound(b.Right) is {Value:0} zero && zero.Width==type.Left-lo+1 &&
                    vector.ObjectType!=UhdmObjectType.EnumVar)
                    rows.Add((b,vector,UhdmVpi.VpiLtOp,[(1<<lo,null)]));
                else return null;
            }
            if (rows.Count==0) return null;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.packed_set.1");
            block.AddListRef("Attributes",tag);
            foreach (var row in rows)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,row.Source,sm);
                op.SetInt("VpiOpType",row.Code);
                op.AddListRef("Operands",MakeRefObj(row.Field.Name,row.Field,op));
                foreach (var (value,label) in row.Values)
                {
                    var entry=label==null ? MakeUIntConst(value,32,false) : MakeRefObj(label.Name,label,op);
                    entry.Parent=op;
                    op.AddListRef("Operands",entry);
                }
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }

        private UhdmNode? ReductionPin(ConstraintBlockSyntax body,ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count!=1 || body.Items.Items.First() is not ExpressionConstraintSyntax term ||
                !term.Soft.IsEmpty || term.Expr is not BinaryExpressionSyntax
                { Kind:SyntaxKind.EqualityExpression, Left:IdentifierNameSyntax dest,
                  Right:PrefixUnaryExpressionSyntax { Operand:IdentifierNameSyntax source } unary } eq ||
                eq.Attributes.Count!=0 || unary.Attributes.Count!=0 || unary.Kind is not
                    (SyntaxKind.UnaryBitwiseXorExpression or SyntaxKind.UnaryBitwiseAndExpression or
                     SyntaxKind.UnaryBitwiseOrExpression)) return null;
            UhdmNode? Field(IdentifierNameSyntax id) =>
                cls.GetFieldList("Variables").FirstOrDefault(v=>v.Name==id.Identifier.ValueText &&
                    v.ObjectType==UhdmObjectType.BitVar && v.GetFieldInt("VpiRandType")==2 &&
                    !v.GetFieldBool("VpiSigned") && v.GetFieldBool("VpiAutomatic"));
            if (Field(dest) is not { } output || output.GetFieldInt("VpiSize")!=1 ||
                Field(source) is not { } input || input==output) return null;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.reduction_pin.1");
            block.AddListRef("Attributes",tag);
            block.AddListRef("Constraint_items",LowerExpr(eq,scope,block,sm));
            return block;
        }

        // An integral expression with a constant exponent can share the
        // normal expression emitter. Keep all companion predicates under
        // the same contract, including implication and both conditional arms.
        private UhdmNode? WordPredicates(ConstraintBlockSyntax body, ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            int budget=512;
            bool Pure(ExpressionSyntax value,int depth)
            {
                if (depth>24 || --budget<0) return false;
                bool Child(ExpressionSyntax item)=>Pure(item,depth+1);
                switch (value)
                {
                    case ParenthesizedExpressionSyntax p: return Child(p.Expression);
                    case IdentifierNameSyntax id:
                        return scope.LookupDecl(id.Identifier.ValueText) is { } f && f.Parent==cls &&
                            f.ObjectType is UhdmObjectType.IntVar or UhdmObjectType.BitVar &&
                            f.GetFieldBool("VpiAutomatic") && f.GetFieldInt("VpiSize") is >0 and <=32;
                    case BinaryExpressionSyntax b:
                        return b.Attributes.Count==0 && BinaryVpiOp(b.Kind)!=0 &&
                            (b.Kind!=SyntaxKind.PowerExpression || b.Right is IntegerVectorExpressionSyntax ||
                                DecimalArgument(b.Right)!=null) && Child(b.Left) && Child(b.Right);
                    case PrefixUnaryExpressionSyntax unary:
                        return unary.Attributes.Count==0 && unary.Kind is SyntaxKind.UnaryMinusExpression or
                            SyntaxKind.UnaryBitwiseNotExpression or SyntaxKind.UnaryLogicalNotExpression && Child(unary.Operand);
                    case ConditionalExpressionSyntax choice:
                        return choice.Predicate.Conditions.Count==1 && Child(choice.Predicate.Conditions.FirstNode!.Expr) &&
                            Child(choice.Left) && Child(choice.Right);
                    case ConcatenationExpressionSyntax concat:
                        return concat.Expressions.Nodes.All(Child);
                    case IdentifierSelectNameSyntax sel:
                        return sel.Selectors.Count==1 && sel.Selectors[0].Selector is RangeSelectSyntax
                            {Kind:SyntaxKind.SimpleRangeSelect} part && DecimalArgument(part.Left)!=null &&
                            DecimalArgument(part.Right)!=null && scope.LookupDecl(sel.Identifier.ValueText)?.Parent==cls;
                    case CastExpressionSyntax cast:
                        return TryResolveTypeExpr(cast.Left,scope,cls,sm) is TypeInfo ti &&
                            ti.VarKind is UhdmObjectType.IntVar or UhdmObjectType.BitVar &&
                            ti.Width is >0 and <=64 && Child(cast.Right.Expression);
                    case IntegerVectorExpressionSyntax literal:
                        return literal.Value.RawText.IndexOfAny(['x','X','z','Z','?'])<0;
                    default: return DecimalArgument(value)!=null;
                }
            }
            bool Visit(ConstraintItemSyntax item,UhdmNode parent,string list,int depth)
            {
                if (depth>12 || --budget<0) return false;
                if (item is ConstraintBlockSyntax group)
                    return group.Items.Count!=0 && group.Items.Items.All(i=>Visit(i,parent,list,depth+1));
                if (item is ExpressionConstraintSyntax term && term.Soft.IsEmpty && Pure(term.Expr,0))
                {
                    parent.AddListRef(list,LowerExpr(term.Expr,scope,parent,sm));
                    return true;
                }
                var branch=item as ConditionalConstraintSyntax;
                var arrow=item as ImplicationConstraintSyntax;
                var test=branch?.Condition ?? arrow?.Left;
                if (test==null || !Pure(test,0)) return false;
                var node=db.Create(branch?.ElseClause==null ? UhdmObjectType.ConstrIf:UhdmObjectType.ConstrIfElse);
                node.Parent=parent;
                SetLoc(node,item,sm);
                parent.AddListRef(list,node);
                node.SetRef("Condition",LowerExpr(test,scope,node,sm));
                return Visit(branch?.Constraints ?? arrow!.Constraints,node,"Constraint_exprs",depth+1) &&
                    (branch?.ElseClause==null || Visit(branch.ElseClause.Constraints,node,"Else_constraint_exprs",depth+1));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.word_predicates.1");
            block.AddListRef("Attributes",tag);
            return Visit(body,block,"Constraint_items",0) ? block:null;
        }

        private UhdmNode? BitPredicate(ConstraintBlockSyntax body, ScopeContext scope,UhdmNode cls,SourceManager sm)
        {
            if (body.Items.Count!=1 || body.Items.Items.First() is not ExpressionConstraintSyntax term ||
                !term.Soft.IsEmpty) return null;
            bool hasBuiltin=false;
            bool Valid(ExpressionSyntax expr,int depth=0)
            {
                if (depth>16) return false;
                if (expr is IdentifierNameSyntax id)
                    return cls.GetFieldList("Variables").Any(v=>v.Name==id.Identifier.ValueText &&
                        v.GetFieldInt("VpiRandType")==2 && v.GetFieldBool("VpiAutomatic"));
                if (expr is BinaryExpressionSyntax b)
                    return b.Attributes.Count==0 && b.Kind is SyntaxKind.EqualityExpression or SyntaxKind.AddExpression &&
                        Valid(b.Left,depth+1) && Valid(b.Right,depth+1);
                if (expr is CastExpressionSyntax cast)
                    return DecimalArgument(cast.Left) is >=1 and <=64 && Valid(cast.Right.Expression,depth+1);
                if (expr is InvocationExpressionSyntax { Left:SystemNameSyntax sys, Arguments:{ } args } inv &&
                    inv.Attributes.Count==0 && sys.SystemIdentifier.ValueText is
                        "$countones" or "$onehot" or "$onehot0" or "$countbits" or "$clog2")
                {
                    hasBuiltin=true;
                    bool controls=sys.SystemIdentifier.ValueText=="$countbits";
                    // Count argument nodes only. The syntax list also stores commas.
                    int i=0;
                    foreach (var arg in args.Parameters.Nodes)
                    {
                        if (arg is not OrderedArgumentSyntax ordered || UnwrapPropExpr(ordered.Expr) is not { } inner)
                            return false;
                        if (i++==0 ? !Valid(inner,depth+1) :
                            inner is not LiteralExpressionSyntax {Literal.RawText:"'0" or "'1"}) return false;
                    }
                    return i==(controls ? 2 : 1);
                }
                return DecimalArgument(expr)!=null || SizedBound(expr)!=null;
            }
            if (!Valid(term.Expr) || !hasBuiltin) return null;
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var tag=db.Create(UhdmObjectType.Attribute);
            tag.Parent=block;
            tag.SetString("VpiName","vfe.bit_predicate.1");
            block.AddListRef("Attributes",tag);
            block.AddListRef("Constraint_items",LowerExpr(term.Expr,scope,block,sm));
            return block;
        }

        // A built-in process handle is a distinct class type per design.
        // All variables and self() expressions share declaration identity.
        private readonly Dictionary<UhdmNode, long> builtinFormalDefaults = new(ReferenceEqualityComparer.Instance);
        private TypeInfo? processType;
        private TypeInfo? semaphoreType;
        private readonly Dictionary<string, TypeInfo> mailboxTypes = new(StringComparer.Ordinal);

        private TypeInfo BuiltinIntType(bool twoState = true)
        {
            var ts = db.Create(twoState ? UhdmObjectType.IntTypespec : UhdmObjectType.IntegerTypespec);
            ts.Parent = rootScope.ScopeNode;
            ts.SetBool("VpiSigned", true);
            return new TypeInfo { Typespec = ts, Width = 32, IsTwoState = twoState, IsSigned = true, VarKind = twoState ? UhdmObjectType.IntVar : UhdmObjectType.IntegerVar };
        }

        private TypeInfo BuiltinStringType()
        {
            var ts = db.Create(UhdmObjectType.StringTypespec);
            ts.Parent = rootScope.ScopeNode;
            return new TypeInfo { Typespec = ts, Width = 64, IsTwoState = true, VarKind = UhdmObjectType.StringVar };
        }

        private TypeInfo BuiltinLogic64Type()
        {
            var ts = db.Create(UhdmObjectType.LogicTypespec);
            ts.Parent = rootScope.ScopeNode;
            ts.AddListRef("Ranges", MakeRange(63, 0, ts));
            return new TypeInfo { Typespec = ts, Width = 64, HasExplicitRange = true, Left = 63, Right = 0, VarKind = UhdmObjectType.LogicVar };
        }

        private void AddBuiltinMethod(UhdmNode ownerCls, string mname, bool isTask, bool isStatic, TypeInfo? retTi,
            params (string Name, TypeInfo Type, int Dir, long? DefaultVal)[] formals)
        {
            var fn = db.Create(isTask ? UhdmObjectType.Task : UhdmObjectType.Function);
            fn.Parent = ownerCls;
            fn.SetString("VpiName", mname);
            fn.SetString("VpiFullName", ownerCls.Name + "::" + mname);
            fn.SetBool("VpiAutomatic", !isStatic);
            if (!isTask && retTi is { } rt)
            {
                var ret = CreateVarNode(rt, mname, fn);
                fn.SetRef("Return", ret);
                fn.SetInt("VpiSize", rt.Width);
                fn.SetBool("VpiSigned", rt.IsSigned);
            }
            foreach (var (fname, ft, dir, defVal) in formals)
            {
                var io = db.Create(UhdmObjectType.IoDecl);
                io.Parent = fn;
                io.SetString("VpiName", fname);
                io.SetInt("VpiDirection", dir);
                io.SetInt("VpiSize", ft.Width);
                io.SetBool("VpiSigned", ft.IsSigned);
                if (ft.Typespec is not null) io.SetRef("Typespec", WrapRefTypespec(ft.Typespec, io));
                if (defVal is long dv)
                {
                    builtinFormalDefaults[io] = dv;
                    var defConst = MakeUIntConst(dv, ft.Width, ft.IsSigned);
                    defConst.Parent = io;
                    io.SetRef("Expr", defConst);
                }
                fn.AddListRef("Io_decls", io);
            }
            ownerCls.AddListRef("Task_funcs", fn);
        }

        private TypeInfo ProcessType()
        {
            if (processType is { } known) return known;
            var design=rootScope.ScopeNode!;
            var cls=db.Create(UhdmObjectType.ClassDefn);
            cls.Parent=design;
            cls.SetString("VpiName","std::process");
            cls.SetString("VpiFullName","std::process");
            design.AddListRef("AllClasses",cls);
            var marker=db.Create(UhdmObjectType.Attribute);
            marker.Parent=cls;
            marker.SetString("VpiName","vfe.process.1");
            marker.SetString("VpiValue","1");
            cls.AddListRef("Attributes",marker);
            var ts=db.Create(UhdmObjectType.ClassTypespec);
            ts.Parent=cls;
            ts.SetString("VpiName","std::process");
            ts.SetRef("Class_defn",cls);
            cls.AddListRef("Class_typespecs",ts);
            var type=new TypeInfo {Typespec=ts, Width=64, IsTwoState=true, VarKind=UhdmObjectType.ClassVar};
            processType=type;

            var intTi = BuiltinIntType();
            var strTi = BuiltinStringType();
            var stateEnum = db.Create(UhdmObjectType.EnumTypespec);
            stateEnum.Parent = cls;
            stateEnum.SetString("VpiName", "state");
            stateEnum.SetRef("Base_typespec", intTi.Typespec!);
            cls.AddListRef("Typespecs", stateEnum);
            var procEnv = new ScopeContext { ScopeNode = cls, Parent = rootScope, HierPath = "std::process" };
            var stateNames = new[] { "FINISHED", "RUNNING", "WAITING", "SUSPENDED", "KILLED" };
            for (int i = 0; i < stateNames.Length; i++)
            {
                var ec = db.Create(UhdmObjectType.EnumConst);
                ec.Parent = stateEnum;
                ec.SetString("VpiName", stateNames[i]);
                ec.SetInt("VpiSize", 32);
                ec.SetString("VpiValue", "UINT:" + i.ToString(CultureInfo.InvariantCulture));
                ec.SetString("VpiDecompile", i.ToString(CultureInfo.InvariantCulture));
                stateEnum.AddListRef("Enum_consts", ec);
                var bits = ConstBits.FromI64(i, 32, true);
                procEnv.Enums[stateNames[i]] = new EnumConstInfo(stateNames[i], i, bits, ec, true);
                procEnv.WideParams[stateNames[i]] = bits;
            }
            var stateTi = new TypeInfo { Typespec = stateEnum, Width = 32, IsTwoState = true, IsSigned = true, VarKind = UhdmObjectType.EnumVar };
            procEnv.Typedefs["state"] = stateTi;
            classEnvironments[cls] = procEnv;

            AddBuiltinMethod(cls, "self", isTask: false, isStatic: true, type);
            AddBuiltinMethod(cls, "status", isTask: false, isStatic: false, stateTi);
            AddBuiltinMethod(cls, "kill", isTask: false, isStatic: false, null);
            AddBuiltinMethod(cls, "suspend", isTask: false, isStatic: false, null);
            AddBuiltinMethod(cls, "resume", isTask: false, isStatic: false, null);
            AddBuiltinMethod(cls, "await", isTask: true, isStatic: false, null);
            AddBuiltinMethod(cls, "srandom", isTask: false, isStatic: false, null, ("seed", intTi, UhdmVpi.VpiInput, null));
            AddBuiltinMethod(cls, "get_randstate", isTask: false, isStatic: false, strTi);
            AddBuiltinMethod(cls, "set_randstate", isTask: false, isStatic: false, null, ("state", strTi, UhdmVpi.VpiInput, null));
            return type;
        }

        private TypeInfo SemaphoreType()
        {
            if (semaphoreType is { } known) return known;
            var design = rootScope.ScopeNode!;
            var cls = db.Create(UhdmObjectType.ClassDefn);
            cls.Parent = design;
            cls.SetString("VpiName", "std::semaphore");
            cls.SetString("VpiFullName", "std::semaphore");
            design.AddListRef("AllClasses", cls);
            var marker = db.Create(UhdmObjectType.Attribute);
            marker.Parent = cls;
            marker.SetString("VpiName", "vfe.semaphore.1");
            marker.SetString("VpiValue", "1");
            cls.AddListRef("Attributes", marker);
            var ts = db.Create(UhdmObjectType.ClassTypespec);
            ts.Parent = cls;
            ts.SetString("VpiName", "std::semaphore");
            ts.SetRef("Class_defn", cls);
            cls.AddListRef("Class_typespecs", ts);
            var type = new TypeInfo { Typespec = ts, Width = 64, IsTwoState = true, VarKind = UhdmObjectType.ClassVar };
            semaphoreType = type;

            var intTi = BuiltinIntType();
            classEnvironments[cls] = new ScopeContext { ScopeNode = cls, Parent = rootScope, HierPath = "std::semaphore" };
            AddBuiltinMethod(cls, "new", isTask: false, isStatic: false, type, ("keyCount", intTi, UhdmVpi.VpiInput, 0));
            AddBuiltinMethod(cls, "put", isTask: false, isStatic: false, null, ("keyCount", intTi, UhdmVpi.VpiInput, 1));
            AddBuiltinMethod(cls, "get", isTask: true, isStatic: false, null, ("keyCount", intTi, UhdmVpi.VpiInput, 1));
            AddBuiltinMethod(cls, "try_get", isTask: false, isStatic: false, intTi, ("keyCount", intTi, UhdmVpi.VpiInput, 1));
            return type;
        }

        private static string TypeKey(TypeInfo ti) =>
            $"{ti.VarKind}:{ti.Width}:{(ti.IsSigned ? 1 : 0)}:{(ti.IsTwoState ? 1 : 0)}:{ti.Typespec?.Name ?? ti.Typespec?.ObjectType.ToString() ?? ""}";

        private TypeInfo MailboxType(TypeInfo? elemType)
        {
            string key = elemType is { } et ? TypeKey(et) : string.Empty;
            if (mailboxTypes.TryGetValue(key, out var cached)) return cached;

            string clsName = key.Length == 0 ? "std::mailbox" : $"std::mailbox#{mailboxTypes.Count + 1}";
            var design = rootScope.ScopeNode!;
            var cls = db.Create(UhdmObjectType.ClassDefn);
            cls.Parent = design;
            cls.SetString("VpiName", clsName);
            cls.SetString("VpiFullName", clsName);
            design.AddListRef("AllClasses", cls);
            var marker = db.Create(UhdmObjectType.Attribute);
            marker.Parent = cls;
            marker.SetString("VpiName", "vfe.mailbox.1");
            marker.SetString("VpiValue", key.Length == 0 ? "untyped" : key);
            cls.AddListRef("Attributes", marker);
            var ts = db.Create(UhdmObjectType.ClassTypespec);
            ts.Parent = cls;
            ts.SetString("VpiName", clsName);
            ts.SetRef("Class_defn", cls);
            cls.AddListRef("Class_typespecs", ts);
            var type = new TypeInfo { Typespec = ts, Width = 64, IsTwoState = true, VarKind = UhdmObjectType.ClassVar };
            mailboxTypes[key] = type;

            var msgTi = elemType ?? BuiltinLogic64Type();
            if (elemType is not null)
            {
                var sentinel = CreateVarNode(msgTi, "vfe_elem", cls);
                if (sentinel.ObjectType == UhdmObjectType.NamedEvent) cls.AddListRef("Named_events", sentinel);
                else cls.AddListRef("Variables", sentinel);
            }

            var intTi = BuiltinIntType();
            classEnvironments[cls] = new ScopeContext { ScopeNode = cls, Parent = rootScope, HierPath = clsName };
            AddBuiltinMethod(cls, "new", isTask: false, isStatic: false, type, ("bound", intTi, UhdmVpi.VpiInput, 0));
            AddBuiltinMethod(cls, "num", isTask: false, isStatic: false, intTi);
            AddBuiltinMethod(cls, "put", isTask: true, isStatic: false, null, ("message", msgTi, UhdmVpi.VpiInput, null));
            AddBuiltinMethod(cls, "try_put", isTask: false, isStatic: false, intTi, ("message", msgTi, UhdmVpi.VpiInput, null));
            AddBuiltinMethod(cls, "get", isTask: true, isStatic: false, null, ("message", msgTi, UhdmVpi.VpiRef, null));
            AddBuiltinMethod(cls, "try_get", isTask: false, isStatic: false, intTi, ("message", msgTi, UhdmVpi.VpiRef, null));
            AddBuiltinMethod(cls, "peek", isTask: true, isStatic: false, null, ("message", msgTi, UhdmVpi.VpiRef, null));
            AddBuiltinMethod(cls, "try_peek", isTask: false, isStatic: false, intTi, ("message", msgTi, UhdmVpi.VpiRef, null));
            return type;
        }

        private TypeInfo? ResolveBuiltinMailbox(ClassNameSyntax mbUse, ScopeContext scope, SourceManager sm)
        {
            var args = mbUse.Parameters?.Parameters.Nodes.ToArray();
            if (args is null || args.Length == 0) return MailboxType(null);
            if (args.Length != 1) return null;
            ExpressionSyntax? typeExpr = args[0] switch
            {
                OrderedParamAssignmentSyntax opa => opa.Expr,
                NamedParamAssignmentSyntax npa when npa.Name.ValueText == "T" => npa.Expr,
                _ => null
            };
            if (typeExpr is null) return null;
            var elemTi = TryResolveTypeExpr(typeExpr, scope, rootScope.ScopeNode, sm);
            return elemTi is { } et ? MailboxType(et) : null;
        }

        private static bool InClass(ScopeContext? scope)
        {
            for (;scope!=null;scope=scope.Parent)
                if (scope.ScopeNode?.ObjectType==UhdmObjectType.ClassDefn) return true;
            return false;
        }

        // Blocks add lexical scopes without changing the current instance.
        // Static class methods and class initializers have no supported
        // instance capture at the randomize call site.
        private static bool HasCallerInstance(ScopeContext? scope)
        {
            for (;scope!=null;scope=scope.Parent)
            {
                var owner=scope.ScopeNode;
                if (owner?.ObjectType is UhdmObjectType.Function or UhdmObjectType.Task)
                    return owner.Parent?.ObjectType==UhdmObjectType.ClassDefn && owner.GetFieldBool("VpiAutomatic");
                if (owner?.ObjectType==UhdmObjectType.ClassDefn) break;
            }
            return false;
        }

        private static UhdmNode? BaseClass(UhdmNode cls)
        {
            var type=cls.GetFieldRef("Extends")?.GetFieldRef("Class_typespec");
            if (type?.ObjectType==UhdmObjectType.RefTypespec) type=type.GetFieldRef("Actual_typespec");
            return type?.GetFieldRef("Class_defn");
        }

        private void EmitTextParameter(ScopeContext scope,UhdmNode cls,SyntaxNode source,string name,string value,SourceManager sm)
        {
            var type=CreateStringTs(cls);
            var parameter=db.Create(UhdmObjectType.Parameter);
            parameter.Parent=cls;
            SetLoc(parameter,source,sm);
            parameter.SetString("VpiName",name);
            parameter.SetString("VpiFullName",cls.Name+"."+name);
            parameter.SetInt("VpiConstType",UhdmVpi.VpiStringConst);
            parameter.SetString("VpiValue","STRING:"+value);
            parameter.SetInt("VpiSize",TextBytes.Count(value)*8);
            parameter.SetRef("Typespec",WrapRefTypespec(type,parameter));
            cls.AddListRef("Parameters",parameter);
            scope.DynamicTextParameters.Add(name);
            scope.StringParams[name]=value;
            scope.DeclTypes[name]=new TypeInfo {Typespec=type,Width=64,IsTwoState=true,VarKind=UhdmObjectType.StringVar};
            scope.Decls[name]=parameter;
        }

        // A call statement normally leaves its target to a lookup by name. This returns the method when a function
        // outside the class has the same name, because the method hides it (IEEE 1800 23.9).
        private static UhdmNode? HidingMethod(string name, ScopeContext scope)
        {
            static bool Method(UhdmNode? target) => target?.Parent?.ObjectType == UhdmObjectType.ClassDefn;
            if (scope.LookupFunction(name) is not { } method || !Method(method)) return null;
            ScopeContext? outer = scope;
            while (outer != null && Method(outer.LookupFunction(name))) outer = outer.Parent;
            return outer?.LookupFunction(name) != null ? method : null;
        }

        private const int MaxBaseClasses = 100_000; // Only a class that extends itself has more

        private static UhdmNode? FindClassMethod(UhdmNode? cls, string name)
        {
            for (int hop = 0; hop < MaxBaseClasses && cls != null; hop++)
            {
                foreach (var tf in cls.GetFieldList("Task_funcs"))
                    if (tf.ObjectType is UhdmObjectType.Function or UhdmObjectType.Task && tf.Name == name)
                        return tf;
                cls = BaseClass(cls);
            }
            return null;
        }

        private UhdmNode? InferReceiverClass(UhdmNode? expr, ScopeContext scope)
        {
            if (expr is null) return null;
            static UhdmNode? UnwrapClassTypespec(UhdmNode? ts, bool allowArrayElem)
            {
                for (int hop = 0; hop < 8 && ts != null; hop++)
                {
                    if (ts.ObjectType == UhdmObjectType.RefTypespec)
                        ts = ts.GetFieldRef("Actual_typespec");
                    else if (ts.ObjectType == UhdmObjectType.ClassTypespec)
                        return ts.GetFieldRef("Class_defn");
                    else if (allowArrayElem && ts.ObjectType == UhdmObjectType.ArrayTypespec)
                        ts = ts.GetFieldRef("Elem_typespec");
                    else
                        return null;
                }
                return null;
            }
            switch (expr.ObjectType)
            {
                case UhdmObjectType.RefObj:
                    if (expr.Name == "this")
                    {
                        for (var s = scope; s != null; s = s.Parent)
                            if (s.ScopeNode?.ObjectType == UhdmObjectType.ClassDefn) return s.ScopeNode;
                        return null;
                    }
                    if (expr.Name == "super")
                    {
                        for (var s = scope; s != null; s = s.Parent)
                            if (s.ScopeNode?.ObjectType == UhdmObjectType.ClassDefn)
                                return BaseClass(s.ScopeNode);
                        return null;
                    }
                    return UnwrapClassTypespec(expr.GetFieldRef("Actual_group")?.GetFieldRef("Typespec"), false);
                case UhdmObjectType.FuncCall:
                case UhdmObjectType.MethodFuncCall:
                    return UnwrapClassTypespec(expr.GetFieldRef("Function")?.GetFieldRef("Return")?.GetFieldRef("Typespec"), false);
                case UhdmObjectType.HierPath:
                    return expr.GetFieldList("Path_elems").LastOrDefault() is not { } last ? null :
                        last.ObjectType is UhdmObjectType.BitSelect or UhdmObjectType.VarSelect ? InferReceiverClass(last, scope) :
                        UnwrapClassTypespec(last.GetFieldRef("Actual_group")?.GetFieldRef("Typespec"), false);
                case UhdmObjectType.IndexedPartSelect:
                case UhdmObjectType.BitSelect:
                case UhdmObjectType.VarSelect:
                {
                    var selected = expr.GetFieldRef("Actual_group");
                    while (selected?.ObjectType == UhdmObjectType.ArrayVar) selected = selected.GetFieldList("Variables").FirstOrDefault();
                    return UnwrapClassTypespec(selected?.GetFieldRef("Typespec"), true);
                }
                default:
                    return null;
            }
        }

        // The steps of a member path carry no declaration, so follow the classes in the source.
        private UhdmNode? ReceiverClass(ExpressionSyntax expr, ScopeContext scope)
        {
            expr = StripParens(expr);
            if (expr.Kind == SyntaxKind.ThisHandle || expr is IdentifierNameSyntax { Identifier.ValueText: "this" })
            {
                for (var s = scope; s != null; s = s.Parent)
                    if (s.ScopeNode?.ObjectType == UhdmObjectType.ClassDefn) return s.ScopeNode;
                return null;
            }
            var (declaration, selects) = ReceiverStep(expr, scope);
            for (; selects > 0 && declaration?.ObjectType == UhdmObjectType.ArrayVar; selects--)
                declaration = declaration.GetFieldList("Variables").FirstOrDefault();
            return selects <= 0 && declaration?.ObjectType != UhdmObjectType.ArrayVar &&
                UnwrapRefTypespec(declaration?.GetFieldRef("Typespec")) is { ObjectType: UhdmObjectType.ClassTypespec } type ? type.GetFieldRef("Class_defn") : null;
        }

        private (UhdmNode? Declaration, int Selects) ReceiverStep(ExpressionSyntax expr, ScopeContext scope)
        {
            expr = StripParens(expr);
            UhdmNode? Member(ExpressionSyntax owner, string name) =>
                ReceiverClass(owner, scope) is { } cls && classEnvironments.TryGetValue(cls, out var environment) ? environment.LookupDecl(name) : null;
            switch (expr)
            {
                case IdentifierNameSyntax id: return (scope.LookupDecl(id.Identifier.ValueText), 0);
                case IdentifierSelectNameSyntax select: return (scope.LookupDecl(select.Identifier.ValueText), AxesOf(select.Selectors.Count));
                case MemberAccessExpressionSyntax access: return (Member(access.Left, access.Name.ValueText), 0);
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierNameSyntax member } path: return (Member(path.Left, member.Identifier.ValueText), 0);
                case ScopedNameSyntax { Separator.Kind: TokenKind.Dot, Right: IdentifierSelectNameSyntax member } path:
                    return (Member(path.Left, member.Identifier.ValueText), AxesOf(member.Selectors.Count));
                case ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax shared }:
                    return (PackageDeclaration(package.Identifier.ValueText, shared.Identifier.ValueText), 0);
                case ScopedNameSyntax { Separator.Kind: TokenKind.DoubleColon, Left: IdentifierNameSyntax package, Right: IdentifierSelectNameSyntax shared }:
                    return (PackageDeclaration(package.Identifier.ValueText, shared.Identifier.ValueText), AxesOf(shared.Selectors.Count));
                case ElementSelectExpressionSyntax element:
                {
                    var (declaration, selects) = ReceiverStep(element.Left, scope);
                    return (declaration, Math.Max(selects, 1));
                }
                default: return (null, 0);
            }

            // One declaration level can hold several fixed dimensions.
            static int AxesOf(int selectors) => Math.Min(selectors, 1);
        }

        private UhdmNode? FindHierarchicalScopeFn(ExpressionSyntax? targetExpr, string methodName, ScopeContext scope)
        {
            if (targetExpr is null) return null;
            var parts = new List<string>();
            if (!CollectDottedPartsEval(targetExpr, scope, parts) || parts.Count == 0) return null;
            ScopeContext? cur = scope.LookupChildScope(parts[0]) ?? scope.ArrayChild(parts[0]);
            for (int i = 1; i < parts.Count && cur != null; i++)
                cur = cur.ChildScopes.GetValueOrDefault(parts[i]) ?? cur.ArrayChild(parts[i]);
            return cur?.Functions.GetValueOrDefault(methodName);
        }

        // Method calls have an evaluated receiver. A string name alone
        // loses both null checks and the instance used for dynamic dispatch.
        private UhdmNode? MethodCall(ExpressionSyntax expression, ArgumentListSyntax? arguments,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task)
        {
            var method=expression as MemberAccessExpressionSyntax;
            if (!task && method?.Name.ValueText=="triggered" && (arguments==null || arguments.Parameters.Count==0) &&
                TryLowerTriggered(method.Left, expression, scope, owner, sm) is { } trig)
                return trig;
            if (method?.Left is IdentifierNameSyntax receiver &&
                scope.LookupBinding(receiver.Identifier.ValueText) is { } binding)
                return InterfaceCall(binding,method,arguments,scope,owner,sm,task);
            if (method?.Left is MemberAccessExpressionSyntax { Left: IdentifierNameSyntax rootIf } mpRecv &&
                scope.LookupBinding(rootIf.Identifier.ValueText) is { } rootBinding &&
                interfaces.TryGetValue(rootBinding.Type, out var mpDef) &&
                InterfaceHasModport(mpDef, mpRecv.Name.ValueText))
                return InterfaceCall(rootBinding.Restrict(mpDef, mpRecv.Name.ValueText), method, arguments, scope, owner, sm, task);
            if (method==null && !(expression is IdentifierNameSyntax bare && bare.Identifier.ValueText=="randomize" &&
                InClass(scope) && HasCallerInstance(scope) && scope.LookupFunction("randomize")==null &&
                arguments?.Parameters.Count==1 && arguments.Parameters.FirstNode is OrderedArgumentSyntax single &&
                UnwrapPropExpr(single.Expr)?.Kind==SyntaxKind.NullLiteralExpression)) return null;
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,expression,sm);
            call.SetString("VpiName",method?.Name.ValueText ?? "randomize");
            call.SetRef("Prefix",method==null ? MakeRefObj("this",null,call) :
                // `row[1].col[2].f()`: the last index chooses a block or an instance, not an element of a variable.
                method.Left is ElementSelectExpressionSyntax && ScopePath(method.Left,scope) is { Count: >1 } path ? BuildHierPath(path,method.Left,scope,call,sm) :
                LowerExpr(method.Left,scope,call,sm));
            // The result is a queue of receiver values, never keys. Share
            // the element declaration's actual type through a new reference.
            if (!task && call.Name is "min" or "max" &&
                call.GetFieldRef("Prefix")?.GetFieldRef("Actual_group") is {ObjectType:UhdmObjectType.ArrayVar} collection &&
                collection.GetFieldList("Variables").FirstOrDefault()?.GetFieldRef("Typespec")?
                    .GetFieldRef("Actual_typespec") is { } element)
            {
                if (arguments?.Parameters.Count>0)
                    AddError($"VFE_UNSUPPORTED_ARRAY_METHOD {call.File}:{call.LineNo} {call.Name} arguments require a projection");
                var result=db.Create(UhdmObjectType.ArrayTypespec);
                result.Parent=call;
                SetLoc(result,expression,sm);
                result.SetInt("VpiArrayType",UhdmVpi.VpiQueueArray);
                result.SetRef("Elem_typespec",WrapRefTypespec(element,result));
                call.SetRef("Typespec",WrapRefTypespec(result,call));
            }
            if (options.NoTiming && !scope.TimingOff) CheckBuiltinTiming(call, scope);
            if (method!=null && call.Name=="randomize" && !InPackage(call)) NoteRandomized(ReceiverClass(method.Left,scope));
            UhdmNode? targetMethod = null;
            if (method != null && call.Name is not ("randomize" or "srandom" or "get_randstate" or "set_randstate" or
                "rand_mode" or "constraint_mode" or "pre_randomize" or "post_randomize"))
            {
                var recvCls = InferReceiverClass(call.GetFieldRef("Prefix"), scope) ?? ReceiverClass(method.Left, scope);
                targetMethod = recvCls != null
                    ? FindClassMethod(recvCls, call.Name)
                    : FindHierarchicalScopeFn(method.Left, call.Name, scope) ??
                        (VirtualInterface(method.Left, scope) is { } view ? RoutineBehind(view, call.Name) : null);
                if (targetMethod == null && !interfacesKnown && VirtualInterface(method.Left, scope) is { } later && !interfaceScopes.ContainsKey(later))
                {
                    lateArguments.Add(() => PassArguments(RoutineBehind(later, call.Name)));
                    return call;
                }
                if (targetMethod == null && !interfacesKnown && IsLaterScope(method.Left, scope))
                {
                    lateArguments.Add(() => PassArguments(FindHierarchicalScopeFn(method.Left, call.Name, scope)));
                    return call;
                }
            }
            PassArguments(targetMethod);
            return call;

            UhdmNode LowerMethodActual(ExpressionSyntax value)
            {
                var actual=LowerExpr(value,scope,call,sm);
                // A positional pattern is context typed by its formal or
                // queue element. A plain concatenation cannot replace it.
                // Keep legacy concatenation lowering for scalar consumers.
                if (value is AssignmentPatternExpressionSyntax {Type:null,Pattern:SimpleAssignmentPatternSyntax p} &&
                    actual.ObjectType==UhdmObjectType.Operation && actual.GetFieldInt("VpiOpType")==UhdmVpi.VpiConcatOp &&
                    actual.GetFieldList("Operands") is {Count:>1} items && items.Count==p.Items.Nodes.Count())
                {
                    var tag=db.Create(UhdmObjectType.Attribute);
                    tag.Parent=actual;
                    tag.SetString("VpiName","vfe.pattern.positional.1");
                    tag.SetString("VpiValue",items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    actual.AddListRef("Attributes",tag);
                }
                return actual;
            }
            void PassArguments(UhdmNode? routine)
            {
                if (routine != null)
                {
                    BindCallArguments(call, routine, arguments, scope, sm, LowerMethodActual);
                }
                else if (arguments!=null)
                    foreach (var a in arguments.Parameters.Nodes)
                        if (a is OrderedArgumentSyntax arg && UnwrapPropExpr(arg.Expr) is { } value)
                        {
                            // Null requests a feasibility check with every field
                            // held as state. An integer zero is never equivalent.
                            if (call.Name=="randomize" && value.Kind==SyntaxKind.NullLiteralExpression)
                            {
                                var marker=db.Create(UhdmObjectType.SysFuncCall);
                                marker.Parent=call;
                                marker.SetString("VpiName","vfe.check_only.1");
                                SetLoc(marker,value,sm);
                                call.AddListRef("Tf_call_args",marker);
                            }
                            else if (call.Name is "push_back" or "push_front" &&
                                call.GetFieldRef("Prefix") is {ObjectType:UhdmObjectType.RefObj} prefix &&
                                prefix.GetFieldRef("Actual_group") is { } queue && sequenceAxes.ContainsKey(queue))
                                call.AddListRef("Tf_call_args",SequenceRow(value,queue,scope,call,sm));
                            else if (call.Name is "exists" or "delete")
                                call.AddListRef("Tf_call_args",MapIndex(call.GetFieldRef("Prefix")?.GetFieldRef("Actual_group"),value,scope,call,sm));
                            else
                            {
                                // An element that is an array itself keeps even a pattern of one item apart.
                                var rows=call.Name is "push_back" or "push_front" or "insert" && method!=null ? NestedTarget(method.Left,scope) : null;
                                int levels=rows is { } outer ? nestedAxes[outer.Array].Length-outer.Selected-1 : 0;
                                bool row=levels>0;
                                if (call.Name is "push_back" or "push_front" or "insert" && method!=null)
                                    TypePatterns(value,ElementType(row ? rows!.Value.Array : call.GetFieldRef("Prefix")?.GetFieldRef("Actual_group") is { } own &&
                                        (own.ObjectType==UhdmObjectType.ArrayVar || sequenceFormals.Contains(own)) ? own : LookupContainer(method.Left,scope)),levels,sm);
                                call.AddListRef("Tf_call_args",row ? StripParens(value) is AssignmentPatternExpressionSyntax or ConcatenationExpressionSyntax
                                    ? NestedValue(value,rows!.Value.Array,rows.Value.Selected+1,scope,call,sm)
                                    : AsSequence(value,()=>LowerMethodActual(value)) : LowerMethodActual(value));
                            }
                        }
                        else AddError($"VFE_UNSUPPORTED_METHOD_ARGUMENT {call.File}:{call.LineNo} expected positional argument");
            }
        }

        // The same input binding works for an explicit receiver only
        // when local:: unambiguously selects the caller. Bare names on
        // implicit receivers are checked for shadowing at generation.
        private UhdmNode? InputEqualities(ArrayOrRandomizeMethodExpressionSyntax aw,ConstraintBlockSyntax body,
            ScopeContext scope,UhdmNode owner,SourceManager sm,bool task,ExpressionSyntax? receiver=null)
        {
            if (body.Items.Count==0) return null;
            List<(BinaryExpressionSyntax Expr,string Field,UhdmNode Input)> terms=[];
            foreach (var part in body.Items.Items)
            {
                if (part is not ExpressionConstraintSyntax { Expr: BinaryExpressionSyntax b } term ||
                    !term.Soft.IsEmpty || b.Attributes.Count!=0 || b.Kind!=SyntaxKind.EqualityExpression ||
                    b.Left is not IdentifierNameSyntax lhs) return null;
                var rhs=receiver==null ? b.Right as IdentifierNameSyntax :
                    b.Right is ScopedNameSyntax {Left.Kind:SyntaxKind.LocalScope, Separator.Kind:TokenKind.DoubleColon,
                        Right:IdentifierNameSyntax name} ? name : null;
                if (rhs==null || scope.LookupDecl(rhs.Identifier.ValueText) is not { ObjectType: UhdmObjectType.IoDecl } input ||
                    input.GetFieldInt("VpiDirection")!=UhdmVpi.VpiInput ||
                    input.GetFieldInt("VpiSize") is <1 or >32) return null;
                terms.Add((b,lhs.Identifier.ValueText,input));
            }
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,aw,sm);
            call.SetString("VpiName","randomize");
            call.SetRef("Prefix",receiver==null ? MakeRefObj("this",null,call) : LowerExpr(receiver,scope,call,sm));
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call;
            SetLoc(block,aw,sm);
            call.SetRef("With",block);
            block.SetBool("VpiIsConstraintEnabled",true);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName",receiver==null ? "vfe.hard_intervals.9" : "vfe.hard_intervals.6");
            if (aw.FirstToken() is { } first && first.Location.Valid)
                attr.SetString("VpiValue",sm.GetLineText(first.Location) ?? string.Empty);
            block.AddListRef("Attributes",attr);
            foreach (var (expr,field,input) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",UhdmVpi.VpiEqOp);
                op.AddListRef("Operands",MakeRefObj(field,null,op));
                op.AddListRef("Operands",MakeRefObj(input.Name,input,op));
                block.AddListRef("Constraint_items",op);
            }
            return call;
        }

        // Preserve both the unsigned size and the literal bits. Unknown
        // digits, oversized endpoints and reversed ranges fail closed.
        // Only direct, side-effect-free projections may enter a constraint
        // draw. Preserve the method and every argument (including unused
        // inputs), so candidate evaluation never reads old member storage.
        private bool ProjectionCall(BinaryExpressionSyntax relation,ScopeContext scope,UhdmNode cls,
            List<FunctionDeclarationSyntax> methods)
        {
            if (relation.Attributes.Count!=0 || relation.Kind is not (SyntaxKind.EqualityExpression or
                SyntaxKind.GreaterThanEqualExpression or SyntaxKind.LessThanEqualExpression) ||
                relation.Left is not IdentifierNameSyntax left ||
                relation.Right is not InvocationExpressionSyntax {Left:IdentifierNameSyntax fn, Arguments:{ } args} inv ||
                inv.Attributes.Count!=0 || scope.LookupFunction(fn.Identifier.ValueText) is not { } func ||
                func.Parent!=cls || func.GetFieldBool("VpiVirtual") || !func.GetFieldBool("VpiAutomatic")) return false;
            var candidates=methods.Where(m=>ExtractNameText(m.Prototype.Name)==fn.Identifier.ValueText).ToArray();
            if (candidates.Length!=1 || candidates[0] is not { Kind:SyntaxKind.FunctionDeclaration } method ||
                method.Items.Count!=1 || method.Prototype.PortList is not { } ports ||
                ports.Ports.Count==0 || ports.Ports.Count!=args.Parameters.Count) return false;
            var target=scope.LookupDecl(left.Identifier.ValueText);
            if (target==null || target.Parent!=cls || target.GetFieldInt("VpiRandType")!=2) return false;
            static bool Scalar(DataTypeSyntax? type)=>type is IntegerTypeSyntax {Kind:SyntaxKind.IntType or SyntaxKind.BitType};
            if (!Scalar(method.Prototype.ReturnType)) return false;
            HashSet<string> formals=new(StringComparer.Ordinal);
            foreach (var p in ports.Ports.Nodes)
                if (p is not FunctionPortSyntax fp || !(fp.Direction.IsEmpty || fp.Direction.Kind==TokenKind.InputKeyword) ||
                    !Scalar(fp.DataType) || fp.Declarator.Initializer!=null || fp.Declarator.Dimensions.Count!=0 ||
                    !formals.Add(fp.Declarator.Name.ValueText)) return false;
            foreach (var p in args.Parameters.Nodes)
                if (p is not OrderedArgumentSyntax arg || UnwrapPropExpr(arg.Expr) is not IdentifierNameSyntax actual ||
                    scope.LookupDecl(actual.Identifier.ValueText) is not { } field || field.Parent!=cls ||
                    field==target || field.GetFieldInt("VpiRandType") is not (1 or 2)) return false;
            ExpressionSyntax? expr=method.Items[0] switch
            {
                ReturnStatementSyntax ret=>ret.ReturnValue,
                ExpressionStatementSyntax {Expr:BinaryExpressionSyntax { Kind:SyntaxKind.AssignmentExpression,
                    Left:IdentifierNameSyntax result } assign} when result.Identifier.ValueText==fn.Identifier.ValueText=>assign.Right,
                _=>null
            };
            if (expr is BinaryExpressionSyntax { Kind:SyntaxKind.BinaryAndExpression or SyntaxKind.BinaryOrExpression } mask &&
                mask.Attributes.Count==0 && SizedBound(mask.Right)!=null) expr=mask.Left;
            return expr is IdentifierNameSyntax id && formals.Contains(id.Identifier.ValueText);
        }

        private UhdmNode? DeclaredRange(ConstraintBlockSyntax body,UhdmNode cls,SourceManager sm,
            ScopeContext? scope=null,List<FunctionDeclarationSyntax>? methods=null)
        {
            if (body.Items.Count==0) return null;
            static (uint Value,int Width)? Endpoint(ExpressionSyntax expr)
            {
                if (expr is LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } n &&
                    int.TryParse(n.Literal.RawText,NumberStyles.None,CultureInfo.InvariantCulture,out int decimalValue))
                    return ((uint)decimalValue,32);
                return SizedBound(expr) is {Width:<=31} bound ? bound : null;
            }
            bool preference=body.Items.Count==1 && body.Items[0] is ExpressionConstraintSyntax single &&
                !single.Soft.IsEmpty && cls.ObjectType==UhdmObjectType.ClassDefn;
            // Preserve each conjunction as a separate membership. Validate
            // the entire block before publishing any of its constraints.
            List<(InsideExpressionSyntax Inside,string Field,uint Lo,uint Hi,int Width)> terms=[];
            List<BinaryExpressionSyntax> calls=[];
            foreach (var row in body.Items.Items)
            {
                if (row is ExpressionConstraintSyntax { Expr:BinaryExpressionSyntax b } predicate &&
                    predicate.Soft.IsEmpty && scope!=null && methods!=null && ProjectionCall(b,scope,cls,methods))
                {
                    calls.Add(b);
                    continue;
                }
                if (row is not ExpressionConstraintSyntax { Expr: InsideExpressionSyntax inside } term ||
                    (!term.Soft.IsEmpty && !preference) || inside.Expr is not IdentifierNameSyntax field ||
                    inside.Ranges.ValueRanges.Count!=1 ||
                    inside.Ranges.ValueRanges.FirstNode is not ValueRangeExpressionSyntax range ||
                    range.Op.Kind!=TokenKind.Colon ||
                    Endpoint(range.Left) is not { } lo || Endpoint(range.Right) is not { } hi ||
                    lo.Width!=hi.Width || lo.Value>hi.Value) return null;
                terms.Add((inside,field.Identifier.ValueText,lo.Value,hi.Value,lo.Width));
            }
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=cls;
            block.SetBool("VpiIsConstraintEnabled",true);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName",calls.Count!=0 ? "vfe.function_bounds.1" :
                preference ? "vfe.soft_intervals.4" : "vfe.hard_intervals.4");
            block.AddListRef("Attributes",attr);
            foreach (var relation in calls)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,relation,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(relation.Kind));
                op.AddListRef("Operands",LowerExpr(relation.Left,scope!,op,sm));
                op.AddListRef("Operands",LowerExpr(relation.Right,scope!,op,sm));
                block.AddListRef("Constraint_items",op);
            }
            foreach (var (inside,field,lo,hi,width) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,inside,sm);
                op.SetInt("VpiOpType",UhdmVpi.VpiInsideOp);
                op.AddListRef("Operands",MakeRefObj(field,null,op));
                var span=db.Create(UhdmObjectType.Range);
                span.Parent=op;
                var left=MakeUIntConst(lo,width,width==32);
                var right=MakeUIntConst(hi,width,width==32);
                left.Parent=right.Parent=span;
                span.SetRef("Left_expr",left);
                span.SetRef("Right_expr",right);
                op.AddListRef("Operands",span);
                block.AddListRef("Constraint_items",op);
            }
            return block;
        }

        // The list after "with" controls lexical lookup, not activation.
        // Caller references keep their IoDecl through packed serialization.
        private UhdmNode? FilteredOrder(ArrayOrRandomizeMethodExpressionSyntax aw, ExpressionSyntax receiver,
            ConstraintBlockSyntax body, ScopeContext scope, UhdmNode owner, SourceManager sm, bool task)
        {
            if (receiver is not IdentifierNameSyntax root || scope.LookupDecl(root.Identifier.ValueText)==null ||
                body.Items.Count==0) return null;
            HashSet<string> filter=new(StringComparer.Ordinal);
            if (aw.Args!=null)
                foreach (var arg in aw.Args.Expressions.Nodes)
                    if (arg is not IdentifierNameSyntax id || !filter.Add(id.Identifier.ValueText)) return null;
            List<(BinaryExpressionSyntax Op,string Field,string? Peer,UhdmNode? Input,int Value)> terms=[];
            foreach (var item in body.Items.Items)
            {
                if (item is not ExpressionConstraintSyntax { Expr: BinaryExpressionSyntax b } e ||
                    !e.Soft.IsEmpty || b.Attributes.Count!=0 ||
                    b.Kind is not (SyntaxKind.LessThanExpression or SyntaxKind.GreaterThanExpression)) return null;
                string field;
                if (b.Left is IdentifierNameSyntax left && (aw.Args==null || filter.Contains(left.Identifier.ValueText)))
                    field=left.Identifier.ValueText;
                else if (aw.Args!=null && !filter.Contains(root.Identifier.ValueText) &&
                    b.Left is MemberAccessExpressionSyntax { Left: IdentifierNameSyntax obj } member &&
                    obj.Identifier.ValueText==root.Identifier.ValueText) field=member.Name.ValueText;
                else return null;
                string? peer=null;
                UhdmNode? input=null;
                int value=0;
                bool local=false;
                if (b.Right is IdentifierNameSyntax rhs) peer=rhs.Identifier.ValueText;
                else if (b.Right is ScopedNameSyntax { Right: IdentifierNameSyntax key } q &&
                    q.Left.Kind==SyntaxKind.LocalScope && q.Separator.Kind==TokenKind.DoubleColon)
                {
                    peer=key.Identifier.ValueText;
                    local=true;
                }
                else if (b.Right is not LiteralExpressionSyntax { Kind: SyntaxKind.IntegerLiteralExpression } n ||
                    n.Literal.RawText.Length>10 ||
                    !int.TryParse(n.Literal.RawText,NumberStyles.None,CultureInfo.InvariantCulture,out value)) return null;
                if (peer!=null && (local || (aw.Args!=null && !filter.Contains(peer))))
                {
                    input=scope.LookupDecl(peer);
                    if (input?.ObjectType!=UhdmObjectType.IoDecl || input.GetFieldInt("VpiDirection")!=UhdmVpi.VpiInput ||
                        input.GetFieldInt("VpiSize")!=32) return null;
                }
                terms.Add((b,field,peer,input,value));
            }
            if (aw.Args==null && !terms.Any(t=>t.Input!=null)) return null;
            var call=db.Create(task ? UhdmObjectType.MethodTaskCall : UhdmObjectType.MethodFuncCall);
            call.Parent=owner;
            SetLoc(call,aw,sm);
            call.SetString("VpiName","randomize");
            call.SetRef("Prefix",LowerExpr(receiver,scope,call,sm));
            var block=db.Create(UhdmObjectType.Constraint);
            block.Parent=call;
            SetLoc(block,body,sm);
            block.SetBool("VpiIsConstraintEnabled",true);
            call.SetRef("With",block);
            var attr=db.Create(UhdmObjectType.Attribute);
            attr.Parent=block;
            attr.SetString("VpiName","vfe.field_order.2");
            block.AddListRef("Attributes",attr);
            foreach (var (expr,field,peer,input,value) in terms)
            {
                var op=db.Create(UhdmObjectType.Operation);
                op.Parent=block;
                SetLoc(op,expr,sm);
                op.SetInt("VpiOpType",BinaryVpiOp(expr.Kind));
                var rhs=peer==null ? MakeUIntConst(value,32,true) : MakeRefObj(peer,input,op);
                rhs.Parent=op;
                SetLoc(rhs,expr.Right,sm);
                op.AddListRef("Operands",MakeRefObj(field,null,op));
                op.AddListRef("Operands",rhs);
                block.AddListRef("Constraint_items",op);
            }
            return call;
        }
    }
}
