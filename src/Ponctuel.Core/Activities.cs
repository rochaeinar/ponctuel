using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Ponctuel.Core;

/// <summary>config.json → Timesheet.</summary>
public sealed class TimesheetSettings
{
    /// <summary>Off: no Timesheet tab, no draft generation and no timesheet notifications.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Minimum a day's timesheet must reach (it may be more: the hours worked in Ponctuel, rounded up).</summary>
    public int MinimumMinutes { get; set; } = 480;
    public int RoundToMinutes { get; set; } = 15;

    /// <summary>Projects offered when the portal list (ProjectsPath) cannot be read; the ones in saved activities are added too.</summary>
    public List<ActivityProject> Projects { get; set; } = [new("6b231ce151dc28de36f782e0", "Staritas")];
    /// <summary>Project used when /daily-status names one that is not known.</summary>
    public string DefaultProjectId { get; set; } = "6b231ce151dc28de36f782e0";

    /// <summary>The portal's category dropdown (2026-12-22): Work, Meeting, Training, PTO, Holiday, Other. Sent in lower case
    /// (seen: "training").</summary>
    public List<string> Categories { get; set; } = ["work", "meeting", "training", "pto", "holiday", "other"];
    public string DefaultCategory { get; set; } = "work";

    // Endpoints seen in the portal (2026-12-22): GET {ListPath} (the user's activities, with _id), GET {ProjectsPath} (the
    // project dropdown) and PUT {ItemPath}. POST {CreatePath} and DELETE {ItemPath} follow the same REST convention but are
    // not verified yet. Change them here if needed (no rebuild). Placeholders: {userId}, {from}, {to} (ISO, UTC), {id}.
    public string ListPath { get; set; } = "api/v1/activities";
    public string ProjectsPath { get; set; } = "api/v1/users/{userId}/projects";
    public string CreatePath { get; set; } = "api/v1/activities";
    public string ItemPath { get; set; } = "api/v1/activities/{id}";

    /// <summary>How the draft is generated: runs Claude Code headless with the /daily-status command. {date} = yyyy-MM-dd.</summary>
    public string SuggestCommand { get; set; } = "claude";
    /// <remarks>
    /// Headless runs cannot ask for permissions: only read-only tools are allowed (git, gh and file reads), and the Claude Code
    /// chats folder is added so the day's chats can be read. Placeholders: {date}, {categories} (the dropdown values,
    /// "|"-separated) and {claudeProjects} (the chats folder).
    /// </remarks>
    public string SuggestArguments { get; set; } =
        "-p \"/daily-status --ponctuel --date {date} --categories [{categories}]\" --add-dir \"{claudeProjects}\" " +
        "--allowedTools \"Read,Grep,Glob,Bash(git:*),Bash(gh:*),Bash(date:*),Bash(ls:*)\"";
    public int SuggestTimeoutSeconds { get; set; } = 300;
    /// <summary>Folder the suggestion runs in (git repositories of the day's work). Null = the user's profile.</summary>
    public string? SuggestWorkingDirectory { get; set; }
}

public sealed record ActivityProject(string Id, string Name);

/// <summary>One timesheet row. <see cref="Id"/> is null until the server stores it.</summary>
public sealed record Activity(string? Id, DateOnly Date, ActivityProject Project, string Category, int Minutes, string Comment);

/// <summary>
/// Activities (timesheet) API. Seen in the portal (2026-12-22):
///   PUT /api/v1/activities/{id}  { category, time (minutes), comment, date: "yyyy-MM-ddT00:00:00.000Z", project: { id, name } }
///   -> { data: { _id, userId, category, comment, date, time, project, registeredBy, createdAt, updatedAt } }
/// The date is the calendar day at UTC midnight (not local midnight). List/create/delete paths: see TimesheetSettings.
/// </summary>
public sealed partial class PonctuelApi
{
    public async Task<List<Activity>> GetActivitiesAsync(string userId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var path = _config.Timesheet.ListPath
            .Replace("{userId}", Uri.EscapeDataString(userId))
            .Replace("{from}", Uri.EscapeDataString(WireDate(from)))
            .Replace("{to}", Uri.EscapeDataString($"{to:yyyy-MM-dd}T23:59:59.999Z"));
        var data = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        var items = data.ValueKind == JsonValueKind.Array ? data
            : data.ValueKind == JsonValueKind.Object && FirstArray(data) is { } inner ? inner
            : default;
        var list = new List<Activity>();
        if (items.ValueKind == JsonValueKind.Array)
            foreach (var item in items.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object && Str(item, "userId") is { Length: > 0 } owner && owner != userId) continue;   // someone else's
                else if (ParseActivity(item) is { } a && a.Date >= from && a.Date <= to) list.Add(a);
        return list.OrderBy(a => a.Date).ThenBy(a => a.Id).ToList();
    }

    /// <summary>The project dropdown of the portal: { data: [ { _id, name, ... } ] }.</summary>
    public async Task<List<ActivityProject>> GetProjectsAsync(string userId, CancellationToken ct)
    {
        var path = _config.Timesheet.ProjectsPath.Replace("{userId}", Uri.EscapeDataString(userId));
        var data = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
        var list = new List<ActivityProject>();
        if (data.ValueKind == JsonValueKind.Array)
            foreach (var p in data.EnumerateArray())
                if (p.ValueKind == JsonValueKind.Object && Str(p, "_id") is { Length: > 0 } id && Str(p, "name") is { Length: > 0 } name)
                    list.Add(new ActivityProject(id, name));
        return list.DistinctBy(p => p.Id).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<Activity> CreateActivityAsync(Activity a, CancellationToken ct) =>
        ParseActivity(await SendAsync(HttpMethod.Post, _config.Timesheet.CreatePath, ActivityBody(a), ct).ConfigureAwait(false))
        ?? throw new ApiException(0, "el servidor no devolvió la actividad creada", false);

    public async Task<Activity> UpdateActivityAsync(Activity a, CancellationToken ct) =>
        ParseActivity(await SendAsync(HttpMethod.Put, ItemPath(a.Id), ActivityBody(a), ct).ConfigureAwait(false))
        ?? throw new ApiException(0, "el servidor no devolvió la actividad actualizada", false);

    public Task DeleteActivityAsync(string id, CancellationToken ct) => SendAsync(HttpMethod.Delete, ItemPath(id), null, ct);

    string ItemPath(string? id) => _config.Timesheet.ItemPath.Replace("{id}",
        Uri.EscapeDataString(id ?? throw new ArgumentException("actividad sin id")));

    public static string WireDate(DateOnly d) => $"{d:yyyy-MM-dd}T00:00:00.000Z";

    internal static JsonObject ActivityBody(Activity a) => new()
    {
        ["category"] = a.Category,
        ["time"] = a.Minutes,
        ["comment"] = a.Comment,
        ["date"] = WireDate(a.Date),
        ["project"] = new JsonObject { ["id"] = a.Project.Id, ["name"] = a.Project.Name },
    };

    internal static Activity? ParseActivity(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        if (Str(e, "date") is not { } ds || !DateTimeOffset.TryParse(ds, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)) return null;
        var minutes = e.TryGetProperty("time", out var t) && t.TryGetInt32(out var m) ? m : 0;
        var project = e.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.Object
            ? new ActivityProject(Str(p, "id") ?? Str(p, "_id") ?? "", Str(p, "name") ?? "")
            : new ActivityProject("", "");
        return new Activity(Str(e, "_id") ?? Str(e, "id"), DateOnly.FromDateTime(date.UtcDateTime), project,
            Str(e, "category") ?? "", minutes, Str(e, "comment") ?? "");
    }

    static JsonElement? FirstArray(JsonElement obj)
    {
        foreach (var name in new[] { "activities", "items", "docs", "results", "rows" })
            if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array) return v;
        return null;
    }
}

/// <summary>A day's draft: what /daily-status suggested (or the user typed) before it is saved to the server.</summary>
public sealed class TimesheetDraft
{
    public DateOnly Date { get; set; }
    public DateTimeOffset GeneratedAt { get; set; }
    /// <summary>"daily-status", "fallback" (the command failed) or "manual".</summary>
    public string Source { get; set; } = "manual";
    public string? Note { get; set; }
    public List<DraftEntry> Entries { get; set; } = [];
}

public sealed class DraftEntry
{
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string Category { get; set; } = "";
    public int Minutes { get; set; }
    public string Comment { get; set; } = "";
}

/// <summary>timesheet-drafts.json: unsaved drafts by day (the last 60 days are kept).</summary>
public sealed class TimesheetDraftStore(PonctuelPaths paths)
{
    readonly object _gate = new();

    public TimesheetDraft? Get(DateOnly day)
    {
        lock (_gate) return Load().FirstOrDefault(d => d.Date == day);
    }

    public void Put(TimesheetDraft draft)
    {
        lock (_gate)
        {
            var all = Load().Where(d => d.Date != draft.Date && d.Date >= draft.Date.AddDays(-60)).ToList();
            all.Add(draft);
            DurableFile.WriteJson(paths.TimesheetDrafts, all.OrderBy(d => d.Date).ToList(), Json.Data);
        }
    }

    public void Remove(DateOnly day)
    {
        lock (_gate)
        {
            var all = Load();
            if (all.RemoveAll(d => d.Date == day) > 0) DurableFile.WriteJson(paths.TimesheetDrafts, all, Json.Data);
        }
    }

    List<TimesheetDraft> Load() => DurableFile.ReadJson<List<TimesheetDraft>>(paths.TimesheetDrafts, null, Json.Data) ?? [];
}

/// <summary>Pure rules of the timesheet: minimum per day, project matching, parsing the /daily-status answer.</summary>
public static class TimesheetPlanner
{
    /// <summary>What a day must add up to: the configured minimum, or the hours worked in Ponctuel rounded up, if more.</summary>
    public static int RequiredMinutes(TimesheetSettings s, TimeSpan worked)
    {
        var step = Math.Max(1, s.RoundToMinutes);
        var rounded = (int)Math.Ceiling(worked.TotalMinutes / step) * step;
        return Math.Max(s.MinimumMinutes, rounded);
    }

    /// <summary>Tops the draft up to <paramref name="required"/> minutes, adding the gap to the largest entry.</summary>
    public static void EnsureMinimum(TimesheetDraft draft, int required, TimesheetSettings s)
    {
        var total = draft.Entries.Sum(e => e.Minutes);
        if (total >= required) return;
        if (draft.Entries.Count == 0)
        {
            var project = Project(s, null);
            draft.Entries.Add(new DraftEntry { ProjectId = project.Id, ProjectName = project.Name, Category = s.DefaultCategory, Minutes = required });
            return;
        }
        draft.Entries.OrderByDescending(e => e.Minutes).First().Minutes += required - total;
    }

    /// <summary>The known project whose name or id matches (case and spaces ignored), else the default project.</summary>
    public static ActivityProject Project(TimesheetSettings s, string? nameOrId, IEnumerable<ActivityProject>? seen = null)
    {
        var known = s.Projects.Concat(seen ?? []).Where(p => p.Id != "").DistinctBy(p => p.Id).ToList();
        static string Key(string x) => Regex.Replace(x, @"[\s_\-]", "").ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(nameOrId))
        {
            var key = Key(nameOrId);
            var match = known.FirstOrDefault(p => Key(p.Name) == key || Key(p.Id) == key)
                        ?? known.FirstOrDefault(p => Key(p.Name).Contains(key) || key.Contains(Key(p.Name)));
            if (match is not null) return match;
        }
        return known.FirstOrDefault(p => p.Id == s.DefaultProjectId) ?? known.FirstOrDefault() ?? new ActivityProject(s.DefaultProjectId, "");
    }

    /// <summary>
    /// Reads the /daily-status --ponctuel answer: the LAST JSON object in the text (fenced or not) with an "entries" array
    /// of { project, category, minutes | hours, comment }.
    /// </summary>
    public static TimesheetDraft? ParseSuggestion(string output, DateOnly day, TimesheetSettings s, IEnumerable<ActivityProject>? seen = null)
    {
        foreach (var candidate in JsonObjects(output).Reverse())
        {
            JsonNode? node;
            try { node = JsonNode.Parse(candidate); } catch { continue; }
            if (node?["entries"] is not JsonArray entries) continue;
            var draft = new TimesheetDraft { Date = day, Source = "daily-status", Note = node["note"]?.ToString() };
            foreach (var e in entries.OfType<JsonObject>())
            {
                var minutes = Num(e["minutes"]) ?? Num(e["hours"]) * 60 ?? 0;
                if (minutes <= 0) continue;
                var project = Project(s, e["project"]?.ToString(), seen);
                var category = e["category"]?.ToString();
                var cat = s.Categories.FirstOrDefault(c => string.Equals(c, category, StringComparison.OrdinalIgnoreCase))
                          ?? s.DefaultCategory;   // the portal's dropdown accepts only its own values
                draft.Entries.Add(new DraftEntry
                {
                    ProjectId = project.Id, ProjectName = project.Name, Category = cat,
                    Minutes = (int)Math.Round(minutes), Comment = e["comment"]?.ToString()?.Trim() ?? "",
                });
            }
            return draft;
        }
        return null;
    }

    static double? Num(JsonNode? n) => n is JsonValue v
        ? v.TryGetValue<double>(out var d) ? d : v.TryGetValue<string>(out var s) && double.TryParse(s, CultureInfo.InvariantCulture, out var p) ? p : null
        : null;

    /// <summary>Balanced {...} blocks in the text, in order (strings respected).</summary>
    static IEnumerable<string> JsonObjects(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '{') continue;
            int depth = 0, j = i;
            var inString = false;
            for (; j < text.Length; j++)
            {
                var c = text[j];
                if (inString) { if (c == '\\') j++; else if (c == '"') inString = false; continue; }
                if (c == '"') inString = true;
                else if (c == '{') depth++;
                else if (c == '}' && --depth == 0) break;
            }
            if (j >= text.Length) yield break;
            yield return text[i..(j + 1)];
            i = j;
        }
    }
}

/// <summary>Runs /daily-status through Claude Code (headless) and turns its answer into a draft.</summary>
public sealed class TimesheetSuggester(PonctuelConfig config, ForensicLog log)
{
    public async Task<TimesheetDraft> SuggestAsync(DateOnly day, TimeSpan worked, IEnumerable<ActivityProject> seen, CancellationToken ct)
    {
        var s = config.Timesheet;
        var required = TimesheetPlanner.RequiredMinutes(s, worked);
        TimesheetDraft? draft = null;
        string? failure = null;
        try
        {
            var output = await RunAsync(s, day, ct).ConfigureAwait(false);
            draft = TimesheetPlanner.ParseSuggestion(output, day, s, seen);
            if (draft is null) failure = "la respuesta de /daily-status no trae el JSON esperado";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { failure = $"/daily-status tardó más de {s.SuggestTimeoutSeconds}s"; }
        catch (Exception ex) when (ex is not OperationCanceledException) { failure = ex.Message; }

        if (draft is null)
        {
            log.Write("TIMESHEET_SUGGEST_FAIL", failure ?? "sin respuesta");
            draft = new TimesheetDraft { Date = day, Source = "fallback", Note = $"No se pudo usar /daily-status ({failure}). Completa los comentarios." };
        }
        draft.GeneratedAt = DateTimeOffset.Now;
        TimesheetPlanner.EnsureMinimum(draft, required, s);
        log.Write("TIMESHEET_SUGGEST", $"{day:yyyy-MM-dd}: {draft.Entries.Count} registro(s), {Spanish.Duration(TimeSpan.FromMinutes(draft.Entries.Sum(e => e.Minutes)))} ({draft.Source})");
        return draft;
    }

    /// <summary>{date} = yyyy-MM-dd, {categories} = the dropdown values joined by "|", {claudeProjects} = the Claude Code chats folder.</summary>
    internal static string Arguments(TimesheetSettings s, DateOnly day) => s.SuggestArguments
        .Replace("{date}", $"{day:yyyy-MM-dd}")
        .Replace("{categories}", string.Join("|", s.Categories.Select(c => c.Replace("\"", ""))))
        .Replace("{claudeProjects}", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects"));

    static async Task<string> RunAsync(TimesheetSettings s, DateOnly day, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(s.SuggestCommand, Arguments(s, day))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = s.SuggestWorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        if (OperatingSystem.IsWindows() && !Path.HasExtension(s.SuggestCommand) && Resolve(s.SuggestCommand) is { } exe) psi.FileName = exe;
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"no se pudo iniciar {s.SuggestCommand}");
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(s.SuggestTimeoutSeconds));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { try { process.Kill(entireProcessTree: true); } catch { } throw; }
        var output = await stdout.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            var err = (await stderr.ConfigureAwait(false)).Trim();
            throw new InvalidOperationException($"{s.SuggestCommand} terminó con código {process.ExitCode}{(err.Length > 0 ? ": " + (err.Length > 200 ? err[..200] : err) : "")}");
        }
        return output;
    }

    /// <summary>"claude" on Windows is usually claude.exe or claude.cmd somewhere on PATH.</summary>
    static string? Resolve(string command)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var ext in new[] { ".exe", ".cmd", ".bat" })
            {
                var candidate = Path.Combine(dir.Trim(), command + ext);
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }
}
