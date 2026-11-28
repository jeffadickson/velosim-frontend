//! SystemVerilog vector/numeric literal parser.
//! Ported from upstream slang::parsing::NumberParser.

use crate::diagnostics::{DiagCode, Diagnostics};
use crate::numeric::{Logic, SVInt};
use crate::parsing::lexer_facts::LanguageVersion;
use crate::parsing::token::{LiteralBase, NumericTokenFlags, Token, TokenValue};
use crate::parsing::token_kind::TokenKind;
use crate::text::char_info::*;
use crate::text::SourceLocation;

#[derive(Debug, Clone, Copy)]
enum Digit {
    Val(u8),
    X,
    Z,
}

pub struct NumberParser<'a> {
    diagnostics: &'a mut Diagnostics,
    #[allow(dead_code)]
    language_version: LanguageVersion,
    base: LiteralBase,
    is_signed: bool,
    size_bits: u32,
    has_unknown: bool,
    has_decimal_digits: bool,
    valid: bool,
    digits: Vec<Digit>,
    text: String,
    decimal_value: Option<SVInt>,
    first_location: SourceLocation,
}

impl<'a> NumberParser<'a> {
    pub fn new(diagnostics: &'a mut Diagnostics, language_version: LanguageVersion) -> Self {
        Self {
            diagnostics,
            language_version,
            base: LiteralBase::Decimal,
            is_signed: false,
            size_bits: 0,
            has_unknown: false,
            has_decimal_digits: false,
            valid: true,
            digits: Vec::new(),
            text: String::new(),
            decimal_value: None,
            first_location: SourceLocation::NO_LOCATION,
        }
    }

    pub fn parse_simple_decimal(digits_str: &str) -> SVInt {
        let mut acc = 0u64;
        let mut count = 0usize;
        let mut overflow = false;
        for b in digits_str.bytes() {
            if b == b'_' || !b.is_ascii_digit() {
                continue;
            }
            if count < 19 {
                acc = acc * 10 + (b - b'0') as u64;
                count += 1;
            } else {
                overflow = true;
                break;
            }
        }
        if !overflow {
            if count == 0 {
                return SVInt::from_u64(32, 0, true);
            }
            let used = if acc == 0 { 1 } else { 64 - acc.leading_zeros() };
            return SVInt::from_u64(used.max(32), acc, true);
        }

        // Arbitrary precision decimal parser into u64 words.
        let mut words: Vec<u64> = vec![0];
        for b in digits_str.bytes() {
            if b == b'_' || !is_decimal_digit(b) {
                continue;
            }
            let d = (b - b'0') as u128;
            let mut carry = d;
            for w in &mut words {
                let prod = (*w as u128) * 10 + carry;
                *w = prod as u64;
                carry = prod >> 64;
            }
            if carry != 0 {
                words.push(carry as u64);
            }
        }
        // Compute minimal required bit width (at least 32 bits for unsized integer literal)
        let highest_word = words.iter().rposition(|&w| w != 0).unwrap_or(0);
        let top = words[highest_word];
        let used_bits = if top == 0 {
            1
        } else {
            (highest_word as u32) * 64 + (64 - top.leading_zeros())
        };
        let bw = used_bits.max(32).min(SVInt::MAX_BITS);
        SVInt::from_words(bw, words, None, true)
    }

    pub fn start_vector(&mut self, base_token: &Token, size_token: Option<&Token>) {
        self.has_unknown = false;
        self.has_decimal_digits = false;
        self.valid = true;
        self.digits.clear();
        self.text.clear();
        self.decimal_value = None;
        self.first_location = size_token
            .filter(|t| !t.is_empty())
            .map_or_else(|| base_token.location(), |t| t.location());

        let flags = base_token.numeric_flags;
        self.base = flags.base.unwrap_or(LiteralBase::Decimal);
        self.is_signed = flags.is_signed;

        let base_raw = base_token.raw_text();
        if base_raw.len() == 2 && base_raw.as_bytes()[1].eq_ignore_ascii_case(&b's') {
            self.diagnostics.add(
                DiagCode::ExpectedIntegerBaseAfterSigned,
                base_token.location().add(1),
            );
        }

        self.size_bits = 0;
        if let Some(st) = size_token.filter(|t| !t.is_empty()) {
            if let Some(iv) = st.int_value() {
                match iv.as_u64() {
                    Some(0) => {
                        self.diagnostics
                            .add(DiagCode::LiteralSizeIsZero, st.location());
                    }
                    Some(v) if v <= SVInt::MAX_BITS as u64 => {
                        self.size_bits = v as u32;
                    }
                    _ => {
                        self.size_bits = SVInt::MAX_BITS;
                        self.diagnostics
                            .add(DiagCode::LiteralSizeTooLarge, st.location())
                            .args
                            .push((SVInt::MAX_BITS as u64).into());
                    }
                }
            }
        }
    }

    /// Appends a token's digits to the vector literal.
    /// Returns `Some(split_offset)` if a hex literal ran into `+` or `-` (e.g. `1e+2`).
    pub fn append(&mut self, token: &Token, is_first: bool) -> Option<usize> {
        let chars = token.raw_text();
        self.text.push_str(chars);

        if !self.valid {
            return None;
        }
        self.valid = false;

        let loc = token.location();
        if is_first && chars.starts_with('_') {
            self.diagnostics.add(DiagCode::DigitsLeadingUnderscore, loc);
        }

        match self.base {
            LiteralBase::Binary => {
                for (i, b) in chars.bytes().enumerate() {
                    if is_logic_digit(b) {
                        self.add_logic_char(b);
                    } else if is_binary_digit(b) {
                        self.digits.push(Digit::Val(get_digit_value(b)));
                    } else if b != b'_' {
                        self.diagnostics.add(DiagCode::BadBinaryDigit, loc.add(i));
                        return None;
                    }
                }
            }
            LiteralBase::Octal => {
                for (i, b) in chars.bytes().enumerate() {
                    if is_logic_digit(b) {
                        self.add_logic_char(b);
                    } else if is_octal_digit(b) {
                        self.digits.push(Digit::Val(get_digit_value(b)));
                    } else if b != b'_' {
                        self.diagnostics.add(DiagCode::BadOctalDigit, loc.add(i));
                        return None;
                    }
                }
            }
            LiteralBase::Decimal => {
                if is_first {
                    if chars.len() == 1 && is_logic_digit(chars.as_bytes()[0]) {
                        self.add_logic_char(chars.as_bytes()[0]);
                        self.valid = true;
                        return None;
                    }
                    if token.kind == TokenKind::IntegerLiteral {
                        self.decimal_value = token.int_value().cloned();
                        self.has_decimal_digits = true;
                        self.valid = true;
                        return None;
                    }
                }
                for (i, b) in chars.bytes().enumerate() {
                    if is_logic_digit(b) || is_decimal_digit(b) {
                        if self.has_unknown || (self.has_decimal_digits && is_logic_digit(b)) {
                            self.diagnostics
                                .add(DiagCode::DecimalDigitMultipleUnknown, loc.add(i));
                            return None;
                        }
                        if is_logic_digit(b) {
                            self.add_logic_char(b);
                        } else {
                            self.has_decimal_digits = true;
                        }
                    } else if b != b'_' {
                        self.diagnostics.add(DiagCode::BadDecimalDigit, loc.add(i));
                        return None;
                    }
                }
            }
            LiteralBase::Hex => {
                for (i, b) in chars.bytes().enumerate() {
                    if is_logic_digit(b) {
                        self.add_logic_char(b);
                    } else if is_hex_digit(b) {
                        self.digits.push(Digit::Val(get_hex_digit_value(b)));
                    } else if b == b'+' || b == b'-' {
                        let trim = chars.len() - i;
                        let new_len = self.text.len().saturating_sub(trim);
                        self.text.truncate(new_len);
                        self.valid = true;
                        return Some(i);
                    } else if b != b'_' {
                        self.diagnostics.add(DiagCode::BadHexDigit, loc.add(i));
                        return None;
                    }
                }
            }
        }

        self.valid = true;
        None
    }

    fn add_logic_char(&mut self, b: u8) {
        self.has_unknown = true;
        match b {
            b'z' | b'Z' | b'?' => self.digits.push(Digit::Z),
            _ => self.digits.push(Digit::X),
        }
    }

    pub fn finish_value(&mut self, first_token: &Token, single_token: bool) -> Token {
        let raw_text = if single_token {
            first_token.raw_text().to_string()
        } else {
            self.text.clone()
        };

        let sv_int = self.build_sv_int();
        Token::new(
            TokenKind::IntegerLiteral,
            raw_text,
            first_token.location(),
            first_token.trivia().to_vec(),
        )
        .with_value(TokenValue::Int(sv_int))
        .with_numeric_flags(NumericTokenFlags {
            base: Some(self.base),
            is_signed: self.is_signed,
            unit: None,
            out_of_range: false,
        })
    }

    fn build_sv_int(&self) -> SVInt {
        let bw = if self.size_bits > 0 { self.size_bits } else { 32 };
        if !self.valid {
            return SVInt::from_u64(bw, 0, self.is_signed);
        }

        if self.base == LiteralBase::Decimal {
            if self.has_unknown {
                let fill = match self.digits.first() {
                    Some(Digit::Z) => Logic::Z,
                    _ => Logic::X,
                };
                return SVInt::from_logic(bw, fill, self.is_signed);
            }
            if let Some(dv) = &self.decimal_value {
                if self.size_bits == 0 {
                    return SVInt::from_u64(
                        dv.bit_width().max(32),
                        dv.as_u64().unwrap_or(0),
                        self.is_signed,
                    );
                }
                let mut out = SVInt::from_u64(bw, 0, self.is_signed);
                for bit in 0..bw.min(dv.bit_width()) {
                    out.set_bit(bit, dv.get_bit(bit));
                }
                return out;
            }
            return Self::parse_simple_decimal(&self.text);
        }

        let bits_per_digit: u32 = match self.base {
            LiteralBase::Binary => 1,
            LiteralBase::Octal => 3,
            LiteralBase::Hex => 4,
            LiteralBase::Decimal => unreachable!(),
        };

        let mut out = SVInt::from_u64(bw, 0, self.is_signed);
        let mut bit_idx = 0u32;
        for &d in self.digits.iter().rev() {
            match d {
                Digit::Val(v) => {
                    for b in 0..bits_per_digit {
                        if bit_idx < bw {
                            let l = if ((v >> b) & 1) != 0 {
                                Logic::One
                            } else {
                                Logic::Zero
                            };
                            out.set_bit(bit_idx, l);
                        }
                        bit_idx += 1;
                    }
                }
                Digit::X => {
                    for _ in 0..bits_per_digit {
                        if bit_idx < bw {
                            out.set_bit(bit_idx, Logic::X);
                        }
                        bit_idx += 1;
                    }
                }
                Digit::Z => {
                    for _ in 0..bits_per_digit {
                        if bit_idx < bw {
                            out.set_bit(bit_idx, Logic::Z);
                        }
                        bit_idx += 1;
                    }
                }
            }
        }

        // IEEE 1800: if MSB digit was X or Z, extend it across remaining higher bits
        if bit_idx < bw {
            let ext = match self.digits.first() {
                Some(Digit::X) => Some(Logic::X),
                Some(Digit::Z) => Some(Logic::Z),
                _ => None,
            };
            if let Some(l) = ext {
                for b in bit_idx..bw {
                    out.set_bit(b, l);
                }
            }
        }

        out
    }
}
