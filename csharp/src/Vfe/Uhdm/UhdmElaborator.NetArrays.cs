using Vfe.Parsing;
using Vfe.Syntax;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        // UHDM consumers resolve several drivers for the bits of a vector net, but
        // not for the elements of an unpacked array. When a module only ever selects
        // single elements of a tristate or wired net array, a packed dimension means
        // the same, so the array is declared as a vector.
        private static ModuleDeclarationSyntax PackNetArrays(ModuleDeclarationSyntax module)
        {
            if (!module.Members.Items.Any(x => x is NetDeclarationSyntax net && net.Declarators.Nodes.Any(d => IsResolvedArray(net, d)))) return module;
            var tokens = new List<Token>();
            SyntaxPrinter.VisitTokens(module, token => { if (!token.IsEmpty) tokens.Add(token); });
            var members = new List<MemberSyntax>();
            foreach (var member in module.Members.Items)
            {
                if (member is not NetDeclarationSyntax net || !net.Declarators.Nodes.Any(d => IsResolvedArray(net, d) && OnlyElementsUsed(d, tokens)))
                {
                    members.Add(member);
                    continue;
                }
                foreach (var declarator in net.Declarators.Nodes)
                {
                    bool pack = IsResolvedArray(net, declarator) && OnlyElementsUsed(declarator, tokens);
                    var type = pack ? AddPackedDimensions(net.Type, declarator.Dimensions) : net.Type;
                    var item = pack ? new DeclaratorSyntax(declarator.Name, SyntaxList<VariableDimensionSyntax>.Empty, null) : declarator;
                    members.Add(new NetDeclarationSyntax(net.Attributes, net.NetType, net.Strength, net.ExpansionHint, type, net.Delay,
                        new SeparatedSyntaxList<DeclaratorSyntax>([item]), net.Semi));
                }
            }
            return new ModuleDeclarationSyntax(module.Kind, module.Attributes, module.Header, new SyntaxList<MemberSyntax>(members), module.Endmodule, module.BlockName);
        }

        private static bool IsResolvedArray(NetDeclarationSyntax net, DeclaratorSyntax declarator) =>
            net.NetType.Kind is TokenKind.TriKeyword or TokenKind.Tri0Keyword or TokenKind.Tri1Keyword or TokenKind.TriAndKeyword or
                TokenKind.TriOrKeyword or TokenKind.WAndKeyword or TokenKind.WOrKeyword &&
            net.Type is ImplicitTypeSyntax or IntegerTypeSyntax { Kind: SyntaxKind.LogicType } &&
            declarator.Initializer == null && declarator.Dimensions.Count > 0 &&
            declarator.Dimensions.Items.All(x => x.Specifier is RangeDimensionSpecifierSyntax { Selector: BitSelectSyntax or RangeSelectSyntax { Kind: SyntaxKind.SimpleRangeSelect } });

        // Every use must select one element with an index for each dimension.
        private static bool OnlyElementsUsed(DeclaratorSyntax declarator, List<Token> tokens)
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Kind != TokenKind.Identifier || tokens[i].ValueText != declarator.Name.ValueText ||
                    tokens[i].Location == declarator.Name.Location) continue;
                // The name of a port of an instance, or of a member of something else.
                if (i > 0 && tokens[i - 1].Kind == TokenKind.Dot && i + 1 < tokens.Count && tokens[i + 1].Kind == TokenKind.OpenParenthesis) continue;
                int next = i + 1;
                for (int dimension = 0; dimension < declarator.Dimensions.Count; dimension++)
                {
                    if (next >= tokens.Count || tokens[next].Kind != TokenKind.OpenBracket) return false;
                    int depth = 0;
                    do
                    {
                        if (tokens[next].Kind is TokenKind.OpenBracket or TokenKind.OpenParenthesis) depth++;
                        else if (tokens[next].Kind is TokenKind.CloseBracket or TokenKind.CloseParenthesis) depth--;
                        else if (depth == 1 && tokens[next].Kind is TokenKind.Colon or TokenKind.PlusColon or TokenKind.MinusColon or TokenKind.Comma) return false;
                        next++;
                    } while (depth > 0 && next < tokens.Count);
                }
            }
            return true;
        }

        private static DataTypeSyntax AddPackedDimensions(DataTypeSyntax type, SyntaxList<VariableDimensionSyntax> dimensions)
        {
            var packed = new List<VariableDimensionSyntax>();
            foreach (var dimension in dimensions.Items)
            {
                // [n] stands for [0:n-1], which a packed dimension has to spell out.
                if (dimension.Specifier is not RangeDimensionSpecifierSyntax { Selector: BitSelectSyntax size }) { packed.Add(dimension); continue; }
                var at = dimension.OpenBracket.Location;
                var count = new ParenthesizedExpressionSyntax(MakeToken(TokenKind.OpenParenthesis, "(", at), size.Expr, MakeToken(TokenKind.CloseParenthesis, ")", at));
                var last = MakeBinary(SyntaxKind.SubtractExpression, count, TokenKind.Minus, "-", MakeInteger(1, at), at);
                packed.Add(new VariableDimensionSyntax(dimension.OpenBracket, new RangeDimensionSpecifierSyntax(
                    new RangeSelectSyntax(SyntaxKind.SimpleRangeSelect, MakeInteger(0, at), MakeToken(TokenKind.Colon, ":", at), last)), dimension.CloseBracket));
            }
            return type switch
            {
                ImplicitTypeSyntax implied => new ImplicitTypeSyntax(implied.Signing, new SyntaxList<VariableDimensionSyntax>([.. packed, .. implied.Dimensions.Items]), implied.Placeholder),
                IntegerTypeSyntax logic => new IntegerTypeSyntax(logic.Kind, logic.Keyword, logic.Signing, new SyntaxList<VariableDimensionSyntax>([.. packed, .. logic.Dimensions.Items])),
                _ => type,
            };
        }
    }
}
