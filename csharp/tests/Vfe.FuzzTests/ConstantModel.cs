using System.Numerics;
using System.Text;

namespace Vfe.FuzzTests;

/// <summary>
/// An untyped tree of numbers. <see cref="ConstantModel"/> turns every tree into a legal constant
/// expression, so CsCheck and Hedgehog can cut a failing tree down in any way.
/// </summary>
public sealed record RawTree(int Op, uint A, ulong B, RawTree[] Kids)
{
    public override string ToString() => $"({Op} {A} {B}{string.Concat(Kids.Select(k => " " + k))})";
}

/// <summary>A declaration of a constant. Later ones can use earlier ones.</summary>
public sealed record RawConstant(int Width, bool Signed, RawTree Value)
{
    public override string ToString() => $"[{Width} {Signed} {Value}]";
}

/// <summary>
/// Constant expressions with their values by IEEE 1800-2023 11.6 to 11.8. All values are kept as
/// unsigned <see cref="BigInteger"/>s and nothing here uses the evaluator that is being tested.
/// </summary>
internal sealed class ConstantModel
{
    private const int MaxWidth = 300;

    /// <summary>Text, self-determined width and sign, and the value in a context of a given width and sign.</summary>
    private sealed record Expr(string Text, int Width, bool Signed, Func<int, bool, BigInteger> Value)
    {
        public BigInteger Own => Value(Width, Signed);
    }

    private sealed record Declared(string Name, int Width, bool Signed, BigInteger Value);

    private readonly List<Declared> _known = [];

    /// <summary>Name, type, initializer and expected bits of each constant.</summary>
    public List<(string Name, int Width, bool Signed, string Text, BigInteger Value)> Constants { get; } = [];

    public ConstantModel(IReadOnlyList<RawConstant> constants)
    {
        foreach (var raw in constants)
        {
            var value = Build(raw.Value, true);
            // The assignment widens the expression to its target, and the expression keeps its own sign.
            var bits = Cut(value.Value(Math.Max(raw.Width, value.Width), value.Signed), raw.Width);
            string name = $"c{Constants.Count}";
            Constants.Add((name, raw.Width, raw.Signed, value.Text, bits));
            _known.Add(new Declared(name, raw.Width, raw.Signed, bits));
        }
    }

    public string Parameters()
    {
        var sb = new StringBuilder("module fuzz_top;\n");
        foreach (var c in Constants)
            sb.Append($"  localparam logic {Sign(c.Signed)}[{c.Width - 1}:0] {c.Name} = {c.Text};\n");
        return sb.Append("endmodule\n").ToString();
    }

    /// <summary>The same constants as variables of a constant function. Each parameter returns one of them.</summary>
    public string Function()
    {
        var sb = new StringBuilder("module fuzz_top;\n");
        for (int i = 0; i < Constants.Count; i++)
        {
            var last = Constants[i];
            string type = $"logic {Sign(last.Signed)}[{last.Width - 1}:0]";
            sb.Append($"  function automatic {type} f{i}();\n");
            foreach (var c in Constants.Take(i + 1))
                sb.Append($"    logic {Sign(c.Signed)}[{c.Width - 1}:0] {c.Name};\n");
            foreach (var c in Constants.Take(i + 1))
                sb.Append($"    {c.Name} = {c.Text};\n");
            sb.Append($"    return {last.Name};\n  endfunction\n");
            sb.Append($"  localparam {type} r{i} = f{i}();\n");
        }
        return sb.Append("endmodule\n").ToString();
    }

    /// <summary>Each constant picks a branch of an if-generate, whose condition is evaluated on its own.</summary>
    public string Generate()
    {
        var sb = new StringBuilder("module fuzz_top;\n");
        foreach (var c in Constants)
        {
            sb.Append($"  localparam logic {Sign(c.Signed)}[{c.Width - 1}:0] {c.Name} = {c.Text};\n");
            sb.Append($"  if ({c.Name} == {Literal(c.Value, c.Width, c.Signed)}) begin : same_{c.Name} end\n");
            sb.Append($"  else begin : differs_{c.Name} end\n");
        }
        return sb.Append("endmodule\n").ToString();
    }

    private static string Sign(bool signed) => signed ? "signed " : "";

    private static BigInteger Mask(int width) => (BigInteger.One << width) - 1;
    private static BigInteger Cut(BigInteger v, int width) => v & Mask(width);
    private static bool Negative(BigInteger v, int width) => !(v >> (width - 1)).IsEven;
    private static BigInteger Number(BigInteger v, int width, bool signed) =>
        signed && Negative(v, width) ? v - (BigInteger.One << width) : v;
    private static BigInteger Resize(BigInteger v, int from, int to, bool signed) => Cut(Number(v, from, signed), to);

    private static string Literal(BigInteger v, int width, bool signed)
    {
        string hex = v.ToString("x").TrimStart('0');
        return $"{width}'{(signed ? "s" : "")}h{(hex.Length == 0 ? "0" : hex)}";
    }

    /// <summary>An operand whose value doesn't depend on the context. The context only widens it.</summary>
    private static Expr Leaf(string text, int width, bool signed, BigInteger value) =>
        new(text, width, signed, (w, s) => Resize(value, width, w, s));

    private static Expr Bit(string text, bool value) => Leaf(text, 1, false, value ? 1 : 0);

    private static BigInteger Spread(uint a, ulong b, int width)
    {
        BigInteger v = b;
        switch (a % 5)
        {
            case 0: break;
            case 1: v = Mask(width); break;
            case 2: v = BigInteger.One << (width - 1); break;
            case 3: v = Mask(width) - (b & 7); break;
            default:
                for (int at = 64; at < width; at += 64) v |= (BigInteger)(b * (ulong)(at + 1) ^ (b >> 7)) << at;
                break;
        }
        return Cut(v < 0 ? 0 : v, width);
    }

    private static readonly int[] s_widths = [8, 1, 2, 5, 16, 31, 32, 33, 63, 64, 65, 100, 127, 128, 129];

    private Expr Number(RawTree raw)
    {
        int width = s_widths[raw.A / 16 % (uint)s_widths.Length];
        bool signed = (raw.A & 8) != 0;
        if ((raw.A & 7) == 7 && raw.B % 7 == 0)
        {
            uint small = (uint)(raw.B & 0x7fffffff);
            return Leaf(small.ToString(), 32, true, small);
        }
        var value = Spread(raw.A & 7, raw.B, width);
        return Leaf(Literal(value, width, signed), width, signed, value);
    }

    private Expr Kid(RawTree raw, int index, bool sized = false) =>
        index < raw.Kids.Length ? Build(raw.Kids[index], !sized) : Leaf("8'h3", 8, false, 3);

    private Expr Build(RawTree raw, bool mayBeUnsized)
    {
        var made = Make(raw, mayBeUnsized);
        return made.Width <= MaxWidth ? made : Kid(raw, 0, !mayBeUnsized);
    }

    private Expr Make(RawTree raw, bool mayBeUnsized)
    {
        switch ((uint)raw.Op % 40)
        {
            case 0:
            {
                var number = Number(raw);
                return !mayBeUnsized && !number.Text.Contains('\'') ? Leaf("32'sd" + number.Text, 32, true, number.Own) : number;
            }
            case 1 or 2 when _known.Count > 0:
            {
                var c = _known[(int)(raw.A % (uint)_known.Count)];
                return Leaf(c.Name, c.Width, c.Signed, c.Value);
            }
            case 3 when _known.Count > 0:
            {
                var c = _known[(int)(raw.A % (uint)_known.Count)];
                int at = (int)(raw.B % (ulong)c.Width);
                return Bit($"{c.Name}[{at}]", !(c.Value >> at).IsEven);
            }
            case 4 when _known.Count > 0:
            {
                var c = _known[(int)(raw.A % (uint)_known.Count)];
                int low = (int)(raw.B % (ulong)c.Width);
                int count = 1 + (int)((raw.B >> 32) % (ulong)(c.Width - low));
                string select = (raw.B >> 60) switch
                {
                    < 5 => $"[{low + count - 1}:{low}]",
                    < 10 => $"[{low} +: {count}]",
                    _ => $"[{low + count - 1} -: {count}]",
                };
                return Leaf(c.Name + select, count, false, Cut(c.Value >> low, count));
            }
            case 5: return Unary("~", (v, w) => Cut(~v, w));
            case 6: return Unary("-", (v, w) => Cut(-v, w));
            case 7: return Unary("+", static (v, _) => v);
            case 8: return Reduce("&", (v, w) => v == Mask(w));
            case 9: return Reduce("|", static (v, _) => !v.IsZero);
            case 10: return Reduce("^", static (v, _) => Odd(v));
            case 11: return Reduce("~&", (v, w) => v != Mask(w));
            case 12: return Reduce("~|", static (v, _) => v.IsZero);
            case 13: return Reduce("~^", static (v, _) => !Odd(v));
            case 14: return Reduce("!", static (v, _) => v.IsZero);
            case 15 or 16: return Binary("+", static (a, b, _, _) => a + b);
            case 17: return Binary("-", static (a, b, _, _) => a - b);
            case 18: return Binary("*", static (a, b, _, _) => a * b);
            case 19: return Divide("/", static (a, b) => BigInteger.Divide(a, b));
            case 20: return Divide("%", static (a, b) => BigInteger.Remainder(a, b));
            case 21: return Binary("&", static (a, b, _, _) => a & b);
            case 22: return Binary("|", static (a, b, _, _) => a | b);
            case 23: return Binary("^", static (a, b, _, _) => a ^ b);
            case 24: return Binary("~^", static (a, b, w, _) => ~(a ^ b));
            case 25: return Shift((raw.A & 1) == 0 ? "<<" : "<<<", static (v, n, w, _) => v << n);
            case 26: return Shift(">>", static (v, n, w, _) => v >> n);
            case 27: return Shift(">>>", static (v, n, w, s) => Number(v, w, s) >> n);
            case 28 or 29: return Compare();
            case 30:
            {
                var (l, r) = (Kid(raw, 0), Kid(raw, 1));
                bool a = !l.Own.IsZero, b = !r.Own.IsZero;
                return (raw.A % 2) == 0 ? Bit($"({l.Text} && {r.Text})", a && b) : Bit($"({l.Text} || {r.Text})", a || b);
            }
            case 31:
            {
                var (c, t, f) = (Kid(raw, 0), Kid(raw, 1), Kid(raw, 2));
                bool take = !c.Own.IsZero;
                return new($"({c.Text} ? {t.Text} : {f.Text})", Math.Max(t.Width, f.Width), t.Signed && f.Signed,
                    (w, s) => (take ? t : f).Value(w, s));
            }
            case 32:
            {
                var parts = Enumerable.Range(0, Math.Max(1, raw.Kids.Length)).Select(i => Kid(raw, i, true)).ToArray();
                return Join(string.Join(", ", parts.Select(p => p.Text)), parts, 1);
            }
            case 33:
            {
                var part = Kid(raw, 0, true);
                int count = 1 + (int)(raw.A % 5);
                return Join($"{count}{{{part.Text}}}", [part], count);
            }
            case 34:
            {
                var inner = Kid(raw, 0);
                bool signed = (raw.A & 1) != 0;
                string name = (raw.A & 2) != 0 ? (signed ? "signed'" : "unsigned'") : signed ? "$signed" : "$unsigned";
                return Leaf($"{name}({inner.Text})", inner.Width, signed, inner.Own);
            }
            case 35:
            {
                var inner = Kid(raw, 0);
                int width = s_widths[raw.A % (uint)s_widths.Length];
                // As if assigned to a vector of that width (6.24.1), so the width reaches the operand's operators.
                return Leaf($"{width}'({inner.Text})", width, inner.Signed,
                    Cut(inner.Value(Math.Max(width, inner.Width), inner.Signed), width));
            }
            case 36:
            {
                var inner = Kid(raw, 0);
                int ones = 0;
                for (var v = inner.Own; !v.IsZero; v &= v - 1) ones++;
                return (raw.A % 4) switch
                {
                    0 => Leaf($"$countones({inner.Text})", 32, true, ones),
                    1 => Bit($"$onehot({inner.Text})", ones == 1),
                    2 => Bit($"$onehot0({inner.Text})", ones <= 1),
                    // The argument is an unsigned number whatever its sign (20.8.1).
                    _ => Leaf($"$clog2({inner.Text})", 32, true, inner.Own <= 1 ? 0 : (inner.Own - 1).GetBitLength()),
                };
            }
            case 37:
            {
                // The operands of a power are small, because its product is kept whole here.
                var (b, e) = (Kid(raw, 0), (int)(raw.A % 12));
                return new($"({b.Text} ** {e})", b.Width, b.Signed, (w, s) => Cut(BigInteger.Pow(b.Value(w, s), e), w));
            }
            case 38:
            {
                var other = Kid(raw, 0);
                bool ones = (raw.A & 1) != 0;
                string op = (raw.A & 2) != 0 ? "^" : "+";
                return new($"({other.Text} {op} '{(ones ? 1 : 0)})", other.Width, false, (w, s) =>
                {
                    var (l, r) = (other.Value(w, s), ones ? Mask(w) : 0);
                    return Cut(op == "^" ? l ^ r : l + r, w);
                });
            }
            case 39:
            {
                var inner = Kid(raw, 0);
                return Leaf($"$bits({inner.Text})", 32, true, inner.Width);
            }
            default: return Number(raw) is var plain && !mayBeUnsized && !plain.Text.Contains('\'')
                ? Leaf("32'sd" + plain.Text, 32, true, plain.Own) : plain;
        }

        Expr Unary(string op, Func<BigInteger, int, BigInteger> apply)
        {
            var x = Kid(raw, 0);
            return new($"({op}{x.Text})", x.Width, x.Signed, (w, s) => apply(x.Value(w, s), w));
        }
        Expr Reduce(string op, Func<BigInteger, int, bool> apply)
        {
            var x = Kid(raw, 0);
            return Bit($"({op}{x.Text})", apply(x.Own, x.Width));
        }
        Expr Binary(string op, Func<BigInteger, BigInteger, int, bool, BigInteger> apply)
        {
            var (l, r) = (Kid(raw, 0), Kid(raw, 1));
            return new($"({l.Text} {op} {r.Text})", Math.Max(l.Width, r.Width), l.Signed && r.Signed,
                (w, s) => Cut(apply(l.Value(w, s), r.Value(w, s), w, s), w));
        }
        Expr Divide(string op, Func<BigInteger, BigInteger, BigInteger> apply)
        {
            // A divisor of zero gives x, so its lowest bit is set. 2'sd1 leaves the sign of the divisor alone.
            var (l, r) = (Kid(raw, 0), Kid(raw, 1));
            return new($"({l.Text} {op} ({r.Text} | 2'sd1))", Math.Max(l.Width, Math.Max(2, r.Width)), l.Signed && r.Signed,
                (w, s) => Cut(apply(Number(l.Value(w, s), w, s), Number(r.Value(w, s) | 1, w, s)), w));
        }
        Expr Shift(string op, Func<BigInteger, int, int, bool, BigInteger> apply)
        {
            // The amount is an unsigned number of its own width, and doesn't affect the result's type (11.4.10).
            var (l, r) = (Kid(raw, 0), Kid(raw, 1));
            int amount = r.Own > 1000 ? 1000 : (int)r.Own;
            return new($"({l.Text} {op} {r.Text})", l.Width, l.Signed, (w, s) => Cut(apply(l.Value(w, s), amount, w, s), w));
        }
        Expr Compare()
        {
            var (l, r) = (Kid(raw, 0), Kid(raw, 1));
            int w = Math.Max(l.Width, r.Width);
            bool s = l.Signed && r.Signed;
            int order = Number(l.Value(w, s), w, s).CompareTo(Number(r.Value(w, s), w, s));
            var (op, hit) = (raw.A % 8) switch
            {
                0 => ("==", order == 0),
                1 => ("!=", order != 0),
                2 => ("<", order < 0),
                3 => ("<=", order <= 0),
                4 => (">", order > 0),
                5 => (">=", order >= 0),
                6 => ("===", order == 0),
                _ => ("!==", order != 0),
            };
            return Bit($"({l.Text} {op} {r.Text})", hit);
        }
        static Expr Join(string text, Expr[] parts, int count)
        {
            BigInteger v = 0;
            int width = 0;
            for (int i = 0; i < count; i++)
                foreach (var p in parts)
                {
                    if (width > MaxWidth) break;
                    v = v << p.Width | p.Own;
                    width += p.Width;
                }
            return Leaf($"{{{text}}}", width, false, v);
        }
        static bool Odd(BigInteger v)
        {
            bool odd = false;
            for (; !v.IsZero; v &= v - 1) odd = !odd;
            return odd;
        }
    }
}
