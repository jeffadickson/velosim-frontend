using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace LogForge.StaticLogger.Internal;

/// <summary>What a logging call left, on its way to become a record.</summary>
internal sealed record PendingRecord(
    RecordContext Context,
    DateTimeOffset TimestampUtc,
    StaticLogLevel Level,
    string Logger,
    string Message,
    bool IsTemplate,
    Exception? Exception,
    string? Stage,
    double? ElapsedMs,
    int ThreadId,
    ImmutableStack<IReadOnlyDictionary<string, object?>>? Scopes,
    LogField[] Fields,
    IReadOnlyList<StaticLogArtifact>? Artifacts);

internal sealed record SinkEntry(
    int Id, Action<StaticLogRecord> Callback, StaticLogLevel MinLevel, Func<StaticLogRecord, bool>? Filter, LogSinkThread Thread)
{
    private volatile bool _removed;

    public void Remove() => _removed = true;

    public void Call(StaticLogRecord record)
    {
        if (_removed || record.Level < MinLevel) return;
        try
        {
            if (Filter is null || Filter(record)) Callback(record);
        }
        catch { }
    }
}

internal sealed class BackgroundDispatcher : IDisposable
{
    private readonly LogConfig _config;
    private readonly RecordQueue _queue;
    private readonly bool _hasOutputs;
    // Ends waiting for the network, never the writing to the file.
    private readonly CancellationTokenSource _leaveNetwork = new();
    private readonly Thread _worker;
    private readonly List<NetworkSender> _senders = [];
    private readonly object _fileGate = new();
    private int _rotateSeq;
    private long _lastFileBucket;
    private FileStream? _fileStream;
    private StreamWriter? _fileWriter;
    private long _currentFileBytes;
    private bool _fileDirty;
    private long _lastFlushTicks;
    private int _disposed;
    private readonly Lock _priorityGate = new();
    private int _waitingFlushes;

    public long DroppedCount => _queue.DroppedCount + _senders.Sum(sender => sender.DroppedCount);
    internal int WorkerManagedThreadId => _worker.ManagedThreadId;
    internal ThreadPriority WorkerThreadPriority { get; }

    public BackgroundDispatcher(LogConfig config)
    {
        _config = config;
        _hasOutputs = Log.HasOutputs(config);
        _lastFileBucket = RollBucket(DateTime.UtcNow, config.RollInterval);
        _lastFlushTicks = Environment.TickCount64;
        _queue = new RecordQueue(Math.Max(64, config.QueueCapacity), config.QueueMaxBytes, config.WhenFull);

        if (!string.IsNullOrWhiteSpace(config.TcpEndpoint)) _senders.Add(new TcpSender(config, _leaveNetwork.Token));
        if (!string.IsNullOrWhiteSpace(config.UdpEndpoint)) _senders.Add(new UdpSender(config, _leaveNetwork.Token));
        if (!string.IsNullOrWhiteSpace(config.HttpEndpoint)) _senders.Add(new HttpSender(config, _leaveNetwork.Token));

        WorkerThreadPriority = MapPriority(config.WriterThreadPriority);
        _worker = new Thread(WorkerEntry)
        {
            Name = "LogForge-Writer",
            IsBackground = true,
            Priority = WorkerThreadPriority
        };
        _worker.Start();
    }

    private static ThreadPriority MapPriority(LogWriterPriority p) => p switch
    {
        LogWriterPriority.Lowest => ThreadPriority.Lowest,
        LogWriterPriority.Normal => ThreadPriority.Normal,
        _ => ThreadPriority.BelowNormal
    };

    // The writer thread itself can log, in a sink or through a replaced Console.Out. It must not wait for itself.
    public bool IsWriter => Thread.CurrentThread == _worker;

    public bool Enqueue(in LogCall call, string? runId, KeyValuePair<string, object?>[] globals, SinkEntry[] sinks) =>
        _queue.Add(call, _config, runId, globals, sinks, mayWait: !IsWriter);

    /// <summary>Hands over a completed record. Nothing in it may change afterwards.</summary>
    public bool Enqueue(StaticLogRecord done, SinkEntry[] sinks) =>
        _queue.Add(done, _config, null, [], sinks, mayWait: !IsWriter);

    public bool Flush(TimeSpan? timeout = null)
    {
        if (IsWriter) return false;
        var signal = new ManualResetEventSlim(false); // Not disposed, because the writer may set it after the time is over
        var waitTime = timeout ?? TimeSpan.FromSeconds(5);
        var elapsed = Stopwatch.StartNew();
        ChangeWaitingFlushes(+1);
        try
        {
            // Queue closed (shutting down); wait for worker to exit and flush.
            if (!(_queue.AddFlush(signal) ? signal.Wait(waitTime) : _worker.Join(waitTime))) return false;
            return _senders.TrueForAll(sender => sender.Flush(waitTime - elapsed.Elapsed));
        }
        finally
        {
            ChangeWaitingFlushes(-1);
        }
    }

    // While a call waits for the writer, a busy system must not starve it.
    private void ChangeWaitingFlushes(int delta)
    {
        lock (_priorityGate)
        {
            _waitingFlushes += delta;
            if (Volatile.Read(ref _disposed) != 0) return;
            try { _worker.Priority = _waitingFlushes > 0 ? ThreadPriority.Normal : WorkerThreadPriority; }
            catch (ThreadStateException) { }
        }
    }

    private void WorkerEntry()
    {
        try
        {
            Process();
        }
        finally
        {
            // Only this thread closes what it writes to: Dispose may give up waiting while it is still busy.
            FlushFileWriterLocked();
            CloseFileWriterLocked();
            foreach (var sender in _senders) sender.Close();
        }
    }

    // Ends when Dispose has closed the queue and it is empty.
    private void Process()
    {
        int flushIntervalMs = Math.Max(10, _config.FlushIntervalMs);
        while (true)
        {
            if (_queue.TryTake() is not { } slab)
            {
                // Flush buffered writes when idle before blocking.
                FlushFileWriterIfNeeded(force: true);
                if (!_queue.WaitForItems())
                    break;
                continue;
            }

            while (slab.Value.Left > 0)
            {
                HandleRecord(slab.Value);
                if (Environment.TickCount64 - _lastFlushTicks >= flushIntervalMs)
                    FlushFileWriterIfNeeded(force: true);
            }
            if (slab.Value.Flushes.Count > 0)
            {
                FlushFileWriterIfNeeded(force: true);
                foreach (var signal in slab.Value.Flushes) signal.Set();
            }
            _queue.GiveBack(slab);
        }
    }

    private void HandleRecord(Slab slab)
    {
        StaticLogRecord record;
        string ndjson;
        try
        {
            var (context, done, pending) = slab.Take();
            record = done ?? Log.Complete(pending!, []);
            foreach (var sink in context.Sinks)
            {
                if (sink.Thread == LogSinkThread.Writer) sink.Call(record);
            }
            if (!_hasOutputs) return;
            ndjson = Utf8FastJsonWriter.SerializeToNdjsonLine(record);
        }
        catch
        {
            // A value that can't be written costs its own record, not the writer thread.
            _queue.CountDropped();
            return;
        }

        if (_config.ConsoleEnabled)
        {
            if (_config.ConsolePretty)
            {
                string pretty = FormatPretty(record);
                if (_config.ConsoleColorize)
                {
                    try
                    {
                        var prev = Console.ForegroundColor;
                        Console.ForegroundColor = LevelToConsoleColor(record);
                        Console.Out.WriteLine(pretty);
                        Console.ForegroundColor = prev;
                    }
                    catch
                    {
                        Console.Out.WriteLine(pretty);
                    }
                }
                else
                {
                    Console.Out.WriteLine(pretty);
                }
            }
            else
            {
                Console.Out.WriteLine(ndjson);
            }
        }

        if (!string.IsNullOrWhiteSpace(_config.FilePath))
        {
            WriteToFile(ndjson);
        }

        foreach (var sender in _senders) sender.Add(ndjson);
    }

    private static string FormatPretty(StaticLogRecord r)
    {
        string lbl = r.Properties.TryGetValue("LogSubLevel", out var sub) && string.Equals(Convert.ToString(sub), "Success", StringComparison.OrdinalIgnoreCase)
            ? "SUCCESS"
            : r.Level.ToString().ToUpperInvariant();
        return $"{r.TimestampUtc:HH:mm:ss.fff} | {lbl,-7} | {r.Logger} - {r.Message}";
    }

    private static ConsoleColor LevelToConsoleColor(StaticLogRecord r)
    {
        if (r.Properties.TryGetValue("LogSubLevel", out var sub) && string.Equals(Convert.ToString(sub), "Success", StringComparison.OrdinalIgnoreCase))
            return ConsoleColor.Green;
        return r.Level switch
        {
            StaticLogLevel.Trace => ConsoleColor.DarkGray,
            StaticLogLevel.Debug => ConsoleColor.Cyan,
            StaticLogLevel.Info => ConsoleColor.Green,
            StaticLogLevel.Warn => ConsoleColor.Yellow,
            StaticLogLevel.Error => ConsoleColor.Red,
            StaticLogLevel.Fatal => ConsoleColor.Magenta,
            _ => ConsoleColor.Gray
        };
    }

    private (long MaxFileBytes, int RetentionCount, long MaxTotalBytes) EffectiveFileLimits()
    {
        if (_config.CircularMaxBytes > 0)
        {
            int segs = Math.Max(2, _config.CircularSegments);
            long slotBytes = Math.Max(256, _config.CircularMaxBytes / segs);
            return (slotBytes, segs - 1, _config.CircularMaxBytes);
        }
        return (Math.Max(256, _config.MaxFileBytes), _config.FileRetentionCount, _config.MaxTotalBytes);
    }

    private void EnsureFileWriterOpenLocked(string path)
    {
        if (_fileWriter is not null) return;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        int bufBytes = Math.Clamp(_config.FileBufferBytes, 4096, 4 * 1024 * 1024);
        _fileStream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, bufBytes);
        _currentFileBytes = _fileStream.Length;
        _fileWriter = new StreamWriter(_fileStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufBytes, leaveOpen: true);
    }

    private void FlushFileWriterIfNeeded(bool force)
    {
        if (!force && !_fileDirty) return;
        lock (_fileGate)
        {
            FlushFileWriterLocked();
        }
    }

    private void FlushFileWriterLocked()
    {
        if (!_fileDirty || _fileWriter is null) return;
        try
        {
            _fileWriter.Flush();
            _fileStream?.Flush();
        }
        catch { }
        _fileDirty = false;
        _lastFlushTicks = Environment.TickCount64;
    }

    private void CloseFileWriterLocked()
    {
        try { _fileWriter?.Flush(); } catch { }
        try { _fileWriter?.Dispose(); } catch { }
        try { _fileStream?.Dispose(); } catch { }
        _fileWriter = null;
        _fileStream = null;
        _fileDirty = false;
    }

    private void WriteToFile(string line)
    {
        try
        {
            var path = _config.FilePath!;
            var (maxFileBytes, retentionCount, maxTotalBytes) = EffectiveFileLimits();
            lock (_fileGate)
            {
                EnsureFileWriterOpenLocked(path);
                long bucket = RollBucket(DateTime.UtcNow, _config.RollInterval);
                bool timeRoll = _config.RollInterval != LogRollInterval.None && bucket != _lastFileBucket && _currentFileBytes > 0;
                bool sizeRoll = _currentFileBytes >= maxFileBytes && _currentFileBytes > 0;
                if (timeRoll || sizeRoll)
                {
                    CloseFileWriterLocked();
                    _lastFileBucket = bucket;
                    int seq = ++_rotateSeq;
                    var rotated = $"{path}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.{seq:D4}.bak";
                    File.Move(path, rotated, overwrite: true);
                    if (_config.CompressRotatedFiles)
                    {
                        if (string.Equals(_config.FileCompression, "zip", StringComparison.OrdinalIgnoreCase))
                        {
                            var zipPath = rotated + ".zip";
                            using (var fs = File.Create(zipPath))
                            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                            {
                                var entry = zip.CreateEntry(Path.GetFileName(rotated), CompressionLevel.Optimal);
                                using var src = File.OpenRead(rotated);
                                using var dst = entry.Open();
                                src.CopyTo(dst);
                            }
                        }
                        else
                        {
                            var gzPath = rotated + ".gz";
                            using (var src = File.OpenRead(rotated))
                            using (var dst = File.Create(gzPath))
                            using (var gz = new GZipStream(dst, CompressionLevel.Optimal))
                            {
                                src.CopyTo(gz);
                            }
                        }
                        try { File.Delete(rotated); } catch { }
                    }
                    _currentFileBytes = 0;
                    PruneRotatedFilesLocked(path, retentionCount, maxTotalBytes);
                    EnsureFileWriterOpenLocked(path);
                }

                if (_fileWriter is not null)
                {
                    _fileWriter.WriteLine(line);
                    _currentFileBytes += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;
                    _fileDirty = true;
                }
            }
        }
        catch
        {
        }
    }

    private void PruneRotatedFilesLocked(string basePath, int retentionCount, long maxTotalBytes)
    {
        try
        {
            var dir = Path.GetDirectoryName(basePath);
            if (string.IsNullOrEmpty(dir)) dir = ".";
            var prefix = Path.GetFileName(basePath) + ".";
            var rotated = Directory.GetFiles(dir, $"{prefix}*.bak*", SearchOption.TopDirectoryOnly)
                .OrderBy(f => f, StringComparer.Ordinal)
                .ToList();

            if (_config.MaxAgeDays > 0)
            {
                var cutoff = DateTime.UtcNow.AddDays(-_config.MaxAgeDays);
                for (int i = rotated.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(rotated[i]) < cutoff)
                        {
                            File.Delete(rotated[i]);
                            rotated.RemoveAt(i);
                        }
                    }
                    catch { }
                }
            }

            if (retentionCount > 0)
            {
                while (rotated.Count > retentionCount)
                {
                    try { File.Delete(rotated[0]); } catch { }
                    rotated.RemoveAt(0);
                }
            }

            if (maxTotalBytes > 0)
            {
                long total = _currentFileBytes;
                foreach (var f in rotated)
                {
                    try { total += new FileInfo(f).Length; } catch { }
                }
                while (rotated.Count > 0 && total > maxTotalBytes)
                {
                    long sz = 0;
                    try { sz = new FileInfo(rotated[0]).Length; } catch { }
                    try { File.Delete(rotated[0]); } catch { }
                    rotated.RemoveAt(0);
                    total -= sz;
                }
            }
        }
        catch
        {
        }
    }

    private static long RollBucket(DateTime utcNow, LogRollInterval interval) => interval switch
    {
        LogRollInterval.Hourly => new DateTimeOffset(utcNow, TimeSpan.Zero).ToUnixTimeSeconds() / 3600,
        LogRollInterval.Daily => new DateTimeOffset(utcNow, TimeSpan.Zero).ToUnixTimeSeconds() / 86400,
        _ => 0
    };

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Boost priority temporarily so a busy system cannot starve final log draining on exit.
        try { _worker.Priority = ThreadPriority.Normal; } catch { }
        _queue.Close();
        if (IsWriter) return; // A sink ends the logging. The writer goes on until the queue is empty.
        try
        {
            // The buffers can hold more than three seconds of work: go on while they shrink, up to 30 seconds.
            if (Join(whileTheyShrink: true)) return;

            // The network may be what holds it up. What waits still goes to the file, and to the spool if there is one.
            _leaveNetwork.Cancel();
            Join(whileTheyShrink: false);
        }
        catch { }
    }

    private bool Join(bool whileTheyShrink)
    {
        long giveUpAt = Environment.TickCount64 + 30_000;
        Thread[] threads = [_worker, .. _senders.Select(sender => sender.Thread)];
        foreach (var thread in threads)
        {
            long left = long.MaxValue;
            while (!thread.Join(TimeSpan.FromSeconds(3)))
            {
                long now = _queue.Count + _senders.Sum(sender => (long)sender.Count);
                if ((whileTheyShrink && now >= left) || Environment.TickCount64 >= giveUpAt)
                    return false;
                left = now;
            }
        }
        return true;
    }
}
