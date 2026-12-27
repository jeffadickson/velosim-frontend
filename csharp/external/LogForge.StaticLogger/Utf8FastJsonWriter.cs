using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LogForge.StaticLogger;

/// <summary>
/// Direct-to-UTF-8 NDJSON serializer using ArrayPool&lt;byte&gt;, Utf8JsonWriter, and IUtf8SpanFormattable
/// to avoid intermediate UTF-16 string/boxed formatting allocations on the enabled logging path.
/// </summary>
public static class Utf8FastJsonWriter
{
    public static void SerializeToUtf8(StaticLogRecord record, IBufferWriter<byte> writer)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(writer);

        using var jw = new Utf8JsonWriter(writer);
        jw.WriteStartObject();

        Span<byte> tsBuf = stackalloc byte[40];
        if (record.TimestampUtc.TryFormat(tsBuf, out int tsLen, "O", CultureInfo.InvariantCulture))
            jw.WriteString("timestampUtc", tsBuf[..tsLen]);
        else
            jw.WriteString("timestampUtc", record.TimestampUtc.ToString("O", CultureInfo.InvariantCulture));

        jw.WriteString("level", record.Level.ToString());
        jw.WriteString("logger", record.Logger);
        jw.WriteString("message", record.Message);

        if (record.Exception is not null)
            jw.WriteString("exception", record.Exception);
        if (record.RunId is not null)
            jw.WriteString("runId", record.RunId);
        jw.WriteString("machine", record.Machine);
        if (record.Application is not null)
            jw.WriteString("application", record.Application);
        jw.WriteNumber("processId", record.ProcessId);
        jw.WriteNumber("threadId", record.ThreadId);
        if (record.Stage is not null)
            jw.WriteString("stage", record.Stage);
        if (record.ElapsedMs.HasValue)
        {
            if (double.IsFinite(record.ElapsedMs.Value))
                jw.WriteNumber("elapsedMs", record.ElapsedMs.Value);
            else
                jw.WriteNull("elapsedMs");
        }

        if (record.Properties.Count > 0)
        {
            jw.WritePropertyName("properties");
            jw.WriteStartObject();
            foreach (var kv in record.Properties)
            {
                jw.WritePropertyName(kv.Key);
                WriteValue(jw, kv.Value);
            }
            jw.WriteEndObject();
        }

        if (record.Artifacts.Count > 0)
        {
            jw.WritePropertyName("artifacts");
            jw.WriteStartArray();
            foreach (var art in record.Artifacts)
            {
                jw.WriteStartObject();
                jw.WriteString("kind", art.Kind);
                jw.WriteString("path", art.Path);
                if (art.Label is not null) jw.WriteString("label", art.Label);
                if (art.MimeType is not null) jw.WriteString("mimeType", art.MimeType);
                jw.WriteEndObject();
            }
            jw.WriteEndArray();
        }

        jw.WriteEndObject();
        jw.Flush();
    }

    public static string SerializeToNdjsonLine(StaticLogRecord record)
    {
        var buffer = new PooledBufferWriter(1024);
        try
        {
            SerializeToUtf8(record, buffer);
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            buffer.Dispose();
        }
    }

    private static void WriteValue(Utf8JsonWriter jw, object? value)
    {
        switch (value)
        {
            case null:
                jw.WriteNullValue();
                break;
            case string s:
                jw.WriteStringValue(s);
                break;
            case bool b:
                jw.WriteBooleanValue(b);
                break;
            case int i:
                jw.WriteNumberValue(i);
                break;
            case long l:
                jw.WriteNumberValue(l);
                break;
            case double d:
                if (double.IsFinite(d)) jw.WriteNumberValue(d);
                else jw.WriteNullValue();
                break;
            case float f:
                if (float.IsFinite(f)) jw.WriteNumberValue(f);
                else jw.WriteNullValue();
                break;
            case decimal m:
                jw.WriteNumberValue(m);
                break;
            case StaticQuantity q:
                jw.WriteStartObject();
                jw.WriteNumber("version", q.Version);
                jw.WriteString("kind", q.Kind);
                if (double.IsFinite(q.SiValue)) jw.WriteNumber("siValue", q.SiValue);
                else jw.WriteNull("siValue");
                if (q.DisplayUnit is not null) jw.WriteString("displayUnit", q.DisplayUnit);
                if (q.StandardUncertainty.HasValue)
                {
                    if (double.IsFinite(q.StandardUncertainty.Value))
                        jw.WriteNumber("standardUncertainty", q.StandardUncertainty.Value);
                    else
                        jw.WriteNull("standardUncertainty");
                }
                if (q.Dimension is not null) jw.WriteString("dimension", q.Dimension);
                jw.WriteEndObject();
                break;
            case IUtf8SpanFormattable spanFormattable:
                Span<byte> buf = stackalloc byte[64];
                if (spanFormattable.TryFormat(buf, out int len, default, CultureInfo.InvariantCulture))
                    jw.WriteStringValue(buf[..len]);
                else
                    jw.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
            default:
                JsonSerializer.Serialize(jw, value, Log.SharedJsonOptions);
                break;
        }
    }

    internal sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer;
        private int _written;

        public PooledBufferWriter(int initialCapacity = 1024)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(256, initialCapacity));
        }

        public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

        public void Advance(int count) => _written += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_written);
        }

        private void EnsureCapacity(int sizeHint)
        {
            int need = Math.Max(sizeHint, 256);
            if (_buffer.Length - _written >= need) return;
            int nextSize = Math.Max(_buffer.Length * 2, _written + need);
            var next = ArrayPool<byte>.Shared.Rent(nextSize);
            Buffer.BlockCopy(_buffer, 0, next, 0, _written);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = next;
        }

        public void Dispose()
        {
            var buf = _buffer;
            _buffer = Array.Empty<byte>();
            if (buf.Length > 0)
                ArrayPool<byte>.Shared.Return(buf);
        }
    }
}
