using Ponctuel.Core;

namespace Ponctuel.Tests;

public class TeamsPresenceLogTests : IDisposable
{
    readonly string _dir = T.TempDir();
    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // Local noon of a fixed day, so the test does not cross midnight in any time zone.
    static readonly DateTimeOffset Noon = new(new DateTime(2026, 11, 5, 12, 0, 0, DateTimeKind.Local));
    static DateOnly Day => DateOnly.FromDateTime(Noon.LocalDateTime);

    static string Global(DateTimeOffset at, params string[] accounts) =>
        $"{at.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.ffffff}-04:00 0x000043e0 <INFO> native_modules::UserDataCrossCloudModule: BroadcastGlobalState: New Global State Event: UserDataGlobalState total number of users: {accounts.Length} " +
        string.Join(" ", accounts.Select(a => $"{{ availability: {a}, unread notification count: 0 }}"));

    static string Noise(DateTimeOffset at) => $"{at.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.ffffff}-04:00 0x000043e0 <INFO> something else";

    TeamsPresenceLog New() => new(Path.Combine(_dir, "teams-presence.json"), () => _dir, () => "teams.microsoft.com");

    [Fact]
    public void Green_is_valid_red_only_when_meetings_count_away_never()
    {
        var log = New();
        log.Feed(Global(Noon, "PresenceUnknown", "Available"));
        for (var m = 2; m < 60; m += 2) log.Feed(Noise(Noon.AddMinutes(m)));
        log.Feed(Global(Noon.AddMinutes(60), "PresenceUnknown", "Busy"));
        for (var m = 62; m < 90; m += 2) log.Feed(Noise(Noon.AddMinutes(m)));
        log.Feed(Global(Noon.AddMinutes(90), "PresenceUnknown", "Away"));
        for (var m = 92; m <= 120; m += 2) log.Feed(Noise(Noon.AddMinutes(m)));

        var day = log.Day(Day, Noon.AddMinutes(120), account: 0);
        Assert.Equal(TimeSpan.FromMinutes(60), day.Of(TeamsCategory.Available));
        Assert.Equal(TimeSpan.FromMinutes(30), day.Meetings);
        Assert.Equal(TimeSpan.FromMinutes(30), day.Of(TeamsCategory.Away));
        Assert.Equal(TimeSpan.FromMinutes(60), day.Valid); // default: green only, like the company figure
        // Ponctuel says 12:30–13:45 inside: green backs 12:30–13:00.
        Assert.Equal(TimeSpan.FromMinutes(30), day.ValidWithin([(Noon.AddMinutes(30), Noon.AddMinutes(105))]));

        var withMeetings = log.Day(Day, Noon.AddMinutes(120), account: 0, countMeetings: true);
        Assert.Equal(TimeSpan.FromMinutes(90), withMeetings.Valid);
        Assert.Equal(TimeSpan.FromMinutes(60), withMeetings.ValidWithin([(Noon.AddMinutes(30), Noon.AddMinutes(105))]));
    }

    [Fact]
    public void Silence_in_the_logs_is_not_counted()
    {
        var log = New();
        log.Feed(Global(Noon, "Available"));
        for (var m = 2; m <= 10; m += 2) log.Feed(Noise(Noon.AddMinutes(m)));
        // laptop asleep 12:10 → 13:10: no lines
        for (var m = 70; m <= 80; m += 2) log.Feed(Noise(Noon.AddMinutes(m)));

        var day = log.Day(Day, Noon.AddMinutes(80), account: 0);
        Assert.Equal(TimeSpan.FromMinutes(20), day.Valid);
    }

    [Fact]
    public void Last_span_stops_when_Teams_stops_logging()
    {
        var log = New();
        log.Feed(Global(Noon, "Available"));
        for (var m = 2; m <= 30; m += 2) log.Feed(Noise(Noon.AddMinutes(m)));
        Assert.Equal(TimeSpan.FromMinutes(33), log.Day(Day, Noon.AddMinutes(33), 0).Valid);  // still logging
        Assert.Equal(TimeSpan.FromMinutes(30), log.Day(Day, Noon.AddMinutes(120), 0).Valid); // Teams closed at 12:30
    }

    [Fact]
    public void Company_account_can_be_chosen()
    {
        var log = New();
        log.Feed(Global(Noon, "PresenceUnknown", "Busy", "Away"));
        log.Feed(Noise(Noon.AddMinutes(4)));
        log.Feed(Global(Noon.AddMinutes(5), "PresenceUnknown", "Busy", "Away"));
        Assert.Equal(TimeSpan.FromMinutes(5), log.Day(Day, Noon.AddMinutes(5), account: 0, countMeetings: true).Valid); // meeting in account 2 counts
        Assert.Equal(TimeSpan.Zero, log.Day(Day, Noon.AddMinutes(5), account: 2, countMeetings: true).Valid);           // 2nd live account was Away
    }

    [Fact]
    public void Account_number_survives_the_slots_moving()
    {
        // Real case 2026-11-03: after a Teams restart the same two accounts moved from slots 1-2 to 3-4.
        Assert.Equal("Busy", TeamsPresenceLog.Pick(["Busy", "Away", "PresenceUnknown", "PresenceUnknown"], 1));
        Assert.Equal("Busy", TeamsPresenceLog.Pick(["PresenceUnknown", "PresenceUnknown", "Busy", "Away"], 1));
        Assert.Equal("Away", TeamsPresenceLog.Pick(["PresenceUnknown", "PresenceUnknown", "Busy", "Away"], 2));
    }

    [Fact]
    public void History_survives_a_restart_without_double_counting()
    {
        var a = New();
        a.Feed(Global(Noon, "Available"));
        a.Feed(Noise(Noon.AddMinutes(5)));
        a.Poll(Noon.AddHours(1)); // no MSTeams_*.log here: only saves
        Assert.True(File.Exists(Path.Combine(_dir, "teams-presence.json")));

        var b = New();
        b.Feed(Global(Noon, "Available")); // replayed line: already stored
        b.Feed(Noise(Noon.AddMinutes(5)));
        b.Feed(Noise(Noon.AddMinutes(8)));
        Assert.Single(b.Changes);
        b.Feed(Noise(Noon.AddMinutes(30))); // a silence after a restart still cuts
        Assert.Equal(TimeSpan.FromMinutes(8), b.Day(Day, Noon.AddMinutes(30), 0).Valid);
    }
}
