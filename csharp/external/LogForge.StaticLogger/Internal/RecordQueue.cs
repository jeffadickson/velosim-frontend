using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LogForge.StaticLogger.Internal;

/// <summary>What a logging call hands over, still in the caller's hands.</summary>
internal readonly ref struct LogCall
{
    public required DateTimeOffset TimestampUtc { get; init; }
    public required StaticLogLevel Level { get; init; }
    public required string Logger { get; init; }
    public required string Message { get; init; }
    /// <summary>The message has the names of fields in braces.</summary>
    public bool IsTemplate { get; init; }
    public Exception? Exception { get; init; }
    public string? Stage { get; init; }
    public double? ElapsedMs { get; init; }
    public required int ThreadId { get; init; }
    public ImmutableStack<IReadOnlyDictionary<string, object?>>? Scopes { get; init; }
    public IReadOnlyList<StaticLogArtifact>? Artifacts { get; init; }
    public ReadOnlySpan<LogField> Fields { get; init; }
}

/// <summary>What seldom changes between two records.</summary>
internal sealed record RecordContext(LogConfig Config, string? RunId, KeyValuePair<string, object?>[] Globals, SinkEntry[] Sinks)
{
    public bool Is(LogConfig config, string? runId, KeyValuePair<string, object?>[] globals, SinkEntry[] sinks) =>
        ReferenceEquals(Config, config) && ReferenceEquals(Globals, globals) && ReferenceEquals(Sinks, sinks) && RunId == runId;
}

/// <summary>
/// How a record waits in the queue: as plain bytes, one value after the other. Values that aren't text, a number or true
/// and false wait as an object beside them. Without room to write, it only counts.
/// </summary>
internal ref struct Packer(Span<byte> room, List<object?>? objects)
{
    private readonly Span<byte> _room = room;
    private readonly bool _writes = objects is not null;
    public int Size { get; private set; }
    public int Objects { get; private set; }

    public void Number<T>(T value) where T : unmanaged
    {
        if (_writes) MemoryMarshal.Write(_room[Size..], value);
        Size += System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
    }

    public void Text(string value)
    {
        Number(value.Length);
        if (_writes) MemoryMarshal.AsBytes(value.AsSpan()).CopyTo(_room[Size..]);
        Size += 2 * value.Length;
    }

    public void Object(object? value)
    {
        objects?.Add(value);
        Objects++;
    }

    private void Maybe(string? value)
    {
        Number(value is not null);
        if (value is not null) Text(value);
    }

    private void MaybeObject(object? value)
    {
        Number(value is not null);
        if (value is not null) Object(value);
    }

    public void Call(in LogCall call)
    {
        Number(call.TimestampUtc.UtcTicks);
        Number(call.Level);
        Number(call.ThreadId);
        Text(call.Logger);
        Text(call.Message);
        Number(call.IsTemplate);
        MaybeObject(call.Exception);
        Maybe(call.Stage);
        Number(call.ElapsedMs is not null);
        if (call.ElapsedMs is { } ms) Number(ms);
        MaybeObject(call.Scopes);
        MaybeObject(call.Artifacts);
        Number(call.Fields.Length);
        foreach (ref readonly var field in call.Fields) field.Pack(ref this);
    }
}

/// <summary>Reads what <see cref="Packer"/> wrote.</summary>
internal ref struct Unpacker(ReadOnlySpan<byte> bytes, ReadOnlySpan<object?> objects)
{
    // The same names come again and again.
    [ThreadStatic] private static HashSet<string>? _names;
    private ReadOnlySpan<byte> _bytes = bytes;
    private ReadOnlySpan<object?> _objects = objects;

    public T Number<T>() where T : unmanaged
    {
        var value = MemoryMarshal.Read<T>(_bytes);
        _bytes = _bytes[System.Runtime.CompilerServices.Unsafe.SizeOf<T>()..];
        return value;
    }

    private ReadOnlySpan<char> Characters()
    {
        int size = 2 * Number<int>();
        var text = MemoryMarshal.Cast<byte, char>(_bytes[..size]);
        _bytes = _bytes[size..];
        return text;
    }

    public string Text() => Characters().ToString();

    public string Name()
    {
        var text = Characters();
        var names = (_names ??= new HashSet<string>(StringComparer.Ordinal)).GetAlternateLookup<ReadOnlySpan<char>>();
        if (names.TryGetValue(text, out var name)) return name;
        name = text.ToString();
        if (names.Set.Count < 1024) names.Set.Add(name);
        return name;
    }

    public object? Object()
    {
        var value = _objects[0];
        _objects = _objects[1..];
        return value;
    }

    private string? Maybe() => Number<bool>() ? Text() : null;
    private object? MaybeObject() => Number<bool>() ? Object() : null;

    public PendingRecord Record(RecordContext context)
    {
        var time = new DateTimeOffset(Number<long>(), TimeSpan.Zero);
        var level = Number<StaticLogLevel>();
        int threadId = Number<int>();
        string logger = Name(), message = Text();
        bool isTemplate = Number<bool>();
        var exception = (Exception?)MaybeObject();
        var stage = Maybe();
        double? elapsedMs = Number<bool>() ? Number<double>() : null;
        var scopes = (ImmutableStack<IReadOnlyDictionary<string, object?>>?)MaybeObject();
        var artifacts = (IReadOnlyList<StaticLogArtifact>?)MaybeObject();
        var fields = new LogField[Number<int>()];
        for (int i = 0; i < fields.Length; i++) fields[i] = LogField.Unpack(ref this);
        return new PendingRecord(context, time, level, logger, message, isTemplate, exception, stage, elapsedMs, threadId, scopes, fields, artifacts);
    }
}

/// <summary>
/// A piece of the queue's memory. It is allocated once and goes back to the queue when the writer has emptied it, so once the
/// queue has been at its fullest, it allocates nothing more. The bytes are pinned and hold no references, so the garbage
/// collector neither moves them nor looks into them. A whole slab goes to the writer at once.
/// </summary>
internal sealed class Slab(int size)
{
    /// <summary>Before each record: its size with this head, the number of its objects, and what it counts for in the queue.</summary>
    public const int HeadSize = 16;

    private readonly byte[] _memory = GC.AllocateUninitializedArray<byte>(size, pinned: true);
    private readonly List<object?> _objects = [];
    private readonly List<(int From, RecordContext Context)> _contexts = [];
    private int _begin;
    private int _end;
    private int _firstObject;
    private int _context;
    private int _first; // The number of the record at _begin. Those before it were dropped or taken

    public readonly List<ManualResetEventSlim> Flushes = [];
    public int Size => size;
    public int Records { get; private set; }
    public int Left => Records - _first;
    public long Bytes { get; private set; }

    public bool HasRoom(int packed) => size - _end >= packed;

    /// <summary>The place for a record with its head.</summary>
    public Span<byte> Add(int packed, int objects, long bytes, RecordContext context)
    {
        if (_contexts.Count == 0 || !ReferenceEquals(_contexts[^1].Context, context)) _contexts.Add((Records, context));
        var place = _memory.AsSpan(_end, packed);
        MemoryMarshal.Write(place, packed);
        MemoryMarshal.Write(place[4..], objects);
        MemoryMarshal.Write(place[8..], bytes);
        _end += packed;
        Records++;
        Bytes += bytes;
        return place[HeadSize..];
    }

    public List<object?> Objects => _objects;

    public (RecordContext Context, StaticLogRecord? Done, PendingRecord? Pending) Take()
    {
        while (_context + 1 < _contexts.Count && _contexts[_context + 1].From <= _first) _context++;
        var context = _contexts[_context].Context;
        var place = _memory.AsSpan(_begin);
        int packed = MemoryMarshal.Read<int>(place), objects = MemoryMarshal.Read<int>(place[4..]);
        var beside = CollectionsMarshal.AsSpan(_objects).Slice(_firstObject, objects);
        try
        {
            return packed == HeadSize
                ? (context, (StaticLogRecord)beside[0]!, null)
                : (context, null, new Unpacker(place[HeadSize..packed], beside).Record(context));
        }
        finally
        {
            Skip();
        }
    }

    /// <summary>Leaves the first record behind and gives what it counted for.</summary>
    public long Skip()
    {
        var head = _memory.AsSpan(_begin);
        int objects = MemoryMarshal.Read<int>(head[4..]);
        long bytes = MemoryMarshal.Read<long>(head[8..]);
        CollectionsMarshal.AsSpan(_objects).Slice(_firstObject, objects).Clear();
        _firstObject += objects;
        _begin += MemoryMarshal.Read<int>(head);
        _first++;
        Bytes -= bytes;
        return bytes;
    }

    public void Clear()
    {
        _begin = _end = _firstObject = _context = _first = Records = 0;
        Bytes = 0;
        _objects.Clear();
        _contexts.Clear();
        Flushes.Clear();
    }
}

/// <summary>
/// The records on their way to the writer thread. It is full at the first of two limits, records and bytes,
/// and then drops the oldest record or makes the call wait.
/// </summary>
internal sealed class RecordQueue(int capacity, long maxBytes, LogWhenFull whenFull)
{
    /// <summary>So many waiting records wake the writer before <see cref="CollectMs"/> is over.</summary>
    private const int WakeRecords = 256;
    private const int CollectMs = 10;
    /// <summary>Large enough for some hundred records, small enough that a quiet program needs little.</summary>
    internal const int SlabSize = 64 * 1024;

    private readonly object _gate = new();
    private readonly LinkedList<Slab> _slabs = new();
    private readonly LinkedList<Slab> _spare = new(); // Its nodes go back and forth, so they aren't allocated again either
    // Half of the smallest queue at most, so that waiting for company never makes a queue drop records.
    private readonly int _wakeCount = Math.Min(WakeRecords, capacity / 2);
    private int _records;
    private long _bytes;
    private long _dropped;
    private int _waitingForRoom;
    private bool _urgent;
    private bool _closed;
    private RecordContext? _context; // Of the last record

    public long DroppedCount => Interlocked.Read(ref _dropped);

    public int Count
    {
        get { lock (_gate) return _records; }
    }

    public void CountDropped() => Interlocked.Increment(ref _dropped);

    /// <summary>False if the queue is closed.</summary>
    public bool Add(in LogCall call, LogConfig config, string? runId, KeyValuePair<string, object?>[] globals, SinkEntry[] sinks, bool mayWait)
    {
        var counter = new Packer(default, null);
        counter.Call(call);
        int packed = Slab.HeadSize + counter.Size;
        long bytes = packed + 8L * counter.Objects;
        foreach (ref readonly var field in call.Fields) bytes += SizeOf(field.TextOrObject);
        lock (_gate)
        {
            if (!MakeRoom(bytes, mayWait)) return false;
            var slab = SlabWithRoom(packed);
            new Packer(slab.Add(packed, counter.Objects, bytes, ContextOf(config, runId, globals, sinks)), slab.Objects).Call(call);
            Added(bytes, call.Level);
            return true;
        }
    }

    /// <summary>A record that was already completed in the caller. False if the queue is closed.</summary>
    public bool Add(StaticLogRecord done, LogConfig config, string? runId, KeyValuePair<string, object?>[] globals, SinkEntry[] sinks, bool mayWait)
    {
        const int Rest = 300, PerField = 60;
        long bytes = Slab.HeadSize + Rest + 2L * (done.Message.Length + (done.Exception?.Length ?? 0));
        foreach (var kv in done.Properties) bytes += PerField + (kv.Value is string s ? 2L * s.Length : SizeOf(kv.Value));
        lock (_gate)
        {
            if (!MakeRoom(bytes, mayWait)) return false;
            var slab = SlabWithRoom(Slab.HeadSize);
            slab.Add(Slab.HeadSize, 1, bytes, ContextOf(config, runId, globals, sinks));
            slab.Objects.Add(done);
            Added(bytes, done.Level);
            return true;
        }
    }

    /// <summary>False if the queue is closed.</summary>
    public bool AddFlush(ManualResetEventSlim signal)
    {
        lock (_gate)
        {
            if (_closed) return false;
            SlabWithRoom(0).Flushes.Add(signal);
            _urgent = true;
            Monitor.PulseAll(_gate);
            return true;
        }
    }

    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>Takes the first slab without waiting. Give it back afterwards.</summary>
    public LinkedListNode<Slab>? TryTake()
    {
        lock (_gate)
        {
            if (_slabs.First is not { } first) return null;
            _slabs.RemoveFirst();
            _records -= first.Value.Left;
            _bytes -= first.Value.Bytes;
            if (_slabs.Count == 0) _urgent = false;
            if (_waitingForRoom > 0) Monitor.PulseAll(_gate);
            return first;
        }
    }

    public void GiveBack(LinkedListNode<Slab> slab)
    {
        if (slab.Value.Size != SlabSize) return;
        slab.Value.Clear();
        lock (_gate) _spare.AddFirst(slab);
    }

    /// <summary>Waits for something to do. False if the queue is closed and empty.</summary>
    public bool WaitForItems()
    {
        lock (_gate)
        {
            while (_slabs.Count == 0 && !_closed) Monitor.Wait(_gate);
            // Collect what follows, so that a burst doesn't wake the writer for every record.
            long until = Environment.TickCount64 + CollectMs;
            while (!_urgent && !_closed && _records < _wakeCount && until - Environment.TickCount64 is > 0 and var left)
                Monitor.Wait(_gate, (int)left);
            return _slabs.Count > 0;
        }
    }

    // One record always has room, however large it is.
    private bool IsFull(long moreBytes) => _records >= capacity || (_records > 0 && _bytes + moreBytes > maxBytes);

    private bool MakeRoom(long bytes, bool mayWait)
    {
        if (whenFull == LogWhenFull.Wait)
        {
            while (mayWait && !_closed && IsFull(bytes))
            {
                _urgent = true;
                _waitingForRoom++;
                Monitor.PulseAll(_gate);
                Monitor.Wait(_gate);
                _waitingForRoom--;
            }
        }
        else
        {
            while (_records > 0 && IsFull(bytes)) DropOldest();
        }
        return !_closed;
    }

    private void DropOldest()
    {
        // A slab without records may still have a flush that waits.
        var oldest = _slabs.First!;
        while (oldest.Value.Left == 0) oldest = oldest.Next!;
        _bytes -= oldest.Value.Skip();
        _records--;
        CountDropped();
        if (oldest.Value.Left > 0 || oldest.Value.Flushes.Count > 0) return;
        _slabs.Remove(oldest);
        GiveBack(oldest);
    }

    private RecordContext ContextOf(LogConfig config, string? runId, KeyValuePair<string, object?>[] globals, SinkEntry[] sinks) =>
        _context is { } last && last.Is(config, runId, globals, sinks) ? last : _context = new RecordContext(config, runId, globals, sinks);

    private Slab SlabWithRoom(int packed)
    {
        if (_slabs.Last is { } last && last.Value.HasRoom(packed)) return last.Value;
        if (packed <= SlabSize && _spare.First is { } spare)
        {
            _spare.RemoveFirst();
            _slabs.AddLast(spare);
            return spare.Value;
        }
        // A record that is larger than a slab gets one of its own, which isn't kept.
        return _slabs.AddLast(new Slab(Math.Max(packed, SlabSize))).Value;
    }

    private void Added(long bytes, StaticLogLevel level)
    {
        _records++;
        _bytes += bytes;
        bool urgent = level >= StaticLogLevel.Error;
        _urgent |= urgent;
        if (urgent || _records == 1 || _records == _wakeCount) Monitor.PulseAll(_gate);
    }

    // About the memory of an object that waits beside the bytes
    private static long SizeOf(object? value) => value switch
    {
        string[] all => all.Sum(s => 32 + 2L * (s?.Length ?? 0)),
        Array { Rank: 1 } a when a.GetType().GetElementType()!.IsPrimitive => Buffer.ByteLength(a),
        JsonElement { ValueKind: not JsonValueKind.Undefined } e => JsonMarshal.GetRawUtf8Value(e).Length,
        _ => 0
    };
}
