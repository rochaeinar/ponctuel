using System.Diagnostics;
using Microsoft.Win32;
using Ponctuel.Core;

namespace Ponctuel.Agent;

/// <summary>
/// ponctuel-agent: resident in the interactive session (plan §3.2). Witnesses, state machine, marking, notifications,
/// tray, login window. Every iteration is wrapped so no exception can kill the loop (plan §9 item 2).
/// </summary>
sealed partial class AgentContext : ApplicationContext
{
    PonctuelServices _s;
    DecisionEngine _engine;
    WitnessPanel _panel;
    readonly TeamsPresenceLog _teams;
    readonly Notifier _notifier;
    readonly NotifyIcon _tray;
    readonly PipeServer _pipe;
    readonly PowerWindow _power;
    readonly SynchronizationContext _ui;
    readonly object _engineGate = new();
    readonly CancellationTokenSource _stop = new();
    readonly string? _initialUri;

    List<Vote> _votes = [];
    Dictionary<string, string> _witnessStatus = [];
    DateTimeOffset _lastWitnessSample = DateTimeOffset.MinValue;
    DateTimeOffset _lastWitnessLog = DateTimeOffset.MinValue;
    DateTimeOffset _lastHeartbeat = DateTimeOffset.MinValue;
    DateTimeOffset _lastReconcile = DateTimeOffset.MinValue;
    DateTimeOffset _nextDrain = DateTimeOffset.MinValue;
    List<Mark>? _serverWeek;
    DateTimeOffset _serverWeekAt = DateTimeOffset.MinValue;
    int _drainFailures;
    bool _loginOpen;
    bool _pokeRequested;
    bool _closing;

    static readonly int[] DrainBackoffSeconds = [5, 15, 60, 300, 900];

    public AgentContext(string? initialUri)
    {
        _initialUri = initialUri;
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _s = new PonctuelServices("agent");
        _engine = new DecisionEngine(_s.Config, _s.Calendar);
        _panel = WitnessPanel.CreateDefault(_s.Config, _s.Log, _s.Clock);
        _teams = new TeamsPresenceLog(_s.Paths.TeamsPresence,
            () => _s.Config.Witnesses.TeamsLogDirectory ?? TeamsWitness.DefaultLogDirectory,
            () => _s.Config.Witnesses.TeamsCloudContext);
        _notifier = new Notifier(_s.Log);
        _tray = new NotifyIcon { Visible = true, Text = "Ponctuel", Icon = Icons.For(Icons.Out, _s.Config.DryRun) };
        _notifier.Fallback += (title, body) => _ui.Post(_ => _tray.ShowBalloonTip(10_000, title, body, ToolTipIcon.Info), null);
        _tray.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (AuthState.Load(_s.Paths).Status == AuthStatus.LoginRequired) _ = OpenLoginAsync(silent: false);
            else ShowToday();
        };
        _tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowToday(); };
        BuildMenu();
        _pipe = new PipeServer(msg => _ui.Post(_ => _ = HandleUriAsync(msg), null));
        _power = new PowerWindow(OnShutdown, OnSessionEnded);
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _s.Sender.Confirmed += OnConfirmed;
        _s.Sender.Dropped += (p, why) => _notifier.Show("dropped-" + p.Id, $"⚠️ Evento no enviado: {p.Type.Label()} {p.At.ToLocalTime():dd/MM HH:mm}",
            $"{why}. Revisá con \"ponctuel audit\".", persistent: true, silent: false, new ToastButton("Ver hoy", "ponctuel://status"));
        _ = RunAsync();
    }

    // =====================================================================================
    // Main loop
    // =====================================================================================

    async Task RunAsync()
    {
        try { await StartupAsync(); }
        catch (Exception ex) { _s.Log.Error("STARTUP_ERROR", ex); }
        if (_initialUri is not null) await HandleUriAsync(_initialUri);

        while (!_closing)
        {
            try { await TickAsync(); }
            catch (Exception ex) { _s.Log.Error("TICK_ERROR", ex); }
            for (var waited = 0; waited < _s.Config.TickSeconds * 1000 && !_closing && !_pokeRequested; waited += 250)
                await Task.Delay(250);
            _pokeRequested = false;
        }
    }

    async Task StartupAsync()
    {
        var now = _s.Clock.Now;
        _s.Log.Rotate();
        _s.Log.Write("AGENT_START", $"v{HttpFactory.UserAgent}, modo {(_s.Config.DryRun ? "SOMBRA" : "REAL")}, pid {Environment.ProcessId}");
        Icons.WritePng(_s.Paths.Icon);
        try { Registration.Register(Application.ExecutablePath, _s.Paths.Icon); }
        catch (Exception ex) { _s.Log.Error("REGISTER_FAIL", ex); }

        var previousBeat = Heartbeat.Load(_s.Paths);
        WriteHeartbeat(now, cleanExit: false);

        var auth = AuthState.Load(_s.Paths, _s.Log);
        if (!_s.Tokens.Exists)
        {
            // First run (or after logout): one silent attempt (Entra SSO may just work), then ask the user.
            _s.Log.Write("AUTH_NO_TOKEN", "no hay sesión guardada: intento silencioso y luego login interactivo");
            auth.Status = AuthStatus.Recovering;
            auth.Since ??= now;
            auth.Reason = "no hay sesión guardada";
            auth.SilentAttempts = _s.Config.SilentReauthDelayMinutes.Count - 1;
            auth.NextSilentAttempt = now;
            auth.Save(_s.Paths);
            UpdateTray();
            return;
        }

        try
        {
            var userId = await _s.Sender.EnsureUserIdAsync(_stop.Token);
            var last = await _s.Api.GetLastEventAsync(userId, _stop.Token);
            lock (_engineGate) _engine.Reconcile(last?.Type == EventType.CheckIn, last?.At, now);
            _s.Log.Write("RECONCILE", $"inicio: servidor dice {last?.Type.Wire() ?? "sin eventos"} {last?.At.ToLocalTime():dd/MM HH:mm}");
            _lastReconcile = now;

            if (GapDetector.Detect(previousBeat, last, now, _s.Config) is { } gap)
            {
                new GapLog(_s.Paths).Append(gap);
                _s.Log.Write("GAP_DETECTED", $"apagado inesperado {gap.From.ToLocalTime():dd/MM HH:mm}–{gap.To.ToLocalTime():HH:mm} con la entrada abierta; no se corrige solo");
                _notifier.Show("gap", "⚠️ Apagado inesperado con la entrada abierta",
                    $"Entre {gap.From.ToLocalTime():HH:mm} y {gap.To.ToLocalTime():HH:mm}. Revisá con \"ponctuel fix {gap.From.LocalDateTime:yyyy-MM-dd}\".",
                    persistent: true, silent: false, new ToastButton("Ver hoy", "ponctuel://status"));
            }
            await DrainAsync(force: true);
            await AuditYesterdayAsync();
        }
        catch (Exception ex) { HandleFailure(ex, "inicio"); }
        UpdateTray();
    }

    async Task TickAsync()
    {
        var now = _s.Clock.Now;
        await DetectSleepGapAsync(now);
        var idle = Native.IdleTime();
        var lastInput = now - idle;
        var paused = PauseState.Load(_s.Paths).Active(now);

        if (now - _lastWitnessSample >= TimeSpan.FromSeconds(_s.Config.PollIntervalSeconds))
        {
            var panel = _panel;
            var (votes, status) = await Task.Run(() => panel.Sample(new WitnessContext(now, idle), TimeSpan.FromSeconds(8)));
            _votes = votes;
            _witnessStatus = status;
            _lastWitnessSample = now;
        }

        Decision decision;
        lock (_engineGate) decision = _engine.Tick(now, lastInput, _votes, paused);
        await HandleDecisionAsync(decision, now, idle);

        if (now - _lastWitnessLog >= TimeSpan.FromMinutes(1)) LogWitnesses(now, idle);
        if (now - _lastHeartbeat >= TimeSpan.FromSeconds(30)) WriteHeartbeat(now, cleanExit: false);

        await AuthTickAsync(now);
        if (_s.Queue.Pending().Count > 0 && now >= _nextDrain) await DrainAsync();
        if (!_s.Config.DryRun && now - _lastReconcile >= TimeSpan.FromMinutes(5)) await ReconcileAsync(now);
        await CanaryAsync(now);
        await NightlyAuditAsync(now);
        if (now - _serverWeekAt >= TimeSpan.FromMinutes(1)) await RefreshServerWeekAsync(now);
        NotifyDailyTarget(now);
        PrepareTimesheet(now);
        NotifyMissingCheckIn(now, idle);
        await Task.Run(() => _teams.Poll(now)); // the first call reads every Teams log (a few MB)
        await ScheduledReturnTickAsync(now);
        await ScheduledCheckOutTickAsync(now);
        UpdateTray();
    }

    DateTimeOffset _lastTickAt = DateTimeOffset.MinValue;

    /// <summary>
    /// Modern Standby does not notify desktop apps of a suspend: the process is simply frozen. A jump in the clock between
    /// two ticks is the reliable sign; it is handled like a suspend that started at the last tick (plan §4.1).
    /// </summary>
    async Task DetectSleepGapAsync(DateTimeOffset now)
    {
        var last = _lastTickAt;
        _lastTickAt = now;
        if (last == DateTimeOffset.MinValue || now - last < TimeSpan.FromSeconds(_s.Config.SleepGapSeconds)) return;
        _s.Log.Write("SLEEP_GAP", $"sin ejecutar de {last.LocalDateTime:dd/MM HH:mm:ss} a {now.LocalDateTime:HH:mm:ss} (suspensión / Modern Standby)");
        _lastReconcile = DateTimeOffset.MinValue;
        _nextDrain = DateTimeOffset.MinValue;
        _serverWeekAt = DateTimeOffset.MinValue;
        Decision d;
        lock (_engineGate) d = _engine.OnResumeFromGap(now, last);
        if (d.Kind == DecisionKind.CheckOut) await ExecuteAsync(d, now);
        else if (d.ShouldLog) _s.Log.Write(d.Code, d.Detail);
    }

    // =====================================================================================
    // Decisions
    // =====================================================================================

    async Task HandleDecisionAsync(Decision d, DateTimeOffset now, TimeSpan idle)
    {
        switch (d.Kind)
        {
            case DecisionKind.None:
                if (d.Code == "WITNESS_VETO")
                {
                    _s.Log.Write("WITNESS_VETO", d.Detail);
                    _notifier.Show("veto", "🎙️ Salida pospuesta", d.Detail, silent: true);
                }
                else if (d.Code is "LOCK" or "SLEEP_SHORT") _s.Log.Write(d.Code, d.Detail);
                return;
            case DecisionKind.GraceStart:
                _s.Log.Write("WITNESS_CHECK", string.Join(" ", _witnessStatus.Select(kv => $"{kv.Key}={kv.Value}")));
                _s.Log.Write("GRACE_START", d.Detail);
                _notifier.Show("grace", $"⏳ Vas a marcar salida por inactividad en {_s.Config.GraceWindowSeconds}s",
                    $"{Spanish.Duration(idle)} sin actividad. La salida se registra con la hora del envío.{Shadow()}",
                    persistent: true, silent: false,
                    new ToastButton("Sigo aquí", "ponctuel://stay"), new ToastButton("Marcar ahora", "ponctuel://checkout-now"));
                return;
            case DecisionKind.GraceCancel:
                _s.Log.Write(d.Code, d.Detail);
                _notifier.Remove("grace");
                if (d.Code == "WITNESS_VETO") _notifier.Show("veto", "🎙️ Salida pospuesta", d.Detail, silent: true);
                return;
            case DecisionKind.Alert:
                _s.Log.Write(d.Code, d.Detail);
                _notifier.Show("alert-" + d.Code, "⚠️ Ponctuel", d.Detail, persistent: true, silent: false, new ToastButton("Ver hoy", "ponctuel://status"));
                return;
            case DecisionKind.CheckIn or DecisionKind.CheckOut:
                _notifier.Remove("grace");
                await ExecuteAsync(d, now);
                return;
        }
    }

    async Task ExecuteAsync(Decision d, DateTimeOffset now, CancellationToken? ct = null)
    {
        var type = d.Kind == DecisionKind.CheckIn ? EventType.CheckIn : EventType.CheckOut;
        _s.Log.Write(d.Code, $"{type.Label()} {d.At.ToLocalTime():HH:mm:ss}: {d.Detail}");
        lock (_engineGate) _engine.Applied(d, now);

        if (_s.Config.DryRun)
        {
            DurableFile.AppendLine(_s.Paths.Shadow, System.Text.Json.JsonSerializer.Serialize(new HistoryRecord
            {
                Id = Guid.NewGuid().ToString("N")[..12], Type = type, At = d.At, SentAt = now, Via = "shadow", Origin = "agent", Reason = d.Code,
            }, Json.Data));
            _s.Log.Write("DRYRUN", $"habría enviado {type.Label()} {d.At.ToLocalTime():HH:mm:ss}");
            _notifier.Show("event", $"{(type == EventType.CheckIn ? "✅" : "🚪")} (modo sombra) Habría marcado {type.Label()} — {d.At.ToLocalTime():HH:mm}",
                $"{d.Detail}. No se envió nada: estás en modo sombra.");
            UpdateTray();
            return;
        }

        var result = await _s.Sender.SubmitAsync(type, d.At, "agent", d.Code, ct ?? _stop.Token);
        switch (result.Outcome)
        {
            case SubmitOutcome.Queued:
                _drainFailures = Math.Max(_drainFailures, 1);
                _nextDrain = now.AddSeconds(DrainBackoffSeconds[0]);
                _notifier.Show("queued", $"⚠️ No pude registrar tu {(type == EventType.CheckIn ? "entrada" : "salida")} — reintentando",
                    $"Quedó guardada con la hora {d.At.ToLocalTime():HH:mm} ({result.Message}). No se pierde.", persistent: false);
                if (result.Error is not null) HandleFailure(result.Error, "envío");
                break;
            case SubmitOutcome.Failed or SubmitOutcome.Stale:
                _notifier.Show("failed", "⚠️ Ponctuel no aceptó el evento", result.Message, persistent: true, silent: false,
                    new ToastButton("Ver hoy", "ponctuel://status"));
                break;
            case SubmitOutcome.AlreadyInState:
                _s.Log.Write("NOOP", result.Message);
                break;
        }
        UpdateTray();
    }

    void OnConfirmed(QueueRecord p, ServerEvent? server, string via)
    {
        _ui.Post(_ =>
        {
            _notifier.Remove("queued");
            _ = RefreshTrayFromServerAsync();
            var at = server?.At ?? _s.Clock.Now;
            _notifier.Show("event", $"{(p.Type == EventType.CheckIn ? "✅" : "🚪")} {p.Type.Label()} registrado — {at.ToLocalTime():HH:mm}",
                "Confirmado por el servidor.");
            if (p.Type == EventType.CheckOut) _ = AfterCheckoutAsync();
            UpdateTray();
        }, null);
    }

    async Task DrainAsync(bool force = false)
    {
        if (_s.Config.DryRun && _s.Queue.Pending().Count == 0) return;
        if (!force && _s.Clock.Now < _nextDrain) return;
        var pending = _s.Queue.Pending().Count;
        if (pending == 0) return;
        var r = await _s.Sender.DrainAsync(_stop.Token);
        if (r.Remaining == 0)
        {
            if (_drainFailures > 0) _s.Log.Write("QUEUE_DRAINED", $"{r.Sent} enviado(s), {r.Skipped} omitido(s)");
            _drainFailures = 0;
            _nextDrain = DateTimeOffset.MinValue;
            _s.State.Update(st => st.DrainFailures = 0);
            return;
        }
        _drainFailures++;
        var wait = DrainBackoffSeconds[Math.Min(_drainFailures - 1, DrainBackoffSeconds.Length - 1)];
        _nextDrain = _s.Clock.Now.AddSeconds(wait + Random.Shared.Next(0, Math.Max(1, wait / 5)));
        _s.State.Update(st => st.DrainFailures = _drainFailures);
        if (r.Error is not null) HandleFailure(r.Error, "cola");
        if (_drainFailures == 10)
            _notifier.Show("queued", $"⚠️ {r.Remaining} evento(s) sin enviar", $"Último motivo: {r.StopReason}. Siguen guardados; se registran con la hora del envío. Reintento cada 15 min.",
                persistent: true, silent: false, new ToastButton("Ver estado", "ponctuel://status"));
    }

    async Task ReconcileAsync(DateTimeOffset now)
    {
        _lastReconcile = now;
        if (_s.Config.DryRun) return; // shadow: only the start-up reconcile seeds the simulation
        if (_s.Queue.Pending().Count > 0 || AuthState.Load(_s.Paths).Status != AuthStatus.Ok) return;
        try
        {
            var userId = await _s.Sender.EnsureUserIdAsync(_stop.Token);
            var last = await _s.Api.GetLastEventAsync(userId, _stop.Token);
            bool changed;
            lock (_engineGate)
            {
                if (_engine.State.GraceDeadline is not null) return;
                changed = _engine.Reconcile(last?.Type == EventType.CheckIn, last?.At, now);
            }
            if (changed) _s.Log.Write("RECONCILE", $"el servidor dice {last?.Type.Wire()} {last?.At.ToLocalTime():HH:mm} (marca externa): se adopta");
        }
        catch (Exception ex) { HandleFailure(ex, "reconciliación"); }
    }

    // =====================================================================================
    // Session recovery ladder (plan §10): L2 transient backoff, L3 silent, L4 interactive + reminders
    // =====================================================================================

    void HandleFailure(Exception ex, string where)
    {
        var now = _s.Clock.Now;
        var auth = AuthState.Load(_s.Paths, _s.Log);
        switch (ex)
        {
            case LoginRequiredException lr when auth.Status == AuthStatus.Ok:
                _s.Log.Write("AUTH_TERMINAL", $"{where}: {lr.Message} → L3 (re-login silencioso)");
                auth.Status = AuthStatus.Recovering;
                auth.Since = now;
                auth.Reason = lr.Message;
                auth.SilentAttempts = 0;
                auth.NextSilentAttempt = now.AddMinutes(_s.Config.SilentReauthDelayMinutes[0]);
                auth.Save(_s.Paths);
                break;
            case AuthRateLimitedException rl when !auth.BreakerOpen(now):
                auth.BreakerUntil = now.AddMinutes(_s.Config.RateLimitPauseMinutes);
                auth.BreakerReason = rl.Message;
                auth.Save(_s.Paths);
                _s.Log.Write("BREAKER_OPEN", $"{rl.Message}: parada total {_s.Config.RateLimitPauseMinutes} min");
                _notifier.Show("breaker", "🛑 Pausa anti-bloqueo de cuenta",
                    $"Keycloak pidió frenar. No se intenta nada hasta las {auth.BreakerUntil.Value.ToLocalTime():HH:mm}; tus marcas se guardan localmente.",
                    persistent: true, silent: false, new ToastButton("Ver estado", "ponctuel://status"));
                break;
            case AuthConfigException ce when auth.Status != AuthStatus.LoginRequired:
                _s.Log.Write("AUTH_CONFIG", ce.Message);
                SetLoginRequired(auth, now, ce.Message);
                break;
            case ApiException { Status: 403 or 405 } api when !api.Transient:
                _s.Log.Write("API_FORBIDDEN", $"{where}: {api.Message}");
                break;
            case ApiException { Transient: true } or AuthTransientException:
                _s.Log.Write("TRANSIENT", $"{where}: {ex.Message} (se reintenta)");
                break;
            case LoginRequiredException:
                break;
            default:
                _s.Log.Error("FAILURE_" + where.ToUpperInvariant().Replace(' ', '_'), ex);
                break;
        }
        UpdateTray();
    }

    void SetLoginRequired(AuthState auth, DateTimeOffset now, string reason)
    {
        auth.Status = AuthStatus.LoginRequired;
        auth.Since = now;
        auth.Reason = reason;
        auth.LastReminder = null;
        auth.NextSilentAttempt = null;
        auth.Save(_s.Paths);
        _s.Log.Write("LOGIN_REQUIRED", $"{reason} → L4: recordatorio cada {_s.Config.LoginReminderMinutes} min hasta iniciar sesión");
    }

    async Task AuthTickAsync(DateTimeOffset now)
    {
        var auth = AuthState.Load(_s.Paths, _s.Log);
        if (auth.BreakerOpen(now) || _loginOpen) return;
        switch (auth.Status)
        {
            case AuthStatus.Recovering when auth.NextSilentAttempt is { } next && now >= next:
            {
                auth.SilentAttempts++;
                auth.Save(_s.Paths);
                _s.Log.Write("L3_ATTEMPT", $"re-login silencioso {auth.SilentAttempts}/{_s.Config.SilentReauthDelayMinutes.Count}");
                if (await OpenLoginAsync(silent: true)) return;
                auth = AuthState.Load(_s.Paths, _s.Log);
                if (auth.SilentAttempts >= _s.Config.SilentReauthDelayMinutes.Count)
                    SetLoginRequired(auth, now, auth.Reason ?? "la sesión no se pudo recuperar en silencio");
                else
                {
                    auth.NextSilentAttempt = now.AddMinutes(_s.Config.SilentReauthDelayMinutes[auth.SilentAttempts]);
                    auth.Save(_s.Paths);
                }
                break;
            }
            case AuthStatus.LoginRequired when auth.LastReminder is null || now - auth.LastReminder >= TimeSpan.FromMinutes(_s.Config.LoginReminderMinutes):
            {
                // Always, also nights and weekends (explicit decision, plan §10.4).
                auth.LastReminder = now;
                auth.Save(_s.Paths);
                var pending = _s.Queue.Pending().Count;
                _s.Log.Write("LOGIN_REMINDER", $"aviso de inicio de sesión ({pending} evento(s) en cola)");
                _notifier.Show("login", "🔑 Iniciá sesión en Ponctuel",
                    pending > 0 ? $"Tus marcas se están guardando localmente ({pending} pendiente(s))." : "Tus marcas se están guardando localmente.",
                    persistent: true, silent: false,
                    new ToastButton("Iniciar sesión", "ponctuel://login"), new ToastButton("Más tarde", "ponctuel://later"));
                break;
            }
        }
    }

    async Task<bool> OpenLoginAsync(bool silent)
    {
        if (_loginOpen) return false;
        _loginOpen = true;
        try
        {
            if (!silent) _notifier.Remove("login");
            _s.Log.Write(silent ? "L3_START" : "L4_WINDOW", silent ? "WebView2 oculto con el perfil persistente" : "ventana de inicio de sesión abierta");
            var (tokens, failure) = await LoginWindow.RunAsync(_s, silent);
            if (tokens is null)
            {
                _s.Log.Write(silent ? "L3_FAIL" : "L4_CANCEL", failure ?? "sin detalle");
                return false;
            }
            _s.Tokens.Save(tokens);
            _s.Auth.MarkLoggedIn(silent ? "re-login silencioso (L3)" : "login interactivo (L4)");
            _s.Log.Write(silent ? "L3_OK" : "L4_OK", $"sesión restablecida: {tokens.Name} <{tokens.Email}>");
            _nextDrain = DateTimeOffset.MinValue;
            var pending = _s.Queue.Pending().Count;
            await DrainAsync(force: true);
            await ReconcileAsync(_s.Clock.Now);
            _notifier.Remove("login");
            if (!silent || pending > 0)
                _notifier.Show("login-ok", "✅ Sesión restablecida",
                    pending > 0 ? $"{pending - _s.Queue.Pending().Count} evento(s) pendiente(s) enviado(s)." : "Todo listo, vuelvo a marcar solo.");
            return true;
        }
        catch (Exception ex)
        {
            _s.Log.Error("LOGIN_ERROR", ex);
            return false;
        }
        finally
        {
            _loginOpen = false;
            UpdateTray();
        }
    }

    /// <summary>06:30 on work days: validate the session before the day starts (plan §10.6).</summary>
    DateTimeOffset _nextCanary = DateTimeOffset.MinValue;

    async Task CanaryAsync(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        if (!_s.Calendar.IsWorkDay(today) || now.LocalDateTime.TimeOfDay < TimeSpan.Parse(_s.Config.CanaryCheckTime)) return;
        if (_s.State.Load().LastCanaryDay == today || now < _nextCanary) return;
        if (AuthState.Load(_s.Paths).Status != AuthStatus.Ok)
        {
            _s.State.Update(st => st.LastCanaryDay = today); // the ladder is already working on it
            return;
        }
        try
        {
            await _s.Auth.GetAccessTokenAsync(_stop.Token, forceRefresh: true);
            await _s.Api.GetMeAsync(_stop.Token);
            _s.State.Update(st => st.LastCanaryDay = today);
            _s.Log.Write("CANARY_OK", "sesión válida para la jornada");
        }
        catch (Exception ex)
        {
            // Right after waking up the network is often not ready yet: a transient failure is retried in 5 minutes.
            var transient = ex is AuthTransientException or ApiException { Transient: true };
            if (transient) _nextCanary = now.AddMinutes(5);
            else _s.State.Update(st => st.LastCanaryDay = today);
            _s.Log.Write("CANARY_FAIL", $"{ex.Message}{(transient ? " (se reintenta en 5 min)" : "")}");
            HandleFailure(ex, "canario");
        }
    }

    async Task NightlyAuditAsync(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        if (_s.Config.DryRun || !_s.Calendar.IsWorkDay(today) || now < _s.Calendar.WorkEndOf(now).AddMinutes(5)) return;
        if (_s.State.Load().LastAuditDay == today) return;
        _s.State.Update(st => st.LastAuditDay = today);
        await AuditAsync(today);
    }

    async Task AuditYesterdayAsync()
    {
        if (_s.Config.DryRun) return;
        var yesterday = DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime).AddDays(-1);
        var last = _s.State.Load().LastAuditDay;
        if (last is not null && last >= yesterday) return;
        if (_s.Calendar.IsWorkDay(yesterday)) await AuditAsync(yesterday);
    }

    async Task AuditAsync(DateOnly day)
    {
        var audit = _s.Reports.Audit(day, _s.Reports.LocalMarks(), await _s.ServerMarksAsync(day, _stop.Token));
        _s.Log.Write("AUDIT", $"{day:yyyy-MM-dd}: {(audit.Discrepancy ? "DISCREPANCIA " + string.Join("; ", audit.Causes) : "ok")}");
        if (audit.Discrepancy)
            _notifier.Show("audit", $"⚠️ Discrepancia en el registro del {day:dd/MM}",
                audit.Causes.FirstOrDefault() ?? "El servidor tiene menos tiempo que el registro local. Revisá con \"ponctuel audit\".",
                persistent: true, silent: false, new ToastButton("Ver hoy", "ponctuel://status"));
    }

    // =====================================================================================
    // System events
    // =====================================================================================

    /// <summary>
    /// Win+L: checkout only if the lock lasts the idle threshold (engine). Remote desktop / console disconnect: checkout only if not reconnected within the grace
    /// (closing and reopening RDP to change monitors is not a departure). Unlock / reconnect: immediate check-in.
    /// </summary>
    void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        var reason = e.Reason;
        _ui.Post(async _ =>
        {
            try
            {
                var now = _s.Clock.Now;
                Decision d = Decision.Nothing();
                switch (reason)
                {
                    case SessionSwitchReason.SessionLock:
                        lock (_engineGate) d = _engine.OnLock(now);
                        break;
                    case SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.ConsoleDisconnect:
                    {
                        var today = DateOnly.FromDateTime(now.LocalDateTime);
                        var done = Timesheet.Build(today, _serverWeek ?? [], now).Worked >= TimeSpan.FromHours(_s.Config.DailyTargetHours);
                        lock (_engineGate) d = _engine.OnRemoteDisconnect(now, done);
                        if (d.Kind != DecisionKind.CheckOut)
                        {
                            _s.Log.Write("SESSION", $"{reason}: salida solo si no se reconecta en {_s.Config.RemoteDisconnectGraceSeconds}s");
                            return;
                        }
                        _s.Log.Write("SESSION", $"{reason}: objetivo del día cumplido, salida inmediata");
                        // The laptop may suspend a few seconds after the disconnect: send right away and time it. In shadow
                        // mode a read-only call (users/me) measures whether a real send would have made it before sleeping.
                        using (Native.StayAwake())
                        {
                            var clock = Stopwatch.StartNew();
                            await HandleDecisionAsync(d, now, TimeSpan.Zero);
                            if (_s.Config.DryRun)
                            {
                                try
                                {
                                    clock.Restart();
                                    await _s.Api.GetMeAsync(_stop.Token);
                                    _s.Log.Write("REMOTE_END_PROBE", $"prueba de red (users/me) respondió en {clock.ElapsedMilliseconds} ms: una salida real habría llegado");
                                }
                                catch (Exception ex) { _s.Log.Write("REMOTE_END_PROBE", $"prueba de red falló tras {clock.ElapsedMilliseconds} ms: {ex.Message}"); }
                            }
                            else _s.Log.Write("REMOTE_END_TIMING", $"envío de la salida en {clock.ElapsedMilliseconds} ms");
                        }
                        return;
                    }
                    case SessionSwitchReason.SessionUnlock or SessionSwitchReason.RemoteConnect or SessionSwitchReason.ConsoleConnect or SessionSwitchReason.SessionLogon:
                        _s.Log.Write("SESSION", $"{reason}");
                        lock (_engineGate) d = _engine.OnSessionActive(now, reason switch
                        {
                            SessionSwitchReason.RemoteConnect => "reconexión de escritorio remoto",
                            SessionSwitchReason.ConsoleConnect => "conexión en la consola",
                            SessionSwitchReason.SessionLogon => "inicio de sesión de Windows",
                            _ => "desbloqueo de sesión",
                        }, PauseState.Load(_s.Paths).Active(now));
                        break;
                    default:
                        return;
                }
                await HandleDecisionAsync(d, now, TimeSpan.Zero);
            }
            catch (Exception ex) { _s.Log.Error("SESSION_ERROR", ex); }
        }, null);
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        // A suspend is not a departure by itself: on resume the clock jump is judged against the idle threshold
        // (DetectSleepGapAsync), like Modern Standby, which sends no event at all.
        if (e.Mode == PowerModes.Suspend)
        {
            _s.Log.Write("POWER_DOWN", $"suspensión: salida solo si dura {_s.Config.IdleThresholdMinutes} min o más");
            WriteHeartbeat(_s.Clock.Now, cleanExit: false);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            _s.Log.Write("RESUME", "el equipo volvió de suspensión: reconciliar");
            _lastReconcile = DateTimeOffset.MinValue;
            _nextDrain = DateTimeOffset.MinValue;
            _pokeRequested = true;
        }
    }

    /// <summary>
    /// Suspend / shutdown / logoff: checkout written to the queue (Flush to disk) before anything else, then a send
    /// attempt with a hard 4 s budget. If it does not make it, the next start drains it with the real time.
    /// </summary>
    void OnShutdown(string why)
    {
        try
        {
            var now = _s.Clock.Now;
            Decision d;
            lock (_engineGate) d = _engine.OnPowerDown(now, why);
            _s.Log.Write("POWER_DOWN", $"{why}{(d.Kind == DecisionKind.CheckOut ? ": checkout síncrono" : "")}");
            if (d.Kind == DecisionKind.CheckOut)
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var task = Task.Run(() => ExecuteDetachedAsync(d, now, budget.Token));
                task.Wait(TimeSpan.FromSeconds(4.5));
            }
            WriteHeartbeat(now, cleanExit: why != "suspensión");
        }
        catch (Exception ex) { _s.Log.Error("POWER_DOWN_ERROR", ex); }
    }

    async Task ExecuteDetachedAsync(Decision d, DateTimeOffset now, CancellationToken ct)
    {
        var type = EventType.CheckOut;
        lock (_engineGate) _engine.Applied(d, now);
        if (_s.Config.DryRun)
        {
            DurableFile.AppendLine(_s.Paths.Shadow, System.Text.Json.JsonSerializer.Serialize(new HistoryRecord
            {
                Id = Guid.NewGuid().ToString("N")[..12], Type = type, At = d.At, SentAt = now, Via = "shadow", Origin = "agent", Reason = d.Code,
            }, Json.Data));
            return;
        }
        try { await _s.Sender.SubmitAsync(type, d.At, "agent", d.Code, ct); }
        catch (OperationCanceledException) { _s.Log.Write("POWER_DOWN_QUEUED", "sin tiempo para enviar: queda en la cola"); }
    }

    void OnSessionEnded()
    {
        WriteHeartbeat(_s.Clock.Now, cleanExit: true);
        _s.Log.Write("AGENT_STOP", "fin de sesión de Windows");
    }

    // =====================================================================================
    // ponctuel:// handling
    // =====================================================================================

    async Task HandleUriAsync(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "ponctuel") return;
        var action = uri.Host.ToLowerInvariant();
        var now = _s.Clock.Now;
        _s.Log.Write("URI", raw);
        switch (action)
        {
            case "login":
                await OpenLoginAsync(silent: false);
                break;
            case "later":
                _s.Log.Write("LOGIN_SNOOZE", $"recordatorio de nuevo en {_s.Config.LoginReminderMinutes} min");
                break;
            case "stay":
                lock (_engineGate) _engine.Stay(now);
                _notifier.Remove("grace");
                _s.Log.Write("GRACE_STAY", "\"Sigo aquí\" desde la notificación");
                break;
            case "checkout-now":
            {
                Decision d;
                lock (_engineGate) d = _engine.CheckoutNow(now);
                _notifier.Remove("grace");
                if (d.Kind == DecisionKind.CheckOut) await ExecuteAsync(d, now);
                break;
            }
            case "snooze":
            {
                var minutes = int.TryParse(System.Web.HttpUtility.ParseQueryString(uri.Query)["m"], out var m) ? m : 30;
                new PauseState { Until = now.AddMinutes(minutes), Reason = "snooze desde notificación" }.Save(_s.Paths);
                _s.Log.Write("PAUSE", $"{minutes} min desde notificación");
                break;
            }
            case "status":
                ShowToday();
                break;
            case "checkout":
                await ManualAsync(EventType.CheckOut);
                break;
            case "checkin":
                await ManualAsync(EventType.CheckIn);
                break;
            case "not-working":
                _missingDismissed = true;
                _notifier.Remove("missing-in");
                _missingShownAt = null;
                _s.Log.Write("MISSING_CHECKIN", "no estoy trabajando: aviso silenciado hasta que dejes el equipo");
                UpdateTray();
                break;
            case "return-now":
                await ReturnNowAsync();
                break;
            case "return-cancel":
                CancelReturn("notificación");
                break;
            case "checkout-cancel":
                CancelScheduledCheckOut("notificación");
                break;
            case "refresh":
                _serverWeekAt = DateTimeOffset.MinValue;
                _lastReconcile = DateTimeOffset.MinValue;
                _nextDrain = DateTimeOffset.MinValue;
                _pokeRequested = true;
                break;
            case "reload":
                Reload();
                break;
            case "timesheet":
                OpenTimesheet();
                break;
            case "timesheet-later":
                TimesheetLater();
                break;
        }
        UpdateTray();
    }

    void Reload()
    {
        var old = _engine.State;
        _s.Sender.Confirmed -= OnConfirmed;
        _s = new PonctuelServices("agent");
        _s.Sender.Confirmed += OnConfirmed;
        _engine = new DecisionEngine(_s.Config, _s.Calendar);
        CopyState(old, _engine.State);
        _panel = WitnessPanel.CreateDefault(_s.Config, _s.Log, _s.Clock);
        _s.Log.Write("RELOAD", $"configuración recargada, modo {(_s.Config.DryRun ? "SOMBRA" : "REAL")}");
        _lastReconcile = DateTimeOffset.MinValue;
        _pokeRequested = true;
        BuildMenu();
    }

    /// <summary>Shadow ⇄ real from the tray or the Hoy view (same effect as "ponctuel mode"). Real asks for confirmation.</summary>
    void SetMode(bool real, string from)
    {
        if (real == !_s.Config.DryRun) return;
        if (real && MessageBox.Show(
                "¿Activar el marcado REAL?\n\nDesde ahora el agente marca tu entrada y tu salida en Ponctuel según tu actividad. " +
                "Puedes volver al modo sombra cuando quieras desde el ícono de la bandeja o la vista Hoy.",
                "Ponctuel: modo real", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        _s.Config.DryRun = !real;
        _s.Config.Save(_s.Paths);
        _s.Log.Write("MODE", $"{(real ? "REAL" : "sombra")} (desde {from})");
        Reload(); // a real-mode reconcile with the server follows on the next tick
        UpdateTray();
        _notifier.Show("mode", real ? "✅ Modo real activado" : "Modo sombra activado",
            real ? "El agente marca de verdad desde ahora." : "El agente decide y avisa, pero no envía nada.");
        _ui.Post(_ => _today?.Push(), null);
    }

    static void CopyState(EngineState from, EngineState to)
    {
        foreach (var p in typeof(EngineState).GetProperties()) p.SetValue(to, p.GetValue(from));
    }

    // =====================================================================================
    // Tray, heartbeat, witness log
    // =====================================================================================

    void BuildMenu()
    {
        var menu = new ContextMenuStrip();
        var header = new ToolStripMenuItem("Ponctuel") { Enabled = false };
        menu.Items.Add(header);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Resumen de hoy", null, (_, _) => ShowToday());
        menu.Items.Add("Marcar entrada ahora", null, async (_, _) => await ManualAsync(EventType.CheckIn));
        menu.Items.Add("Marcar salida ahora", null, async (_, _) => await ManualAsync(EventType.CheckOut));
        var away = new ToolStripMenuItem("Salir por…");
        foreach (var (label, m) in new[] { ("15 min", 15), ("30 min", 30), ("45 min", 45), ("1 hora", 60), ("1 h 30 min", 90), ("2 horas", 120) })
            away.DropDownItems.Add(label, null, async (_, _) => await LeaveForAsync(m));
        away.DropDownItems.Add(new ToolStripSeparator());
        var backNow = new ToolStripMenuItem("Volver ahora (marcar entrada)", null, async (_, _) => await ReturnNowAsync());
        var cancelBack = new ToolStripMenuItem("Cancelar el regreso programado", null, (_, _) => CancelReturn("bandeja"));
        away.DropDownItems.Add(backNow);
        away.DropDownItems.Add(cancelBack);
        menu.Items.Add(away);
        var outIn = new ToolStripMenuItem("Marcar salida en…");
        foreach (var (label, m) in new[] { ("15 min", 15), ("30 min", 30), ("45 min", 45), ("1 hora", 60), ("1 h 30 min", 90), ("2 horas", 120), ("3 horas", 180) })
            outIn.DropDownItems.Add(label, null, (_, _) => ScheduleCheckOut(m));
        outIn.DropDownItems.Add(new ToolStripSeparator());
        var cancelOut = new ToolStripMenuItem("Cancelar la salida programada", null, (_, _) => CancelScheduledCheckOut("bandeja"));
        outIn.DropDownItems.Add(cancelOut);
        menu.Items.Add(outIn);
        var pause = new ToolStripMenuItem("Pausar automatización");
        foreach (var m in new[] { 30, 60, 90, 120 })
            pause.DropDownItems.Add($"{m} min", null, (_, _) =>
            {
                new PauseState { Until = _s.Clock.Now.AddMinutes(m), Reason = "menú de bandeja" }.Save(_s.Paths);
                _s.Log.Write("PAUSE", $"{m} min desde la bandeja");
                UpdateTray();
            });
        menu.Items.Add(pause);
        menu.Items.Add("Reanudar", null, (_, _) => { new PauseState().Save(_s.Paths); _s.Log.Write("RESUME", "bandeja"); UpdateTray(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Iniciar sesión…", null, async (_, _) => await OpenLoginAsync(silent: false));
        menu.Items.Add("Configuración…", null, (_, _) => OpenSettings());
        menu.Items.Add("Abrir log de hoy", null, (_, _) => OpenLog());
        var mode = new ToolStripMenuItem(_s.Config.DryRun ? "Modo: SOMBRA (no envía)" : "Modo: REAL");
        mode.DropDownItems.Add(new ToolStripMenuItem("Sombra: decide y avisa, no envía nada", null, (_, _) => SetMode(real: false, "bandeja")) { Checked = _s.Config.DryRun });
        mode.DropDownItems.Add(new ToolStripMenuItem("Real: marca entrada y salida de verdad…", null, (_, _) => SetMode(real: true, "bandeja")) { Checked = !_s.Config.DryRun });
        menu.Items.Add(mode);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Salir", null, (_, _) => Exit());
        menu.Opening += (_, _) =>
        {
            header.Text = StatusLine();
            var scheduled = PauseState.Load(_s.Paths) is { CheckInAtEnd: true, Until: { } at } ? at : (DateTimeOffset?)null;
            away.Text = scheduled is { } back ? $"Salir por… (vuelves a las {back.ToLocalTime():HH:mm})" : "Salir por…";
            backNow.Enabled = cancelBack.Enabled = scheduled is not null;
            var outAt = _s.State.Load().ScheduledCheckOutAt;
            outIn.Text = outAt is { } o ? $"Marcar salida en… (programada {o.ToLocalTime():HH:mm})" : "Marcar salida en…";
            cancelOut.Enabled = outAt is not null;
        };
        _tray.ContextMenuStrip = menu;
    }

    /// <summary>Same path as `ponctuel in/out`: write-ahead queue, send, verify (plan §8).</summary>
    async Task<SubmitResult?> ManualAsync(EventType type, string reason = "manual (bandeja)", bool ask = true)
    {
        var now = _s.Clock.Now;
        var when = now;
        if (ask && !_s.Calendar.IsWithinWindow(when) &&
            MessageBox.Show($"Estás fuera del horario laboral. ¿Registrar {type.Label()} igual?", "Ponctuel", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return null;
        // A check-in made by hand ends a "Salir por…" early.
        if (type == EventType.CheckIn && PauseState.Load(_s.Paths).CheckInAtEnd) ClearReturn();
        if (type == EventType.CheckOut && reason != ScheduledCheckOutReason && _s.State.Load().ScheduledCheckOutAt is not null)
            ClearScheduledCheckOut("marcaste salida antes");
        var r = await _s.Sender.SubmitAsync(type, when, "tray", reason, _stop.Token);
        // In shadow mode the simulation stays independent of real marks, so the comparison of plan §12 is meaningful.
        if (r.Outcome is SubmitOutcome.Sent or SubmitOutcome.AlreadyInState or SubmitOutcome.Queued)
            lock (_engineGate)
            {
                if (!_s.Config.DryRun && r.Outcome != SubmitOutcome.Queued) _engine.Reconcile(type == EventType.CheckIn, when, now);
                _engine.ManualMark(type == EventType.CheckIn, now);
            }
        if (type == EventType.CheckIn) { _missingDismissed = false; NotifyMissingCheckIn(now, TimeSpan.Zero); }
        if (r.Outcome != SubmitOutcome.Sent) _notifier.Show("manual", $"{type.Label()}: {r.Outcome}", r.Message);
        UpdateTray();
        return r;
    }

    // ---- "Marcar salida en X tiempo": a real checkout at a fixed time, witnesses ignored ----

    const string ScheduledCheckOutReason = "salida programada";
    bool _checkOutWarned;

    void ScheduleCheckOut(int minutes)
    {
        var now = _s.Clock.Now;
        var at = now.AddMinutes(minutes);
        var inside = LastRealMark(now) is { } last ? last.Type == EventType.CheckIn : _engine.State.CheckedIn;
        if (!inside)
        {
            MessageBox.Show("Ya figuras fuera: no hay salida que programar.", "Ponctuel", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_s.Calendar.IsWithinWindow(at))
        {
            MessageBox.Show($"Las {at.ToLocalTime():HH:mm} quedan fuera del horario laboral: la jornada se cierra sola a las {_s.Config.WorkEnd}.",
                "Ponctuel", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _s.State.Update(st => st.ScheduledCheckOutAt = at);
        _checkOutWarned = false;
        _s.Log.Write("CHECKOUT_SCHEDULED", $"salida programada a las {at.ToLocalTime():HH:mm} (en {minutes} min, sin importar los testigos)");
        _notifier.Show("checkout-at", $"🕔 Tu salida se marca a las {at.ToLocalTime():HH:mm}",
            "Se marca aunque sigas en una reunión o usando el equipo.", persistent: false, silent: true,
            new ToastButton("Cancelar", "ponctuel://checkout-cancel"), new ToastButton("Marcar ya", "ponctuel://checkout"));
        UpdateTray();
        _today?.Push();
    }

    async Task ScheduledCheckOutTickAsync(DateTimeOffset now)
    {
        if (_s.State.Load().ScheduledCheckOutAt is not { } at) return;
        if (now < at)
        {
            if (!_checkOutWarned && at - now <= TimeSpan.FromMinutes(5))
            {
                _checkOutWarned = true;
                _notifier.Show("checkout-at", $"🕔 Marco tu salida a las {at.ToLocalTime():HH:mm}", "En menos de 5 minutos.", persistent: false, silent: false,
                    new ToastButton("Cancelar", "ponctuel://checkout-cancel"), new ToastButton("Marcar ya", "ponctuel://checkout"));
            }
            return;
        }
        ClearScheduledCheckOut(null);
        if (LastRealMark(now) is { Type: EventType.CheckOut } done)
        {
            _s.Log.Write("CHECKOUT_SCHEDULED_SKIP", $"ya figurabas fuera desde las {done.At.ToLocalTime():HH:mm}");
            return;
        }
        var late = now - at;
        _s.Log.Write("CHECKOUT_SCHEDULED_RUN", $"salida programada de las {at.ToLocalTime():HH:mm}{(late > TimeSpan.FromMinutes(2) ? $" (se envía {Spanish.Duration(late)} tarde: el equipo no estaba activo)" : "")}");
        var r = await ManualAsync(EventType.CheckOut, ScheduledCheckOutReason, ask: false);
        if (r?.Outcome is SubmitOutcome.Sent or SubmitOutcome.Queued or SubmitOutcome.AlreadyInState)
        {
            // You said you were leaving: activity on this machine afterwards must not check you back in today.
            var end = _s.Calendar.WorkEndOf(now);
            if (!PauseState.Load(_s.Paths).Active(now) && end > now)
            {
                new PauseState { Until = end, Since = now, Reason = ScheduledCheckOutReason }.Save(_s.Paths);
                _s.Log.Write("PAUSE", $"automatización en pausa hasta las {end.ToLocalTime():HH:mm} tras la salida programada (Reanudar para cancelar)");
            }
        }
        if (late > TimeSpan.FromMinutes(10))
            _notifier.Show("checkout-late", "⚠️ Tu salida programada se marcó tarde",
                $"Estaba programada para las {at.ToLocalTime():HH:mm}, pero el equipo no estaba activo: quedó a las {now.ToLocalTime():HH:mm}. Pide la corrección si hace falta.",
                persistent: true, silent: false, new ToastButton("Ver hoy", "ponctuel://status"));
    }

    void CancelScheduledCheckOut(string from)
    {
        if (_s.State.Load().ScheduledCheckOutAt is null) return;
        ClearScheduledCheckOut($"cancelada ({from})");
        UpdateTray();
    }

    void ClearScheduledCheckOut(string? why)
    {
        _s.State.Update(st => st.ScheduledCheckOutAt = null);
        _notifier.Remove("checkout-at");
        if (why is not null) _s.Log.Write("CHECKOUT_SCHEDULED_CANCEL", why);
        _ui.Post(_ => _today?.Push(), null);
    }

    // ---- "Salir por X tiempo": checkout now, automatic check-in when the time is up ----

    /// <summary>Beyond this delay (e.g. the laptop slept through the return) the check-in is not sent: it would invent time.</summary>
    static readonly TimeSpan ReturnTolerance = TimeSpan.FromMinutes(30);

    async Task LeaveForAsync(int minutes)
    {
        var now = _s.Clock.Now;
        var back = now.AddMinutes(minutes);
        var inside = LastRealMark(now) is { } last ? last.Type == EventType.CheckIn : _engine.State.CheckedIn;
        if (!_s.Calendar.IsWithinWindow(back))
        {
            MessageBox.Show($"El regreso ({back.ToLocalTime():HH:mm}) queda fuera del horario laboral. Para irte por el resto del día usa \"Marcar salida ahora\".",
                "Ponctuel", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (inside)
        {
            var r = await ManualAsync(EventType.CheckOut, $"salir por {Spanish.Duration(TimeSpan.FromMinutes(minutes))}");
            if (r is null || r.Outcome is not (SubmitOutcome.Sent or SubmitOutcome.AlreadyInState or SubmitOutcome.Queued)) return;
        }
        else if (MessageBox.Show($"Ya figuras fuera. ¿Marco tu entrada automáticamente a las {back.ToLocalTime():HH:mm}?", "Ponctuel",
                     MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        // The pause keeps the automation from checking in earlier because of activity on this machine.
        new PauseState { Until = back, Since = now, CheckInAtEnd = true, Reason = $"salir por {Spanish.Duration(TimeSpan.FromMinutes(minutes))}" }.Save(_s.Paths);
        _s.Log.Write("AWAY", $"salida por {minutes} min: entrada automática a las {back.ToLocalTime():HH:mm}");
        _notifier.Show("away", $"🚶 Vuelves a marcar entrada a las {back.ToLocalTime():HH:mm}",
            $"Salida registrada. La entrada se marca sola en {Spanish.Duration(TimeSpan.FromMinutes(minutes))}.",
            persistent: true, silent: true,
            new ToastButton("Volver ahora", "ponctuel://return-now"), new ToastButton("Cancelar regreso", "ponctuel://return-cancel"));
        UpdateTray();
        _today?.Push();
    }

    async Task ScheduledReturnTickAsync(DateTimeOffset now)
    {
        var pause = PauseState.Load(_s.Paths);
        if (!pause.CheckInAtEnd || pause.Until is not { } back) return;

        // Checked in elsewhere meanwhile (portal, CLI): nothing left to do.
        if (LastRealMark(now) is { Type: EventType.CheckIn } m && pause.Since is { } since && m.At > since)
        {
            _s.Log.Write("AWAY_END", $"ya marcaste entrada a las {m.At.ToLocalTime():HH:mm}: se cancela la entrada programada");
            ClearReturn();
            return;
        }
        if (now < back) return;

        ClearReturn();
        if (now - back > ReturnTolerance || !_s.Calendar.IsWithinWindow(now))
        {
            _s.Log.Write("AWAY_SKIPPED", $"la entrada programada de las {back.ToLocalTime():HH:mm} no se marcó (son las {now.ToLocalTime():HH:mm})");
            _notifier.Show("away-missed", "⚠️ No marqué tu regreso",
                $"Estaba programado para las {back.ToLocalTime():HH:mm}, pero el equipo no estaba activo a esa hora. Marca la entrada cuando vuelvas.",
                persistent: true, silent: false, new ToastButton("Marcar entrada", "ponctuel://checkin"), new ToastButton("Ver hoy", "ponctuel://status"));
            return;
        }
        _s.Log.Write("AWAY_RETURN", $"entrada programada de las {back.ToLocalTime():HH:mm}");
        await ManualAsync(EventType.CheckIn, "regreso programado", ask: false);
    }

    async Task ReturnNowAsync()
    {
        if (!PauseState.Load(_s.Paths).CheckInAtEnd) return;
        _s.Log.Write("AWAY_RETURN", "volviste antes: entrada ahora");
        await ManualAsync(EventType.CheckIn, "regreso anticipado");
    }

    void CancelReturn(string from)
    {
        if (!PauseState.Load(_s.Paths).CheckInAtEnd) return;
        ClearReturn();
        _s.Log.Write("AWAY_CANCEL", $"regreso programado cancelado ({from}): sigues fuera");
        UpdateTray();
    }

    void ClearReturn()
    {
        new PauseState().Save(_s.Paths);
        _notifier.Remove("away");
        _ui.Post(_ => _today?.Push(), null);
    }

    string StatusLine()
    {
        var auth = AuthState.Load(_s.Paths);
        var now = _s.Clock.Now;
        var mode = _s.Config.DryRun ? " [sombra]" : "";
        if (auth.BreakerOpen(now)) return $"Pausa anti-bloqueo hasta {auth.BreakerUntil!.Value.ToLocalTime():HH:mm}{mode}";
        if (auth.Status == AuthStatus.LoginRequired) return $"Hace falta iniciar sesión{mode}";
        var pause = PauseState.Load(_s.Paths);
        var real = LastRealMark(now);
        var core = real is null ? (_engine.State.CheckedIn ? "Dentro" : "Fuera")
            : $"{(real.Type == EventType.CheckIn ? "Dentro" : "Fuera")} desde {real.At.ToLocalTime():HH:mm}";
        if (pause.Active(now)) core += $" · pausa hasta {pause.Until!.Value.ToLocalTime():HH:mm}";
        var pending = _s.Queue.Pending().Count;
        if (pending > 0) core += $" · {pending} en cola";
        return core + mode;
    }

    async Task AfterCheckoutAsync()
    {
        try
        {
            await RefreshServerWeekAsync(_s.Clock.Now);
            await SuggestTimesheetAfterCheckoutAsync();
        }
        catch (Exception ex) { _s.Log.Error("TIMESHEET_AFTER_CHECKOUT", ex); }
    }

    async Task RefreshTrayFromServerAsync()
    {
        try
        {
            await RefreshServerWeekAsync(_s.Clock.Now);
            UpdateTray();
        }
        catch (Exception ex) { _s.Log.Error("TRAY_REFRESH", ex); }
    }

    /// <summary>Last real mark (server). Null until the first read, or when the week has no marks yet.</summary>
    Mark? LastRealMark(DateTimeOffset now) => _serverWeek?.Where(m => m.At <= now).MaxBy(m => m.At);

    /// <summary>Real marks of the current week from the server (also when marking through the portal), for the tooltip.</summary>
    async Task RefreshServerWeekAsync(DateTimeOffset now)
    {
        _serverWeekAt = now;
        if (AuthState.Load(_s.Paths).Status != AuthStatus.Ok) return;
        try
        {
            var userId = await _s.Sender.EnsureUserIdAsync(_stop.Token);
            var events = await _s.Api.GetWeekEventsAsync(DateOnly.FromDateTime(now.LocalDateTime), userId, _stop.Token);
            _serverWeek = events.Select(e => new Mark(e.Type, e.At)).ToList();
            _ = RefreshActivitiesAsync();
            _ui.Post(_ => _today?.Push(), null);
        }
        catch (Exception ex) when (ex is ApiException or AuthException)
        {
            // Must reach the recovery ladder: swallowing this left a dead session unnoticed for days (2026-11-04).
            HandleFailure(ex, "lectura de marcas");
        }
    }

    DateTimeOffset? _missingSince, _missingShownAt;
    bool _missingDismissed;

    /// <summary>
    /// Working while the server says "out": the check-in was forgotten (shadow mode), did not go through, or you checked out
    /// yourself and kept working (the agent then asks instead of checking you in: <see cref="EngineState.ManualCheckOutAt"/>).
    /// A notification that stays on screen until the real state is "in", shown again every 30 min. It waits 3 min of
    /// activity first (10 min after a checkout of yours, to let you wrap up). "No estoy trabajando" silences it until you
    /// leave the machine for the idle threshold.
    /// </summary>
    void NotifyMissingCheckIn(DateTimeOffset now, TimeSpan idle)
    {
        var realIn = LastRealMark(now)?.Type == EventType.CheckIn;
        var manualOut = _engine.State.ManualCheckOutAt is not null;
        if (_missingDismissed && (realIn || idle >= _s.Config.IdleThreshold || (!manualOut && !_engine.State.CheckedIn)))
            _missingDismissed = false;
        var missing = _s.Config.NotifyMissingCheckIn && !_missingDismissed && _serverWeek is not null
            && AuthState.Load(_s.Paths).Status == AuthStatus.Ok
            && _s.Calendar.IsWithinWindow(now) && !PauseState.Load(_s.Paths).Active(now)
            && (_engine.State.CheckedIn || manualOut) && idle < TimeSpan.FromMinutes(5) && !realIn;
        if (!missing)
        {
            if (_missingShownAt is not null) { _notifier.Remove("missing-in"); UpdateTray(); }
            _missingSince = _missingShownAt = null;
            return;
        }
        _missingSince ??= now;
        if (now - _missingSince < TimeSpan.FromMinutes(manualOut ? 10 : 3)) return;
        if (_missingShownAt is { } shown && now - shown < TimeSpan.FromMinutes(30)) return;
        if (_missingShownAt is null)
            _s.Log.Write("MISSING_CHECKIN", $"trabajando desde {_missingSince.Value.ToLocalTime():HH:mm} sin entrada en el servidor");
        _missingShownAt = now;
        var last = LastRealMark(now);
        _notifier.Show("missing-in", "⚠️ Estás trabajando sin entrada marcada",
            (last is null ? "El servidor no tiene marcas esta semana." : $"El servidor dice: fuera desde {last.At.ToLocalTime():dd/MM HH:mm}.") +
            " Marca la entrada ahora: no se puede registrar una hora pasada. Este aviso se queda hasta que la marques.",
            persistent: true, silent: false,
            new ToastButton("Marcar entrada", "ponctuel://checkin"), new ToastButton("No estoy trabajando", "ponctuel://not-working"));
        UpdateTray();
    }

    bool _targetToastShown;

    /// <summary>
    /// When today's real hours reach the daily target (8 h) while checked in: a notification that stays on screen until the
    /// checkout (removed as soon as the real state is "out"). Shown again if the agent restarts while still in.
    /// </summary>
    void NotifyDailyTarget(DateTimeOffset now)
    {
        if (!_s.Config.NotifyDailyTarget || _serverWeek is null) return;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var day = Timesheet.Build(today, _serverWeek, now);
        var target = TimeSpan.FromHours(_s.Config.DailyTargetHours);
        var inside = LastRealMark(now)?.Type == EventType.CheckIn;
        if (day.Worked < target || !inside)
        {
            if (_targetToastShown) _notifier.Remove("target");
            _targetToastShown = false;
            return;
        }
        if (_targetToastShown) return;
        _targetToastShown = true;
        if (_s.State.Load().DailyTargetNotifiedDay != today)
        {
            _s.State.Update(st => st.DailyTargetNotifiedDay = today);
            _s.Log.Write("DAILY_TARGET", $"{Spanish.Duration(day.Worked)} trabajadas hoy (objetivo {target.TotalHours:0}h)");
        }
        var reachedAt = now - (day.Worked - target);
        _notifier.Show("target", $"🎯 Cumpliste las {target.TotalHours:0} horas de hoy",
            $"Llegaste a las {target.TotalHours:0}h a las {reachedAt.ToLocalTime():HH:mm} (entrada {day.FirstIn!.Value.ToLocalTime():HH:mm}). Este aviso se queda hasta que marques tu salida.",
            persistent: true, silent: false,
            Ts.Enabled && !Filled(today)
                ? [new ToastButton("Marcar salida", "ponctuel://checkout"), new ToastButton("Revisar timesheet", "ponctuel://timesheet")]
                : [new ToastButton("Marcar salida", "ponctuel://checkout"), new ToastButton("Ver hoy", "ponctuel://status")]);
    }

    /// <summary>
    /// Compact tray tooltip (Windows caps it at ~127 chars):
    ///   Dentro desde 15:09 | Hoy 4h19 de 8h · faltan 3h41 (~18:50) | Semana 13h14 de 40h | Modo sombra
    /// The first line is replaced by the most urgent problem, if any.
    /// </summary>
    string Tooltip()
    {
        var now = _s.Clock.Now;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var lines = new List<string>();
        var auth = AuthState.Load(_s.Paths);
        var pause = PauseState.Load(_s.Paths);
        var pending = _s.Queue.Pending().Count;
        var last = LastRealMark(now);

        if (auth.BreakerOpen(now)) lines.Add($"🛑 Pausa anti-bloqueo hasta {auth.BreakerUntil!.Value.ToLocalTime():HH:mm}");
        else if (auth.Status == AuthStatus.LoginRequired) lines.Add("🔑 Falta iniciar sesión");
        else if (pending > 0) lines.Add($"⏳ {pending} marca(s) en cola");
        else if (_missingShownAt is not null) lines.Add("⚠️ Trabajando sin entrada marcada");
        else if (pause.Active(now)) lines.Add($"⏸ Pausa hasta {pause.Until!.Value.ToLocalTime():HH:mm}");
        else if (last is not null) lines.Add($"{(last.Type == EventType.CheckIn ? "Dentro" : "Fuera")} desde {last.At.ToLocalTime():HH:mm}");
        else lines.Add("Ponctuel");

        if (_serverWeek is not null)
        {
            var day = Timesheet.Build(today, _serverWeek, now);
            var target = TimeSpan.FromHours(_s.Config.DailyTargetHours);
            if (day.Intervals.Count > 0 || _s.Calendar.IsWorkDay(today))
            {
                var left = target - day.Worked;
                var hoy = $"Hoy {Spanish.Duration(day.Worked)}";
                lines.Add(left <= TimeSpan.Zero ? $"{hoy} · +{Spanish.Duration(-left)}"
                    : day.Provisional ? $"{hoy} de {target.TotalHours:0}h · faltan {Spanish.Duration(left)} (~{now.Add(left).ToLocalTime():HH:mm})"
                    : $"{hoy} de {target.TotalHours:0}h · faltan {Spanish.Duration(left)}");
            }
            var week = Enumerable.Range(0, 7).Select(i => Timesheet.Monday(today).AddDays(i))
                .Aggregate(TimeSpan.Zero, (t, d) => t + Timesheet.Build(d, _serverWeek, now).Worked);
            lines.Add($"Semana {Spanish.Duration(week)} de {_s.Config.WeeklyTargetHours:0}h");
        }
        var teams = _teams.Day(today, now, _s.Config.Witnesses.TeamsCompanyAccount, _s.Config.Witnesses.TeamsCountMeetings);
        if (teams.Spans.Count > 0)
            lines.Add($"Teams válido {Spanish.Duration(teams.Valid)}" +
                (teams.Meetings > TimeSpan.Zero ? $" · reuniones {Spanish.Duration(teams.Meetings)}" : ""));
        if (_s.Config.DryRun) lines.Add("Modo sombra");
        return string.Join("\n", lines);
    }

    void UpdateTray()
    {
        try
        {
            var auth = AuthState.Load(_s.Paths);
            var alert = auth.Status == AuthStatus.LoginRequired || auth.BreakerOpen(_s.Clock.Now);
            // Real state (server marks), not the shadow simulation: in shadow mode they can differ on purpose.
            var inside = LastRealMark(_s.Clock.Now) is { } real ? real.Type == EventType.CheckIn : _engine.State.CheckedIn;
            var color = alert ? Icons.Alert : inside ? Icons.In : Icons.Out;
            _tray.Icon = Icons.For(color, _s.Config.DryRun);
            var text = Tooltip();
            _tray.Text = text.Length > 127 ? text[..127] : text;
        }
        catch { }
    }

    TodayWindow? _today;

    void ShowToday()
    {
        if (_today is { IsDisposed: false })
        {
            if (_today.WindowState == FormWindowState.Minimized) _today.WindowState = FormWindowState.Normal;
            _today.Activate();
            _today.Push();
            return;
        }
        if (_serverWeek is null) _ = RefreshTrayFromServerAsync();
        _ = RefreshActivitiesAsync();
        _today = new TodayWindow(Path.Combine(_s.Paths.Root, "webview-ui"), TodayData, TodayActionAsync);
        _today.FormClosed += (_, _) => _today = null;
        _today.Show();
        _today.Activate();
    }

    async Task TodayActionAsync(string action)
    {
        switch (action)
        {
            case "checkin": await ManualAsync(EventType.CheckIn); break;
            case "checkout": await ManualAsync(EventType.CheckOut); break;
            case "refresh": await RefreshServerWeekAsync(_s.Clock.Now); UpdateTray(); break;
            case "log": OpenLog(); break;
            case "login": await OpenLoginAsync(silent: false); break;
            case "resume": new PauseState().Save(_s.Paths); _s.Log.Write("RESUME", "vista de hoy"); UpdateTray(); break;
            case "return-now": await ReturnNowAsync(); break;
            case "checkout-cancel": CancelScheduledCheckOut("vista de hoy"); break;
            case "mode:real" or "mode:shadow":
                SetMode(action == "mode:real", "vista de hoy");
                break;
            case "teams-meetings:on" or "teams-meetings:off":
                _s.Config.Witnesses.TeamsCountMeetings = action.EndsWith(":on");
                _s.Config.Save(_s.Paths);
                _s.Log.Write("SETTINGS", $"reuniones de Teams {(_s.Config.Witnesses.TeamsCountMeetings ? "suman" : "no suman")} a las horas válidas (vista de hoy)");
                UpdateTray();
                break;
            case "settings": OpenSettings(); break;
            default:
                if (action.StartsWith("ts:")) await TimesheetActionAsync(action);
                break;
        }
    }

    /// <summary>Everything the "Hoy" page shows, from the real marks of the server (also in shadow mode).</summary>
    object TodayData()
    {
        var now = _s.Clock.Now;
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        static double Min(DateTimeOffset t) => t.LocalDateTime.TimeOfDay.TotalMinutes;
        var marks = _serverWeek ?? [];
        var day = Timesheet.Build(today, marks, now);
        var target = TimeSpan.FromHours(_s.Config.DailyTargetHours);
        var last = LastRealMark(now);
        var inside = last?.Type == EventType.CheckIn;
        var left = target - day.Worked;
        var todayMarks = marks.Where(m => DateOnly.FromDateTime(m.At.LocalDateTime) == today && m.At <= now).OrderBy(m => m.At).ToList();

        var alerts = new List<object>();
        var auth = AuthState.Load(_s.Paths);
        if (auth.BreakerOpen(now)) alerts.Add(new { kind = "bad", text = $"Pausa anti-bloqueo de la cuenta hasta las {auth.BreakerUntil!.Value.ToLocalTime():HH:mm}." });
        else if (auth.Status == AuthStatus.LoginRequired) alerts.Add(new { kind = "bad", text = "Hace falta iniciar sesión: tus marcas no se pueden enviar ni leer.", action = "login", actionLabel = "Iniciar sesión" });
        var pending = _s.Queue.Pending().Count;
        if (pending > 0) alerts.Add(new { kind = "warn", text = $"{pending} marca(s) esperando para enviarse." });
        var pause = PauseState.Load(_s.Paths);
        if (_s.State.Load().ScheduledCheckOutAt is { } outAt)
            alerts.Add(new { kind = "info", text = $"Tu salida se marca sola a las {outAt.ToLocalTime():HH:mm}, aunque sigas en una reunión.", action = "checkout-cancel", actionLabel = "Cancelar" });
        if (pause is { CheckInAtEnd: true, Until: { } back })
            alerts.Add(new { kind = "info", text = $"Saliste ({pause.Reason}). Tu entrada se marca sola a las {back.ToLocalTime():HH:mm}.", action = "return-now", actionLabel = "Volver ahora" });
        else if (pause.Active(now)) alerts.Add(new { kind = "warn", text = $"Automatización en pausa hasta las {pause.Until!.Value.ToLocalTime():HH:mm}.", action = "resume", actionLabel = "Reanudar" });
        foreach (var w in day.Warnings) alerts.Add(new { kind = "warn", text = w });

        var monday = Timesheet.Monday(today);
        var weekDays = Enumerable.Range(0, 7).Select(i => monday.AddDays(i)).Select(d => new
        {
            day = d,
            minutes = Timesheet.Build(d, marks, now).Worked.TotalMinutes,
            teams = _teams.Day(d, now, _s.Config.Witnesses.TeamsCompanyAccount, _s.Config.Witnesses.TeamsCountMeetings) is { Spans.Count: > 0 } t ? t.Valid.TotalMinutes : (double?)null,
        }).Where(x => x.day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) || x.minutes > 0 || x.day == today).ToList();

        string? stateText = last is null ? "Sin marcas" : $"{(inside ? "Dentro" : "Fuera")} desde {(DateOnly.FromDateTime(last.At.LocalDateTime) == today ? "" : Spanish.Short(last.At.LocalDateTime.DayOfWeek).ToLowerInvariant() + " ")}{last.At.ToLocalTime():HH:mm}";
        var open = day.Intervals.LastOrDefault(i => i.Provisional);
        var account = _s.Config.Witnesses.TeamsCompanyAccount;
        var teamsDay = _teams.Day(today, now, account, _s.Config.Witnesses.TeamsCountMeetings);
        var midnight = today.ToDateTime(TimeOnly.MinValue);
        double DayMin(DateTimeOffset t) => (t.LocalDateTime - midnight).TotalMinutes;
        var teams = teamsDay.Spans.Count == 0 ? null : new
        {
            valid = teamsDay.Valid.TotalMinutes,
            meetings = teamsDay.Meetings.TotalMinutes,
            countMeetings = teamsDay.CountMeetings,
            backed = teamsDay.ValidWithin(day.Intervals.Select(i => (i.Start, i.End))).TotalMinutes,
            totals = new[] { TeamsCategory.Available, TeamsCategory.Busy, TeamsCategory.Away, TeamsCategory.Offline }
                .Select(c => new { cat = c.ToString().ToLowerInvariant(), label = TeamsPresenceLog.Label(c), minutes = teamsDay.Of(c).TotalMinutes, valid = teamsDay.IsValid(c) }),
            spans = teamsDay.Spans.Select(s => new { start = DayMin(s.Start), end = DayMin(s.End), cat = s.Category.ToString().ToLowerInvariant(), label = TeamsPresenceLog.Label(s.Category) }),
            accounts = _teams.CurrentAccounts(now).Select(a => $"{a.Slot}: {TeamsPresenceLog.Label(TeamsPresenceLog.Categorize(a.Availability))}"),
            account = account == 0 ? "todas las cuentas combinadas" : $"cuenta {account}",
        };

        return new
        {
            loaded = _serverWeek is not null,
            date = Spanish.LongDate(today),
            shadow = _s.Config.DryRun,
            inside,
            stateText,
            workday = _s.Calendar.IsWorkDay(today),
            nowMin = Min(now),
            worked = day.Worked.TotalMinutes,
            target = target.TotalMinutes,
            left = left.TotalMinutes,
            extra = -left.TotalMinutes,
            leaveAt = inside && left > TimeSpan.Zero ? $"{now.Add(left).ToLocalTime():HH:mm}" : null,
            goalAt = inside && left > TimeSpan.Zero ? Min(now.Add(left)) : (double?)null,
            reachedAt = left <= TimeSpan.Zero ? $"{(day.Provisional ? now : day.LastOut!.Value).Add(left).ToLocalTime():HH:mm}" : null,
            pauses = day.Pauses.TotalMinutes,
            firstIn = day.FirstIn is { } f ? $"{f.ToLocalTime():HH:mm}" : null,
            openSpan = open is null ? 0 : (open.End - open.Start).TotalMinutes,
            intervals = day.Intervals.Select(i => new { start = Min(i.Start), end = Min(i.End), open = i.Provisional }),
            marks = todayMarks.Select((m, i) => new
            {
                type = m.Type == EventType.CheckIn ? "in" : "out",
                time = $"{m.At.ToLocalTime():HH:mm}",
                min = Min(m.At),
                span = m.Type == EventType.CheckOut && i > 0 && todayMarks[i - 1].Type == EventType.CheckIn ? (m.At - todayMarks[i - 1].At).TotalMinutes : 0,
            }),
            week = weekDays.Select(x => new { label = Spanish.Short(x.day.DayOfWeek), x.minutes, x.teams, today = x.day == today, workday = _s.Calendar.IsWorkDay(x.day) }),
            weekTotal = weekDays.Sum(x => x.minutes),
            weekTeams = weekDays.Any(x => x.teams is not null) ? weekDays.Sum(x => x.teams ?? 0) : (double?)null,
            weekTarget = _s.Config.WeeklyTargetHours * 60,
            shadowWorked = _s.Config.DryRun ? Timesheet.Build(today, _s.Reports.LocalMarks(shadow: true), now).Worked.TotalMinutes : (double?)null,
            teams,
            alerts,
            timesheet = TimesheetData(now),
            weekView = WeekData(now),
            openTab = TakeOpenTab(),
        };
    }

    string? TakeOpenTab()
    {
        var tab = _openTab;
        _openTab = null;
        return tab;
    }

    SettingsWindow? _settings;

    void OpenSettings()
    {
        if (_settings is { IsDisposed: false })
        {
            _settings.Activate();
            return;
        }
        _settings = new SettingsWindow(_s, () => _ui.Post(_ => Reload(), null));
        _settings.Show();
    }

    void OpenLog()
    {
        var file = _s.Log.FileFor(DateOnly.FromDateTime(_s.Clock.Now.LocalDateTime));
        if (File.Exists(file)) Process.Start(new ProcessStartInfo("notepad.exe", $"\"{file}\"") { UseShellExecute = false });
    }

    void WriteHeartbeat(DateTimeOffset now, bool cleanExit, string? mode = null)
    {
        _lastHeartbeat = now;
        try
        {
            new Heartbeat
            {
                Pid = Environment.ProcessId, At = now, LastInputAt = now - Native.IdleTime(), CheckedIn = _engine.State.CheckedIn,
                CleanExit = cleanExit, Version = HttpFactory.UserAgent, Mode = mode ?? (_s.Config.DryRun ? "shadow" : "real"),
            }.Save(_s.Paths);
        }
        catch (Exception ex) { _s.Log.Error("HEARTBEAT_FAIL", ex); }
    }

    void LogWitnesses(DateTimeOffset now, TimeSpan idle)
    {
        _lastWitnessLog = now;
        try
        {
            DurableFile.AppendLine(_s.Paths.Witness, System.Text.Json.JsonSerializer.Serialize(new WitnessSample
            {
                At = now, CheckedIn = _engine.State.CheckedIn, IdleSeconds = Math.Round(idle.TotalSeconds),
                Votes = _votes.Select(v => v.Witness).ToList(), Status = _witnessStatus, Shadow = _s.Config.DryRun,
            }, Json.Data));
        }
        catch { }
    }

    string Shadow() => _s.Config.DryRun ? " [modo sombra: no se enviará]" : "";

    void Exit()
    {
        if (MessageBox.Show("Si cerrás Ponctuel no se marca nada automáticamente (el watchdog no lo vuelve a abrir hasta el próximo inicio de sesión, pero te lo recuerda).\n\n¿Cerrar igual? Para una pausa usá \"Pausar automatización\".",
                "Ponctuel", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        _s.Log.Write("AGENT_STOP", "cerrado por el usuario desde la bandeja");
        WriteHeartbeat(_s.Clock.Now, cleanExit: true, mode: "stopped");
        Shutdown();
    }

    void Shutdown()
    {
        _closing = true;
        _stop.Cancel();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _pipe.Dispose();
        _power.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }
}
