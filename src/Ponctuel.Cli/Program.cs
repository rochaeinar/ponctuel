using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ponctuel.Core;

Console.OutputEncoding = Encoding.UTF8;
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

try
{
    return await new Cli(args).RunAsync(cts.Token);
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("cancelado");
    return 130;
}

sealed class Cli
{
    readonly string[] _args;
    readonly PonctuelServices _s;

    public Cli(string[] args)
    {
        _args = args;
        _s = new PonctuelServices("cli");
    }

    string? Arg(int i) => _args.Length > i ? _args[i] : null;
    bool Flag(string name) => _args.Contains(name);
    string? Option(string name)
    {
        var i = Array.IndexOf(_args, name);
        return i >= 0 && i + 1 < _args.Length ? _args[i + 1] : null;
    }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var command = Arg(0) ?? "help";
        return command switch
        {
            "in" => await MarkAsync(EventType.CheckIn, ct),
            "out" => await MarkAsync(EventType.CheckOut, ct),
            "status" => await StatusAsync(ct),
            "today" => await TodayAsync(ct),
            "week" => await WeekAsync(ct),
            "teams" => Teams(),
            "pause" => Pause(),
            "resume" => Resume(),
            "log" => Log(),
            "audit" => await AuditAsync(ct),
            "fix" => await FixAsync(ct),
            "export" => await ExportAsync(ct),
            "sync" => await SyncAsync(ct),
            "doctor" => await DoctorAsync(ct),
            "login" => Login(),
            "auth" => await AuthAsync(ct),
            "mode" => Mode(),
            "dev" => await DevAsync(ct),
            "help" or "--help" or "-h" => Help(),
            _ => Unknown(command),
        };
    }

    // ---------------- marking ----------------

    async Task<int> MarkAsync(EventType type, CancellationToken ct)
    {
        if (Option("--at") is not null) return Fail("--at ya no existe: Ponctuel solo deja registrar con otra hora a los administradores");
        var at = _s.Clock.Now;

        if (!_s.Calendar.IsWithinWindow(at) && !Flag("--yes"))
        {
            var day = DateOnly.FromDateTime(at.LocalDateTime);
            var why = _s.Calendar.IsWorkDay(day) ? $"son las {at.LocalDateTime:HH:mm}, fuera del horario {_s.Config.WorkStart}–{_s.Config.WorkEnd}"
                                                  : $"hoy es {_s.Calendar.DescribeNonWorkDay(day)}";
            if (!Confirm($"{Capitalize(why)}. ¿Registrar {type.Label()} igual? [s/N] ")) return Fail("no se registró nada");
        }

        var result = await _s.Sender.SubmitAsync(type, at, "cli", "manual (CLI)", ct);
        AgentPipe.TrySend("ponctuel://refresh");
        switch (result.Outcome)
        {
            case SubmitOutcome.Sent:
                Console.WriteLine($"✅ {result.Message}");
                return 0;
            case SubmitOutcome.AlreadyInState:
                Console.WriteLine($"ℹ️  {result.Message}");
                return 0;
            case SubmitOutcome.Queued:
                Console.WriteLine($"⏳ No se pudo enviar ahora ({result.Message}). Quedó en la cola con la hora {at.LocalDateTime:HH:mm} y se enviará solo.");
                return 2;
            default:
                Console.WriteLine($"⚠️  {result.Message}");
                return 1;
        }
    }

    async Task<int> SyncAsync(CancellationToken ct)
    {
        var pending = _s.Queue.Pending();
        if (pending.Count == 0)
        {
            Console.WriteLine("Cola vacía: nada que enviar.");
            return 0;
        }
        Console.WriteLine($"Enviando {pending.Count} evento(s) pendiente(s)…");
        var r = await _s.Sender.DrainAsync(ct);
        Console.WriteLine($"Enviados {r.Sent}, omitidos {r.Skipped}, pendientes {r.Remaining}{(r.StopReason is null ? "" : $" ({r.StopReason})")}");
        return r.Remaining == 0 ? 0 : 2;
    }

    // ---------------- status / doctor ----------------

    async Task<int> StatusAsync(CancellationToken ct)
    {
        var state = _s.State.Load();
        var auth = AuthState.Load(_s.Paths);
        var hb = Heartbeat.Load(_s.Paths);
        var pause = PauseState.Load(_s.Paths);
        var now = _s.Clock.Now;

        Console.WriteLine();
        Console.WriteLine($"  Modo        {(_s.Config.DryRun ? "SOMBRA (no envía nada)" : "REAL")}");
        try
        {
            var userId = await _s.Sender.EnsureUserIdAsync(ct);
            var last = await _s.Api.GetLastEventAsync(userId, ct);
            Console.WriteLine($"  Servidor    {(last is null ? "sin eventos" : $"{last.Type.Label()} {Spanish.Short(last.At.LocalDateTime.DayOfWeek)} {last.At.ToLocalTime():dd/MM HH:mm} ({last.SourceApp})")}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  Servidor    no disponible: {ex.Message}");
        }
        Console.WriteLine($"  Usuario     {state.UserName ?? "?"} {state.UserEmail}");
        Console.WriteLine($"  Sesión      {Describe(auth, now)}");
        var tokens = _s.Tokens.Load();
        Console.WriteLine($"  Token       {(tokens is null ? "no hay" : $"refresh {tokens.Tail}, access hasta {tokens.ExpiresAt.ToLocalTime():HH:mm:ss}")}");
        Console.WriteLine($"  Agente      {(hb is null ? "nunca corrió" : $"{(AgentPipe.AgentRunning() ? "corriendo" : "NO corre")}, último latido hace {Spanish.Duration(now - hb.At)}{(hb.CheckedIn ? ", cree que estás dentro" : "")}")}");
        Console.WriteLine($"  Pausa       {(pause.Active(now) ? $"hasta {pause.Until!.Value.ToLocalTime():HH:mm}" : "no")}");
        var pending = _s.Queue.Pending();
        Console.WriteLine($"  Cola        {pending.Count} pendiente(s){string.Concat(pending.Select(p => $"\n                · {p.Type.Label()} {p.At.ToLocalTime():dd/MM HH:mm} ({p.Reason})"))}");
        Console.WriteLine($"  Ventana     {(_s.Calendar.IsWithinWindow(now) ? "dentro" : "fuera")} ({string.Join(",", _s.Config.WorkDays.Select(d => Spanish.Short(d)))} {_s.Config.WorkStart}–{_s.Config.WorkEnd})");
        var gaps = new GapLog(_s.Paths).Open();
        foreach (var g in gaps) Console.WriteLine($"  ⚠️  Hueco    {g.From.ToLocalTime():dd/MM HH:mm}–{g.To.ToLocalTime():HH:mm} sin resolver → ponctuel fix {g.From.LocalDateTime:yyyy-MM-dd}");
        return 0;
    }

    static string Describe(AuthState a, DateTimeOffset now) =>
        a.BreakerOpen(now) ? $"PAUSA ANTI-BLOQUEO hasta {a.BreakerUntil!.Value.ToLocalTime():HH:mm} ({a.BreakerReason})"
        : a.Status switch
        {
            AuthStatus.Ok => "OK",
            AuthStatus.Recovering => $"recuperando en silencio (intento {a.SilentAttempts}), motivo: {a.Reason}",
            _ => $"HACE FALTA INICIAR SESIÓN desde {a.Since?.ToLocalTime():dd/MM HH:mm} ({a.Reason}) → ponctuel login",
        };

    async Task<int> DoctorAsync(CancellationToken ct)
    {
        var ok = true;
        void Check(bool pass, string label, string detail)
        {
            ok &= pass;
            Console.WriteLine($"  {(pass ? "✓" : "✗")} {label,-22} {detail}");
        }
        void Info(string label, string detail) => Console.WriteLine($"  · {label,-22} {detail}");
        var now = _s.Clock.Now;
        Console.WriteLine();
        Info("Datos", _s.Paths.Root);
        Info("Modo", _s.Config.DryRun ? "SOMBRA (DryRun=true)" : "REAL");
        Info("API", _s.Config.ApiBaseUrl);

        var tokens = _s.Tokens.Load();
        Check(tokens is not null, "Token", tokens is null ? "no hay sesión → ponctuel login" : $"refresh {tokens.Tail}, obtenido {tokens.ObtainedAt.ToLocalTime():dd/MM HH:mm}");
        try
        {
            var me = await _s.Api.GetMeAsync(ct);
            Check(true, "API (users/me)", $"{me.Name} <{me.Email}> id={me.Id}");
        }
        catch (Exception ex) { Check(false, "API (users/me)", ex.Message); }

        var auth = AuthState.Load(_s.Paths);
        Check(auth.Status == AuthStatus.Ok && !auth.BreakerOpen(now), "Sesión", Describe(auth, now));

        var hb = Heartbeat.Load(_s.Paths);
        var running = AgentPipe.AgentRunning();
        Check(running && hb is not null && now - hb.At < TimeSpan.FromMinutes(_s.Config.HeartbeatStaleMinutes), "Agente",
            hb is null ? "nunca corrió" : $"{(running ? "corriendo" : "NO corre")}, latido hace {Spanish.Duration(now - hb.At)}");

        var task = Run("schtasks", "/Query /TN \"\\Ponctuel\\Watchdog\" /FO LIST");
        Check(task.Contains("Watchdog"), "Watchdog (Task Sch.)", task.Contains("Watchdog") ? "tarea registrada" : "no registrada → scripts\\install.ps1");
        var logon = Run("schtasks", "/Query /TN \"\\Ponctuel\\Agent\" /FO LIST");
        Check(logon.Contains("Agent"), "Arranque al logon", logon.Contains("Agent") ? "tarea registrada" : "no registrada → scripts\\install.ps1");
        var wd = WatchdogState.Load(_s.Paths);
        if (wd.Failures > 0) Check(false, "Watchdog fallos", $"{wd.Failures} intentos fallidos: {wd.LastError}");

        Check(Registration.AumidRegistered(), "Toasts (AUMID)", Registration.AumidRegistered() ? Notifier.Aumid : "no registrado");
        var scheme = Registration.RegisteredAgent();
        Check(scheme is not null && File.Exists(scheme), "URI ponctuel://", scheme ?? "no registrado");

        var pending = _s.Queue.Pending();
        Check(pending.Count == 0, "Cola", $"{pending.Count} pendiente(s)");
        var gaps = new GapLog(_s.Paths).Open();
        Check(gaps.Count == 0, "Huecos", gaps.Count == 0 ? "ninguno" : $"{gaps.Count} sin resolver");

        Console.WriteLine();
        Console.WriteLine("  Testigos (muestra ahora):");
        var idle = Native.IdleTime();
        Info("Input", $"inactivo hace {Spanish.Duration(idle)} ({idle.TotalSeconds:0}s)");
        var panel = WitnessPanel.CreateDefault(_s.Config, _s.Log, _s.Clock);
        var (votes, status) = panel.Sample(new WitnessContext(now, idle), TimeSpan.FromSeconds(10));
        foreach (var (name, st) in status) Info(name, st);
        if (panel.Witnesses.OfType<TeamsWitness>().FirstOrDefault() is { } teams)
            Info("teams log", teams.CurrentFile ?? $"no encontrado en {teams.LogDirectory}");
        Info("votos", votes.Count == 0 ? "ninguno" : string.Join("; ", votes.Select(v => $"{v.Witness}/{v.Strength}/techo {v.CapMinutes}m")));
        return ok ? 0 : 1;
    }

    static string Run(string file, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return output;
        }
        catch { return ""; }
    }

    // ---------------- reports ----------------

    DateOnly DayArg(int index)
    {
        string? raw = null;
        string[] withValue = ["--at", "--format", "--week", "--tail", "--grep", "--in", "--out"];
        for (var i = index; i < _args.Length; i++)
        {
            if (withValue.Contains(_args[i])) { i++; continue; }
            if (_args[i].StartsWith("--")) continue;
            raw = _args[i];
            break;
        }
        if (raw is null) return DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime);
        if (raw == "ayer") return DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime).AddDays(-1);
        return DateOnly.ParseExact(raw, "yyyy-MM-dd");
    }

    async Task<int> TodayAsync(CancellationToken ct)
    {
        var day = DayArg(1);
        var shadow = Flag("--shadow");
        var local = _s.Reports.LocalMarks(shadow);
        var server = shadow ? null : await _s.ServerMarksAsync(day, ct);
        Console.WriteLine(_s.Reports.Today(day, local, server, shadow));
        return 0;
    }

    async Task<int> WeekAsync(CancellationToken ct)
    {
        var day = DayArg(1);
        var shadow = Flag("--shadow");
        var marks = shadow ? _s.Reports.LocalMarks(true) : await _s.ServerMarksAsync(day, ct) ?? _s.Reports.LocalMarks();
        UseFreshTeams();
        Console.WriteLine(_s.Reports.Week(day, marks, shadow));
        return 0;
    }

    async Task<int> AuditAsync(CancellationToken ct)
    {
        var day = DayArg(1);
        var audit = _s.Reports.Audit(day, _s.Reports.LocalMarks(), await _s.ServerMarksAsync(day, ct));
        Console.WriteLine(_s.Reports.Render(audit));
        return audit.Discrepancy ? 1 : 0;
    }

    async Task<int> ExportAsync(CancellationToken ct)
    {
        var format = Option("--format") ?? "csv";
        DateOnly day;
        if (Option("--week") is { } w && int.TryParse(w, out var week))
            day = DateOnly.FromDateTime(ISOWeek.ToDateTime(_s.Clock.Now.Year, week, DayOfWeek.Monday));
        else day = DayArg(1);
        var marks = await _s.ServerMarksAsync(day, ct) ?? _s.Reports.LocalMarks();
        UseFreshTeams();
        var path = _s.Reports.Export(day, marks, format);
        Console.WriteLine($"Exportado: {path}");
        return 0;
    }

    async Task<int> FixAsync(CancellationToken ct)
    {
        if (Arg(1) is null) return Fail("uso: ponctuel fix <yyyy-MM-dd> [--push-queue]");
        var day = DayArg(1);
        var did = false;

        if (Flag("--push-queue"))
        {
            did = true;
            var r = await _s.Sender.DrainAsync(ct);
            Console.WriteLine($"Cola: enviados {r.Sent}, omitidos {r.Skipped}, pendientes {r.Remaining}{(r.StopReason is null ? "" : $" ({r.StopReason})")}");
        }
        if (Option("--in") is not null || Option("--out") is not null)
            return Fail("--in/--out ya no existen: una marca con otra hora solo la puede cargar un administrador de Ponctuel");

        var gapLog = new GapLog(_s.Paths);
        foreach (var gap in gapLog.On(day).Where(g => g.Resolution is null))
        {
            did = true;
            Console.WriteLine();
            Console.WriteLine($"⚠️  Apagado inesperado entre {gap.From.ToLocalTime():HH:mm} y {gap.To.ToLocalTime():HH:mm} con la entrada abierta.");
            Console.WriteLine($"   Si no trabajaste en ese rato, pide a un administrador de Ponctuel la salida de las {gap.From.ToLocalTime():HH:mm}.");
            Console.WriteLine("   [1] Ya lo pedí / lo corregí   [2] Dejarlo como está (seguí trabajando durante el corte)");
            Console.Write("   Opción [1/2, Enter = no decidir ahora]: ");
            var choice = Console.ReadLine()?.Trim();
            if (choice == "1") gapLog.Append(gap with { Resolution = $"corrección pedida (salida {gap.From.ToLocalTime():HH:mm})" });
            else if (choice == "2") gapLog.Append(gap with { Resolution = "se dejó como está" });
        }
        if (!did) Console.WriteLine("Nada que corregir. Opción: --push-queue");
        Console.WriteLine(_s.Reports.Render(_s.Reports.Audit(day, _s.Reports.LocalMarks(), await _s.ServerMarksAsync(day, ct))));
        return 0;
    }

    int Log()
    {
        var day = Flag("--today") || Arg(1) is null or "--tail" or "--grep" ? DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime) : DayArg(1);
        var file = _s.Log.FileFor(day);
        if (!File.Exists(file)) return Fail($"no hay log para {day:yyyy-MM-dd}");
        IEnumerable<string> lines = ReadShared(file);
        if (Option("--grep") is { } pattern) lines = lines.Where(l => l.Contains(pattern, StringComparison.OrdinalIgnoreCase));
        if (Flag("--tail")) lines = lines.TakeLast(int.TryParse(Option("--tail"), out var n) ? n : 30);
        foreach (var l in lines) Console.WriteLine(l);
        return 0;
    }

    static string[] ReadShared(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(fs).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    // ---------------- pause / mode ----------------

    /// <summary>The agent's Teams history (it outlives Teams' log rotation) plus whatever the logs add now. Never written back.</summary>
    TeamsPresenceLog FreshTeams()
    {
        var scratch = Path.Combine(Path.GetTempPath(), $"ponctuel-teams-{Environment.ProcessId}.json");
        try
        {
            if (File.Exists(_s.Paths.TeamsPresence)) File.Copy(_s.Paths.TeamsPresence, scratch, overwrite: true);
            var log = new TeamsPresenceLog(scratch, () => _s.Config.Witnesses.TeamsLogDirectory ?? TeamsWitness.DefaultLogDirectory,
                () => _s.Config.Witnesses.TeamsCloudContext);
            log.Poll(_s.Clock.Now);
            return log;
        }
        finally
        {
            foreach (var f in new[] { scratch, scratch + ".bak", scratch + ".tmp" }) try { File.Delete(f); } catch { }
        }
    }

    void UseFreshTeams()
    {
        var log = FreshTeams();
        _s.Reports.TeamsValid = day => log.Day(day, _s.Clock.Now, _s.Config.Witnesses.TeamsCompanyAccount, _s.Config.Witnesses.TeamsCountMeetings) is { Spans.Count: > 0 } t ? t.Valid : null;
    }

    /// <summary>Teams presence of a day, read straight from the Teams logs.</summary>
    int Teams()
    {
        var now = _s.Clock.Now;
        var day = Arg(1) is { } a && DateOnly.TryParse(a, out var d) ? d : DateOnly.FromDateTime(now.LocalDateTime);
        {
            var log = FreshTeams();
            var account = Option("--account") is { } o && int.TryParse(o, out var n) ? n : _s.Config.Witnesses.TeamsCompanyAccount;
            var count = Flag("--con-reuniones") || _s.Config.Witnesses.TeamsCountMeetings;
            var t = log.Day(day, now, account, count);
            Console.WriteLine($"Teams {day:dd/MM/yyyy} ({(account == 0 ? "todas las cuentas" : $"cuenta {account}")})");
            foreach (var s in t.Spans)
                Console.WriteLine($"  {s.Start.ToLocalTime():HH:mm}–{s.End.ToLocalTime():HH:mm}  {Spanish.Duration(s.End - s.Start),8}  {TeamsPresenceLog.Label(s.Category)}");
            Console.WriteLine();
            foreach (var c in new[] { TeamsCategory.Available, TeamsCategory.Busy, TeamsCategory.Away, TeamsCategory.Offline })
                Console.WriteLine($"  {TeamsPresenceLog.Label(c),-20} {Spanish.Duration(t.Of(c))}{(t.IsValid(c) ? "" : c == TeamsCategory.Busy ? "  (reuniones: no suman)" : "  (no válido)")}");
            Console.WriteLine($"  {(count ? "Válido (verde + rojo)" : "Válido (solo verde)"),-20} {Spanish.Duration(t.Valid)}");
            var accounts = log.CurrentAccounts(now);
            if (accounts.Count > 1) Console.WriteLine($"\n  Cuentas ahora: {string.Join(" · ", accounts.Select(x => $"{x.Slot}: {x.Availability}"))}  (--account N para ver una sola)");
            return 0;
        }
    }

    int Pause()
    {
        if (!int.TryParse(Arg(1), out var minutes) || minutes <= 0) return Fail("uso: ponctuel pause <minutos> [motivo]");
        var until = _s.Clock.Now.AddMinutes(minutes);
        new PauseState { Until = until, Reason = string.Join(' ', _args.Skip(2)) }.Save(_s.Paths);
        _s.Log.Write("PAUSE", $"{minutes} min, hasta {until:HH:mm}");
        AgentPipe.TrySend("ponctuel://refresh");
        Console.WriteLine($"⏸️  Automatización pausada hasta las {until.LocalDateTime:HH:mm}. No marca ni entrada ni salida.");
        return 0;
    }

    int Resume()
    {
        new PauseState().Save(_s.Paths);
        _s.Log.Write("RESUME", "pausa cancelada");
        AgentPipe.TrySend("ponctuel://refresh");
        Console.WriteLine("▶️  Automatización reanudada.");
        return 0;
    }

    int Mode()
    {
        var target = Arg(1);
        if (target is null)
        {
            Console.WriteLine(_s.Config.DryRun ? "SOMBRA: el agente decide y notifica, pero no envía nada." : "REAL: el agente marca de verdad.");
            return 0;
        }
        if (target == "shadow")
        {
            _s.Config.DryRun = true;
        }
        else if (target == "real")
        {
            Console.WriteLine("Esto activa el marcado automático REAL (plan §11.1, fase 9). Recomendado solo tras una semana limpia en modo sombra.");
            Console.Write("Escribí ACTIVAR para confirmar: ");
            if (Console.ReadLine()?.Trim() != "ACTIVAR") return Fail("no se cambió el modo");
            _s.Config.DryRun = false;
        }
        else return Fail("uso: ponctuel mode [shadow|real]");
        _s.Config.Save(_s.Paths);
        _s.Log.Write("MODE", _s.Config.DryRun ? "sombra" : "REAL");
        AgentPipe.TrySend("ponctuel://reload");
        Console.WriteLine($"Modo: {(_s.Config.DryRun ? "SOMBRA" : "REAL")}. El agente lo toma en el próximo ciclo.");
        return 0;
    }

    // ---------------- auth ----------------

    int Login()
    {
        if (AgentPipe.TrySend("ponctuel://login"))
        {
            Console.WriteLine("Se abrió la ventana de inicio de sesión.");
            return 0;
        }
        var agent = AgentExe();
        if (agent is null) return Fail("no encuentro ponctuel-agent.exe (¿instalado?)");
        Process.Start(new ProcessStartInfo(agent, "ponctuel://login") { UseShellExecute = false });
        Console.WriteLine("El agente no estaba corriendo: se inició y abre la ventana de inicio de sesión.");
        return 0;
    }

    static string? AgentExe()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "ponctuel-agent.exe"),
            Registration.RegisteredAgent() ?? "",
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    async Task<int> AuthAsync(CancellationToken ct)
    {
        var now = _s.Clock.Now;
        switch (Arg(1))
        {
            case "status" or null:
            {
                var a = AuthState.Load(_s.Paths);
                var t = _s.Tokens.Load();
                Console.WriteLine($"  Estado      {Describe(a, now)}");
                Console.WriteLine($"  Escalera    {(t is null ? "sin token → L4 (login interactivo)" : a.Status == AuthStatus.Ok ? "L0/L1 (operación normal)" : a.Status == AuthStatus.Recovering ? "L3 (re-login silencioso)" : "L4 (esperando login interactivo)")}");
                if (t is not null)
                {
                    Console.WriteLine($"  Refresh     {t.Tail} obtenido {t.ObtainedAt.ToLocalTime():dd/MM HH:mm}");
                    Console.WriteLine($"  Access      vence {t.ExpiresAt.ToLocalTime():HH:mm:ss}, se renueva al {_s.Config.RefreshAtLifetimePct}% ({(t.NeedsRefresh(now, _s.Config.RefreshAtLifetimePct) ? "ya" : (t.IssuedAt + (t.ExpiresAt - t.IssuedAt) * (_s.Config.RefreshAtLifetimePct / 100.0)).ToLocalTime().ToString("HH:mm:ss"))})");
                }
                if (a.LastReminder is { } r) Console.WriteLine($"  Recordatorio último {r.ToLocalTime():HH:mm}, cada {_s.Config.LoginReminderMinutes} min");
                return 0;
            }
            case "test":
                try
                {
                    await _s.Auth.GetAccessTokenAsync(ct, forceRefresh: true);
                    var me = await _s.Api.GetMeAsync(ct);
                    Console.WriteLine($"✓ Refresh OK y API OK ({me.Name}). La escalera no necesita bajar de L1.");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"✗ {ex.GetType().Name}: {ex.Message}");
                    Console.WriteLine(ex is LoginRequiredException ? "  → el agente intentará L3 (silencioso) y luego te pedirá iniciar sesión (L4)." : "");
                    return 1;
                }
            case "logout":
                if (!Confirm("Esto borra token.dat y el perfil del navegador embebido (cookies). ¿Seguro? [s/N] ")) return 1;
                _s.Tokens.Delete();
                if (Directory.Exists(_s.Paths.WebView))
                    try { Directory.Delete(_s.Paths.WebView, true); } catch (Exception ex) { Console.WriteLine($"  (perfil WebView en uso: {ex.Message})"); }
                var st = AuthState.Load(_s.Paths);
                st.Status = AuthStatus.LoginRequired;
                st.Since = now;
                st.Reason = "logout manual";
                st.Save(_s.Paths);
                AgentPipe.TrySend("ponctuel://reload");
                Console.WriteLine("Sesión borrada.");
                return 0;
            case "reset":
            {
                var a = AuthState.Load(_s.Paths);
                a.BreakerUntil = null;
                a.BreakerReason = null;
                a.SilentAttempts = 0;
                a.NextSilentAttempt = null;
                a.Save(_s.Paths);
                _s.Log.Write("BREAKER_RESET", "manual");
                AgentPipe.TrySend("ponctuel://reload");
                Console.WriteLine("Circuit breaker cerrado.");
                return 0;
            }
            default:
                return Fail("uso: ponctuel auth status|test|logout|reset");
        }
    }

    // ---------------- dev (fake server) ----------------

    async Task<int> DevAsync(CancellationToken ct)
    {
        if (Arg(1) == "use-fake")
        {
            var url = (Arg(2) ?? "http://localhost:5179").TrimEnd('/') + "/";
            _s.Config.ApiBaseUrl = url;
            _s.Config.PortalUrl = url;
            _s.Config.Authority = url + "realms/fake";
            _s.Config.Save(_s.Paths);
            var response = await _s.Http.PostAsync(url + "_token", null, ct);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            _s.Tokens.Save(TokenSet.FromTokenResponse(doc.RootElement, null, _s.Clock.Now));
            _s.Auth.MarkLoggedIn("dev use-fake");
            Console.WriteLine($"Config apuntando a {url} y sesión de prueba guardada en {_s.Paths.Root}.");
            Console.WriteLine("Recordá: usá PONCTUEL_HOME separado para no tocar tus datos reales.");
            return 0;
        }
        if (Arg(1) == "raw" && Arg(2) is { } path)
        {
            // Read-only diagnostics: GET only, prints the raw JSON of an API path ({userId} is replaced).
            var userId = await _s.Sender.EnsureUserIdAsync(ct);
            var token = await _s.Auth.GetAccessTokenAsync(ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(_s.Config.ApiBaseUrl), path.Replace("{userId}", userId)));
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var response = await _s.Http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            Console.WriteLine($"HTTP {(int)response.StatusCode}");
            try { Console.WriteLine(JsonSerializer.Serialize(JsonDocument.Parse(body).RootElement, new JsonSerializerOptions { WriteIndented = true })); }
            catch { Console.WriteLine(body); }
            return 0;
        }
        return Fail("uso: ponctuel dev use-fake [url] | ponctuel dev raw <ruta GET>");
    }

    // ---------------- helpers ----------------

    bool Confirm(string question)
    {
        if (Flag("--yes")) return true;
        if (Console.IsInputRedirected) return false;
        Console.Write(question);
        return Console.ReadLine()?.Trim().ToLowerInvariant() is "s" or "si" or "sí" or "y" or "yes";
    }

    static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..];

    static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }

    static int Unknown(string command)
    {
        Console.Error.WriteLine($"comando desconocido: {command}");
        Help();
        return 1;
    }

    static int Help()
    {
        Console.WriteLine("""
            ponctuel in [--yes]                marcar entrada ahora
            ponctuel out [--yes]               marcar salida ahora
            ponctuel status                    servidor + agente + sesión + cola
            ponctuel today [fecha] [--shadow]  resumen del día
            ponctuel week [fecha] [--shadow]   resumen semanal
            ponctuel teams [fecha] [--account N] [--con-reuniones]  horas por estado de Teams (válido = verde; rojo aparte)
            ponctuel pause <min> [motivo]      no automatizar por N minutos
            ponctuel resume
            ponctuel log [fecha] [--tail N] [--grep texto]
            ponctuel audit [fecha]             reconciliación local vs servidor
            ponctuel fix <fecha> [--push-queue]
            ponctuel export [--week N | fecha] [--format csv|md|html]
            ponctuel sync                      forzar el envío de la cola
            ponctuel doctor                    diagnóstico completo
            ponctuel login                     abrir la ventana de inicio de sesión
            ponctuel auth status|test|logout|reset
            ponctuel mode [shadow|real]        modo sombra o marcado real

            fecha: yyyy-MM-dd o "ayer". Datos en %LOCALAPPDATA%\Ponctuel (o PONCTUEL_HOME).
            """);
        return 0;
    }
}
