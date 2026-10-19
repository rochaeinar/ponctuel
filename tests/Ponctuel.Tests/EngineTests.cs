using Ponctuel.Core;

namespace Ponctuel.Tests;

/// <summary>State machine + witness quorum (plan §4, §5, §13 witness scenarios), all in shadow: no I/O.</summary>
public class EngineTests
{
    static readonly IReadOnlyList<Vote> None = [];
    readonly PonctuelConfig _config = new();
    readonly DecisionEngine _engine;

    public EngineTests() => _engine = new DecisionEngine(_config, new WorkCalendar(_config));

    void CheckedInAt(DateTimeOffset at) => _engine.Reconcile(true, at, at);

    static Vote Mic => new("miccam", Strength.Strong, 120, "mic:Teams");
    static Vote TeamsBusy => new("teams", Strength.Strong, 240, "Busy");
    static Vote TeamsIdle => new("teams", Strength.Weak, 30, "AvailableIdle");
    static Vote Claude => new("claude", Strength.Medium, 60, "transcript");
    static Vote Build => new("build:build/test", Strength.Weak, 45, "vitest");

    /// <summary>Runs ticks every 5 s from <paramref name="from"/> to <paramref name="to"/> and returns the first non-trivial decision.</summary>
    Decision? RunUntil(DateTimeOffset from, DateTimeOffset to, DateTimeOffset lastInput, Func<DateTimeOffset, IReadOnlyList<Vote>> votes, DecisionKind wanted)
    {
        for (var now = from; now <= to; now = now.AddSeconds(5))
        {
            var d = _engine.Tick(now, lastInput, votes(now), paused: false);
            if (d.Kind == wanted) return d;
            if (d.Kind is DecisionKind.CheckIn or DecisionKind.CheckOut) _engine.Applied(d, now);
        }
        return null;
    }

    [Fact]
    public void Sustained_activity_checks_in()
    {
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(8, 0, 0), T.At(8, 0, 0), None, false).Kind);
        var d = _engine.Tick(T.At(8, 0, 5), T.At(8, 0, 5), None, false);
        Assert.Equal(DecisionKind.CheckIn, d.Kind);
    }

    [Fact]
    public void A_single_mouse_bump_does_not_check_in()
    {
        var bump = T.At(8, 0, 0);
        for (var s = 0; s <= 60; s += 5)
            Assert.Equal(DecisionKind.None, _engine.Tick(bump.AddSeconds(s), bump, None, false).Kind);
    }

    [Fact]
    public void Idle_checkout_goes_through_grace_and_is_backdated_to_last_input()
    {
        CheckedInAt(T.At(8, 0));
        var lastInput = T.At(12, 0);
        var grace = _engine.Tick(T.At(12, 15), lastInput, None, false);
        Assert.Equal(DecisionKind.GraceStart, grace.Kind);
        Assert.Equal(lastInput, grace.At);
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(12, 15, 30), lastInput, None, false).Kind);
        var checkout = _engine.Tick(T.At(12, 16), lastInput, None, false);
        Assert.Equal(DecisionKind.CheckOut, checkout.Kind);
        Assert.Equal(lastInput, checkout.At);
    }

    [Fact]
    public void Input_during_grace_cancels_it()
    {
        CheckedInAt(T.At(8, 0));
        Assert.Equal(DecisionKind.GraceStart, _engine.Tick(T.At(12, 15), T.At(12, 0), None, false).Kind);
        Assert.Equal(DecisionKind.GraceCancel, _engine.Tick(T.At(12, 15, 20), T.At(12, 15, 18), None, false).Kind);
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(12, 16, 30), T.At(12, 15, 18), None, false).Kind);
    }

    [Fact]
    public void Stay_button_postpones_checkout()
    {
        CheckedInAt(T.At(8, 0));
        Assert.Equal(DecisionKind.GraceStart, _engine.Tick(T.At(12, 15), T.At(12, 0), None, false).Kind);
        _engine.Stay(T.At(12, 15, 30));
        Assert.Null(RunUntil(T.At(12, 15, 35), T.At(12, 30), T.At(12, 0), _ => None, DecisionKind.CheckOut));
    }

    [Fact]
    public void Meeting_with_mic_on_does_not_check_out()
    {
        CheckedInAt(T.At(8, 0));
        Assert.Null(RunUntil(T.At(10, 0), T.At(10, 45), T.At(10, 0), _ => [Mic], DecisionKind.GraceStart));
    }

    [Fact]
    public void Witness_ending_checks_out_at_the_end_of_the_meeting()
    {
        CheckedInAt(T.At(8, 0));
        var meetingEnd = T.At(10, 45);
        var d = RunUntil(T.At(10, 0), T.At(11, 30), T.At(10, 0), now => now < meetingEnd ? [TeamsBusy] : None, DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.InRange(d!.At, meetingEnd.AddSeconds(-10), meetingEnd);
    }

    static Vote TeamsGreen => TeamsWitness.Classify("Available", machineIdle: true, new WitnessSettings())!;

    [Fact]
    public void Teams_green_keeps_check_in_while_away_less_than_an_hour()
    {
        CheckedInAt(T.At(8, 0));
        Assert.Null(RunUntil(T.At(15, 0), T.At(15, 55), T.At(15, 0), _ => [TeamsGreen], DecisionKind.GraceStart));
    }

    [Fact]
    public void Lunch_with_Teams_stuck_on_green_counts_at_most_one_hour()
    {
        // 2026-10-06: left at 12:45, Teams stayed green until ~13:40.
        CheckedInAt(T.At(9, 0));
        var d = RunUntil(T.At(12, 45), T.At(15, 0), T.At(12, 45), _ => [TeamsGreen], DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.InRange(d!.At, T.At(13, 44), T.At(13, 45));
    }

    [Fact]
    public void Teams_busy_respects_the_four_hour_cap()
    {
        CheckedInAt(T.At(8, 0));
        var d = RunUntil(T.At(9, 0), T.At(14, 30), T.At(9, 0), _ => [TeamsBusy], DecisionKind.GraceStart);
        Assert.NotNull(d);
        Assert.Contains("techo alcanzado", d!.Detail);
        Assert.InRange(d.At, T.At(12, 59), T.At(13, 0));
    }

    [Fact]
    public void Available_idle_is_a_weak_witness_capped_at_30_minutes()
    {
        CheckedInAt(T.At(8, 0));
        var d = RunUntil(T.At(10, 0), T.At(10, 45), T.At(10, 0), _ => [TeamsIdle], DecisionKind.GraceStart);
        Assert.NotNull(d);
        Assert.InRange(d!.At, T.At(10, 29), T.At(10, 30));
    }

    [Fact]
    public void Forgotten_watch_build_cannot_create_a_14_hour_shift()
    {
        CheckedInAt(T.At(8, 0));
        var d = RunUntil(T.At(18, 0), T.At(19, 30), T.At(18, 0), _ => [Build, Claude], DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.True(d!.At <= T.At(19, 0), "Claude cap (60m) bounds the stamped time");
    }

    [Fact]
    public void Saturday_activity_never_checks_in()
    {
        Assert.Null(RunUntil(T.At(9, 0, day: 10), T.At(10, 0, day: 10), T.At(9, 0, day: 10), _ => None, DecisionKind.CheckIn));
        for (var now = T.At(9, 0, day: 10); now < T.At(9, 2, day: 10); now = now.AddSeconds(5))
            Assert.Equal(DecisionKind.None, _engine.Tick(now, now, None, false).Kind);
    }

    [Fact]
    public void Holiday_behaves_like_a_weekend()
    {
        _config.Holidays.Add(new DateOnly(2026, 10, 5));
        for (var now = T.At(9, 0); now < T.At(9, 2); now = now.AddSeconds(5))
            Assert.Equal(DecisionKind.None, _engine.Tick(now, now, None, false).Kind);
    }

    [Fact]
    public void Activity_at_0645_waits_until_0700()
    {
        for (var now = T.At(6, 45); now < T.At(7, 0); now = now.AddSeconds(5))
            Assert.Equal(DecisionKind.None, _engine.Tick(now, now, None, false).Kind);
        _engine.Tick(T.At(7, 0, 0), T.At(7, 0, 0), None, false);
        Assert.Equal(DecisionKind.CheckIn, _engine.Tick(T.At(7, 0, 5), T.At(7, 0, 5), None, false).Kind);
    }

    [Fact]
    public void Work_end_forces_the_close()
    {
        CheckedInAt(T.At(8, 0));
        var d = _engine.Tick(T.At(23, 0, 5), T.At(22, 59, 50), None, false);
        Assert.Equal(DecisionKind.CheckOut, d.Kind);
        Assert.Equal("WORK_END", d.Code);
        Assert.True(d.At <= T.At(23, 0));
    }

    [Fact]
    public void Manual_weekend_check_in_is_left_alone()
    {
        CheckedInAt(T.At(10, 0, day: 10));
        Assert.Null(RunUntil(T.At(10, 0, day: 10), T.At(23, 30, day: 10), T.At(10, 0, day: 10), _ => None, DecisionKind.CheckOut));
    }

    [Fact]
    public void Check_in_after_work_end_is_not_closed_again()
    {
        CheckedInAt(T.At(23, 30));
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(23, 50), T.At(23, 31), None, false).Kind);
    }

    [Fact]
    public void Lock_checks_out_but_respects_minimum_dwell()
    {
        _engine.Applied(new Decision(DecisionKind.CheckIn, T.At(8, 0), "", ""), T.At(8, 0));
        Assert.Equal(DecisionKind.None, _engine.OnLock(T.At(8, 1)).Kind);
        Assert.Equal(DecisionKind.CheckOut, _engine.OnLock(T.At(8, 10)).Kind);
    }

    [Fact]
    public void Power_down_ignores_dwell()
    {
        _engine.Applied(new Decision(DecisionKind.CheckIn, T.At(8, 0), "", ""), T.At(8, 0));
        Assert.Equal(DecisionKind.CheckOut, _engine.OnPowerDown(T.At(8, 1), "apagado").Kind);
    }

    [Fact]
    public void Pause_prevents_any_automatic_event()
    {
        CheckedInAt(T.At(8, 0));
        for (var now = T.At(12, 0); now < T.At(13, 0); now = now.AddSeconds(5))
            Assert.Equal(DecisionKind.None, _engine.Tick(now, T.At(11, 0), None, paused: true).Kind);
    }

    [Fact]
    public void Too_many_events_raise_one_alert_and_stop_automating()
    {
        _config.MaxEventsPerDay = 2;
        _config.MinDwellMinutes = 0;
        var now = T.At(8, 0);
        _engine.Applied(new Decision(DecisionKind.CheckIn, now, "", ""), now);
        _engine.Applied(new Decision(DecisionKind.CheckOut, now, "", ""), now);
        _engine.Tick(T.At(9, 0, 0), T.At(9, 0, 0), None, false);
        var d = _engine.Tick(T.At(9, 0, 5), T.At(9, 0, 5), None, false);
        Assert.Equal(DecisionKind.Alert, d.Kind);
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(9, 0, 10), T.At(9, 0, 10), None, false).Kind);
    }

    [Fact]
    public void Absolute_vote_is_never_capped()
    {
        CheckedInAt(T.At(8, 0));
        var pause = new Vote("pause", Strength.Absolute, 1, "pausa");
        Assert.Null(RunUntil(T.At(9, 0), T.At(12, 0), T.At(9, 0), _ => [pause], DecisionKind.GraceStart));
    }

    // ---- 2026-10-14: Modern Standby overnight + remote desktop ----

    [Fact]
    public void Work_day_left_open_overnight_is_closed_at_its_last_presence()
    {
        // Tuesday 13: check-in 22:12, last activity 22:30, then Modern Standby until Wednesday 08:57.
        _engine.Applied(new Decision(DecisionKind.CheckIn, T.At(22, 12, day: 13), "", ""), T.At(22, 12, day: 13));
        _engine.Tick(T.At(22, 30, day: 13), T.At(22, 30, day: 13), None, false);
        var d = _engine.Tick(T.At(8, 59, day: 14), T.At(8, 59, day: 14), None, false);
        Assert.Equal(DecisionKind.CheckOut, d.Kind);
        Assert.Equal("WORK_END", d.Code);
        Assert.Equal(T.At(22, 30, day: 13), d.At);
        _engine.Applied(d, T.At(8, 59, day: 14));
        // ...and the morning activity then checks in normally.
        Assert.NotNull(FirstCheckIn(T.At(9, 3, day: 14)));
    }

    Decision? FirstCheckIn(DateTimeOffset from)
    {
        for (var now = from; now < from.AddMinutes(2); now = now.AddSeconds(5))
        {
            var d = _engine.Tick(now, now, None, false);
            if (d.Kind == DecisionKind.CheckIn) return d;
        }
        return null;
    }

    [Fact]
    public void Sleep_gap_checks_out_at_the_last_presence_before_sleeping()
    {
        CheckedInAt(T.At(9, 0));
        _engine.Tick(T.At(12, 10), T.At(12, 10), None, false);
        var d = _engine.OnResumeFromGap(T.At(13, 30), T.At(12, 12));
        Assert.Equal(DecisionKind.CheckOut, d.Kind);
        Assert.Equal(T.At(12, 10), d.At);
    }

    [Fact]
    public void Quick_remote_desktop_reconnect_is_not_a_departure()
    {
        CheckedInAt(T.At(9, 0));
        _engine.OnRemoteDisconnect(T.At(9, 32, 48));
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(9, 32, 53), T.At(9, 32, 40), None, false).Kind);
        Assert.Equal(DecisionKind.None, _engine.OnSessionActive(T.At(9, 32, 55), "reconexión").Kind);
        Assert.Null(RunUntil(T.At(9, 33), T.At(9, 40), T.At(9, 33), _ => None, DecisionKind.CheckOut));
    }

    [Fact]
    public void Remote_desktop_closed_for_good_checks_out_at_the_disconnect_time()
    {
        CheckedInAt(T.At(9, 0));
        _engine.OnRemoteDisconnect(T.At(9, 32, 48));
        var d = RunUntil(T.At(9, 32, 50), T.At(9, 36), T.At(9, 32, 40), _ => None, DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.Equal("REMOTE_DISCONNECT", d!.Code);
        Assert.Equal(T.At(9, 32, 48), d.At);
    }

    [Fact]
    public void Unlock_or_reconnect_checks_in_immediately_even_right_after_a_lock()
    {
        _engine.Applied(new Decision(DecisionKind.CheckIn, T.At(9, 0), "", ""), T.At(9, 0));
        _engine.Applied(_engine.OnLock(T.At(10, 0)), T.At(10, 0));
        var d = _engine.OnSessionActive(T.At(10, 1), "desbloqueo de sesión");
        Assert.Equal(DecisionKind.CheckIn, d.Kind);
        Assert.Equal("SESSION_CHECKIN", d.Code);
    }

    [Fact]
    public void Unlock_on_saturday_does_not_check_in()
    {
        Assert.Equal(DecisionKind.None, _engine.OnSessionActive(T.At(10, 0, day: 10), "desbloqueo").Kind);
    }
}
