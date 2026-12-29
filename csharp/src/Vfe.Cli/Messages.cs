using LogForge.StaticLogger;
using Vfe.Diagnostics;

namespace Vfe.Cli;

/// <summary>
/// Everything that the program itself says goes through LogForge. A sink prints the text of each record on stderr, in order
/// and unchanged. VELOSIM_LOG also sends the records, as LogForge's JSON lines, to a file or to a viewer.
/// </summary>
internal static class Messages
{
    // The sink runs inside the call that writes the record, so this is the ending of that record.
    [ThreadStatic] private static string? s_ending;

    private static bool s_open;

    // Only when there is something to say, because most runs are silent and start in a few milliseconds.
    private static void Open()
    {
        s_open = true;
        string? target = Environment.GetEnvironmentVariable("VELOSIM_LOG");
        if (!string.IsNullOrWhiteSpace(target))
            Log.Configure(config =>
            {
                config.Application = "vfe-cs";
                config.WhenFull = LogWhenFull.Wait; // Keep every diagnostic, even during a burst.
                config.MinimumLevel = StaticLogLevel.Info;
                if (target.StartsWith("tcp://", StringComparison.Ordinal)) config.TcpEndpoint = target["tcp://".Length..];
                else config.FilePath = target;
                // One file that keeps growing. LogForge would delete the oldest parts of a long log.
                config.MaxFileBytes = long.MaxValue;
                config.FileRetentionCount = 0;
            });
        Log.AddSink(static record => Console.Error.Write(record.Message + s_ending), LogSinkThread.Caller);
    }

    /// <summary>Writes what is still on its way to VELOSIM_LOG.</summary>
    public static void Close()
    {
        if (s_open) Log.Shutdown();
    }

    /// <summary>Prints <paramref name="text"/> and the end of the line.</summary>
    public static void Write(StaticLogLevel level, string text, params ReadOnlySpan<LogField> fields) =>
        Write(level, text, Environment.NewLine, null, fields);

    public static void Error(string text, params ReadOnlySpan<LogField> fields) => Write(StaticLogLevel.Error, text, fields);

    /// <summary>For text in Verilator's form, which ends its lines with LF on Windows too.</summary>
    public static void WriteLf(StaticLogLevel level, string text) => Write(level, text, "\n", null);

    /// <summary>A defect of this program. The log also gets the exception as a field of its own.</summary>
    public static void Defect(Exception exception) =>
        Write(StaticLogLevel.Fatal, $"error: internal error, please report this: {exception.GetType().Name}: {exception.Message}"
            + Environment.NewLine + exception.StackTrace, Environment.NewLine, exception);

    /// <summary>One record for each diagnostic.</summary>
    public static void Report(DiagnosticEngine engine, DiagnosticCollection diagnostics)
    {
        foreach (var report in engine.Report(diagnostics))
        {
            var level = report.Severity switch
            {
                DiagnosticSeverity.Fatal => StaticLogLevel.Fatal,
                DiagnosticSeverity.Error => StaticLogLevel.Error,
                DiagnosticSeverity.Warning => StaticLogLevel.Warn,
                _ => StaticLogLevel.Info,
            };
            WriteWhole(level, report.Text, ("Code", report.Diagnostic.Code.ToString()), ("File", report.File), ("Line", report.Line),
                ("Column", report.Column));
        }
    }

    /// <summary>For text that already has the end of its last line.</summary>
    public static void WriteWhole(StaticLogLevel level, string text, params ReadOnlySpan<LogField> fields)
    {
        string body = text.TrimEnd('\r', '\n');
        Write(level, body, text[body.Length..], null, fields);
    }

    /// <summary>The level of a message in Verilator's form.</summary>
    public static StaticLogLevel LevelOf(string text) =>
        text.StartsWith("%Error", StringComparison.Ordinal) ? StaticLogLevel.Error
        : text.StartsWith("%Warning", StringComparison.Ordinal) ? StaticLogLevel.Warn
        : StaticLogLevel.Info;

    private static void Write(StaticLogLevel level, string text, string ending, Exception? exception, params ReadOnlySpan<LogField> fields)
    {
        if (!s_open) Open();
        s_ending = ending;
        Log.LogEvent(level, text, exception, "vfe-cs", fields: fields);
    }
}
