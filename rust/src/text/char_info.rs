//! Character classification utilities for SystemVerilog lexing and text processing.

#[inline]
pub const fn is_ascii(c: u8) -> bool {
    c < 0x80
}

#[inline]
pub const fn is_printable(c: u8) -> bool {
    c >= 0x20 && c <= 0x7e
}

#[inline]
pub const fn is_alpha(c: u8) -> bool {
    c.is_ascii_alphabetic()
}

#[inline]
pub const fn is_decimal_digit(c: u8) -> bool {
    c.is_ascii_digit()
}

#[inline]
pub const fn is_octal_digit(c: u8) -> bool {
    c >= b'0' && c <= b'7'
}

#[inline]
pub const fn is_hex_digit(c: u8) -> bool {
    c.is_ascii_hexdigit()
}

#[inline]
pub const fn is_binary_digit(c: u8) -> bool {
    c == b'0' || c == b'1'
}

#[inline]
pub const fn is_logic_digit(c: u8) -> bool {
    matches!(c, b'x' | b'X' | b'z' | b'Z' | b'?')
}

#[inline]
pub const fn is_alphanumeric(c: u8) -> bool {
    c.is_ascii_alphanumeric()
}

#[inline]
pub const fn is_horizontal_whitespace(c: u8) -> bool {
    matches!(c, b' ' | b'\t' | 0x0b | 0x0c)
}

#[inline]
pub const fn is_newline(c: u8) -> bool {
    c == b'\n' || c == b'\r'
}

#[inline]
pub const fn is_whitespace(c: u8) -> bool {
    is_horizontal_whitespace(c) || is_newline(c)
}

#[inline]
pub const fn is_identifier_start(c: u8) -> bool {
    is_alpha(c) || c == b'_'
}

#[inline]
pub const fn is_identifier_char(c: u8) -> bool {
    is_alphanumeric(c) || c == b'_' || c == b'$'
}

#[inline]
pub const fn is_valid_escaped_id_char(c: u8) -> bool {
    c >= 0x21 && c <= 0x7e
}

#[inline]
pub const fn get_digit_value(c: u8) -> u8 {
    c.wrapping_sub(b'0')
}

#[inline]
pub const fn get_hex_digit_value(c: u8) -> u8 {
    match c {
        b'0'..=b'9' => c - b'0',
        b'a'..=b'f' => c - b'a' + 10,
        b'A'..=b'F' => c - b'A' + 10,
        _ => 0,
    }
}

#[inline]
pub const fn is_utf8_lead(c: u8) -> bool {
    (c & 0xC0) != 0x80
}
