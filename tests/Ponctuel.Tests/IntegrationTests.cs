using Ponctuel.Core;

namespace Ponctuel.Tests;

/// <summary>Write → send → verify and the auth ladder, end to end against ponctuel-fake (plan §11.1, §13).</summary>
public class SenderTests
{
    [Fact]
    public async Task Fresh_event_goes_through_the_automatic_endpoint_and_is_verified()
    {
        using var env = new FakeEnv();
        var r = await env.S.Sender.SubmitAsync(EventType.CheckIn, DateTimeOffset.Now, "test", "test", default);
        Assert.Equal(SubmitOutcome.Sent, r.Outcome);
        var ev = Assert.Single(env.ServerEvents);
        Assert.Equal("web", ev["sourceApp"]!.GetValue<string>());
        Assert.Single(env.S.History.ReadAll());
        Assert.Empty(env.S.Queue.Pending());
    }

    [Fact]
    public async Task Old_event_is_sent_through_the_automatic_endpoint_with_the_current_time()
    {
        // The manual endpoint answers 401 "Only administrators can create manual events" (2026-11-04): never used.
        using var env = new FakeEnv();
        await env.S.Sender.SubmitAsync(EventType.CheckIn, DateTimeOffset.Now.AddHours(-3), "test", "test", default);
        var r = await env.S.Sender.SubmitAsync(EventType.CheckOut, DateTimeOffset.Now.AddMinutes(-20), "test", "late", default);
        Assert.Equal(SubmitOutcome.Sent, r.Outcome);
        var ev = env.ServerEvents.Last();
        Assert.Equal("web", ev["sourceApp"]!.GetValue<string>());
        Assert.True(DateTimeOffset.Now - DateTimeOffset.Parse(ev["userDateTime"]!.GetValue<string>()) < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Network_failure_queues_with_real_time_and_drains_later()
    {
        using var env = new FakeEnv();
        env.Fault("5xx", 20);
        var at = DateTimeOffset.Now;
        var r = await env.S.Sender.SubmitAsync(EventType.CheckIn, at, "test", "test", default);
        Assert.Equal(SubmitOutcome.Queued, r.Outcome);
        Assert.Single(env.S.Queue.Pending());
        Assert.Empty(env.ServerEvents);

        env.Fault("none", 0);
        var drain = await env.S.Sender.DrainAsync(default);
        Assert.Equal(1, drain.Sent);
        Assert.Single(env.ServerEvents);
    }

    [Fact]
    public async Task Two_old_events_in_the_queue_are_both_sent_in_order()
    {
        using var env = new FakeEnv();
        var checkIn = DateTimeOffset.Now.AddHours(-4);
        var checkOut = DateTimeOffset.Now.AddHours(-1);
        env.S.Queue.Append(new QueueRecord { Id = "q-in", Op = QueueOp.Pending, Type = EventType.CheckIn, At = checkIn });
        env.S.Queue.Append(new QueueRecord { Id = "q-out", Op = QueueOp.Pending, Type = EventType.CheckOut, At = checkOut });
        var drain = await env.S.Sender.DrainAsync(default);
        Assert.Equal(2, drain.Sent);
        Assert.All(env.ServerEvents, e => Assert.Equal("web", e["sourceApp"]!.GetValue<string>()));
        var last = await env.S.Api.GetLastEventAsync(FakeBackend.UserId, default);
        Assert.Equal(EventType.CheckOut, last!.Type);
    }

    [Fact]
    public async Task Crash_after_post_before_sent_is_not_duplicated()
    {
        using var env = new FakeEnv();
        var at = DateTimeOffset.Now.AddSeconds(-5);
        env.Backend.Add(FakeBackend.UserId, "checkIn", at, "web");
        env.S.Queue.Append(new QueueRecord { Id = "crash1", Op = QueueOp.Pending, Type = EventType.CheckIn, At = at });
        var drain = await env.S.Sender.DrainAsync(default);
        Assert.Equal(1, drain.Skipped);
        Assert.Single(env.ServerEvents);
        Assert.Empty(env.S.Queue.Pending());
    }

    [Fact]
    public async Task Accepted_but_not_persisted_stays_pending_and_is_resent()
    {
        using var env = new FakeEnv();
        env.Fault("drop", 1);
        var r = await env.S.Sender.SubmitAsync(EventType.CheckIn, DateTimeOffset.Now, "test", "test", default);
        Assert.Equal(SubmitOutcome.Queued, r.Outcome);
        Assert.Empty(env.ServerEvents);
        await env.S.Sender.DrainAsync(default);
        Assert.Single(env.ServerEvents);
    }

    [Fact]
    public async Task Event_older_than_the_server_state_is_dropped_as_stale()
    {
        using var env = new FakeEnv();
        env.Backend.Add(FakeBackend.UserId, "checkIn", DateTimeOffset.Now.AddMinutes(-10), "web");
        string? dropped = null;
        env.S.Sender.Dropped += (_, why) => dropped = why;
        var r = await env.S.Sender.SubmitAsync(EventType.CheckOut, DateTimeOffset.Now.AddHours(-1), "test", "old", default);
        Assert.Equal(SubmitOutcome.Stale, r.Outcome);
        Assert.NotNull(dropped);
        Assert.Single(env.ServerEvents);
    }

    [Fact]
    public async Task Same_state_is_a_no_op()
    {
        using var env = new FakeEnv();
        env.Backend.Add(FakeBackend.UserId, "checkOut", DateTimeOffset.Now.AddHours(-1), "web");
        var r = await env.S.Sender.SubmitAsync(EventType.CheckOut, DateTimeOffset.Now, "test", "test", default);
        Assert.Equal(SubmitOutcome.AlreadyInState, r.Outcome);
        Assert.Single(env.ServerEvents);
    }

    [Fact]
    public async Task Proxy_html_403_is_transient()
    {
        using var env = new FakeEnv();
        env.Fault("html403", 10);
        var r = await env.S.Sender.SubmitAsync(EventType.CheckIn, DateTimeOffset.Now, "test", "test", default);
        Assert.Equal(SubmitOutcome.Queued, r.Outcome);
    }

    [Fact]
    public async Task Server_timeout_is_transient()
    {
        using var env = new FakeEnv();
        env.Fault("timeout", 10);
        var r = await env.S.Sender.SubmitAsync(EventType.CheckIn, DateTimeOffset.Now, "test", "test", default);
        Assert.Equal(SubmitOutcome.Queued, r.Outcome);
        Assert.IsType<ApiException>(r.Error);
    }
}

public class AuthTests
{
    [Fact]
    public async Task Refreshes_before_expiry_and_persists_the_rotated_token()
    {
        var clock = new FakeClock(DateTimeOffset.Now);
        using var env = new FakeEnv(clock);
        var before = env.S.Tokens.Load()!.RefreshToken;
        clock.Advance(TimeSpan.FromSeconds(200)); // 60% of 300 s
        await env.S.Api.GetMeAsync(default);
        var after = env.S.Tokens.Load()!.RefreshToken;
        Assert.NotEqual(before, after);
        Assert.Equal(1, env.Backend.RefreshCount);
    }

    [Fact]
    public async Task No_refresh_while_token_is_fresh()
    {
        using var env = new FakeEnv();
        await env.S.Api.GetMeAsync(default);
        await env.S.Api.GetMeAsync(default);
        Assert.Equal(0, env.Backend.RefreshCount);
    }

    [Fact]
    public async Task Revoked_session_is_terminal_login_required()
    {
        using var env = new FakeEnv(configure: c => c.RefreshAtLifetimePct = 0);
        env.Backend.RevokeAll();
        await Assert.ThrowsAsync<LoginRequiredException>(() => env.S.Auth.GetAccessTokenAsync(default));
    }

    [Fact]
    public async Task Dead_session_starts_recovery_and_is_not_retried_against_keycloak()
    {
        // 2026-11-04: an invalid_grant was swallowed by the tray refresh; the ladder never started and the dead
        // refresh token was sent ~800 times a day.
        var clock = new FakeClock(DateTimeOffset.Now);
        using var env = new FakeEnv(clock);
        env.Backend.RevokeAll();
        clock.Advance(TimeSpan.FromMinutes(6)); // access token expired too
        await Assert.ThrowsAsync<LoginRequiredException>(() => env.S.Api.GetMeAsync(default));
        var state = AuthState.Load(env.S.Paths);
        Assert.Equal(AuthStatus.Recovering, state.Status);
        Assert.NotNull(state.NextSilentAttempt);
        var requests = env.Backend.TokenRequests;
        for (var i = 0; i < 5; i++)
            await Assert.ThrowsAsync<LoginRequiredException>(() => env.S.Api.GetMeAsync(default));
        Assert.Equal(requests, env.Backend.TokenRequests);

        env.Login(); // L3/L4 saves a new token and clears the state
        Assert.Equal(FakeBackend.UserId, (await env.S.Api.GetMeAsync(default)).Id);
    }

    [Fact]
    public async Task Missing_token_is_login_required()
    {
        using var env = new FakeEnv();
        env.S.Tokens.Delete();
        await Assert.ThrowsAsync<LoginRequiredException>(() => env.S.Auth.GetAccessTokenAsync(default));
    }

    [Fact]
    public async Task Keycloak_5xx_is_transient()
    {
        using var env = new FakeEnv(configure: c => c.RefreshAtLifetimePct = 0);
        env.Fault("5xx", 1, "/token");
        await Assert.ThrowsAsync<AuthTransientException>(() => env.S.Auth.GetAccessTokenAsync(default));
    }

    [Fact]
    public async Task Keycloak_429_is_rate_limited()
    {
        using var env = new FakeEnv(configure: c => c.RefreshAtLifetimePct = 0);
        env.Fault("429", 1, "/token");
        await Assert.ThrowsAsync<AuthRateLimitedException>(() => env.S.Auth.GetAccessTokenAsync(default));
    }

    [Fact]
    public async Task Open_breaker_blocks_every_call()
    {
        using var env = new FakeEnv();
        var state = AuthState.Load(env.S.Paths);
        state.BreakerUntil = DateTimeOffset.Now.AddHours(1);
        state.Save(env.S.Paths);
        await Assert.ThrowsAsync<AuthRateLimitedException>(() => env.S.Auth.GetAccessTokenAsync(default));
        Assert.True(AuthState.Load(env.S.Paths).BreakerOpen(DateTimeOffset.Now), "the breaker survives a restart (it is on disk)");
    }

    [Fact]
    public async Task Api_401_forces_one_refresh_and_retries()
    {
        using var env = new FakeEnv();
        env.Fault("401", 1, "/users/me");
        var me = await env.S.Api.GetMeAsync(default);
        Assert.Equal(FakeBackend.UserId, me.Id);
        Assert.Equal(1, env.Backend.RefreshCount);
    }

    [Fact]
    public async Task Login_required_during_send_keeps_the_event_queued()
    {
        using var env = new FakeEnv(configure: c => c.RefreshAtLifetimePct = 0);
        env.Backend.RevokeAll();
        var r = await env.S.Sender.SubmitAsync(EventType.CheckIn, DateTimeOffset.Now, "test", "test", default);
        Assert.Equal(SubmitOutcome.Queued, r.Outcome);
        Assert.IsType<LoginRequiredException>(r.Error);
        Assert.Single(env.S.Queue.Pending());

        env.Login();
        env.S.Config.RefreshAtLifetimePct = 60;
        var drain = await env.S.Sender.DrainAsync(default);
        Assert.Equal(1, drain.Sent);
    }

    [Fact]
    public void Oidc_user_from_local_storage_is_parsed()
    {
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"iat\":1791200000,\"exp\":1791200300,\"name\":\"Ana\",\"email\":\"a@x.test\"}")).TrimEnd('=');
        var json = $"{{\"access_token\":\"h.{payload}.s\",\"refresh_token\":\"rt\",\"token_type\":\"Bearer\",\"expires_at\":1791200300}}";
        var t = TokenSet.FromOidcUser(json, DateTimeOffset.FromUnixTimeSeconds(1791200010));
        Assert.NotNull(t);
        Assert.Equal("rt", t!.RefreshToken);
        Assert.Equal("Ana", t.Name);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1791200300), t.ExpiresAt);
        Assert.Null(TokenSet.FromOidcUser("{\"access_token\":\"x\"}", DateTimeOffset.Now));
    }
}

public class ReportTests
{
    [Fact]
    public async Task Audit_flags_events_stuck_in_the_queue()
    {
        using var env = new FakeEnv();
        var at = DateTimeOffset.Now.AddMinutes(-30);
        env.S.Queue.Append(new QueueRecord { Id = "stuck", Op = QueueOp.Pending, Type = EventType.CheckOut, At = at });
        var day = DateOnly.FromDateTime(at.LocalDateTime);
        var audit = env.S.Reports.Audit(day, env.S.Reports.LocalMarks(), await env.S.ServerMarksAsync(day, default));
        Assert.True(audit.Discrepancy);
        Assert.Contains("--push-queue", audit.Fix);
        Assert.Contains("DISCREPANCIA", env.S.Reports.Render(audit));
    }

    [Fact]
    public async Task Today_and_week_render_and_server_matches_local()
    {
        using var env = new FakeEnv();
        await env.S.Sender.SubmitAsync(EventType.CheckIn, DateTimeOffset.Now.AddHours(-2), "test", "t", default);
        await env.S.Sender.SubmitAsync(EventType.CheckOut, DateTimeOffset.Now.AddMinutes(-30), "test", "t", default);
        var day = DateOnly.FromDateTime(DateTime.Now);
        var server = await env.S.ServerMarksAsync(day, default);
        Assert.NotNull(server);
        Assert.Equal(2, server!.Count);
        var today = env.S.Reports.Today(day, env.S.Reports.LocalMarks(), server);
        Assert.True(today.Contains("están en el servidor"), today);
        Assert.Contains("Total", env.S.Reports.Week(day, server));
    }

    [Fact]
    public async Task Week_with_more_than_ten_events_is_read_completely()
    {
        // 2026-11-04: without "limit" the server returns only the 10 newest events; a full week has ~20.
        using var env = new FakeEnv();
        var monday = Timesheet.Monday(DateOnly.FromDateTime(DateTime.Now)).ToDateTime(new TimeOnly(9, 0));
        var start = new DateTimeOffset(monday, TimeZoneInfo.Local.GetUtcOffset(monday));
        for (var i = 0; i < 130; i++)
            env.Backend.Add(FakeBackend.UserId, i % 2 == 0 ? "checkIn" : "checkOut", start.AddMinutes(30 * i), "web");
        var week = await env.S.Api.GetWeekEventsAsync(DateOnly.FromDateTime(start.LocalDateTime), FakeBackend.UserId, default);
        var expected = env.ServerEvents.Count(e => DateTimeOffset.Parse(e["userDateTime"]!.GetValue<string>()) < start.AddDays(7).Date);
        Assert.Equal(expected, week.Count);
        Assert.True(week.Count > 100, "spans more than one page of 100");
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("md")]
    [InlineData("html")]
    public async Task Export_writes_a_file(string format)
    {
        using var env = new FakeEnv();
        await env.S.Sender.SubmitAsync(EventType.CheckIn, DateTimeOffset.Now.AddHours(-1), "test", "t", default);
        var path = env.S.Reports.Export(DateOnly.FromDateTime(DateTime.Now), env.S.Reports.LocalMarks(), format);
        Assert.True(File.Exists(path));
        Assert.True(new FileInfo(path).Length > 20);
    }
}
