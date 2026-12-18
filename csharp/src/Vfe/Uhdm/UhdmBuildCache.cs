using System.Security.Cryptography;
using System.Text;
using Vfe.Parsing;

namespace Vfe.Uhdm;

/// <summary>One hashed input (source or transitively included header) recorded in a cache manifest.</summary>
public readonly record struct UhdmCacheDep(string Path, long Size, long MtimeTicks, string Sha256);

/// <summary>Everything besides file contents that influences the generated UHDM.</summary>
public sealed record UhdmCacheKey(
    string TopModule,
    LanguageVersion LanguageVersion,
    bool SingleUnit,
    IReadOnlyList<string> InputFiles,
    IReadOnlyList<string> IncludeDirs,
    IReadOnlyList<string> Predefines,
    IReadOnlyList<string> Undefines,
    IReadOnlyDictionary<string, long> ParamOverrides,
    IReadOnlyDictionary<string, (LanguageVersion Lang, KeywordVersion Keywords)>? ExtensionLanguages = null);

/// <summary>
/// Content-hashed "skip identical" cache for <c>--uhdm</c> outputs. A sidecar manifest records the option digest, the
/// output hash and the SHA-256 of every source/include actually read. Hits are verified in parallel; on misses the
/// dependency hashing runs on the thread pool concurrently with elaboration. Never throws into the compile path.
/// </summary>
public static class UhdmBuildCache
{
    private const string Magic = "vfe.cache.v1";

    public static string GetManifestPath(string uhdmPath) => uhdmPath + ".vfe_cache";

    private static string HashFileHex(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static string ToolFingerprint()
    {
        try
        {
            var p = Environment.ProcessPath;
            if (p is not null && File.Exists(p))
            {
                var fi = new FileInfo(p);
                return $"{p}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
            }
        }
        catch (Exception) { /* fall through */ }
        return typeof(UhdmBuildCache).Assembly.GetName().Version?.ToString() ?? "unknown";
    }

    private static string Canon(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }

    public static string ComputeOptionsDigest(UhdmCacheKey key)
    {
        var sb = new StringBuilder();
        sb.Append(Magic).Append('\n');
        sb.Append(ToolFingerprint()).Append('\n');
        sb.Append("top=").Append(key.TopModule).Append('\n');
        sb.Append("std=").Append((int)key.LanguageVersion).Append('\n');
        sb.Append("single=").Append(key.SingleUnit ? '1' : '0').Append('\n');
        foreach (var f in key.InputFiles) sb.Append("file=").Append(Canon(f)).Append('\n');
        foreach (var d in key.IncludeDirs) sb.Append("inc=").Append(Canon(d)).Append('\n');
        foreach (var d in key.Predefines) sb.Append("def=").Append(d).Append('\n');
        foreach (var d in key.Undefines) sb.Append("undef=").Append(d).Append('\n');
        var names = key.ParamOverrides.Keys.ToArray();
        Array.Sort(names, StringComparer.Ordinal);
        foreach (var n in names) sb.Append("param=").Append(n).Append('=').Append(key.ParamOverrides[n]).Append('\n');
        if (key.ExtensionLanguages is { Count: > 0 } extLangs)
        {
            var exts = extLangs.Keys.ToArray();
            Array.Sort(exts, StringComparer.Ordinal);
            foreach (var e in exts)
            {
                var (lv, kv) = extLangs[e];
                sb.Append("ext=").Append(e).Append('=').Append((int)lv).Append(':').Append((int)kv).Append('\n');
            }
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>True only when the output and every recorded input still hash identically and options match.</summary>
    public static bool TryCheckHit(string uhdmPath, UhdmCacheKey key)
    {
        try
        {
            var manifest = GetManifestPath(uhdmPath);
            if (!File.Exists(uhdmPath) || !File.Exists(manifest)) return false;

            string[] lines;
            using (var fs = new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                lines = sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 3 || lines[0].TrimEnd('\r') != Magic) return false;

            string? options = null;
            (long Size, long Mtime, string Sha)? output = null;
            List<UhdmCacheDep> deps = [];
            for (int i = 1; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.StartsWith("options=", StringComparison.Ordinal)) options = line["options=".Length..];
                else if (line.StartsWith("output=", StringComparison.Ordinal))
                {
                    var p = line["output=".Length..].Split('|');
                    if (p.Length != 3 || !long.TryParse(p[0], out var sz) || !long.TryParse(p[1], out var mt)) return false;
                    output = (sz, mt, p[2]);
                }
                else if (line.StartsWith("dep=", StringComparison.Ordinal))
                {
                    var p = line["dep=".Length..].Split('|', 4);
                    if (p.Length != 4 || !long.TryParse(p[0], out var sz) || !long.TryParse(p[1], out var mt)) return false;
                    deps.Add(new UhdmCacheDep(p[3], sz, mt, p[2]));
                }
            }
            if (options is null || output is null || deps.Count == 0) return false;
            if (!string.Equals(options, ComputeOptionsDigest(key), StringComparison.Ordinal)) return false;

            var outInfo = new FileInfo(uhdmPath);
            if (outInfo.Length != output.Value.Size) return false;
            if (!string.Equals(HashFileHex(uhdmPath), output.Value.Sha, StringComparison.Ordinal)) return false;

            int miss = 0;
            void Check(int idx)
            {
                if (Volatile.Read(ref miss) != 0) return;
                try
                {
                    var d = deps[idx];
                    if (!File.Exists(d.Path) || new FileInfo(d.Path).Length != d.Size
                        || !string.Equals(HashFileHex(d.Path), d.Sha256, StringComparison.Ordinal))
                        Volatile.Write(ref miss, 1);
                }
                catch (Exception) { Volatile.Write(ref miss, 1); }
            }
            if (deps.Count == 1) Check(0);
            else Parallel.For(0, deps.Count, Check);
            return Volatile.Read(ref miss) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Starts hashing every dependency on the thread pool right away so it overlaps elaboration.</summary>
    public static Task<UhdmCacheDep[]> BeginHashDependencies(IEnumerable<string> canonicalPaths)
    {
        var set = new HashSet<string>(canonicalPaths, StringComparer.Ordinal);
        var paths = set.ToArray();
        Array.Sort(paths, StringComparer.Ordinal);
        return Task.Run(() => HashAll(paths));
    }

    private static UhdmCacheDep[] HashAll(string[] paths)
    {
        var results = new UhdmCacheDep[paths.Length];
        int failed = 0;
        void One(int i)
        {
            try
            {
                var fi = new FileInfo(paths[i]);
                results[i] = new UhdmCacheDep(paths[i], fi.Length, fi.LastWriteTimeUtc.Ticks, HashFileHex(paths[i]));
            }
            catch (Exception) { Volatile.Write(ref failed, 1); }
        }
        if (paths.Length == 1) One(0);
        else Parallel.For(0, paths.Length, One);
        return Volatile.Read(ref failed) != 0 ? [] : results;
    }

    /// <summary>Writes the sidecar manifest atomically; failures are swallowed so a good compile is never broken.</summary>
    public static void SaveManifest(string uhdmPath, UhdmCacheKey key, Task<UhdmCacheDep[]> depHashTask)
    {
        string? tmp = null;
        try
        {
            var deps = depHashTask.GetAwaiter().GetResult();
            if (deps.Length == 0 || !File.Exists(uhdmPath)) return;
            var outInfo = new FileInfo(uhdmPath);
            var sb = new StringBuilder();
            sb.Append(Magic).Append('\n');
            sb.Append("options=").Append(ComputeOptionsDigest(key)).Append('\n');
            sb.Append("output=").Append(outInfo.Length).Append('|').Append(outInfo.LastWriteTimeUtc.Ticks).Append('|').Append(HashFileHex(uhdmPath)).Append('\n');
            foreach (var d in deps)
                sb.Append("dep=").Append(d.Size).Append('|').Append(d.MtimeTicks).Append('|').Append(d.Sha256).Append('|').Append(d.Path).Append('\n');
            var manifest = GetManifestPath(uhdmPath);
            tmp = $"{manifest}.{Environment.ProcessId}.{Environment.CurrentManagedThreadId}.tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            File.Move(tmp, manifest, overwrite: true);
            tmp = null;
        }
        catch (Exception)
        {
            // Cache is best-effort.
        }
        finally
        {
            if (tmp is not null) { try { File.Delete(tmp); } catch (Exception) { } }
        }
    }
}
