using Vfe.Parsing;
using Vfe.Syntax;
using Vfe.Text;

namespace Vfe.Uhdm;

public sealed partial class UhdmElaborator
{
    private sealed partial class Impl
    {
        /// <summary>
        /// Last formals of subroutines that take a format string and its values, as $sformatf does. Verilator's
        /// <c>/*verilator sformat*/</c> comment or control directive asks for it (ElaborationOptions.FormatArguments).
        /// </summary>
        private readonly HashSet<UhdmNode> formatFormals = [];

        private void MarkFormatFormal(FunctionPrototypeSyntax prototype, UhdmNode tf, string name)
        {
            if (prototype.PortList is not { } list || tf.GetFieldList("Io_decls") is not { Count: > 0 } formals) return;
            var last = formals[^1];
            if (options.FormatArguments.Contains((name, last.Name)) || AsksForFormat(list.CloseParen))
                formatFormals.Add(last);

            static bool AsksForFormat(Token next)
            {
                if (next.IsEmpty) return false;
                foreach (var t in next.TriviaList)
                    if (t.Kind is TriviaKind.BlockComment or TriviaKind.LineComment &&
                        VerilatorMetacomments.CommentBody(t.ToText()) == "sformat")
                        return true;
                return false;
            }
        }

        /// <summary>The text that a format and its values produce, for a formal marked by <see cref="MarkFormatFormal"/>.</summary>
        private UhdmNode FormatActual(ExpressionSyntax format, List<ExpressionSyntax> values, ScopeContext scope,
            UhdmNode parent, SourceManager sm)
        {
            var text = db.Create(UhdmObjectType.SysFuncCall);
            text.Parent = parent;
            SetLoc(text, format, sm);
            text.SetString("VpiName", "$sformatf");
            text.AddListRef("Tf_call_args", LowerExpr(format, scope, text, sm));
            foreach (var value in values)
                text.AddListRef("Tf_call_args", LowerExpr(value, scope, text, sm));
            return text;
        }
    }
}
