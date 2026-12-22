namespace Ponctuel.Core;

public enum DecisionKind { None, CheckIn, GraceStart, GraceCancel, CheckOut, Alert }

/// <summary>What the engine wants done. <see cref="At"/> is the decision time: the server stamps the time of sending.</summary>
public sealed record Decision(DecisionKind Kind, DateTimeOffset At, string Code, string Detail)
{
    public static Decision Nothing(string code = "", string detail = "") => new(DecisionKind.None, default, code, detail);
    public bool ShouldLog => Kind != DecisionKind.None || Code.Length > 0;
}

public sealed class EngineState
{
    public bool CheckedIn { get; set; }
    public DateTimeOffset? LastTransitionAt { get; set; }
    public DateTimeOffset? ActivityStart { get; set; }
    public DateTimeOffset? LastPresenceAt { get; set; }
    public DateTimeOffset? SyntheticInputAt { get; set; }
    public DateTimeOffset? GraceDeadline { get; set; }
    public DateTimeOffset? GraceCheckoutAt { get; set; }
    public DateOnly EventsDay { get; set; }
    public int EventsToday { get; set; }
    public DateOnly? MaxAlertDay { get; set; }
    public string? LastVetoKey { get; set; }
    public string? LastCapKey { get; set; }
    /// <summary>Remote desktop disconnected at this time; checkout only if it is not reconnected within the grace.</summary>
    public DateTimeOffset? RemoteDisconnectAt { get; set; }
    /// <summary>Session locked (Win+L) since this time; cleared on unlock.</summary>
    public DateTimeOffset? LockedAt { get; set; }
    /// <summary>You checked out yourself (tray, CLI, portal) at this time: activity on this machine no longer checks you in
    /// (the agent asks instead) until you leave it for the idle threshold, check in, or the day ends (2026-11-30).</summary>
    public DateTimeOffset? ManualCheckOutAt { get; set; }
}

/// <summary>
/// The state machine of plan §4 with the witness quorum of §5. Pure: no I/O, the clock comes in as arguments.
///  • Real input is the primary witness. Secondary witnesses can only postpone a checkout, up to their cap
///    counted from the last real input, never extend past WORK_END. The only one that checks in is Teams in a meeting
///    (TeamsMeetingChecksIn): the meeting may be on another device.
///  • Outside the work window (Mon–Fri 07:00–23:00, holidays excluded) no automatic event is produced.
///  • Marks carry the current time: Ponctuel only lets administrators register a past time (verified 2026-11-04).
///  • A pause shorter than the idle threshold is work, whatever its cause: idle, Win+L or a short sleep (2026-11-04,
///    decided from the shadow-vs-real report: 30 min matches the user's marks best).
/// </summary>
public sealed class DecisionEngine
{
    readonly PonctuelConfig _config;
    readonly WorkCalendar _calendar;

    public DecisionEngine(PonctuelConfig config, WorkCalendar calendar)
    {
        _config = config;
        _calendar = calendar;
    }

    public EngineState State { get; } = new();

    TimeSpan Threshold => _config.IdleThreshold;
    TimeSpan Debounce => TimeSpan.FromSeconds(_config.ActivityDebounceSeconds);
    TimeSpan ActiveWindow => TimeSpan.FromSeconds(Math.Max(10, _config.TickSeconds * 2));

    public Decision Tick(DateTimeOffset now, DateTimeOffset lastInputAt, IReadOnlyList<Vote> votes, bool paused)
    {
        RollDay(now);
        var input = Max(lastInputAt, State.SyntheticInputAt);
        var idle = now - input;
        if (State.ManualCheckOutAt is not null && idle >= Threshold) State.ManualCheckOutAt = null; // you left: back to normal
        // Locked screen: nobody is at this machine, so only a call (mic/cam, Teams in a meeting) still counts as presence.
        if (State.LockedAt is not null)
            votes = votes.Where(v => v.Witness == "miccam" || (v.Witness == "teams" && v.Strength >= Strength.Strong)).ToList();
        return State.CheckedIn ? TickCheckedIn(now, input, idle, votes, paused) : TickCheckedOut(now, input, idle, votes, paused);
    }

    Decision TickCheckedIn(DateTimeOffset now, DateTimeOffset input, TimeSpan idle, IReadOnlyList<Vote> votes, bool paused)
    {
        // A work day left open (the agent missed 23:00, e.g. Modern Standby): close it at that day's end, stamped with the
        // last presence of that day. The new day's input must not count as presence of the old one.
        if (State.LastTransitionAt is { } opened && DateOnly.FromDateTime(opened.LocalDateTime) is var openedDay
            && openedDay < DateOnly.FromDateTime(now.LocalDateTime) && _calendar.IsWorkDay(openedDay) && opened < _calendar.WorkEndOf(opened))
        {
            ClearGrace();
            State.RemoteDisconnectAt = null;
            return new Decision(DecisionKind.CheckOut, now, "WORK_END",
                $"la jornada del {opened.LocalDateTime:dd/MM} quedó abierta: se cierra ahora; pide la corrección de ese día en el portal");
        }

        // Remote desktop disconnected and not reconnected within the grace: checkout at the disconnect time.
        if (State.RemoteDisconnectAt is { } gone && now - gone >= TimeSpan.FromSeconds(_config.RemoteDisconnectGraceSeconds))
        {
            State.RemoteDisconnectAt = null;
            if (_calendar.IsWithinWindow(gone))
            {
                ClearGrace();
                return new Decision(DecisionKind.CheckOut, now, "REMOTE_DISCONNECT", $"escritorio remoto desconectado desde {gone.LocalDateTime:HH:mm:ss} sin reconexión");
            }
        }

        // WORK_END: forced close, only for a check-in that started before the end of a work day.
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var workEnd = _calendar.WorkEndOf(now);
        if (_calendar.IsWorkDay(today) && now >= workEnd && (State.LastTransitionAt is null || State.LastTransitionAt < workEnd))
        {
            ClearGrace();
            return new Decision(DecisionKind.CheckOut, now, "WORK_END", $"cierre forzado de la jornada ({workEnd:HH:mm})");
        }

        if (!_calendar.IsWithinWindow(now))
        {
            ClearGrace();
            return Decision.Nothing();
        }

        if (paused)
        {
            State.LastPresenceAt = now;
            return CancelGraceIfAny("pausa manual activa");
        }

        if (idle < Threshold)
        {
            State.LastPresenceAt = Max(input, State.LastPresenceAt);
            State.LastVetoKey = null;
            State.LastCapKey = null;
            return CancelGraceIfAny("volvió el input");
        }

        // Idle ≥ threshold: does any witness still veto within its cap?
        var valid = votes.Where(v => v.Strength == Strength.Absolute || idle < TimeSpan.FromMinutes(v.CapMinutes)).ToList();
        if (valid.Count > 0)
        {
            State.LastPresenceAt = now;
            var key = string.Join(",", valid.Select(v => v.Witness));
            var detail = string.Join("; ", valid.Select(v => $"{v.Witness} ({v.Strength}, techo {v.CapMinutes}m): {v.Detail}"));
            if (State.GraceDeadline is not null)
            {
                ClearGrace();
                State.LastVetoKey = key;
                return new Decision(DecisionKind.GraceCancel, now, "WITNESS_VETO", detail);
            }
            if (key == State.LastVetoKey) return Decision.Nothing();
            State.LastVetoKey = key;
            return Decision.Nothing("WITNESS_VETO", $"salida pospuesta, {Spanish.Duration(idle)} sin input: {detail}");
        }
        State.LastVetoKey = null;

        var capped = votes.Where(v => idle >= TimeSpan.FromMinutes(v.CapMinutes)).ToList();
        var cappedNote = capped.Count > 0 ? "; techo alcanzado: " + string.Join(", ", capped.Select(v => $"{v.Witness} {v.CapMinutes}m")) : "";

        if (!DwellOk(now)) return Decision.Nothing();
        if (State.EventsToday >= _config.MaxEventsPerDay) return MaxEventsAlert(today);

        if (State.GraceDeadline is null)
        {
            State.GraceDeadline = now.AddSeconds(_config.GraceWindowSeconds);
            State.GraceCheckoutAt = now;
            return new Decision(DecisionKind.GraceStart, now, "GRACE_START",
                $"{Spanish.Duration(idle)} sin input, ningún testigo en contra{cappedNote}; {_config.GraceWindowSeconds}s para cancelar");
        }
        if (now >= State.GraceDeadline)
        {
            ClearGrace();
            return new Decision(DecisionKind.CheckOut, now, "IDLE_CHECKOUT", $"inactividad desde {input.LocalDateTime:HH:mm}{cappedNote}");
        }
        return Decision.Nothing();
    }

    Decision TickCheckedOut(DateTimeOffset now, DateTimeOffset input, TimeSpan idle, IReadOnlyList<Vote> votes, bool paused)
    {
        ClearGrace();
        if (!_calendar.IsWithinWindow(now) || paused)
        {
            State.ActivityStart = null;
            return Decision.Nothing();
        }
        if (idle <= ActiveWindow)
        {
            State.ActivityStart ??= input;
            if (State.ManualCheckOutAt is null && input - State.ActivityStart >= Debounce && DwellOk(now))
            {
                if (State.EventsToday >= _config.MaxEventsPerDay) return MaxEventsAlert(DateOnly.FromDateTime(now.LocalDateTime));
                return new Decision(DecisionKind.CheckIn, now, "ACTIVITY_CHECKIN", $"input sostenido desde {State.ActivityStart:HH:mm:ss}");
            }
        }
        else State.ActivityStart = null;

        // A meeting in Teams (already stable: the witness debounces it) is work even if it is on another device.
        if (_config.TeamsMeetingChecksIn && DwellOk(now)
            && votes.FirstOrDefault(v => v.Witness == "teams" && v.Strength >= Strength.Strong) is { } meeting)
        {
            if (State.EventsToday >= _config.MaxEventsPerDay) return MaxEventsAlert(DateOnly.FromDateTime(now.LocalDateTime));
            State.SyntheticInputAt = now; // the idle time (and the witness caps) count from the start of the meeting
            return new Decision(DecisionKind.CheckIn, now, "TEAMS_CHECKIN", $"Teams en reunión sin usar este equipo ({meeting.Detail})");
        }
        return Decision.Nothing();
    }

    /// <summary>
    /// Win+L: no immediate checkout. Locking is a keystroke, so it is the last presence; if the lock lasts the idle
    /// threshold, the idle logic checks out stamped with that time. A short lock (coffee) is work.
    /// </summary>
    public Decision OnLock(DateTimeOffset now)
    {
        RollDay(now);
        State.LockedAt = now;
        if (!State.CheckedIn || !_calendar.IsWithinWindow(now)) return Decision.Nothing();
        State.LastPresenceAt = Max(now, State.LastPresenceAt);
        return Decision.Nothing("LOCK", $"pantalla bloqueada: salida solo si dura {_config.IdleThresholdMinutes} min o más, con la hora del bloqueo");
    }

    /// <summary>
    /// Remote desktop disconnected: checkout only if not reconnected within RemoteDisconnectGraceSeconds (a quick reconnect
    /// is not a departure). With the day's target already met (<paramref name="dayDone"/>) it is the end of the day: checkout
    /// at once, before the machine can suspend.
    /// </summary>
    public Decision OnRemoteDisconnect(DateTimeOffset now, bool dayDone = false)
    {
        RollDay(now);
        if (!State.CheckedIn) return Decision.Nothing();
        if (dayDone && _config.RemoteDisconnectEndsDoneDay && _calendar.IsWithinWindow(now))
        {
            ClearGrace();
            State.RemoteDisconnectAt = null;
            return new Decision(DecisionKind.CheckOut, now, "REMOTE_DISCONNECT", "escritorio remoto cerrado con el objetivo del día cumplido: salida inmediata");
        }
        State.RemoteDisconnectAt ??= now;
        return Decision.Nothing();
    }

    /// <summary>
    /// Unlock / remote reconnect / console connect: a deliberate action at the keyboard, so it counts as presence
    /// right away (no need for sustained input, minimum dwell not applied). Cancels a pending remote-disconnect checkout.
    /// A pause (e.g. the one after the scheduled checkout) blocks the check-in: on 2026-11-23 a reconnect at 22:15, after
    /// the 21:27 scheduled checkout, would have reopened the day and the laptop slept with it open until 09:26.
    /// </summary>
    public Decision OnSessionActive(DateTimeOffset now, string why, bool paused = false)
    {
        RollDay(now);
        State.RemoteDisconnectAt = null;
        State.LockedAt = null;
        if (State.CheckedIn)
        {
            State.LastPresenceAt = now;
            return CancelGraceIfAny(why);
        }
        if (paused || State.ManualCheckOutAt is not null || !_calendar.IsWithinWindow(now)) return Decision.Nothing();
        if (State.EventsToday >= _config.MaxEventsPerDay) return MaxEventsAlert(DateOnly.FromDateTime(now.LocalDateTime));
        return new Decision(DecisionKind.CheckIn, now, "SESSION_CHECKIN", why);
    }

    /// <summary>
    /// The process did not run between <paramref name="lastAlive"/> and now: sleep, Modern Standby (which sends no suspend
    /// notification to desktop apps), hibernation. Checkout at the last presence only if the absence reached the idle
    /// threshold; a shorter one (screen off for a few minutes) is work, and the idle logic keeps watching from there.
    /// </summary>
    public Decision OnResumeFromGap(DateTimeOffset now, DateTimeOffset lastAlive)
    {
        if (now - lastAlive >= Threshold) State.ManualCheckOutAt = null;
        if (!State.CheckedIn || !_calendar.IsWithinWindow(lastAlive)) return Decision.Nothing();
        // Checked in after the gap began (e.g. a remote reconnect checked in before the first tick noticed the clock
        // jump): the gap was not spent checked in, so there is nothing to close. On 2026-12-22 a reconnect at 09:41:42
        // checked in and the gap 22:13–09:41 checked out one second later. (LastPresenceAt cannot be used: a paused or
        // vetoed tick sets it to the tick time, which is exactly lastAlive.)
        if (State.LastTransitionAt is { } opened && opened > lastAlive) return Decision.Nothing();
        var presence = State.LastPresenceAt is { } p && p < lastAlive ? p : lastAlive;
        if (now - presence < Threshold)
            return Decision.Nothing("SLEEP_SHORT", $"suspensión corta ({lastAlive.LocalDateTime:HH:mm}–{now.LocalDateTime:HH:mm}): no se marca salida");
        ClearGrace();
        State.RemoteDisconnectAt = null;
        return new Decision(DecisionKind.CheckOut, now, "SLEEP_CHECKOUT",
            $"el equipo estuvo suspendido de {lastAlive.LocalDateTime:HH:mm} a {now.LocalDateTime:HH:mm}");
    }

    /// <summary>Shutdown / logoff: immediate and synchronous, dwell ignored. (A suspend is judged on resume: OnResumeFromGap.)</summary>
    public Decision OnPowerDown(DateTimeOffset now, string why)
    {
        if (!State.CheckedIn || !_calendar.IsWithinWindow(now)) return Decision.Nothing();
        ClearGrace();
        return new Decision(DecisionKind.CheckOut, now, "POWER_CHECKOUT", why);
    }

    /// <summary>"Marcar ahora" from the grace toast.</summary>
    public Decision CheckoutNow(DateTimeOffset now)
    {
        if (!State.CheckedIn) return Decision.Nothing();
        ClearGrace();
        return new Decision(DecisionKind.CheckOut, now, "TOAST_CHECKOUT", "pedido desde la notificación");
    }

    /// <summary>A mark made by hand (tray, CLI, toast). In shadow mode the simulation does not adopt it, but a checkout
    /// still means "do not check me in because of activity": the agent asks instead.</summary>
    public void ManualMark(bool checkIn, DateTimeOffset now) => State.ManualCheckOutAt = checkIn ? null : now;

    /// <summary>"Sigo aquí": counts as an input now.</summary>
    public void Stay(DateTimeOffset now)
    {
        State.SyntheticInputAt = now;
        State.LastPresenceAt = now;
        ClearGrace();
    }

    public void Applied(Decision d, DateTimeOffset now)
    {
        if (d.Kind is not (DecisionKind.CheckIn or DecisionKind.CheckOut)) return;
        RollDay(now);
        State.CheckedIn = d.Kind == DecisionKind.CheckIn;
        if (State.CheckedIn) State.ManualCheckOutAt = null;
        State.LastTransitionAt = now;
        State.EventsToday++;
        State.ActivityStart = null;
        State.LastPresenceAt = State.CheckedIn ? now : null;
        State.LastVetoKey = null;
        State.RemoteDisconnectAt = null;
        ClearGrace();
    }

    /// <summary>Adopts the server's view (portal or CLI marks, start-up reconcile).</summary>
    public bool Reconcile(bool checkedIn, DateTimeOffset? at, DateTimeOffset now)
    {
        if (checkedIn) State.ManualCheckOutAt = null;
        if (State.CheckedIn == checkedIn) return false;
        // In → out not done by the agent: you checked out yourself (portal, CLI, tray).
        if (State.CheckedIn && !checkedIn) State.ManualCheckOutAt = now;
        State.CheckedIn = checkedIn;
        State.LastTransitionAt = at ?? now;
        State.LastPresenceAt = checkedIn ? now : null;
        State.ActivityStart = null;
        ClearGrace();
        return true;
    }

    bool DwellOk(DateTimeOffset now) =>
        State.LastTransitionAt is null || now - State.LastTransitionAt >= TimeSpan.FromMinutes(_config.MinDwellMinutes);

    Decision MaxEventsAlert(DateOnly today)
    {
        if (State.MaxAlertDay == today) return Decision.Nothing();
        State.MaxAlertDay = today;
        return new Decision(DecisionKind.Alert, default, "MAX_EVENTS",
            $"se alcanzaron {_config.MaxEventsPerDay} eventos hoy: dejo de marcar automáticamente (posible flapping)");
    }

    Decision CancelGraceIfAny(string why)
    {
        if (State.GraceDeadline is null) return Decision.Nothing();
        ClearGrace();
        return new Decision(DecisionKind.GraceCancel, default, "GRACE_CANCEL", why);
    }

    void ClearGrace()
    {
        State.GraceDeadline = null;
        State.GraceCheckoutAt = null;
    }

    void RollDay(DateTimeOffset now)
    {
        var day = DateOnly.FromDateTime(now.LocalDateTime);
        if (State.EventsDay == day) return;
        State.EventsDay = day;
        State.EventsToday = 0;
        if (State.ManualCheckOutAt is { } m && DateOnly.FromDateTime(m.LocalDateTime) != day) State.ManualCheckOutAt = null;
    }

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset? b) => b is { } v && v > a ? v : a;
}
