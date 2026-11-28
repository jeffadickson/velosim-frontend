//! Source buffer IDs, source locations, and source ranges.

use std::fmt;

/// Represents a source buffer (loaded file, in-memory string, or macro expansion).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Default)]
pub struct BufferID(pub u32);

impl BufferID {
    pub const INVALID: BufferID = BufferID(0);
    pub const PLACEHOLDER: BufferID = BufferID(u32::MAX);

    #[inline]
    pub const fn new(id: u32) -> Self {
        Self(id)
    }

    #[inline]
    pub const fn valid(self) -> bool {
        self.0 != 0
    }

    #[inline]
    pub const fn id(self) -> u32 {
        self.0
    }
}

/// Represents a location in source code (or within a macro expansion).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Default)]
pub struct SourceLocation {
    buffer: BufferID,
    offset: usize,
}

impl SourceLocation {
    pub const NO_LOCATION: SourceLocation = SourceLocation {
        buffer: BufferID::INVALID,
        offset: 0,
    };

    #[inline]
    pub const fn new(buffer: BufferID, offset: usize) -> Self {
        Self { buffer, offset }
    }

    #[inline]
    pub const fn buffer(self) -> BufferID {
        self.buffer
    }

    #[inline]
    pub const fn offset(self) -> usize {
        self.offset
    }

    #[inline]
    pub const fn valid(self) -> bool {
        self.buffer.valid()
    }

    #[inline]
    pub const fn add(self, delta: usize) -> Self {
        Self {
            buffer: self.buffer,
            offset: self.offset + delta,
        }
    }

    #[inline]
    pub const fn sub(self, delta: usize) -> Self {
        Self {
            buffer: self.buffer,
            offset: self.offset.saturating_sub(delta),
        }
    }
}

impl fmt::Display for SourceLocation {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "buf({}):{}", self.buffer.0, self.offset)
    }
}

/// A half-open range `[start, end)` in source code.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub struct SourceRange {
    pub start: SourceLocation,
    pub end: SourceLocation,
}

impl SourceRange {
    pub const NO_LOCATION: SourceRange = SourceRange {
        start: SourceLocation::NO_LOCATION,
        end: SourceLocation::NO_LOCATION,
    };

    #[inline]
    pub const fn new(start: SourceLocation, end: SourceLocation) -> Self {
        Self { start, end }
    }

    #[inline]
    pub const fn start(self) -> SourceLocation {
        self.start
    }

    #[inline]
    pub const fn end(self) -> SourceLocation {
        self.end
    }
}
