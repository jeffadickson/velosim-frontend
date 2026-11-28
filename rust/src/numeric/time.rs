//! SystemVerilog time units and timescale values.

use std::fmt;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum TimeUnit {
    Seconds = 0,
    Milliseconds = 1,
    Microseconds = 2,
    Nanoseconds = 3,
    Picoseconds = 4,
    Femtoseconds = 5,
}

impl TimeUnit {
    pub fn from_suffix(s: &str) -> Option<Self> {
        match s {
            "s" => Some(Self::Seconds),
            "ms" => Some(Self::Milliseconds),
            "us" => Some(Self::Microseconds),
            "ns" => Some(Self::Nanoseconds),
            "ps" => Some(Self::Picoseconds),
            "fs" => Some(Self::Femtoseconds),
            _ => None,
        }
    }

    pub const fn as_str(self) -> &'static str {
        match self {
            Self::Seconds => "s",
            Self::Milliseconds => "ms",
            Self::Microseconds => "us",
            Self::Nanoseconds => "ns",
            Self::Picoseconds => "ps",
            Self::Femtoseconds => "fs",
        }
    }
}

impl fmt::Display for TimeUnit {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.as_str())
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum TimeScaleMagnitude {
    One = 1,
    Ten = 10,
    Hundred = 100,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct TimeScaleValue {
    pub unit: TimeUnit,
    pub magnitude: TimeScaleMagnitude,
}

impl TimeScaleValue {
    pub const fn new(unit: TimeUnit, magnitude: TimeScaleMagnitude) -> Self {
        Self { unit, magnitude }
    }

    pub fn from_literal(value: f64, unit: TimeUnit) -> Option<Self> {
        let mag = if (value - 1.0).abs() < f64::EPSILON {
            TimeScaleMagnitude::One
        } else if (value - 10.0).abs() < f64::EPSILON {
            TimeScaleMagnitude::Ten
        } else if (value - 100.0).abs() < f64::EPSILON {
            TimeScaleMagnitude::Hundred
        } else {
            return None;
        };
        Some(Self {
            unit,
            magnitude: mag,
        })
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct TimeScale {
    pub base: TimeScaleValue,
    pub precision: TimeScaleValue,
}

impl Default for TimeScale {
    fn default() -> Self {
        let v = TimeScaleValue::new(TimeUnit::Nanoseconds, TimeScaleMagnitude::One);
        Self {
            base: v,
            precision: v,
        }
    }
}
