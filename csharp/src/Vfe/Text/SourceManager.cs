using System.Runtime.CompilerServices;
using RailwayForge;
using Vfe.Diagnostics;

namespace Vfe.Text;

public readonly record struct SourceBuffer(string Data, BufferID Id);

public sealed record LineDirectiveInfo(int LineInFile, int LineOfDirective, string Name, byte Level);

public sealed record InvalidBufferInfo
{
    public static readonly InvalidBufferInfo Instance = new();
}

public sealed class FileBufferInfo(
    string name,
    string? directory,
    string data,
    SourceLocation includeLoc)
{
    private int[]? _lineOffsets;

    public string Name { get; } = name;
    public string? Directory { get; } = directory;
    public string Data { get; } = data;
    public int[] LineOffsets => _lineOffsets ??= SourceManager.ComputeLineOffsets(Data);
    public List<LineDirectiveInfo> LineDirectives { get; } = [];
    public SourceLocation IncludeLoc { get; } = includeLoc;
}

public sealed record ExpansionBufferInfo(
    SourceLocation OriginalLoc,
    SourceRange ExpansionRange,
    string MacroName,
    bool IsFromArg);

/// <summary>C# 15 union representing a buffer table entry in SourceManager.</summary>
public union BufferEntry(InvalidBufferInfo, FileBufferInfo, ExpansionBufferInfo);

/// <summary>Manages source buffers, include search paths, lazy line/column lookups, and expansion locations.</summary>
public sealed class SourceManager
{
    private readonly List<BufferEntry> _buffers = [with(capacity: 16), InvalidBufferInfo.Instance];
    private readonly List<string> _includeDirs = [];
    private readonly List<string> _systemIncludeDirs = [];
    private readonly Dictionary<string, string> _fileCache = [with(StringComparer.Ordinal)];
    private bool _hasMacros;
    private bool _hasIncludes;
    private int _totalSourceLength;

    public bool HasMacros => _hasMacros;
    public bool HasIncludes => _hasIncludes;
    public bool HasExpansions => _hasMacros || _hasIncludes;
    public int TotalSourceLength => _totalSourceLength;

    /// <summary>Canonical paths of every source file and transitively included header read so far.</summary>
    public IReadOnlyCollection<string> LoadedFilePaths => _fileCache.Keys;

    /// <summary>True when the text of some loaded file contains <paramref name="text"/>.</summary>
    public bool AnySourceContains(string text)
    {
        foreach (var entry in _buffers)
            if (entry is FileBufferInfo file && file.Data.Contains(text, StringComparison.Ordinal)) return true;
        return false;
    }

    public void AddUserDirectory(string path) => _includeDirs.Add(path);
    public void AddSystemDirectory(string path) => _systemIncludeDirs.Add(path);

    public SourceBuffer AssignText(string text) => AssignTextWithName("<source>", text);

    public SourceBuffer AssignTextWithName(string name, string text) =>
        AssignBufferInternal(name, null, text, SourceLocation.NoLocation);

    /// <summary>Reads a source file as a zero-boxing <see cref="Result{T, TError}"/> without throwing on I/O failure.</summary>
    public Result<SourceBuffer, VfeError> TryReadSource(string path)
    {
        return Result.Try(
            () =>
            {
                string canon = Path.GetFullPath(path);
                if (!_fileCache.TryGetValue(canon, out string? content))
                {
                    content = ReadAllTextShared(path);
                    _fileCache[canon] = content;
                }
                return AssignBufferInternal(path, Path.GetDirectoryName(canon), content, SourceLocation.NoLocation);
            },
            ex => (VfeError)new VfeError.SourceRead(path, ex.Message, ex.GetType().Name));
    }

    /// <summary>Reads a file with full sharing (read/write/delete) so concurrent readers and AV scanners never cause sharing violations.</summary>
    private static string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs, new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: true);
        try { return sr.ReadToEnd(); }
        catch (System.Text.DecoderFallbackException)
        {
            // Not UTF-8, such as Latin-1. The bytes of its strings are kept.
            fs.Position = 0;
            var bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
            return TextBytes.Read(bytes);
        }
    }

    public SourceBuffer ReadSource(string path) =>
        TryReadSource(path).OrThrow(e => new IOException(e.Message));

    /// <summary>Resolves and reads an <c>`include</c> header as a zero-boxing <see cref="Result{T, TError}"/>.</summary>
    public Result<SourceBuffer, VfeError> TryReadHeader(string path, SourceLocation includedFrom, bool isSystemPath)
    {
        string? resolved = null;
        if (Path.IsPathRooted(path) && File.Exists(path))
        {
            resolved = path;
        }
        else
        {
            if (!isSystemPath)
            {
                var orig = GetFullyOriginalLoc(includedFrom);
                if (GetEntry(orig.Buffer) is FileBufferInfo fi && fi.Directory is not null)
                {
                    string candidate = Path.Combine(fi.Directory, path);
                    if (File.Exists(candidate))
                        resolved = candidate;
                }
                if (resolved is null)
                {
                    foreach (string dir in _includeDirs)
                    {
                        string candidate = Path.Combine(dir, path);
                        if (File.Exists(candidate))
                        {
                            resolved = candidate;
                            break;
                        }
                    }
                }
            }
            if (resolved is null)
            {
                foreach (string dir in _systemIncludeDirs)
                {
                    string candidate = Path.Combine(dir, path);
                    if (File.Exists(candidate))
                    {
                        resolved = candidate;
                        break;
                    }
                }
            }
            if (resolved is null && File.Exists(path))
                resolved = path;
        }

        if (resolved is null)
            return new VfeError.IncludeNotFound(path, $"Could not find include file '{path}'");

        return Result.Try(
            () =>
            {
                string canon = Path.GetFullPath(resolved);
                if (!_fileCache.TryGetValue(canon, out string? content))
                {
                    content = ReadAllTextShared(resolved);
                    _fileCache[canon] = content;
                }
                return AssignBufferInternal(resolved, Path.GetDirectoryName(canon), content, includedFrom);
            },
            ex => (VfeError)new VfeError.SourceRead(resolved, ex.Message, ex.GetType().Name));
    }

    public SourceBuffer ReadHeader(string path, SourceLocation includedFrom, bool isSystemPath) =>
        TryReadHeader(path, includedFrom, isSystemPath).OrThrow(e => e switch
        {
            VfeError.IncludeNotFound inc => new FileNotFoundException(inc.Message, inc.IncludePath),
            _ => new IOException(e.Message),
        });

    private SourceBuffer AssignBufferInternal(string name, string? directory, string data, SourceLocation includeLoc)
    {
        var id = new BufferID((uint)_buffers.Count);
        if (includeLoc.Valid)
            _hasIncludes = true;
        _totalSourceLength += data.Length;
        _buffers.Add(new FileBufferInfo(name, directory, data, includeLoc));
        return new SourceBuffer(data, id);
    }

    public BufferID CreateExpansionSource(
        SourceLocation originalLoc,
        SourceRange expansionRange,
        string macroName,
        bool isFromArg)
    {
        _hasMacros = true;
        var id = new BufferID((uint)_buffers.Count);
        _buffers.Add(new ExpansionBufferInfo(originalLoc, expansionRange, macroName, isFromArg));
        return id;
    }

    public void AddLineDirective(SourceLocation loc, int lineNum, string name, byte level)
    {
        int rawLine = GetRawLineNumber(loc);
        if (GetEntry(loc.Buffer) is FileBufferInfo fi)
            fi.LineDirectives.Add(new LineDirectiveInfo(lineNum, rawLine, name, level));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public BufferEntry GetEntry(BufferID id) =>
        (int)id.Id < _buffers.Count ? _buffers[(int)id.Id] : InvalidBufferInfo.Instance;

    public string? GetSourceText(BufferID buffer) => GetEntry(buffer) switch
    {
        FileBufferInfo fi => fi.Data,
        ExpansionBufferInfo => null,
        InvalidBufferInfo => null,
    };

    public string GetRawFileName(BufferID buffer) => GetEntry(buffer) switch
    {
        FileBufferInfo fi => fi.Name,
        ExpansionBufferInfo => "<macro>",
        InvalidBufferInfo => "<unknown>",
    };

    public string GetFileName(SourceLocation loc)
    {
        var orig = GetFullyExpandedLoc(loc);
        if (GetEntry(orig.Buffer) is FileBufferInfo fi)
        {
            int rawLine = ComputeLineNumber(fi.LineOffsets, orig.Offset);
            for (int i = fi.LineDirectives.Count - 1; i >= 0; i--)
            {
                var ld = fi.LineDirectives[i];
                if (ld.LineOfDirective < rawLine && ld.Name.Length > 0)
                    return ld.Name;
            }
            return fi.Name;
        }
        return "<unknown>";
    }

    public int GetRawLineNumber(SourceLocation loc) =>
        GetEntry(loc.Buffer) is FileBufferInfo fi ? ComputeLineNumber(fi.LineOffsets, loc.Offset) : 0;

    public int GetLineNumber(SourceLocation loc)
    {
        var orig = GetFullyExpandedLoc(loc);
        if (GetEntry(orig.Buffer) is FileBufferInfo fi)
        {
            int rawLine = ComputeLineNumber(fi.LineOffsets, orig.Offset);
            for (int i = fi.LineDirectives.Count - 1; i >= 0; i--)
            {
                var ld = fi.LineDirectives[i];
                if (ld.LineOfDirective < rawLine)
                    return ld.LineInFile + (rawLine - ld.LineOfDirective - 1);
            }
            return rawLine;
        }
        return 0;
    }

    public int GetColumnNumber(SourceLocation loc)
    {
        var orig = GetFullyExpandedLoc(loc);
        if (GetEntry(orig.Buffer) is FileBufferInfo fi)
        {
            int line = ComputeLineNumber(fi.LineOffsets, orig.Offset);
            if (line > 0 && line <= fi.LineOffsets.Length)
                return Math.Max(0, orig.Offset - fi.LineOffsets[line - 1]) + 1;
        }
        return 0;
    }

    public string? GetLineText(SourceLocation loc)
    {
        var orig = GetFullyExpandedLoc(loc);
        if (GetEntry(orig.Buffer) is FileBufferInfo fi)
        {
            int line = ComputeLineNumber(fi.LineOffsets, orig.Offset);
            if (line > 0 && line <= fi.LineOffsets.Length)
            {
                int start = fi.LineOffsets[line - 1];
                int end = line < fi.LineOffsets.Length ? fi.LineOffsets[line] : fi.Data.Length;
                return fi.Data[start..end].TrimEnd('\r', '\n');
            }
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsFileLoc(SourceLocation loc) => GetEntry(loc.Buffer) is FileBufferInfo;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsMacroLoc(SourceLocation loc) => _hasMacros && GetEntry(loc.Buffer) is ExpansionBufferInfo;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsIncludedFileLoc(SourceLocation loc) => _hasIncludes && GetEntry(loc.Buffer) is FileBufferInfo fi && fi.IncludeLoc.Valid;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsPreprocessedLoc(SourceLocation loc) => (_hasMacros || _hasIncludes) && (IsMacroLoc(loc) || IsIncludedFileLoc(loc));

    public SourceLocation GetOriginalLoc(SourceLocation loc) => GetEntry(loc.Buffer) switch
    {
        ExpansionBufferInfo e => e.OriginalLoc.Add(loc.Offset),
        FileBufferInfo => loc,
        InvalidBufferInfo => loc,
    };

    public SourceLocation GetExpansionLoc(SourceLocation loc) => GetEntry(loc.Buffer) switch
    {
        ExpansionBufferInfo e => e.ExpansionRange.Start,
        FileBufferInfo => loc,
        InvalidBufferInfo => loc,
    };

    public SourceLocation GetFullyOriginalLoc(SourceLocation loc)
    {
        if (!_hasMacros) return loc;
        while (IsMacroLoc(loc))
            loc = GetOriginalLoc(loc);
        return loc;
    }

    public SourceLocation GetFullyExpandedLoc(SourceLocation loc)
    {
        if (!_hasMacros) return loc;
        while (IsMacroLoc(loc))
            loc = GetExpansionLoc(loc);
        return loc;
    }

    internal static int[] ComputeLineOffsets(string text)
    {
        List<int> offsets = [with(capacity: Math.Max(64, text.Length / 32)), 0];
        for (int i = 0; i < text.Length;)
        {
            if (text[i] == '\n')
            {
                i++;
                offsets.Add(i);
            }
            else if (text[i] == '\r')
            {
                i += (i + 1 < text.Length && text[i + 1] == '\n') ? 2 : 1;
                offsets.Add(i);
            }
            else
            {
                i++;
            }
        }
        return [.. offsets];
    }

    private static int ComputeLineNumber(int[] offsets, int offset)
    {
        int idx = Array.BinarySearch(offsets, offset);
        return idx >= 0 ? idx + 1 : ~idx;
    }
}

/// <summary>C# 15 extension indexer allowing `sourceManager[bufferId]` lookup.</summary>
public static class SourceManagerExtensions
{
    extension(SourceManager sm)
    {
        public string? this[BufferID id] => sm.GetSourceText(id);
    }
}
