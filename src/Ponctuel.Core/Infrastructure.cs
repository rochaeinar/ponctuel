using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ponctuel.Core;

/// <summary>Disk layout under %LOCALAPPDATA%\Ponctuel (plan §3.3). PONCTUEL_HOME overrides it (tests, fake server).</summary>
public sealed class PonctuelPaths
{
    public string Root { get; }

    public PonctuelPaths(string? root = null)
    {
        Root = root
            ?? Environment.GetEnvironmentVariable("PONCTUEL_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ponctuel");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Logs);
    }

    public string Config => Path.Combine(Root, "config.json");
    public string Token => Path.Combine(Root, "token.dat");
    public string State => Path.Combine(Root, "state.json");
    public string AuthState => Path.Combine(Root, "auth-state.json");
    public string Pause => Path.Combine(Root, "pause.json");
    public string Queue => Path.Combine(Root, "queue.jsonl");
    public string History => Path.Combine(Root, "events.jsonl");
    public string Shadow => Path.Combine(Root, "shadow.jsonl");
    public string Heartbeat => Path.Combine(Root, "heartbeat.json");
    public string Witness => Path.Combine(Root, "witness.jsonl");
    public string Gaps => Path.Combine(Root, "gaps.jsonl");
    public string TeamsPresence => Path.Combine(Root, "teams-presence.json");
    public string TimesheetDrafts => Path.Combine(Root, "timesheet-drafts.json");
    public string Watchdog => Path.Combine(Root, "watchdog.json");
    public string WebView => Path.Combine(Root, "webview");
    public string Logs => Path.Combine(Root, "logs");
    public string Exports => Path.Combine(Root, "exports");
    public string Bin => Path.Combine(Root, "bin");
    public string Icon => Path.Combine(Root, "ponctuel.png");
}

public static class Json
{
    /// <summary>Data files written by the agent: camelCase, compact.</summary>
    public static readonly JsonSerializerOptions Data = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>config.json is edited by hand: PascalCase, indented, comments allowed.</summary>
    public static readonly JsonSerializerOptions Config = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>
/// Writes that survive a power cut (plan §9.1.2): tmp + Flush(true) + File.Replace with .bak,
/// and reads that fall back to .bak when the main file is empty or unparseable.
/// </summary>
public static class DurableFile
{
    public static void WriteAllBytes(string path, byte[] data)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(data);
            fs.Flush(flushToDisk: true);
        }
        Retry(() =>
        {
            if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        });
    }

    public static void WriteJson<T>(string path, T value, JsonSerializerOptions? options = null) =>
        WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(value, options ?? Json.Data));

    /// <summary>Returns the main file, else .bak, else null. <paramref name="onFallback"/> reports why.</summary>
    public static T? ReadJson<T>(string path, Action<string>? onFallback = null, JsonSerializerOptions? options = null) where T : class
    {
        var bytes = ReadBytes(path, onFallback, b => JsonSerializer.Deserialize<T>(b, options ?? Json.Data) is not null);
        return bytes is null ? null : JsonSerializer.Deserialize<T>(bytes, options ?? Json.Data);
    }

    public static byte[]? ReadBytes(string path, Action<string>? onFallback, Func<byte[], bool> isValid)
    {
        foreach (var candidate in new[] { path, path + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                var bytes = Retry(() => File.ReadAllBytes(candidate));
                if (bytes.Length == 0)
                {
                    onFallback?.Invoke($"{Path.GetFileName(candidate)} está vacío");
                    continue;
                }
                if (isValid(bytes)) return bytes;
                onFallback?.Invoke($"{Path.GetFileName(candidate)} no es válido");
            }
            catch (Exception ex)
            {
                onFallback?.Invoke($"{Path.GetFileName(candidate)} ilegible: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>Append-only line with write-through: the line is on disk when this returns.</summary>
    public static void AppendLine(string path, string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line.Replace('\n', ' ') + "\n");
        Retry(() =>
        {
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.WriteThrough);
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        });
    }

    /// <summary>Reads JSON lines, skipping a truncated/corrupt line instead of failing the whole file.</summary>
    public static List<T> ReadJsonLines<T>(string path, Action<int, string>? onBadLine = null)
    {
        var result = new List<T>();
        if (!File.Exists(path)) return result;
        string[] lines = Retry(() =>
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            return reader.ReadToEnd().Split('\n');
        });
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim().TrimStart('\0');
            if (line.Length == 0) continue;
            try
            {
                var item = JsonSerializer.Deserialize<T>(line, Json.Data);
                if (item is not null) result.Add(item);
            }
            catch (JsonException)
            {
                onBadLine?.Invoke(i + 1, line.Length > 80 ? line[..80] + "…" : line);
            }
        }
        return result;
    }

    static void Retry(Action action) => Retry(() => { action(); return true; });

    static T Retry<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (IOException) when (attempt < 5) { Thread.Sleep(50 * attempt); }
            catch (UnauthorizedAccessException) when (attempt < 5) { Thread.Sleep(50 * attempt); }
        }
    }
}

public interface IClock
{
    DateTimeOffset Now { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    public DateTimeOffset Now => DateTimeOffset.Now;
}

/// <summary>Forensic log (plan §7.1): every decision with its reason. One file per day, 90-day retention.</summary>
public sealed class ForensicLog
{
    readonly PonctuelPaths _paths;
    readonly string _source;
    readonly IClock _clock;
    static readonly object Gate = new();

    public ForensicLog(PonctuelPaths paths, string source, IClock? clock = null)
    {
        _paths = paths;
        _source = source;
        _clock = clock ?? SystemClock.Instance;
    }

    public string FileFor(DateOnly day) => Path.Combine(_paths.Logs, $"ponctuel-{day:yyyy-MM-dd}.log");

    public void Write(string code, string message)
    {
        var now = _clock.Now;
        var line = $"{now:HH:mm:ss}  {$"[{_source}]",-10} {code,-16} {message}";
        lock (Gate)
        {
            try { DurableFile.AppendLine(FileFor(DateOnly.FromDateTime(now.DateTime)), line); }
            catch { /* logging must never take the loop down */ }
        }
    }

    public void Error(string code, Exception ex) => Write(code, $"{ex.GetType().Name}: {ex.Message}");

    public void Rotate(int keepDays = 90)
    {
        try
        {
            var limit = DateTime.Now.AddDays(-keepDays);
            foreach (var file in Directory.EnumerateFiles(_paths.Logs, "ponctuel-*.log"))
                if (File.GetLastWriteTime(file) < limit) File.Delete(file);
        }
        catch { }
    }
}
