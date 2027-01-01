using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        /// <summary>
        /// The width of a signal of an instance that comes later in its module, as in
        /// `logic [$bits(dut.address)-1:0] address; Dut dut(address);`. The instance has no signals yet, so this reads its
        /// source. Null for a signal whose type doesn't follow from the source and the instance's parameters.
        /// </summary>
        private long? LaterSignalWidth(ScopeContext scope, List<string> path)
        {
            if (path.Count < 2 || scope.LookupDecl(path[0]) is not null || DefinitionOf(scope) is not { } definition) return null;
            for (int i = 0; i + 1 < path.Count; i++)
            {
                var (type, instance) = FindHiInstInMembers(definition.Syntax.Members.Items, path[i]);
                if (type is null || instance?.Decl is not { Dimensions.Count: 0 }) return null;
                if (!modules.TryGetValue(type.Type.ValueText, out var next) && !interfaces.TryGetValue(type.Type.ValueText, out next)) return null;
                var from = scope;
                if (type.Parameters?.Parameters.Nodes.All(p => EvalConst(p switch
                    {
                        OrderedParamAssignmentSyntax ordered => ordered.Expr,
                        NamedParamAssignmentSyntax named => named.Expr,
                        _ => null
                    }, from) is not null) == false) return null;
                scope = EvalIfaceScopeParams(next, ResolveHiParamMap(type, next, scope));
                definition = next;
            }
            return SignalWidth(definition, path[^1], scope);
        }

        // The width of what a function returns, as in $bits(f(x)). The function doesn't run.
        private long? ResultWidth(ExpressionSyntax expr, ScopeContext scope)
        {
            var call = expr as InvocationExpressionSyntax;
            var name = call?.Left ?? expr;
            if (name is SystemNameSyntax { SystemIdentifier.ValueText: var system })
                switch (system)
                {
                    case "$simparam$str": return 1024;
                    case "$simtime" or "$abstime" or "$min" or "$max" or "$simparam" or "$time" or "$realtobits": return 64;
                    case "$mti_random" or "$mti_dist_uniform" or "$sizeof" or "$fopenr" or "$fopenw" or "$fopena" or "$fputc" or
                        "$stime" or "$shortrealtobits" or "$countones" or "$countbits" or "$fopen" or "$fgetc" or "$ungetc" or "$fgets" or "$fread" or
                        "$fscanf" or "$sscanf" or "$feof" or "$ferror" or "$ftell" or "$fseek" or "$rewind" or "$test$plusargs" or "$value$plusargs" or
                        "$system" or "$urandom_range" or "$urandom" or "$random" or "$unpacked_dimensions": return 32;
                    case "$countdrivers" or "$is_signed" or "$isunknown" or "$rose" or "$fell" or "$stable" or "$changed": return 1;
                    case "$past" or "$sampled" when call?.Arguments?.Parameters.FirstNode is OrderedArgumentSyntax sampled:
                        return EvalBitsOfExpr(UnwrapPropExpr(sampled.Expr), scope);
                }
            UhdmNode? function = null;
            if (call is null) return null;
            if (name is IdentifierNameSyntax plain) function = scope.LookupFunction(plain.Identifier.ValueText);
            else if (name is ScopedNameSyntax { Left: IdentifierNameSyntax package, Right: IdentifierNameSyntax item })
            {
                EnsurePackageElaborated(package.Identifier.ValueText);
                function = pkgFunctions.GetValueOrDefault(package.Identifier.ValueText)?.GetValueOrDefault(item.Identifier.ValueText);
            }
            EnsureFunctionSignature(function);
            var type = function?.GetFieldRef("Return") is { } result ? TypeInfoFromTypespec(result.GetFieldRef("Typespec"), null)
                : TryInferExprType(call, scope, null, scope.ParameterSource ?? new SourceManager());
            return type is { AliasKind: null, AliasRange: null, AliasDims: null, Width: > 0, VarKind: not UhdmObjectType.StringVar } known ? known.Width : null;
        }

        // The source of the module that a scope belongs to.
        private ModuleDef? DefinitionOf(ScopeContext scope)
        {
            for (var at = scope; at is not null; at = at.Parent)
                if (at.ScopeNode is { ObjectType: UhdmObjectType.ModuleInst } module)
                {
                    string name = module.GetFieldString("VpiDefName") ?? "";
                    return modules.GetValueOrDefault(name.StartsWith("work@", StringComparison.Ordinal) ? name[5..] : name);
                }
            return null;
        }

        private long? SignalWidth(ModuleDef definition, string name, ScopeContext scope)
        {
            if (definition.Syntax.Header.Ports is AnsiPortListSyntax ansi)
            {
                DataTypeSyntax? type = null;
                foreach (var item in ansi.Ports.Nodes)
                {
                    if (item is not ImplicitAnsiPortSyntax port) return null;
                    if (port.Header is NetPortHeaderSyntax net) type = net.DataType;
                    else if (port.Header is not VariablePortHeaderSyntax variable) type = null;
                    else if (!variable.Direction.IsEmpty || !variable.VarKeyword.IsEmpty ||
                        variable.DataType is not ImplicitTypeSyntax { Signing.IsEmpty: true, Dimensions.Count: 0 }) type = variable.DataType;
                    if (port.Declarator.Name.ValueText == name) return DeclaredWidth(type, port.Declarator, scope);
                }
            }
            foreach (var member in definition.Syntax.Members.Items)
            {
                if (member is DataDeclarationSyntax data && data.Declarators.Nodes.FirstOrDefault(d => d.Name.ValueText == name) is { } variable)
                    return DeclaredWidth(data.Type, variable, scope);
                if (member is NetDeclarationSyntax net && net.Declarators.Nodes.FirstOrDefault(d => d.Name.ValueText == name) is { } wire)
                    return DeclaredWidth(net.Type, wire, scope);
            }
            return null;
        }

        private long? DeclaredWidth(DataTypeSyntax? type, DeclaratorSyntax declarator, ScopeContext scope)
        {
            SyntaxList<VariableDimensionSyntax> packed;
            switch (type)
            {
                case IntegerTypeSyntax integer: packed = integer.Dimensions; break;
                case ImplicitTypeSyntax bare: packed = bare.Dimensions; break;
                default: return null;
            }
            long width = ResolveTypeWidthConst(type, scope).Width;
            foreach (var dimension in packed.Items)
                if (EvalDimRange(dimension, scope) is null) return null;
            foreach (var dimension in declarator.Dimensions.Items)
            {
                if (EvalDimRange(dimension, scope, false) is not var (left, right)) return null;
                width *= Math.Abs(left - right) + 1;
            }
            return width;
        }
    }
}
