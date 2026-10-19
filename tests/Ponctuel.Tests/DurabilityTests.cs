using Ponctuel.Core;

namespace Ponctuel.Tests;

/// <summary>Plan §9.1.2: files that survive a power cut; a damaged file never prevents start-up.</summary>
public class DurabilityTests : IDisposable
{
    readonly string _root = T.TempDir();
    readonly PonctuelPaths _paths;
    readonly ForensicLog _log;

    public DurabilityTests()
    {
        _paths = new PonctuelPaths(_root);
        _log = new ForensicLog(_paths, "test");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Atomic_write_keeps_the_previous_version_as_bak()
    {
        var store = new StateStore(_paths);
        store.Update(s => s.UserName = "uno");
        store.Update(s => s.UserName = "dos");
        Assert.True(File.Exists(_paths.State + ".bak"));
        Assert.Equal("dos", store.Load().UserName);
    }

    [Fact]
    public void Empty_state_falls_back_to_bak()
    {
        var store = new StateStore(_paths, _log);
        store.Update(s => s.UserName = "uno");
        store.Update(s => s.UserName = "dos");
        File.WriteAllBytes(_paths.State, []);
        Assert.Equal("uno", store.Load().UserName);
    }

    [Fact]
    public void State_and_bak_both_empty_starts_clean()
    {
        File.WriteAllBytes(_paths.State, []);
        File.WriteAllBytes(_paths.State + ".bak", []);
        var state = new StateStore(_paths, _log).Load();
        Assert.Null(state.UserId);
    }

    [Fact]
    public void Empty_auth_state_assumes_ok()
    {
        File.WriteAllBytes(_paths.AuthState, []);
        Assert.Equal(AuthStatus.Ok, AuthState.Load(_paths, _log).Status);
    }

    [Fact]
    public void Truncated_last_queue_line_is_dropped_and_the_rest_processed()
    {
        var queue = new EventQueue(_paths, _log);
        queue.Append(new QueueRecord { Id = "a", Op = QueueOp.Pending, Type = EventType.CheckIn, At = T.At(8, 0) });
        File.AppendAllText(_paths.Queue, "{\"id\":\"b\",\"op\":\"pending\",\"ty");
        var pending = queue.Pending();
        Assert.Single(pending);
        Assert.Equal("a", pending[0].Id);
        Assert.Contains("QUEUE_BAD_LINE", File.ReadAllText(_log.FileFor(DateOnly.FromDateTime(DateTime.Now))));
    }

    [Fact]
    public void Pending_is_closed_by_a_later_line_with_the_same_id()
    {
        var queue = new EventQueue(_paths, _log);
        var r = new QueueRecord { Id = "a", Op = QueueOp.Pending, Type = EventType.CheckOut, At = T.At(18, 0) };
        queue.Append(r);
        Assert.Single(queue.Pending());
        queue.Append(r with { Op = QueueOp.Sent });
        Assert.Empty(queue.Pending());
    }

    [Fact]
    public void Corrupted_token_falls_back_to_previous_token()
    {
        var store = new TokenStore(_paths, _log);
        store.Save(new TokenSet { AccessToken = "a1", RefreshToken = "r1" });
        store.Save(new TokenSet { AccessToken = "a2", RefreshToken = "r2" });
        File.WriteAllBytes(_paths.Token, [1, 2, 3]);
        Assert.Equal("r1", store.Load()!.RefreshToken);
    }

    [Fact]
    public void Token_is_encrypted_at_rest()
    {
        new TokenStore(_paths).Save(new TokenSet { AccessToken = "secret-access", RefreshToken = "secret-refresh" });
        var raw = System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(_paths.Token));
        Assert.DoesNotContain("secret-refresh", raw);
    }

    [Fact]
    public void Gap_is_detected_after_unclean_shutdown_with_check_in_open()
    {
        var config = new PonctuelConfig();
        var beat = new Heartbeat { At = T.At(14, 2), CleanExit = false };
        var gap = GapDetector.Detect(beat, new ServerEvent(EventType.CheckIn, T.At(8, 47), "web", null), T.At(16, 10), config);
        Assert.NotNull(gap);
        Assert.Equal(T.At(14, 2), gap!.From);
    }

    [Theory]
    [InlineData(true, "checkIn", 120)]   // clean exit
    [InlineData(false, "checkOut", 120)] // was checked out
    [InlineData(false, "checkIn", 5)]    // watchdog brought it back quickly
    public void No_gap_when_shutdown_was_clean_or_checked_out_or_short(bool clean, string type, int minutes)
    {
        var beat = new Heartbeat { At = T.At(14, 0), CleanExit = clean };
        var last = new ServerEvent(EventTypes.Parse(type)!.Value, T.At(8, 47), "web", null);
        Assert.Null(GapDetector.Detect(beat, last, T.At(14, 0).AddMinutes(minutes), new PonctuelConfig()));
    }
}
