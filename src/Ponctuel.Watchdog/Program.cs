// ponctuel-watchdog: run by Task Scheduler every 5 minutes (plan §3.2, §9 item 6, §9.1.3).
// Deliberately minimal: no WebView2, no witnesses, so whatever took the agent down does not take this down too.
using System.Diagnostics;
using Ponctuel.Core;

var paths = new PonctuelPaths();
var log = new ForensicLog(paths, "watchdog");
var config = PonctuelConfig.Load(paths, log);
var notifier = new Notifier(log);
var state = WatchdogState.Load(paths);
var now = DateTimeOffset.Now;
var agentExe = Path.Combine(AppContext.BaseDirectory, "ponctuel-agent.exe");
var stale = TimeSpan.FromMinutes(config.HeartbeatStaleMinutes);
var bootTime = now - TimeSpan.FromMilliseconds(Environment.TickCount64);

bool Healthy()
{
    var hb = Heartbeat.Load(paths);
    return AgentPipe.AgentRunning() && hb is not null && DateTimeOffset.Now - hb.At < stale;
}

using var single = new Mutex(false, @"Local\Ponctuel.Watchdog." + Environment.UserName, out var first);
if (!first) return 0;

var beat = Heartbeat.Load(paths);
if (beat is { Mode: "stopped" } && beat.At > bootTime && !AgentPipe.AgentRunning())
{
    // Closed on purpose from the tray: do not resurrect it, but do not stay silent either.
    if (state.LastAlert is null || now - state.LastAlert >= TimeSpan.FromMinutes(config.LoginReminderMinutes))
    {
        notifier.Show("watchdog", "Ponctuel está detenido",
            "Lo cerraste desde la bandeja: no se marca nada automáticamente.", persistent: false, silent: false,
            new ToastButton("Iniciar", "ponctuel://status"));
        state.LastAlert = now;
        state.Save(paths);
    }
    return 0;
}

if (Healthy())
{
    if (state.Failures > 0)
    {
        if (state.Failures >= config.WatchdogAlertAfterFailures)
        {
            notifier.Remove("watchdog");
            notifier.Show("watchdog-ok", "✅ Ponctuel funcionando de nuevo", "El agente volvió a correr.");
        }
        log.Write("WATCHDOG_OK", $"agente sano tras {state.Failures} fallo(s)");
        state = new WatchdogState();
        state.Save(paths);
    }
    return 0;
}

// Possibly just resumed from sleep: give the agent a chance to beat before calling it hung.
if (AgentPipe.AgentRunning())
{
    Thread.Sleep(TimeSpan.FromSeconds(45));
    if (Healthy()) return 0;
    foreach (var p in Process.GetProcessesByName("ponctuel-agent"))
    {
        try
        {
            log.Write("AGENT_HUNG", $"pid {p.Id} sin latido hace más de {config.HeartbeatStaleMinutes} min: se reinicia");
            p.Kill(entireProcessTree: true);
            p.WaitForExit(10_000);
        }
        catch (Exception ex) { log.Error("AGENT_KILL_FAIL", ex); }
    }
}

state.LastAttempt = now;
string? error = null;
if (!File.Exists(agentExe))
{
    error = $"no existe {agentExe} (¿cuarentena del antivirus o instalación a medias?)";
}
else
{
    try
    {
        Process.Start(new ProcessStartInfo(agentExe) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (DateTime.UtcNow < deadline && !Healthy()) Thread.Sleep(2000);
        if (!Healthy()) error = "el agente arrancó pero no dio señales de vida en 40 s";
    }
    catch (Exception ex) { error = $"no se pudo iniciar: {ex.Message}"; }
}

if (error is null)
{
    log.Write("AGENT_REVIVED", $"agente levantado{(state.Failures > 0 ? $" tras {state.Failures} fallo(s)" : "")}");
    if (state.Failures >= config.WatchdogAlertAfterFailures)
    {
        notifier.Remove("watchdog");
        notifier.Show("watchdog-ok", "✅ Ponctuel funcionando de nuevo", "El watchdog volvió a levantar el agente.");
    }
    new WatchdogState().Save(paths);
    return 0;
}

state.Failures++;
state.LastError = error;
log.Write("WATCHDOG_FAIL", $"intento {state.Failures}: {error}");
if (state.Failures >= config.WatchdogAlertAfterFailures &&
    (state.LastAlert is null || now - state.LastAlert >= TimeSpan.FromMinutes(config.LoginReminderMinutes)))
{
    var cli = Path.Combine(AppContext.BaseDirectory, "ponctuel.exe");
    var body = File.Exists(cli)
        ? "Marcá con \"ponctuel in\" o el portal. " + error
        : "Tampoco está el CLI: marcá desde el portal web. " + error;
    notifier.Show("watchdog", "🛑 Ponctuel no está corriendo", body, persistent: true, silent: false,
        new ToastButton("Abrir portal", config.PortalUrl));
    state.LastAlert = now;
}
state.Save(paths);
return 1;
