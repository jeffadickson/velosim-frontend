using System.Security.Cryptography;
using System.Text;

namespace Vfe.Uhdm;

/// <summary>
/// Per-export symbol projection for the scalar class subset. Keep the language's
/// literal data and the backend's intrinsic names separate from user identifiers.
/// A short symbol is for source obfuscation only. It provides no confidentiality
/// guarantee for a model or its output.
/// </summary>
internal sealed class ProtectedNames
{
    private readonly string prefix;
    private readonly Dictionary<string,string> names=new(StringComparer.Ordinal);
    private readonly HashSet<string> used=new(StringComparer.Ordinal);

    internal ProtectedNames(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        prefix=key;
    }

    // The v5.050 spelling uses A/B instead of the two punctuation characters.
    // Grow a collision by three characters, keeping repeats stable in this graph.
    internal string Name(string original)
    {
        if (original.Length==0) return original;
        if (names.TryGetValue(original,out var stored)) return stored;
        var input=Encoding.UTF8.GetBytes(prefix+original);
        string hash;
        try
        {
            hash="PS"+Convert.ToBase64String(SHA256.HashData(input)).TrimEnd('=').Replace('+','A').Replace('/','B');
        }
        finally { CryptographicOperations.ZeroMemory(input); }
        for (int length=6;length<=hash.Length;length+=3)
        {
            string symbol=hash[..length];
            if (!used.Add(symbol)) continue;
            names.Add(original,symbol);
            return symbol;
        }
        throw new InvalidDataException("Identifier projection exhausted");
    }

    private string Qualified(string value)
    {
        // Preserve the graph's scope boundaries and library prefix (e.g. work@, liba@).
        int at = value.IndexOf('@');
        string library = at > 0 ? value[..(at + 1)] : "";
        var path=value[library.Length..].Split("::",StringSplitOptions.None);
        for (int i=0;i<path.Length;i++)
            path[i]=string.Join(".",path[i].Split('.').Select(Name));
        return library+string.Join("::",path);
    }

    internal string Symbol(UhdmNode node,string field,string value)
    {
        if (value.Length==0) return value;
        if (node.ObjectType==UhdmObjectType.Attribute)
        {
            if (node.Name is "vfe.hard_intervals.1" or "vfe.hard_intervals.9")
            {
                if (field=="VpiName") return value;
                if (field=="VpiValue") return "vfe.redacted.1";
            }
            if (node.Name=="vfe.random_fields" && (field=="VpiName" ||
                field=="VpiValue" && value.All(char.IsAsciiDigit))) return value;
            // The number of a block without a name says nothing about the source.
            // Neither do markers that carry no name.
            if (node.Name is "vfe.unnamed_block.1" or "vfe.static_local.1" or "vfe.nested_array.1" or
                "vfe.general_constraint.1" or "vfe.general_draw.1" or "vfe.unsolved_constraint.1" && field is ("VpiName" or "VpiValue")) return value;
            throw new InvalidDataException("Unsupported attribute in identifier-protected output");
        }
        // String literals are runtime data. Name-dependent display formats
        // require additional treatment, so keep those graphs out of this path.
        if (node.ObjectType==UhdmObjectType.Constant && field is "VpiValue" or "VpiDecompile")
        {
            if (value.Contains("%m",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Hierarchical format in identifier-protected output");
            return value;
        }
        if (field=="VpiName")
        {
            if (node.ObjectType==UhdmObjectType.VoidTypespec && value=="velosim frontend capability: union tags v1" ||
                node.ObjectType==UhdmObjectType.RefObj && value is "this" or "super" ||
                node.ObjectType is UhdmObjectType.SysTaskCall or UhdmObjectType.SysFuncCall &&
                    (value.StartsWith('$') || value.StartsWith("vfe.",StringComparison.Ordinal)) ||
                node.ObjectType is UhdmObjectType.FuncCall or UhdmObjectType.MethodFuncCall or UhdmObjectType.MethodTaskCall &&
                    value is "new" or "randomize" or "srandom" or "rand_mode" or "constraint_mode")
                return value;
            if (value is "randomize" or "srandom" or "constraint_mode" or "rand_mode" or "new" or "this" or "super")
                throw new InvalidDataException("Ambiguous built-in in identifier-protected output");
            return Name(value);
        }
        if (field is "VpiFullName" or "VpiDefName") return Qualified(value);
        // Library names already appear as the preserved VpiDefName prefix.
        if (field=="VpiLibrary") return value;
        throw new InvalidDataException("Unsupported symbol in identifier-protected output");
    }
}
