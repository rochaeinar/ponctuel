using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Ponctuel.Core;

public enum Strength { Weak, Medium, Strong, Absolute }

/// <summary>A secondary witness may only postpone a checkout, up to <see cref="CapMinutes"/> after the last real input (plan §5.3).</summary>
public sealed record Vote(string Witness, Strength Strength, int CapMinutes, string Detail);

public sealed record WitnessContext(DateTimeOffset Now, TimeSpan Idle);

public interface IWitness
{
    string Name { get; }
    /// <summary>Returns a vote, or null if the witness does not vote. <paramref name="status"/> is for the forensic log.</summary>
    Vote? Sample(WitnessContext ctx, out string status);
}

/// <summary>Runs every witness with its own timeout, fail-open (plan §9 item 4): a broken witness abstains, it never kills the loop.</summary>
public sealed class WitnessPanel
{
    readonly IReadOnlyList<IWitness> _witnesses;
    readonly ForensicLog _log;
    readonly Dictionary<string, DateTimeOffset> _lastError = [];

    public WitnessPanel(IReadOnlyList<IWitness> witnesses, ForensicLog log)
    {
        _witnesses = witnesses;
        _log = log;
    }

    public IReadOnlyList<IWitness> Witnesses => _witnesses;

    public (List<Vote> Votes, Dictionary<string, string> Status) Sample(WitnessContext ctx, TimeSpan timeout)
    {
        var votes = new List<Vote>();
        var status = new Dictionary<string, string>();
        foreach (var w in _witnesses)
        {
            try
            {
                var task = Task.Run(() => (vote: w.Sample(ctx, out var s), status: s));
                if (!task.Wait(timeout))
                {
                    // The late task may still fail (e.g. WMI "Call cancelled"): observe it so it is not reported as unhandled.
                    task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    status[w.Name] = "timeout";
                    continue;
                }
                status[w.Name] = task.Result.status;
                if (task.Result.vote is { } v) votes.Add(v);
            }
            catch (Exception ex)
            {
                status[w.Name] = "error";
                var inner = ex is AggregateException a ? a.InnerException ?? ex : ex;
                if (!_lastError.TryGetValue(w.Name, out var last) || ctx.Now - last > TimeSpan.FromMinutes(30))
                {
                    _log.Write("WITNESS_ERROR", $"{w.Name}: {inner.Message} (no vota)");
                    _lastError[w.Name] = ctx.Now;
                }
            }
        }
        return (votes, status);
    }

    public static WitnessPanel CreateDefault(PonctuelConfig config, ForensicLog log, IClock clock) => new(
    [
        new MicCamWitness(config.Witnesses),
        new TeamsWitness(config.Witnesses, config.IdleThreshold, clock),
        new FullscreenWitness(config.Witnesses),
        new ClaudeWitness(config.Witnesses),
        new ProcessWitness(config.Witnesses),
    ], log);
}

/// <summary>Microphone / camera in use: ConsentStore LastUsedTimeStop == 0 (plan §5.1).</summary>
public sealed class MicCamWitness(WitnessSettings settings) : IWitness
{
    const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    public string Name => "miccam";

    public Vote? Sample(WitnessContext ctx, out string status)
    {
        var users = new List<string>();
        foreach (var capability in new[] { "microphone", "webcam" })
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{Root}\{capability}");
            if (key is null) continue;
            foreach (var app in InUse(key)) users.Add($"{(capability == "webcam" ? "cam" : "mic")}:{app}");
        }
        if (users.Count == 0)
        {
            status = "mic=libre cam=libre";
            return null;
        }
        status = string.Join(",", users.Distinct());
        return new Vote(Name, Strength.Strong, settings.MicCamCapMinutes, status);
    }

    static IEnumerable<string> InUse(RegistryKey key)
    {
        foreach (var name in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(name);
            if (sub is null) continue;
            if (name == "NonPackaged")
            {
                foreach (var np in sub.GetSubKeyNames())
                {
                    using var app = sub.OpenSubKey(np);
                    if (app is not null && Active(app)) yield return Path.GetFileNameWithoutExtension(np.Replace('#', '\\'));
                }
            }
            else if (Active(sub)) yield return name.Split('_')[0];
        }
    }

    static bool Active(RegistryKey app) =>
        app.GetValue("LastUsedTimeStart") is long start && start > 0 && app.GetValue("LastUsedTimeStop") is long stop && stop == 0;
}

/// <summary>Full-screen app or presentation (SHQueryUserNotificationState).</summary>
public sealed class FullscreenWitness(WitnessSettings settings) : IWitness
{
    public string Name => "fullscreen";

    public Vote? Sample(WitnessContext ctx, out string status)
    {
        var state = Native.UserNotificationState();
        (status, var active) = state switch
        {
            2 => ("pantalla completa", true),
            3 => ("D3D pantalla completa", true),
            4 => ("presentación", true),
            _ => ("no", false),
        };
        return active ? new Vote(Name, Strength.Strong, settings.FullscreenCapMinutes, status) : null;
    }
}

/// <summary>Claude Code working now: a transcript written in the last 3 minutes (mtime only, never the content).</summary>
public sealed class ClaudeWitness(WitnessSettings settings) : IWitness
{
    public string Name => "claude";

    string Dir => settings.ClaudeProjectsDirectory
                  ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");

    public Vote? Sample(WitnessContext ctx, out string status)
    {
        if (!Directory.Exists(Dir))
        {
            status = "sin carpeta";
            return null;
        }
        var newest = DateTime.MinValue;
        foreach (var f in new DirectoryInfo(Dir).EnumerateFiles("*.jsonl", new System.IO.EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            if (f.LastWriteTimeUtc > newest) newest = f.LastWriteTimeUtc;
        if (newest == DateTime.MinValue)
        {
            status = "nunca";
            return null;
        }
        var age = ctx.Now.UtcDateTime - newest;
        status = $"{(int)Math.Max(0, age.TotalMinutes)}m";
        return age < TimeSpan.FromMinutes(settings.ClaudeActiveMinutes)
            ? new Vote(Name, Strength.Medium, settings.ClaudeCapMinutes, $"transcript escrito hace {(int)age.TotalSeconds}s")
            : null;
    }
}

/// <summary>Builds/tests running (Win32_Process command lines), from the extensible rule list.</summary>
public sealed class ProcessWitness(WitnessSettings settings) : IWitness
{
    DateTimeOffset _lastScan = DateTimeOffset.MinValue;
    List<(ProcessWitnessRule Rule, string Process)> _matches = [];
    readonly List<(ProcessWitnessRule Rule, Regex Regex)> _rules = settings.Processes
        .Where(r => !string.IsNullOrWhiteSpace(r.Pattern))
        .Select(r => (r, new Regex(r.Pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled))).ToList();

    public string Name => "build";

    public Vote? Sample(WitnessContext ctx, out string status)
    {
        if (_rules.Count == 0)
        {
            status = "sin reglas";
            return null;
        }
        if (ctx.Now - _lastScan > TimeSpan.FromSeconds(settings.ProcessScanSeconds))
        {
            _matches = Scan();
            _lastScan = ctx.Now;
        }
        if (_matches.Count == 0)
        {
            status = "ninguno";
            return null;
        }
        var (rule, process) = _matches[0];
        status = $"{rule.Name}:{process}";
        return new Vote($"{Name}:{rule.Name}", Enum.TryParse<Strength>(rule.Strength, true, out var s) ? s : Strength.Weak, rule.CapMinutes, status);
    }

    List<(ProcessWitnessRule, string)> Scan()
    {
        var result = new List<(ProcessWitnessRule, string)>();
        using var searcher = new ManagementObjectSearcher("SELECT Name, CommandLine FROM Win32_Process WHERE CommandLine IS NOT NULL");
        searcher.Options.Timeout = TimeSpan.FromSeconds(5);
        foreach (var o in searcher.Get())
        {
            using (o)
            {
                var cmd = o["CommandLine"] as string ?? "";
                foreach (var (rule, regex) in _rules)
                    if (regex.IsMatch(cmd)) result.Add((rule, o["Name"] as string ?? "?"));
            }
        }
        return result;
    }
}

/// <summary>
/// Teams presence (plan §5.2). The new Teams logs the presence pushed by the service, aggregated across devices:
///   2026-10-05T19:33:48.306585-04:00 0x... &lt;INFO&gt; ...: Received Action: UserPresenceAction: {cloud_context: https://teams.microsoft.com, availability: Available}
/// Verified quirks: the timestamp is UTC despite the "-04:00" suffix, logs rotate every few minutes and presence lines
/// only appear on change, so the current value may live in an older file. A value counts only after being stable 90 s.
/// Several signed-in accounts (e.g. a client's tenant): each one logs its own UserPresenceAction with the same
/// cloud_context, so the last line was the last account to change, not the user's presence (2026-11-03: a meeting in
/// one account showed as Away because another account went Away). The global state line lists every account:
///   ... BroadcastGlobalState: New Global State Event: UserDataGlobalState total number of users: 4 { availability: PresenceUnknown, ... } { availability: Busy, ... } ...
/// Once it is seen, it alone is used, aggregated: a meeting in any account counts.
/// </summary>
public sealed class TeamsWitness : IWitness
{
    internal static readonly Regex Presence = new(@"UserPresenceAction:\s*\{cloud_context:\s*(?<ctx>[^,}]+),\s*availability:\s*(?<av>\w+)", RegexOptions.Compiled);
    internal static readonly Regex GlobalState = new(@"BroadcastGlobalState: New Global State Event: UserDataGlobalState", RegexOptions.Compiled);
    internal static readonly Regex GlobalAvailability = new(@"\{\s*availability:\s*(?<av>\w+)", RegexOptions.Compiled);
    static readonly Regex Stamp = new(@"^(?<ts>\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?)(?<off>[+-]\d{2}:\d{2}|Z)?", RegexOptions.Compiled);

    readonly WitnessSettings _settings;
    readonly TimeSpan _idleThreshold;
    readonly IClock _clock;
    readonly TeamsPresenceTracker _tracker;
    string? _file;
    long _position;
    bool _initialised;
    bool _digitsAreUtc = true;
    bool _sawGlobalState;

    public TeamsWitness(WitnessSettings settings, TimeSpan idleThreshold, IClock clock)
    {
        _settings = settings;
        _idleThreshold = idleThreshold;
        _clock = clock;
        _tracker = new TeamsPresenceTracker(TimeSpan.FromSeconds(settings.TeamsDebounceSeconds));
    }

    public string Name => "teams";
    public TeamsPresenceTracker Tracker => _tracker;

    public string LogDirectory => _settings.TeamsLogDirectory ?? DefaultLogDirectory;

    public static string DefaultLogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Packages\MSTeams_8wekyb3d8bbwe\LocalCache\Microsoft\MSTeams\Logs");

    public string? CurrentFile => _file;

    public Vote? Sample(WitnessContext ctx, out string status)
    {
        Poll();
        var stable = _tracker.StableValue(ctx.Now);
        status = stable ?? "desconocido";
        if (_tracker.Candidate is { } c && c != stable) status += $" (→{c}, estabilizando)";
        return Classify(stable, ctx.Idle >= _idleThreshold, _settings);
    }

    /// <summary>Vote table of plan §5.2.</summary>
    public static Vote? Classify(string? availability, bool machineIdle, WitnessSettings s) => availability switch
    {
        "Available" when machineIdle => new Vote("teams", Strength.Medium, s.TeamsAvailableCapMinutes, "Available con este equipo inactivo: presencia desde otro dispositivo"),
        "Busy" or "DoNotDisturb" or "InACall" or "InAMeeting" or "Presenting" or "OnThePhone" =>
            new Vote("teams", Strength.Strong, s.TeamsStrongCapMinutes, $"{availability}: reunión o llamada"),
        "AvailableIdle" or "BusyIdle" => new Vote("teams", Strength.Weak, s.TeamsIdleCapMinutes, $"{availability}: verde local degradado"),
        _ => null,
    };

    void Poll()
    {
        if (!Directory.Exists(LogDirectory)) return;
        var files = new DirectoryInfo(LogDirectory).GetFiles("MSTeams_*.log").OrderByDescending(f => f.Name).ToList();
        if (files.Count == 0) return;

        if (!_initialised)
        {
            _digitsAreUtc = CalibrateDigitsAreUtc(ReadLines(files[0].FullName, 0, out _), files[0].LastWriteTimeUtc);
            // Backfill: newest file that contains a presence line gives the current value.
            foreach (var f in files.Take(60))
            {
                var lines = ReadLines(f.FullName, 0, out _).Select(Parse).Where(p => p is not null).ToList();
                if (lines.Count == 0) continue;
                foreach (var p in lines) _tracker.Observe(p!.Value.Availability, p.Value.At);
                break;
            }
            _initialised = true;
            _file = files[0].FullName;
            _position = files[0].Length;
            return;
        }

        var newest = files[0].FullName;
        if (newest != _file)
        {
            // Rotation: finish the old file, then start the new one from the beginning.
            if (_file is not null && File.Exists(_file)) Consume(_file, _position, out _);
            _file = newest;
            _position = 0;
        }
        Consume(_file!, _position, out _position);
    }

    void Consume(string path, long from, out long newPosition)
    {
        foreach (var line in ReadLines(path, from, out newPosition))
            if (Parse(line) is { } p) _tracker.Observe(p.Availability, p.At);
    }

    static IEnumerable<string> ReadLines(string path, long from, out long end)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (from > fs.Length) from = 0; // truncated or replaced
        fs.Seek(from, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        var text = reader.ReadToEnd();
        var lastNewline = text.LastIndexOf('\n');
        if (lastNewline < 0)
        {
            end = from;
            return [];
        }
        end = from + Encoding.UTF8.GetByteCount(text.AsSpan(0, lastNewline + 1));
        return text[..(lastNewline + 1)].Split('\n');
    }

    (string Availability, DateTimeOffset At)? Parse(string line)
    {
        if (GlobalState.IsMatch(line))
        {
            _sawGlobalState = true;
            var all = GlobalAvailability.Matches(line).Select(g => g.Groups["av"].Value);
            return Aggregate(all) is { } av ? (av, ParseTimestamp(line, _digitsAreUtc) ?? _clock.Now) : null;
        }
        if (_sawGlobalState) return null;
        var m = Presence.Match(line);
        if (!m.Success || !m.Groups["ctx"].Value.Contains(_settings.TeamsCloudContext, StringComparison.OrdinalIgnoreCase)) return null;
        return (m.Groups["av"].Value, ParseTimestamp(line, _digitsAreUtc) ?? _clock.Now);
    }

    /// <summary>The presence that says the most about the user across accounts: a meeting anywhere wins, then green.</summary>
    internal static string? Aggregate(IEnumerable<string> availabilities) =>
        availabilities.Where(a => Rank(a) > 0).OrderByDescending(Rank).FirstOrDefault();

    static int Rank(string availability) => availability switch
    {
        "Presenting" or "InAMeeting" or "InACall" or "OnThePhone" or "Busy" or "DoNotDisturb" => 4,
        "Available" => 3,
        "AvailableIdle" or "BusyIdle" => 2,
        "PresenceUnknown" or "Unknown" or "" => 0,
        _ => 1, // Away, BeRightBack, Offline...
    };

    /// <summary>
    /// Teams writes UTC digits with a local-looking suffix (verified). In case a future version fixes it, the reading is
    /// calibrated once against the newest file's mtime: whichever interpretation of its last line is closer wins.
    /// </summary>
    internal static DateTimeOffset? ParseTimestamp(string line, bool digitsAreUtc)
    {
        var m = Stamp.Match(line);
        if (!m.Success || !DateTime.TryParse(m.Groups["ts"].Value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var dt)) return null;
        if (digitsAreUtc || !m.Groups["off"].Success || m.Groups["off"].Value == "Z")
            return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
        return DateTimeOffset.TryParse(m.Groups["ts"].Value + m.Groups["off"].Value, out var withOffset) ? withOffset : null;
    }

    internal static bool CalibrateDigitsAreUtc(IEnumerable<string> lines, DateTime fileMtimeUtc)
    {
        var last = lines.LastOrDefault(l => Stamp.IsMatch(l));
        if (last is null) return true;
        var asUtc = ParseTimestamp(last, digitsAreUtc: true);
        var withOffset = ParseTimestamp(last, digitsAreUtc: false);
        if (asUtc is null || withOffset is null) return true;
        var mtime = new DateTimeOffset(fileMtimeUtc, TimeSpan.Zero);
        return (asUtc.Value - mtime).Duration() <= (withOffset.Value - mtime).Duration();
    }
}

/// <summary>Debounce: a value counts only once it has been stable for the window (plan §5.2 "antirruido").</summary>
public sealed class TeamsPresenceTracker(TimeSpan window)
{
    public string? Candidate { get; private set; }
    public DateTimeOffset CandidateSince { get; private set; }
    string? _stable;

    public void Observe(string availability, DateTimeOffset at)
    {
        if (availability == Candidate) return;
        // The value being replaced may already have been stable (backfill replays history in one go).
        if (Candidate is not null && at - CandidateSince >= window) _stable = Candidate;
        Candidate = availability;
        CandidateSince = at;
    }

    public string? StableValue(DateTimeOffset now)
    {
        if (Candidate is not null && now - CandidateSince >= window) _stable = Candidate;
        return _stable;
    }
}
