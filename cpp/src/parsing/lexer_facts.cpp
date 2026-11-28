#include "slang/parsing/lexer_facts.hpp"

#include <array>
#include <cstring>

namespace slang::parsing {

namespace {

struct KwEntry {
    std::string_view key{};
    TokenKind kind = TokenKind::Unknown;
    KeywordVersion min_ver = KeywordVersion::V1364_1995;
};

constexpr size_t kw_hash(std::string_view s) noexcept {
    size_t n = s.size();
    return ((static_cast<size_t>(static_cast<uint8_t>(s[0])) * 31) ^
            (static_cast<size_t>(static_cast<uint8_t>(s[n - 1])) * 131) ^
            (static_cast<size_t>(static_cast<uint8_t>(s[n >> 1])) * 17) ^
            (static_cast<size_t>(static_cast<uint8_t>(s[1])) * 53) ^
            (n * 7)) & 1023u;
}

constexpr std::array<KwEntry, 248> kKeywords = {{
    {"always", TokenKind::AlwaysKeyword, KeywordVersion::V1364_1995},
    {"and", TokenKind::AndKeyword, KeywordVersion::V1364_1995},
    {"assign", TokenKind::AssignKeyword, KeywordVersion::V1364_1995},
    {"begin", TokenKind::BeginKeyword, KeywordVersion::V1364_1995},
    {"buf", TokenKind::BufKeyword, KeywordVersion::V1364_1995},
    {"bufif0", TokenKind::BufIf0Keyword, KeywordVersion::V1364_1995},
    {"bufif1", TokenKind::BufIf1Keyword, KeywordVersion::V1364_1995},
    {"case", TokenKind::CaseKeyword, KeywordVersion::V1364_1995},
    {"casex", TokenKind::CaseXKeyword, KeywordVersion::V1364_1995},
    {"casez", TokenKind::CaseZKeyword, KeywordVersion::V1364_1995},
    {"cmos", TokenKind::CmosKeyword, KeywordVersion::V1364_1995},
    {"deassign", TokenKind::DeassignKeyword, KeywordVersion::V1364_1995},
    {"default", TokenKind::DefaultKeyword, KeywordVersion::V1364_1995},
    {"defparam", TokenKind::DefParamKeyword, KeywordVersion::V1364_1995},
    {"disable", TokenKind::DisableKeyword, KeywordVersion::V1364_1995},
    {"edge", TokenKind::EdgeKeyword, KeywordVersion::V1364_1995},
    {"else", TokenKind::ElseKeyword, KeywordVersion::V1364_1995},
    {"end", TokenKind::EndKeyword, KeywordVersion::V1364_1995},
    {"endcase", TokenKind::EndCaseKeyword, KeywordVersion::V1364_1995},
    {"endfunction", TokenKind::EndFunctionKeyword, KeywordVersion::V1364_1995},
    {"endmodule", TokenKind::EndModuleKeyword, KeywordVersion::V1364_1995},
    {"endprimitive", TokenKind::EndPrimitiveKeyword, KeywordVersion::V1364_1995},
    {"endspecify", TokenKind::EndSpecifyKeyword, KeywordVersion::V1364_1995},
    {"endtable", TokenKind::EndTableKeyword, KeywordVersion::V1364_1995},
    {"endtask", TokenKind::EndTaskKeyword, KeywordVersion::V1364_1995},
    {"event", TokenKind::EventKeyword, KeywordVersion::V1364_1995},
    {"for", TokenKind::ForKeyword, KeywordVersion::V1364_1995},
    {"force", TokenKind::ForceKeyword, KeywordVersion::V1364_1995},
    {"forever", TokenKind::ForeverKeyword, KeywordVersion::V1364_1995},
    {"fork", TokenKind::ForkKeyword, KeywordVersion::V1364_1995},
    {"function", TokenKind::FunctionKeyword, KeywordVersion::V1364_1995},
    {"highz0", TokenKind::HighZ0Keyword, KeywordVersion::V1364_1995},
    {"highz1", TokenKind::HighZ1Keyword, KeywordVersion::V1364_1995},
    {"if", TokenKind::IfKeyword, KeywordVersion::V1364_1995},
    {"ifnone", TokenKind::IfNoneKeyword, KeywordVersion::V1364_1995},
    {"initial", TokenKind::InitialKeyword, KeywordVersion::V1364_1995},
    {"inout", TokenKind::InOutKeyword, KeywordVersion::V1364_1995},
    {"input", TokenKind::InputKeyword, KeywordVersion::V1364_1995},
    {"integer", TokenKind::IntegerKeyword, KeywordVersion::V1364_1995},
    {"join", TokenKind::JoinKeyword, KeywordVersion::V1364_1995},
    {"large", TokenKind::LargeKeyword, KeywordVersion::V1364_1995},
    {"macromodule", TokenKind::MacromoduleKeyword, KeywordVersion::V1364_1995},
    {"medium", TokenKind::MediumKeyword, KeywordVersion::V1364_1995},
    {"module", TokenKind::ModuleKeyword, KeywordVersion::V1364_1995},
    {"nand", TokenKind::NandKeyword, KeywordVersion::V1364_1995},
    {"negedge", TokenKind::NegEdgeKeyword, KeywordVersion::V1364_1995},
    {"nmos", TokenKind::NmosKeyword, KeywordVersion::V1364_1995},
    {"nor", TokenKind::NorKeyword, KeywordVersion::V1364_1995},
    {"not", TokenKind::NotKeyword, KeywordVersion::V1364_1995},
    {"notif0", TokenKind::NotIf0Keyword, KeywordVersion::V1364_1995},
    {"notif1", TokenKind::NotIf1Keyword, KeywordVersion::V1364_1995},
    {"or", TokenKind::OrKeyword, KeywordVersion::V1364_1995},
    {"output", TokenKind::OutputKeyword, KeywordVersion::V1364_1995},
    {"parameter", TokenKind::ParameterKeyword, KeywordVersion::V1364_1995},
    {"pmos", TokenKind::PmosKeyword, KeywordVersion::V1364_1995},
    {"posedge", TokenKind::PosEdgeKeyword, KeywordVersion::V1364_1995},
    {"primitive", TokenKind::PrimitiveKeyword, KeywordVersion::V1364_1995},
    {"pull0", TokenKind::Pull0Keyword, KeywordVersion::V1364_1995},
    {"pull1", TokenKind::Pull1Keyword, KeywordVersion::V1364_1995},
    {"pulldown", TokenKind::PullDownKeyword, KeywordVersion::V1364_1995},
    {"pullup", TokenKind::PullUpKeyword, KeywordVersion::V1364_1995},
    {"rcmos", TokenKind::RcmosKeyword, KeywordVersion::V1364_1995},
    {"real", TokenKind::RealKeyword, KeywordVersion::V1364_1995},
    {"realtime", TokenKind::RealTimeKeyword, KeywordVersion::V1364_1995},
    {"reg", TokenKind::RegKeyword, KeywordVersion::V1364_1995},
    {"release", TokenKind::ReleaseKeyword, KeywordVersion::V1364_1995},
    {"repeat", TokenKind::RepeatKeyword, KeywordVersion::V1364_1995},
    {"rnmos", TokenKind::RnmosKeyword, KeywordVersion::V1364_1995},
    {"rpmos", TokenKind::RpmosKeyword, KeywordVersion::V1364_1995},
    {"rtran", TokenKind::RtranKeyword, KeywordVersion::V1364_1995},
    {"rtranif0", TokenKind::RtranIf0Keyword, KeywordVersion::V1364_1995},
    {"rtranif1", TokenKind::RtranIf1Keyword, KeywordVersion::V1364_1995},
    {"scalared", TokenKind::ScalaredKeyword, KeywordVersion::V1364_1995},
    {"small", TokenKind::SmallKeyword, KeywordVersion::V1364_1995},
    {"specify", TokenKind::SpecifyKeyword, KeywordVersion::V1364_1995},
    {"specparam", TokenKind::SpecParamKeyword, KeywordVersion::V1364_1995},
    {"strong0", TokenKind::Strong0Keyword, KeywordVersion::V1364_1995},
    {"strong1", TokenKind::Strong1Keyword, KeywordVersion::V1364_1995},
    {"supply0", TokenKind::Supply0Keyword, KeywordVersion::V1364_1995},
    {"supply1", TokenKind::Supply1Keyword, KeywordVersion::V1364_1995},
    {"table", TokenKind::TableKeyword, KeywordVersion::V1364_1995},
    {"task", TokenKind::TaskKeyword, KeywordVersion::V1364_1995},
    {"time", TokenKind::TimeKeyword, KeywordVersion::V1364_1995},
    {"tran", TokenKind::TranKeyword, KeywordVersion::V1364_1995},
    {"tranif0", TokenKind::TranIf0Keyword, KeywordVersion::V1364_1995},
    {"tranif1", TokenKind::TranIf1Keyword, KeywordVersion::V1364_1995},
    {"tri", TokenKind::TriKeyword, KeywordVersion::V1364_1995},
    {"tri0", TokenKind::Tri0Keyword, KeywordVersion::V1364_1995},
    {"tri1", TokenKind::Tri1Keyword, KeywordVersion::V1364_1995},
    {"triand", TokenKind::TriAndKeyword, KeywordVersion::V1364_1995},
    {"trior", TokenKind::TriOrKeyword, KeywordVersion::V1364_1995},
    {"trireg", TokenKind::TriRegKeyword, KeywordVersion::V1364_1995},
    {"vectored", TokenKind::VectoredKeyword, KeywordVersion::V1364_1995},
    {"wait", TokenKind::WaitKeyword, KeywordVersion::V1364_1995},
    {"wand", TokenKind::WAndKeyword, KeywordVersion::V1364_1995},
    {"weak0", TokenKind::Weak0Keyword, KeywordVersion::V1364_1995},
    {"weak1", TokenKind::Weak1Keyword, KeywordVersion::V1364_1995},
    {"while", TokenKind::WhileKeyword, KeywordVersion::V1364_1995},
    {"wire", TokenKind::WireKeyword, KeywordVersion::V1364_1995},
    {"wor", TokenKind::WOrKeyword, KeywordVersion::V1364_1995},
    {"xor", TokenKind::XorKeyword, KeywordVersion::V1364_1995},
    {"xnor", TokenKind::XnorKeyword, KeywordVersion::V1364_1995},
    {"automatic", TokenKind::AutomaticKeyword, KeywordVersion::V1364_2001NoConfig},
    {"endgenerate", TokenKind::EndGenerateKeyword, KeywordVersion::V1364_2001NoConfig},
    {"generate", TokenKind::GenerateKeyword, KeywordVersion::V1364_2001NoConfig},
    {"genvar", TokenKind::GenVarKeyword, KeywordVersion::V1364_2001NoConfig},
    {"localparam", TokenKind::LocalParamKeyword, KeywordVersion::V1364_2001NoConfig},
    {"noshowcancelled", TokenKind::NoShowCancelledKeyword, KeywordVersion::V1364_2001NoConfig},
    {"pulsestyle_ondetect", TokenKind::PulseStyleOnDetectKeyword, KeywordVersion::V1364_2001NoConfig},
    {"pulsestyle_onevent", TokenKind::PulseStyleOnEventKeyword, KeywordVersion::V1364_2001NoConfig},
    {"showcancelled", TokenKind::ShowCancelledKeyword, KeywordVersion::V1364_2001NoConfig},
    {"signed", TokenKind::SignedKeyword, KeywordVersion::V1364_2001NoConfig},
    {"unsigned", TokenKind::UnsignedKeyword, KeywordVersion::V1364_2001NoConfig},
    {"cell", TokenKind::CellKeyword, KeywordVersion::V1364_2001},
    {"config", TokenKind::ConfigKeyword, KeywordVersion::V1364_2001},
    {"design", TokenKind::DesignKeyword, KeywordVersion::V1364_2001},
    {"endconfig", TokenKind::EndConfigKeyword, KeywordVersion::V1364_2001},
    {"incdir", TokenKind::IncDirKeyword, KeywordVersion::V1364_2001},
    {"include", TokenKind::IncludeKeyword, KeywordVersion::V1364_2001},
    {"instance", TokenKind::InstanceKeyword, KeywordVersion::V1364_2001},
    {"liblist", TokenKind::LibListKeyword, KeywordVersion::V1364_2001},
    {"library", TokenKind::LibraryKeyword, KeywordVersion::V1364_2001},
    {"use", TokenKind::UseKeyword, KeywordVersion::V1364_2001},
    {"uwire", TokenKind::UWireKeyword, KeywordVersion::V1364_2005},
    {"alias", TokenKind::AliasKeyword, KeywordVersion::V1800_2005},
    {"always_comb", TokenKind::AlwaysCombKeyword, KeywordVersion::V1800_2005},
    {"always_ff", TokenKind::AlwaysFFKeyword, KeywordVersion::V1800_2005},
    {"always_latch", TokenKind::AlwaysLatchKeyword, KeywordVersion::V1800_2005},
    {"assert", TokenKind::AssertKeyword, KeywordVersion::V1800_2005},
    {"assume", TokenKind::AssumeKeyword, KeywordVersion::V1800_2005},
    {"before", TokenKind::BeforeKeyword, KeywordVersion::V1800_2005},
    {"bind", TokenKind::BindKeyword, KeywordVersion::V1800_2005},
    {"bins", TokenKind::BinsKeyword, KeywordVersion::V1800_2005},
    {"binsof", TokenKind::BinsOfKeyword, KeywordVersion::V1800_2005},
    {"bit", TokenKind::BitKeyword, KeywordVersion::V1800_2005},
    {"break", TokenKind::BreakKeyword, KeywordVersion::V1800_2005},
    {"byte", TokenKind::ByteKeyword, KeywordVersion::V1800_2005},
    {"chandle", TokenKind::CHandleKeyword, KeywordVersion::V1800_2005},
    {"class", TokenKind::ClassKeyword, KeywordVersion::V1800_2005},
    {"clocking", TokenKind::ClockingKeyword, KeywordVersion::V1800_2005},
    {"const", TokenKind::ConstKeyword, KeywordVersion::V1800_2005},
    {"constraint", TokenKind::ConstraintKeyword, KeywordVersion::V1800_2005},
    {"context", TokenKind::ContextKeyword, KeywordVersion::V1800_2005},
    {"continue", TokenKind::ContinueKeyword, KeywordVersion::V1800_2005},
    {"cover", TokenKind::CoverKeyword, KeywordVersion::V1800_2005},
    {"covergroup", TokenKind::CoverGroupKeyword, KeywordVersion::V1800_2005},
    {"coverpoint", TokenKind::CoverPointKeyword, KeywordVersion::V1800_2005},
    {"cross", TokenKind::CrossKeyword, KeywordVersion::V1800_2005},
    {"dist", TokenKind::DistKeyword, KeywordVersion::V1800_2005},
    {"do", TokenKind::DoKeyword, KeywordVersion::V1800_2005},
    {"endclass", TokenKind::EndClassKeyword, KeywordVersion::V1800_2005},
    {"endclocking", TokenKind::EndClockingKeyword, KeywordVersion::V1800_2005},
    {"endgroup", TokenKind::EndGroupKeyword, KeywordVersion::V1800_2005},
    {"endinterface", TokenKind::EndInterfaceKeyword, KeywordVersion::V1800_2005},
    {"endpackage", TokenKind::EndPackageKeyword, KeywordVersion::V1800_2005},
    {"endprogram", TokenKind::EndProgramKeyword, KeywordVersion::V1800_2005},
    {"endproperty", TokenKind::EndPropertyKeyword, KeywordVersion::V1800_2005},
    {"endsequence", TokenKind::EndSequenceKeyword, KeywordVersion::V1800_2005},
    {"enum", TokenKind::EnumKeyword, KeywordVersion::V1800_2005},
    {"expect", TokenKind::ExpectKeyword, KeywordVersion::V1800_2005},
    {"export", TokenKind::ExportKeyword, KeywordVersion::V1800_2005},
    {"extends", TokenKind::ExtendsKeyword, KeywordVersion::V1800_2005},
    {"extern", TokenKind::ExternKeyword, KeywordVersion::V1800_2005},
    {"final", TokenKind::FinalKeyword, KeywordVersion::V1800_2005},
    {"first_match", TokenKind::FirstMatchKeyword, KeywordVersion::V1800_2005},
    {"foreach", TokenKind::ForeachKeyword, KeywordVersion::V1800_2005},
    {"forkjoin", TokenKind::ForkJoinKeyword, KeywordVersion::V1800_2005},
    {"iff", TokenKind::IffKeyword, KeywordVersion::V1800_2005},
    {"ignore_bins", TokenKind::IgnoreBinsKeyword, KeywordVersion::V1800_2005},
    {"illegal_bins", TokenKind::IllegalBinsKeyword, KeywordVersion::V1800_2005},
    {"import", TokenKind::ImportKeyword, KeywordVersion::V1800_2005},
    {"inside", TokenKind::InsideKeyword, KeywordVersion::V1800_2005},
    {"int", TokenKind::IntKeyword, KeywordVersion::V1800_2005},
    {"interface", TokenKind::InterfaceKeyword, KeywordVersion::V1800_2005},
    {"intersect", TokenKind::IntersectKeyword, KeywordVersion::V1800_2005},
    {"join_any", TokenKind::JoinAnyKeyword, KeywordVersion::V1800_2005},
    {"join_none", TokenKind::JoinNoneKeyword, KeywordVersion::V1800_2005},
    {"local", TokenKind::LocalKeyword, KeywordVersion::V1800_2005},
    {"logic", TokenKind::LogicKeyword, KeywordVersion::V1800_2005},
    {"longint", TokenKind::LongIntKeyword, KeywordVersion::V1800_2005},
    {"matches", TokenKind::MatchesKeyword, KeywordVersion::V1800_2005},
    {"modport", TokenKind::ModPortKeyword, KeywordVersion::V1800_2005},
    {"new", TokenKind::NewKeyword, KeywordVersion::V1800_2005},
    {"null", TokenKind::NullKeyword, KeywordVersion::V1800_2005},
    {"package", TokenKind::PackageKeyword, KeywordVersion::V1800_2005},
    {"packed", TokenKind::PackedKeyword, KeywordVersion::V1800_2005},
    {"priority", TokenKind::PriorityKeyword, KeywordVersion::V1800_2005},
    {"program", TokenKind::ProgramKeyword, KeywordVersion::V1800_2005},
    {"property", TokenKind::PropertyKeyword, KeywordVersion::V1800_2005},
    {"protected", TokenKind::ProtectedKeyword, KeywordVersion::V1800_2005},
    {"pure", TokenKind::PureKeyword, KeywordVersion::V1800_2005},
    {"rand", TokenKind::RandKeyword, KeywordVersion::V1800_2005},
    {"randc", TokenKind::RandCKeyword, KeywordVersion::V1800_2005},
    {"randcase", TokenKind::RandCaseKeyword, KeywordVersion::V1800_2005},
    {"randsequence", TokenKind::RandSequenceKeyword, KeywordVersion::V1800_2005},
    {"ref", TokenKind::RefKeyword, KeywordVersion::V1800_2005},
    {"return", TokenKind::ReturnKeyword, KeywordVersion::V1800_2005},
    {"sequence", TokenKind::SequenceKeyword, KeywordVersion::V1800_2005},
    {"shortint", TokenKind::ShortIntKeyword, KeywordVersion::V1800_2005},
    {"shortreal", TokenKind::ShortRealKeyword, KeywordVersion::V1800_2005},
    {"solve", TokenKind::SolveKeyword, KeywordVersion::V1800_2005},
    {"static", TokenKind::StaticKeyword, KeywordVersion::V1800_2005},
    {"string", TokenKind::StringKeyword, KeywordVersion::V1800_2005},
    {"struct", TokenKind::StructKeyword, KeywordVersion::V1800_2005},
    {"super", TokenKind::SuperKeyword, KeywordVersion::V1800_2005},
    {"tagged", TokenKind::TaggedKeyword, KeywordVersion::V1800_2005},
    {"this", TokenKind::ThisKeyword, KeywordVersion::V1800_2005},
    {"throughout", TokenKind::ThroughoutKeyword, KeywordVersion::V1800_2005},
    {"timeprecision", TokenKind::TimePrecisionKeyword, KeywordVersion::V1800_2005},
    {"timeunit", TokenKind::TimeUnitKeyword, KeywordVersion::V1800_2005},
    {"type", TokenKind::TypeKeyword, KeywordVersion::V1800_2005},
    {"typedef", TokenKind::TypedefKeyword, KeywordVersion::V1800_2005},
    {"union", TokenKind::UnionKeyword, KeywordVersion::V1800_2005},
    {"unique", TokenKind::UniqueKeyword, KeywordVersion::V1800_2005},
    {"var", TokenKind::VarKeyword, KeywordVersion::V1800_2005},
    {"virtual", TokenKind::VirtualKeyword, KeywordVersion::V1800_2005},
    {"void", TokenKind::VoidKeyword, KeywordVersion::V1800_2005},
    {"wait_order", TokenKind::WaitOrderKeyword, KeywordVersion::V1800_2005},
    {"wildcard", TokenKind::WildcardKeyword, KeywordVersion::V1800_2005},
    {"with", TokenKind::WithKeyword, KeywordVersion::V1800_2005},
    {"within", TokenKind::WithinKeyword, KeywordVersion::V1800_2005},
    {"accept_on", TokenKind::AcceptOnKeyword, KeywordVersion::V1800_2009},
    {"checker", TokenKind::CheckerKeyword, KeywordVersion::V1800_2009},
    {"endchecker", TokenKind::EndCheckerKeyword, KeywordVersion::V1800_2009},
    {"eventually", TokenKind::EventuallyKeyword, KeywordVersion::V1800_2009},
    {"global", TokenKind::GlobalKeyword, KeywordVersion::V1800_2009},
    {"implies", TokenKind::ImpliesKeyword, KeywordVersion::V1800_2009},
    {"let", TokenKind::LetKeyword, KeywordVersion::V1800_2009},
    {"nexttime", TokenKind::NextTimeKeyword, KeywordVersion::V1800_2009},
    {"reject_on", TokenKind::RejectOnKeyword, KeywordVersion::V1800_2009},
    {"restrict", TokenKind::RestrictKeyword, KeywordVersion::V1800_2009},
    {"s_always", TokenKind::SAlwaysKeyword, KeywordVersion::V1800_2009},
    {"s_eventually", TokenKind::SEventuallyKeyword, KeywordVersion::V1800_2009},
    {"s_nexttime", TokenKind::SNextTimeKeyword, KeywordVersion::V1800_2009},
    {"s_until", TokenKind::SUntilKeyword, KeywordVersion::V1800_2009},
    {"s_until_with", TokenKind::SUntilWithKeyword, KeywordVersion::V1800_2009},
    {"strong", TokenKind::StrongKeyword, KeywordVersion::V1800_2009},
    {"sync_accept_on", TokenKind::SyncAcceptOnKeyword, KeywordVersion::V1800_2009},
    {"sync_reject_on", TokenKind::SyncRejectOnKeyword, KeywordVersion::V1800_2009},
    {"unique0", TokenKind::Unique0Keyword, KeywordVersion::V1800_2009},
    {"until", TokenKind::UntilKeyword, KeywordVersion::V1800_2009},
    {"until_with", TokenKind::UntilWithKeyword, KeywordVersion::V1800_2009},
    {"untyped", TokenKind::UntypedKeyword, KeywordVersion::V1800_2009},
    {"weak", TokenKind::WeakKeyword, KeywordVersion::V1800_2009},
    {"implements", TokenKind::ImplementsKeyword, KeywordVersion::V1800_2012},
    {"interconnect", TokenKind::InterconnectKeyword, KeywordVersion::V1800_2012},
    {"nettype", TokenKind::NetTypeKeyword, KeywordVersion::V1800_2012},
    {"soft", TokenKind::SoftKeyword, KeywordVersion::V1800_2012},
}};

constexpr auto kKwTable = []() constexpr {
    std::array<KwEntry, 1024> table{};
    for (const auto& e : kKeywords) {
        size_t idx = kw_hash(e.key);
        while (!table[idx].key.empty())
            idx = (idx + 1) & 1023u;
        table[idx] = e;
    }
    return table;
}();

struct FixedEntry {
    TokenKind kind;
    std::string_view text;
    std::string_view quoted;
};

constexpr auto kPunctFixed = std::to_array<FixedEntry>({
    {TokenKind::Apostrophe, "'", "\"'\""},
    {TokenKind::ApostropheOpenBrace, "'{", "\"'{\""},
    {TokenKind::OpenBrace, "{", "\"{\""},
    {TokenKind::CloseBrace, "}", "\"}\""},
    {TokenKind::OpenBracket, "[", "\"[\""},
    {TokenKind::CloseBracket, "]", "\"]\""},
    {TokenKind::OpenParenthesis, "(", "\"(\""},
    {TokenKind::CloseParenthesis, ")", "\")\""},
    {TokenKind::Semicolon, ";", "\";\""},
    {TokenKind::Colon, ":", "\":\""},
    {TokenKind::ColonEquals, ":=", "\":=\""},
    {TokenKind::ColonSlash, ":/", "\":/\""},
    {TokenKind::DoubleColon, "::", "\"::\""},
    {TokenKind::Comma, ",", "\",\""},
    {TokenKind::Dot, ".", "\".\""},
    {TokenKind::Slash, "/", "\"/\""},
    {TokenKind::Star, "*", "\"*\""},
    {TokenKind::DoubleStar, "**", "\"**\""},
    {TokenKind::StarArrow, "*>", "\"*>\""},
    {TokenKind::Plus, "+", "\"+\""},
    {TokenKind::DoublePlus, "++", "\"++\""},
    {TokenKind::PlusColon, "+:", "\"+:\""},
    {TokenKind::PlusDivMinus, "+/-", "\"+/-\""},
    {TokenKind::PlusModMinus, "+%-", "\"+%-\""},
    {TokenKind::Minus, "-", "\"-\""},
    {TokenKind::DoubleMinus, "--", "\"--\""},
    {TokenKind::MinusColon, "-:", "\"-:\""},
    {TokenKind::MinusArrow, "->", "\"->\""},
    {TokenKind::MinusDoubleArrow, "->>", "\"->>\""},
    {TokenKind::Tilde, "~", "\"~\""},
    {TokenKind::TildeAnd, "~&", "\"~&\""},
    {TokenKind::TildeOr, "~|", "\"~|\""},
    {TokenKind::TildeXor, "~^", "\"~^\""},
    {TokenKind::Dollar, "$", "\"$\""},
    {TokenKind::Question, "?", "\"?\""},
    {TokenKind::Hash, "#", "\"#\""},
    {TokenKind::DoubleHash, "##", "\"##\""},
    {TokenKind::HashMinusHash, "#-#", "\"#-#\""},
    {TokenKind::HashEqualsHash, "#=#", "\"#=#\""},
    {TokenKind::Xor, "^", "\"^\""},
    {TokenKind::XorTilde, "^~", "\"^~\""},
    {TokenKind::Equals, "=", "\"=\""},
    {TokenKind::DoubleEquals, "==", "\"==\""},
    {TokenKind::DoubleEqualsQuestion, "==?", "\"==?\""},
    {TokenKind::TripleEquals, "===", "\"===\""},
    {TokenKind::EqualsArrow, "=>", "\"=>\""},
    {TokenKind::PlusEqual, "+=", "\"+=\""},
    {TokenKind::MinusEqual, "-=", "\"-=\""},
    {TokenKind::SlashEqual, "/=", "\"/=\""},
    {TokenKind::StarEqual, "*=", "\"*=\""},
    {TokenKind::AndEqual, "&=", "\"&=\""},
    {TokenKind::OrEqual, "|=", "\"|=\""},
    {TokenKind::PercentEqual, "%=", "\"%=\""},
    {TokenKind::XorEqual, "^=", "\"^=\""},
    {TokenKind::LeftShiftEqual, "<<=", "\"<<=\""},
    {TokenKind::TripleLeftShiftEqual, "<<<=", "\"<<<=\""},
    {TokenKind::RightShiftEqual, ">>=", "\">>=\""},
    {TokenKind::TripleRightShiftEqual, ">>>=", "\">>>=\""},
    {TokenKind::LeftShift, "<<", "\"<<\""},
    {TokenKind::RightShift, ">>", "\">>\""},
    {TokenKind::TripleLeftShift, "<<<", "\"<<<\""},
    {TokenKind::TripleRightShift, ">>>", "\">>>\""},
    {TokenKind::Exclamation, "!", "\"!\""},
    {TokenKind::ExclamationEquals, "!=", "\"!=\""},
    {TokenKind::ExclamationEqualsQuestion, "!=?", "\"!=?\""},
    {TokenKind::ExclamationDoubleEquals, "!==", "\"!==\""},
    {TokenKind::Percent, "%", "\"%\""},
    {TokenKind::LessThan, "<", "\"<\""},
    {TokenKind::LessThanEquals, "<=", "\"<=\""},
    {TokenKind::LessThanMinusArrow, "<->", "\"<->\""},
    {TokenKind::GreaterThan, ">", "\">\""},
    {TokenKind::GreaterThanEquals, ">=", "\">=\""},
    {TokenKind::Or, "|", "\"|\""},
    {TokenKind::DoubleOr, "||", "\"||\""},
    {TokenKind::OrMinusArrow, "|->", "\"|->\""},
    {TokenKind::OrEqualsArrow, "|=>", "\"|=>\""},
    {TokenKind::At, "@", "\"@\""},
    {TokenKind::DoubleAt, "@@", "\"@@\""},
    {TokenKind::And, "&", "\"&\""},
    {TokenKind::DoubleAnd, "&&", "\"&&\""},
    {TokenKind::TripleAnd, "&&&", "\"&&&\""},
    {TokenKind::OneStep, "1step", "\"1step\""},
    {TokenKind::UnitSystemName, "$unit", "\"$unit\""},
    {TokenKind::RootSystemName, "$root", "\"$root\""},
    {TokenKind::MacroQuote, "`\"", "\"`\\\"\""},
    {TokenKind::MacroTripleQuote, "`\"\"\"", "\"`\\\"\\\"\\\"\""},
    {TokenKind::MacroEscapedQuote, "`\\`\"", "\"`\\\\`\\\"\""},
    {TokenKind::MacroPaste, "``", "\"``\""},
});

constexpr size_t kNumTokenKinds = static_cast<size_t>(TokenKind::Count_);

constexpr auto kFixedTextTable = []() constexpr {
    std::array<std::string_view, kNumTokenKinds> arr{};
    for (const auto& e : kPunctFixed)
        arr[static_cast<size_t>(e.kind)] = e.text;
    for (const auto& k : kKeywords)
        arr[static_cast<size_t>(k.kind)] = k.key;
    return arr;
}();

// Compile-time flat char pool for quoted keywords (`"always"`, `"module"`, ...).
struct QuotedPool {
    std::array<char, 4096> chars{};
    std::array<uint16_t, kNumTokenKinds> off{};
    std::array<uint8_t, kNumTokenKinds> len{};
};

constexpr QuotedPool kFixedQuotedPool = []() constexpr {
    QuotedPool pool{};
    size_t pos = 0;
    auto add = [&](TokenKind kind, std::string_view quoted) {
        auto idx = static_cast<size_t>(kind);
        pool.off[idx] = static_cast<uint16_t>(pos);
        pool.len[idx] = static_cast<uint8_t>(quoted.size());
        for (char c : quoted)
            pool.chars[pos++] = c;
    };
    for (const auto& e : kPunctFixed)
        add(e.kind, e.quoted);
    for (const auto& k : kKeywords) {
        auto idx = static_cast<size_t>(k.kind);
        pool.off[idx] = static_cast<uint16_t>(pos);
        pool.len[idx] = static_cast<uint8_t>(k.key.size() + 2);
        pool.chars[pos++] = '"';
        for (char c : k.key)
            pool.chars[pos++] = c;
        pool.chars[pos++] = '"';
    }
    return pool;
}();

} // namespace

std::optional<LanguageVersion> LexerFacts::parse_language_version(std::string_view text) noexcept {
    if (text == "1364-2005" || text == "v1364_2005") return LanguageVersion::V1364_2005;
    if (text == "1800-2017" || text == "v1800_2017") return LanguageVersion::V1800_2017;
    if (text == "1800-2023" || text == "v1800_2023") return LanguageVersion::V1800_2023;
    return std::nullopt;
}

KeywordVersion LexerFacts::get_default_keyword_version(LanguageVersion lang) noexcept {
    switch (lang) {
        case LanguageVersion::V1364_2005: return KeywordVersion::V1364_2005;
        case LanguageVersion::V1800_2017: return KeywordVersion::V1800_2017;
        case LanguageVersion::V1800_2023: return KeywordVersion::V1800_2023;
    }
    return KeywordVersion::V1800_2017;
}

std::optional<KeywordVersion> LexerFacts::get_keyword_version(std::string_view text) noexcept {
    if (text == "1364-1995") return KeywordVersion::V1364_1995;
    if (text == "1364-2001-noconfig") return KeywordVersion::V1364_2001NoConfig;
    if (text == "1364-2001") return KeywordVersion::V1364_2001;
    if (text == "1364-2005") return KeywordVersion::V1364_2005;
    if (text == "1800-2005") return KeywordVersion::V1800_2005;
    if (text == "1800-2009") return KeywordVersion::V1800_2009;
    if (text == "1800-2012") return KeywordVersion::V1800_2012;
    if (text == "1800-2017") return KeywordVersion::V1800_2017;
    if (text == "1800-2023") return KeywordVersion::V1800_2023;
    return std::nullopt;
}

TokenKind LexerFacts::get_system_keyword_kind(std::string_view text) noexcept {
    if (text == "$root") return TokenKind::RootSystemName;
    if (text == "$unit") return TokenKind::UnitSystemName;
    return TokenKind::Unknown;
}

syntax::SyntaxKind LexerFacts::get_directive_kind(std::string_view d,
                                                  bool enable_legacy_protect) noexcept {
    using SK = syntax::SyntaxKind;
    if (d == "begin_keywords") return SK::BeginKeywordsDirective;
    if (d == "celldefine") return SK::CellDefineDirective;
    if (d == "default_nettype") return SK::DefaultNetTypeDirective;
    if (d == "define") return SK::DefineDirective;
    if (d == "else") return SK::ElseDirective;
    if (d == "elsif") return SK::ElsIfDirective;
    if (d == "end_keywords") return SK::EndKeywordsDirective;
    if (d == "endcelldefine") return SK::EndCellDefineDirective;
    if (d == "endif") return SK::EndIfDirective;
    if (d == "ifdef") return SK::IfDefDirective;
    if (d == "ifndef") return SK::IfNDefDirective;
    if (d == "include") return SK::IncludeDirective;
    if (d == "line") return SK::LineDirective;
    if (d == "nounconnected_drive") return SK::NoUnconnectedDriveDirective;
    if (d == "pragma") return SK::PragmaDirective;
    if (d == "resetall") return SK::ResetAllDirective;
    if (d == "timescale") return SK::TimeScaleDirective;
    if (d == "unconnected_drive") return SK::UnconnectedDriveDirective;
    if (d == "undef") return SK::UndefDirective;
    if (d == "undefineall") return SK::UndefineAllDirective;
    if (d == "default_decay_time") return SK::DefaultDecayTimeDirective;
    if (d == "default_trireg_strength") return SK::DefaultTriregStrengthDirective;
    if (d == "delay_mode_distributed") return SK::DelayModeDistributedDirective;
    if (d == "delay_mode_path") return SK::DelayModePathDirective;
    if (d == "delay_mode_unit") return SK::DelayModeUnitDirective;
    if (d == "delay_mode_zero") return SK::DelayModeZeroDirective;
    if (enable_legacy_protect) {
        if (d == "protect") return SK::ProtectDirective;
        if (d == "endprotect") return SK::EndProtectDirective;
        if (d == "protected") return SK::ProtectedDirective;
        if (d == "endprotected") return SK::EndProtectedDirective;
    }
    return SK::MacroUsage;
}

std::optional<TokenKind> LexerFacts::lookup_keyword(std::string_view text,
                                                    KeywordVersion version) noexcept {
    size_t n = text.size();
    if (n < 2 || n > 19 || static_cast<unsigned>(text[0] - 'a') > ('z' - 'a'))
        return std::nullopt;

    size_t idx = kw_hash(text);
    while (true) {
        const auto& entry = kKwTable[idx];
        if (entry.key.empty())
            return std::nullopt;
        if (entry.key.size() == n && std::memcmp(entry.key.data(), text.data(), n) == 0) {
            return version >= entry.min_ver ? std::optional<TokenKind>(entry.kind) : std::nullopt;
        }
        idx = (idx + 1) & 1023u;
    }
}

bool LexerFacts::is_keyword(TokenKind kind) noexcept {
    auto u = static_cast<uint16_t>(kind);
    return u >= static_cast<uint16_t>(TokenKind::OneStep) &&
           u <= static_cast<uint16_t>(TokenKind::XorKeyword);
}

std::string_view LexerFacts::get_token_kind_text(TokenKind kind) noexcept {
    auto idx = static_cast<size_t>(kind);
    return idx < kFixedTextTable.size() ? kFixedTextTable[idx] : std::string_view{};
}

std::string_view LexerFacts::get_fixed_text(TokenKind kind) noexcept {
    auto idx = static_cast<size_t>(kind);
    return idx < kFixedTextTable.size() ? kFixedTextTable[idx] : std::string_view{};
}

std::string_view LexerFacts::get_fixed_text_quoted_json(TokenKind kind) noexcept {
    auto idx = static_cast<size_t>(kind);
    if (idx < kNumTokenKinds && kFixedQuotedPool.len[idx] > 0)
        return {kFixedQuotedPool.chars.data() + kFixedQuotedPool.off[idx], kFixedQuotedPool.len[idx]};
    return {};
}

} // namespace slang::parsing
