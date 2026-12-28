using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace LogForge.StaticLogger.Internal;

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

/// <summary>
/// Takes finished lines to one viewer or server on a thread of its own, so that a slow one holds up neither the file nor
/// the other connections. It has a queue with the same limits as the writer's.
/// </summary>
internal abstract class NetworkSender
{
    private readonly object _gate = new();
    private readonly Queue<string> _lines = new();
    private readonly string _kind;
    private readonly CancellationToken _leaveNetwork;
    private long _bytes;
    private long _dropped;
    private bool _busy;
    private bool _closed;

    protected LogConfig Config { get; }
    public Thread Thread { get; }
    public long DroppedCount => Interlocked.Read(ref _dropped);

    public int Count
    {
        get { lock (_gate) return _lines.Count; }
    }

    protected NetworkSender(string kind, LogConfig config, CancellationToken leaveNetwork)
    {
        _kind = kind;
        Config = config;
        _leaveNetwork = leaveNetwork;
        Thread = new Thread(Run) { Name = $"LogForge-Sender-{kind}", IsBackground = true };
    }

    /// <summary>After <paramref name="ct"/> is cancelled, a line goes to the spool only.</summary>
    protected abstract Task SendAsync(string line, CancellationToken ct);

    protected abstract void Disconnect();

    /// <summary>With <see cref="LogWhenFull.Wait"/> the writer waits here, and so in the end does the program.</summary>
    public void Add(string line)
    {
        lock (_gate)
        {
            while (!_closed && IsFull(SizeOf(line)))
            {
                if (Config.WhenFull == LogWhenFull.Wait)
                {
                    Monitor.Wait(_gate);
                    continue;
                }
                _bytes -= SizeOf(_lines.Dequeue());
                Interlocked.Increment(ref _dropped);
            }
            if (_closed) return;
            _bytes += SizeOf(line);
            _lines.Enqueue(line);
            if (_lines.Count == 1) Monitor.PulseAll(_gate);
        }
    }

    public bool Flush(TimeSpan timeout)
    {
        long until = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        lock (_gate)
        {
            while (_busy || _lines.Count > 0)
            {
                long left = until - Environment.TickCount64;
                if (left <= 0) return false;
                Monitor.Wait(_gate, (int)Math.Min(left, int.MaxValue));
            }
            return true;
        }
    }

    /// <summary>The thread still sends what waits, and then ends.</summary>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
            Monitor.PulseAll(_gate);
        }
    }

    private void Run()
    {
        while (true)
        {
            string? line;
            lock (_gate)
            {
                _busy = false;
                if (_lines.Count == 0) Monitor.PulseAll(_gate);
                while (_lines.Count == 0 && !_closed) Monitor.Wait(_gate);
                if (!_lines.TryDequeue(out line)) break;
                _bytes -= SizeOf(line);
                _busy = true;
                if (Config.WhenFull == LogWhenFull.Wait) Monitor.PulseAll(_gate);
            }
            try { SendAsync(line, _leaveNetwork).GetAwaiter().GetResult(); }
            catch { }
        }
        Disconnect();
    }

    private bool IsFull(long moreBytes) =>
        _lines.Count >= Math.Max(64, Config.QueueCapacity) || (_lines.Count > 0 && _bytes + moreBytes > Config.QueueMaxBytes);

    private static long SizeOf(string line) => 2L * line.Length;

    protected void KeepInSpool(string line)
    {
        var dir = Config.SpoolDirectory;
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            Directory.CreateDirectory(dir);
            var spoolPath = Path.Combine(dir, $"logforge-spool-{_kind}.ndjson");
            var payload = line + "\n";
            long payloadBytes = Encoding.UTF8.GetByteCount(payload);
            long maxBytes = Config.MaxSpoolBytes > 0 ? Config.MaxSpoolBytes : 16 * 1024 * 1024;
            long existing = File.Exists(spoolPath) ? new FileInfo(spoolPath).Length : 0;
            if (existing + payloadBytes > maxBytes)
                return;
            File.AppendAllText(spoolPath, payload, Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>Sends what was kept while the connection was gone. What fails is kept again.</summary>
    protected async Task SendSpoolAsync(Func<string, Task> send)
    {
        if (string.IsNullOrWhiteSpace(Config.SpoolDirectory)) return;
        string spoolPath = Path.Combine(Config.SpoolDirectory, $"logforge-spool-{_kind}.ndjson");
        if (!File.Exists(spoolPath)) return;
        var lines = Array.FindAll(File.ReadAllLines(spoolPath, Encoding.UTF8), line => !string.IsNullOrWhiteSpace(line));
        try { File.Delete(spoolPath); } catch { }
        int sent = 0;
        try
        {
            for (; sent < lines.Length; sent++) await send(lines[sent]).ConfigureAwait(false);
        }
        catch
        {
            foreach (var line in lines[sent..]) KeepInSpool(line);
        }
    }
}

internal sealed class TcpSender : NetworkSender
{
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(3);

    private TcpClient? _tcpClient;
    private StreamWriter? _tcpWriter;
    private ConnectPause _tcpPause;

    public TcpSender(LogConfig config, CancellationToken leaveNetwork) : base("tcp", config, leaveNetwork) => Thread.Start();

    protected override void Disconnect() => ResetTcp();

    protected override async Task SendAsync(string line, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2 && !ct.IsCancellationRequested; attempt++)
        {
            try
            {
                if (_tcpClient is null || !_tcpClient.Connected || _tcpWriter is null)
                {
                    ResetTcp();
                    if (!_tcpPause.IsOver) break;
                    if (!NetworkAddress.TryParse(Config.TcpEndpoint!, out var host, out var port))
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
                await SendSpoolAsync(kept => _tcpWriter.WriteLineAsync(kept.AsMemory(), ct)).ConfigureAwait(false);
                return;
            }
            catch
            {
                ResetTcp();
            }
        }
        KeepInSpool(line);
    }

    private void ResetTcp()
    {
        // The connection first: the writer would otherwise wait until the viewer takes the rest.
        try { _tcpClient?.Dispose(); } catch { }
        try { _tcpWriter?.Dispose(); } catch { }
        _tcpWriter = null;
        _tcpClient = null;
    }
}

internal sealed class HttpSender : NetworkSender
{
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(5) };
    private ConnectPause _httpPause;

    public HttpSender(LogConfig config, CancellationToken leaveNetwork) : base("http", config, leaveNetwork) => Thread.Start();

    protected override void Disconnect() => _httpClient.Dispose();

    protected override async Task SendAsync(string line, CancellationToken ct)
    {
        bool sent = false;
        long startedAt = Environment.TickCount64;
        if (_httpPause.IsOver && !ct.IsCancellationRequested) try
        {
            sent = await PostAsync(line, ct).ConfigureAwait(false);
        }
        catch
        {
            _httpPause.AttemptFailed(startedAt);
        }

        if (!sent)
        {
            KeepInSpool(line);
            return;
        }
        await SendSpoolAsync(async kept =>
        {
            if (!await PostAsync(kept, ct).ConfigureAwait(false)) throw new HttpRequestException("The server refused a line from the spool");
        }).ConfigureAwait(false);
    }

    private async Task<bool> PostAsync(string line, CancellationToken ct)
    {
        using var content = new StringContent(line + "\n", Encoding.UTF8, "application/x-ndjson");
        using var resp = await _httpClient.PostAsync(Config.HttpEndpoint, content, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }
}

internal sealed class UdpSender : NetworkSender
{
    private readonly UdpClient _udpClient = new();
    private readonly IPEndPoint? _udpEndPoint;

    public UdpSender(LogConfig config, CancellationToken leaveNetwork) : base("udp", config, leaveNetwork)
    {
        if (NetworkAddress.TryParse(config.UdpEndpoint!, out var host, out var port)) _udpEndPoint = NetworkAddress.Resolve(host, port);
        Thread.Start();
    }

    protected override void Disconnect() => _udpClient.Dispose();

    protected override async Task SendAsync(string line, CancellationToken ct)
    {
        if (_udpEndPoint is null) return;
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _udpClient.SendAsync(bytes, bytes.Length, _udpEndPoint).ConfigureAwait(false);
    }
}

internal static class NetworkAddress
{
    public static bool TryParse(string endpoint, out string host, out int port)
    {
        host = "127.0.0.1";
        port = 0;
        int idx = endpoint.LastIndexOf(':');
        if (idx <= 0 || idx >= endpoint.Length - 1) return false;
        host = endpoint[..idx].Trim();
        return int.TryParse(endpoint[(idx + 1)..], out port) && port > 0;
    }

    public static IPEndPoint Resolve(string host, int port)
    {
        if (IPAddress.TryParse(host, out var ip))
            return new IPEndPoint(ip, port);
        var addrs = Dns.GetHostAddresses(host);
        var ipv4 = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs[0];
        return new IPEndPoint(ipv4, port);
    }
}
