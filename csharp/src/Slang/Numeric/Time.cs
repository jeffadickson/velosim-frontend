namespace Slang.Numeric;

public enum TimeUnit : byte
{
    Seconds = 0,
    Milliseconds = 1,
    Microseconds = 2,
    Nanoseconds = 3,
    Picoseconds = 4,
    Femtoseconds = 5,
}

public static class TimeUnitExtensions
{
    extension(TimeUnit unit)
    {
        public string AsString() => unit switch
        {
            TimeUnit.Seconds => "s",
            TimeUnit.Milliseconds => "ms",
            TimeUnit.Microseconds => "us",
            TimeUnit.Nanoseconds => "ns",
            TimeUnit.Picoseconds => "ps",
            TimeUnit.Femtoseconds => "fs",
            _ => "ns",
        };

        public static TimeUnit? FromSuffix(ReadOnlySpan<char> suffix) => suffix switch
        {
            "s" => TimeUnit.Seconds,
            "ms" => TimeUnit.Milliseconds,
            "us" => TimeUnit.Microseconds,
            "ns" => TimeUnit.Nanoseconds,
            "ps" => TimeUnit.Picoseconds,
            "fs" => TimeUnit.Femtoseconds,
            _ => null,
        };
    }
}

public enum TimeScaleMagnitude : byte
{
    One = 1,
    Ten = 10,
    Hundred = 100,
}

public readonly record struct TimeScaleValue(TimeUnit Unit, TimeScaleMagnitude Magnitude)
{
    public static TimeScaleValue? FromLiteral(double value, TimeUnit unit)
    {
        if (Math.Abs(value - 1.0) < 1e-12) return new(unit, TimeScaleMagnitude.One);
        if (Math.Abs(value - 10.0) < 1e-12) return new(unit, TimeScaleMagnitude.Ten);
        if (Math.Abs(value - 100.0) < 1e-12) return new(unit, TimeScaleMagnitude.Hundred);
        return null;
    }
}

public readonly record struct TimeScale(TimeScaleValue Base, TimeScaleValue Precision)
{
    public static readonly TimeScale Default =
        new(new(TimeUnit.Nanoseconds, TimeScaleMagnitude.One), new(TimeUnit.Nanoseconds, TimeScaleMagnitude.One));
}
