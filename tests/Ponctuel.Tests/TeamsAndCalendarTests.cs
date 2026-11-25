using Ponctuel.Core;

namespace Ponctuel.Tests;

public class TeamsTests : IDisposable
{
    readonly string _dir = T.TempDir();
    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    static string Line(DateTime utc, string availability) =>
        $"{utc:yyyy-MM-dd'T'HH:mm:ss.ffffff}-04:00 0x0000335c <INFO> native_modules::UserDataCrossCloudModule: Received Action: UserPresenceAction: {{cloud_context: https://teams.microsoft.com, availability: {availability}}}";

    [Theory]
    [InlineData("Available", true, Strength.Medium, 60)]
    [InlineData("Busy", false, Strength.Strong, 240)]
    [InlineData("DoNotDisturb", true, Strength.Strong, 240)]
    [InlineData("AvailableIdle", true, Strength.Weak, 30)]
    public void Vote_table(string availability, bool idle, Strength strength, int cap)
    {
        var v = TeamsWitness.Classify(availability, idle, new WitnessSettings());
        Assert.NotNull(v);
        Assert.Equal(strength, v!.Strength);
        Assert.Equal(cap, v.CapMinutes);
    }

    [Theory]
    [InlineData("Available", false)]
    [InlineData("Away", true)]
    [InlineData("Offline", true)]
    [InlineData("BeRightBack", true)]
    public void No_vote(string availability, bool idle) => Assert.Null(TeamsWitness.Classify(availability, idle, new WitnessSettings()));

    [Fact]
    public void Flapping_every_30s_is_ignored_by_the_90s_debounce()
    {
        var tracker = new TeamsPresenceTracker(TimeSpan.FromSeconds(90));
        var t0 = T.At(10, 0);
        tracker.Observe("Away", t0.AddMinutes(-10));
        Assert.Equal("Away", tracker.StableValue(t0));
        for (var i = 0; i < 10; i++)
        {
            tracker.Observe(i % 2 == 0 ? "Available" : "Away", t0.AddSeconds(30 * i));
            Assert.Equal("Away", tracker.StableValue(t0.AddSeconds(30 * i + 29)));
        }
        tracker.Observe("Available", t0.AddMinutes(10));
        Assert.Equal("Available", tracker.StableValue(t0.AddMinutes(10).AddSeconds(91)));
    }

    [Fact]
    public void Backfill_keeps_the_previous_stable_value_while_the_new_one_settles()
    {
        var tracker = new TeamsPresenceTracker(TimeSpan.FromSeconds(90));
        tracker.Observe("Busy", T.At(10, 0));
        tracker.Observe("Away", T.At(10, 30));
        Assert.Equal("Busy", tracker.StableValue(T.At(10, 30, 30)));
        Assert.Equal("Away", tracker.StableValue(T.At(10, 32)));
    }

    [Fact]
    public void Timestamp_digits_are_utc_despite_the_offset_suffix()
    {
        var line = Line(new DateTime(2026, 10, 5, 19, 33, 48, DateTimeKind.Utc), "Available");
        var at = TeamsWitness.ParseTimestamp(line, digitsAreUtc: true);
        Assert.Equal(new DateTimeOffset(2026, 10, 5, 19, 33, 48, TimeSpan.Zero), at);
        Assert.True(TeamsWitness.CalibrateDigitsAreUtc([line], new DateTime(2026, 10, 5, 19, 34, 0, DateTimeKind.Utc)));
        Assert.False(TeamsWitness.CalibrateDigitsAreUtc([line], new DateTime(2026, 10, 5, 23, 34, 0, DateTimeKind.Utc)));
    }

    [Fact]
    public void Reads_current_value_from_an_older_file_and_follows_rotation()
    {
        var now = DateTime.UtcNow;
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var old = Path.Combine(_dir, "MSTeams_2026-10-05_10-00-00.0001.log");
        File.WriteAllText(old, Line(now.AddMinutes(-20), "Busy") + "\n");
        File.SetLastWriteTimeUtc(old, now.AddMinutes(-20));
        var newest = Path.Combine(_dir, "MSTeams_2026-10-05_10-05-00.0002.log");
        File.WriteAllText(newest, $"{now.AddMinutes(-1):yyyy-MM-dd'T'HH:mm:ss.ffffff}-04:00 0x1 <INFO> nothing relevant\n");
        File.SetLastWriteTimeUtc(newest, now.AddMinutes(-1));

        var settings = new WitnessSettings { TeamsLogDirectory = _dir };
        var witness = new TeamsWitness(settings, TimeSpan.FromMinutes(15), clock);
        var vote = witness.Sample(new WitnessContext(clock.Now, TimeSpan.FromMinutes(20)), out var status);
        Assert.Equal("Busy", status);
        Assert.NotNull(vote);

        var rotated = Path.Combine(_dir, "MSTeams_2026-10-05_10-10-00.0003.log");
        File.WriteAllText(rotated, Line(now.AddMinutes(-3), "Away") + "\n");
        witness.Sample(new WitnessContext(clock.Now, TimeSpan.FromMinutes(20)), out status);
        Assert.Equal("Away", status);
    }

    static string Global(DateTime utc, params string[] accounts) =>
        $"{utc:yyyy-MM-dd'T'HH:mm:ss.ffffff}-04:00 0x000043e0 <INFO> native_modules::UserDataCrossCloudModule: BroadcastGlobalState: New Global State Event: UserDataGlobalState total number of users: {accounts.Length} "
        + string.Join(" ", accounts.Select(a => $"{{ availability: {a}, unread notification count: 0 }}"));

    [Fact]
    public void Meeting_in_another_signed_in_account_counts_even_if_the_last_account_to_change_is_away()
    {
        // 2026-11-03 17:00–17:56: meeting in the 3rd account; the 4th one kept flipping Available/Away.
        var now = DateTime.UtcNow;
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var file = Path.Combine(_dir, "MSTeams_2026-11-03_17-00-00.0001.log");
        File.WriteAllLines(file, [
            Line(now.AddMinutes(-20), "Busy"),
            Global(now.AddMinutes(-20), "PresenceUnknown", "PresenceUnknown", "Busy", "Available"),
            Line(now.AddMinutes(-10), "Away"),
            Global(now.AddMinutes(-10), "PresenceUnknown", "PresenceUnknown", "Busy", "Away"),
        ]);
        File.SetLastWriteTimeUtc(file, now.AddMinutes(-10));

        var witness = new TeamsWitness(new WitnessSettings { TeamsLogDirectory = _dir }, TimeSpan.FromMinutes(30), clock);
        var vote = witness.Sample(new WitnessContext(clock.Now, TimeSpan.FromMinutes(40)), out var status);
        Assert.Equal("Busy", status);
        Assert.Equal(Strength.Strong, vote!.Strength);

        File.AppendAllLines(file, [Line(now.AddMinutes(-5), "Available"), Global(now.AddMinutes(-5), "PresenceUnknown", "PresenceUnknown", "Available", "Away")]);
        witness.Sample(new WitnessContext(clock.Now, TimeSpan.FromMinutes(40)), out status);
        Assert.Equal("Available", status);
    }

    [Theory]
    [InlineData("Available,Away,Busy", "Busy")]
    [InlineData("PresenceUnknown,Away,Available", "Available")]
    [InlineData("PresenceUnknown,Away", "Away")]
    [InlineData("PresenceUnknown,PresenceUnknown", null)]
    public void Aggregates_presence_across_accounts(string accounts, string? expected) =>
        Assert.Equal(expected, TeamsWitness.Aggregate(accounts.Split(',')));

    [Fact]
    public void Missing_log_directory_does_not_throw()
    {
        var witness = new TeamsWitness(new WitnessSettings { TeamsLogDirectory = Path.Combine(_dir, "nope") }, TimeSpan.FromMinutes(15), SystemClock.Instance);
        Assert.Null(witness.Sample(new WitnessContext(DateTimeOffset.Now, TimeSpan.Zero), out _));
    }
}

public class CalendarTests
{
    readonly PonctuelConfig _config = new();

    [Fact]
    public void Monday_to_friday_seven_to_eleven()
    {
        var cal = new WorkCalendar(_config);
        Assert.True(cal.IsWithinWindow(T.At(7, 0)));
        Assert.True(cal.IsWithinWindow(T.At(22, 59)));
        Assert.False(cal.IsWithinWindow(T.At(6, 59)));
        Assert.False(cal.IsWithinWindow(T.At(23, 0)));
        Assert.True(cal.IsWithinWindow(T.At(12, 0, day: 9)));   // Friday
        Assert.False(cal.IsWithinWindow(T.At(12, 0, day: 10))); // Saturday
        Assert.False(cal.IsWithinWindow(T.At(12, 0, day: 11))); // Sunday
    }

    [Fact]
    public void Holidays_are_not_work_days()
    {
        _config.Holidays.Add(new DateOnly(2026, 10, 7));
        var cal = new WorkCalendar(_config);
        Assert.False(cal.IsWithinWindow(T.At(10, 0, day: 7)));
        Assert.Equal("feriado", cal.DescribeNonWorkDay(new DateOnly(2026, 10, 7)));
    }
}

public class TimesheetTests
{
    [Fact]
    public void Pairs_intervals_and_computes_pauses()
    {
        var marks = new List<Mark>
        {
            new(EventType.CheckIn, T.At(8, 47)), new(EventType.CheckOut, T.At(12, 30)),
            new(EventType.CheckIn, T.At(13, 22)), new(EventType.CheckOut, T.At(18, 12)),
        };
        var s = Timesheet.Build(new DateOnly(2026, 10, 5), marks, T.At(20, 0));
        Assert.Equal(2, s.Intervals.Count);
        Assert.Equal(TimeSpan.FromMinutes(8 * 60 + 33), s.Worked);
        Assert.Equal(TimeSpan.FromMinutes(52), s.Pauses);
        Assert.False(s.Incomplete);
    }

    [Fact]
    public void Open_check_in_today_is_provisional()
    {
        var s = Timesheet.Build(new DateOnly(2026, 10, 5), [new Mark(EventType.CheckIn, T.At(8, 0))], T.At(10, 0));
        Assert.True(s.Provisional);
        Assert.Equal(TimeSpan.FromHours(2), s.Worked);
    }

    [Fact]
    public void Open_check_in_on_a_past_day_is_flagged_not_invented()
    {
        var s = Timesheet.Build(new DateOnly(2026, 10, 5), [new Mark(EventType.CheckIn, T.At(8, 0))], T.At(10, 0, day: 6));
        Assert.True(s.Incomplete);
        Assert.Equal(TimeSpan.Zero, s.Worked);
    }

    [Fact]
    public void Witness_time_counts_as_remote_presence()
    {
        var day = new DateOnly(2026, 10, 5);
        var s = Timesheet.Build(day, [new Mark(EventType.CheckIn, T.At(8, 0)), new Mark(EventType.CheckOut, T.At(17, 0))], T.At(20, 0));
        var samples = Enumerable.Range(0, 45).Select(i => new WitnessSample
        {
            At = T.At(15, 20).AddMinutes(i), CheckedIn = true, IdleSeconds = 1200, Votes = ["teams"],
        });
        Timesheet.AddWitnessTime(s, samples, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(1));
        Assert.Equal(TimeSpan.FromMinutes(45), s.HeldByWitness["teams"]);
    }
}

public class ProcessRuleTests
{
    [Theory]
    [InlineData(@"""C:\Program Files\dotnet\dotnet.exe"" test tests/Ponctuel.Tests", true)]
    [InlineData(@"dotnet build -c Release", true)]
    [InlineData(@"node C:\repo\node_modules\.bin\vitest run", true)]
    [InlineData(@"""C:\Program Files\nodejs\npm.cmd"" run test", true)]
    [InlineData(@"""C:\Program Files\dotnet\dotnet.exe"" ""C:\Program Files\dotnet\sdk\10.0.103\MSBuild.dll"" /nologo /nodemode:1 /nodeReuse:true", false)]
    [InlineData(@"dotnet testhost.dll --port 1234", false)]
    [InlineData(@"C:\Windows\explorer.exe", false)]
    public void Default_build_rule(string commandLine, bool matches)
    {
        var rule = new WitnessSettings().Processes[0];
        Assert.Equal(matches, System.Text.RegularExpressions.Regex.IsMatch(commandLine, rule.Pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }
}
