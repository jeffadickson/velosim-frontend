using System.Runtime.CompilerServices;

namespace LogForge.StaticLogger;

/// <summary>
/// Zero-allocation interpolated string handler that short-circuits before evaluating
/// any interpolated expressions when the target log level is disabled.
/// </summary>
[InterpolatedStringHandler]
public ref struct LogForgeInterpolatedStringHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool IsEnabled;

    public LogForgeInterpolatedStringHandler(
        int literalLength,
        int formattedCount,
        StaticLogLevel level,
        out bool shouldAppend)
    {
        shouldAppend = Log.IsEnabled(level);
        IsEnabled = shouldAppend;
        _inner = shouldAppend ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendLiteral(string value)
    {
        if (IsEnabled) _inner.AppendLiteral(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendFormatted<T>(T value)
    {
        if (IsEnabled) _inner.AppendFormatted(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendFormatted<T>(T value, string? format)
    {
        if (IsEnabled) _inner.AppendFormatted(value, format);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendFormatted<T>(T value, int alignment)
    {
        if (IsEnabled) _inner.AppendFormatted(value, alignment);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendFormatted<T>(T value, int alignment, string? format)
    {
        if (IsEnabled) _inner.AppendFormatted(value, alignment, format);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendFormatted(ReadOnlySpan<char> value)
    {
        if (IsEnabled) _inner.AppendFormatted(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendFormatted(string? value)
    {
        if (IsEnabled) _inner.AppendFormatted(value);
    }

    internal string ToStringAndClear() => IsEnabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
public ref struct TraceLogHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool IsEnabled;

    public TraceLogHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        shouldAppend = Log.IsEnabled(StaticLogLevel.Trace);
        IsEnabled = shouldAppend;
        _inner = shouldAppend ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) { if (IsEnabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (IsEnabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (IsEnabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(string? value) { if (IsEnabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => IsEnabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
public ref struct DebugLogHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool IsEnabled;

    public DebugLogHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        shouldAppend = Log.IsEnabled(StaticLogLevel.Debug);
        IsEnabled = shouldAppend;
        _inner = shouldAppend ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) { if (IsEnabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (IsEnabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (IsEnabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(string? value) { if (IsEnabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => IsEnabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
public ref struct InfoLogHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool IsEnabled;

    public InfoLogHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        shouldAppend = Log.IsEnabled(StaticLogLevel.Info);
        IsEnabled = shouldAppend;
        _inner = shouldAppend ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) { if (IsEnabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (IsEnabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (IsEnabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(string? value) { if (IsEnabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => IsEnabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
public ref struct WarnLogHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool IsEnabled;

    public WarnLogHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        shouldAppend = Log.IsEnabled(StaticLogLevel.Warn);
        IsEnabled = shouldAppend;
        _inner = shouldAppend ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) { if (IsEnabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (IsEnabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (IsEnabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(string? value) { if (IsEnabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => IsEnabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
public ref struct ErrorLogHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool IsEnabled;

    public ErrorLogHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        shouldAppend = Log.IsEnabled(StaticLogLevel.Error);
        IsEnabled = shouldAppend;
        _inner = shouldAppend ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) { if (IsEnabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (IsEnabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (IsEnabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(string? value) { if (IsEnabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => IsEnabled ? _inner.ToStringAndClear() : string.Empty;
}

[InterpolatedStringHandler]
public ref struct FatalLogHandler
{
    private DefaultInterpolatedStringHandler _inner;
    internal readonly bool IsEnabled;

    public FatalLogHandler(int literalLength, int formattedCount, out bool shouldAppend)
    {
        shouldAppend = Log.IsEnabled(StaticLogLevel.Fatal);
        IsEnabled = shouldAppend;
        _inner = shouldAppend ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }

    public void AppendLiteral(string value) { if (IsEnabled) _inner.AppendLiteral(value); }
    public void AppendFormatted<T>(T value) { if (IsEnabled) _inner.AppendFormatted(value); }
    public void AppendFormatted<T>(T value, string? format) { if (IsEnabled) _inner.AppendFormatted(value, format); }
    public void AppendFormatted(string? value) { if (IsEnabled) _inner.AppendFormatted(value); }
    internal string ToStringAndClear() => IsEnabled ? _inner.ToStringAndClear() : string.Empty;
}
