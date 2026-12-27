using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace LogForge.StaticLogger.Internal;

internal readonly record struct DispatcherItem(string Ndjson, string? Pretty, ConsoleColor? Color, ManualResetEventSlim? FlushSignal = null);

internal sealed class BackgroundDispatcher : IDisposable
{
    private readonly LogConfig _config;
    private readonly Channel<DispatcherItem> _channel;
    private readonly CancellationTokenSource _cts = new();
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

    private TcpClient? _tcpClient;
    private StreamWriter? _tcpWriter;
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

    public bool Enqueue(string ndjsonLine, string? prettyLine = null, ConsoleColor? color = null) =>
        _channel.Writer.TryWrite(new DispatcherItem(ndjsonLine, prettyLine, color));

    public bool Flush(TimeSpan? timeout = null)
    {
        using var signal = new ManualResetEventSlim(false);
        var waitTime = timeout ?? TimeSpan.FromSeconds(5);
        var sentinel = new DispatcherItem(string.Empty, null, null, signal);
        if (!_channel.Writer.TryWrite(sentinel))
        {
            // Channel completed (shutting down); wait for worker to exit and flush.
            return _worker.Join(waitTime);
        }
        return signal.Wait(waitTime);
    }

    private void WorkerEntry()
    {
        try
        {
            ProcessAsync(_cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            FlushFileWriterLocked();
            CloseFileWriterLocked();
        }
    }

    private async Task ProcessAsync(CancellationToken ct)
    {
        int flushIntervalMs = Math.Max(10, _config.FlushIntervalMs);
        while (!ct.IsCancellationRequested)
        {
            bool hasItem = false;
            try
            {
                if (_channel.Reader.TryRead(out var first))
                {
                    await HandleItemAsync(first, ct).ConfigureAwait(false);
                    hasItem = true;
                }
                else
                {
                    // Flush buffered writes when idle before blocking.
                    FlushFileWriterIfNeeded(force: true);
                    if (!await _channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                        break;
                    continue;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Batch-drain queued items to amortize disk/network syscalls.
            if (hasItem)
            {
                int batch = 0;
                while (batch < 1024 && _channel.Reader.TryRead(out var next))
                {
                    await HandleItemAsync(next, ct).ConfigureAwait(false);
                    batch++;
                    if (Environment.TickCount64 - _lastFlushTicks >= flushIntervalMs)
                    {
                        FlushFileWriterIfNeeded(force: true);
                    }
                }
                FlushFileWriterIfNeeded(force: Environment.TickCount64 - _lastFlushTicks >= flushIntervalMs || _channel.Reader.Count == 0);
            }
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

        if (_config.ConsoleEnabled)
        {
            if (_config.ConsolePretty && item.Pretty is not null)
            {
                if (_config.ConsoleColorize && item.Color.HasValue)
                {
                    try
                    {
                        var prev = Console.ForegroundColor;
                        Console.ForegroundColor = item.Color.Value;
                        Console.Out.WriteLine(item.Pretty);
                        Console.ForegroundColor = prev;
                    }
                    catch
                    {
                        Console.Out.WriteLine(item.Pretty);
                    }
                }
                else
                {
                    Console.Out.WriteLine(item.Pretty);
                }
            }
            else
            {
                Console.Out.WriteLine(item.Ndjson);
            }
        }

        if (!string.IsNullOrWhiteSpace(_config.FilePath))
        {
            WriteToFile(item.Ndjson);
        }

        if (!string.IsNullOrWhiteSpace(_config.TcpEndpoint))
        {
            await WriteToTcpAsync(item.Ndjson, ct).ConfigureAwait(false);
        }

        if (_udpClient is not null && _udpEndPoint is not null)
        {
            try
            {
                var bytes = Encoding.UTF8.GetBytes(item.Ndjson + "\n");
                await _udpClient.SendAsync(bytes, bytes.Length, _udpEndPoint).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (_httpClient is not null && !string.IsNullOrWhiteSpace(_config.HttpEndpoint))
        {
            bool sent = false;
            try
            {
                using var content = new StringContent(item.Ndjson + "\n", Encoding.UTF8, "application/x-ndjson");
                using var resp = await _httpClient.PostAsync(_config.HttpEndpoint, content, ct).ConfigureAwait(false);
                sent = resp.IsSuccessStatusCode;
            }
            catch
            {
            }

            if (sent)
                await DrainSpoolToHttpAsync(ct).ConfigureAwait(false);
            else
                EnqueueSpool("http", item.Ndjson);
        }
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
                await _tcpWriter.WriteLineAsync(lines[sent]).ConfigureAwait(false);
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
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (_tcpClient is null || !_tcpClient.Connected || _tcpWriter is null)
                {
                    ResetTcp();
                    if (!TryParseHostPort(_config.TcpEndpoint!, out var host, out var port))
                        return;
                    _tcpClient = new TcpClient();
                    await _tcpClient.ConnectAsync(host, port, ct).ConfigureAwait(false);
                    _tcpWriter = new StreamWriter(_tcpClient.GetStream(), new UTF8Encoding(false), 4096, leaveOpen: true)
                    {
                        AutoFlush = true
                    };
                }

                await _tcpWriter.WriteLineAsync(line).ConfigureAwait(false);
                await DrainSpoolToTcpAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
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
        try
        {
            if (!_worker.Join(TimeSpan.FromSeconds(3)))
            {
                _cts.Cancel();
                _worker.Join(TimeSpan.FromSeconds(1));
            }
        }
        catch { }

        _cts.Cancel();
        ResetTcp();
        _udpClient?.Dispose();
        _httpClient?.Dispose();
        _cts.Dispose();
    }
}
