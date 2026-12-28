using LogForge.StaticLogger.Internal;

namespace LogForge.StaticLogger;

public enum StaticLogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warn = 3,
    Error = 4,
    Fatal = 5,
    Off = 99
}

public sealed record StaticLogArtifact(
    string Kind,
    string Path,
    string? Label = null,
    string? MimeType = null);

/// <summary>
/// Wire-compatible envelope matching SharpUnits.SemanticQuantityRecord (version 1).
/// </summary>
public sealed record StaticQuantity
{
    public int Version { get; init; } = 1;
    public string Kind { get; init; } = string.Empty;
    public double SiValue { get; init; }
    public string? DisplayUnit { get; init; }
    public double? StandardUncertainty { get; init; }
    public string? Dimension { get; init; }
}

/// <summary>
/// Allocation-free structured log field that avoids boxing primitive scalars (int, long, double, bool)
/// even before Log.IsEnabled checks run at the call site.
/// </summary>
public readonly struct LogField
{
    private enum FieldKind : byte
    {
        Object = 0,
        Int64 = 1,
        Double = 2,
        Bool = 3,
        String = 4
    }

    private readonly FieldKind _kind;
    private readonly long _intVal;
    private readonly double _doubleVal;
    private readonly object? _objVal;

    public string Key { get; }

    private LogField(string key, FieldKind kind, long intVal, double doubleVal, object? objVal)
    {
        Key = key;
        _kind = kind;
        _intVal = intVal;
        _doubleVal = doubleVal;
        _objVal = objVal;
    }

    public object? ToBoxedValue() => _kind switch
    {
        FieldKind.Int64 => _intVal,
        FieldKind.Double => _doubleVal,
        FieldKind.Bool => _intVal != 0,
        _ => _objVal
    };

    internal object? TextOrObject => _objVal;
    internal bool MayChange => _kind == FieldKind.Object && !Log.IsStable(_objVal);

    /// <summary>The same field with a value that the caller can no longer change.</summary>
    internal LogField Freeze() =>
        _kind == FieldKind.Object ? new LogField(Key, _kind, 0, 0, Log.FreezeValue(_objVal)) : this;

    internal void Pack(ref Packer packer)
    {
        packer.Text(Key ?? "");
        var kind = _objVal is null && _kind == FieldKind.String ? FieldKind.Object : _kind;
        packer.Number(kind);
        switch (kind)
        {
            case FieldKind.Int64: packer.Number(_intVal); break;
            case FieldKind.Double: packer.Number(_doubleVal); break;
            case FieldKind.Bool: packer.Number(_intVal != 0); break;
            case FieldKind.String: packer.Text((string)_objVal!); break;
            default: packer.Object(_objVal); break;
        }
    }

    internal static LogField Unpack(ref Unpacker unpacker)
    {
        var key = unpacker.Name();
        var kind = unpacker.Number<FieldKind>();
        return kind switch
        {
            FieldKind.Int64 => new LogField(key, kind, unpacker.Number<long>(), 0, null),
            FieldKind.Double => new LogField(key, kind, 0, unpacker.Number<double>(), null),
            FieldKind.Bool => new LogField(key, kind, unpacker.Number<bool>() ? 1 : 0, 0, null),
            FieldKind.String => new LogField(key, kind, 0, 0, unpacker.Text()),
            _ => new LogField(key, kind, 0, 0, unpacker.Object())
        };
    }

    public static implicit operator LogField((string Key, int Value) pair) =>
        new(pair.Key, FieldKind.Int64, pair.Value, 0, null);

    public static implicit operator LogField((string Key, long Value) pair) =>
        new(pair.Key, FieldKind.Int64, pair.Value, 0, null);

    public static implicit operator LogField((string Key, double Value) pair) =>
        new(pair.Key, FieldKind.Double, 0, pair.Value, null);

    public static implicit operator LogField((string Key, float Value) pair) =>
        new(pair.Key, FieldKind.Double, 0, pair.Value, null);

    public static implicit operator LogField((string Key, bool Value) pair) =>
        new(pair.Key, FieldKind.Bool, pair.Value ? 1 : 0, 0, null);

    public static implicit operator LogField((string Key, string? Value) pair) =>
        new(pair.Key, FieldKind.String, 0, 0, pair.Value);

    public static implicit operator LogField((string Key, object? Value) pair) =>
        new(pair.Key, FieldKind.Object, 0, 0, pair.Value);
}

public sealed record StaticLogRecord
{
    public DateTimeOffset TimestampUtc { get; init; }
    public StaticLogLevel Level { get; init; }
    public string Logger { get; init; } = "App";
    public string Message { get; init; } = string.Empty;
    public string? Exception { get; init; }
    public string? RunId { get; init; }
    public string Machine { get; init; } = Environment.MachineName;
    public string? Application { get; init; }
    public int ProcessId { get; init; }
    public int ThreadId { get; init; }
    public string? Stage { get; init; }
    public double? ElapsedMs { get; init; }
    public IReadOnlyDictionary<string, object?> Properties { get; init; } = new Dictionary<string, object?>();
    public IReadOnlyList<StaticLogArtifact> Artifacts { get; init; } = Array.Empty<StaticLogArtifact>();
}

public enum LogRollInterval
{
    None = 0,
    Hourly = 1,
    Daily = 2
}

public enum LogWriterPriority
{
    Lowest = 0,
    BelowNormal = 1,
    Normal = 2
}

/// <summary>What a logging call does when the queue is full.</summary>
public enum LogWhenFull
{
    /// <summary>Throws away the oldest record, which <see cref="Log.DroppedCount"/> counts.</summary>
    DropOldest = 0,
    /// <summary>Waits for the writer thread, so nothing is lost.</summary>
    Wait = 1
}

/// <summary>Where a sink's filter and function run.</summary>
public enum LogSinkThread
{
    /// <summary>On LogForge's thread, after the logging call has returned. <see cref="Log.Flush"/> waits for it.</summary>
    Writer = 0,
    /// <summary>In the logging call, which then has to complete the record itself.</summary>
    Caller = 1
}

public sealed class LogConfig
{
    public bool Enabled { get; set; } = true;
    public string Application { get; set; } = AppDomain.CurrentDomain.FriendlyName;
    public string Machine { get; set; } = Environment.MachineName;
    public string? RunId { get; set; }
    public StaticLogLevel MinimumLevel { get; set; } = StaticLogLevel.Trace;
    public bool ConsoleEnabled { get; set; } = false;
    public bool ConsolePretty { get; set; } = false;
    public bool ConsoleColorize { get; set; } = true;
    public string? FilePath { get; set; }
    public long MaxFileBytes { get; set; } = 10 * 1024 * 1024;
    public int FileRetentionCount { get; set; } = 5;
    public bool CompressRotatedFiles { get; set; } = false;
    public LogRollInterval RollInterval { get; set; } = LogRollInterval.None;
    public int MaxAgeDays { get; set; } = 0;
    public long MaxTotalBytes { get; set; } = 0;
    public long CircularMaxBytes { get; set; } = 0;
    public int CircularSegments { get; set; } = 4;
    public string FileCompression { get; set; } = "gz";
    public string? SpoolDirectory { get; set; }
    public long MaxSpoolBytes { get; set; } = 16 * 1024 * 1024;
    public bool FlushOnProcessExit { get; set; } = true;
    public string? TcpEndpoint { get; set; }
    public string? UdpEndpoint { get; set; }
    public string? HttpEndpoint { get; set; }
    /// <summary>The queue takes memory only for what waits in it. It is full at the first of these two limits.</summary>
    public int QueueCapacity { get; set; } = 1_048_576;
    public long QueueMaxBytes { get; set; } = 4 * 1024 * 1024; // Some 25,000 small records
    public LogWhenFull WhenFull { get; set; } = LogWhenFull.DropOldest;
    public int FileBufferBytes { get; set; } = 64 * 1024;
    public int FlushIntervalMs { get; set; } = 250;
    /// <summary>A lower priority lets the queue grow while the processors are busy.</summary>
    public LogWriterPriority WriterThreadPriority { get; set; } = LogWriterPriority.Normal;

    public static LogWriterPriority ParseWriterPriority(string? value, LogWriterPriority fallback = LogWriterPriority.Normal)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return value.Trim().ToLowerInvariant() switch
        {
            "low" or "lowest" => LogWriterPriority.Lowest,
            "below-normal" or "belownormal" or "below_normal" => LogWriterPriority.BelowNormal,
            "normal" => LogWriterPriority.Normal,
            _ => fallback
        };
    }
    public string? FilterSpec { get; set; }
    public bool IncludeCaller { get; set; } = false;
    public bool RedactEnabled { get; set; } = true;
    public StaticRedactionMode RedactMode { get; set; } = StaticRedactionMode.Erase;
    public string RedactHmacKey { get; set; } = "logforge-default-redaction-key";
    public HashSet<string> RedactKeys { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "secret", "token", "api_key", "apikey",
        "authorization", "cookie", "credit_card", "ssn"
    };
    public int SamplingInitial { get; set; } = 0;
    public int SamplingThereafter { get; set; } = 0;
}

public enum StaticRedactionMode
{
    Erase = 0,
    Mask = 1,
    HmacHash = 2
}
