using Vfe.Numeric;

namespace Vfe.Parsing;

public sealed class ParserMetadata
{
    public Token EofToken { get; set; } = Token.Empty;
    public TokenKind DefaultNetType { get; set; } = TokenKind.WireKeyword;
    public TokenKind UnconnectedDrive { get; set; } = TokenKind.Unknown;
    public TimeScale? DefaultTimeScale { get; set; }
    public bool HasBindDirectives { get; set; }
    public bool HasConfigBlocks { get; set; }
    public List<string> ModuleNames { get; } = [];
    public List<string> PackageNames { get; } = [];
    public List<string> ClassNames { get; } = [];
    public HashSet<string> CellDefineModules { get; } = new(StringComparer.Ordinal);
}
