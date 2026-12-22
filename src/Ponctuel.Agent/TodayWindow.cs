using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace Ponctuel.Agent;

/// <summary>
/// "Hoy": the day at a glance (how much is left above all), rendered in WebView2. The page is static; the agent pushes the
/// data as JSON every 30 s and after each action, so it stays live while open. Opens next to the tray like a flyout.
/// </summary>
sealed class TodayWindow : Form
{
    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    readonly Func<object> _data;
    readonly Func<string, Task> _action;
    readonly string _userData;
    readonly System.Windows.Forms.Timer _timer = new() { Interval = 30_000 };
    bool _ready;

    public TodayWindow(string userDataFolder, Func<object> data, Func<string, Task> action)
    {
        _userData = userDataFolder;
        _data = data;
        _action = action;
        Text = "Ponctuel — Hoy";
        Icon = Icons.For(Icons.In, false);
        var dark = IsDarkTheme();
        BackColor = dark ? Color.FromArgb(0x1b, 0x1b, 0x1f) : Color.FromArgb(0xf6, 0xf6, 0xf4);
        _web.DefaultBackgroundColor = BackColor;
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(800, area.Width - 24), Math.Min(600, area.Height - 24));
        MinimumSize = new Size(560, 300);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        Controls.Add(_web);
        HandleCreated += (_, _) => DarkTitleBar(Handle, dark);
        Load += async (_, _) => await InitAsync();
        _timer.Tick += (_, _) => Push();
        FormClosed += (_, _) => _timer.Dispose();
    }

    async Task InitAsync()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, _userData);
            await _web.EnsureCoreWebView2Async(env);
            var settings = _web.CoreWebView2.Settings;
            settings.AreDevToolsEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            _web.CoreWebView2.WebMessageReceived += async (_, e) =>
            {
                var message = e.TryGetWebMessageAsString();
                if (message == "close") { Close(); return; }
                if (message.StartsWith("size:") && int.TryParse(message[5..], out var height)) { FitHeight(height); return; }
                await _action(message);
                Push();
            };
            _web.CoreWebView2.NavigationCompleted += (_, _) =>
            {
                _ready = true;
                Push();
            };
            _web.NavigateToString(Html);
            _timer.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"No se pudo abrir la vista de hoy (WebView2): {ex.Message}", "Ponctuel", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            Close();
        }
    }

    /// <summary>The page reports its content height: the window takes exactly that, so everything is visible without scrolling.</summary>
    void FitHeight(int cssHeight)
    {
        var area = Screen.FromControl(this).WorkingArea;
        var scale = DeviceDpi / 96.0;
        var chrome = Height - ClientSize.Height;
        var wanted = Math.Min((int)Math.Ceiling(cssHeight * scale) + chrome, area.Height - 24);
        if (Math.Abs(wanted - Height) < 2) return;
        Height = wanted;
        if (Bottom > area.Bottom - 12) Top = Math.Max(area.Top + 12, area.Bottom - Height - 12);
    }

    /// <summary>Re-renders with fresh data (no-op until the page has loaded).</summary>
    public void Push()
    {
        if (!_ready || IsDisposed) return;
        try { _ = _web.ExecuteScriptAsync($"render({JsonSerializer.Serialize(_data(), JsonOptions)})"); }
        catch { }
    }

    static bool IsDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch { return false; }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    static void DarkTitleBar(IntPtr hwnd, bool dark)
    {
        try
        {
            var on = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
        }
        catch { }
    }

    const string Html = """
<!doctype html>
<html lang="es">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Ponctuel</title>
<style>
:root {
  --bg: #f6f6f4; --card: #ffffff; --ink: #1c1c1e; --muted: #5f5f66; --faint: #8a8a90; --line: #e7e7e3; --soft: #f3f3f0;
  --track: #ececea; --work: #1f9d55; --work-ink: #17663a; --work-soft: #eef8f2; --open: #34b56f; --accent: #2457d6; --on-accent: #ffffff;
  --warn: #8a5200; --warn-soft: #fff3dc; --warn-line: #f0b04c; --bad: #c62828; --bad-soft: #fde7e7;
  --teams: #6264a7; --teams-ink: #4a4c8f; --teams-soft: #efeffa; --ts: #d97706; --ts-soft: #fbbf6a;
  --t-available: #5b9f00; --t-busy: #c4314b; --t-away: #e0a100; --t-offline: #a3a3a9;
}
@media (prefers-color-scheme: dark) {
  :root {
    --bg: #1b1b1f; --card: #26262b; --ink: #f2f2f4; --muted: #a8a8af; --faint: #85858c; --line: #34343a; --soft: #2f2f35;
    --track: #34343a; --work: #3ccf7e; --work-ink: #6fe3a4; --work-soft: #1f3a2b; --open: #5fe09a; --accent: #7aa2ff; --on-accent: #0d1530;
    --warn: #f0b04c; --warn-soft: #3a2e17; --warn-line: #8a6420; --bad: #ff7b7b; --bad-soft: #3d2222;
    --teams: #9ea2ff; --teams-ink: #b9bcff; --teams-soft: #2a2b45; --ts: #f0a03c; --ts-soft: #8a5a1c;
    --t-available: #92c353; --t-busy: #e5677e; --t-away: #f8c13a; --t-offline: #6e6e75;
  }
}
* { box-sizing: border-box; }
html, body { margin: 0; background: var(--bg); color: var(--ink); }
body { font: 14px/1.4 "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif; padding: 14px 16px; }
.tnum { font-variant-numeric: tabular-nums; }
header { display: flex; align-items: center; justify-content: space-between; gap: 8px; margin-bottom: 10px; }
header h1 { margin: 0; font-size: 16px; font-weight: 700; }
.date { font-size: 13px; color: var(--muted); margin-left: 10px; }
.state { display: inline-flex; align-items: center; gap: 7px; font-size: 13px; font-weight: 600; padding: 5px 12px; border-radius: 999px; background: var(--card); border: 1px solid var(--line); }
.dot { width: 8px; height: 8px; border-radius: 50%; background: var(--faint); }
.state.in .dot { background: var(--work); box-shadow: 0 0 0 3px var(--work-soft); }
.badge { font-size: 11px; font-weight: 700; color: var(--muted); border: 1px solid var(--line); border-radius: 6px; padding: 1px 6px; }
.card { background: var(--card); border: 1px solid var(--line); border-radius: 14px; padding: 14px; }
.stack { display: flex; flex-direction: column; gap: 12px; }
.grid2 { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; }
@media (max-width: 640px) { .grid2 { grid-template-columns: 1fr; } }
h2 { font-size: 12px; font-weight: 700; color: var(--muted); text-transform: uppercase; letter-spacing: .06em; margin: 0 0 10px; }
h3 { margin: 0; font-size: 16px; font-weight: 700; }
.sub { font-size: 12px; color: var(--muted); }
.alert { display: flex; gap: 10px; align-items: center; border-radius: 10px; padding: 8px 12px; font-size: 13px; }
.alert.info { background: var(--work-soft); }
.alert.warn { background: var(--warn-soft); color: var(--warn); }
.alert.bad { background: var(--bad-soft); color: var(--bad); }
.alert button { margin-left: auto; }
/* hero */
.hero { display: flex; flex-direction: column; gap: 14px; padding: 18px 20px; border-radius: 16px; }
.hero-top { display: flex; align-items: flex-end; justify-content: space-between; gap: 16px; flex-wrap: wrap; }
.hero .label { font-size: 13px; color: var(--muted); }
.hero .big { font-size: 48px; font-weight: 700; letter-spacing: -.02em; line-height: 1.05; }
.hero.done .big { color: var(--work); }
.hero .note { font-size: 13px; color: var(--muted); }
.hero .note b { color: var(--ink); }
.tiles { display: grid; grid-template-columns: repeat(3, minmax(0, 1fr)); gap: 8px; min-width: 340px; }
.tile { border-radius: 12px; padding: 10px 12px; background: var(--soft); }
.tile span { display: block; font-size: 12px; font-weight: 600; color: var(--muted); }
.tile b { font-size: 22px; font-weight: 700; }
.tile.p { background: var(--work-soft); } .tile.p span { color: var(--work-ink); }
.tile.t { background: var(--teams-soft); } .tile.t span { color: var(--teams-ink); }
.meter { display: grid; grid-template-columns: 70px 1fr 44px; align-items: center; gap: 10px; font-size: 12px; color: var(--muted); }
.meter .bar { position: relative; height: 12px; background: var(--track); border-radius: 6px; overflow: hidden; }
.meter .bar i { position: absolute; left: 0; top: 0; bottom: 0; border-radius: 6px; }
.meter span:last-child { text-align: right; }
.compact { display: flex; align-items: center; gap: 18px; flex-wrap: wrap; padding: 12px 16px; }
.compact .big { font-size: 24px; font-weight: 700; }
.compact .bar { flex: 1; min-width: 140px; position: relative; height: 10px; background: var(--track); border-radius: 5px; overflow: hidden; }
.compact .bar i { position: absolute; left: 0; top: 0; bottom: 0; background: var(--work); border-radius: 5px; }
/* tabs */
nav { display: flex; gap: 4px; border-bottom: 1px solid var(--line); padding-bottom: 6px; }
.tab { display: flex; align-items: center; gap: 6px; padding: 0 14px; min-height: 44px; border-radius: 10px; font: inherit; font-size: 14px; font-weight: 600; color: var(--muted); background: transparent; border: 1px solid transparent; cursor: pointer; }
.tab:hover { background: var(--track); color: var(--ink); }
.tab[aria-selected="true"] { background: var(--card); color: var(--ink); border-color: var(--line); }
.pill { font-size: 11px; font-weight: 700; border-radius: 999px; padding: 2px 8px; color: var(--warn); background: var(--warn-soft); }
.pill.ok { color: var(--work-ink); background: var(--work-soft); }
/* day */
.timeline { position: relative; height: 26px; background: var(--track); border-radius: 8px; overflow: hidden; }
.seg { position: absolute; top: 0; bottom: 0; background: var(--work); border-radius: 6px; }
.seg.open { background: repeating-linear-gradient(-45deg, var(--open) 0 6px, var(--work) 6px 12px); }
.now { position: absolute; top: -2px; bottom: -2px; width: 2px; background: var(--ink); }
.goal { position: absolute; top: 0; bottom: 0; border-left: 2px dashed var(--accent); }
.ticks { position: relative; height: 16px; margin-top: 4px; font-size: 11px; color: var(--faint); }
.ticks span { position: absolute; transform: translateX(-50%); }
.marks { list-style: none; margin: 10px 0 0; padding: 0; font-size: 13px; }
.marks li { display: flex; align-items: center; gap: 10px; padding: 6px 0; border-top: 1px solid var(--line); }
.marks li:first-child { border-top: 0; }
.marks .t { font-weight: 700; width: 44px; }
.marks .k { flex: 1; }
.marks .d { color: var(--muted); }
.marks li.pause { color: var(--muted); font-size: 12px; padding: 0 0 4px 54px; border-top: 0; }
.mk { width: 9px; height: 9px; border-radius: 50%; background: var(--work); flex: none; }
.mk.out { background: transparent; border: 2px solid var(--faint); }
/* teams */
.lane { display: grid; grid-template-columns: 62px 1fr; align-items: center; gap: 8px; margin-bottom: 6px; }
.lane > span { font-size: 11px; color: var(--muted); }
.track { position: relative; height: 14px; background: var(--track); border-radius: 5px; overflow: hidden; }
.track .s { position: absolute; top: 0; bottom: 0; }
.s.work { background: var(--work); }
.s.available, i.available { background: var(--t-available); }
.s.busy, i.busy { background: var(--t-busy); }
.s.away, i.away { background: var(--t-away); }
.s.offline, i.offline { background: var(--t-offline); }
.lanes .ticks { margin-left: 70px; }
.chips { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 6px 14px; font-size: 12px; margin-top: 10px; color: var(--muted); }
.chips div { display: flex; align-items: center; gap: 6px; }
.chips i { width: 10px; height: 10px; border-radius: 3px; flex: none; }
.chips b { margin-left: auto; color: var(--ink); }
.check { display: flex; align-items: center; gap: 8px; margin-top: 12px; padding-top: 10px; border-top: 1px solid var(--line); font-size: 13px; min-height: 32px; cursor: pointer; }
.check input { accent-color: var(--teams); width: 16px; height: 16px; margin: 0; }
/* buttons & fields */
button { font: inherit; font-size: 13px; font-weight: 600; border-radius: 10px; padding: 0 16px; min-height: 44px; border: 1px solid var(--line); background: var(--card); color: var(--ink); cursor: pointer; }
button:hover:not(:disabled) { filter: brightness(.97); }
button:disabled { opacity: .5; cursor: default; }
button:focus-visible, .tab:focus-visible, .f:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
button.primary { background: var(--accent); border-color: var(--accent); color: var(--on-accent); }
button.ghost { background: transparent; border-color: transparent; color: var(--muted); }
button.small { min-height: 34px; padding: 0 12px; font-size: 12px; }
button.icon { min-height: 36px; padding: 0 10px; }
.f { font: inherit; font-size: 13px; color: var(--ink); background: var(--card); border: 1px solid var(--line); border-radius: 8px; min-height: 36px; padding: 0 8px; width: 100%; }
.f.n { width: 44px; padding: 0 2px; text-align: center; }
.row { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.spacer { flex: 1; }
.foot { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.foot .sub { margin-left: auto; }
/* timesheet */
.day { display: flex; flex-direction: column; align-items: center; justify-content: center; gap: 2px; min-width: 76px; min-height: 56px; padding: 4px 8px; border-radius: 12px; font-size: 12px; color: var(--muted); font-weight: 400; }
.day b { font-size: 13px; }
.day.ok b { color: var(--work-ink); }
.day.miss { border-color: var(--warn-line); background: var(--warn-soft); color: var(--warn); }
.day.sel { border: 2px solid var(--accent); color: var(--ink); }
.day.off { color: var(--faint); }
.sep { width: 1px; height: 40px; background: var(--line); margin: 0 4px; }
.t { width: 100%; border-collapse: separate; border-spacing: 0; font-size: 13px; }
.t th, .t td { padding: 7px 5px; border-bottom: 1px solid var(--line); text-align: left; vertical-align: middle; }
.t thead th { font-size: 11px; font-weight: 700; color: var(--muted); text-transform: uppercase; letter-spacing: .05em; }
.t tfoot td { border-bottom: 0; font-weight: 700; }
.t tbody tr:last-child td, .t tbody tr:last-child th { border-bottom: 0; }
.hm { display: flex; align-items: center; gap: 3px; }
.okc { color: var(--work-ink); } .warnc { color: var(--warn); }
.sr { position: absolute; left: -9999px; }
.empty { color: var(--muted); font-size: 13px; padding: 10px 0; }
.spin { display: inline-block; width: 12px; height: 12px; border: 2px solid var(--line); border-top-color: var(--accent); border-radius: 50%; animation: r 1s linear infinite; vertical-align: -2px; margin-right: 6px; }
@keyframes r { to { transform: rotate(360deg); } }
@media (prefers-reduced-motion: reduce) { .spin { animation: none; } }
/* week */
.bars { display: grid; gap: 8px; align-items: end; }
.wcol { display: flex; flex-direction: column; align-items: center; gap: 6px; }
.wbars { display: flex; gap: 4px; }
.wbar { position: relative; width: 18px; height: 110px; background: var(--track); border-radius: 6px; overflow: hidden; }
.wbar i { position: absolute; left: 0; right: 0; bottom: 0; border-radius: 6px; }
.wbar .tgt { position: absolute; left: 0; right: 0; border-top: 2px dashed var(--accent); opacity: .7; }
.wcol .lbl { font-size: 12px; color: var(--muted); }
.wcol.today .lbl { color: var(--ink); font-weight: 700; }
.legend { display: flex; gap: 16px; flex-wrap: wrap; font-size: 12px; color: var(--muted); }
.legend span { display: flex; align-items: center; gap: 6px; }
.legend i { width: 10px; height: 10px; border-radius: 3px; }
.past { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; background: var(--card); border: 1px solid var(--line); border-radius: 12px; padding: 8px 8px 8px 14px; font-size: 13px; }
.past.miss { border-color: var(--warn-line); }
.loading { color: var(--muted); text-align: center; padding: 50px 0; }
</style>
</head>
<body>
<div id="top"></div>
<div id="body"><div class="loading">Cargando…</div></div>
<script>
const $ = (s) => document.querySelector(s);
const post = (m) => window.chrome.webview.postMessage(m);
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
function dur(min) { min = Math.max(0, Math.round(min)); const h = Math.floor(min / 60), m = min % 60; return h ? `${h}h${String(m).padStart(2, '0')}` : `${m} min`; }
function hhmm(min) { min = Math.round(min); return `${String(Math.floor(min / 60) % 24).padStart(2, '0')}:${String(min % 60).padStart(2, '0')}`; }
const CAT_LABELS = { work: 'Work', meeting: 'Meeting', training: 'Training', pto: 'PTO', holiday: 'Holiday', other: 'Other' };
const catLabel = (c) => CAT_LABELS[String(c).toLowerCase()] || (c ? String(c)[0].toUpperCase() + String(c).slice(1) : '');
const pct = (a, b) => `${b > 0 ? Math.max(0, Math.min(100, (a / b) * 100)) : 0}%`;
const ICON_DEL = '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path d="M4 7h16M9 7V4h6v3M6 7l1 13h10l1-13"/></svg>';
const ICON_EDIT = '<svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path d="M4 20h4L19 9l-4-4L4 16z"/></svg>';

let D = null;            // last data from the agent
let tab = 'hoy';
let pendingMark = null;  // open "¿Seguro?" for check-in/out
let ed = null;           // timesheet editor: { date, rows, deleted, dirty, saved }
let confirmDel = null;   // id of a saved row waiting for "¿Eliminar?"

// ---------------- top: always visible ----------------
function teamsValid(d) { return d.teams ? d.teams.valid : null; }
function heroText(d) {
  const done = d.left <= 0;
  if (!d.workday && !d.intervals.length) return { label: 'Hoy no es día laboral', big: '—', note: 'No hay nada que completar hoy.', done: false };
  if (done) return { label: 'Jornada completa', big: d.extra > 0 ? `+${dur(d.extra)}` : '¡Listo!', note: `Llegaste a las <b>${dur(d.target)}</b> a las <b>${esc(d.reachedAt)}</b>.` + (d.inside ? ' Ya puedes marcar tu salida.' : ''), done: true };
  return { label: 'Te falta trabajar', big: dur(d.left), done: false,
    note: d.inside && d.leaveAt ? `Si sigues sin pausas, completas las ${dur(d.target)} a las <b>${esc(d.leaveAt)}</b>.`
        : d.intervals.length ? `Estás fuera. Llevas <b>${dur(d.worked)}</b> de ${dur(d.target)}.` : 'Todavía no marcaste entrada hoy.' };
}
function hero(d) {
  const h = heroText(d), tv = teamsValid(d);
  const unbacked = d.teams && d.worked > 0 ? d.worked - d.teams.backed : 0;
  return `<section class="card hero ${h.done ? 'done' : ''}" aria-label="Resumen del día">
    <div class="hero-top">
      <div><div class="label">${h.label}</div><div class="big tnum">${h.big}</div><div class="note">${h.note}</div></div>
      <div class="tiles">
        <div class="tile p"><span>Ponctuel</span><b class="tnum">${dur(d.worked)}</b></div>
        <div class="tile t"><span>Teams válido</span><b class="tnum">${tv != null ? dur(tv) : '—'}</b></div>
        <div class="tile"><span>Objetivo</span><b class="tnum">${dur(d.target)}</b></div>
      </div>
    </div>
    <div class="stack" style="gap:6px">
      <div class="meter"><span>Ponctuel</span><div class="bar"><i style="width:${pct(d.worked, d.target)};background:var(--work)"></i></div><span class="tnum">${Math.round(d.target ? d.worked / d.target * 100 : 0)}%</span></div>
      ${tv != null ? `<div class="meter"><span>Teams</span><div class="bar"><i style="width:${pct(tv, d.target)};background:var(--teams)"></i></div><span class="tnum">${Math.round(d.target ? tv / d.target * 100 : 0)}%</span></div>` : ''}
      ${unbacked > 15 ? `<div class="alert warn" style="padding:6px 10px;font-size:12px">${dur(unbacked)} marcados en Ponctuel sin tiempo válido en Teams</div>` : ''}
      ${d.shadowWorked != null ? `<div class="sub">Modo sombra: el agente habría registrado <b>${dur(d.shadowWorked)}</b> hoy.</div>` : ''}
    </div></section>`;
}
function compact(d) {
  const h = heroText(d), tv = teamsValid(d);
  return `<section class="card compact" aria-label="Resumen del día">
    <div><span class="sub">${h.done ? 'Jornada completa' : 'Te falta'}</span> <b class="big tnum">${h.big}</b></div>
    <span class="sub"><b style="color:var(--work-ink)">Ponctuel ${dur(d.worked)}</b>${tv != null ? ` · <b style="color:var(--teams-ink)">Teams ${dur(tv)}</b>` : ''} · objetivo ${dur(d.target)}</span>
    <div class="bar"><i style="width:${pct(d.worked, d.target)}"></i></div></section>`;
}
function tabsBar(d) {
  const ts = d.timesheet || {};
  const n = ts.enabled ? ts.pendingCount : 0;
  const t = (id, label, extra = '') => `<button class="tab" role="tab" aria-selected="${tab === id}" onclick="setTab('${id}')">${label}${extra}</button>`;
  return `<nav role="tablist" aria-label="Secciones">${t('hoy', 'Hoy')}${ts.enabled ? t('timesheet', 'Timesheet', n ? ` <span class="pill">${n} día${n > 1 ? 's' : ''} pendiente${n > 1 ? 's' : ''}</span>` : '') : ''}${t('semana', 'Semana')}</nav>`;
}
function alerts(d) {
  if (!d.alerts.length) return '';
  return `<div class="stack" style="gap:8px">${d.alerts.map(a => `<div class="alert ${a.kind}"><span>${esc(a.text)}</span>${a.action ? `<button class="small" onclick="post('${a.action}')">${esc(a.actionLabel)}</button>` : ''}</div>`).join('')}</div>`;
}
function renderTop(d) {
  $('#top').innerHTML = `<header><div><h1 style="display:inline">Ponctuel</h1><span class="date">${esc(d.date)}</span></div>
      <div class="state ${d.inside ? 'in' : ''}"><span class="dot"></span>${esc(d.stateText)}${d.shadow ? ' <span class="badge">SOMBRA</span>' : ''}</div></header>
    <div class="stack" style="margin-bottom:12px">${alerts(d)}${tab === 'hoy' ? hero(d) : compact(d)}${tabsBar(d)}</div>`;
}
function setTab(t) { tab = t; confirmDel = null; render(D, true); }

// ---------------- Hoy ----------------
function timeline(d) {
  if (!d.intervals.length) return `<section class="card"><h2>Tu día</h2><div class="empty">Sin marcas hoy.</div></section>`;
  const first = d.intervals[0].start;
  const lastEnd = Math.max(...d.intervals.map(i => i.end), d.goalAt ?? 0, d.nowMin);
  let a = Math.floor(Math.min(first, d.nowMin) / 60) * 60, b = Math.ceil(lastEnd / 60) * 60;
  if (b - a < 8 * 60) b = a + 8 * 60;
  const x = (m) => `${((m - a) / (b - a)) * 100}%`, w = (s, e) => `${((e - s) / (b - a)) * 100}%`;
  const step = (b - a) > 12 * 60 ? 180 : 120;
  let ticks = '';
  for (let t = a; t <= b; t += step) ticks += `<span style="left:${x(t)}">${hhmm(t)}</span>`;
  const segs = d.intervals.map(i => `<div class="seg ${i.open ? 'open' : ''}" style="left:${x(i.start)};width:${w(i.start, i.end)}" title="${hhmm(i.start)}–${i.open ? 'ahora' : hhmm(i.end)}"></div>`).join('');
  const goal = d.goalAt != null && d.goalAt <= b ? `<div class="goal" style="left:${x(d.goalAt)}" title="Completas las ${dur(d.target)}"></div>` : '';
  const now = d.nowMin >= a && d.nowMin <= b ? `<div class="now" style="left:${x(d.nowMin)}" title="Ahora"></div>` : '';
  let rows = '';
  d.marks.forEach((m, i) => {
    if (i > 0 && m.type === 'in' && d.marks[i - 1].type === 'out') rows += `<li class="pause">Pausa de ${dur(m.min - d.marks[i - 1].min)}</li>`;
    rows += `<li><span class="mk ${m.type === 'out' ? 'out' : ''}"></span><span class="t tnum">${m.time}</span><span class="k">${m.type === 'in' ? 'Entrada' : 'Salida'}</span><span class="d tnum">${m.span ? dur(m.span) : ''}</span></li>`;
  });
  if (d.inside) rows += `<li><span class="mk"></span><span class="t tnum">${hhmm(d.nowMin)}</span><span class="k">Trabajando ahora</span><span class="d tnum">${dur(d.openSpan)}</span></li>`;
  return `<section class="card"><h2>Tu día</h2><div class="timeline">${segs}${goal}${now}</div><div class="ticks tnum">${ticks}</div><ul class="marks">${rows}</ul></section>`;
}
function teams(d) {
  const t = d.teams;
  if (!t) return `<section class="card"><h2>Teams</h2><div class="empty">Sin datos de Teams hoy.</div></section>`;
  const all = [...t.spans.map(s => s.start), ...d.intervals.map(i => i.start)];
  const ends = [...t.spans.map(s => s.end), ...d.intervals.map(i => i.end), d.nowMin];
  let a = Math.floor(Math.min(...all) / 60) * 60, b = Math.min(1440, Math.ceil(Math.max(...ends) / 60) * 60);
  if (b - a < 4 * 60) b = Math.min(1440, a + 4 * 60);
  const x = (m) => `${((m - a) / (b - a)) * 100}%`, w = (s, e) => `${((e - s) / (b - a)) * 100}%`;
  const step = (b - a) > 12 * 60 ? 240 : (b - a) > 6 * 60 ? 120 : 60;
  let ticks = '';
  for (let m = a; m <= b; m += step) ticks += `<span style="left:${x(m)}">${hhmm(m)}</span>`;
  const work = d.intervals.map(i => `<div class="s work" style="left:${x(i.start)};width:${w(i.start, i.end)}"></div>`).join('');
  const states = t.spans.map(s => `<div class="s ${s.cat}" style="left:${x(s.start)};width:${w(s.start, s.end)}" title="${esc(s.label)} ${hhmm(s.start)}–${hhmm(s.end)} (${dur(s.end - s.start)})"></div>`).join('');
  const chips = t.totals.map(c => `<div><i class="${c.cat}"></i>${esc(c.label)}${c.valid ? '' : ' ✗'}<b class="tnum">${c.minutes ? dur(c.minutes) : '—'}</b></div>`).join('');
  const acc = t.accounts.length > 1 ? `<div class="sub" style="margin-top:8px">Cuentas: ${t.accounts.map(esc).join(' · ')} · se usa: ${esc(t.account)}.</div>` : '';
  return `<section class="card"><h2>Teams</h2>
    <div class="lanes"><div class="lane"><span>Ponctuel</span><div class="track">${work}</div></div>
      <div class="lane"><span>Teams</span><div class="track">${states}</div></div><div class="ticks tnum">${ticks}</div></div>
    <div class="chips">${chips}</div>
    <label class="check"><input type="checkbox" ${t.countMeetings ? 'checked' : ''} onchange="post('teams-meetings:' + (this.checked ? 'on' : 'off'))">Sumar las reuniones como tiempo válido</label>${acc}</section>`;
}
function hoyActions(d) {
  const type = d.inside ? 'checkout' : 'checkin';
  return `<section class="foot">
    ${pendingMark ? `<span>¿Seguro? Se registra con la hora actual.</span><button class="primary small" onclick="doMark()">Sí, marcar</button><button class="small" onclick="pendingMark=null;render(D,true)">No</button>`
      : `<button class="primary" onclick="pendingMark='${type}';render(D,true)">${d.inside ? 'Marcar salida ahora' : 'Marcar entrada ahora'}</button>`}
    <button class="ghost" onclick="post('refresh')">Actualizar</button>
    <button class="ghost" onclick="post('log')">Ver log</button>
    <button class="ghost" onclick="post('${d.shadow ? 'mode:real' : 'mode:shadow'}')">${d.shadow ? 'Activar modo real' : 'Pasar a modo sombra'}</button>
    <span class="sub">Se actualiza solo · Esc cierra</span></section>`;
}
function doMark() { if (pendingMark) post(pendingMark); pendingMark = null; render(D, true); }
function hoyTab(d) { return `<div class="stack"><div class="grid2">${timeline(d)}${teams(d)}</div>${hoyActions(d)}</div>`; }

// ---------------- Timesheet ----------------
function syncEditor(ts) {
  const day = ts.day;
  if (ed && ed.date === day.date && (ed.dirty || ed.saving)) return;   // never rebuild under unsaved edits or mid-save
  const saved = (day.saved || []).length > 0;
  const src = saved ? day.saved : (day.draft ? day.draft.entries : []);
  ed = { date: day.date, saved, dirty: false, deleted: [], rows: src.map(r => ({ ...r })) };
}
function edTotal() { return ed.rows.reduce((s, r) => s + (r.minutes || 0), 0); }
function options(list, value, label) {
  const items = list.some(o => o.v === value) || !value ? list : [{ v: value, t: label || value }, ...list];
  return items.map(o => `<option value="${esc(o.v)}" ${o.v === value ? 'selected' : ''}>${esc(o.t)}</option>`).join('');
}
function editorRows(ts) {
  const projects = ts.projects.map(p => ({ v: p.id, t: p.name }));
  const cats = ts.categories.map(c => ({ v: c, t: catLabel(c) }));
  if (!ed.rows.length) return `<tr><td colspan="5"><div class="empty">Sin registros. Prellénalo con /daily-status o agrega uno.</div></td></tr>`;
  return ed.rows.map((r, i) => `<tr>
    <td><select class="f" aria-label="Proyecto" onchange="setRow(${i},'project',this)">${options(projects, r.projectId, r.projectName)}</select></td>
    <td><select class="f" aria-label="Categoría" onchange="setRow(${i},'category',this.value)">${options(cats, r.category)}</select></td>
    <td><div class="hm"><input class="f n tnum" aria-label="Horas" type="number" min="0" max="24" value="${Math.floor(r.minutes / 60)}" oninput="setTime(${i},this.value,null)"><span>:</span><input class="f n tnum" aria-label="Minutos" type="number" min="0" max="59" step="5" value="${String(r.minutes % 60).padStart(2, '0')}" oninput="setTime(${i},null,this.value)"></div></td>
    <td><input class="f" aria-label="Comentario" value="${esc(r.comment)}" oninput="setRow(${i},'comment',this.value)"></td>
    <td><button class="ghost icon" aria-label="Eliminar registro" onclick="delRow(${i})">${ICON_DEL}</button></td></tr>`).join('');
}
function totalCell(ts) {
  const total = edTotal(), req = ts.day.required;
  return total >= req ? `<span class="okc tnum">${dur(total)} ✓</span>` : `<span class="warnc tnum">${dur(total)}</span>`;
}
function totalNote(ts) {
  const total = edTotal(), req = ts.day.required;
  return total >= req ? `Cumple el mínimo de ${dur(req)}` : `Faltan ${dur(req - total)} para ${dur(req)}`;
}
function updateTotals() {
  const ts = D.timesheet;
  const a = $('#ts-total'), b = $('#ts-note'), s = $('#ts-save');
  if (a) a.innerHTML = totalCell(ts);
  if (b) b.textContent = totalNote(ts);
  if (s) { s.textContent = saveLabel(); s.disabled = !canSave(); }
}
// Deleting every row of a saved day is a change too: the button must stay enabled (2026-12-22).
function canSave() { return !ed.saving && (ed.dirty || !ed.saved) && (ed.rows.length > 0 || ed.deleted.length > 0); }
function saveLabel() {
  const n = ed.rows.filter(r => r.minutes > 0).length, del = ed.deleted.length;
  if (!n && del) return `Eliminar ${del} registro${del === 1 ? '' : 's'}`;
  return ed.saved ? 'Guardar cambios' : `Guardar ${n} registro${n === 1 ? '' : 's'}`;
}
function setRow(i, k, v) {
  const r = ed.rows[i];
  if (k === 'project') { r.projectId = v.value; r.projectName = v.options[v.selectedIndex].text; }
  else r[k] = v;
  ed.dirty = true; updateTotals();
}
function setTime(i, h, m) {
  const r = ed.rows[i];
  const hh = h != null ? Math.max(0, parseInt(h || '0', 10)) : Math.floor(r.minutes / 60);
  const mm = m != null ? Math.max(0, Math.min(59, parseInt(m || '0', 10))) : r.minutes % 60;
  r.minutes = hh * 60 + mm; ed.dirty = true; updateTotals();
}
function addRow() {
  const ts = D.timesheet, p = ts.projects.find(x => x.id === ts.defaultProjectId) || ts.projects[0] || { id: '', name: '' };
  const missing = Math.max(0, ts.day.required - edTotal());
  ed.rows.push({ id: null, projectId: p.id, projectName: p.name, category: ts.defaultCategory, minutes: missing, comment: '' });
  ed.dirty = true; renderBody(true);
}
function delRow(i) { const r = ed.rows.splice(i, 1)[0]; if (r && r.id) ed.deleted.push(r.id); ed.dirty = true; renderBody(true); }
function saveDay() {
  const rows = ed.rows.filter(r => r.minutes > 0);
  if (rows.some(r => !r.comment.trim()) && !confirm('Hay registros sin comentario. ¿Guardar igual?')) return;
  const del = ed.deleted.length;
  if (del && !confirm(`Se ${del === 1 ? 'eliminará 1 registro' : `eliminarán ${del} registros`} del portal. ¿Seguir?`)) return;
  post('ts:save:' + JSON.stringify({ date: ed.date, rows, deleted: ed.deleted }));
  ed.dirty = false; ed.saving = true; ed.savingAt = Date.now(); renderBody(true);
}
function pickDay(date) { if (ed && ed.dirty && !confirm('Tienes cambios sin guardar en este día. ¿Descartarlos?')) return; ed = null; post('ts:day:' + date); }
function regenerate(date) {
  if (ed && (ed.dirty || ed.rows.length) && !confirm('Se reemplaza el borrador con una nueva sugerencia de /daily-status. ¿Seguir?')) return;
  ed = null; post('ts:generate:' + date);
}
function discard(date) { if (!confirm('¿Descartar el borrador de este día?')) return; ed = null; post('ts:discard:' + date); }
function dayStrip(ts) {
  const pend = ts.pending.map(p => `<button class="day miss" onclick="pickDay('${p.date}')"><span>${esc(p.label)}</span><b>Falta</b></button>`).join('');
  const days = ts.strip.map(s => {
    const cls = s.selected ? 'sel' : s.pending ? 'miss' : s.minutes ? 'ok' : (s.future || s.holiday) ? 'off' : '';
    const val = s.minutes ? `${dur(s.minutes)} ✓` : s.draft ? 'Borrador' : s.pending ? 'Falta' : s.holiday ? 'Feriado' : s.future ? '—' : 'Vacío';
    return `<button class="day ${cls}" ${s.future ? 'disabled' : ''} aria-pressed="${s.selected}" onclick="pickDay('${s.date}')"><span>${esc(s.label)}</span><b>${val}</b></button>`;
  }).join('');
  return `<section class="row" aria-label="Elegir día">${pend}${pend ? '<span class="sep"></span>' : ''}${days}
    <label class="row" style="margin-left:auto;gap:6px;font-size:13px;color:var(--muted)">Otro día <input class="f" type="date" value="${ts.day.date}" max="${ts.strip.find(s => s.label.includes('hoy'))?.date ?? ''}" style="width:150px" onchange="if(this.value) pickDay(this.value)"></label></section>`;
}
function timesheetTab(d) {
  const ts = d.timesheet;
  if (!ts || !ts.enabled) return `<section class="card stack"><h3>El timesheet está desactivado</h3><div class="sub">No se prellena ni aparece en las notificaciones.</div><div><button class="primary" onclick="post('ts:enable:on')">Activar timesheet</button></div></section>`;
  const day = ts.day;
  syncEditor(ts);
  let state, subtitle;
  if (day.generating) { state = 'generando…'; subtitle = '<span class="spin"></span>Preparando la sugerencia con /daily-status. Puede tardar un par de minutos.'; }
  else if (ed.saved) { state = 'guardado'; subtitle = 'Guardado en Ponctuel. Puedes editar o eliminar registros y guardar los cambios.'; }
  else if (day.draft) { state = 'borrador'; subtitle = day.draft.source === 'daily-status' ? `Prellenado con <b>/daily-status</b> a las ${esc(day.draft.generatedAt)} · revísalo antes de guardar` : esc(day.draft.note || 'Borrador sin guardar.'); }
  else { state = 'sin registros'; subtitle = day.loaded ? 'Todavía no hay nada para este día.' : '<span class="spin"></span>Leyendo el timesheet del servidor…'; }
  const err = ts.error ? `<div class="alert bad"><span>${esc(ts.error)}</span><button class="small" onclick="post('ts:reload')">Reintentar</button></div>` : '';
  return `<div class="stack">${err}${dayStrip(ts)}
    <section class="card stack" style="gap:10px">
      <div class="row" style="align-items:flex-start"><div class="spacer"><h3>${esc(day.title)} · ${state}</h3><div class="sub">${subtitle}</div></div>
        ${ed.saved ? '' : `<button class="small" ${day.generating ? 'disabled' : ''} onclick="regenerate('${day.date}')">${day.draft ? 'Volver a generar' : 'Prellenar con /daily-status'}</button>`}</div>
      <table class="t"><thead><tr><th scope="col" style="width:19%">Proyecto</th><th scope="col" style="width:17%">Categoría</th><th scope="col" style="width:16%">Horas</th><th scope="col" style="width:40%">Comentario</th><th scope="col" style="width:8%"><span class="sr">Acciones</span></th></tr></thead>
        <tbody>${editorRows(ts)}</tbody>
        <tfoot><tr><td>Total</td><td><br></td><td id="ts-total">${totalCell(ts)}</td><td id="ts-note" style="font-weight:400;color:var(--muted)">${totalNote(ts)}</td><td><br></td></tr></tfoot></table>
      <div class="row"><button onclick="addRow()">+ Agregar registro</button><span class="spacer"></span>
        ${!ed.saved && day.draft ? `<button class="ghost" onclick="discard('${day.date}')">Descartar borrador</button>` : ''}
        <button class="primary" id="ts-save" ${canSave() ? '' : 'disabled'} onclick="saveDay()">${ed.saving ? 'Guardando…' : saveLabel()}</button></div>
    </section>
    <div class="foot"><button class="ghost small" onclick="post('ts:enable:off')">Desactivar timesheet</button><span class="sub">Con el timesheet desactivado no hay borradores ni avisos.</span></div></div>`;
}

// ---------------- Semana ----------------
function weekTab(d) {
  const w = d.weekView, tsOn = d.timesheet && d.timesheet.enabled;
  const max = Math.max(w.target, ...w.days.map(x => Math.max(x.ponctuel, x.teams ?? 0, x.timesheet, x.draft))) * 1.12;
  const h = (m) => `${(m / max) * 100}%`;
  const cols = w.days.map(x => `<div class="wcol ${x.today ? 'today' : ''}" title="Ponctuel ${dur(x.ponctuel)} · Teams ${x.teams != null ? dur(x.teams) : 'sin datos'}${tsOn ? ` · Timesheet ${dur(x.timesheet || x.draft)}${!x.timesheet && x.draft ? ' (borrador)' : ''}` : ''}">
      <div class="wbars" style="${x.holiday ? 'opacity:.45' : ''}">
        <div class="wbar"><i style="height:${h(x.ponctuel)};background:var(--work)"></i>${x.workday ? `<span class="tgt" style="bottom:${h(w.target)}"></span>` : ''}</div>
        <div class="wbar"><i style="height:${h(x.teams ?? 0)};background:var(--teams)"></i></div>
        ${tsOn ? `<div class="wbar"><i style="height:${h(x.timesheet || x.draft)};background:${x.timesheet ? 'var(--ts)' : 'repeating-linear-gradient(-45deg,var(--ts-soft) 0 5px,var(--ts) 5px 10px)'}"></i></div>` : ''}
      </div>
      <span class="lbl">${esc(x.label)}${x.today ? ' · hoy' : x.holiday ? ' · feriado' : ''}${tsOn && x.timesheet >= w.target ? ' · <b class="okc">✓</b>' : ''}</span></div>`).join('');
  const rows = w.rows.map(r => `<tr><th scope="row" style="font-weight:600">${esc(r.label)}</th><td>${esc(r.project)}</td><td>${esc(catLabel(r.category))}</td><td class="tnum">${dur(r.minutes)}</td><td>${esc(r.comment)}</td>
      <td>${confirmDel === r.id ? `<button class="small" style="color:var(--bad)" onclick="post('ts:delete:${esc(r.id)}|${r.date}');confirmDel=null">¿Eliminar?</button>`
        : `<div class="row" style="gap:2px;flex-wrap:nowrap"><button class="ghost icon" aria-label="Editar registros del ${esc(r.label)}" onclick="editDay('${r.date}')">${ICON_EDIT}</button><button class="ghost icon" aria-label="Eliminar registro del ${esc(r.label)}" onclick="confirmDel='${esc(r.id)}';renderBody(true)">${ICON_DEL}</button></div>`}</td></tr>`).join('');
  const table = !tsOn ? '' : w.rows.length ? `<table class="t"><thead><tr><th scope="col" style="width:11%">Día</th><th scope="col" style="width:15%">Proyecto</th><th scope="col" style="width:14%">Categoría</th><th scope="col" style="width:10%">Horas</th><th scope="col" style="width:36%">Comentario</th><th scope="col" style="width:14%"><span class="sr">Acciones</span></th></tr></thead><tbody>${rows}</tbody></table>`
    : `<div class="empty">Sin registros de timesheet guardados esta semana.</div>`;
  const past = [...w.past].map(p => `<div class="past ${p.missing.length ? 'miss' : ''}"><b>${esc(p.title)}</b>
      <span class="sub">Ponctuel ${p.ponctuel != null ? dur(p.ponctuel) : '—'}${tsOn ? ` · Timesheet ${dur(p.timesheet)}` : ''}</span>
      ${tsOn && p.loaded ? (p.missing.length ? `<span class="pill">Falta ${p.missing.map(esc).join(', ')}</span>` : `<span class="pill ok">Completa</span>`) : ''}
      <button class="small" style="margin-left:auto" onclick="post('ts:week:${p.offset}')">Ver semana</button></div>`).join('');
  return `<div class="stack">
    <section class="card stack">
      <div class="row"><button class="ghost icon" aria-label="Semana anterior" onclick="post('ts:week:-1')"><svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path d="M15 6l-6 6 6 6"/></svg></button>
        <h3>${esc(w.title)}</h3>
        <button class="ghost icon" aria-label="Semana siguiente" ${w.offset >= 0 ? 'disabled' : ''} onclick="post('ts:week:1')"><svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><path d="M9 6l6 6-6 6"/></svg></button>
        ${w.offset < 0 ? `<button class="small" onclick="post('ts:week:0')">Esta semana</button>` : ''}
        <span class="sub" style="margin-left:auto">Ponctuel <b style="color:var(--ink)">${dur(w.ponctuel)}</b> de ${dur(w.weekTarget)}${w.teams != null ? ` · Teams <b style="color:var(--ink)">${dur(w.teams)}</b>` : ''}${tsOn ? ` · Timesheet <b style="color:var(--ink)">${dur(w.timesheet)}</b>` : ''}</span></div>
      ${w.loadedMarks ? '' : '<div class="sub"><span class="spin"></span>Leyendo las marcas de esa semana…</div>'}
      <div class="bars" style="grid-template-columns:repeat(${w.days.length},minmax(0,1fr))">${cols}</div>
      <div class="legend"><span><i style="background:var(--work)"></i>Ponctuel</span><span><i style="background:var(--teams)"></i>Teams válido</span>${tsOn ? '<span><i style="background:var(--ts)"></i>Timesheet (rayado = borrador)</span>' : ''}<span><i style="width:12px;height:0;border-top:2px dashed var(--accent);border-radius:0"></i>${dur(w.target)} por día</span></div>
      ${table}
    </section>
    ${past ? `<section class="stack" style="gap:6px" aria-label="Semanas pasadas"><h2 style="margin:0">Semanas pasadas</h2>${past}</section>` : ''}</div>`;
}
function editDay(date) { ed = null; tab = 'timesheet'; post('ts:day:' + date); }

// ---------------- render ----------------
function renderBody(force) {
  const d = D;
  if (!force && tab === 'timesheet' && ed && ed.dirty) return; // never wipe what you are typing
  $('#body').innerHTML = tab === 'timesheet' ? timesheetTab(d) : tab === 'semana' ? weekTab(d) : hoyTab(d);
  fit();
}
let lastKey = null;
function render(d, force) {
  if (!d) return;
  // The agent pushes after every action and every 30 s, often with the same data: redrawing it all made the window flicker.
  const key = JSON.stringify(d);
  if (!force && key === lastKey && !(ed && ed.saving)) return;
  lastKey = key;
  D = d;
  if (d.openTab) { tab = d.openTab; ed = null; }
  // A save finished (the agent no longer reports it): reload the editor from what the server now has.
  if (ed && ed.saving) {
    if (d.timesheet && d.timesheet.day && d.timesheet.day.saving) ed.sawSaving = true;
    else if (ed.sawSaving || Date.now() - ed.savingAt > 3000) ed = null;
  }
  if (!d.loaded) {
    $('#top').innerHTML = `<header><div><h1 style="display:inline">Ponctuel</h1><span class="date">${esc(d.date)}</span></div></header>${alerts(d)}`;
    $('#body').innerHTML = '<div class="loading">Leyendo tus marcas del servidor…</div>';
    fit();
    return;
  }
  renderTop(d);
  renderBody(force || pendingMark != null);
}
let lastSize = 0;
function fit() {
  requestAnimationFrame(() => {
    const h = Math.ceil(document.body.getBoundingClientRect().height);
    if (Math.abs(h - lastSize) < 2) return;   // resize the window only when the content really changed height
    lastSize = h; post('size:' + h);
  });
}
document.addEventListener('keydown', e => { if (e.key === 'Escape' && !(e.target && e.target.matches && e.target.matches('input,select'))) post('close'); });
</script>
</body>
</html>
""";
}
