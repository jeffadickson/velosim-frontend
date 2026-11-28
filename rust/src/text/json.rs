//! High-throughput zero-dependency JSON writer matching slang::JsonWriter formatting.

static SPACES: &str = "                                                                                                                                ";

#[derive(Debug, Clone)]
pub struct JsonWriter {
    buf: String,
    pretty: bool,
    indent_size: usize,
    indent_level: usize,
    needs_comma: Vec<bool>,
    after_property: bool,
}

impl Default for JsonWriter {
    fn default() -> Self {
        Self::new()
    }
}

impl JsonWriter {
    pub fn new() -> Self {
        Self::with_capacity(4096)
    }

    pub fn with_capacity(cap: usize) -> Self {
        Self {
            buf: String::with_capacity(cap),
            pretty: false,
            indent_size: 2,
            indent_level: 0,
            needs_comma: Vec::with_capacity(64),
            after_property: false,
        }
    }

    pub fn set_pretty_print(&mut self, enabled: bool) {
        self.pretty = enabled;
    }

    pub fn set_indent_size(&mut self, size: usize) {
        self.indent_size = size;
    }

    pub fn as_str(&self) -> &str {
        &self.buf
    }

    pub fn into_string(self) -> String {
        self.buf
    }

    #[inline]
    fn write_indent(&mut self) {
        if self.pretty {
            self.buf.push('\n');
            let mut n = self.indent_level * self.indent_size;
            while n >= SPACES.len() {
                self.buf.push_str(SPACES);
                n -= SPACES.len();
            }
            if n > 0 {
                self.buf.push_str(&SPACES[..n]);
            }
        }
    }

    #[inline]
    fn before_value(&mut self) {
        if self.after_property {
            self.after_property = false;
            return;
        }
        if let Some(comma) = self.needs_comma.last_mut() {
            if *comma {
                self.buf.push(',');
            }
            *comma = true;
            if self.pretty {
                self.write_indent();
            }
        }
    }

    #[inline]
    pub fn start_object(&mut self) {
        self.before_value();
        self.buf.push('{');
        self.indent_level += 1;
        self.needs_comma.push(false);
    }

    #[inline]
    pub fn end_object(&mut self) {
        let had_items = self.needs_comma.pop().unwrap_or(false);
        self.indent_level = self.indent_level.saturating_sub(1);
        if had_items && self.pretty {
            self.write_indent();
        }
        self.buf.push('}');
    }

    #[inline]
    pub fn start_array(&mut self) {
        self.before_value();
        self.buf.push('[');
        self.indent_level += 1;
        self.needs_comma.push(false);
    }

    #[inline]
    pub fn end_array(&mut self) {
        let had_items = self.needs_comma.pop().unwrap_or(false);
        self.indent_level = self.indent_level.saturating_sub(1);
        if had_items && self.pretty {
            self.write_indent();
        }
        self.buf.push(']');
    }

    #[inline]
    pub fn write_property(&mut self, name: &str) {
        if let Some(comma) = self.needs_comma.last_mut() {
            if *comma {
                self.buf.push(',');
            }
            *comma = true;
            if self.pretty {
                self.write_indent();
            }
        }
        self.write_escaped_str(name);
        if self.pretty {
            self.buf.push_str(": ");
        } else {
            self.buf.push(':');
        }
        self.after_property = true;
    }

    /// Fast path for known-safe ASCII property names (no quotes, backslashes, or control chars).
    #[inline]
    pub fn write_property_raw(&mut self, name: &str) {
        if let Some(comma) = self.needs_comma.last_mut() {
            if *comma {
                self.buf.push(',');
            }
            *comma = true;
            if self.pretty {
                self.write_indent();
            }
        }
        self.buf.push('"');
        self.buf.push_str(name);
        if self.pretty {
            self.buf.push_str("\": ");
        } else {
            self.buf.push_str("\":");
        }
        self.after_property = true;
    }

    #[inline]
    pub fn write_str(&mut self, value: &str) {
        self.before_value();
        self.write_escaped_str(value);
    }

    /// Fast path for known-safe ASCII string values (e.g. SyntaxKind/TokenKind/TriviaKind names).
    #[inline]
    pub fn write_str_raw(&mut self, value: &str) {
        self.before_value();
        self.buf.push('"');
        self.buf.push_str(value);
        self.buf.push('"');
    }

    #[inline]
    pub fn write_bool(&mut self, value: bool) {
        self.before_value();
        self.buf.push_str(if value { "true" } else { "false" });
    }

    pub fn write_u64(&mut self, value: u64) {
        self.before_value();
        use std::fmt::Write;
        let _ = write!(self.buf, "{value}");
    }

    pub fn write_i64(&mut self, value: i64) {
        self.before_value();
        use std::fmt::Write;
        let _ = write!(self.buf, "{value}");
    }

    pub fn write_null(&mut self) {
        self.before_value();
        self.buf.push_str("null");
    }

    #[inline]
    fn write_escaped_str(&mut self, s: &str) {
        self.buf.push('"');
        let bytes = s.as_bytes();
        let mut last = 0usize;
        for (i, &b) in bytes.iter().enumerate() {
            if b < 0x20 || b == b'"' || b == b'\\' {
                if i > last {
                    self.buf.push_str(&s[last..i]);
                }
                match b {
                    b'"' => self.buf.push_str("\\\""),
                    b'\\' => self.buf.push_str("\\\\"),
                    0x08 => self.buf.push_str("\\b"),
                    0x0c => self.buf.push_str("\\f"),
                    b'\n' => self.buf.push_str("\\n"),
                    b'\r' => self.buf.push_str("\\r"),
                    b'\t' => self.buf.push_str("\\t"),
                    _ => {
                        const HEX: &[u8; 16] = b"0123456789abcdef";
                        let esc = [
                            b'\\',
                            b'u',
                            b'0',
                            b'0',
                            HEX[(b >> 4) as usize],
                            HEX[(b & 0xf) as usize],
                        ];
                        self.buf.push_str(unsafe { std::str::from_utf8_unchecked(&esc) });
                    }
                }
                last = i + 1;
            }
        }
        if last < s.len() {
            self.buf.push_str(&s[last..]);
        }
        self.buf.push('"');
    }
}
