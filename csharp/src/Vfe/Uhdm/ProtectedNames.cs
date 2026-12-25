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

    // A name may be a path, such as t.g[1].x or pkg::cls. Its scope boundaries, indices and library prefix
    // (work@, liba@) stay, because the reader follows them.
    private string Hidden(string value)
    {
        if (value.StartsWith("std::",StringComparison.Ordinal) || value.StartsWith("vfe.",StringComparison.Ordinal)) return value;
        int at=value.IndexOf('@');
        string library=at>0 ? value[..(at+1)] : "";
        var path=value[library.Length..].Split("::",StringSplitOptions.None);
        for (int i=0;i<path.Length;i++)
            path[i]=string.Join(".",path[i].Split('.').Select(Segment));
        return library+string.Join("::",path);
    }

    private string Segment(string value)
    {
        if (s_languageNames.Contains(value)) return value;
        int index=value.EndsWith(']') ? value.IndexOf('[') : -1;
        return index>0 && value.AsSpan(index).IndexOfAnyExcept("[]-:0123456789")<0 ? Name(value[..index])+value[index..] : Name(value);
    }

    // Names that the language gives a meaning. They say nothing about the source, and the reader has to know them.
    // They stay the same everywhere, because a source may use one of them for a declaration of its own.
    private static readonly HashSet<string> s_languageNames=new(StringComparer.Ordinal)
    {
        "$unit","$root","this","super","new","std","process","semaphore","mailbox","local",
        "randomize","srandom","rand_mode","constraint_mode","pre_randomize","post_randomize","get_randstate","set_randstate",
        "size","num","exists","delete","insert","first","last","next","prev","name","push_front","push_back","pop_front","pop_back",
        "find","find_index","find_first","find_first_index","find_last","find_last_index","min","max","unique","unique_index",
        "sort","rsort","reverse","shuffle","sum","product","and","or","xor","map","item","index",
        "len","getc","putc","toupper","tolower","compare","icompare","substr","atoi","atohex","atooct","atobin","atoreal",
        "itoa","hextoa","octtoa","bintoa","realtoa",
        "self","status","kill","await","suspend","resume","get","put","peek","try_get","try_put","try_peek",
        "triggered","matched","sample","get_coverage","get_inst_coverage","set_inst_name","start","stop","option","type_option",
        // Keys of assignment patterns.
        "default","bit","logic","reg","byte","shortint","int","longint","integer","time","real","shortreal","realtime","string",
        // The front end's own spelling of array and object construction.
        "__new_array__","__empty_queue__","__copy_new__","__vfe_string_path__","assoc_string","assoc_wildcard","assoc_class","assoc_int","__vfe_tag","__vfe_all","__vfe_hit","__vfe_unit_top",
    };

    // Numbers, ranges and scales, such as 5, -9/-12, 7:0 or 1,2.
    private static bool SaysNoName(string value)=>value.All(c=>char.IsAsciiDigit(c) || " -,:./".Contains(c));

    private string AttributeSymbol(UhdmNode node,string field,string value)
    {
        string kind=node.Name;
        // An attribute of the source is only a note. Its text could say anything.
        if (!kind.StartsWith("vfe.",StringComparison.Ordinal)) return field=="VpiName" ? Name(value) : "vfe.redacted.1";
        if (field=="VpiName" || SaysNoName(value)) return value;
        switch (kind)
        {
            // Each of these names a member or an event.
            case "vfe.pure_method.1" or "vfe.implicit_constraint.1" or "vfe.pure_constraint.1" or "vfe.event.init.1" or
                "vfe.mailbox.1" or "vfe.record_columns.1":
                return value=="untyped" ? value : Hidden(value);
            case "vfe.dpi_open_array.1" when value.LastIndexOf(':') is > 0 and var colon:
                return Hidden(value[..colon])+value[colon..];
            // The linker looks for this name in code that isn't protected.
            case "vfe.dpi_cname":
            // The number of a block without a name.
            case "vfe.unnamed_block.1":
            // The word "default" and scales.
            case "vfe.time_literals.1":
                return value;
        }
        // Others carry a line of the source, for people only.
        return "vfe.redacted.1";
    }

    internal string Symbol(UhdmNode node,string field,string value)
    {
        if (value.Length==0) return value;
        if (node.ObjectType==UhdmObjectType.Attribute) return AttributeSymbol(node,field,value);
        // String literals are runtime data. Name-dependent display formats
        // require additional treatment, so keep those graphs out of this path.
        if (field=="VpiValue" || field=="VpiDecompile" && node.ObjectType is UhdmObjectType.Constant or UhdmObjectType.EnumConst)
        {
            if (value.Contains("%m",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Hierarchical format in identifier-protected output");
            return value;
        }
        switch (field)
        {
            case "VpiName":
                if (node.ObjectType==UhdmObjectType.VoidTypespec && value=="velosim frontend capability: union tags v1" ||
                    node.ObjectType is UhdmObjectType.SysTaskCall or UhdmObjectType.SysFuncCall && value.StartsWith('$'))
                    return value;
                return Hidden(value);
            case "VpiEndLabel" or "VpiFullName" or "VpiDefName":
                return Hidden(value);
            // Library names already appear as the preserved VpiDefName prefix, and the linker looks for DPI names.
            case "VpiLibrary" or "VpiDPICIdentifier":
                return value;
            // The class of an associative array's index.
            case "VpiDecompile" when value is "string" or "class" or "int" or "wildcard" || value.StartsWith("vfe.",StringComparison.Ordinal):
                return value;
            case "VpiDelay" when IsNumericDelay(value):
                return value;
            // The graph also holds the expression of such a delay.
            case "VpiDelay":
                return "#"+Name(value);
        }
        throw new InvalidDataException($"Unsupported {field} of {node.ObjectType} in identifier-protected output");
    }

    private static bool IsNumericDelay(string value)
    {
        var text=value.AsSpan().TrimStart('#').Trim();
        foreach (string unit in new[]{"step","ms","us","ns","ps","fs","s"})
            if (text.EndsWith(unit,StringComparison.Ordinal)) { text=text[..^unit.Length]; break; }
        return text.Length!=0 && text.IndexOfAnyExcept("0123456789_.")<0;
    }
}
