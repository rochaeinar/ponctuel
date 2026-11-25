namespace Ponctuel.Core;

/// <summary>state.json — a cache of the server, never the source of truth (plan §4).</summary>
public sealed class AgentState
{
    public string? UserId { get; set; }
    public string? UserName { get; set; }
    public string? UserEmail { get; set; }
    public EventType? LastServerEventType { get; set; }
    public DateTimeOffset? LastServerEventAt { get; set; }
    public DateTimeOffset? LastReconcileAt { get; set; }
    public DateOnly? LastAuditDay { get; set; }
    public DateOnly? LastCanaryDay { get; set; }
    public DateOnly? MaxEventsAlertDay { get; set; }
    public DateOnly? DailyTargetNotifiedDay { get; set; }
    /// <summary>"Marcar salida en X tiempo": a real checkout at this time, whatever the witnesses say.</summary>
    public DateTimeOffset? ScheduledCheckOutAt { get; set; }
    public int DrainFailures { get; set; }
}

public sealed class StateStore
{
    readonly PonctuelPaths _paths;
    readonly ForensicLog? _log;
    readonly object _gate = new();

    public StateStore(PonctuelPaths paths, ForensicLog? log = null)
    {
        _paths = paths;
        _log = log;
    }

    /// <summary>If state.json and its .bak are both damaged we start empty and rebuild from the server (plan §9.1.2).</summary>
    public AgentState Load()
    {
        lock (_gate)
            return DurableFile.ReadJson<AgentState>(_paths.State, why => _log?.Write("STATE_FALLBACK", why)) ?? new AgentState();
    }

    public AgentState Update(Action<AgentState> change)
    {
        using var gate = NamedLock.Acquire(_paths.State + ".lock", TimeSpan.FromSeconds(10));
        lock (_gate)
        {
            var s = DurableFile.ReadJson<AgentState>(_paths.State) ?? new AgentState();
            change(s);
            DurableFile.WriteJson(_paths.State, s);
            return s;
        }
    }
}

/// <summary>heartbeat.json — the watchdog asks "did it write in the last 3 minutes?", not "does the process exist?".</summary>
public sealed class Heartbeat
{
    public int Pid { get; set; }
    public DateTimeOffset At { get; set; }
    public DateTimeOffset? LastInputAt { get; set; }
    public bool CheckedIn { get; set; }
    public bool CleanExit { get; set; }
    public string? Version { get; set; }
    public string? Mode { get; set; }

    public static Heartbeat? Load(PonctuelPaths paths) => DurableFile.ReadJson<Heartbeat>(paths.Heartbeat);
    public void Save(PonctuelPaths paths) => DurableFile.WriteJson(paths.Heartbeat, this);
}

/// <summary>pause.json — written by `ponctuel pause`, read by the agent on every tick.</summary>
public sealed class PauseState
{
    public DateTimeOffset? Until { get; set; }
    public string? Reason { get; set; }
    /// <summary>"Salir por X tiempo": a check-in is sent when the pause ends.</summary>
    public bool CheckInAtEnd { get; set; }
    public DateTimeOffset? Since { get; set; }

    public static PauseState Load(PonctuelPaths paths) => DurableFile.ReadJson<PauseState>(paths.Pause) ?? new PauseState();
    public void Save(PonctuelPaths paths) => DurableFile.WriteJson(paths.Pause, this);
    public bool Active(DateTimeOffset now) => Until is { } u && u > now;
}

/// <summary>gaps.jsonl — unexpected shutdowns with check-in open (plan §9.1.4). Reported, never auto-fixed.</summary>
public sealed record GapRecord
{
    public required DateTimeOffset From { get; init; }
    public required DateTimeOffset To { get; init; }
    public DateTimeOffset DetectedAt { get; init; }
    public string? Resolution { get; init; }
}

public sealed class GapLog(PonctuelPaths paths)
{
    public void Append(GapRecord g) => DurableFile.AppendLine(paths.Gaps, System.Text.Json.JsonSerializer.Serialize(g, Json.Data));
    public List<GapRecord> ReadAll() => DurableFile.ReadJsonLines<GapRecord>(paths.Gaps);

    public List<GapRecord> Open() =>
        ReadAll().GroupBy(g => g.From).Select(g => g.Last()).Where(g => g.Resolution is null).ToList();

    public List<GapRecord> On(DateOnly day) =>
        ReadAll().GroupBy(g => g.From).Select(g => g.Last())
                 .Where(g => DateOnly.FromDateTime(g.From.LocalDateTime) == day || DateOnly.FromDateTime(g.To.LocalDateTime) == day).ToList();
}

/// <summary>watchdog.json — consecutive failures to revive the agent (plan §9.1.3).</summary>
public sealed class WatchdogState
{
    public int Failures { get; set; }
    public DateTimeOffset? LastAttempt { get; set; }
    public DateTimeOffset? LastAlert { get; set; }
    public string? LastError { get; set; }

    public static WatchdogState Load(PonctuelPaths paths) => DurableFile.ReadJson<WatchdogState>(paths.Watchdog) ?? new WatchdogState();
    public void Save(PonctuelPaths paths) => DurableFile.WriteJson(paths.Watchdog, this);
}

/// <summary>Detects an unexpected shutdown with check-in open, at agent start-up.</summary>
public static class GapDetector
{
    public static GapRecord? Detect(Heartbeat? lastBeat, ServerEvent? serverLast, DateTimeOffset now, PonctuelConfig config)
    {
        if (lastBeat is null || lastBeat.CleanExit) return null;
        if (serverLast is not { Type: EventType.CheckIn }) return null;
        if (serverLast.At > lastBeat.At) return null; // checked in after the agent died: not a gap of ours
        if (now - lastBeat.At < TimeSpan.FromMinutes(config.UnexpectedGapMinutes)) return null;
        return new GapRecord { From = lastBeat.At, To = now, DetectedAt = now };
    }
}
