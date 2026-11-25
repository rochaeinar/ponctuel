using System.Globalization;
using System.Net;
using System.Text;

namespace Ponctuel.Core;

public sealed record Mark(EventType Type, DateTimeOffset At);

public sealed record Interval(DateTimeOffset Start, DateTimeOffset End, bool Provisional);

public sealed class DaySummary
{
    public DateOnly Day { get; init; }
    public List<Interval> Intervals { get; } = [];
    public TimeSpan Worked => Intervals.Aggregate(TimeSpan.Zero, (t, i) => t + (i.End - i.Start));
    public TimeSpan Span => Intervals.Count == 0 ? TimeSpan.Zero : Intervals[^1].End - Intervals[0].Start;
    public TimeSpan Pauses => Span - Worked;
    public int PauseCount => Math.Max(0, Intervals.Count - 1);
    /// <summary>Day with an open check-in or an orphan checkout: flagged, the missing time is never invented.</summary>
    public List<string> Warnings { get; } = [];
    public bool Provisional => Intervals.Any(i => i.Provisional);
    public Dictionary<string, TimeSpan> HeldByWitness { get; } = [];
    public List<GapRecord> Gaps { get; } = [];
    public DateTimeOffset? FirstIn => Intervals.Count > 0 ? Intervals[0].Start : null;
    public DateTimeOffset? LastOut => Intervals.Count > 0 ? Intervals[^1].End : null;
    public bool Incomplete => Warnings.Count > 0;
}

/// <summary>Interval maths of plan §7.4.</summary>
public static class Timesheet
{
    public static DaySummary Build(DateOnly day, IEnumerable<Mark> marks, DateTimeOffset now)
    {
        var summary = new DaySummary { Day = day };
        var list = marks.Where(m => DateOnly.FromDateTime(m.At.LocalDateTime) == day).OrderBy(m => m.At).ToList();
        var isToday = DateOnly.FromDateTime(now.LocalDateTime) == day;
        DateTimeOffset? open = null;
        foreach (var m in list)
        {
            if (m.Type == EventType.CheckIn)
            {
                open ??= m.At; // a duplicated check-in keeps the first one
            }
            else if (open is { } start)
            {
                summary.Intervals.Add(new Interval(start, m.At, false));
                open = null;
            }
            else if (summary.Intervals.Count == 0)
            {
                summary.Warnings.Add($"salida {m.At.ToLocalTime():HH:mm} sin entrada previa en el día");
            }
        }
        if (open is { } dangling)
        {
            if (isToday) summary.Intervals.Add(new Interval(dangling, now, true));
            else summary.Warnings.Add($"entrada {dangling.ToLocalTime():HH:mm} sin salida (no se inventa la hora: corregir con `ponctuel fix {day:yyyy-MM-dd}`)");
        }
        return summary;
    }

    /// <summary>Minutes sustained only by witnesses (no local input), from witness.jsonl (plan §7.2 "presencia remota").</summary>
    public static void AddWitnessTime(DaySummary summary, IEnumerable<WitnessSample> samples, TimeSpan idleThreshold, TimeSpan sampleEvery)
    {
        foreach (var s in samples.Where(s => DateOnly.FromDateTime(s.At.LocalDateTime) == summary.Day))
        {
            if (!s.CheckedIn || s.IdleSeconds < idleThreshold.TotalSeconds || s.Votes is not { Count: > 0 }) continue;
            if (!summary.Intervals.Any(i => s.At >= i.Start && s.At <= i.End)) continue;
            var key = s.Votes[0].Split(':')[0];
            summary.HeldByWitness[key] = summary.HeldByWitness.GetValueOrDefault(key) + sampleEvery;
        }
    }

    public static DateOnly Monday(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    public static int IsoWeek(DateOnly d) => ISOWeek.GetWeekOfYear(d.ToDateTime(TimeOnly.MinValue));
}

/// <summary>One line of witness.jsonl (every minute while the agent runs).</summary>
public sealed record WitnessSample
{
    public DateTimeOffset At { get; init; }
    public bool CheckedIn { get; init; }
    public double IdleSeconds { get; init; }
    public List<string>? Votes { get; init; }
    public Dictionary<string, string>? Status { get; init; }
    public bool Shadow { get; init; }
}

/// <summary>Builds the text reports of plan §7 (today, week, audit) and the exports of §7.6.</summary>
public sealed class ReportBuilder
{
    readonly PonctuelConfig _config;
    readonly PonctuelPaths _paths;
    readonly IClock _clock;

    public ReportBuilder(PonctuelConfig config, PonctuelPaths paths, IClock? clock = null)
    {
        _config = config;
        _paths = paths;
        _clock = clock ?? SystemClock.Instance;
    }

    /// <summary>Valid Teams time of a day (green, plus red when TeamsCountMeetings), null without data. Default: the history kept by the agent.</summary>
    public Func<DateOnly, TimeSpan?>? TeamsValid { get; set; }

    Func<DateOnly, TimeSpan?> Teams()
    {
        if (TeamsValid is { } f) return f;
        var log = new TeamsPresenceLog(_paths.TeamsPresence, () => "", () => _config.Witnesses.TeamsCloudContext);
        return day => log.Day(day, _clock.Now, _config.Witnesses.TeamsCompanyAccount, _config.Witnesses.TeamsCountMeetings) is { Spans.Count: > 0 } t ? t.Valid : null;
    }

    public List<Mark> LocalMarks(bool shadow = false)
    {
        if (shadow)
            return DurableFile.ReadJsonLines<HistoryRecord>(_paths.Shadow).Select(h => new Mark(h.Type, h.At)).ToList();
        return new EventHistory(_paths).ReadAll().Select(h => new Mark(h.Type, h.At)).ToList();
    }

    public DaySummary Day(DateOnly day, IEnumerable<Mark> marks, bool shadow = false)
    {
        var summary = Timesheet.Build(day, marks, _clock.Now);
        var samples = DurableFile.ReadJsonLines<WitnessSample>(_paths.Witness).Where(s => s.Shadow == shadow);
        Timesheet.AddWitnessTime(summary, samples, _config.IdleThreshold, TimeSpan.FromMinutes(1));
        summary.Gaps.AddRange(new GapLog(_paths).On(day));
        foreach (var g in summary.Gaps.Where(g => g.Resolution is null))
            summary.Warnings.Add($"apagado inesperado {g.From.ToLocalTime():HH:mm}–{g.To.ToLocalTime():HH:mm} con la entrada abierta");
        return summary;
    }

    public string Today(DateOnly day, List<Mark> local, List<Mark>? server, bool shadow = false)
    {
        var s = Day(day, server ?? local, shadow);
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"  {Spanish.LongDate(day)}{(shadow ? "   [modo sombra: lo que el agente habría hecho]" : "")}");
        sb.AppendLine();
        if (s.Intervals.Count == 0) sb.AppendLine("  Sin registros.");
        foreach (var i in s.Intervals)
            sb.AppendLine($"  {i.Start.ToLocalTime():HH:mm} ─── {(i.Provisional ? "ahora" : i.End.ToLocalTime().ToString("HH:mm"))}   Check-In → {(i.Provisional ? "(abierto)" : "Check-Out")}   {Spanish.Duration(i.End - i.Start),8}{(i.Provisional ? "  provisional" : "")}");
        var target = TimeSpan.FromHours(_config.DailyTargetHours);
        sb.AppendLine($"  {"",44}─────");
        sb.AppendLine($"  {"Trabajado",-44}{Spanish.Duration(s.Worked)}");
        sb.AppendLine($"  {"Objetivo",-44}{Spanish.Duration(target)}      {Sign(s.Worked - target)}");
        sb.AppendLine($"  {"Pausas",-44}{Spanish.Duration(s.Pauses)}  ({s.PauseCount})");
        if (s.HeldByWitness.Count > 0)
        {
            var held = s.HeldByWitness.Aggregate(TimeSpan.Zero, (a, kv) => a + kv.Value);
            sb.AppendLine();
            sb.AppendLine("  De los cuales:");
            sb.AppendLine($"    {"En este equipo (teclado/mouse)",-42}{Spanish.Duration(s.Worked - held)}");
            foreach (var (w, t) in s.HeldByWitness.OrderByDescending(kv => kv.Value))
                sb.AppendLine($"    {(w == "teams" ? "Presencia remota (Teams)" : $"Sostenido por testigo: {w}"),-42}{Spanish.Duration(t)}");
        }
        foreach (var w in s.Warnings) sb.AppendLine($"  ⚠️  {w}");
        if (!shadow)
        {
            sb.AppendLine();
            var localSummary = Timesheet.Build(day, local, _clock.Now);
            var mine = local.Where(m => DateOnly.FromDateTime(m.At.LocalDateTime) == day).ToList();
            if (server is null)
                sb.AppendLine($"  Servidor: (no disponible)   Marcas del agente hoy: {mine.Count}");
            else
            {
                var serverWorked = Spanish.Duration(Timesheet.Build(day, server, _clock.Now).Worked);
                var missing = mine.Count(m => !server.Any(x => x.Type == m.Type && (x.At - m.At).Duration() < TimeSpan.FromMinutes(2)));
                sb.AppendLine(mine.Count == 0
                    ? $"  Servidor: {serverWorked}   (el agente no envió marcas este día: se muestran las del servidor)"
                    : missing == 0
                        ? $"  Servidor: {serverWorked}   ✓ las {mine.Count} marca(s) enviadas por el agente están en el servidor"
                        : $"  Servidor: {serverWorked}   ⚠️ {missing} de {mine.Count} marca(s) del agente no aparecen en el servidor (ver `ponctuel audit`)");
            }
        }
        return sb.ToString();
    }

    public List<DaySummary> WeekDays(DateOnly anyDay, List<Mark> marks, bool shadow = false)
    {
        var monday = Timesheet.Monday(anyDay);
        var days = new List<DaySummary>();
        for (var i = 0; i < 7; i++)
        {
            var d = monday.AddDays(i);
            var summary = Day(d, marks, shadow);
            if (i < 5 || summary.Intervals.Count > 0) days.Add(summary);
        }
        return days;
    }

    public string Week(DateOnly anyDay, List<Mark> marks, bool shadow = false)
    {
        var days = WeekDays(anyDay, marks, shadow);
        var monday = Timesheet.Monday(anyDay);
        var teams = Teams();
        var teamsTotal = TimeSpan.Zero;
        var teamsAny = false;
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"  Semana {Timesheet.IsoWeek(monday)}  ·  {monday.Day}–{monday.AddDays(4).Day} {Spanish.MonthShort(monday.AddDays(4).Month)} {monday.Year}{(shadow ? "   [modo sombra]" : "")}");
        sb.AppendLine();
        var total = TimeSpan.Zero;
        var worked = 0;
        foreach (var d in days)
        {
            total += d.Worked;
            if (d.Intervals.Count > 0) worked++;
            var range = d.Intervals.Count == 0 ? "   —           " : $"{d.FirstIn!.Value.ToLocalTime():HH:mm} → {(d.Provisional ? "ahora" : d.LastOut!.Value.ToLocalTime().ToString("HH:mm"))}";
            var mark = d.Incomplete ? "⚠️" : d.Intervals.Count == 0 ? "" : d.Provisional ? "…" : "✓";
            var tv = teams(d.Day);
            if (tv is { } v) { teamsTotal += v; teamsAny = true; }
            sb.AppendLine($"  {Spanish.Short(d.Day.DayOfWeek)} {d.Day.Day,2}   {range,-15} {Spanish.Duration(d.Worked),6}   {mark,-2}  Teams {(tv is { } x ? Spanish.Duration(x) : "—"),6}");
        }
        var target = TimeSpan.FromHours(_config.WeeklyTargetHours);
        sb.AppendLine($"  {"",24}──────");
        sb.AppendLine($"  {"Total",-24}{Spanish.Duration(total)}");
        sb.AppendLine($"  {$"Objetivo ({_config.WeeklyTargetHours / _config.DailyTargetHours:0} × {_config.DailyTargetHours:0}h)",-24}{Spanish.Duration(target),-12} {Sign(total - target)}");
        sb.AppendLine($"  {"Promedio diario",-24}{(worked == 0 ? "—" : Spanish.Duration(total / worked))}");
        sb.AppendLine($"  {"Días incompletos",-24}{days.Count(d => d.Incomplete)}");
        if (teamsAny)
            sb.AppendLine($"  {"Teams válido",-24}{Spanish.Duration(teamsTotal),-12} {(total > TimeSpan.Zero ? $"{teamsTotal.TotalMinutes / total.TotalMinutes:P0} de lo marcado" : "")}");
        return sb.ToString();
    }

    /// <summary>Local vs server reconciliation (plan §7.5).</summary>
    public AuditResult Audit(DateOnly day, List<Mark> local, List<Mark>? server)
    {
        var l = Timesheet.Build(day, local, _clock.Now);
        var result = new AuditResult { Day = day, Local = l };
        var pending = new EventQueue(_paths, new ForensicLog(_paths, "audit")).Pending()
            .Where(p => DateOnly.FromDateTime(p.At.LocalDateTime) == day).ToList();
        var gaps = new GapLog(_paths).On(day).Where(g => g.Resolution is null).ToList();
        if (server is null)
        {
            result.Notes.Add("No se pudo leer el servidor: solo se muestra el registro local.");
        }
        else
        {
            var s = Timesheet.Build(day, server, _clock.Now);
            result.Server = s;
            var dayLocal = local.Where(m => DateOnly.FromDateTime(m.At.LocalDateTime) == day).ToList();
            var dayServer = server.Where(m => DateOnly.FromDateTime(m.At.LocalDateTime) == day).ToList();
            result.OnlyLocal.AddRange(dayLocal.Where(m => !dayServer.Any(x => x.Type == m.Type && (x.At - m.At).Duration() < TimeSpan.FromMinutes(2))));
            result.OnlyServer.AddRange(dayServer.Where(m => !dayLocal.Any(x => x.Type == m.Type && (x.At - m.At).Duration() < TimeSpan.FromMinutes(2))));
            // The server having more than the agent is normal (portal/mobile marks). Less is lost time.
            result.Discrepancy = l.Worked - s.Worked >= TimeSpan.FromMinutes(2) || result.OnlyLocal.Count > 0;
        }
        foreach (var p in pending)
        {
            result.Discrepancy = true;
            result.Causes.Add($"evento {p.Type.Label()} de las {p.At.ToLocalTime():HH:mm} sigue en la cola y no se drenó");
            result.Fix = $"ponctuel fix {day:yyyy-MM-dd} --push-queue";
        }
        foreach (var g in gaps)
        {
            result.Discrepancy = true;
            result.Causes.Add($"apagado inesperado {g.From.ToLocalTime():HH:mm}–{g.To.ToLocalTime():HH:mm} con la entrada abierta");
            result.Fix ??= $"ponctuel fix {day:yyyy-MM-dd}";
        }
        if (result.OnlyServer.Count > 0)
            result.Notes.Add("Hay marcas en el servidor que no hizo el agente (portal o celular): es normal si marcaste a mano.");
        return result;
    }

    public string Render(AuditResult a)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine(a.Discrepancy ? "  ⚠️  DISCREPANCIA" : "  ✓  Sin discrepancias");
        sb.AppendLine($"  {Spanish.LongDate(a.Day)}");
        sb.AppendLine();
        sb.AppendLine($"  Local     {Range(a.Local)}     {Spanish.Duration(a.Local.Worked)}");
        if (a.Server is not null)
        {
            sb.AppendLine($"  Servidor  {Range(a.Server)}     {Spanish.Duration(a.Server.Worked)}");
            var diff = a.Local.Worked - a.Server.Worked;
            if (diff.Duration() >= TimeSpan.FromMinutes(2))
            {
                sb.AppendLine($"  {"",30}─────");
                sb.AppendLine($"  {(diff > TimeSpan.Zero ? "Faltante en servidor" : "Sobrante en servidor"),-30}{Spanish.Duration(diff.Duration())}");
            }
        }
        foreach (var m in a.OnlyLocal) sb.AppendLine($"  · solo local:    {m.Type.Label()} {m.At.ToLocalTime():HH:mm}");
        foreach (var m in a.OnlyServer) sb.AppendLine($"  · solo servidor: {m.Type.Label()} {m.At.ToLocalTime():HH:mm}");
        if (a.Causes.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("  Causa probable: " + string.Join("\n                  ", a.Causes));
        }
        foreach (var n in a.Notes) sb.AppendLine($"  {n}");
        if (a.Fix is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"  Reparar con:  {a.Fix}");
        }
        return sb.ToString();
    }

    static string Range(DaySummary s) => s.Intervals.Count == 0
        ? "   —          "
        : $"{s.FirstIn!.Value.ToLocalTime():HH:mm} → {(s.Provisional ? "ahora" : s.LastOut!.Value.ToLocalTime().ToString("HH:mm"))}";

    static string Sign(TimeSpan t) => (t >= TimeSpan.Zero ? "+" : "") + Spanish.Duration(t);

    public string Export(DateOnly anyDay, List<Mark> marks, string format)
    {
        var days = WeekDays(anyDay, marks);
        var monday = Timesheet.Monday(anyDay);
        var teams = Teams();
        Directory.CreateDirectory(_paths.Exports);
        var path = Path.Combine(_paths.Exports, $"ponctuel-semana-{monday:yyyy}-W{Timesheet.IsoWeek(monday):00}.{format}");
        var rows = days.Select(d => (
            Date: d.Day.ToString("yyyy-MM-dd"),
            Day: Spanish.DayName(d.Day.DayOfWeek),
            In: d.FirstIn?.ToLocalTime().ToString("HH:mm") ?? "",
            Out: d.Intervals.Count == 0 ? "" : d.Provisional ? "abierto" : d.LastOut!.Value.ToLocalTime().ToString("HH:mm"),
            Worked: d.Worked.TotalHours.ToString("0.00", CultureInfo.InvariantCulture),
            Teams: teams(d.Day) is { } tv ? tv.TotalHours.ToString("0.00", CultureInfo.InvariantCulture) : "",
            Pauses: Spanish.Duration(d.Pauses),
            Intervals: string.Join(" ", d.Intervals.Select(i => $"{i.Start.ToLocalTime():HH:mm}-{(i.Provisional ? "…" : i.End.ToLocalTime().ToString("HH:mm"))}")),
            Notes: string.Join(" | ", d.Warnings))).ToList();
        var total = days.Aggregate(TimeSpan.Zero, (t, d) => t + d.Worked);
        var teamsTotal = days.Aggregate(TimeSpan.Zero, (t, d) => t + (teams(d.Day) ?? TimeSpan.Zero));
        string content = format switch
        {
            "csv" => "fecha,dia,entrada,salida,horas,teams_valido,pausas,intervalos,notas\n" + string.Join("\n",
                rows.Select(r => string.Join(",", new[] { r.Date, r.Day, r.In, r.Out, r.Worked, r.Teams, r.Pauses, r.Intervals, r.Notes }.Select(Csv)))) + "\n",
            "md" => $"# Semana {Timesheet.IsoWeek(monday)} ({monday:yyyy-MM-dd})\n\n| Fecha | Día | Entrada | Salida | Horas | Teams válido | Pausas | Intervalos | Notas |\n|---|---|---|---|---|---|---|---|---|\n"
                    + string.Join("\n", rows.Select(r => $"| {r.Date} | {r.Day} | {r.In} | {r.Out} | {r.Worked} | {r.Teams} | {r.Pauses} | {r.Intervals} | {r.Notes} |"))
                    + $"\n\n**Total:** {Spanish.Duration(total)} · **Teams válido:** {Spanish.Duration(teamsTotal)} · **Objetivo:** {_config.WeeklyTargetHours:0}h\n",
            "html" => Html(monday, rows.Select(r => new[] { r.Date, r.Day, r.In, r.Out, r.Worked, r.Teams, r.Pauses, r.Intervals, r.Notes }).ToList(), total, teamsTotal),
            _ => throw new ArgumentException("formato: csv | md | html"),
        };
        File.WriteAllText(path, content, new UTF8Encoding(true));
        return path;
    }

    string Html(DateOnly monday, List<string[]> rows, TimeSpan total, TimeSpan teamsTotal)
    {
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html lang=\"es\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">");
        sb.Append($"<title>Semana {Timesheet.IsoWeek(monday)}</title><style>body{{font-family:system-ui,sans-serif;margin:24px;color:#1b1b1b;background:#fff}}table{{border-collapse:collapse;width:100%}}th,td{{border-bottom:1px solid #ddd;padding:6px 10px;text-align:left}}th{{background:#f4f4f4}}</style></head><body>");
        sb.Append($"<h1>Semana {Timesheet.IsoWeek(monday)} · {monday:yyyy-MM-dd}</h1><table><tr><th>Fecha</th><th>Día</th><th>Entrada</th><th>Salida</th><th>Horas</th><th>Teams válido</th><th>Pausas</th><th>Intervalos</th><th>Notas</th></tr>");
        foreach (var r in rows) sb.Append("<tr>" + string.Concat(r.Select(c => $"<td>{WebUtility.HtmlEncode(c)}</td>")) + "</tr>");
        sb.Append($"</table><p><strong>Total:</strong> {Spanish.Duration(total)} · <strong>Teams válido:</strong> {Spanish.Duration(teamsTotal)} · <strong>Objetivo:</strong> {_config.WeeklyTargetHours:0}h</p></body></html>");
        return sb.ToString();
    }

    static string Csv(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}

public sealed class AuditResult
{
    public DateOnly Day { get; init; }
    public required DaySummary Local { get; init; }
    public DaySummary? Server { get; set; }
    public bool Discrepancy { get; set; }
    public List<Mark> OnlyLocal { get; } = [];
    public List<Mark> OnlyServer { get; } = [];
    public List<string> Causes { get; } = [];
    public List<string> Notes { get; } = [];
    public string? Fix { get; set; }
}
