namespace Ponctuel.Core;

/// <summary>How the company reads a Teams presence. Green counts as worked, red (meetings) too when <see cref="TeamsDay.CountMeetings"/>
/// is on (the company tool does register meetings, confirmed 2026-11-13). Away, offline and no data never count.</summary>
public enum TeamsCategory { Unknown, Available, Busy, Away, Offline }

/// <summary>A change of presence: the availability of every account, in the order of the Teams global-state line.
/// An empty list marks "sin datos" (Teams closed or the machine asleep: no log lines).</summary>
public sealed record TeamsPresenceChange(DateTimeOffset At, string[] Accounts);

public sealed record TeamsSpan(DateTimeOffset Start, DateTimeOffset End, TeamsCategory Category);

public sealed record TeamsDay(IReadOnlyList<TeamsSpan> Spans)
{
    public TimeSpan Of(TeamsCategory c) => Spans.Where(s => s.Category == c).Aggregate(TimeSpan.Zero, (t, s) => t + (s.End - s.Start));
    /// <summary>Red (meetings) also counts as valid. Either way it is shown apart as "reuniones".</summary>
    public bool CountMeetings { get; init; }
    public TimeSpan Meetings => Of(TeamsCategory.Busy);
    public TimeSpan Valid => Of(TeamsCategory.Available) + (CountMeetings ? Meetings : TimeSpan.Zero);
    public bool IsValid(TeamsCategory c) => c == TeamsCategory.Available || (CountMeetings && c == TeamsCategory.Busy);

    /// <summary>Valid Teams time that falls inside the given intervals (e.g. the Ponctuel check-in intervals).</summary>
    public TimeSpan ValidWithin(IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> intervals)
    {
        var total = TimeSpan.Zero;
        foreach (var (a, b) in intervals)
        foreach (var s in Spans.Where(s => IsValid(s.Category)))
        {
            var start = s.Start > a ? s.Start : a;
            var end = s.End < b ? s.End : b;
            if (end > start) total += end - start;
        }
        return total;
    }
}

/// <summary>
/// teams-presence.json — the presence history read from the Teams logs, kept because Teams rotates its logs within a
/// couple of days (6 files). The whole day is rebuilt from the logs, so it also covers the time the agent was not running.
/// A silence of more than <see cref="Silence"/> in the logs means Teams was not running here (or the machine slept):
/// that time is "sin datos", never counted.
/// </summary>
public sealed class TeamsPresenceLog
{
    public static readonly TimeSpan Silence = TimeSpan.FromMinutes(6);
    static readonly TimeSpan Keep = TimeSpan.FromDays(14);

    internal sealed class Stored
    {
        public DateTimeOffset? LastStamp { get; set; }
        public List<TeamsPresenceChange> Changes { get; set; } = [];
    }

    readonly string _path;
    readonly Func<string> _logDirectory;
    readonly Func<string> _cloudContext;
    readonly Stored _data;
    string[]? _live; // last real presence, restored after a silence
    bool _sawGlobalState;
    bool _digitsAreUtc = true;
    bool _initialised;
    string? _file;
    long _position;
    bool _dirty;
    DateTimeOffset _savedAt;
    readonly object _gate = new();

    public TeamsPresenceLog(string path, Func<string> logDirectory, Func<string> cloudContext)
    {
        _path = path;
        _logDirectory = logDirectory;
        _cloudContext = cloudContext;
        _data = DurableFile.ReadJson<Stored>(path) ?? new Stored();
        _live = _data.Changes.LastOrDefault(c => c.Accounts.Length > 0)?.Accounts;
        _sawGlobalState = _data.Changes.Any(c => c.Accounts.Length > 1);
    }

    public IReadOnlyList<TeamsPresenceChange> Changes => _data.Changes;
    public DateTimeOffset? LastStamp => _data.LastStamp;

    /// <summary>Reads what Teams logged since the last call. Cheap after the first call (only the tail of the newest file).</summary>
    public void Poll(DateTimeOffset now)
    {
        lock (_gate)
        {
            PollCore(now);
            try
            {
                if (_dirty && now - _savedAt >= TimeSpan.FromMinutes(1)) Save(now);
            }
            catch (IOException) { }
        }
    }

    void PollCore(DateTimeOffset now)
    {
        try
        {
            var dir = _logDirectory();
            if (!Directory.Exists(dir)) return;
            var files = new DirectoryInfo(dir).GetFiles("MSTeams_*.log").OrderBy(f => f.Name).ToList();
            if (files.Count == 0) return;
            var newest = files[^1];
            if (!_initialised)
            {
                _digitsAreUtc = TeamsWitness.CalibrateDigitsAreUtc(ReadLines(newest.FullName, 0, out _), newest.LastWriteTimeUtc);
                foreach (var f in files) Consume(f.FullName, 0, out _); // lines already stored are skipped by their stamp
                _initialised = true;
                _file = newest.FullName;
                _position = newest.Length;
            }
            else
            {
                if (newest.FullName != _file)
                {
                    if (_file is not null && File.Exists(_file)) Consume(_file, _position, out _);
                    _file = newest.FullName;
                    _position = 0;
                }
                Consume(_file!, _position, out _position);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void Save(DateTimeOffset now)
    {
        var cutoff = now - Keep;
        _data.Changes.RemoveAll(c => c.At < cutoff);
        DurableFile.WriteJson(_path, _data);
        _dirty = false;
        _savedAt = now;
    }

    void Consume(string path, long from, out long end)
    {
        foreach (var line in ReadLines(path, from, out end)) Feed(line);
    }

    /// <summary>One log line. Public for tests.</summary>
    public void Feed(string line)
    {
        if (TeamsWitness.ParseTimestamp(line, _digitsAreUtc) is not { } at) return;
        if (_data.LastStamp is { } last && at <= last) return;

        if (_data.LastStamp is { } prev && at - prev > Silence && _live is not null)
        {
            Add(prev, []);       // nothing logged: Teams closed or the machine asleep
            Add(at, _live);      // alive again: same presence until Teams says otherwise
        }

        string[]? accounts = null;
        if (TeamsWitness.GlobalState.IsMatch(line))
        {
            _sawGlobalState = true;
            accounts = TeamsWitness.GlobalAvailability.Matches(line).Select(m => m.Groups["av"].Value).ToArray();
        }
        else if (!_sawGlobalState && TeamsWitness.Presence.Match(line) is { Success: true } p &&
                 p.Groups["ctx"].Value.Contains(_cloudContext(), StringComparison.OrdinalIgnoreCase))
            accounts = [p.Groups["av"].Value];

        if (accounts is { Length: > 0 })
        {
            Add(at, accounts);
            _live = accounts;
        }
        _data.LastStamp = at;
        _dirty = true;
    }

    void Add(DateTimeOffset at, string[] accounts)
    {
        if (_data.Changes.LastOrDefault() is { } last && last.Accounts.SequenceEqual(accounts)) return;
        _data.Changes.Add(new TeamsPresenceChange(at, accounts));
    }

    /// <summary>The presence of the day, clipped to it. The last span runs until now only while Teams keeps logging.</summary>
    public TeamsDay Day(DateOnly day, DateTimeOffset now, int account, bool countMeetings = false)
    {
        lock (_gate) return Build(_data.Changes, _data.LastStamp, day, now, account) with { CountMeetings = countMeetings };
    }

    public static TeamsDay Build(IReadOnlyList<TeamsPresenceChange> changes, DateTimeOffset? lastStamp, DateOnly day, DateTimeOffset now, int account)
    {
        var dayStart = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.Local.GetUtcOffset(day.ToDateTime(TimeOnly.MinValue)));
        var dayEnd = dayStart.AddDays(1);
        var end = lastStamp is { } ls ? (now - ls <= Silence ? now : ls) : now;
        var spans = new List<TeamsSpan>();
        for (var i = 0; i < changes.Count; i++)
        {
            var start = changes[i].At;
            var stop = i + 1 < changes.Count ? changes[i + 1].At : end;
            if (start < dayStart) start = dayStart;
            if (stop > dayEnd) stop = dayEnd;
            if (stop > now) stop = now;
            if (stop <= start) continue;
            var c = Categorize(Pick(changes[i].Accounts, account));
            if (c == TeamsCategory.Unknown) continue;
            if (spans.Count > 0 && spans[^1].Category == c && spans[^1].End == start)
                spans[^1] = spans[^1] with { End = stop };
            else
                spans.Add(new TeamsSpan(start, stop, c));
        }
        return new TeamsDay(spans);
    }

    /// <summary>
    /// The availability that counts: the configured account, or the strongest of all (0).
    /// Accounts are numbered among the live slots only: the positions in the Teams line are not stable
    /// (2026-11-03: [A, B, ?, ?] until a Teams restart at 10:24, then [?, ?, A, B]).
    /// </summary>
    public static string? Pick(string[] accounts, int account)
    {
        if (accounts.Length == 0) return null;
        if (account <= 0) return accounts.Length == 1 ? accounts[0] : TeamsWitness.Aggregate(accounts);
        var live = accounts.Where(IsLive).ToList();
        return account <= live.Count ? live[account - 1] : null;
    }

    static bool IsLive(string availability) => availability is not ("PresenceUnknown" or "Unknown" or "");

    public static TeamsCategory Categorize(string? availability) => availability switch
    {
        "Available" => TeamsCategory.Available,
        "Busy" or "BusyIdle" or "DoNotDisturb" or "InACall" or "InAMeeting" or "Presenting" or "OnThePhone" or "InAConferenceCall" => TeamsCategory.Busy,
        "Away" or "BeRightBack" or "AvailableIdle" => TeamsCategory.Away,
        "Offline" or "OffWork" => TeamsCategory.Offline,
        _ => TeamsCategory.Unknown,
    };

    public static string Label(TeamsCategory c) => c switch
    {
        TeamsCategory.Available => "Disponible",
        TeamsCategory.Busy => "Ocupado / reunión",
        TeamsCategory.Away => "Ausente",
        TeamsCategory.Offline => "Desconectado",
        _ => "Sin datos",
    };

    /// <summary>Current availability of each account (1-based position), for the user to tell which one is the company's.</summary>
    public IReadOnlyList<(int Slot, string Availability)> CurrentAccounts(DateTimeOffset now)
    {
        lock (_gate)
            return _data.LastStamp is { } ls && now - ls <= Silence && _live is not null
                ? _live.Where(IsLive).Select((a, i) => (i + 1, a)).ToList()
                : [];
    }

    static IEnumerable<string> ReadLines(string path, long from, out long end)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (from > fs.Length) from = 0;
        fs.Seek(from, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, System.Text.Encoding.UTF8);
        var text = reader.ReadToEnd();
        var lastNewline = text.LastIndexOf('\n');
        if (lastNewline < 0)
        {
            end = from;
            return [];
        }
        end = from + System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(0, lastNewline + 1));
        return text[..(lastNewline + 1)].Split('\n');
    }
}
