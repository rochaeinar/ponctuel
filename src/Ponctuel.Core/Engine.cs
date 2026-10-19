namespace Ponctuel.Core;

public enum DecisionKind { None, CheckIn, GraceStart, GraceCancel, CheckOut, Alert }

/// <summary>What the engine wants done. <see cref="At"/> is the time to stamp on the event (backdated checkouts).</summary>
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
}

/// <summary>
/// The state machine of plan §4 with the witness quorum of §5. Pure: no I/O, the clock comes in as arguments.
///  • Real input is the primary witness. Secondary witnesses can only postpone a checkout, up to their cap
///    counted from the last real input, never trigger a check-in, never extend past WORK_END.
///  • Outside the work window (Mon–Fri 07:00–23:00, holidays excluded) no automatic event is produced.
///  • Checkouts are stamped with the last moment of presence (BackdateCheckout).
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
        return State.CheckedIn ? TickCheckedIn(now, input, idle, votes, paused) : TickCheckedOut(now, input, idle, paused);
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
            var dayEnd = _calendar.WorkEndOf(opened);
            var presence = State.LastPresenceAt is { } p && p < dayEnd ? p : dayEnd;
            return new Decision(DecisionKind.CheckOut, _config.BackdateCheckout ? presence : dayEnd, "WORK_END",
                $"la jornada del {opened.LocalDateTime:dd/MM} quedó abierta: se cierra con la última presencia de ese día");
        }

        // Remote desktop disconnected and not reconnected within the grace: checkout at the disconnect time.
        if (State.RemoteDisconnectAt is { } gone && now - gone >= TimeSpan.FromSeconds(_config.RemoteDisconnectGraceSeconds))
        {
            State.RemoteDisconnectAt = null;
            if (_calendar.IsWithinWindow(gone))
            {
                ClearGrace();
                return new Decision(DecisionKind.CheckOut, gone, "REMOTE_DISCONNECT", $"escritorio remoto desconectado desde {gone.LocalDateTime:HH:mm:ss} sin reconexión");
            }
        }

        // WORK_END: forced close, only for a check-in that started before the end of a work day.
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var workEnd = _calendar.WorkEndOf(now);
        if (_calendar.IsWorkDay(today) && now >= workEnd && (State.LastTransitionAt is null || State.LastTransitionAt < workEnd))
        {
            ClearGrace();
            var presence = Max(input, State.LastPresenceAt);
            var at = presence < workEnd ? presence : workEnd;
            return new Decision(DecisionKind.CheckOut, _config.BackdateCheckout ? at : workEnd, "WORK_END", $"cierre forzado de la jornada ({workEnd:HH:mm})");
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

        var checkoutAt = _config.BackdateCheckout ? Max(input, State.LastPresenceAt) : now;
        if (State.GraceDeadline is null)
        {
            State.GraceDeadline = now.AddSeconds(_config.GraceWindowSeconds);
            State.GraceCheckoutAt = checkoutAt;
            return new Decision(DecisionKind.GraceStart, checkoutAt, "GRACE_START",
                $"{Spanish.Duration(idle)} sin input, ningún testigo en contra{cappedNote}; {_config.GraceWindowSeconds}s para cancelar");
        }
        if (now >= State.GraceDeadline)
        {
            var at = State.GraceCheckoutAt ?? checkoutAt;
            ClearGrace();
            return new Decision(DecisionKind.CheckOut, at, "IDLE_CHECKOUT", $"inactividad{cappedNote}{(at < now ? " (backdated)" : "")}");
        }
        return Decision.Nothing();
    }

    Decision TickCheckedOut(DateTimeOffset now, DateTimeOffset input, TimeSpan idle, bool paused)
    {
        ClearGrace();
        if (!_calendar.IsWithinWindow(now) || paused || idle > ActiveWindow)
        {
            State.ActivityStart = null;
            return Decision.Nothing();
        }
        State.ActivityStart ??= input;
        if (input - State.ActivityStart < Debounce) return Decision.Nothing();
        if (!DwellOk(now)) return Decision.Nothing();
        if (State.EventsToday >= _config.MaxEventsPerDay) return MaxEventsAlert(DateOnly.FromDateTime(now.LocalDateTime));
        return new Decision(DecisionKind.CheckIn, now, "ACTIVITY_CHECKIN", $"input sostenido desde {State.ActivityStart:HH:mm:ss}");
    }

    /// <summary>Win+L: immediate checkout (respecting dwell; otherwise the idle logic takes over and backdates).</summary>
    public Decision OnLock(DateTimeOffset now)
    {
        RollDay(now);
        if (!State.CheckedIn || !_calendar.IsWithinWindow(now) || !DwellOk(now)) return Decision.Nothing();
        if (State.EventsToday >= _config.MaxEventsPerDay) return MaxEventsAlert(DateOnly.FromDateTime(now.LocalDateTime));
        return new Decision(DecisionKind.CheckOut, now, "LOCK_CHECKOUT", "bloqueo de sesión");
    }

    /// <summary>Remote desktop disconnected: checkout only if not reconnected within RemoteDisconnectGraceSeconds (a quick reconnect, e.g. to change monitors, is not a departure).</summary>
    public void OnRemoteDisconnect(DateTimeOffset now)
    {
        if (State.CheckedIn) State.RemoteDisconnectAt ??= now;
    }

    /// <summary>
    /// Unlock / remote reconnect / console connect: a deliberate action at the keyboard, so it counts as presence
    /// right away (no need for sustained input, minimum dwell not applied). Cancels a pending remote-disconnect checkout.
    /// </summary>
    public Decision OnSessionActive(DateTimeOffset now, string why)
    {
        RollDay(now);
        State.RemoteDisconnectAt = null;
        if (State.CheckedIn)
        {
            State.LastPresenceAt = now;
            return CancelGraceIfAny(why);
        }
        if (!_calendar.IsWithinWindow(now)) return Decision.Nothing();
        if (State.EventsToday >= _config.MaxEventsPerDay) return MaxEventsAlert(DateOnly.FromDateTime(now.LocalDateTime));
        return new Decision(DecisionKind.CheckIn, now, "SESSION_CHECKIN", why);
    }

    /// <summary>
    /// The process did not run between <paramref name="lastAlive"/> and now: sleep, Modern Standby (which sends no suspend
    /// notification to desktop apps), hibernation. Treated like a suspend that happened at the last sign of life.
    /// </summary>
    public Decision OnResumeFromGap(DateTimeOffset now, DateTimeOffset lastAlive)
    {
        if (!State.CheckedIn || !_calendar.IsWithinWindow(lastAlive)) return Decision.Nothing();
        ClearGrace();
        State.RemoteDisconnectAt = null;
        var presence = State.LastPresenceAt is { } p && p < lastAlive ? p : lastAlive;
        return new Decision(DecisionKind.CheckOut, _config.BackdateCheckout ? presence : lastAlive, "SLEEP_CHECKOUT",
            $"el equipo estuvo suspendido de {lastAlive.LocalDateTime:HH:mm} a {now.LocalDateTime:HH:mm}");
    }

    /// <summary>Suspend / shutdown / logoff: immediate and synchronous, dwell ignored.</summary>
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
        var at = State.GraceCheckoutAt ?? now;
        ClearGrace();
        return new Decision(DecisionKind.CheckOut, at, "TOAST_CHECKOUT", "pedido desde la notificación");
    }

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
        if (State.CheckedIn == checkedIn) return false;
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
    }

    static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset? b) => b is { } v && v > a ? v : a;
}
