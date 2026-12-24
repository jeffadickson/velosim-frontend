using Vfe.Syntax;

namespace Vfe.Parsing;

public enum LanguageVersion : byte
{
    V1364_2005,
    V1800_2017,
    V1800_2023,
}

public enum KeywordVersion : byte
{
    V1364_1995 = 0,
    V1364_2001NoConfig = 1,
    V1364_2001 = 2,
    V1364_2005 = 3,
    V1800_2005 = 4,
    V1800_2009 = 5,
    V1800_2012 = 6,
    V1800_2017 = 7,
    V1800_2023 = 8,
}

public static class LexerFacts
{
    public static LanguageVersion? ParseLanguageVersion(string text) => text switch
    {
        "1364-2005" or "v1364_2005" => LanguageVersion.V1364_2005,
        "1800-2017" or "v1800_2017" => LanguageVersion.V1800_2017,
        "1800-2023" or "v1800_2023" => LanguageVersion.V1800_2023,
        _ => null,
    };

    public static (LanguageVersion Lang, KeywordVersion Keywords)? ParseLanguageSpec(string text) => text switch
    {
        "1364-1995" => (LanguageVersion.V1364_2005, KeywordVersion.V1364_1995),
        "1364-2001-noconfig" => (LanguageVersion.V1364_2005, KeywordVersion.V1364_2001NoConfig),
        "1364-2001" => (LanguageVersion.V1364_2005, KeywordVersion.V1364_2001),
        "1364-2005" or "v1364_2005" => (LanguageVersion.V1364_2005, KeywordVersion.V1364_2005),
        "1800-2005" => (LanguageVersion.V1800_2017, KeywordVersion.V1800_2005),
        "1800-2009" => (LanguageVersion.V1800_2017, KeywordVersion.V1800_2009),
        "1800-2012" => (LanguageVersion.V1800_2017, KeywordVersion.V1800_2012),
        "1800-2017" or "v1800_2017" or "VAMS-2.3" => (LanguageVersion.V1800_2017, KeywordVersion.V1800_2017),
        "1800-2023" or "v1800_2023" or "1800+VAMS" => (LanguageVersion.V1800_2023, KeywordVersion.V1800_2023),
        _ => null,
    };

    public static KeywordVersion GetDefaultKeywordVersion(LanguageVersion lang) => lang switch
    {
        LanguageVersion.V1364_2005 => KeywordVersion.V1364_2005,
        LanguageVersion.V1800_2017 => KeywordVersion.V1800_2017,
        LanguageVersion.V1800_2023 => KeywordVersion.V1800_2023,
        _ => KeywordVersion.V1800_2017,
    };

    public static KeywordVersion? GetKeywordVersion(ReadOnlySpan<char> text) => text switch
    {
        "1364-1995" => KeywordVersion.V1364_1995,
        "1364-2001-noconfig" => KeywordVersion.V1364_2001NoConfig,
        "1364-2001" => KeywordVersion.V1364_2001,
        "1364-2005" => KeywordVersion.V1364_2005,
        "1800-2005" => KeywordVersion.V1800_2005,
        "1800-2009" => KeywordVersion.V1800_2009,
        "1800-2012" => KeywordVersion.V1800_2012,
        "1800-2017" => KeywordVersion.V1800_2017,
        "1800-2023" => KeywordVersion.V1800_2023,
        "VAMS-2.3" => KeywordVersion.V1800_2017,
        "1800+VAMS" => KeywordVersion.V1800_2023,
        _ => null,
    };

    public static TokenKind GetSystemKeywordKind(ReadOnlySpan<char> text) => text switch
    {
        "$root" => TokenKind.RootSystemName,
        "$unit" => TokenKind.UnitSystemName,
        _ => TokenKind.Unknown,
    };

    public static SyntaxKind GetDirectiveKind(ReadOnlySpan<char> directive, bool enableLegacyProtect) => directive switch
    {
        "begin_keywords" => SyntaxKind.BeginKeywordsDirective,
        "celldefine" => SyntaxKind.CellDefineDirective,
        "default_nettype" => SyntaxKind.DefaultNetTypeDirective,
        "define" => SyntaxKind.DefineDirective,
        "else" => SyntaxKind.ElseDirective,
        "elsif" => SyntaxKind.ElsIfDirective,
        "end_keywords" => SyntaxKind.EndKeywordsDirective,
        "endcelldefine" => SyntaxKind.EndCellDefineDirective,
        "endif" => SyntaxKind.EndIfDirective,
        "ifdef" => SyntaxKind.IfDefDirective,
        "ifndef" => SyntaxKind.IfNDefDirective,
        "include" => SyntaxKind.IncludeDirective,
        "line" => SyntaxKind.LineDirective,
        "nounconnected_drive" => SyntaxKind.NoUnconnectedDriveDirective,
        "pragma" => SyntaxKind.PragmaDirective,
        "resetall" => SyntaxKind.ResetAllDirective,
        "timescale" => SyntaxKind.TimeScaleDirective,
        "unconnected_drive" => SyntaxKind.UnconnectedDriveDirective,
        "undef" => SyntaxKind.UndefDirective,
        "undefineall" => SyntaxKind.UndefineAllDirective,
        "default_decay_time" => SyntaxKind.DefaultDecayTimeDirective,
        "default_trireg_strength" => SyntaxKind.DefaultTriregStrengthDirective,
        "delay_mode_distributed" => SyntaxKind.DelayModeDistributedDirective,
        "delay_mode_path" => SyntaxKind.DelayModePathDirective,
        "delay_mode_unit" => SyntaxKind.DelayModeUnitDirective,
        "delay_mode_zero" => SyntaxKind.DelayModeZeroDirective,
        "protect" when enableLegacyProtect => SyntaxKind.ProtectDirective,
        "endprotect" when enableLegacyProtect => SyntaxKind.EndProtectDirective,
        "protected" when enableLegacyProtect => SyntaxKind.ProtectedDirective,
        "endprotected" when enableLegacyProtect => SyntaxKind.EndProtectedDirective,
        _ => SyntaxKind.MacroUsage,
    };

    private readonly struct KwEntry(string key, TokenKind kind, KeywordVersion minVer)
    {
        public readonly string Key = key;
        public readonly TokenKind Kind = kind;
        public readonly KeywordVersion MinVer = minVer;
    }

    private static readonly KwEntry[] s_kwTable = InitKwTable();

    private static KwEntry[] InitKwTable()
    {
        var table = new KwEntry[1024];
        ReadOnlySpan<(string Key, TokenKind Kind, KeywordVersion MinVer)> entries =
        [
            ("always", TokenKind.AlwaysKeyword, KeywordVersion.V1364_1995),
            ("and", TokenKind.AndKeyword, KeywordVersion.V1364_1995),
            ("assign", TokenKind.AssignKeyword, KeywordVersion.V1364_1995),
            ("begin", TokenKind.BeginKeyword, KeywordVersion.V1364_1995),
            ("buf", TokenKind.BufKeyword, KeywordVersion.V1364_1995),
            ("bufif0", TokenKind.BufIf0Keyword, KeywordVersion.V1364_1995),
            ("bufif1", TokenKind.BufIf1Keyword, KeywordVersion.V1364_1995),
            ("case", TokenKind.CaseKeyword, KeywordVersion.V1364_1995),
            ("casex", TokenKind.CaseXKeyword, KeywordVersion.V1364_1995),
            ("casez", TokenKind.CaseZKeyword, KeywordVersion.V1364_1995),
            ("cmos", TokenKind.CmosKeyword, KeywordVersion.V1364_1995),
            ("deassign", TokenKind.DeassignKeyword, KeywordVersion.V1364_1995),
            ("default", TokenKind.DefaultKeyword, KeywordVersion.V1364_1995),
            ("defparam", TokenKind.DefParamKeyword, KeywordVersion.V1364_1995),
            ("disable", TokenKind.DisableKeyword, KeywordVersion.V1364_1995),
            ("edge", TokenKind.EdgeKeyword, KeywordVersion.V1364_1995),
            ("else", TokenKind.ElseKeyword, KeywordVersion.V1364_1995),
            ("end", TokenKind.EndKeyword, KeywordVersion.V1364_1995),
            ("endcase", TokenKind.EndCaseKeyword, KeywordVersion.V1364_1995),
            ("endfunction", TokenKind.EndFunctionKeyword, KeywordVersion.V1364_1995),
            ("endmodule", TokenKind.EndModuleKeyword, KeywordVersion.V1364_1995),
            ("endprimitive", TokenKind.EndPrimitiveKeyword, KeywordVersion.V1364_1995),
            ("endspecify", TokenKind.EndSpecifyKeyword, KeywordVersion.V1364_1995),
            ("endtable", TokenKind.EndTableKeyword, KeywordVersion.V1364_1995),
            ("endtask", TokenKind.EndTaskKeyword, KeywordVersion.V1364_1995),
            ("event", TokenKind.EventKeyword, KeywordVersion.V1364_1995),
            ("for", TokenKind.ForKeyword, KeywordVersion.V1364_1995),
            ("force", TokenKind.ForceKeyword, KeywordVersion.V1364_1995),
            ("forever", TokenKind.ForeverKeyword, KeywordVersion.V1364_1995),
            ("fork", TokenKind.ForkKeyword, KeywordVersion.V1364_1995),
            ("function", TokenKind.FunctionKeyword, KeywordVersion.V1364_1995),
            ("highz0", TokenKind.HighZ0Keyword, KeywordVersion.V1364_1995),
            ("highz1", TokenKind.HighZ1Keyword, KeywordVersion.V1364_1995),
            ("if", TokenKind.IfKeyword, KeywordVersion.V1364_1995),
            ("ifnone", TokenKind.IfNoneKeyword, KeywordVersion.V1364_1995),
            ("initial", TokenKind.InitialKeyword, KeywordVersion.V1364_1995),
            ("inout", TokenKind.InOutKeyword, KeywordVersion.V1364_1995),
            ("input", TokenKind.InputKeyword, KeywordVersion.V1364_1995),
            ("integer", TokenKind.IntegerKeyword, KeywordVersion.V1364_1995),
            ("join", TokenKind.JoinKeyword, KeywordVersion.V1364_1995),
            ("large", TokenKind.LargeKeyword, KeywordVersion.V1364_1995),
            ("macromodule", TokenKind.MacromoduleKeyword, KeywordVersion.V1364_1995),
            ("medium", TokenKind.MediumKeyword, KeywordVersion.V1364_1995),
            ("module", TokenKind.ModuleKeyword, KeywordVersion.V1364_1995),
            ("nand", TokenKind.NandKeyword, KeywordVersion.V1364_1995),
            ("negedge", TokenKind.NegEdgeKeyword, KeywordVersion.V1364_1995),
            ("nmos", TokenKind.NmosKeyword, KeywordVersion.V1364_1995),
            ("nor", TokenKind.NorKeyword, KeywordVersion.V1364_1995),
            ("not", TokenKind.NotKeyword, KeywordVersion.V1364_1995),
            ("notif0", TokenKind.NotIf0Keyword, KeywordVersion.V1364_1995),
            ("notif1", TokenKind.NotIf1Keyword, KeywordVersion.V1364_1995),
            ("or", TokenKind.OrKeyword, KeywordVersion.V1364_1995),
            ("output", TokenKind.OutputKeyword, KeywordVersion.V1364_1995),
            ("parameter", TokenKind.ParameterKeyword, KeywordVersion.V1364_1995),
            ("pmos", TokenKind.PmosKeyword, KeywordVersion.V1364_1995),
            ("posedge", TokenKind.PosEdgeKeyword, KeywordVersion.V1364_1995),
            ("primitive", TokenKind.PrimitiveKeyword, KeywordVersion.V1364_1995),
            ("pull0", TokenKind.Pull0Keyword, KeywordVersion.V1364_1995),
            ("pull1", TokenKind.Pull1Keyword, KeywordVersion.V1364_1995),
            ("pulldown", TokenKind.PullDownKeyword, KeywordVersion.V1364_1995),
            ("pullup", TokenKind.PullUpKeyword, KeywordVersion.V1364_1995),
            ("rcmos", TokenKind.RcmosKeyword, KeywordVersion.V1364_1995),
            ("real", TokenKind.RealKeyword, KeywordVersion.V1364_1995),
            ("realtime", TokenKind.RealTimeKeyword, KeywordVersion.V1364_1995),
            ("reg", TokenKind.RegKeyword, KeywordVersion.V1364_1995),
            ("release", TokenKind.ReleaseKeyword, KeywordVersion.V1364_1995),
            ("repeat", TokenKind.RepeatKeyword, KeywordVersion.V1364_1995),
            ("rnmos", TokenKind.RnmosKeyword, KeywordVersion.V1364_1995),
            ("rpmos", TokenKind.RpmosKeyword, KeywordVersion.V1364_1995),
            ("rtran", TokenKind.RtranKeyword, KeywordVersion.V1364_1995),
            ("rtranif0", TokenKind.RtranIf0Keyword, KeywordVersion.V1364_1995),
            ("rtranif1", TokenKind.RtranIf1Keyword, KeywordVersion.V1364_1995),
            ("scalared", TokenKind.ScalaredKeyword, KeywordVersion.V1364_1995),
            ("small", TokenKind.SmallKeyword, KeywordVersion.V1364_1995),
            ("specify", TokenKind.SpecifyKeyword, KeywordVersion.V1364_1995),
            ("specparam", TokenKind.SpecParamKeyword, KeywordVersion.V1364_1995),
            ("strong0", TokenKind.Strong0Keyword, KeywordVersion.V1364_1995),
            ("strong1", TokenKind.Strong1Keyword, KeywordVersion.V1364_1995),
            ("supply0", TokenKind.Supply0Keyword, KeywordVersion.V1364_1995),
            ("supply1", TokenKind.Supply1Keyword, KeywordVersion.V1364_1995),
            ("table", TokenKind.TableKeyword, KeywordVersion.V1364_1995),
            ("task", TokenKind.TaskKeyword, KeywordVersion.V1364_1995),
            ("time", TokenKind.TimeKeyword, KeywordVersion.V1364_1995),
            ("tran", TokenKind.TranKeyword, KeywordVersion.V1364_1995),
            ("tranif0", TokenKind.TranIf0Keyword, KeywordVersion.V1364_1995),
            ("tranif1", TokenKind.TranIf1Keyword, KeywordVersion.V1364_1995),
            ("tri", TokenKind.TriKeyword, KeywordVersion.V1364_1995),
            ("tri0", TokenKind.Tri0Keyword, KeywordVersion.V1364_1995),
            ("tri1", TokenKind.Tri1Keyword, KeywordVersion.V1364_1995),
            ("triand", TokenKind.TriAndKeyword, KeywordVersion.V1364_1995),
            ("trior", TokenKind.TriOrKeyword, KeywordVersion.V1364_1995),
            ("trireg", TokenKind.TriRegKeyword, KeywordVersion.V1364_1995),
            ("vectored", TokenKind.VectoredKeyword, KeywordVersion.V1364_1995),
            ("wait", TokenKind.WaitKeyword, KeywordVersion.V1364_1995),
            ("wand", TokenKind.WAndKeyword, KeywordVersion.V1364_1995),
            ("weak0", TokenKind.Weak0Keyword, KeywordVersion.V1364_1995),
            ("weak1", TokenKind.Weak1Keyword, KeywordVersion.V1364_1995),
            ("while", TokenKind.WhileKeyword, KeywordVersion.V1364_1995),
            ("wire", TokenKind.WireKeyword, KeywordVersion.V1364_1995),
            ("wor", TokenKind.WOrKeyword, KeywordVersion.V1364_1995),
            ("xor", TokenKind.XorKeyword, KeywordVersion.V1364_1995),
            ("xnor", TokenKind.XnorKeyword, KeywordVersion.V1364_1995),
            ("automatic", TokenKind.AutomaticKeyword, KeywordVersion.V1364_2001NoConfig),
            ("endgenerate", TokenKind.EndGenerateKeyword, KeywordVersion.V1364_2001NoConfig),
            ("generate", TokenKind.GenerateKeyword, KeywordVersion.V1364_2001NoConfig),
            ("genvar", TokenKind.GenVarKeyword, KeywordVersion.V1364_2001NoConfig),
            ("localparam", TokenKind.LocalParamKeyword, KeywordVersion.V1364_2001NoConfig),
            ("noshowcancelled", TokenKind.NoShowCancelledKeyword, KeywordVersion.V1364_2001NoConfig),
            ("pulsestyle_ondetect", TokenKind.PulseStyleOnDetectKeyword, KeywordVersion.V1364_2001NoConfig),
            ("pulsestyle_onevent", TokenKind.PulseStyleOnEventKeyword, KeywordVersion.V1364_2001NoConfig),
            ("showcancelled", TokenKind.ShowCancelledKeyword, KeywordVersion.V1364_2001NoConfig),
            ("signed", TokenKind.SignedKeyword, KeywordVersion.V1364_2001NoConfig),
            ("unsigned", TokenKind.UnsignedKeyword, KeywordVersion.V1364_2001NoConfig),
            ("cell", TokenKind.CellKeyword, KeywordVersion.V1364_2001),
            ("config", TokenKind.ConfigKeyword, KeywordVersion.V1364_2001),
            ("design", TokenKind.DesignKeyword, KeywordVersion.V1364_2001),
            ("endconfig", TokenKind.EndConfigKeyword, KeywordVersion.V1364_2001),
            ("incdir", TokenKind.IncDirKeyword, KeywordVersion.V1364_2001),
            ("include", TokenKind.IncludeKeyword, KeywordVersion.V1364_2001),
            ("instance", TokenKind.InstanceKeyword, KeywordVersion.V1364_2001),
            ("liblist", TokenKind.LibListKeyword, KeywordVersion.V1364_2001),
            ("library", TokenKind.LibraryKeyword, KeywordVersion.V1364_2001),
            ("use", TokenKind.UseKeyword, KeywordVersion.V1364_2001),
            ("uwire", TokenKind.UWireKeyword, KeywordVersion.V1364_2005),
            ("alias", TokenKind.AliasKeyword, KeywordVersion.V1800_2005),
            ("always_comb", TokenKind.AlwaysCombKeyword, KeywordVersion.V1800_2005),
            ("always_ff", TokenKind.AlwaysFFKeyword, KeywordVersion.V1800_2005),
            ("always_latch", TokenKind.AlwaysLatchKeyword, KeywordVersion.V1800_2005),
            ("assert", TokenKind.AssertKeyword, KeywordVersion.V1800_2005),
            ("assume", TokenKind.AssumeKeyword, KeywordVersion.V1800_2005),
            ("before", TokenKind.BeforeKeyword, KeywordVersion.V1800_2005),
            ("bind", TokenKind.BindKeyword, KeywordVersion.V1800_2005),
            ("bins", TokenKind.BinsKeyword, KeywordVersion.V1800_2005),
            ("binsof", TokenKind.BinsOfKeyword, KeywordVersion.V1800_2005),
            ("bit", TokenKind.BitKeyword, KeywordVersion.V1800_2005),
            ("break", TokenKind.BreakKeyword, KeywordVersion.V1800_2005),
            ("byte", TokenKind.ByteKeyword, KeywordVersion.V1800_2005),
            ("chandle", TokenKind.CHandleKeyword, KeywordVersion.V1800_2005),
            ("class", TokenKind.ClassKeyword, KeywordVersion.V1800_2005),
            ("clocking", TokenKind.ClockingKeyword, KeywordVersion.V1800_2005),
            ("const", TokenKind.ConstKeyword, KeywordVersion.V1800_2005),
            ("constraint", TokenKind.ConstraintKeyword, KeywordVersion.V1800_2005),
            ("context", TokenKind.ContextKeyword, KeywordVersion.V1800_2005),
            ("continue", TokenKind.ContinueKeyword, KeywordVersion.V1800_2005),
            ("cover", TokenKind.CoverKeyword, KeywordVersion.V1800_2005),
            ("covergroup", TokenKind.CoverGroupKeyword, KeywordVersion.V1800_2005),
            ("coverpoint", TokenKind.CoverPointKeyword, KeywordVersion.V1800_2005),
            ("cross", TokenKind.CrossKeyword, KeywordVersion.V1800_2005),
            ("dist", TokenKind.DistKeyword, KeywordVersion.V1800_2005),
            ("do", TokenKind.DoKeyword, KeywordVersion.V1800_2005),
            ("endclass", TokenKind.EndClassKeyword, KeywordVersion.V1800_2005),
            ("endclocking", TokenKind.EndClockingKeyword, KeywordVersion.V1800_2005),
            ("endgroup", TokenKind.EndGroupKeyword, KeywordVersion.V1800_2005),
            ("endinterface", TokenKind.EndInterfaceKeyword, KeywordVersion.V1800_2005),
            ("endpackage", TokenKind.EndPackageKeyword, KeywordVersion.V1800_2005),
            ("endprogram", TokenKind.EndProgramKeyword, KeywordVersion.V1800_2005),
            ("endproperty", TokenKind.EndPropertyKeyword, KeywordVersion.V1800_2005),
            ("endsequence", TokenKind.EndSequenceKeyword, KeywordVersion.V1800_2005),
            ("enum", TokenKind.EnumKeyword, KeywordVersion.V1800_2005),
            ("expect", TokenKind.ExpectKeyword, KeywordVersion.V1800_2005),
            ("export", TokenKind.ExportKeyword, KeywordVersion.V1800_2005),
            ("extends", TokenKind.ExtendsKeyword, KeywordVersion.V1800_2005),
            ("extern", TokenKind.ExternKeyword, KeywordVersion.V1800_2005),
            ("final", TokenKind.FinalKeyword, KeywordVersion.V1800_2005),
            ("first_match", TokenKind.FirstMatchKeyword, KeywordVersion.V1800_2005),
            ("foreach", TokenKind.ForeachKeyword, KeywordVersion.V1800_2005),
            ("forkjoin", TokenKind.ForkJoinKeyword, KeywordVersion.V1800_2005),
            ("iff", TokenKind.IffKeyword, KeywordVersion.V1800_2005),
            ("ignore_bins", TokenKind.IgnoreBinsKeyword, KeywordVersion.V1800_2005),
            ("illegal_bins", TokenKind.IllegalBinsKeyword, KeywordVersion.V1800_2005),
            ("import", TokenKind.ImportKeyword, KeywordVersion.V1800_2005),
            ("inside", TokenKind.InsideKeyword, KeywordVersion.V1800_2005),
            ("int", TokenKind.IntKeyword, KeywordVersion.V1800_2005),
            ("interface", TokenKind.InterfaceKeyword, KeywordVersion.V1800_2005),
            ("intersect", TokenKind.IntersectKeyword, KeywordVersion.V1800_2005),
            ("join_any", TokenKind.JoinAnyKeyword, KeywordVersion.V1800_2005),
            ("join_none", TokenKind.JoinNoneKeyword, KeywordVersion.V1800_2005),
            ("local", TokenKind.LocalKeyword, KeywordVersion.V1800_2005),
            ("logic", TokenKind.LogicKeyword, KeywordVersion.V1800_2005),
            ("longint", TokenKind.LongIntKeyword, KeywordVersion.V1800_2005),
            ("matches", TokenKind.MatchesKeyword, KeywordVersion.V1800_2005),
            ("modport", TokenKind.ModPortKeyword, KeywordVersion.V1800_2005),
            ("new", TokenKind.NewKeyword, KeywordVersion.V1800_2005),
            ("null", TokenKind.NullKeyword, KeywordVersion.V1800_2005),
            ("package", TokenKind.PackageKeyword, KeywordVersion.V1800_2005),
            ("packed", TokenKind.PackedKeyword, KeywordVersion.V1800_2005),
            ("priority", TokenKind.PriorityKeyword, KeywordVersion.V1800_2005),
            ("program", TokenKind.ProgramKeyword, KeywordVersion.V1800_2005),
            ("property", TokenKind.PropertyKeyword, KeywordVersion.V1800_2005),
            ("protected", TokenKind.ProtectedKeyword, KeywordVersion.V1800_2005),
            ("pure", TokenKind.PureKeyword, KeywordVersion.V1800_2005),
            ("rand", TokenKind.RandKeyword, KeywordVersion.V1800_2005),
            ("randc", TokenKind.RandCKeyword, KeywordVersion.V1800_2005),
            ("randcase", TokenKind.RandCaseKeyword, KeywordVersion.V1800_2005),
            ("randsequence", TokenKind.RandSequenceKeyword, KeywordVersion.V1800_2005),
            ("ref", TokenKind.RefKeyword, KeywordVersion.V1800_2005),
            ("return", TokenKind.ReturnKeyword, KeywordVersion.V1800_2005),
            ("sequence", TokenKind.SequenceKeyword, KeywordVersion.V1800_2005),
            ("shortint", TokenKind.ShortIntKeyword, KeywordVersion.V1800_2005),
            ("shortreal", TokenKind.ShortRealKeyword, KeywordVersion.V1800_2005),
            ("solve", TokenKind.SolveKeyword, KeywordVersion.V1800_2005),
            ("static", TokenKind.StaticKeyword, KeywordVersion.V1800_2005),
            ("string", TokenKind.StringKeyword, KeywordVersion.V1800_2005),
            ("struct", TokenKind.StructKeyword, KeywordVersion.V1800_2005),
            ("super", TokenKind.SuperKeyword, KeywordVersion.V1800_2005),
            ("tagged", TokenKind.TaggedKeyword, KeywordVersion.V1800_2005),
            ("this", TokenKind.ThisKeyword, KeywordVersion.V1800_2005),
            ("throughout", TokenKind.ThroughoutKeyword, KeywordVersion.V1800_2005),
            ("timeprecision", TokenKind.TimePrecisionKeyword, KeywordVersion.V1800_2005),
            ("timeunit", TokenKind.TimeUnitKeyword, KeywordVersion.V1800_2005),
            ("type", TokenKind.TypeKeyword, KeywordVersion.V1800_2005),
            ("typedef", TokenKind.TypedefKeyword, KeywordVersion.V1800_2005),
            ("union", TokenKind.UnionKeyword, KeywordVersion.V1800_2005),
            ("unique", TokenKind.UniqueKeyword, KeywordVersion.V1800_2005),
            ("var", TokenKind.VarKeyword, KeywordVersion.V1800_2005),
            ("virtual", TokenKind.VirtualKeyword, KeywordVersion.V1800_2005),
            ("void", TokenKind.VoidKeyword, KeywordVersion.V1800_2005),
            ("wait_order", TokenKind.WaitOrderKeyword, KeywordVersion.V1800_2005),
            ("wildcard", TokenKind.WildcardKeyword, KeywordVersion.V1800_2005),
            ("with", TokenKind.WithKeyword, KeywordVersion.V1800_2005),
            ("within", TokenKind.WithinKeyword, KeywordVersion.V1800_2005),
            ("accept_on", TokenKind.AcceptOnKeyword, KeywordVersion.V1800_2009),
            ("checker", TokenKind.CheckerKeyword, KeywordVersion.V1800_2009),
            ("endchecker", TokenKind.EndCheckerKeyword, KeywordVersion.V1800_2009),
            ("eventually", TokenKind.EventuallyKeyword, KeywordVersion.V1800_2009),
            ("global", TokenKind.GlobalKeyword, KeywordVersion.V1800_2009),
            ("implies", TokenKind.ImpliesKeyword, KeywordVersion.V1800_2009),
            ("let", TokenKind.LetKeyword, KeywordVersion.V1800_2009),
            ("nexttime", TokenKind.NextTimeKeyword, KeywordVersion.V1800_2009),
            ("reject_on", TokenKind.RejectOnKeyword, KeywordVersion.V1800_2009),
            ("restrict", TokenKind.RestrictKeyword, KeywordVersion.V1800_2009),
            ("s_always", TokenKind.SAlwaysKeyword, KeywordVersion.V1800_2009),
            ("s_eventually", TokenKind.SEventuallyKeyword, KeywordVersion.V1800_2009),
            ("s_nexttime", TokenKind.SNextTimeKeyword, KeywordVersion.V1800_2009),
            ("s_until", TokenKind.SUntilKeyword, KeywordVersion.V1800_2009),
            ("s_until_with", TokenKind.SUntilWithKeyword, KeywordVersion.V1800_2009),
            ("strong", TokenKind.StrongKeyword, KeywordVersion.V1800_2009),
            ("sync_accept_on", TokenKind.SyncAcceptOnKeyword, KeywordVersion.V1800_2009),
            ("sync_reject_on", TokenKind.SyncRejectOnKeyword, KeywordVersion.V1800_2009),
            ("unique0", TokenKind.Unique0Keyword, KeywordVersion.V1800_2009),
            ("until", TokenKind.UntilKeyword, KeywordVersion.V1800_2009),
            ("until_with", TokenKind.UntilWithKeyword, KeywordVersion.V1800_2009),
            ("untyped", TokenKind.UntypedKeyword, KeywordVersion.V1800_2009),
            ("weak", TokenKind.WeakKeyword, KeywordVersion.V1800_2009),
            ("implements", TokenKind.ImplementsKeyword, KeywordVersion.V1800_2012),
            ("interconnect", TokenKind.InterconnectKeyword, KeywordVersion.V1800_2012),
            ("nettype", TokenKind.NetTypeKeyword, KeywordVersion.V1800_2012),
            ("soft", TokenKind.SoftKeyword, KeywordVersion.V1800_2012)
        ];
        foreach (var e in entries)
        {
            int n = e.Key.Length;
            int idx = ((e.Key[0] * 31) ^ (e.Key[n - 1] * 131) ^ (e.Key[n >> 1] * 17) ^ (e.Key[1] * 53) ^ (n * 7)) & 1023;
            while (table[idx].Key is not null)
                idx = (idx + 1) & 1023;
            table[idx] = new KwEntry(e.Key, e.Kind, e.MinVer);
        }
        return table;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static TokenKind? LookupKeyword(ReadOnlySpan<char> text, KeywordVersion version)
    {
        int n = text.Length;
        if (n < 2 || n > 19 || (uint)(text[0] - 'a') > ('z' - 'a'))
            return null;

        var table = s_kwTable;
        int idx = ((text[0] * 31) ^ (text[n - 1] * 131) ^ (text[n >> 1] * 17) ^ (text[1] * 53) ^ (n * 7)) & 1023;
        while (true)
        {
            ref readonly var entry = ref table[idx];
            string? key = entry.Key;
            if (key is null)
                return null;
            if (key.Length == n && text.SequenceEqual(key))
                return version >= entry.MinVer ? entry.Kind : null;
            idx = (idx + 1) & 1023;
        }
    }

    public static bool IsKeyword(TokenKind kind) =>
        (ushort)kind >= (ushort)TokenKind.OneStep && (ushort)kind <= (ushort)TokenKind.XorKeyword;

    public static string GetTokenKindText(TokenKind kind) => kind switch
    {
        TokenKind.Apostrophe => "'",
        TokenKind.ApostropheOpenBrace => "'{",
        TokenKind.OpenBrace => "{",
        TokenKind.CloseBrace => "}",
        TokenKind.OpenBracket => "[",
        TokenKind.CloseBracket => "]",
        TokenKind.OpenParenthesis => "(",
        TokenKind.CloseParenthesis => ")",
        TokenKind.Semicolon => ";",
        TokenKind.Colon => ":",
        TokenKind.ColonEquals => ":=",
        TokenKind.ColonSlash => ":/",
        TokenKind.DoubleColon => "::",
        TokenKind.Comma => ",",
        TokenKind.Dot => ".",
        TokenKind.Slash => "/",
        TokenKind.Star => "*",
        TokenKind.DoubleStar => "**",
        TokenKind.StarArrow => "*>",
        TokenKind.Plus => "+",
        TokenKind.DoublePlus => "++",
        TokenKind.PlusColon => "+:",
        TokenKind.PlusDivMinus => "+/-",
        TokenKind.PlusModMinus => "+%-",
        TokenKind.Minus => "-",
        TokenKind.DoubleMinus => "--",
        TokenKind.MinusColon => "-:",
        TokenKind.MinusArrow => "->",
        TokenKind.MinusDoubleArrow => "->>",
        TokenKind.Tilde => "~",
        TokenKind.TildeAnd => "~&",
        TokenKind.TildeOr => "~|",
        TokenKind.TildeXor => "~^",
        TokenKind.Dollar => "$",
        TokenKind.Question => "?",
        TokenKind.Hash => "#",
        TokenKind.DoubleHash => "##",
        TokenKind.HashMinusHash => "#-#",
        TokenKind.HashEqualsHash => "#=#",
        TokenKind.Xor => "^",
        TokenKind.XorTilde => "^~",
        TokenKind.Equals => "=",
        TokenKind.DoubleEquals => "==",
        TokenKind.DoubleEqualsQuestion => "==?",
        TokenKind.TripleEquals => "===",
        TokenKind.EqualsArrow => "=>",
        TokenKind.PlusEqual => "+=",
        TokenKind.MinusEqual => "-=",
        TokenKind.SlashEqual => "/=",
        TokenKind.StarEqual => "*=",
        TokenKind.AndEqual => "&=",
        TokenKind.OrEqual => "|=",
        TokenKind.PercentEqual => "%=",
        TokenKind.XorEqual => "^=",
        TokenKind.LeftShiftEqual => "<<=",
        TokenKind.TripleLeftShiftEqual => "<<<=",
        TokenKind.RightShiftEqual => ">>=",
        TokenKind.TripleRightShiftEqual => ">>>=",
        TokenKind.LeftShift => "<<",
        TokenKind.RightShift => ">>",
        TokenKind.TripleLeftShift => "<<<",
        TokenKind.TripleRightShift => ">>>",
        TokenKind.Exclamation => "!",
        TokenKind.ExclamationEquals => "!=",
        TokenKind.ExclamationEqualsQuestion => "!=?",
        TokenKind.ExclamationDoubleEquals => "!==",
        TokenKind.Percent => "%",
        TokenKind.LessThan => "<",
        TokenKind.LessThanEquals => "<=",
        TokenKind.LessThanMinusArrow => "<->",
        TokenKind.GreaterThan => ">",
        TokenKind.GreaterThanEquals => ">=",
        TokenKind.Or => "|",
        TokenKind.DoubleOr => "||",
        TokenKind.OrMinusArrow => "|->",
        TokenKind.OrEqualsArrow => "|=>",
        TokenKind.At => "@",
        TokenKind.DoubleAt => "@@",
        TokenKind.And => "&",
        TokenKind.DoubleAnd => "&&",
        TokenKind.TripleAnd => "&&&",
        TokenKind.OneStep => "1step",
        TokenKind.UnitSystemName => "$unit",
        TokenKind.RootSystemName => "$root",
        TokenKind.MacroQuote => "`\"",
        TokenKind.MacroTripleQuote => "`\"\"\"",
        TokenKind.MacroEscapedQuote => "`\\`\"",
        TokenKind.MacroPaste => "``",
        _ => "",
    };

    private static readonly string?[] s_fixedText = InitFixedText();

    private static string?[] InitFixedText()
    {
        var values = Enum.GetValues<TokenKind>();
        int max = 0;
        foreach (var v in values)
            if ((int)v > max) max = (int)v;
        var arr = new string?[max + 1];
        foreach (var v in values)
        {
            string t = GetTokenKindText(v);
            if (t.Length > 0) arr[(int)v] = t;
        }
        arr[(int)TokenKind.AlwaysKeyword] = "always";
        arr[(int)TokenKind.AndKeyword] = "and";
        arr[(int)TokenKind.AssignKeyword] = "assign";
        arr[(int)TokenKind.BeginKeyword] = "begin";
        arr[(int)TokenKind.BufKeyword] = "buf";
        arr[(int)TokenKind.BufIf0Keyword] = "bufif0";
        arr[(int)TokenKind.BufIf1Keyword] = "bufif1";
        arr[(int)TokenKind.CaseKeyword] = "case";
        arr[(int)TokenKind.CaseXKeyword] = "casex";
        arr[(int)TokenKind.CaseZKeyword] = "casez";
        arr[(int)TokenKind.CmosKeyword] = "cmos";
        arr[(int)TokenKind.DeassignKeyword] = "deassign";
        arr[(int)TokenKind.DefaultKeyword] = "default";
        arr[(int)TokenKind.DefParamKeyword] = "defparam";
        arr[(int)TokenKind.DisableKeyword] = "disable";
        arr[(int)TokenKind.EdgeKeyword] = "edge";
        arr[(int)TokenKind.ElseKeyword] = "else";
        arr[(int)TokenKind.EndKeyword] = "end";
        arr[(int)TokenKind.EndCaseKeyword] = "endcase";
        arr[(int)TokenKind.EndFunctionKeyword] = "endfunction";
        arr[(int)TokenKind.EndModuleKeyword] = "endmodule";
        arr[(int)TokenKind.EndPrimitiveKeyword] = "endprimitive";
        arr[(int)TokenKind.EndSpecifyKeyword] = "endspecify";
        arr[(int)TokenKind.EndTableKeyword] = "endtable";
        arr[(int)TokenKind.EndTaskKeyword] = "endtask";
        arr[(int)TokenKind.EventKeyword] = "event";
        arr[(int)TokenKind.ForKeyword] = "for";
        arr[(int)TokenKind.ForceKeyword] = "force";
        arr[(int)TokenKind.ForeverKeyword] = "forever";
        arr[(int)TokenKind.ForkKeyword] = "fork";
        arr[(int)TokenKind.FunctionKeyword] = "function";
        arr[(int)TokenKind.HighZ0Keyword] = "highz0";
        arr[(int)TokenKind.HighZ1Keyword] = "highz1";
        arr[(int)TokenKind.IfKeyword] = "if";
        arr[(int)TokenKind.IfNoneKeyword] = "ifnone";
        arr[(int)TokenKind.InitialKeyword] = "initial";
        arr[(int)TokenKind.InOutKeyword] = "inout";
        arr[(int)TokenKind.InputKeyword] = "input";
        arr[(int)TokenKind.IntegerKeyword] = "integer";
        arr[(int)TokenKind.JoinKeyword] = "join";
        arr[(int)TokenKind.LargeKeyword] = "large";
        arr[(int)TokenKind.MacromoduleKeyword] = "macromodule";
        arr[(int)TokenKind.MediumKeyword] = "medium";
        arr[(int)TokenKind.ModuleKeyword] = "module";
        arr[(int)TokenKind.NandKeyword] = "nand";
        arr[(int)TokenKind.NegEdgeKeyword] = "negedge";
        arr[(int)TokenKind.NmosKeyword] = "nmos";
        arr[(int)TokenKind.NorKeyword] = "nor";
        arr[(int)TokenKind.NotKeyword] = "not";
        arr[(int)TokenKind.NotIf0Keyword] = "notif0";
        arr[(int)TokenKind.NotIf1Keyword] = "notif1";
        arr[(int)TokenKind.OrKeyword] = "or";
        arr[(int)TokenKind.OutputKeyword] = "output";
        arr[(int)TokenKind.ParameterKeyword] = "parameter";
        arr[(int)TokenKind.PmosKeyword] = "pmos";
        arr[(int)TokenKind.PosEdgeKeyword] = "posedge";
        arr[(int)TokenKind.PrimitiveKeyword] = "primitive";
        arr[(int)TokenKind.Pull0Keyword] = "pull0";
        arr[(int)TokenKind.Pull1Keyword] = "pull1";
        arr[(int)TokenKind.PullDownKeyword] = "pulldown";
        arr[(int)TokenKind.PullUpKeyword] = "pullup";
        arr[(int)TokenKind.RcmosKeyword] = "rcmos";
        arr[(int)TokenKind.RealKeyword] = "real";
        arr[(int)TokenKind.RealTimeKeyword] = "realtime";
        arr[(int)TokenKind.RegKeyword] = "reg";
        arr[(int)TokenKind.ReleaseKeyword] = "release";
        arr[(int)TokenKind.RepeatKeyword] = "repeat";
        arr[(int)TokenKind.RnmosKeyword] = "rnmos";
        arr[(int)TokenKind.RpmosKeyword] = "rpmos";
        arr[(int)TokenKind.RtranKeyword] = "rtran";
        arr[(int)TokenKind.RtranIf0Keyword] = "rtranif0";
        arr[(int)TokenKind.RtranIf1Keyword] = "rtranif1";
        arr[(int)TokenKind.ScalaredKeyword] = "scalared";
        arr[(int)TokenKind.SmallKeyword] = "small";
        arr[(int)TokenKind.SpecifyKeyword] = "specify";
        arr[(int)TokenKind.SpecParamKeyword] = "specparam";
        arr[(int)TokenKind.Strong0Keyword] = "strong0";
        arr[(int)TokenKind.Strong1Keyword] = "strong1";
        arr[(int)TokenKind.Supply0Keyword] = "supply0";
        arr[(int)TokenKind.Supply1Keyword] = "supply1";
        arr[(int)TokenKind.TableKeyword] = "table";
        arr[(int)TokenKind.TaskKeyword] = "task";
        arr[(int)TokenKind.TimeKeyword] = "time";
        arr[(int)TokenKind.TranKeyword] = "tran";
        arr[(int)TokenKind.TranIf0Keyword] = "tranif0";
        arr[(int)TokenKind.TranIf1Keyword] = "tranif1";
        arr[(int)TokenKind.TriKeyword] = "tri";
        arr[(int)TokenKind.Tri0Keyword] = "tri0";
        arr[(int)TokenKind.Tri1Keyword] = "tri1";
        arr[(int)TokenKind.TriAndKeyword] = "triand";
        arr[(int)TokenKind.TriOrKeyword] = "trior";
        arr[(int)TokenKind.TriRegKeyword] = "trireg";
        arr[(int)TokenKind.VectoredKeyword] = "vectored";
        arr[(int)TokenKind.WaitKeyword] = "wait";
        arr[(int)TokenKind.WAndKeyword] = "wand";
        arr[(int)TokenKind.Weak0Keyword] = "weak0";
        arr[(int)TokenKind.Weak1Keyword] = "weak1";
        arr[(int)TokenKind.WhileKeyword] = "while";
        arr[(int)TokenKind.WireKeyword] = "wire";
        arr[(int)TokenKind.WOrKeyword] = "wor";
        arr[(int)TokenKind.XorKeyword] = "xor";
        arr[(int)TokenKind.XnorKeyword] = "xnor";
        arr[(int)TokenKind.AutomaticKeyword] = "automatic";
        arr[(int)TokenKind.EndGenerateKeyword] = "endgenerate";
        arr[(int)TokenKind.GenerateKeyword] = "generate";
        arr[(int)TokenKind.GenVarKeyword] = "genvar";
        arr[(int)TokenKind.LocalParamKeyword] = "localparam";
        arr[(int)TokenKind.NoShowCancelledKeyword] = "noshowcancelled";
        arr[(int)TokenKind.PulseStyleOnDetectKeyword] = "pulsestyle_ondetect";
        arr[(int)TokenKind.PulseStyleOnEventKeyword] = "pulsestyle_onevent";
        arr[(int)TokenKind.ShowCancelledKeyword] = "showcancelled";
        arr[(int)TokenKind.SignedKeyword] = "signed";
        arr[(int)TokenKind.UnsignedKeyword] = "unsigned";
        arr[(int)TokenKind.CellKeyword] = "cell";
        arr[(int)TokenKind.ConfigKeyword] = "config";
        arr[(int)TokenKind.DesignKeyword] = "design";
        arr[(int)TokenKind.EndConfigKeyword] = "endconfig";
        arr[(int)TokenKind.IncDirKeyword] = "incdir";
        arr[(int)TokenKind.IncludeKeyword] = "include";
        arr[(int)TokenKind.InstanceKeyword] = "instance";
        arr[(int)TokenKind.LibListKeyword] = "liblist";
        arr[(int)TokenKind.LibraryKeyword] = "library";
        arr[(int)TokenKind.UseKeyword] = "use";
        arr[(int)TokenKind.UWireKeyword] = "uwire";
        arr[(int)TokenKind.AliasKeyword] = "alias";
        arr[(int)TokenKind.AlwaysCombKeyword] = "always_comb";
        arr[(int)TokenKind.AlwaysFFKeyword] = "always_ff";
        arr[(int)TokenKind.AlwaysLatchKeyword] = "always_latch";
        arr[(int)TokenKind.AssertKeyword] = "assert";
        arr[(int)TokenKind.AssumeKeyword] = "assume";
        arr[(int)TokenKind.BeforeKeyword] = "before";
        arr[(int)TokenKind.BindKeyword] = "bind";
        arr[(int)TokenKind.BinsKeyword] = "bins";
        arr[(int)TokenKind.BinsOfKeyword] = "binsof";
        arr[(int)TokenKind.BitKeyword] = "bit";
        arr[(int)TokenKind.BreakKeyword] = "break";
        arr[(int)TokenKind.ByteKeyword] = "byte";
        arr[(int)TokenKind.CHandleKeyword] = "chandle";
        arr[(int)TokenKind.ClassKeyword] = "class";
        arr[(int)TokenKind.ClockingKeyword] = "clocking";
        arr[(int)TokenKind.ConstKeyword] = "const";
        arr[(int)TokenKind.ConstraintKeyword] = "constraint";
        arr[(int)TokenKind.ContextKeyword] = "context";
        arr[(int)TokenKind.ContinueKeyword] = "continue";
        arr[(int)TokenKind.CoverKeyword] = "cover";
        arr[(int)TokenKind.CoverGroupKeyword] = "covergroup";
        arr[(int)TokenKind.CoverPointKeyword] = "coverpoint";
        arr[(int)TokenKind.CrossKeyword] = "cross";
        arr[(int)TokenKind.DistKeyword] = "dist";
        arr[(int)TokenKind.DoKeyword] = "do";
        arr[(int)TokenKind.EndClassKeyword] = "endclass";
        arr[(int)TokenKind.EndClockingKeyword] = "endclocking";
        arr[(int)TokenKind.EndGroupKeyword] = "endgroup";
        arr[(int)TokenKind.EndInterfaceKeyword] = "endinterface";
        arr[(int)TokenKind.EndPackageKeyword] = "endpackage";
        arr[(int)TokenKind.EndProgramKeyword] = "endprogram";
        arr[(int)TokenKind.EndPropertyKeyword] = "endproperty";
        arr[(int)TokenKind.EndSequenceKeyword] = "endsequence";
        arr[(int)TokenKind.EnumKeyword] = "enum";
        arr[(int)TokenKind.ExpectKeyword] = "expect";
        arr[(int)TokenKind.ExportKeyword] = "export";
        arr[(int)TokenKind.ExtendsKeyword] = "extends";
        arr[(int)TokenKind.ExternKeyword] = "extern";
        arr[(int)TokenKind.FinalKeyword] = "final";
        arr[(int)TokenKind.FirstMatchKeyword] = "first_match";
        arr[(int)TokenKind.ForeachKeyword] = "foreach";
        arr[(int)TokenKind.ForkJoinKeyword] = "forkjoin";
        arr[(int)TokenKind.IffKeyword] = "iff";
        arr[(int)TokenKind.IgnoreBinsKeyword] = "ignore_bins";
        arr[(int)TokenKind.IllegalBinsKeyword] = "illegal_bins";
        arr[(int)TokenKind.ImportKeyword] = "import";
        arr[(int)TokenKind.InsideKeyword] = "inside";
        arr[(int)TokenKind.IntKeyword] = "int";
        arr[(int)TokenKind.InterfaceKeyword] = "interface";
        arr[(int)TokenKind.IntersectKeyword] = "intersect";
        arr[(int)TokenKind.JoinAnyKeyword] = "join_any";
        arr[(int)TokenKind.JoinNoneKeyword] = "join_none";
        arr[(int)TokenKind.LocalKeyword] = "local";
        arr[(int)TokenKind.LogicKeyword] = "logic";
        arr[(int)TokenKind.LongIntKeyword] = "longint";
        arr[(int)TokenKind.MatchesKeyword] = "matches";
        arr[(int)TokenKind.ModPortKeyword] = "modport";
        arr[(int)TokenKind.NewKeyword] = "new";
        arr[(int)TokenKind.NullKeyword] = "null";
        arr[(int)TokenKind.PackageKeyword] = "package";
        arr[(int)TokenKind.PackedKeyword] = "packed";
        arr[(int)TokenKind.PriorityKeyword] = "priority";
        arr[(int)TokenKind.ProgramKeyword] = "program";
        arr[(int)TokenKind.PropertyKeyword] = "property";
        arr[(int)TokenKind.ProtectedKeyword] = "protected";
        arr[(int)TokenKind.PureKeyword] = "pure";
        arr[(int)TokenKind.RandKeyword] = "rand";
        arr[(int)TokenKind.RandCKeyword] = "randc";
        arr[(int)TokenKind.RandCaseKeyword] = "randcase";
        arr[(int)TokenKind.RandSequenceKeyword] = "randsequence";
        arr[(int)TokenKind.RefKeyword] = "ref";
        arr[(int)TokenKind.ReturnKeyword] = "return";
        arr[(int)TokenKind.SequenceKeyword] = "sequence";
        arr[(int)TokenKind.ShortIntKeyword] = "shortint";
        arr[(int)TokenKind.ShortRealKeyword] = "shortreal";
        arr[(int)TokenKind.SolveKeyword] = "solve";
        arr[(int)TokenKind.StaticKeyword] = "static";
        arr[(int)TokenKind.StringKeyword] = "string";
        arr[(int)TokenKind.StructKeyword] = "struct";
        arr[(int)TokenKind.SuperKeyword] = "super";
        arr[(int)TokenKind.TaggedKeyword] = "tagged";
        arr[(int)TokenKind.ThisKeyword] = "this";
        arr[(int)TokenKind.ThroughoutKeyword] = "throughout";
        arr[(int)TokenKind.TimePrecisionKeyword] = "timeprecision";
        arr[(int)TokenKind.TimeUnitKeyword] = "timeunit";
        arr[(int)TokenKind.TypeKeyword] = "type";
        arr[(int)TokenKind.TypedefKeyword] = "typedef";
        arr[(int)TokenKind.UnionKeyword] = "union";
        arr[(int)TokenKind.UniqueKeyword] = "unique";
        arr[(int)TokenKind.VarKeyword] = "var";
        arr[(int)TokenKind.VirtualKeyword] = "virtual";
        arr[(int)TokenKind.VoidKeyword] = "void";
        arr[(int)TokenKind.WaitOrderKeyword] = "wait_order";
        arr[(int)TokenKind.WildcardKeyword] = "wildcard";
        arr[(int)TokenKind.WithKeyword] = "with";
        arr[(int)TokenKind.WithinKeyword] = "within";
        arr[(int)TokenKind.AcceptOnKeyword] = "accept_on";
        arr[(int)TokenKind.CheckerKeyword] = "checker";
        arr[(int)TokenKind.EndCheckerKeyword] = "endchecker";
        arr[(int)TokenKind.EventuallyKeyword] = "eventually";
        arr[(int)TokenKind.GlobalKeyword] = "global";
        arr[(int)TokenKind.ImpliesKeyword] = "implies";
        arr[(int)TokenKind.LetKeyword] = "let";
        arr[(int)TokenKind.NextTimeKeyword] = "nexttime";
        arr[(int)TokenKind.RejectOnKeyword] = "reject_on";
        arr[(int)TokenKind.RestrictKeyword] = "restrict";
        arr[(int)TokenKind.SAlwaysKeyword] = "s_always";
        arr[(int)TokenKind.SEventuallyKeyword] = "s_eventually";
        arr[(int)TokenKind.SNextTimeKeyword] = "s_nexttime";
        arr[(int)TokenKind.SUntilKeyword] = "s_until";
        arr[(int)TokenKind.SUntilWithKeyword] = "s_until_with";
        arr[(int)TokenKind.StrongKeyword] = "strong";
        arr[(int)TokenKind.SyncAcceptOnKeyword] = "sync_accept_on";
        arr[(int)TokenKind.SyncRejectOnKeyword] = "sync_reject_on";
        arr[(int)TokenKind.Unique0Keyword] = "unique0";
        arr[(int)TokenKind.UntilKeyword] = "until";
        arr[(int)TokenKind.UntilWithKeyword] = "until_with";
        arr[(int)TokenKind.UntypedKeyword] = "untyped";
        arr[(int)TokenKind.WeakKeyword] = "weak";
        arr[(int)TokenKind.ImplementsKeyword] = "implements";
        arr[(int)TokenKind.InterconnectKeyword] = "interconnect";
        arr[(int)TokenKind.NetTypeKeyword] = "nettype";
        arr[(int)TokenKind.SoftKeyword] = "soft";
        return arr;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static string? GetFixedText(TokenKind kind)
    {
        int idx = (int)kind;
        var arr = s_fixedText;
        return (uint)idx < (uint)arr.Length ? arr[idx] : null;
    }
}
