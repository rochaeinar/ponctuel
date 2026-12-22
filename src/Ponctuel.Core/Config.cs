using System.Text.Json;



namespace Ponctuel.Core;



/// <summary>config.json (plan §4.2). Defaults are the values agreed in the plan.</summary>

public sealed class PonctuelConfig

{

    // --- Endpoints (verified against the portal bundle, Rev. 6) ---

    public string ApiBaseUrl { get; set; } = "https://ponctuel.jalasoft.com/";

    public string PortalUrl { get; set; } = "https://ponctuel.jalasoft.com/";

    public string Authority { get; set; } = "https://login.jala.systems/auth/realms/jalasoft";

    public string ClientId { get; set; } = "ponctuel";

    public string OidcStorageKey { get; set; } = "oidc.user:https://login.jala.systems/auth/realms/jalasoft:ponctuel";

    /// <summary>Keycloak broker alias of "Your @jalasoft.com account" (read from the login page).</summary>

    public string IdpHint { get; set; } = "jala-azure";

    public string IdpButtonText { get; set; } = "@jalasoft.com";



    // --- Mode ---

    /// <summary>Shadow mode (plan §12): the agent decides and notifies but sends nothing. Off only via `ponctuel mode real`.</summary>

    public bool DryRun { get; set; } = true;

    /// <summary>sourceApp of automatic events. Values accepted by the backend: web, mobile, msteams, system, manual.</summary>

    public string SourceApp { get; set; } = "web";

    /// <summary>Optional fixed location; null sends location:null (the portal itself does that when GPS fails).</summary>

    public GeoPoint? FixedLocation { get; set; }



    // --- Thresholds ---

    public int IdleThresholdMinutes { get; set; } = 30;

    public int GraceWindowSeconds { get; set; } = 60;

    public int ActivityDebounceSeconds { get; set; } = 5;

    public int MinDwellMinutes { get; set; } = 3;

    public int MaxEventsPerDay { get; set; } = 30;

    public int PollIntervalSeconds { get; set; } = 15;

    public int TickSeconds { get; set; } = 5;

    /// <summary>Remote desktop disconnect: wait this long for a reconnect before checking out. 15 min (2026-11-13): the user
    /// closes and reopens the connection several times a day; with 2 min that left check-out/in pairs of seconds.</summary>
    public int RemoteDisconnectGraceSeconds { get; set; } = 900;

    /// <summary>With the daily target already reached, closing the remote desktop checks out at once (no grace): the laptop
    /// may suspend seconds after the disconnect (2026-11-16 22:08, 2026-11-18 20:45) and the checkout would only go out on
    /// the next wake-up (~03:00), leaving the day open.</summary>
    public bool RemoteDisconnectEndsDoneDay { get; set; } = true;

    /// <summary>Teams in red (meeting, call, presenting) checks in while checked out, even without input on this machine:
    /// the meeting may be on another device (2026-11-11 14:30–15:39 was left out of the shadow day).</summary>
    public bool TeamsMeetingChecksIn { get; set; } = true;
    /// <summary>A pause of the main loop longer than this means the machine was asleep (Modern Standby included).</summary>
    public int SleepGapSeconds { get; set; } = 120;



    // --- Work window (confirmed: Mon–Fri 07:00–23:00) ---

    public List<DayOfWeek> WorkDays { get; set; } =

        [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday];

    public string WorkStart { get; set; } = "07:00";

    public string WorkEnd { get; set; } = "23:00";

    public List<DateOnly> Holidays { get; set; } = [];

    public double DailyTargetHours { get; set; } = 8;

    public double WeeklyTargetHours { get; set; } = 40;
    /// <summary>Toast once a day when the real hours (server) reach DailyTargetHours.</summary>
    public bool NotifyDailyTarget { get; set; } = true;
    /// <summary>Working on this machine while the server says "out" (forgot to check in; mostly shadow mode, 2026-11-30):
    /// a notification that stays on screen until the check-in.</summary>
    public bool NotifyMissingCheckIn { get; set; } = true;



    // --- Session (plan §10) ---

    public int RefreshAtLifetimePct { get; set; } = 60;

    public string CanaryCheckTime { get; set; } = "06:30";

    public List<int> SilentReauthDelayMinutes { get; set; } = [1, 5, 15];

    public int LoginReminderMinutes { get; set; } = 30;

    public int LoginWindowTimeoutMinutes { get; set; } = 10;

    public int SilentLoginTimeoutSeconds { get; set; } = 45;

    public int RateLimitPauseMinutes { get; set; } = 60;

    public int HttpTimeoutSeconds { get; set; } = 20;



    // --- Resilience (plan §9.1) ---

    public int UnexpectedGapMinutes { get; set; } = 10;

    public int WatchdogAlertAfterFailures { get; set; } = 3;

    public int HeartbeatStaleMinutes { get; set; } = 3;



    public WitnessSettings Witnesses { get; set; } = new();

    /// <summary>Timesheet (activities) prefilled from /daily-status. Enabled = false hides it and silences its notifications.</summary>
    public TimesheetSettings Timesheet { get; set; } = new();



    public string TokenEndpoint => Authority.TrimEnd('/') + "/protocol/openid-connect/token";

    public TimeSpan IdleThreshold => TimeSpan.FromMinutes(IdleThresholdMinutes);



    public static PonctuelConfig Load(PonctuelPaths paths, ForensicLog? log = null)

    {

        if (!File.Exists(paths.Config) && !File.Exists(paths.Config + ".bak"))

        {

            var fresh = new PonctuelConfig();

            fresh.Save(paths);

            return fresh;

        }

        var config = DurableFile.ReadJson<PonctuelConfig>(paths.Config, why => log?.Write("CONFIG_FALLBACK", why), Json.Config);

        if (config is null)

        {

            log?.Write("CONFIG_INVALID", "config.json y su .bak son inválidos: se usan los valores por defecto");

            return new PonctuelConfig();

        }

        return config;

    }



    public void Save(PonctuelPaths paths) => DurableFile.WriteJson(paths.Config, this, Json.Config);

}



public sealed record GeoPoint(double Latitude, double Longitude);



public sealed class WitnessSettings

{

    public int MicCamCapMinutes { get; set; } = 120;

    /// <summary>Busy / DoNotDisturb / in a call: a real meeting.</summary>
    public int TeamsStrongCapMinutes { get; set; } = 240;
    /// <summary>Green (Available) while this machine is idle. Lowered from 240 (2026-10-06): Teams stayed green ~50 min after leaving for lunch.</summary>
    public int TeamsAvailableCapMinutes { get; set; } = 60;

    public int TeamsIdleCapMinutes { get; set; } = 30;

    public int TeamsDebounceSeconds { get; set; } = 90;

    public string TeamsCloudContext { get; set; } = "teams.microsoft.com";

    public string? TeamsLogDirectory { get; set; }

    /// <summary>
    /// Account whose presence counts for the "horas válidas en Teams" (what the company checks): its position in the
    /// Teams global-state line (1 = first). 0 = all accounts combined (a meeting in any of them counts).
    /// </summary>
    public int TeamsCompanyAccount { get; set; }

    /// <summary>Red in Teams (meetings) also counts as "horas válidas": the company tool registers meetings. Off = only green.</summary>
    public bool TeamsCountMeetings { get; set; } = true;

    public int FullscreenCapMinutes { get; set; } = 120;

    public int ClaudeCapMinutes { get; set; } = 60;

    public int ClaudeActiveMinutes { get; set; } = 3;

    public string? ClaudeProjectsDirectory { get; set; }

    public int ProcessScanSeconds { get; set; } = 60;



    /// <summary>Extensible list (plan §5.4): adding a witness is adding a line here.</summary>

    public List<ProcessWitnessRule> Processes { get; set; } =

    [

        new() { Name = "build/test", Pattern = @"vitest|jest|playwright test|dotnet(\.exe)?""?\s+(test|build|watch)\b|npm(\.cmd)?""?\s+(run\s+)?(test|build)\b", CapMinutes = 45 },

    ];

}



public sealed class ProcessWitnessRule

{

    public string Name { get; set; } = "";

    /// <summary>Regex matched against the process command line (case-insensitive).</summary>

    public string Pattern { get; set; } = "";

    public int CapMinutes { get; set; } = 45;

    public string Strength { get; set; } = "Weak";

}



/// <summary>Work window rules (plan §4.1): no automatic events outside Mon–Fri 07:00–23:00 or on holidays.</summary>

public sealed class WorkCalendar

{

    readonly PonctuelConfig _config;

    readonly TimeSpan _start;

    readonly TimeSpan _end;



    public WorkCalendar(PonctuelConfig config)

    {

        _config = config;

        _start = TimeSpan.Parse(config.WorkStart);

        _end = TimeSpan.Parse(config.WorkEnd);

    }



    public bool IsWorkDay(DateOnly day) => _config.WorkDays.Contains(day.DayOfWeek) && !_config.Holidays.Contains(day);



    public bool IsWithinWindow(DateTimeOffset now)

    {

        var local = now.LocalDateTime;

        return IsWorkDay(DateOnly.FromDateTime(local)) && local.TimeOfDay >= _start && local.TimeOfDay < _end;

    }



    public DateTimeOffset WorkStartOf(DateTimeOffset moment) => At(moment, _start);

    public DateTimeOffset WorkEndOf(DateTimeOffset moment) => At(moment, _end);



    static DateTimeOffset At(DateTimeOffset moment, TimeSpan time)

    {

        var local = moment.LocalDateTime.Date + time;

        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));

    }



    public string DescribeNonWorkDay(DateOnly day) =>

        _config.Holidays.Contains(day) ? "feriado" : Spanish.DayName(day.DayOfWeek).ToLowerInvariant();

}



public static class Spanish

{

    public static string DayName(DayOfWeek d) => d switch

    {

        DayOfWeek.Monday => "Lunes",

        DayOfWeek.Tuesday => "Martes",

        DayOfWeek.Wednesday => "Miércoles",

        DayOfWeek.Thursday => "Jueves",

        DayOfWeek.Friday => "Viernes",

        DayOfWeek.Saturday => "Sábado",

        _ => "Domingo",

    };



    public static string Short(DayOfWeek d) => DayName(d)[..3];



    static readonly string[] Months =

        ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"];



    public static string LongDate(DateOnly d) => $"{DayName(d.DayOfWeek)} {d.Day} de {Months[d.Month - 1]} {d.Year}";

    public static string MonthShort(int month) => Months[month - 1][..3];



    public static string Duration(TimeSpan t)

    {

        var negative = t < TimeSpan.Zero;

        t = t.Duration();

        var text = t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}" : $"{t.Minutes}m";

        return negative ? "-" + text : text;

    }

}

