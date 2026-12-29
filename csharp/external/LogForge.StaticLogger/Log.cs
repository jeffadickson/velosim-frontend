using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LogForge.StaticLogger.Internal;

namespace LogForge.StaticLogger;

/// <summary>
/// Zero-dependency static-only structured logger for C# / .NET 11.
/// Features a lock-free volatile fast path (~1ns / 0 allocations when disabled or no sinks attached),
/// [InterpolatedStringHandler] short-circuiting, ReadOnlySpan params, struct Scopes/Stages,
/// compile-time [Conditional] methods, Utf8FastJsonWriter, remote level control, and SharpUnits support.
/// </summary>
public static class Log
{
    internal static readonly JsonSerializerOptions SharedJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly JsonSerializerOptions JsonOptions = SharedJsonOptions;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, object?> GlobalProps = new(StringComparer.OrdinalIgnoreCase);
    private static PropertySnapshot? _globalSnapshot;
    private static SinkEntry[] _sinks = []; // Replaced as a whole, never changed
    private static readonly List<Func<StaticLogRecord, StaticLogRecord>> Patchers = new();
    private static readonly HashSet<string> DisabledPrefixes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, StaticLogLevel> EnvRules = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, long> EveryCounters = new(StringComparer.Ordinal);
    private static readonly Dictionary<(StaticLogLevel Level, string Logger, string Message), (long Sec, long Count)> SampleBuckets = new();
    private static readonly AsyncLocal<ImmutableStack<IReadOnlyDictionary<string, object?>>> ScopeStack = new();

    private static LogConfig _config = new();
    private static BackgroundDispatcher? _dispatcher;
    private static StaticLogLevel? _envDefaultLevel;
    private static int _nextSinkId = 1;
    private static int _btCapacity;
    private static StaticLogLevel _btMaxLevel = StaticLogLevel.Debug;
    private static bool _btAutoDump = true;
    private static readonly Queue<StaticLogRecord> BacktraceBuffer = new();
    private static volatile int _effectiveMinLevel = (int)StaticLogLevel.Off;
    private static CancellationTokenSource? _remoteControlCts;
    private static Task? _remoteControlTask;
    private static int _processExitHookInstalled;

    public static void InstallProcessExitFlush()
    {
        if (Interlocked.Exchange(ref _processExitHookInstalled, 1) != 0)
            return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                if (_btCapacity > 0 && _btAutoDump)
                    DumpBacktrace();
                Shutdown();
            }
            catch { }
        };
    }

    public static bool Enabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _config.Enabled;
        set => SetEnabled(value);
    }

    public static bool IsAnyEnabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _effectiveMinLevel < (int)StaticLogLevel.Off;
    }

    public static long DroppedCount => _dispatcher?.DroppedCount ?? 0;

    public static (int? ThreadId, ThreadPriority? Priority) GetWriterThreadInfo()
    {
        BackgroundDispatcher? d;
        lock (Gate) { d = _dispatcher; }
        return d is null ? (null, null) : (d.WorkerManagedThreadId, d.WorkerThreadPriority);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsEnabled(StaticLogLevel level) =>
        (int)level >= _effectiveMinLevel;

    private static void RecomputeEffectiveMinLevelLocked()
    {
        if (!_config.Enabled || (_sinks.Length == 0 && !(_dispatcher is not null && HasOutputs(_config)) && _btCapacity <= 0))
        {
            _effectiveMinLevel = (int)StaticLogLevel.Off;
        }
        else if (_btCapacity > 0)
        {
            _effectiveMinLevel = (int)StaticLogLevel.Trace;
        }
        else
        {
            int minOrd = (int)(_envDefaultLevel ?? _config.MinimumLevel);
            foreach (var v in EnvRules.Values) minOrd = Math.Min(minOrd, (int)v);
            _effectiveMinLevel = minOrd;
        }
    }

    private static void ParseFilterSpecLocked(string? spec)
    {
        _envDefaultLevel = null;
        EnvRules.Clear();
        var raw = spec ?? Environment.GetEnvironmentVariable("LOGFORGE_FILTER");
        if (string.IsNullOrWhiteSpace(raw)) return;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0 && eq < part.Length - 1)
            {
                var key = part[..eq].Trim();
                var val = part[(eq + 1)..].Trim();
                EnvRules[key] = ParseLevelString(val, StaticLogLevel.Info);
            }
            else
            {
                _envDefaultLevel = ParseLevelString(part, StaticLogLevel.Info);
            }
        }
    }

    private static StaticLogLevel ParseLevelString(string s, StaticLogLevel fallback) =>
        s.Trim().ToLowerInvariant() switch
        {
            "trc" or "trace" => StaticLogLevel.Trace,
            "dbg" or "debug" => StaticLogLevel.Debug,
            "inf" or "info" or "success" => StaticLogLevel.Info,
            "wrn" or "warn" or "warning" => StaticLogLevel.Warn,
            "err" or "error" => StaticLogLevel.Error,
            "ftl" or "fatal" or "crit" or "critical" => StaticLogLevel.Fatal,
            "off" or "none" => StaticLogLevel.Off,
            _ => fallback
        };

    // `net*` takes every name that starts like that, `*net*` every name with it.
    private static bool IsInModule(string loggerName, string module)
    {
        if (module.EndsWith('*'))
        {
            var start = module.AsSpan(0, module.Length - 1);
            return start.StartsWith("*")
                ? loggerName.AsSpan().Contains(start[1..], StringComparison.OrdinalIgnoreCase)
                : loggerName.AsSpan().StartsWith(start, StringComparison.OrdinalIgnoreCase);
        }
        return loggerName.StartsWith(module, StringComparison.OrdinalIgnoreCase)
            && (loggerName.Length == module.Length || loggerName[module.Length] is '.' or ':' or '/');
    }

    private static StaticLogLevel ResolveLoggerMinLevelLocked(string loggerName)
    {
        foreach (var pref in DisabledPrefixes)
        {
            if (pref.Length == 0 || IsInModule(loggerName, pref))
                return StaticLogLevel.Off;
        }

        int bestLen = -1;
        StaticLogLevel? best = null;
        foreach (var kv in EnvRules)
        {
            if (IsInModule(loggerName, kv.Key) && kv.Key.Length > bestLen)
            {
                bestLen = kv.Key.Length;
                best = kv.Value;
            }
        }
        if (best.HasValue) return best.Value;
        return _envDefaultLevel ?? _config.MinimumLevel;
    }

    public static void Configure(Action<LogConfig> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var next = new LogConfig();
        configure(next);
        ReplaceDispatcher(() =>
        {
            _config = next;
            ParseFilterSpecLocked(next.FilterSpec);
            if (next.Enabled && next.FlushOnProcessExit)
                InstallProcessExitFlush();
        });
    }

    public static void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            ReplaceDispatcher(() => _config.Enabled = false);
            return;
        }
        lock (Gate)
        {
            _config.Enabled = true;
            StartDispatcherIfNeededLocked();
            RecomputeEffectiveMinLevelLocked();
        }
    }

    // Waits for the old writer without the lock, because a sink that logs needs it.
    private static void ReplaceDispatcher(Action change)
    {
        BackgroundDispatcher? old;
        lock (Gate)
        {
            old = _dispatcher;
            _dispatcher = null;
        }
        old?.Dispose();
        lock (Gate)
        {
            old = _dispatcher; // Another call may have started one meanwhile
            _dispatcher = null;
            change();
            StartDispatcherIfNeededLocked();
            RecomputeEffectiveMinLevelLocked();
        }
        old?.Dispose();
    }

    private static void StartDispatcherIfNeededLocked()
    {
        if (_dispatcher is null && _config.Enabled && (HasOutputs(_config) || _sinks.Any(s => s.Thread == LogSinkThread.Writer)))
            _dispatcher = new BackgroundDispatcher(_config);
    }

    public static void SetMinimumLevel(StaticLogLevel level)
    {
        lock (Gate)
        {
            _config.MinimumLevel = level;
            RecomputeEffectiveMinLevelLocked();
        }
    }

    public static void SetFilterSpec(string? filterSpec)
    {
        lock (Gate)
        {
            _config.FilterSpec = filterSpec;
            ParseFilterSpecLocked(filterSpec);
            RecomputeEffectiveMinLevelLocked();
        }
    }

    public static void Disable(string modulePrefix)
    {
        if (string.IsNullOrWhiteSpace(modulePrefix)) return;
        lock (Gate) { DisabledPrefixes.Add(modulePrefix.Trim()); }
    }

    public static void Enable(string modulePrefix)
    {
        if (string.IsNullOrWhiteSpace(modulePrefix)) return;
        var p = modulePrefix.Trim();
        lock (Gate)
        {
            DisabledPrefixes.Remove(p);
            EnvRules.Remove(p);
        }
    }

    /// <summary>The sink gets every record on LogForge's thread, shortly after the call. <see cref="Flush"/> waits for it.</summary>
    public static void AddSink(Action<StaticLogRecord> sink) => AddSink(sink, LogSinkThread.Writer);

    public static void AddSink(Action<StaticLogRecord> sink, LogSinkThread thread)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (Gate)
        {
            if (!_sinks.Any(s => s.Callback == sink))
                AddSinkLocked(new SinkEntry(_nextSinkId++, sink, StaticLogLevel.Trace, null, thread));
        }
    }

    public static int AddFilteredSink(
        Action<StaticLogRecord> sink,
        StaticLogLevel minLevel = StaticLogLevel.Trace,
        Func<StaticLogRecord, bool>? filter = null,
        LogSinkThread thread = LogSinkThread.Writer)
    {
        ArgumentNullException.ThrowIfNull(sink);
        lock (Gate)
        {
            int id = _nextSinkId++;
            AddSinkLocked(new SinkEntry(id, sink, minLevel, filter, thread));
            return id;
        }
    }

    private static void AddSinkLocked(SinkEntry sink)
    {
        _sinks = [.. _sinks, sink];
        StartDispatcherIfNeededLocked();
        RecomputeEffectiveMinLevelLocked();
    }

    /// <summary>
    /// First gives the sink what was logged for it before, for up to 5 seconds. No call begins once this returns.
    /// Don't hold a lock that the sink takes.
    /// </summary>
    public static void RemoveSink(Action<StaticLogRecord> sink) => RemoveSinks(s => s.Callback == sink);

    /// <inheritdoc cref="RemoveSink(Action{StaticLogRecord})"/>
    public static bool RemoveSink(int sinkId) => RemoveSinks(s => s.Id == sinkId);

    private static bool RemoveSinks(Predicate<SinkEntry> matches)
    {
        SinkEntry[] removed;
        BackgroundDispatcher? dispatcher;
        lock (Gate)
        {
            removed = Array.FindAll(_sinks, matches);
            if (removed.Length == 0) return false;
            _sinks = Array.FindAll(_sinks, s => !matches(s));
            RecomputeEffectiveMinLevelLocked();
            dispatcher = _dispatcher;
        }
        dispatcher?.Flush(TimeSpan.FromSeconds(5));
        foreach (var sink in removed) sink.Remove();
        return true;
    }

    public static void ClearSinks()
    {
        RemoveSinks(_ => true);
        lock (Gate)
        {
            Patchers.Clear();
            DisabledPrefixes.Clear();
            EnvRules.Clear();
            _envDefaultLevel = null;
            EveryCounters.Clear();
            SampleBuckets.Clear();
            _btCapacity = 0;
            BacktraceBuffer.Clear();
            RecomputeEffectiveMinLevelLocked();
        }
    }

    public static void AddPatcher(Func<StaticLogRecord, StaticLogRecord> patcher)
    {
        ArgumentNullException.ThrowIfNull(patcher);
        lock (Gate) { Patchers.Add(patcher); }
    }

    public static void ClearPatchers()
    {
        lock (Gate) { Patchers.Clear(); }
    }

    public static void EnableBacktrace(
        int capacity = 64,
        StaticLogLevel maxLevel = StaticLogLevel.Debug,
        bool autoDumpOnError = true)
    {
        lock (Gate)
        {
            _btCapacity = Math.Max(1, capacity);
            _btMaxLevel = maxLevel;
            _btAutoDump = autoDumpOnError;
            BacktraceBuffer.Clear();
            RecomputeEffectiveMinLevelLocked();
        }
    }

    public static void DisableBacktrace()
    {
        lock (Gate)
        {
            _btCapacity = 0;
            BacktraceBuffer.Clear();
            RecomputeEffectiveMinLevelLocked();
        }
    }

    public static int DumpBacktrace()
    {
        StaticLogRecord[] dumped;
        SinkEntry[] sinks;
        BackgroundDispatcher? dispatcher;
        lock (Gate)
        {
            dumped = BacktraceBuffer.ToArray();
            BacktraceBuffer.Clear();
            sinks = _sinks;
            dispatcher = _dispatcher;
        }
        foreach (var rec in dumped)
        {
            var props = new Dictionary<string, object?>(rec.Properties, StringComparer.OrdinalIgnoreCase)
            {
                ["Backtrace"] = true
            };
            Deliver(rec with { Properties = new ReadOnlyDictionary<string, object?>(props) }, sinks, dispatcher);
        }
        return dumped.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BoundLogger Bind(params ReadOnlySpan<LogField> fields)
    {
        if (!IsAnyEnabled || fields.Length == 0) return default;
        return new BoundLogger(fields.ToArray());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BoundLogger WithCaller(
        [CallerFilePath] string file = "",
        [CallerMemberName] string member = "",
        [CallerLineNumber] int line = 0)
    {
        if (!IsAnyEnabled) return default;
        return new BoundLogger([
            ("CallerFile", Path.GetFileName(file)),
            ("CallerFunc", member),
            ("CallerLine", line)
        ]);
    }

    public static void SetGlobalProperty(string key, object? value)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        lock (Gate)
        {
            if (value is null)
                GlobalProps.Remove(key);
            else
                GlobalProps[key] = value;
            _globalSnapshot = null;
        }
    }

    public static void SetRunId(string? runId)
    {
        lock (Gate)
        {
            _config.RunId = runId;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ScopeGuard Scope(params ReadOnlySpan<LogField> fields)
    {
        if (!IsAnyEnabled) return default;
        return PushScopeSlow(fields);
    }

    private static ScopeGuard PushScopeSlow(ReadOnlySpan<LogField> fields)
    {
        var dict = new Dictionary<string, object?>(fields.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var field in fields)
        {
            if (!string.IsNullOrWhiteSpace(field.Key))
                dict[field.Key] = field.ToBoxedValue();
        }

        var prior = ScopeStack.Value ?? ImmutableStack<IReadOnlyDictionary<string, object?>>.Empty;
        ScopeStack.Value = prior.Push(dict);
        return new ScopeGuard(prior);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static StageScope Stage(string stageName, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return default;
        return new StageScope(stageName, fields.ToArray());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ScopeGuard Correlation(string? traceId = null, string? spanId = null)
    {
        if (!IsAnyEnabled) return default;
        string tId = string.IsNullOrWhiteSpace(traceId) ? Guid.NewGuid().ToString("N")[..16] : traceId;
        string sId = string.IsNullOrWhiteSpace(spanId) ? Guid.NewGuid().ToString("N")[..16] : spanId;
        return PushScopeSlow([("TraceId", tId), ("SpanId", sId)]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Metric(string name, double value, string? unit = null, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return;
        MetricSlow(name, value, unit, fields);
    }

    private static void MetricSlow(string name, double value, string? unit, ReadOnlySpan<LogField> fields)
    {
        var list = new List<LogField>(fields.Length + 3)
        {
            ("MetricName", name),
            ("MetricValue", value)
        };
        if (!string.IsNullOrWhiteSpace(unit))
            list.Add(("MetricUnit", unit));
        foreach (var f in fields) list.Add(f);

        var msg = string.IsNullOrWhiteSpace(unit)
            ? $"Metric {name}={value:G}"
            : $"Metric {name}={value:G} {unit}";
        Write(StaticLogLevel.Info, msg, null, null, null, null, null, list.ToArray());
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Quantity(
        string name,
        double siValue,
        string kind,
        string? displayUnit = null,
        double? standardUncertainty = null,
        params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return;
        QuantitySlow(name, siValue, kind, displayUnit, standardUncertainty, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Measurement(
        string name,
        double siValue,
        double standardUncertainty,
        string kind,
        string? displayUnit = null,
        params ReadOnlySpan<LogField> fields) =>
        Quantity(name, siValue, kind, displayUnit, standardUncertainty, fields);

    private static void QuantitySlow(
        string name,
        double siValue,
        string kind,
        string? displayUnit,
        double? standardUncertainty,
        ReadOnlySpan<LogField> fields)
    {
        var envelope = new StaticQuantity
        {
            Version = 1,
            Kind = kind,
            SiValue = siValue,
            DisplayUnit = displayUnit,
            StandardUncertainty = standardUncertainty
        };

        var extra = new LogField[fields.Length + 1];
        extra[0] = (name, (object?)envelope);
        for (int i = 0; i < fields.Length; i++)
            extra[i + 1] = fields[i];

        var unitSuffix = string.IsNullOrWhiteSpace(displayUnit) ? "SI" : displayUnit;
        var unc = standardUncertainty.HasValue ? $" +/- {standardUncertainty.Value:G}" : string.Empty;
        var msg = $"Quantity {name}={siValue:G} {unitSuffix}{unc} ({kind})";
        Write(StaticLogLevel.Info, msg, null, null, null, null, null, extra);
    }

    // --- Fast-path level methods (ReadOnlySpan<LogField> params = 0 alloc when disabled) ---

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Trace(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Trace)) return;
        Write(StaticLogLevel.Trace, message, null, null, null, null, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Debug(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Debug)) return;
        Write(StaticLogLevel.Debug, message, null, null, null, null, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Info(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return;
        Write(StaticLogLevel.Info, message, null, null, null, null, null, fields);
    }

    public static void InfoTemplate(string template, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return;
        LogTemplate(StaticLogLevel.Info, template, null, fields);
    }

    public static void WarnTemplate(string template, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Warn)) return;
        LogTemplate(StaticLogLevel.Warn, template, null, fields);
    }

    public static void ErrorTemplate(string template, Exception? exception = null, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Error)) return;
        LogTemplate(StaticLogLevel.Error, template, exception, fields);
    }

    private static void LogTemplate(StaticLogLevel level, string template, Exception? exception, ReadOnlySpan<LogField> fields)
    {
        Write(level, template, exception, null, null, null, null, fields, isTemplate: true);
    }

    private static string RenderTemplate(string template, ReadOnlySpan<LogField> fields)
    {
        var sb = new StringBuilder(template.Length + 32);
        int i = 0;
        while (i < template.Length)
        {
            if (template[i] == '{')
            {
                int close = template.IndexOf('}', i + 1);
                if (close > i + 1)
                {
                    var key = template[(i + 1)..close].TrimStart('@', '$').Split([':', ','])[0].Trim();
                    object? found = null;
                    bool hasVal = false;
                    foreach (var f in fields)
                    {
                        if (string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase))
                        {
                            found = f.ToBoxedValue();
                            hasVal = true;
                            break;
                        }
                    }
                    sb.Append(hasVal ? Convert.ToString(found, CultureInfo.InvariantCulture) : template.AsSpan(i, close - i + 1));
                    i = close + 1;
                    continue;
                }
            }
            sb.Append(template[i]);
            i++;
        }
        return sb.ToString();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Success(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return;
        var extra = new LogField[fields.Length + 1];
        fields.CopyTo(extra);
        extra[^1] = ("LogSubLevel", "Success");
        Write(StaticLogLevel.Info, message, null, null, null, null, null, extra);
    }

    public static void Catch(Action action, string? context = null, bool reraise = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        try { action(); }
        catch (Exception ex)
        {
            if (IsEnabled(StaticLogLevel.Error))
                Write(StaticLogLevel.Error, context ?? $"Unhandled exception in '{action.Method.Name}': {ex.Message}", ex, null, null, null, null, default);
            if (reraise) throw;
        }
    }

    public static T Catch<T>(Func<T> func, T fallback = default!, string? context = null, bool reraise = false)
    {
        ArgumentNullException.ThrowIfNull(func);
        try { return func(); }
        catch (Exception ex)
        {
            if (IsEnabled(StaticLogLevel.Error))
                Write(StaticLogLevel.Error, context ?? $"Unhandled exception in '{func.Method.Name}': {ex.Message}", ex, null, null, null, null, default);
            if (reraise) throw;
            return fallback;
        }
    }

    public static async Task CatchAsync(Func<Task> func, string? context = null, bool reraise = false)
    {
        ArgumentNullException.ThrowIfNull(func);
        try { await func().ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (IsEnabled(StaticLogLevel.Error))
                Write(StaticLogLevel.Error, context ?? $"Unhandled exception in '{func.Method.Name}': {ex.Message}", ex, null, null, null, null, default);
            if (reraise) throw;
        }
    }

    public static async Task<T> CatchAsync<T>(Func<Task<T>> func, T fallback = default!, string? context = null, bool reraise = false)
    {
        ArgumentNullException.ThrowIfNull(func);
        try { return await func().ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (IsEnabled(StaticLogLevel.Error))
                Write(StaticLogLevel.Error, context ?? $"Unhandled exception in '{func.Method.Name}': {ex.Message}", ex, null, null, null, null, default);
            if (reraise) throw;
            return fallback;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EveryN(string key, int n, StaticLogLevel level, string message, params ReadOnlySpan<LogField> fields)
    {
        if (n <= 0 || !IsEnabled(level)) return;
        long count;
        lock (Gate)
        {
            EveryCounters.TryGetValue(key, out count);
            count++;
            EveryCounters[key] = count;
        }
        if ((count - 1) % n == 0)
            Write(level, message, null, null, null, null, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void FirstN(string key, int n, StaticLogLevel level, string message, params ReadOnlySpan<LogField> fields)
    {
        if (n <= 0 || !IsEnabled(level)) return;
        long count;
        lock (Gate)
        {
            EveryCounters.TryGetValue(key, out count);
            count++;
            EveryCounters[key] = count;
        }
        if (count <= n)
            Write(level, message, null, null, null, null, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Warn(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Warn)) return;
        Write(StaticLogLevel.Warn, message, null, null, null, null, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Error(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Error)) return;
        Write(StaticLogLevel.Error, message, null, null, null, null, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Error(Exception exception, string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Error)) return;
        Write(StaticLogLevel.Error, message, exception, null, null, null, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Fatal(string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Fatal)) return;
        Write(StaticLogLevel.Fatal, message, null, null, null, null, null, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Fatal(Exception exception, string message, params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Fatal)) return;
        Write(StaticLogLevel.Fatal, message, exception, null, null, null, null, fields);
    }

    // --- Zero-alloc [InterpolatedStringHandler] overloads ---

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Trace(ref TraceLogHandler message, params ReadOnlySpan<LogField> fields)
    {
        if (!message.IsEnabled) return;
        Write(StaticLogLevel.Trace, message.ToStringAndClear(), null, null, null, null, null, fields);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Debug(ref DebugLogHandler message, params ReadOnlySpan<LogField> fields)
    {
        if (!message.IsEnabled) return;
        Write(StaticLogLevel.Debug, message.ToStringAndClear(), null, null, null, null, null, fields);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Info(ref InfoLogHandler message, params ReadOnlySpan<LogField> fields)
    {
        if (!message.IsEnabled) return;
        Write(StaticLogLevel.Info, message.ToStringAndClear(), null, null, null, null, null, fields);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Warn(ref WarnLogHandler message, params ReadOnlySpan<LogField> fields)
    {
        if (!message.IsEnabled) return;
        Write(StaticLogLevel.Warn, message.ToStringAndClear(), null, null, null, null, null, fields);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Error(ref ErrorLogHandler message, params ReadOnlySpan<LogField> fields)
    {
        if (!message.IsEnabled) return;
        Write(StaticLogLevel.Error, message.ToStringAndClear(), null, null, null, null, null, fields);
    }

    [OverloadResolutionPriority(1)]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Fatal(ref FatalLogHandler message, params ReadOnlySpan<LogField> fields)
    {
        if (!message.IsEnabled) return;
        Write(StaticLogLevel.Fatal, message.ToStringAndClear(), null, null, null, null, null, fields);
    }

    // --- Tier 1 Compile-time stripped methods (0 instructions when symbol undefined) ---

    [Conditional("LOGFORGE_ENABLED")]
    public static void ConditionalTrace(string message, params LogField[] fields) =>
        Trace(message, fields.AsSpan());

    [Conditional("LOGFORGE_ENABLED")]
    public static void ConditionalDebug(string message, params LogField[] fields) =>
        Debug(message, fields.AsSpan());

    [Conditional("LOGFORGE_ENABLED")]
    public static void ConditionalInfo(string message, params LogField[] fields) =>
        Info(message, fields.AsSpan());

    [Conditional("DEBUG")]
    public static void DebugOnly(string message, params LogField[] fields) =>
        Debug(message, fields.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void LogEvent(
        StaticLogLevel level,
        string message,
        Exception? exception = null,
        string? logger = null,
        string? stage = null,
        double? elapsedMs = null,
        IReadOnlyList<StaticLogArtifact>? artifacts = null,
        params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(level)) return;
        Write(level, message, exception, logger, stage, elapsedMs, artifacts, fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Screenshot(
        string message,
        string imagePath,
        string? label = null,
        params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return;
        var artifact = new StaticLogArtifact("screenshot", imagePath, label ?? "Screenshot", InferMime(imagePath, "image/png"));
        Write(StaticLogLevel.Info, message, null, null, null, null, [artifact], fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PlaywrightTrace(
        string message,
        string traceZipPath,
        string? label = null,
        params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return;
        var artifact = new StaticLogArtifact("playwright_trace", traceZipPath, label ?? "Playwright Trace", "application/zip");
        Write(StaticLogLevel.Info, message, null, null, null, null, [artifact], fields);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Artifact(
        string message,
        string kind,
        string path,
        string? label = null,
        string? mimeType = null,
        params ReadOnlySpan<LogField> fields)
    {
        if (!IsEnabled(StaticLogLevel.Info)) return;
        var artifact = new StaticLogArtifact(kind, path, label, mimeType ?? InferMime(path, "application/octet-stream"));
        Write(StaticLogLevel.Info, message, null, null, null, null, [artifact], fields);
    }

    /// <summary>Waits until all records so far are written and seen by the sinks. False if the time is over before that.</summary>
    public static bool Flush(TimeSpan? timeout = null)
    {
        BackgroundDispatcher? dispatcher;
        lock (Gate)
        {
            dispatcher = _dispatcher;
        }
        return dispatcher?.Flush(timeout) ?? true;
    }

    public static void EnableRemoteLevelControl(string controlUrl, TimeSpan? pollInterval = null, string? application = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(controlUrl);
        DisableRemoteLevelControl();
        var interval = pollInterval ?? TimeSpan.FromSeconds(5);
        var cts = new CancellationTokenSource();
        long lastVersion = -1;
        string appName = application ?? _config.Application;
        string targetUrl = string.IsNullOrWhiteSpace(appName)
            ? controlUrl
            : $"{controlUrl}{(controlUrl.Contains('?') ? '&' : '?')}app={Uri.EscapeDataString(appName)}";

        lock (Gate)
        {
            _remoteControlCts = cts;
            _remoteControlTask = Task.Run(async () =>
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                while (!cts.IsCancellationRequested)
                {
                    try
                    {
                        var json = await http.GetStringAsync(targetUrl, cts.Token).ConfigureAwait(false);
                        using var doc = JsonDocument.Parse(json);
                        long ver = doc.RootElement.TryGetProperty("version", out var vp) && vp.TryGetInt64(out var v) ? v : 0;
                        if (ver != lastVersion)
                        {
                            lastVersion = ver;
                            string? spec = doc.RootElement.TryGetProperty("effectiveFilterSpec", out var ep) && ep.ValueKind == JsonValueKind.String
                                ? ep.GetString()
                                : null;
                            SetFilterSpec(spec);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch { }

                    try { await Task.Delay(interval, cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }, cts.Token);
        }
    }

    public static void DisableRemoteLevelControl()
    {
        CancellationTokenSource? cts;
        lock (Gate)
        {
            cts = _remoteControlCts;
            _remoteControlCts = null;
            _remoteControlTask = null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    public static void Shutdown()
    {
        DisableRemoteLevelControl();
        BackgroundDispatcher? dispatcher;
        lock (Gate)
        {
            dispatcher = _dispatcher;
            _dispatcher = null;
            RecomputeEffectiveMinLevelLocked();
        }
        dispatcher?.Dispose();
    }

    private static Tuple<string, string> _lastFile = new("", "");

    private static string NameOfFile(string path)
    {
        var last = _lastFile;
        if (!ReferenceEquals(last.Item1, path)) _lastFile = last = new(path, Path.GetFileNameWithoutExtension(path));
        return last.Item2;
    }

    internal static void Write(
        StaticLogLevel level,
        string message,
        Exception? exception,
        string? logger,
        string? stage,
        double? elapsedMs,
        IReadOnlyList<StaticLogArtifact>? artifacts,
        ReadOnlySpan<LogField> fields,
        [CallerFilePath] string callerFile = "",
        bool isTemplate = false)
    {
        if (!IsEnabled(level))
            return;
        var now = DateTimeOffset.UtcNow; // First, so that nothing here makes it late

        LogConfig cfg;
        BackgroundDispatcher? dispatcher;
        SinkEntry[] sinksSnapshot;
        Func<StaticLogRecord, StaticLogRecord>[] patcherSnapshot;
        bool shouldEmit;
        bool shouldBuffer;
        PropertySnapshot globals;
        string? cfgRunId;

        string resolvedLogger = !string.IsNullOrWhiteSpace(logger)
            ? logger
            : (string.IsNullOrWhiteSpace(callerFile) ? _config.Application : NameOfFile(callerFile));

        lock (Gate)
        {
            cfg = _config;
            if (!cfg.Enabled)
                return;

            dispatcher = _dispatcher;
            sinksSnapshot = _sinks;
            if (sinksSnapshot.Length == 0 && dispatcher is null && _btCapacity <= 0)
                return;

            var minLevel = ResolveLoggerMinLevelLocked(resolvedLogger);
            shouldEmit = level >= minLevel && (sinksSnapshot.Length > 0 || dispatcher is not null);
            shouldBuffer = !shouldEmit && _btCapacity > 0 && level <= _btMaxLevel;
            if (!shouldEmit && !shouldBuffer)
                return;

            if (shouldEmit && cfg.SamplingInitial > 0 && level != StaticLogLevel.Fatal)
            {
                long sec = Environment.TickCount64 / 1000;
                var sk = (level, resolvedLogger, message);
                if (!SampleBuckets.TryGetValue(sk, out var b) || b.Sec != sec)
                    b = (sec, 1);
                else
                    b = (sec, b.Count + 1);
                SampleBuckets[sk] = b;
                if (SampleBuckets.Count > 4096) SampleBuckets.Clear();
                if (b.Count > cfg.SamplingInitial)
                {
                    if (cfg.SamplingThereafter <= 0 || ((b.Count - cfg.SamplingInitial) % cfg.SamplingThereafter) != 0)
                        return;
                }
            }

            patcherSnapshot = Patchers.Count == 0 ? [] : Patchers.ToArray();
            globals = _globalSnapshot ??= new PropertySnapshot(GlobalProps);
            cfgRunId = cfg.RunId;
        }

        if (string.IsNullOrWhiteSpace(logger) && string.IsNullOrWhiteSpace(callerFile))
            resolvedLogger = cfg.Application;

        var scopes = ScopeStack.Value;
        var given = artifacts is { Count: > 0 } ? artifacts.ToArray() : null;

        // Usually the writer thread does everything from here on. What has to see the finished record in this
        // thread (its sinks, patchers, the backtrace buffer, the caller's stack) completes it here.
        bool hasSinkHere = false;
        foreach (var sink in sinksSnapshot) hasSinkHere |= sink.Thread == LogSinkThread.Caller && level >= sink.MinLevel;
        if (dispatcher is not null && !hasSinkHere && patcherSnapshot.Length == 0 && _btCapacity <= 0
            && !cfg.IncludeCaller && globals.IsStable && AreStable(scopes))
        {
            foreach (ref readonly var field in fields)
            {
                if (!field.MayChange) continue;
                var frozen = fields.ToArray();
                for (int i = 0; i < frozen.Length; i++) frozen[i] = frozen[i].Freeze();
                fields = frozen;
                break;
            }
            dispatcher.Enqueue(new LogCall
            {
                TimestampUtc = now, Level = level, Logger = resolvedLogger, Message = message, IsTemplate = isTemplate, Exception = exception,
                Stage = stage, ElapsedMs = elapsedMs, ThreadId = Environment.CurrentManagedThreadId, Scopes = scopes is { IsEmpty: false } ? scopes : null,
                Artifacts = given, Fields = fields
            }, cfgRunId, globals.Values, sinksSnapshot);
            return;
        }

        var pending = new PendingRecord(
            new RecordContext(cfg, cfgRunId, globals.Values, sinksSnapshot), now, level, resolvedLogger, message, isTemplate, exception, stage, elapsedMs,
            Environment.CurrentManagedThreadId, scopes, fields.ToArray(), given);
        var record = Complete(pending, patcherSnapshot);

        if (shouldBuffer)
        {
            lock (Gate)
            {
                if (_btCapacity > 0)
                {
                    while (BacktraceBuffer.Count >= _btCapacity)
                        BacktraceBuffer.Dequeue();
                    BacktraceBuffer.Enqueue(record);
                }
            }
            return;
        }

        StaticLogRecord[]? btDump = null;
        if (level >= StaticLogLevel.Error && _btCapacity > 0 && _btAutoDump)
        {
            lock (Gate)
            {
                if (BacktraceBuffer.Count > 0)
                {
                    btDump = BacktraceBuffer.ToArray();
                    BacktraceBuffer.Clear();
                }
            }
        }

        Deliver(record, sinksSnapshot, dispatcher);
        if (btDump is not null)
        {
            foreach (var bt in btDump)
            {
                var btProps = new Dictionary<string, object?>(bt.Properties, StringComparer.OrdinalIgnoreCase) { ["Backtrace"] = true };
                Deliver(bt with { Properties = new ReadOnlyDictionary<string, object?>(btProps) }, sinksSnapshot, dispatcher);
            }
        }
    }

    /// <summary>Joins properties, resolves run and stage, applies patchers and redacts. Runs in the writer thread or in the caller.</summary>
    internal static StaticLogRecord Complete(PendingRecord pending, ReadOnlySpan<Func<StaticLogRecord, StaticLogRecord>> patchers)
    {
        var cfg = pending.Context.Config;
        var merged = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in pending.Context.Globals)
            merged[kv.Key] = kv.Value;

        // Apply AsyncLocal scopes oldest-to-newest so inner scopes override outer ones
        var stack = pending.Scopes;
        if (stack is not null && !stack.IsEmpty)
        {
            var frames = stack.ToArray();
            for (int i = frames.Length - 1; i >= 0; i--)
            {
                foreach (var kv in frames[i])
                    merged[kv.Key] = kv.Value;
            }
        }

        foreach (var field in pending.Fields)
        {
            if (!string.IsNullOrWhiteSpace(field.Key))
                merged[field.Key] = field.ToBoxedValue();
        }
        if (pending.IsTemplate) merged["MessageTemplate"] = pending.Message;

        if (cfg.IncludeCaller && !merged.ContainsKey("CallerFile"))
        {
            var st = new StackTrace(3, fNeedFileInfo: true);
            for (int f = 0; f < st.FrameCount; f++)
            {
                var sf = st.GetFrame(f);
                var m = sf?.GetMethod();
                if (m is null || m.DeclaringType == typeof(Log) || m.DeclaringType == typeof(BoundLogger)) continue;
                var fn = sf?.GetFileName();
                if (!string.IsNullOrEmpty(fn)) merged["CallerFile"] = Path.GetFileName(fn);
                merged["CallerFunc"] = m.Name;
                merged["CallerLine"] = sf?.GetFileLineNumber() ?? 0;
                break;
            }
        }

        string? runId = pending.Context.RunId;
        if (merged.TryGetValue("RunId", out var runVal) && runVal is not null)
            runId = NameOf(runVal);

        string? resolvedStage = pending.Stage;
        if (string.IsNullOrWhiteSpace(resolvedStage) && merged.TryGetValue("Stage", out var stVal) && stVal is not null)
            resolvedStage = NameOf(stVal);

        var record = new StaticLogRecord
        {
            TimestampUtc = pending.TimestampUtc,
            Level = pending.Level,
            Logger = pending.Logger,
            Message = pending.IsTemplate ? RenderTemplate(pending.Message, pending.Fields) : pending.Message,
            Exception = pending.Exception?.ToString(),
            RunId = runId,
            Machine = cfg.Machine,
            Application = cfg.Application,
            ProcessId = Environment.ProcessId,
            ThreadId = pending.ThreadId,
            Stage = resolvedStage,
            ElapsedMs = pending.ElapsedMs,
            Properties = new ReadOnlyDictionary<string, object?>(merged),
            Artifacts = pending.Artifacts ?? Array.Empty<StaticLogArtifact>()
        };

        foreach (var patcher in patchers)
        {
            try { record = patcher(record) ?? record; } catch { }
        }

        if (cfg.RedactEnabled && cfg.RedactKeys.Count > 0 && record.Properties.Count > 0)
        {
            Dictionary<string, object?>? redactedProps = null;
            foreach (var kv in record.Properties)
            {
                if (cfg.RedactKeys.Contains(kv.Key))
                {
                    redactedProps ??= new Dictionary<string, object?>(record.Properties, StringComparer.OrdinalIgnoreCase);
                    redactedProps[kv.Key] = Redact(Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? string.Empty, cfg);
                }
                else if (RedactInside(kv.Value, cfg) is { } redacted)
                {
                    redactedProps ??= new Dictionary<string, object?>(record.Properties, StringComparer.OrdinalIgnoreCase);
                    redactedProps[kv.Key] = redacted;
                }
            }
            if (redactedProps is not null)
                record = record with { Properties = new ReadOnlyDictionary<string, object?>(redactedProps) };
        }

        return record;
    }

    private static string? NameOf(object value) =>
        value is bool b ? (b ? "true" : "false") : Convert.ToString(value, CultureInfo.InvariantCulture);

    private static string Redact(string raw, LogConfig cfg) => cfg.RedactMode switch
    {
        StaticRedactionMode.Mask => raw.Length <= 4 ? "****" : "***" + raw[^4..],
        StaticRedactionMode.HmacHash => ComputeHmacToken(cfg.RedactHmacKey, raw),
        _ => "[REDACTED]"
    };

    /// <summary>The value with the secrets in its lists and objects hidden, or null if it has none.</summary>
    private static JsonElement? RedactInside(object? value, LogConfig cfg)
    {
        if (IsStable(value) || value is Array { Rank: 1 } a && a.GetType().GetElementType() is { } t && (t.IsPrimitive || t == typeof(string)))
            return null;
        JsonElement json;
        try { json = value is JsonElement e ? e : JsonSerializer.SerializeToElement(value, SharedJsonOptions); }
        catch { return null; } // It can't be written either
        if (!HasSecret(json, cfg)) return null;

        using var text = new MemoryStream();
        using (var writer = new Utf8JsonWriter(text)) WriteRedacted(writer, json, cfg);
        using var document = JsonDocument.Parse(text.ToArray());
        return document.RootElement.Clone();
    }

    private static bool HasSecret(JsonElement value, LogConfig cfg) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().Any(p => cfg.RedactKeys.Contains(p.Name) || HasSecret(p.Value, cfg)),
        JsonValueKind.Array => value.EnumerateArray().Any(item => HasSecret(item, cfg)),
        _ => false
    };

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement value, LogConfig cfg)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var p in value.EnumerateObject())
                {
                    writer.WritePropertyName(p.Name);
                    if (cfg.RedactKeys.Contains(p.Name))
                        writer.WriteStringValue(Redact(p.Value.ValueKind == JsonValueKind.Null ? "" : p.Value.ToString(), cfg));
                    else
                        WriteRedacted(writer, p.Value, cfg);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteRedacted(writer, item, cfg);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    private static void Deliver(StaticLogRecord record, SinkEntry[] sinksSnapshot, BackgroundDispatcher? dispatcher)
    {
        foreach (var sink in sinksSnapshot)
        {
            if (sink.Thread == LogSinkThread.Caller || dispatcher is null) sink.Call(record);
        }

        // The writer thread makes the text, so nothing the caller can still change may reach it.
        dispatcher?.Enqueue(Freeze(record), sinksSnapshot);
    }

    internal static bool IsStable(object? value) =>
        value is null or string or bool or Enum or StaticQuantity or IUtf8SpanFormattable;

    private static bool AreStable(ImmutableStack<IReadOnlyDictionary<string, object?>>? scopes)
    {
        if (scopes is null || scopes.IsEmpty) return true;
        foreach (var frame in scopes)
        {
            foreach (var kv in frame)
            {
                if (!IsStable(kv.Value)) return false;
            }
        }
        return true;
    }

    /// <summary>An unchanging copy of the global properties, shared by all records until one of them is set.</summary>
    private sealed class PropertySnapshot(Dictionary<string, object?> source)
    {
        public KeyValuePair<string, object?>[] Values { get; } = source.ToArray();
        public bool IsStable { get; } = source.Values.All(Log.IsStable);
    }

    private static StaticLogRecord Freeze(StaticLogRecord record)
    {
        Dictionary<string, object?>? copy = record.Properties is ReadOnlyDictionary<string, object?>
            ? null
            : new Dictionary<string, object?>(record.Properties, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in record.Properties)
        {
            var frozen = FreezeValue(kv.Value);
            if (ReferenceEquals(frozen, kv.Value)) continue;
            copy ??= new Dictionary<string, object?>(record.Properties, StringComparer.OrdinalIgnoreCase);
            copy[kv.Key] = frozen;
        }
        return copy is null ? record : record with { Properties = new ReadOnlyDictionary<string, object?>(copy) };
    }

    // Any other object may be changed by the caller after the call, so its content is read here.
    internal static object? FreezeValue(object? value) => value switch
    {
        _ when IsStable(value) => value,
        JsonElement e => e.Clone(),
        Array { Rank: 1 } a when a.GetType().GetElementType() is { } t && (t.IsPrimitive || t == typeof(string)) => a.Clone(),
        _ => JsonSerializer.SerializeToElement(value, SharedJsonOptions)
    };

    private static string ComputeHmacToken(string key, string raw)
    {
        var keyBytes = Encoding.UTF8.GetBytes(string.IsNullOrEmpty(key) ? "logforge-default-redaction-key" : key);
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes(raw), hash);
        return "hmac:" + Convert.ToHexStringLower(hash[..8]);
    }

    internal static bool HasOutputs(LogConfig cfg) =>
        cfg.ConsoleEnabled
        || !string.IsNullOrWhiteSpace(cfg.FilePath)
        || !string.IsNullOrWhiteSpace(cfg.TcpEndpoint)
        || !string.IsNullOrWhiteSpace(cfg.UdpEndpoint)
        || !string.IsNullOrWhiteSpace(cfg.HttpEndpoint);

    private static string InferMime(string path, string fallback) =>
        Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".zip" => "application/zip",
            _ => fallback
        };

    public readonly struct ScopeGuard : IDisposable
    {
        private readonly ImmutableStack<IReadOnlyDictionary<string, object?>>? _prior;
        private readonly bool _active;

        internal ScopeGuard(ImmutableStack<IReadOnlyDictionary<string, object?>> prior)
        {
            _prior = prior;
            _active = true;
        }

        public void Dispose()
        {
            if (_active)
            {
                ScopeStack.Value = _prior ?? ImmutableStack<IReadOnlyDictionary<string, object?>>.Empty;
            }
        }
    }

    internal sealed class StageState
    {
        public readonly string StageName;
        public readonly LogField[] Fields;
        public readonly Stopwatch Sw;
        public readonly List<StaticLogArtifact> Artifacts = new();
        public Exception? Failure;
        public int Disposed;

        public StageState(string stageName, LogField[] fields)
        {
            StageName = stageName;
            Fields = fields;
            Sw = Stopwatch.StartNew();
        }
    }

    public readonly struct StageScope : IDisposable
    {
        private readonly StageState? _state;

        internal StageScope(string stageName, LogField[] fields) =>
            _state = new StageState(stageName, fields);

        public void Fail(Exception ex)
        {
            if (_state is not null) _state.Failure = ex;
        }

        public void AttachArtifact(string kind, string path, string? label = null, string? mimeType = null) =>
            _state?.Artifacts.Add(new StaticLogArtifact(kind, path, label, mimeType));

        public void Dispose()
        {
            if (_state is null || Interlocked.Exchange(ref _state.Disposed, 1) != 0)
                return;

            _state.Sw.Stop();
            double elapsedMs = Math.Round(_state.Sw.Elapsed.TotalMilliseconds, 3);
            var level = _state.Failure is null ? StaticLogLevel.Info : StaticLogLevel.Error;
            var msg = _state.Failure is null
                ? $"Stage '{_state.StageName}' completed in {elapsedMs:F1}ms"
                : $"Stage '{_state.StageName}' failed after {elapsedMs:F1}ms: {_state.Failure.Message}";

            Write(level, msg, _state.Failure, null, _state.StageName, elapsedMs, _state.Artifacts, _state.Fields);
        }
    }
}
