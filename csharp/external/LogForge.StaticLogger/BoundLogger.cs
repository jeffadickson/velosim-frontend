using System.Runtime.CompilerServices;

namespace LogForge.StaticLogger;

/// <summary>
/// Lightweight pre-bound structured child logger (`Log.Bind(...)`) preserving zero-alloc disabled checks.
/// </summary>
public readonly struct BoundLogger
{
    private readonly LogField[]? _fields;

    internal BoundLogger(LogField[]? fields) => _fields = fields;

    public BoundLogger Bind(params ReadOnlySpan<LogField> extra)
    {
        if (!Log.IsAnyEnabled) return default;
        int curLen = _fields?.Length ?? 0;
        if (extra.Length == 0) return this;
        var merged = new LogField[curLen + extra.Length];
        if (curLen > 0) Array.Copy(_fields!, merged, curLen);
        extra.CopyTo(merged.AsSpan(curLen));
        return new BoundLogger(merged);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Trace(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Trace)) return;
        WriteBound(StaticLogLevel.Trace, message, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Debug(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Debug)) return;
        WriteBound(StaticLogLevel.Debug, message, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Info(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Info)) return;
        WriteBound(StaticLogLevel.Info, message, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Success(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Info)) return;
        WriteBound(StaticLogLevel.Info, message, null, fields, isSuccess: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Warn(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Warn)) return;
        WriteBound(StaticLogLevel.Warn, message, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Error(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Error)) return;
        WriteBound(StaticLogLevel.Error, message, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Error(Exception exception, string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Error)) return;
        WriteBound(StaticLogLevel.Error, message, exception, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Fatal(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Fatal)) return;
        WriteBound(StaticLogLevel.Fatal, message, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Fatal(Exception exception, string message, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Fatal)) return;
        WriteBound(StaticLogLevel.Fatal, message, exception, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Log.StageScope Stage(string stageName, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Info)) return default;
        return new Log.StageScope(stageName, Combine(fields, isSuccess: false));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Metric(string name, double value, string? unit = null, params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Info)) return;
        Log.Metric(name, value, unit, Combine(fields, isSuccess: false));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Quantity(
        string name,
        double siValue,
        string kind,
        string? displayUnit = null,
        double? standardUncertainty = null,
        params ReadOnlySpan<LogField> fields)
    {
        if (!Log.IsEnabled(StaticLogLevel.Info)) return;
        Log.Quantity(name, siValue, kind, displayUnit, standardUncertainty, Combine(fields, isSuccess: false));
    }

    public void Catch(Action action, string? context = null, bool reraise = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            action();
        }
        catch (Exception ex)
        {
            if (Log.IsEnabled(StaticLogLevel.Error))
            {
                WriteBound(StaticLogLevel.Error, context ?? $"Unhandled exception in '{action.Method.Name}': {ex.Message}", ex, default);
            }
            if (reraise) throw;
        }
    }

    public T Catch<T>(Func<T> func, T fallback = default!, string? context = null, bool reraise = false)
    {
        ArgumentNullException.ThrowIfNull(func);
        try
        {
            return func();
        }
        catch (Exception ex)
        {
            if (Log.IsEnabled(StaticLogLevel.Error))
            {
                WriteBound(StaticLogLevel.Error, context ?? $"Unhandled exception in '{func.Method.Name}': {ex.Message}", ex, default);
            }
            if (reraise) throw;
            return fallback;
        }
    }

    private LogField[] Combine(ReadOnlySpan<LogField> fields, bool isSuccess)
    {
        int cur = _fields?.Length ?? 0;
        int extra = isSuccess ? 1 : 0;
        var arr = new LogField[cur + fields.Length + extra];
        if (cur > 0) Array.Copy(_fields!, arr, cur);
        fields.CopyTo(arr.AsSpan(cur));
        if (isSuccess) arr[^1] = ("LogSubLevel", "Success");
        return arr;
    }

    private void WriteBound(StaticLogLevel level, string message, Exception? ex, ReadOnlySpan<LogField> fields, bool isSuccess = false)
    {
        var combined = Combine(fields, isSuccess);
        Log.Write(level, message, ex, null, null, null, null, combined);
    }
}
