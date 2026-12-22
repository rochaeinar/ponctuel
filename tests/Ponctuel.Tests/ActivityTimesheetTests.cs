using System.Text.Json;
using Ponctuel.Core;

namespace Ponctuel.Tests;

/// <summary>Timesheet (activities): API against the fake server, the ≥ minimum rule, the /daily-status answer, drafts.</summary>
public class ActivityTimesheetTests
{
    static readonly ActivityProject Staritas = new("6b231ce151dc28de36f782e0", "Staritas");

    [Fact]
    public async Task Activities_round_trip_create_list_update_delete()
    {
        using var env = new FakeEnv();
        var api = env.S.Api;
        var day = new DateOnly(2026, 12, 21);
        var created = await api.CreateActivityAsync(new Activity(null, day, Staritas, "training", 480, "Reviewing AIDLC Enterprise Blueprint."), default);
        Assert.False(string.IsNullOrEmpty(created.Id));
        Assert.Equal(day, created.Date);

        var listed = await api.GetActivitiesAsync(FakeBackend.UserId, day, day.AddDays(6), default);
        var only = Assert.Single(listed);
        Assert.Equal(480, only.Minutes);
        Assert.Equal("Staritas", only.Project.Name);

        var updated = await api.UpdateActivityAsync(only with { Minutes = 420, Comment = "Shorter." }, default);
        Assert.Equal(420, updated.Minutes);
        Assert.Equal("Shorter.", updated.Comment);

        await api.DeleteActivityAsync(updated.Id!, default);
        Assert.Empty(await api.GetActivitiesAsync(FakeBackend.UserId, day, day, default));
    }

    [Fact]
    public async Task A_wrong_path_answered_with_the_web_page_is_a_clear_api_error()
    {
        // 2026-12-22: the real portal answered a guessed list path with 200 + HTML, and JSON parsing crashed unobserved.
        using var env = new FakeEnv();
        env.S.Config.Timesheet.ListPath = "api/v1/no-such-route?from={from}";
        var ex = await Assert.ThrowsAsync<ApiException>(() =>
            env.S.Api.GetActivitiesAsync(FakeBackend.UserId, new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 27), default));
        Assert.Contains("api/v1/no-such-route", ex.Message);
        Assert.DoesNotContain("from=", ex.Message);
    }

    [Fact]
    public async Task Projects_come_from_the_portal_dropdown_and_include_Staritas()
    {
        using var env = new FakeEnv();
        var projects = await env.S.Api.GetProjectsAsync(FakeBackend.UserId, default);
        Assert.Contains(Staritas, projects);
        Assert.Equal(3, projects.Count);
        Assert.Equal(env.S.Config.Timesheet.DefaultProjectId, Staritas.Id);
    }

    [Fact]
    public void A_row_of_the_portal_list_parses_with_its_id()
    {
        // GET /api/v1/activities as seen in the portal (2026-12-22); rows of other users are skipped by GetActivitiesAsync.
        const string json = """
            [{"_id":"6b29db2f51dc28de36fb8699","userId":"me","category":"training","comment":"Reviewing AIDLC Enterprise Blueprint.",
              "date":"2026-12-21T00:00:00.000Z","time":480,"project":{"id":"6b231ce151dc28de36f782e0","name":"Staritas"},"__version":1},
             {"_id":"x","userId":"someone-else","category":"training","comment":"x","date":"2026-12-21T00:00:00.000Z","time":60,
              "project":{"id":"6b231ce151dc28de36f782e0","name":"Staritas"}}]
            """;
        using var doc = JsonDocument.Parse(json);
        var mine = doc.RootElement.EnumerateArray().Where(e => e.GetProperty("userId").GetString() == "me").Select(PonctuelApi.ParseActivity).ToList();
        var a = Assert.Single(mine)!;
        Assert.Equal("6b29db2f51dc28de36fb8699", a.Id);
        Assert.Equal(new DateOnly(2026, 12, 21), a.Date);
        Assert.Equal(480, a.Minutes);
    }

    [Fact]
    public async Task List_keeps_only_the_requested_days()
    {
        using var env = new FakeEnv();
        await env.S.Api.CreateActivityAsync(new Activity(null, new DateOnly(2026, 12, 18), Staritas, "training", 60, "a"), default);
        await env.S.Api.CreateActivityAsync(new Activity(null, new DateOnly(2026, 12, 21), Staritas, "training", 60, "b"), default);
        var week = await env.S.Api.GetActivitiesAsync(FakeBackend.UserId, new DateOnly(2026, 12, 21), new DateOnly(2026, 12, 27), default);
        Assert.Equal("b", Assert.Single(week).Comment);
    }

    [Fact]
    public void Wire_body_matches_the_portal_put()
    {
        // The exact body the portal sent on 2026-12-22.
        var body = PonctuelApi.ActivityBody(new Activity("x", new DateOnly(2026, 12, 21), Staritas, "training", 480, "Reviewing AIDLC Enterprise Blueprint."));
        Assert.Equal("""{"category":"training","time":480,"comment":"Reviewing AIDLC Enterprise Blueprint.","date":"2026-12-21T00:00:00.000Z","project":{"id":"6b231ce151dc28de36f782e0","name":"Staritas"}}""",
            body.ToJsonString());
    }

    [Fact]
    public void Parses_the_portal_response()
    {
        using var doc = JsonDocument.Parse("""{"project":{"id":"6b231ce151dc28de36f782e0","name":"Staritas"},"_id":"6b29db2f51dc28de36fb8699","userId":"u","category":"training","comment":"Reviewing AIDLC Enterprise Blueprint.","date":"2026-12-21T00:00:00.000Z","time":480,"registeredBy":"u","createdAt":"2026-12-22T02:06:39.058Z","updatedAt":"2026-12-22T14:39:48.472Z","__version":1}""");
        var a = PonctuelApi.ParseActivity(doc.RootElement)!;
        Assert.Equal(new DateOnly(2026, 12, 21), a.Date); // UTC midnight is the calendar day, whatever the local offset
        Assert.Equal(480, a.Minutes);
        Assert.Equal("6b29db2f51dc28de36fb8699", a.Id);
    }

    [Theory]
    [InlineData(0, 480)]
    [InlineData(470, 480)]
    [InlineData(481, 495)]
    [InlineData(552, 555)]
    public void Required_minutes_is_at_least_the_minimum_and_the_worked_time_rounded_up(int workedMinutes, int expected) =>
        Assert.Equal(expected, TimesheetPlanner.RequiredMinutes(new TimesheetSettings(), TimeSpan.FromMinutes(workedMinutes)));

    [Fact]
    public void Ensure_minimum_tops_up_the_largest_entry()
    {
        var draft = new TimesheetDraft { Entries = [new() { Minutes = 120 }, new() { Minutes = 300 }] };
        TimesheetPlanner.EnsureMinimum(draft, 480, new TimesheetSettings());
        Assert.Equal([120, 360], draft.Entries.Select(e => e.Minutes));
    }

    [Fact]
    public void Ensure_minimum_never_lowers_a_longer_day()
    {
        var draft = new TimesheetDraft { Entries = [new() { Minutes = 500 }] };
        TimesheetPlanner.EnsureMinimum(draft, 480, new TimesheetSettings());
        Assert.Equal(500, draft.Entries.Single().Minutes);
    }

    [Fact]
    public void Ensure_minimum_on_an_empty_draft_adds_a_default_row()
    {
        var draft = new TimesheetDraft();
        TimesheetPlanner.EnsureMinimum(draft, 480, new TimesheetSettings());
        var e = Assert.Single(draft.Entries);
        Assert.Equal(("Staritas", "work", 480), (e.ProjectName, e.Category, e.Minutes));
    }

    [Fact]
    public void Parses_the_daily_status_answer_from_mixed_text()
    {
        var output = """
            Report for Tue 2026/12/22 (end of the day).
            ```json
            {"date":"2026-12-22","entries":[
              {"project":"staritas","category":"Training","minutes":180,"comment":"Reviewing AIDLC Enterprise Blueprint."},
              {"project":"SES-ERAS","category":"work","hours":4.25,"comment":"API error format (#722): {backend} part."},
              {"project":"Staritas","category":"meeting","minutes":0,"comment":"skipped"}
            ]}
            ```
            """;
        var draft = TimesheetPlanner.ParseSuggestion(output, new DateOnly(2026, 12, 22), new TimesheetSettings())!;
        Assert.Equal("daily-status", draft.Source);
        Assert.Equal(2, draft.Entries.Count);
        Assert.Equal(("Staritas", "training", 180), (draft.Entries[0].ProjectName, draft.Entries[0].Category, draft.Entries[0].Minutes));
        // Unknown project falls back to the default one; hours become minutes; braces inside strings do not break parsing.
        Assert.Equal(("Staritas", 255, "API error format (#722): {backend} part."), (draft.Entries[1].ProjectName, draft.Entries[1].Minutes, draft.Entries[1].Comment));
    }

    [Fact]
    public void A_category_outside_the_dropdown_becomes_the_default_one()
    {
        var s = new TimesheetSettings { Categories = ["training", "development"], DefaultCategory = "development" };
        const string output = """{"entries":[{"project":"Staritas","category":"Training","minutes":60,"comment":"a"},{"project":"Staritas","category":"research","minutes":60,"comment":"b"}]}""";
        var draft = TimesheetPlanner.ParseSuggestion(output, new DateOnly(2026, 12, 22), s)!;
        Assert.Equal(["training", "development"], draft.Entries.Select(e => e.Category));
    }

    [Fact]
    public void The_command_gets_the_day_the_dropdown_categories_and_the_chats_folder()
    {
        var s = new TimesheetSettings { Categories = ["training", "development"] };
        var args = TimesheetSuggester.Arguments(s, new DateOnly(2026, 12, 22));
        Assert.Contains("/daily-status --ponctuel --date 2026-12-22 --categories [training|development]", args);
        Assert.Contains($"--add-dir \"{Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects")}\"", args);
        Assert.DoesNotContain("{", args);
    }

    [Fact]
    public void A_project_seen_in_saved_activities_is_matched()
    {
        var eras = new ActivityProject("p-eras", "SES-ERAS");
        Assert.Equal(eras, TimesheetPlanner.Project(new TimesheetSettings(), "ses eras", [eras]));
    }

    [Fact]
    public void Answer_without_entries_is_rejected() =>
        Assert.Null(TimesheetPlanner.ParseSuggestion("Sorry, no git activity found {\"date\":\"2026-12-22\"}", new DateOnly(2026, 12, 22), new TimesheetSettings()));

    [Fact]
    public void Drafts_survive_and_are_replaced_per_day()
    {
        var root = T.TempDir();
        try
        {
            var store = new TimesheetDraftStore(new PonctuelPaths(root));
            var day = new DateOnly(2026, 12, 22);
            store.Put(new TimesheetDraft { Date = day, Entries = [new() { Minutes = 60 }] });
            store.Put(new TimesheetDraft { Date = day, Entries = [new() { Minutes = 90 }] });
            store.Put(new TimesheetDraft { Date = day.AddDays(-1), Entries = [new() { Minutes = 30 }] });
            var again = new TimesheetDraftStore(new PonctuelPaths(root));
            Assert.Equal(90, again.Get(day)!.Entries.Single().Minutes);
            again.Remove(day);
            Assert.Null(again.Get(day));
            Assert.NotNull(again.Get(day.AddDays(-1)));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Failed_suggestion_falls_back_to_a_default_draft_with_the_minimum()
    {
        var root = T.TempDir();
        try
        {
            var paths = new PonctuelPaths(root);
            var config = new PonctuelConfig();
            config.Timesheet.SuggestCommand = "ponctuel-command-that-does-not-exist";
            var draft = await new TimesheetSuggester(config, new ForensicLog(paths, "test", SystemClock.Instance))
                .SuggestAsync(new DateOnly(2026, 12, 22), TimeSpan.FromMinutes(500), [], default);
            Assert.Equal("fallback", draft.Source);
            Assert.Equal(510, draft.Entries.Sum(e => e.Minutes)); // 500 worked → rounded up to 510 (> 480)
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
