//! Lexer unit tests ported from upstream slang LexerTests.cpp.

use slang::numeric::{Logic, TimeUnit};
use slang::parsing::{lex_text, KeywordVersion, LanguageVersion, Lexer, LexerOptions, TokenKind, TokenValue};
use slang::text::BufferID;
use slang::{DiagCode, Diagnostics, TriviaKind};

#[test]
fn test_punctuation_and_operators() {
    let src = "' '{ { } [ ] ( ) ; : := :/ :: , . / * ** *> + ++ +: +/- +%- - -- -: -> ->> ~ ~& ~| ~^ $ ? # ## #-# #=# ^ ^~ = == ==? === => += -= /= *= &= |= %= ^= <<= <<<= >>= >>>= << >> <<< >>> ! != !=? !== % < <= <-> > >= | || |-> |=> @ @@ & && &&&";
    let (tokens, diags) = lex_text(src);
    assert!(diags.is_empty(), "unexpected diagnostics: {diags:?}");

    let expected = [
        TokenKind::Apostrophe,
        TokenKind::ApostropheOpenBrace,
        TokenKind::OpenBrace,
        TokenKind::CloseBrace,
        TokenKind::OpenBracket,
        TokenKind::CloseBracket,
        TokenKind::OpenParenthesis,
        TokenKind::CloseParenthesis,
        TokenKind::Semicolon,
        TokenKind::Colon,
        TokenKind::ColonEquals,
        TokenKind::ColonSlash,
        TokenKind::DoubleColon,
        TokenKind::Comma,
        TokenKind::Dot,
        TokenKind::Slash,
        TokenKind::Star,
        TokenKind::DoubleStar,
        TokenKind::StarArrow,
        TokenKind::Plus,
        TokenKind::DoublePlus,
        TokenKind::PlusColon,
        TokenKind::PlusDivMinus,
        TokenKind::PlusModMinus,
        TokenKind::Minus,
        TokenKind::DoubleMinus,
        TokenKind::MinusColon,
        TokenKind::MinusArrow,
        TokenKind::MinusDoubleArrow,
        TokenKind::Tilde,
        TokenKind::TildeAnd,
        TokenKind::TildeOr,
        TokenKind::TildeXor,
        TokenKind::Dollar,
        TokenKind::Question,
        TokenKind::Hash,
        TokenKind::DoubleHash,
        TokenKind::HashMinusHash,
        TokenKind::HashEqualsHash,
        TokenKind::Xor,
        TokenKind::XorTilde,
        TokenKind::Equals,
        TokenKind::DoubleEquals,
        TokenKind::DoubleEqualsQuestion,
        TokenKind::TripleEquals,
        TokenKind::EqualsArrow,
        TokenKind::PlusEqual,
        TokenKind::MinusEqual,
        TokenKind::SlashEqual,
        TokenKind::StarEqual,
        TokenKind::AndEqual,
        TokenKind::OrEqual,
        TokenKind::PercentEqual,
        TokenKind::XorEqual,
        TokenKind::LeftShiftEqual,
        TokenKind::TripleLeftShiftEqual,
        TokenKind::RightShiftEqual,
        TokenKind::TripleRightShiftEqual,
        TokenKind::LeftShift,
        TokenKind::RightShift,
        TokenKind::TripleLeftShift,
        TokenKind::TripleRightShift,
        TokenKind::Exclamation,
        TokenKind::ExclamationEquals,
        TokenKind::ExclamationEqualsQuestion,
        TokenKind::ExclamationDoubleEquals,
        TokenKind::Percent,
        TokenKind::LessThan,
        TokenKind::LessThanEquals,
        TokenKind::LessThanMinusArrow,
        TokenKind::GreaterThan,
        TokenKind::GreaterThanEquals,
        TokenKind::Or,
        TokenKind::DoubleOr,
        TokenKind::OrMinusArrow,
        TokenKind::OrEqualsArrow,
        TokenKind::At,
        TokenKind::DoubleAt,
        TokenKind::And,
        TokenKind::DoubleAnd,
        TokenKind::TripleAnd,
        TokenKind::EndOfFile,
    ];

    let kinds: Vec<TokenKind> = tokens.iter().map(|t| t.kind).collect();
    assert_eq!(kinds, expected);
}

#[test]
fn test_colon_before_comment_not_colon_slash() {
    let (tokens, diags) = lex_text("foo:// comment\nbar:/* block */baz");
    assert!(diags.is_empty());
    assert_eq!(tokens[0].kind, TokenKind::Identifier);
    assert_eq!(tokens[1].kind, TokenKind::Colon);
    assert_eq!(tokens[2].kind, TokenKind::Identifier);
    assert_eq!(tokens[3].kind, TokenKind::Colon);
    assert_eq!(tokens[4].kind, TokenKind::Identifier);
}

#[test]
fn test_numeric_and_time_literals() {
    let (tokens, diags) = lex_text("42 1_000_000 3.14 2.5e-3 10ns 1.5ps 1step '0 '1 'x 'z 'h 'sb");
    assert!(diags.is_empty());
    assert_eq!(tokens[0].kind, TokenKind::IntegerLiteral);
    assert_eq!(tokens[0].int_value().unwrap().as_u64(), Some(42));
    assert_eq!(tokens[1].int_value().unwrap().as_u64(), Some(1_000_000));
    assert_eq!(tokens[2].kind, TokenKind::RealLiteral);
    assert!((tokens[2].real_value().unwrap() - 3.14).abs() < 1e-12);
    assert_eq!(tokens[3].kind, TokenKind::RealLiteral);
    assert!((tokens[3].real_value().unwrap() - 0.0025).abs() < 1e-12);
    assert_eq!(tokens[4].kind, TokenKind::TimeLiteral);
    assert_eq!(tokens[4].value, TokenValue::Time(10.0, TimeUnit::Nanoseconds));
    assert_eq!(tokens[5].kind, TokenKind::TimeLiteral);
    assert_eq!(tokens[5].value, TokenValue::Time(1.5, TimeUnit::Picoseconds));
    assert_eq!(tokens[6].kind, TokenKind::OneStep);
    assert_eq!(tokens[7].bit_value(), Some(Logic::Zero));
    assert_eq!(tokens[8].bit_value(), Some(Logic::One));
    assert_eq!(tokens[9].bit_value(), Some(Logic::X));
    assert_eq!(tokens[10].bit_value(), Some(Logic::Z));
    assert_eq!(tokens[11].kind, TokenKind::IntegerBase);
    assert_eq!(tokens[12].kind, TokenKind::IntegerBase);
    assert!(tokens[12].numeric_flags.is_signed);
}

#[test]
fn test_string_literals_and_escapes() {
    let (tokens, diags) = lex_text(r#""hello\n\t\\\"\x41\101" "line1\
line2""#);
    assert!(diags.is_empty(), "unexpected diagnostics: {diags:?}");
    assert_eq!(tokens[0].kind, TokenKind::StringLiteral);
    assert_eq!(tokens[0].value_text(), "hello\n\t\\\"AA");
    assert_eq!(tokens[1].value_text(), "line1line2");
}

#[test]
fn test_sv2023_triple_quoted_strings() {
    let mut diags = Diagnostics::new();
    let mut opts = LexerOptions::default();
    opts.language_version = LanguageVersion::V1800_2023;
    let src = "\"\"\"hello\n\"world\"\n\"\"\"";
    let mut lexer = Lexer::new(BufferID::new(1), src, &mut diags, opts);
    let tok = lexer.lex();
    assert!(diags.is_empty(), "unexpected diags: {diags:?}");
    assert_eq!(tok.kind, TokenKind::StringLiteral);
    assert_eq!(tok.value_text(), "hello\n\"world\"\n");
}

#[test]
fn test_escaped_identifiers_and_system_identifiers() {
    let (tokens, diags) = lex_text(r"\busa+index \module $display $unit $root");
    assert!(diags.is_empty());
    assert_eq!(tokens[0].kind, TokenKind::Identifier);
    assert_eq!(tokens[0].raw_text(), r"\busa+index");
    assert_eq!(tokens[0].value_text(), "busa+index");
    assert_eq!(tokens[1].kind, TokenKind::Identifier);
    assert_eq!(tokens[1].value_text(), "module");
    assert_eq!(tokens[2].kind, TokenKind::SystemIdentifier);
    assert_eq!(tokens[3].kind, TokenKind::UnitSystemName);
    assert_eq!(tokens[4].kind, TokenKind::RootSystemName);
}

#[test]
fn test_keyword_versions() {
    let mut diags = Diagnostics::new();
    let mut lexer = Lexer::new(BufferID::new(1), "logic nettype module", &mut diags, LexerOptions::default());
    assert_eq!(lexer.lex_with_keywords(KeywordVersion::V1364_1995).kind, TokenKind::Identifier);
    assert_eq!(lexer.lex_with_keywords(KeywordVersion::V1800_2005).kind, TokenKind::Identifier);
    assert_eq!(lexer.lex_with_keywords(KeywordVersion::V1364_1995).kind, TokenKind::ModuleKeyword);
}

#[test]
fn test_trivia_and_unterminated_comment() {
    let (tokens, diags) = lex_text("  // hello\n/* block */ foo");
    assert!(diags.is_empty());
    assert_eq!(tokens[0].kind, TokenKind::Identifier);
    let trivia_kinds: Vec<TriviaKind> = tokens[0].trivia().iter().map(|t| t.kind).collect();
    assert_eq!(
        trivia_kinds,
        vec![
            TriviaKind::Whitespace,
            TriviaKind::LineComment,
            TriviaKind::EndOfLine,
            TriviaKind::BlockComment,
            TriviaKind::Whitespace,
        ]
    );

    let (_, err_diags) = lex_text("/* unterminated");
    assert!(err_diags.iter().any(|d| d.code == DiagCode::UnterminatedBlockComment));
}
