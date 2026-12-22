using System.Text.Json;
using Ponctuel.Core;

namespace Ponctuel.Agent;

/// <summary>
/// Timesheet (activities): the Timesheet and Semana tabs of the "Hoy" window, drafts prefilled by /daily-status, and the
/// end-of-day notification. Everything here is skipped while Timesheet.Enabled is off (only the hours of the week stay).
/// </summary>
sealed partial class AgentContext
{
    readonly Dictionary<DateOnly, List<Activity>> _activities = [];   // by day, for the weeks already read
    readonly HashSet<DateOnly> _activityWeeks = [];                     // Mondays read from the server
    readonly Dictionary<DateOnly, List<Mark>> _pastWeekMarks = [];      // Monday → marks, for weeks other than the current one
    readonly HashSet<DateOnly> _generating = [];
    readonly HashSet<DateOnly> _saving = [];
    List<ActivityProject>? _portalProjects;            // the portal's project dropdown, read once (null until read)
    DateTimeOffset _activitiesAt = DateTimeOffset.MinValue;
    DateOnly? _tsDay;
    int _weekOffset;
    string? _tsError;
    string? _openTab;
    DateOnly _tsLaterDay;
    bool _tsToastPending;

    TimesheetSettings Ts => _s.Config.Timesheet;
    TimesheetDraftStore Drafts => new(_s.Paths);
    static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    // =====================================================================================
    // Server reads
    // =====================================================================================

    /// <summary>Activities of the current week and the two before it (pending days), at most every 10 min unless forced.</summary>
    async Task RefreshActivitiesAsync(bool force = false)
    {
        if (!Ts.Enabled || AuthState.Load(_s.Paths).Status != AuthStatus.Ok) return;
        var now = _s.Clock.Now;
        if (!force && now - _activitiesAt < TimeSpan.FromMinutes(10)) return;
        _activitiesAt = now;
        if (_portalProjects is null || force) await LoadProjectsAsync();
        var monday = Timesheet.Monday(DateOnly.FromDateTime(now.LocalDateTime));
        await LoadActivityWeeksAsync([monday.AddDays(-14), monday.AddDays(-7), monday], force: true);
        await LoadPastWeekMarksAsync(monday.AddDays(-7));
        await LoadPastWeekMarksAsync(monday.AddDays(-14));
    }

    async Task LoadProjectsAsync()
    {
        try
        {
            var userId = await _s.Sender.EnsureUserIdAsync(_stop.Token);
            var list = await _s.Api.GetProjectsAsync(userId, _stop.Token);
            if (list.Count > 0) _portalProjects = list;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _s.Log.Write("TIMESHEET_PROJECTS_FAIL", ex.Message);   // the configured list (Staritas) is used meanwhile
        }
    }

    async Task LoadActivityWeeksAsync(IReadOnlyList<DateOnly> mondays, bool force)
    {
        var wanted = mondays.Where(m => force || !_activityWeeks.Contains(m)).OrderBy(m => m).ToList();
        if (wanted.Count == 0) return;
        try
        {
            var userId = await _s.Sender.EnsureUserIdAsync(_stop.Token);
            var from = wanted[0];
            var to = wanted[^1].AddDays(6);
            var list = await _s.Api.GetActivitiesAsync(userId, from, to, _stop.Token);
            foreach (var m in wanted)
            {
                _activityWeeks.Add(m);
                for (var i = 0; i < 7; i++) _activities.Remove(m.AddDays(i));
            }
            foreach (var g in list.GroupBy(a => a.Date)) _activities[g.Key] = g.ToList();
            _tsError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _tsError = $"No se pudo leer el timesheet: {ex.Message}";
            _s.Log.Write("TIMESHEET_READ_FAIL", ex.Message);
        }
        _ui.Post(_ => _today?.Push(), null);
    }

    async Task LoadPastWeekMarksAsync(DateOnly monday)
    {
        if (monday == Timesheet.Monday(DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime)) || _pastWeekMarks.ContainsKey(monday)) return;
        if (await _s.ServerMarksAsync(monday, _stop.Token) is { } marks) _pastWeekMarks[monday] = marks;
    }

    List<Mark> MarksOfWeek(DateOnly monday) =>
        monday == Timesheet.Monday(DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime)) ? _serverWeek ?? []
        : _pastWeekMarks.TryGetValue(monday, out var m) ? m : [];

    List<Activity> SavedOn(DateOnly day) => _activities.TryGetValue(day, out var list) ? list : [];

    /// <summary>Projects for the dropdown and for matching /daily-status names: the portal list (or the configured one), plus the ones in saved rows.</summary>
    IEnumerable<ActivityProject> SeenProjects() =>
        (_portalProjects ?? []).Concat(Ts.Projects).Concat(_activities.Values.SelectMany(l => l).Select(a => a.Project)).Where(p => p.Id != "").DistinctBy(p => p.Id);

    bool Filled(DateOnly day) => SavedOn(day).Sum(a => a.Minutes) > 0;

    /// <summary>Past working days (last two weeks) with nothing saved: what the "Falta" chips and the badge show.</summary>
    List<DateOnly> PendingDays(DateOnly today)
    {
        var list = new List<DateOnly>();
        for (var d = today.AddDays(-1); d >= Timesheet.Monday(today).AddDays(-14); d = d.AddDays(-1))
            if (_activityWeeks.Contains(Timesheet.Monday(d)) && _s.Calendar.IsWorkDay(d) && !Filled(d)) list.Add(d);
        return list.OrderBy(d => d).ToList();
    }

    // =====================================================================================
    // Drafts
    // =====================================================================================

    /// <summary>Runs /daily-status for a day in the background (only the command runs off the UI thread).</summary>
    void GenerateDraft(DateOnly day)
    {
        if (!Ts.Enabled || !_generating.Add(day)) return;
        _ = GenerateDraftAsync(day);
    }

    async Task GenerateDraftAsync(DateOnly day)
    {
        try
        {
            _today?.Push();
            if (day != DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime)) await LoadPastWeekMarksAsync(Timesheet.Monday(day));
            var worked = Timesheet.Build(day, MarksOfWeek(Timesheet.Monday(day)), _s.Clock.Now).Worked;
            var seen = SeenProjects().ToList();
            var suggester = new TimesheetSuggester(_s.Config, _s.Log);
            var draft = await Task.Run(() => suggester.SuggestAsync(day, worked, seen, _stop.Token));
            Drafts.Put(draft);
        }
        catch (Exception ex) { _s.Log.Error("TIMESHEET_SUGGEST", ex); }
        finally
        {
            _generating.Remove(day);
            _today?.Push();
            UpdateTimesheetToast();
        }
    }

    DateOnly _draftTriedDay;

    /// <summary>From the main loop: once today's target is reached, prepare the draft so it is ready at the end of the day.</summary>
    void PrepareTimesheet(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        if (!Ts.Enabled || _serverWeek is null || _draftTriedDay == today || !_activityWeeks.Contains(Timesheet.Monday(today)) || Filled(today)) return;
        if (Timesheet.Build(today, _serverWeek, now).Worked < TimeSpan.FromHours(_s.Config.DailyTargetHours)) return;
        _draftTriedDay = today;
        if (Drafts.Get(today) is null) GenerateDraft(today);
    }

    sealed record RowDto(string? Id, string ProjectId, string ProjectName, string Category, int Minutes, string Comment);
    sealed record SaveDto(string Date, List<RowDto> Rows, List<string>? Deleted);

    /// <summary>Saves a day: PUT for changed rows that exist, POST for new ones, DELETE for removed ones. Stops at the first error.</summary>
    async Task SaveDayAsync(SaveDto dto)
    {
        var day = DateOnly.Parse(dto.Date);
        _saving.Add(day);
        var saved = SavedOn(day).Where(a => a.Id is not null).ToDictionary(a => a.Id!);
        int created = 0, updated = 0, deleted = 0;
        try
        {
            foreach (var id in dto.Deleted ?? [])
                if (saved.ContainsKey(id)) { await _s.Api.DeleteActivityAsync(id, _stop.Token); deleted++; }
            foreach (var r in dto.Rows.Where(r => r.Minutes > 0))
            {
                var project = new ActivityProject(r.ProjectId, r.ProjectName);
                var activity = new Activity(r.Id, day, project, r.Category, r.Minutes, r.Comment.Trim());
                if (r.Id is not null && saved.TryGetValue(r.Id, out var old))
                {
                    if (old with { Comment = old.Comment.Trim() } != activity) { await _s.Api.UpdateActivityAsync(activity, _stop.Token); updated++; }
                }
                else { await _s.Api.CreateActivityAsync(activity with { Id = null }, _stop.Token); created++; }
            }
            Drafts.Remove(day);
            _tsError = null;
            _s.Log.Write("TIMESHEET_SAVE", $"{day:yyyy-MM-dd}: {created} nuevo(s), {updated} editado(s), {deleted} eliminado(s)");
            _notifier.Remove("timesheet");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _tsError = $"No se pudo guardar ({created} nuevo(s), {updated} editado(s), {deleted} eliminado(s) antes del error): {ex.Message}";
            _s.Log.Write("TIMESHEET_SAVE_FAIL", _tsError);
        }
        try { await LoadActivityWeeksAsync([Timesheet.Monday(day)], force: true); }
        finally { _saving.Remove(day); }
    }

    async Task DeleteActivityAsync(string id, DateOnly day)
    {
        try
        {
            await _s.Api.DeleteActivityAsync(id, _stop.Token);
            _s.Log.Write("TIMESHEET_DELETE", $"{day:yyyy-MM-dd} id={id}");
            _tsError = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _tsError = $"No se pudo eliminar el registro: {ex.Message}";
            _s.Log.Write("TIMESHEET_DELETE_FAIL", ex.Message);
        }
        await LoadActivityWeeksAsync([Timesheet.Monday(day)], force: true);
    }

    // =====================================================================================
    // Actions from the window ("ts:...") and from toasts
    // =====================================================================================

    async Task TimesheetActionAsync(string action)
    {
        var parts = action.Split(':', 3);
        var verb = parts.Length > 1 ? parts[1] : "";
        var arg = parts.Length > 2 ? parts[2] : "";
        var today = DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime);
        switch (verb)
        {
            case "enable":
                Ts.Enabled = arg == "on";
                _s.Config.Save(_s.Paths);
                _s.Log.Write("SETTINGS", $"timesheet {(Ts.Enabled ? "activado" : "desactivado")} (vista de hoy)");
                if (!Ts.Enabled) _notifier.Remove("timesheet");
                else await RefreshActivitiesAsync(force: true);
                break;
            case "day" when DateOnly.TryParse(arg, out var day):
                _tsDay = day > today ? today : day;
                await LoadActivityWeeksAsync([Timesheet.Monday(_tsDay.Value)], force: false);
                if (_tsDay != today) await LoadPastWeekMarksAsync(Timesheet.Monday(_tsDay.Value));
                break;
            case "week" when int.TryParse(arg, out var delta):
                _weekOffset = delta == 0 ? 0 : Math.Min(0, _weekOffset + delta);
                var monday = Timesheet.Monday(today).AddDays(7 * _weekOffset);
                await LoadPastWeekMarksAsync(monday);
                await LoadActivityWeeksAsync([monday], force: false);
                break;
            case "generate" when DateOnly.TryParse(arg, out var day):
                GenerateDraft(day);
                break;
            case "discard" when DateOnly.TryParse(arg, out var day):
                Drafts.Remove(day);
                break;
            case "save":
                if (JsonSerializer.Deserialize<SaveDto>(arg, WebJson) is { } dto) await SaveDayAsync(dto);
                break;
            case "delete":
            {
                var split = arg.Split('|');
                if (split.Length == 2 && DateOnly.TryParse(split[1], out var day)) await DeleteActivityAsync(split[0], day);
                break;
            }
            case "reload":
                await RefreshActivitiesAsync(force: true);
                break;
        }
    }

    void OpenTimesheet()
    {
        _openTab = "timesheet";
        _tsDay = DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime);
        _notifier.Remove("timesheet");
        ShowToday();
    }

    void TimesheetLater()
    {
        _tsLaterDay = DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime);
        _notifier.Remove("timesheet");
        _s.Log.Write("TIMESHEET_LATER", "aviso del timesheet silenciado por hoy");
    }

    // =====================================================================================
    // End-of-day notification
    // =====================================================================================

    /// <summary>A checkout went through: at the end of the day (target reached), suggest filling today's timesheet.</summary>
    async Task SuggestTimesheetAfterCheckoutAsync()
    {
        if (!Ts.Enabled) return;
        await RefreshActivitiesAsync(force: true);
        _tsToastPending = true;
        UpdateTimesheetToast();
    }

    /// <summary>
    /// Shows the end-of-day toast once the draft is ready (it is generated first if missing). Nothing when the timesheet is
    /// off, today is already saved, the target was not reached, or "Más tarde" was chosen today.
    /// </summary>
    void UpdateTimesheetToast()
    {
        if (!_tsToastPending) return;
        var now = _s.Clock.Now;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        if (!Ts.Enabled || _serverWeek is null || _tsLaterDay == today || Filled(today)
            || Timesheet.Build(today, _serverWeek, now).Worked < TimeSpan.FromHours(_s.Config.DailyTargetHours))
        {
            _tsToastPending = false;
            return;
        }
        var draft = Drafts.Get(today);
        if (draft is null) { GenerateDraft(today); return; }   // shown when the draft is ready
        _tsToastPending = false;
        var total = Spanish.Duration(TimeSpan.FromMinutes(draft.Entries.Sum(e => e.Minutes)));
        _notifier.Show("timesheet", $"Completaste las {_s.Config.DailyTargetHours:0}h de hoy",
            $"Tu timesheet ya está prellenado con {total} en {draft.Entries.Count} registro(s). Revísalo y guárdalo antes de salir.",
            persistent: true, silent: false,
            new ToastButton("Revisar timesheet", "ponctuel://timesheet"), new ToastButton("Más tarde", "ponctuel://timesheet-later"));
    }

    // =====================================================================================
    // Data for the window
    // =====================================================================================

    /// <summary>A draft made before the dropdown values were known (or a stray value) shows the default category instead.</summary>
    string ValidCategory(string c) => Ts.Categories.FirstOrDefault(x => string.Equals(x, c, StringComparison.OrdinalIgnoreCase)) ?? Ts.DefaultCategory;

    static string Label(DateOnly d) => $"{Spanish.Short(d.DayOfWeek)} {d.Day}";

    object? TimesheetData(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        if (!Ts.Enabled) return new { enabled = false };
        var day = _tsDay is { } d && d <= today ? d : today;
        var monday = Timesheet.Monday(day);
        var worked = Timesheet.Build(day, MarksOfWeek(monday), now).Worked;
        var saved = SavedOn(day);
        var draft = saved.Count == 0 ? Drafts.Get(day) : null;
        var projects = SeenProjects().Select(p => new { id = p.Id, name = p.Name }).ToList();
        var categories = Ts.Categories.Concat(_activities.Values.SelectMany(l => l).Select(a => a.Category)).Where(c => c != "").Distinct().ToList();
        var pending = PendingDays(today);

        var strip = Enumerable.Range(0, 7).Select(i => monday.AddDays(i))
            .Where(x => x.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) || Filled(x) || x == day)
            .Select(x => new
            {
                date = $"{x:yyyy-MM-dd}",
                label = Label(x) + (x == today ? " · hoy" : ""),
                minutes = SavedOn(x).Sum(a => a.Minutes),
                draft = !Filled(x) && Drafts.Get(x) is not null,
                pending = pending.Contains(x),
                future = x > today,
                holiday = !_s.Calendar.IsWorkDay(x) && x.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
                selected = x == day,
            });

        return new
        {
            enabled = true,
            projects,
            categories,
            defaultProjectId = Ts.DefaultProjectId,
            defaultCategory = Ts.DefaultCategory,
            error = _tsError,
            pending = pending.Where(p => Timesheet.Monday(p) != monday).Select(p => new { date = $"{p:yyyy-MM-dd}", label = Label(p) }),
            pendingCount = pending.Count,
            strip,
            day = new
            {
                date = $"{day:yyyy-MM-dd}",
                title = $"{Spanish.DayName(day.DayOfWeek)} {day.Day}",
                isToday = day == today,
                loaded = _activityWeeks.Contains(monday),
                required = TimesheetPlanner.RequiredMinutes(Ts, worked),
                worked = worked.TotalMinutes,
                generating = _generating.Contains(day),
                saving = _saving.Contains(day),
                saved = saved.Select(a => new { id = a.Id, projectId = a.Project.Id, projectName = a.Project.Name, category = a.Category, minutes = a.Minutes, comment = a.Comment }),
                draft = draft is null ? null : new
                {
                    source = draft.Source,
                    note = draft.Note,
                    generatedAt = $"{draft.GeneratedAt.ToLocalTime():HH:mm}",
                    entries = draft.Entries.Select(e => new { id = (string?)null, projectId = e.ProjectId, projectName = e.ProjectName, category = ValidCategory(e.Category), minutes = e.Minutes, comment = e.Comment }),
                },
            },
        };
    }

    object WeekData(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var monday = Timesheet.Monday(today).AddDays(7 * _weekOffset);
        var marks = MarksOfWeek(monday);
        var account = _s.Config.Witnesses.TeamsCompanyAccount;
        var meetings = _s.Config.Witnesses.TeamsCountMeetings;
        var days = Enumerable.Range(0, 7).Select(i => monday.AddDays(i))
            .Where(x => x.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) || Filled(x) || Timesheet.Build(x, marks, now).Worked > TimeSpan.Zero)
            .Select(x => new
            {
                date = $"{x:yyyy-MM-dd}",
                label = Label(x),
                today = x == today,
                future = x > today,
                workday = _s.Calendar.IsWorkDay(x),
                holiday = !_s.Calendar.IsWorkDay(x) && x.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday),
                ponctuel = Timesheet.Build(x, marks, now).Worked.TotalMinutes,
                teams = _teams.Day(x, now, account, meetings) is { Spans.Count: > 0 } t ? t.Valid.TotalMinutes : (double?)null,
                timesheet = SavedOn(x).Sum(a => a.Minutes),
                draft = Ts.Enabled && !Filled(x) && Drafts.Get(x) is { } dr ? dr.Entries.Sum(e => e.Minutes) : 0,
            }).ToList();
        var friday = monday.AddDays(4);
        var title = monday.Month == friday.Month
            ? $"Semana {Timesheet.IsoWeek(monday)} · {monday.Day}–{friday.Day} {Spanish.MonthShort(monday.Month)}"
            : $"Semana {Timesheet.IsoWeek(monday)} · {monday.Day} {Spanish.MonthShort(monday.Month)} – {friday.Day} {Spanish.MonthShort(friday.Month)}";
        var workdays = Enumerable.Range(0, 7).Count(i => _s.Calendar.IsWorkDay(monday.AddDays(i)));
        var rows = Ts.Enabled
            ? Enumerable.Range(0, 7).Select(i => monday.AddDays(i)).SelectMany(x => SavedOn(x).Select(a => new
            {
                id = a.Id, date = $"{x:yyyy-MM-dd}", label = Label(x), project = a.Project.Name, category = a.Category, minutes = a.Minutes, comment = a.Comment,
            })).ToList<object>()
            : [];
        var past = Enumerable.Range(1, 2).Select(k =>
        {
            var m = Timesheet.Monday(today).AddDays(-7 * k);
            var pm = _pastWeekMarks.TryGetValue(m, out var list) ? list : null;
            var missing = Enumerable.Range(0, 7).Select(i => m.AddDays(i)).Where(x => _s.Calendar.IsWorkDay(x) && !Filled(x)).ToList();
            return new
            {
                offset = -k,
                title = $"Semana {Timesheet.IsoWeek(m)} · {m.Day}–{m.AddDays(4).Day} {Spanish.MonthShort(m.AddDays(4).Month)}",
                ponctuel = pm is null ? (double?)null : Enumerable.Range(0, 7).Sum(i => Timesheet.Build(m.AddDays(i), pm, now).Worked.TotalMinutes),
                timesheet = Enumerable.Range(0, 7).Sum(i => SavedOn(m.AddDays(i)).Sum(a => a.Minutes)),
                loaded = _activityWeeks.Contains(m),
                missing = Ts.Enabled && _activityWeeks.Contains(m) ? missing.Select(Label).ToList() : [],
            };
        }).Where(_ => _weekOffset == 0);
        return new
        {
            offset = _weekOffset,
            title,
            target = _s.Config.DailyTargetHours * 60,
            weekTarget = workdays * _s.Config.DailyTargetHours * 60,
            days,
            ponctuel = days.Sum(x => x.ponctuel),
            teams = days.Any(x => x.teams is not null) ? days.Sum(x => x.teams ?? 0) : (double?)null,
            timesheet = days.Sum(x => x.timesheet),
            rows,
            past,
            loadedMarks = _weekOffset == 0 || _pastWeekMarks.ContainsKey(monday),
        };
    }
}
