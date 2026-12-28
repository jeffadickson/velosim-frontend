using System.Collections.Immutable;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace LogForge.StaticLogger.Internal;

/// <summary>
/// What a logging call leaves for the writer thread, which completes it and turns it into text. Nothing in it changes
/// after the call. <see cref="Done"/> is set for a record that was already completed in the caller.
/// </summary>
internal sealed record PendingRecord(
    LogConfig Config,
    DateTimeOffset TimestampUtc,
    StaticLogLevel Level,
    string Logger,
    string Message,
    string? Exception,
    string? RunId,
    string? Stage,
    double? ElapsedMs,
    int ThreadId,
    KeyValuePair<string, object?>[] Globals,
    ImmutableStack<IReadOnlyDictionary<string, object?>>? Scopes,
    LogField[] Fields,
    IReadOnlyList<StaticLogArtifact>? Artifacts)
{
    public StaticLogRecord? Done { get; }

    public PendingRecord(StaticLogRecord done)
        : this(null!, done.TimestampUtc, done.Level, done.Logger, done.Message, null, null, null, null, done.ThreadId, [], null, [], null) =>
        Done = done;
}

internal readonly record struct DispatcherItem(PendingRecord? Record, ManualResetEventSlim? FlushSignal = null);

/// <summary>
/// Leaves a viewer alone for a while after a failed attempt that took long. Windows needs two seconds to report a refused connection,
/// and one attempt per record would hold up the file and the shutdown.
/// </summary>
internal struct ConnectPause
{
    private const long SlowMs = 100;
    private const long PauseMs = 5_000;
    private long _until;

    public readonly bool IsOver => Environment.TickCount64 >= _until;

    public void AttemptFailed(long startedAt)
    {
        long now = Environment.TickCount64;
        if (now - startedAt >= SlowMs) _until = now + PauseMs;
    }
}

internal sealed class BackgroundDispatcher : IDisposable
{
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(3);

    private const int CollectMs = 10;

    private readonly LogConfig _config;
    private readonly Channel<DispatcherItem> _channel;
    // Ends waiting for the network, never the writing to the file.
    private readonly CancellationTokenSource _leaveNetwork = new();
    private readonly Thread _worker;
    private readonly HttpClient? _httpClient;
    private readonly object _fileGate = new();
    private readonly object _spoolGate = new();
    private int _rotateSeq;
    private long _lastFileBucket;
    private long _droppedCount;
    private FileStream? _fileStream;
    private StreamWriter? _fileWriter;
    private long _currentFileBytes;
    private bool _fileDirty;
    private long _lastFlushTicks;
    private int _disposed;
    private readonly Lock _priorityGate = new();
    private int _waitingFlushes;
    private readonly ManualResetEventSlim _hurry = new(false);

    private TcpClient? _tcpClient;
    private StreamWriter? _tcpWriter;
    private ConnectPause _tcpPause;
    private ConnectPause _httpPause;
    private UdpClient? _udpClient;
    private IPEndPoint? _udpEndPoint;

    public long DroppedCount => Interlocked.Read(ref _droppedCount);
    internal int WorkerManagedThreadId => _worker.ManagedThreadId;
    internal ThreadPriority WorkerThreadPriority { get; }

    public BackgroundDispatcher(LogConfig config)
    {
        _config = config;
        _lastFileBucket = RollBucket(DateTime.UtcNow, config.RollInterval);
        _lastFlushTicks = Environment.TickCount64;
        int capacity = Math.Max(64, config.QueueCapacity);
        _channel = Channel.CreateBounded<DispatcherItem>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            },
            itemDropped: dropped =>
            {
                if (dropped.FlushSignal is null)
                    Interlocked.Increment(ref _droppedCount);
            });

        if (!string.IsNullOrWhiteSpace(config.HttpEndpoint))
        {
            _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        }

        if (!string.IsNullOrWhiteSpace(config.UdpEndpoint) && TryParseHostPort(config.UdpEndpoint, out var uHost, out var uPort))
        {
            _udpClient = new UdpClient();
            _udpEndPoint = ResolveEndPoint(uHost, uPort);
        }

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

    /// <summary>Hands a record to the writer thread. Nothing in it may change afterwards.</summary>
    public bool Enqueue(PendingRecord record)
    {
        bool taken = _channel.Writer.TryWrite(new DispatcherItem(record));
        if (record.Level >= StaticLogLevel.Error && !_hurry.IsSet) _hurry.Set();
        return taken;
    }

    public bool Flush(TimeSpan? timeout = null)
    {
        using var signal = new ManualResetEventSlim(false);
        var waitTime = timeout ?? TimeSpan.FromSeconds(5);
        ChangeWaitingFlushes(+1);
        try
        {
            if (!_channel.Writer.TryWrite(new DispatcherItem(null, signal)))
            {
                // Channel completed (shutting down); wait for worker to exit and flush.
                return _worker.Join(waitTime);
            }
            _hurry.Set();
            return signal.Wait(waitTime);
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
            Process(_leaveNetwork.Token);
        }
        finally
        {
            // Only this thread closes what it writes to: Dispose may give up waiting while it is still busy.
            FlushFileWriterLocked();
            CloseFileWriterLocked();
            ResetTcp();
            _udpClient?.Dispose();
            _httpClient?.Dispose();
        }
    }

    // Blocks instead of awaiting: a continuation would leave this thread, and its priority, for the thread pool.
    // Ends when Dispose has closed the channel and it is empty.
    private void Process(CancellationToken ct)
    {
        int flushIntervalMs = Math.Max(10, _config.FlushIntervalMs);
        while (true)
        {
            if (!_channel.Reader.TryRead(out var item))
            {
                // Flush buffered writes when idle before blocking.
                FlushFileWriterIfNeeded(force: true);
                if (!_channel.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                    break;
                // Collect what follows, so that a burst doesn't wake this thread for every record.
                _hurry.Wait(CollectMs);
                _hurry.Reset();
                continue;
            }

            // Batch-drain queued items to amortize disk/network syscalls.
            int batch = 0;
            do
            {
                HandleItemAsync(item, ct).GetAwaiter().GetResult();
                if (Environment.TickCount64 - _lastFlushTicks >= flushIntervalMs)
                    FlushFileWriterIfNeeded(force: true);
            }
            while (++batch <= 1024 && _channel.Reader.TryRead(out item));
        }
    }

    private async Task HandleItemAsync(DispatcherItem item, CancellationToken ct)
    {
        if (item.FlushSignal is not null)
        {
            FlushFileWriterIfNeeded(force: true);
            item.FlushSignal.Set();
            return;
        }

        StaticLogRecord record;
        string ndjson;
        try
        {
            record = item.Record!.Done ?? Log.Complete(item.Record, []);
            ndjson = Utf8FastJsonWriter.SerializeToNdjsonLine(record);
        }
        catch
        {
            // A value that can't be written costs its own record, not the writer thread.
            Interlocked.Increment(ref _droppedCount);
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

        if (!string.IsNullOrWhiteSpace(_config.TcpEndpoint))
        {
            await WriteToTcpAsync(ndjson, ct).ConfigureAwait(false);
        }

        if (_udpClient is not null && _udpEndPoint is not null)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(ndjson + "\n");
                await _udpClient.SendAsync(bytes, bytes.Length, _udpEndPoint).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (_httpClient is not null && !string.IsNullOrWhiteSpace(_config.HttpEndpoint))
        {
            bool sent = false;
            long startedAt = Environment.TickCount64;
            if (_httpPause.IsOver) try
            {
                using var content = new StringContent(ndjson + "\n", Encoding.UTF8, "application/x-ndjson");
                using var resp = await _httpClient.PostAsync(_config.HttpEndpoint, content, ct).ConfigureAwait(false);
                sent = resp.IsSuccessStatusCode;
            }
            catch
            {
                _httpPause.AttemptFailed(startedAt);
            }

            if (sent)
                await DrainSpoolToHttpAsync(ct).ConfigureAwait(false);
            else
                EnqueueSpool("http", ndjson);
        }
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

    private void EnqueueSpool(string kind, string line)
    {
        var dir = _config.SpoolDirectory;
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            lock (_spoolGate)
            {
                Directory.CreateDirectory(dir);
                var spoolPath = Path.Combine(dir, $"logforge-spool-{kind}.ndjson");
                var payload = line + "\n";
                long payloadBytes = Encoding.UTF8.GetByteCount(payload);
                long maxBytes = _config.MaxSpoolBytes > 0 ? _config.MaxSpoolBytes : 16 * 1024 * 1024;
                long existing = File.Exists(spoolPath) ? new FileInfo(spoolPath).Length : 0;
                if (existing + payloadBytes > maxBytes)
                    return;
                File.AppendAllText(spoolPath, payload, Encoding.UTF8);
            }
        }
        catch { }
    }

    private async Task DrainSpoolToTcpAsync(CancellationToken ct)
    {
        var dir = _config.SpoolDirectory;
        if (string.IsNullOrWhiteSpace(dir) || _tcpWriter is null) return;
        string[] lines;
        string spoolPath = Path.Combine(dir, "logforge-spool-tcp.ndjson");
        lock (_spoolGate)
        {
            if (!File.Exists(spoolPath)) return;
            lines = File.ReadAllLines(spoolPath, Encoding.UTF8);
            try { File.Delete(spoolPath); } catch { }
        }
        int sent = 0;
        try
        {
            for (; sent < lines.Length; sent++)
            {
                if (string.IsNullOrWhiteSpace(lines[sent])) continue;
                await _tcpWriter.WriteLineAsync(lines[sent].AsMemory(), ct).ConfigureAwait(false);
            }
        }
        catch
        {
            for (int i = sent; i < lines.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(lines[i]))
                    EnqueueSpool("tcp", lines[i]);
            }
        }
    }

    private async Task DrainSpoolToHttpAsync(CancellationToken ct)
    {
        var dir = _config.SpoolDirectory;
        if (string.IsNullOrWhiteSpace(dir) || _httpClient is null || string.IsNullOrWhiteSpace(_config.HttpEndpoint)) return;
        string[] lines;
        string spoolPath = Path.Combine(dir, "logforge-spool-http.ndjson");
        lock (_spoolGate)
        {
            if (!File.Exists(spoolPath)) return;
            lines = File.ReadAllLines(spoolPath, Encoding.UTF8);
            try { File.Delete(spoolPath); } catch { }
        }
        int sent = 0;
        try
        {
            for (; sent < lines.Length; sent++)
            {
                if (string.IsNullOrWhiteSpace(lines[sent])) continue;
                using var content = new StringContent(lines[sent] + "\n", Encoding.UTF8, "application/x-ndjson");
                using var resp = await _httpClient.PostAsync(_config.HttpEndpoint, content, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Spool drain HTTP {(int)resp.StatusCode}");
            }
        }
        catch
        {
            for (int i = sent; i < lines.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(lines[i]))
                    EnqueueSpool("http", lines[i]);
            }
        }
    }

    private async Task WriteToTcpAsync(string line, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                if (_tcpClient is null || !_tcpClient.Connected || _tcpWriter is null)
                {
                    ResetTcp();
                    if (!_tcpPause.IsOver) break;
                    if (!TryParseHostPort(_config.TcpEndpoint!, out var host, out var port))
                        return;
                    _tcpClient = new TcpClient();
                    long startedAt = Environment.TickCount64;
                    try
                    {
                        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        limit.CancelAfter(ConnectLimit);
                        await _tcpClient.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        _tcpPause.AttemptFailed(startedAt);
                        throw;
                    }
                    _tcpWriter = new StreamWriter(_tcpClient.GetStream(), new UTF8Encoding(false), 4096, leaveOpen: true)
                    {
                        AutoFlush = true
                    };
                }

                await _tcpWriter.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
                await DrainSpoolToTcpAsync(ct).ConfigureAwait(false);
                return;
            }
            catch
            {
                ResetTcp();
            }
        }
        EnqueueSpool("tcp", line);
    }

    private void ResetTcp()
    {
        try { _tcpWriter?.Dispose(); } catch { }
        try { _tcpClient?.Dispose(); } catch { }
        _tcpWriter = null;
        _tcpClient = null;
    }

    private static bool TryParseHostPort(string endpoint, out string host, out int port)
    {
        host = "127.0.0.1";
        port = 0;
        int idx = endpoint.LastIndexOf(':');
        if (idx <= 0 || idx >= endpoint.Length - 1) return false;
        host = endpoint[..idx].Trim();
        return int.TryParse(endpoint[(idx + 1)..], out port) && port > 0;
    }

    private static IPEndPoint ResolveEndPoint(string host, int port)
    {
        if (IPAddress.TryParse(host, out var ip))
            return new IPEndPoint(ip, port);
        var addrs = Dns.GetHostAddresses(host);
        var ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs[0];
        return new IPEndPoint(ipv4, port);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Boost priority temporarily so a busy system cannot starve final log draining on exit.
        try { _worker.Priority = ThreadPriority.Normal; } catch { }
        _channel.Writer.TryComplete();
        _hurry.Set();
        try
        {
            // The buffer can hold more than three seconds of work: go on while it shrinks, up to 30 seconds.
            if (JoinWorker(whileItShrinks: true)) return;

            // The network may be what holds it up. What waits still goes to the file, and to the spool if there is one.
            _leaveNetwork.Cancel();
            JoinWorker(whileItShrinks: false);
        }
        catch { }
    }

    private bool JoinWorker(bool whileItShrinks)
    {
        long giveUpAt = Environment.TickCount64 + 30_000;
        int left = int.MaxValue;
        while (!_worker.Join(TimeSpan.FromSeconds(3)))
        {
            int now = _channel.Reader.Count;
            if ((whileItShrinks && now >= left) || Environment.TickCount64 >= giveUpAt)
                return false;
            left = now;
        }
        return true;
    }
}
