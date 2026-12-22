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
    public void Idle_checkout_goes_through_grace_and_is_stamped_when_decided()
    {
        CheckedInAt(T.At(8, 0));
        var lastInput = T.At(12, 0);
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(12, 29), lastInput, None, false).Kind);
        var grace = _engine.Tick(T.At(12, 30), lastInput, None, false);
        Assert.Equal(DecisionKind.GraceStart, grace.Kind);
        Assert.Equal(T.At(12, 30), grace.At);
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(12, 30, 30), lastInput, None, false).Kind);
        var checkout = _engine.Tick(T.At(12, 31), lastInput, None, false);
        Assert.Equal(DecisionKind.CheckOut, checkout.Kind);
        Assert.Equal(T.At(12, 31), checkout.At);
    }

    [Fact]
    public void Input_during_grace_cancels_it()
    {
        CheckedInAt(T.At(8, 0));
        Assert.Equal(DecisionKind.GraceStart, _engine.Tick(T.At(12, 30), T.At(12, 0), None, false).Kind);
        Assert.Equal(DecisionKind.GraceCancel, _engine.Tick(T.At(12, 30, 20), T.At(12, 30, 18), None, false).Kind);
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(12, 31, 30), T.At(12, 30, 18), None, false).Kind);
    }

    [Fact]
    public void Stay_button_postpones_checkout()
    {
        CheckedInAt(T.At(8, 0));
        Assert.Equal(DecisionKind.GraceStart, _engine.Tick(T.At(12, 30), T.At(12, 0), None, false).Kind);
        _engine.Stay(T.At(12, 30, 30));
        Assert.Null(RunUntil(T.At(12, 30, 35), T.At(12, 59), T.At(12, 0), _ => None, DecisionKind.CheckOut));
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
        Assert.InRange(d!.At, meetingEnd, meetingEnd.AddMinutes(2));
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
        Assert.InRange(d!.At, T.At(13, 45), T.At(13, 47));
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
    public void Available_idle_is_a_weak_witness_that_does_not_extend_the_30_minute_pause()
    {
        CheckedInAt(T.At(8, 0));
        var d = RunUntil(T.At(10, 0), T.At(10, 45), T.At(10, 0), _ => [TeamsIdle], DecisionKind.GraceStart);
        Assert.NotNull(d);
        Assert.Equal(T.At(10, 30), d!.At);
    }

    [Fact]
    public void Forgotten_watch_build_cannot_create_a_14_hour_shift()
    {
        CheckedInAt(T.At(8, 0));
        var d = RunUntil(T.At(18, 0), T.At(19, 30), T.At(18, 0), _ => [Build, Claude], DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.True(d!.At <= T.At(19, 2), "Claude cap (60m) bounds the checkout");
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
        Assert.Equal(T.At(23, 0, 5), d.At);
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
    public void Short_lock_is_work_and_does_not_check_out()
    {
        CheckedInAt(T.At(9, 0));
        Assert.Equal(DecisionKind.None, _engine.OnLock(T.At(10, 14)).Kind);
        Assert.Null(RunUntil(T.At(10, 14), T.At(10, 27), T.At(10, 13, 50), _ => None, DecisionKind.CheckOut));
        Assert.Equal(DecisionKind.None, _engine.OnSessionActive(T.At(10, 27), "desbloqueo de sesión").Kind);
        Assert.True(_engine.State.CheckedIn);
    }

    [Fact]
    public void Long_lock_checks_out_once_the_threshold_is_reached()
    {
        CheckedInAt(T.At(9, 0));
        _engine.OnLock(T.At(10, 14));
        Assert.Null(RunUntil(T.At(10, 14), T.At(10, 43), T.At(10, 13, 50), _ => None, DecisionKind.CheckOut));
        var d = RunUntil(T.At(10, 43), T.At(10, 50), T.At(10, 13, 50), _ => None, DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.InRange(d!.At, T.At(10, 44), T.At(10, 45));
    }

    [Fact]
    public void While_locked_only_a_call_postpones_the_checkout()
    {
        CheckedInAt(T.At(9, 0));
        _engine.OnLock(T.At(10, 0));
        var d = RunUntil(T.At(10, 0), T.At(10, 40), T.At(10, 0), _ => [Claude, Build], DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.InRange(d!.At, T.At(10, 30), T.At(10, 32));

        _engine.OnSessionActive(T.At(11, 0), "desbloqueo");
        _engine.OnLock(T.At(11, 0));
        Assert.Null(RunUntil(T.At(11, 0), T.At(11, 50), T.At(11, 0), _ => [Mic], DecisionKind.CheckOut));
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
    public void Work_day_left_open_overnight_is_closed_on_the_next_tick()
    {
        // Tuesday 13: check-in 22:12, last activity 22:30, then Modern Standby until Wednesday 08:57.
        _engine.Applied(new Decision(DecisionKind.CheckIn, T.At(22, 12, day: 13), "", ""), T.At(22, 12, day: 13));
        _engine.Tick(T.At(22, 30, day: 13), T.At(22, 30, day: 13), None, false);
        var d = _engine.Tick(T.At(8, 59, day: 14), T.At(8, 59, day: 14), None, false);
        Assert.Equal(DecisionKind.CheckOut, d.Kind);
        Assert.Equal("WORK_END", d.Code);
        Assert.Equal(T.At(8, 59, day: 14), d.At);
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
    public void Short_sleep_is_work_and_does_not_check_out()
    {
        CheckedInAt(T.At(9, 0));
        _engine.Tick(T.At(12, 10), T.At(12, 10), None, false);
        var d = _engine.OnResumeFromGap(T.At(12, 25), T.At(12, 12));
        Assert.Equal(DecisionKind.None, d.Kind);
        Assert.Equal("SLEEP_SHORT", d.Code);
        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(12, 25, 5), T.At(12, 25, 5), None, false).Kind);
        Assert.True(_engine.State.CheckedIn);
    }

    [Fact]
    public void Short_sleep_without_return_checks_out_once_the_threshold_is_reached()
    {
        CheckedInAt(T.At(9, 0));
        _engine.Tick(T.At(12, 10), T.At(12, 10), None, false);
        _engine.OnResumeFromGap(T.At(12, 25), T.At(12, 12));
        var d = RunUntil(T.At(12, 25), T.At(12, 45), T.At(12, 10), _ => None, DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.InRange(d!.At, T.At(12, 40), T.At(12, 42));
    }

    [Fact]
    public void Long_sleep_checks_out_on_resume()
    {
        CheckedInAt(T.At(9, 0));
        _engine.Tick(T.At(12, 10), T.At(12, 10), None, false);
        var d = _engine.OnResumeFromGap(T.At(13, 30), T.At(12, 12));
        Assert.Equal(DecisionKind.CheckOut, d.Kind);
        Assert.Equal(T.At(13, 30), d.At);
    }

    [Fact]
    public void Reconnect_check_in_before_the_gap_is_detected_is_not_undone_by_it()
    {
        // 2026-12-22: checkout at 20:47, laptop slept at 22:13, remote reconnect next morning checked in
        // and the clock jump noticed one second later checked out again.
        CheckedInAt(T.At(9, 0));
        _engine.Applied(new Decision(DecisionKind.CheckOut, T.At(20, 47), "SCHEDULED", "salida programada"), T.At(20, 47));
        var lastAlive = T.At(22, 13, 18);
        var checkIn = _engine.OnSessionActive(T.At(9, 41, 42, day: 6), "reconexión de escritorio remoto");
        Assert.Equal(DecisionKind.CheckIn, checkIn.Kind);
        _engine.Applied(checkIn, T.At(9, 41, 42, day: 6));

        var d = _engine.OnResumeFromGap(T.At(9, 41, 43, day: 6), lastAlive);

        Assert.NotEqual(DecisionKind.CheckOut, d.Kind);
        Assert.True(_engine.State.CheckedIn);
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
    public void Remote_desktop_closed_for_good_checks_out_after_the_grace()
    {
        CheckedInAt(T.At(9, 0));
        _engine.OnRemoteDisconnect(T.At(9, 32, 48));
        var d = RunUntil(T.At(9, 32, 50), T.At(9, 50), T.At(9, 32, 40), _ => None, DecisionKind.CheckOut);
        Assert.NotNull(d);
        Assert.Equal("REMOTE_DISCONNECT", d!.Code);
        Assert.InRange(d.At, T.At(9, 47, 48), T.At(9, 47, 55)); // 15 min of grace
    }

    [Fact]
    public void After_a_manual_checkout_activity_does_not_check_in_until_you_leave()
    {
        CheckedInAt(T.At(9, 0));
        _engine.Reconcile(false, T.At(18, 0), T.At(18, 0)); // you checked out (portal / tray)
        Assert.NotNull(_engine.State.ManualCheckOutAt);
        for (var now = T.At(18, 0, 5); now <= T.At(18, 40); now = now.AddSeconds(5)) // you keep typing
            Assert.NotEqual(DecisionKind.CheckIn, _engine.Tick(now, now, None, false).Kind);
        Assert.Equal(DecisionKind.None, _engine.OnSessionActive(T.At(18, 41), "reconexión").Kind);

        Assert.Equal(DecisionKind.None, _engine.Tick(T.At(19, 15), T.At(18, 41), None, false).Kind); // away 34 min
        Assert.Null(_engine.State.ManualCheckOutAt);
        Assert.Equal(DecisionKind.CheckIn, _engine.OnSessionActive(T.At(19, 16), "reconexión").Kind);
    }

    [Fact]
    public void A_manual_check_in_or_a_new_day_clears_the_manual_checkout()
    {
        _engine.ManualMark(false, T.At(18, 0));
        _engine.ManualMark(true, T.At(18, 5));
        Assert.Null(_engine.State.ManualCheckOutAt);
        _engine.ManualMark(false, T.At(18, 0));
        _engine.Tick(T.At(9, 0, day: 10), T.At(9, 0, day: 10), None, false);
        Assert.Null(_engine.State.ManualCheckOutAt);
    }

    [Fact]
    public void A_reconnect_during_a_pause_does_not_check_in()
    {
        // Real case 2026-11-23: scheduled checkout 21:27 (pause until 23:00), reconnect at 22:15 to check something.
        _engine.Applied(new Decision(DecisionKind.CheckOut, T.At(21, 27), "", ""), T.At(21, 27));
        Assert.Equal(DecisionKind.None, _engine.OnSessionActive(T.At(22, 15), "reconexión", paused: true).Kind);
        Assert.Equal(DecisionKind.CheckIn, _engine.OnSessionActive(T.At(22, 16), "reconexión").Kind);
    }

    [Fact]
    public void Remote_desktop_closed_with_the_day_done_checks_out_at_once()
    {
        // Real case 2026-11-18: closed at 20:45:07 with 8h done, the laptop suspended 9 s later.
        CheckedInAt(T.At(9, 0));
        var d = _engine.OnRemoteDisconnect(T.At(20, 45, 7), dayDone: true);
        Assert.Equal(DecisionKind.CheckOut, d.Kind);
        Assert.Equal(T.At(20, 45, 7), d.At);

        _config.RemoteDisconnectEndsDoneDay = false;
        var e = new DecisionEngine(_config, new WorkCalendar(_config));
        e.Reconcile(true, T.At(9, 0), T.At(9, 0));
        Assert.Equal(DecisionKind.None, e.OnRemoteDisconnect(T.At(20, 45, 7), dayDone: true).Kind);
    }

    [Fact]
    public void Remote_desktop_reopened_within_15_min_leaves_no_marks()
    {
        // Real case 2026-11-12: closed 14:55, reopened 14:58 → with the old 2 min it checked out and in again.
        CheckedInAt(T.At(9, 0));
        _engine.OnRemoteDisconnect(T.At(14, 55, 28));
        Assert.Null(RunUntil(T.At(14, 55, 30), T.At(14, 58, 45), T.At(14, 55, 20), _ => None, DecisionKind.CheckOut));
        Assert.Equal(DecisionKind.None, _engine.OnSessionActive(T.At(14, 58, 47), "reconexión").Kind);
    }

    [Fact]
    public void A_Teams_meeting_on_another_device_checks_in_and_out()
    {
        // Real case 2026-11-11: out since 14:05, meeting on the personal laptop 14:30–15:39, this machine untouched.
        _engine.Applied(new Decision(DecisionKind.CheckOut, T.At(14, 5), "", ""), T.At(14, 5));
        var lastInput = T.At(13, 29);
        var meeting = (DateTimeOffset t) => t >= T.At(14, 30) && t < T.At(15, 39) ? [TeamsBusy] : None;
        var d = RunUntil(T.At(14, 20), T.At(14, 40), lastInput, meeting, DecisionKind.CheckIn);
        Assert.Equal("TEAMS_CHECKIN", d!.Code);
        Assert.Equal(T.At(14, 30), d.At);
        _engine.Applied(d, d.At);
        Assert.Null(RunUntil(T.At(14, 30, 5), T.At(15, 38), lastInput, meeting, DecisionKind.CheckOut)); // the meeting holds
        var o = RunUntil(T.At(15, 39), T.At(15, 45), lastInput, meeting, DecisionKind.CheckOut);
        Assert.Equal("IDLE_CHECKOUT", o!.Code); // meeting over, nobody at this machine
    }

    [Fact]
    public void A_Teams_meeting_does_not_check_in_when_disabled()
    {
        _config.TeamsMeetingChecksIn = false;
        Assert.Null(RunUntil(T.At(14, 0), T.At(14, 30), T.At(9, 0), _ => [TeamsBusy], DecisionKind.CheckIn));
    }

    [Fact]
    public void Unlock_or_reconnect_checks_in_immediately_even_right_after_a_lock()
    {
        _engine.Applied(new Decision(DecisionKind.CheckIn, T.At(9, 0), "", ""), T.At(9, 0));
        _engine.OnLock(T.At(10, 0));
        _engine.Applied(new Decision(DecisionKind.CheckOut, T.At(10, 0), "", ""), T.At(10, 0));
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
