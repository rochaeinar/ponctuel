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
<title>Hoy</title>
<style>
:root {
  --bg: #f6f6f4; --card: #ffffff; --ink: #1c1c1e; --muted: #6b6b70; --faint: #9a9aa0; --line: #e7e7e3;
  --track: #ececea; --work: #1f9d55; --work-soft: #d8f1e2; --open: #34b56f; --accent: #2457d6; --on-accent: #ffffff;
  --warn: #b26a00; --warn-soft: #fff3dc; --bad: #c62828; --bad-soft: #fde7e7; --done: #1f9d55; --done-soft: #e2f5ea;
  --shadow: 0 1px 2px rgba(0,0,0,.05), 0 2px 10px rgba(0,0,0,.04);
  --t-available: #5b9f00; --t-busy: #c4314b; --t-away: #e0a100; --t-offline: #a3a3a9; --teams: #6264a7;
}
@media (prefers-color-scheme: dark) {
  :root {
    --bg: #1b1b1f; --card: #26262b; --ink: #f2f2f4; --muted: #a4a4ab; --faint: #75757c; --line: #34343a;
    --track: #34343a; --work: #3ccf7e; --work-soft: #1f3a2b; --open: #5fe09a; --accent: #7aa2ff; --on-accent: #0d1530;
    --warn: #f0b04c; --warn-soft: #3a2e17; --bad: #ff7b7b; --bad-soft: #3d2222; --done: #3ccf7e; --done-soft: #1d3527;
    --shadow: none;
    --t-available: #92c353; --t-busy: #e5677e; --t-away: #f8c13a; --t-offline: #6e6e75; --teams: #9ea2ff;
  }
}
* { box-sizing: border-box; }
html, body { margin: 0; background: var(--bg); color: var(--ink); overflow: hidden; }
body { font: 14px/1.4 "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif; padding: 14px 16px; user-select: none; -webkit-user-select: none; }
.grid { display: grid; grid-template-columns: 1.05fr 1fr; gap: 12px; }
.grid > .card { margin-bottom: 0; }
@media (max-width: 640px) { .grid { grid-template-columns: 1fr; } }
.tnum { font-variant-numeric: tabular-nums; }
header { display: flex; align-items: center; justify-content: space-between; gap: 8px; margin-bottom: 10px; }
.date { font-size: 13px; color: var(--muted); }
.date::first-letter { text-transform: uppercase; }
.state { display: inline-flex; align-items: center; gap: 6px; font-size: 13px; font-weight: 600; padding: 4px 10px; border-radius: 999px; background: var(--card); box-shadow: var(--shadow); }
.dot { width: 8px; height: 8px; border-radius: 50%; background: var(--faint); }
.state.in .dot { background: var(--work); box-shadow: 0 0 0 3px var(--work-soft); }
.badge { font-size: 11px; font-weight: 600; letter-spacing: .02em; color: var(--muted); border: 1px solid var(--line); border-radius: 6px; padding: 1px 6px; margin-left: 6px; }
.card { background: var(--card); border-radius: 14px; box-shadow: var(--shadow); padding: 14px; margin-bottom: 12px; }
.alerts .alert { display: flex; gap: 10px; align-items: center; border-radius: 10px; padding: 8px 12px; margin-bottom: 8px; font-size: 13px; }
.alert.info { background: var(--work-soft); color: var(--ink); }
.alert.warn { background: var(--warn-soft); color: var(--warn); }
.alert.bad { background: var(--bad-soft); color: var(--bad); }
.alert button { margin-left: auto; }
.hero { display: flex; align-items: center; gap: 16px; }
.ring { position: relative; width: 112px; height: 112px; flex: none; }
.ring svg { width: 112px; height: 112px; transform: rotate(-90deg); }
.ring .pct { position: absolute; inset: 0; display: grid; place-items: center; font-size: 13px; color: var(--muted); }
.ring .pct { font-size: 12px; }
.ring .pct b { display: block; font-size: 20px; color: var(--ink); font-weight: 600; text-align: center; }
.hero .label { font-size: 13px; color: var(--muted); }
.hero .big { font-size: 36px; font-weight: 700; letter-spacing: -.02em; line-height: 1.05; margin: 2px 0 6px; }
.hero.done .big { color: var(--done); }
.hero .sub { font-size: 13px; color: var(--muted); }
.hero .sub strong { color: var(--ink); font-weight: 600; }
.stats { display: grid; grid-template-columns: repeat(3, 1fr); gap: 8px; margin-top: 14px; }
.stat { background: var(--bg); border-radius: 10px; padding: 8px 10px; }
.stat span { display: block; font-size: 11px; color: var(--muted); }
.stat b { font-size: 16px; font-weight: 600; }
h2 { font-size: 12px; font-weight: 600; color: var(--muted); text-transform: uppercase; letter-spacing: .06em; margin: 0 0 10px; }
.timeline { position: relative; height: 28px; background: var(--track); border-radius: 8px; overflow: hidden; }
.seg { position: absolute; top: 0; bottom: 0; background: var(--work); border-radius: 6px; }
.seg.open { background: repeating-linear-gradient(-45deg, var(--open) 0 6px, var(--work) 6px 12px); }
.now { position: absolute; top: -3px; bottom: -3px; width: 2px; background: var(--ink); border-radius: 2px; }
.goal { position: absolute; top: 0; bottom: 0; border-left: 2px dashed var(--accent); }
.ticks { position: relative; height: 16px; margin-top: 4px; font-size: 11px; color: var(--faint); }
.ticks span { position: absolute; transform: translateX(-50%); }
.legend { display: flex; gap: 14px; flex-wrap: wrap; font-size: 11px; color: var(--muted); margin-top: 8px; }
.legend i { display: inline-block; width: 10px; height: 10px; border-radius: 3px; margin-right: 5px; vertical-align: -1px; }
.marks { list-style: none; margin: 10px 0 0; padding: 0; }
.marks li { display: flex; align-items: center; gap: 10px; padding: 5px 0; border-top: 1px solid var(--line); font-size: 13px; }
.marks li:first-child { border-top: 0; }
.marks .t { font-weight: 600; width: 46px; }
.marks .k { flex: 1; }
.marks .d { color: var(--muted); }
.marks li.pause { color: var(--muted); font-size: 12px; padding: 1px 0 3px 56px; border-top: 0; }
.mk { width: 9px; height: 9px; border-radius: 50%; background: var(--work); flex: none; }
.mk.out { background: transparent; border: 2px solid var(--faint); }
.week { display: grid; gap: 8px; align-items: end; height: 84px; margin-bottom: 8px; }
.col { display: flex; flex-direction: column; align-items: center; gap: 4px; height: 100%; justify-content: flex-end; }
.bar { position: relative; width: 100%; max-width: 56px; height: 46px; background: var(--track); border-radius: 7px; overflow: hidden; }
.bar .fill { position: absolute; left: 0; right: 0; bottom: 0; background: var(--work); border-radius: 7px; }
.bars { display: flex; gap: 3px; justify-content: center; width: 100%; }
.bars .bar { max-width: 26px; }
.bar.tm .fill { background: var(--teams); }
.col .h2 { font-size: 10px; color: var(--teams); font-weight: 600; min-height: 13px; }
.weeksum .tm b { color: var(--teams); }
.bar .tgt { position: absolute; left: 0; right: 0; border-top: 2px dashed var(--accent); opacity: .7; }
.col .h { font-size: 11px; color: var(--muted); }
.col .n { font-size: 11px; color: var(--faint); }
.col.today .n { color: var(--ink); font-weight: 700; }
.weeksum { display: flex; justify-content: space-between; font-size: 13px; color: var(--muted); border-top: 1px solid var(--line); padding-top: 8px; }
.weeksum b { color: var(--ink); }
.actions { display: flex; gap: 8px; flex-wrap: wrap; }
button { font: inherit; font-size: 13px; font-weight: 600; border-radius: 9px; padding: 9px 14px; border: 1px solid var(--line); background: var(--card); color: var(--ink); cursor: pointer; }
button:hover { filter: brightness(.97); }
button:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
button.primary { background: var(--accent); border-color: var(--accent); color: var(--on-accent); }
button.ghost { background: transparent; border-color: transparent; color: var(--muted); padding: 9px 8px; }
button.small { padding: 4px 10px; font-size: 12px; }
.confirm { display: none; align-items: center; gap: 8px; font-size: 13px; }
.confirm.show { display: flex; }
.note { font-size: 12px; color: var(--muted); margin-top: 8px; }
.foot { display: flex; align-items: center; justify-content: space-between; gap: 8px; flex-wrap: wrap; }
.foot .note { margin-top: 0; }
.empty { color: var(--muted); font-size: 13px; padding: 6px 0; }
.tv { display: flex; align-items: baseline; gap: 12px; margin-bottom: 10px; }
.tv .big2 { font-size: 30px; font-weight: 700; letter-spacing: -.02em; line-height: 1; }
.tv .sub { font-size: 12px; color: var(--muted); line-height: 1.35; }
.tv .sub b { color: var(--ink); }
.tv .sub .gap { color: var(--warn); font-weight: 600; }
.lane { display: grid; grid-template-columns: 62px 1fr; align-items: center; gap: 8px; margin-bottom: 5px; }
.lane > span { font-size: 11px; color: var(--muted); }
.track { position: relative; height: 14px; background: var(--track); border-radius: 5px; overflow: hidden; }
.track .s { position: absolute; top: 0; bottom: 0; }
.track .s.work { background: var(--work); }
.s.available, i.available { background: var(--t-available); }
.s.busy, i.busy { background: var(--t-busy); }
.s.away, i.away { background: var(--t-away); }
.s.offline, i.offline { background: var(--t-offline); }
.lanes .ticks { margin-left: 70px; }
.tchips { display: grid; grid-template-columns: 1fr 1fr; gap: 4px 12px; font-size: 12px; margin-top: 6px; }
.tchips div { display: flex; align-items: center; gap: 6px; color: var(--muted); }
.tchips i { width: 10px; height: 10px; border-radius: 3px; flex: none; }
.tchips b { margin-left: auto; color: var(--ink); font-weight: 600; }
.tmeet { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; font-size: 12px; color: var(--muted); margin-top: 10px; padding-top: 8px; border-top: 1px solid var(--line); }
.tmeet i { width: 10px; height: 10px; border-radius: 3px; background: var(--t-busy); flex: none; }
.tmeet b { color: var(--ink); font-weight: 600; }
.tmeet label { margin-left: auto; display: flex; align-items: center; gap: 6px; cursor: pointer; color: var(--ink); }
.tmeet input { accent-color: var(--teams); width: 14px; height: 14px; margin: 0; cursor: pointer; }
.tchips .no b { color: var(--muted); font-weight: 400; }
.loading { color: var(--muted); text-align: center; padding: 60px 0; }
</style>
</head>
<body>
<div id="app"><div class="loading">Cargando…</div></div>
<script>
const $ = (s) => document.querySelector(s);
const post = (m) => window.chrome.webview.postMessage(m);
const esc = (s) => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
function dur(min) { min = Math.max(0, Math.round(min)); const h = Math.floor(min / 60), m = min % 60; return h ? `${h}h${String(m).padStart(2, '0')}` : `${m} min`; }
function hhmm(min) { min = Math.round(min); return `${String(Math.floor(min / 60) % 24).padStart(2, '0')}:${String(min % 60).padStart(2, '0')}`; }
let pending = null;

function ring(pct, done) {
  const r = 56, c = 2 * Math.PI * r, p = Math.min(1, Math.max(0, pct));
  const color = done ? 'var(--done)' : 'var(--work)';
  return `<svg viewBox="0 0 132 132" aria-hidden="true">
    <circle cx="66" cy="66" r="${r}" fill="none" stroke="var(--track)" stroke-width="12"/>
    <circle cx="66" cy="66" r="${r}" fill="none" stroke="${color}" stroke-width="12" stroke-linecap="round"
      stroke-dasharray="${c * p} ${c}"/></svg>`;
}

function hero(d) {
  const pct = d.target ? d.worked / d.target : 0;
  const done = d.left <= 0;
  let label, big, sub;
  if (!d.workday && !d.intervals.length) {
    label = 'Hoy no es día laboral'; big = '—'; sub = 'No hay nada que completar hoy.';
  } else if (done) {
    label = 'Jornada completa'; big = d.extra > 0 ? `+${dur(d.extra)}` : '¡Listo!';
    sub = `Llegaste a las <strong>${dur(d.target)}</strong> a las <strong>${esc(d.reachedAt)}</strong>.` + (d.inside ? ' Ya puedes marcar tu salida.' : '');
  } else {
    label = 'Te falta trabajar'; big = dur(d.left);
    sub = d.inside && d.leaveAt ? `Si sigues sin pausas, completas a las <strong>${esc(d.leaveAt)}</strong>.`
        : d.intervals.length ? `Estás fuera. Llevas <strong>${dur(d.worked)}</strong> de ${dur(d.target)}.`
        : 'Todavía no marcaste entrada hoy.';
  }
  return `<section class="card">
    <div class="hero ${done ? 'done' : ''}">
      <div class="ring">${ring(pct, done)}<div class="pct"><div><b class="tnum">${Math.round(Math.min(pct, 9.99) * 100)}%</b>de ${dur(d.target)}</div></div></div>
      <div><div class="label">${label}</div><div class="big tnum">${big}</div><div class="sub">${sub}</div></div>
    </div>
    <div class="stats">
      <div class="stat"><span>Trabajado</span><b class="tnum">${dur(d.worked)}</b></div>
      <div class="stat"><span>Pausas</span><b class="tnum">${d.pauses ? dur(d.pauses) : '—'}</b></div>
      <div class="stat"><span>Primera entrada</span><b class="tnum">${esc(d.firstIn ?? '—')}</b></div>
    </div>
    ${d.shadowWorked != null ? `<div class="note">Modo sombra: el agente habría registrado <b>${dur(d.shadowWorked)}</b> hoy.</div>` : ''}
  </section>`;
}

function timeline(d) {
  if (!d.intervals.length) return '';
  const first = d.intervals[0].start;
  const lastEnd = Math.max(...d.intervals.map(i => i.end), d.goalAt ?? 0, d.nowMin);
  let a = Math.floor(Math.min(first, d.nowMin) / 60) * 60, b = Math.ceil(lastEnd / 60) * 60;
  if (b - a < 8 * 60) b = a + 8 * 60;
  const x = (m) => `${((m - a) / (b - a)) * 100}%`;
  const w = (s, e) => `${((e - s) / (b - a)) * 100}%`;
  const step = (b - a) > 12 * 60 ? 180 : 120;
  let ticks = '';
  for (let t = a; t <= b; t += step) ticks += `<span style="left:${x(t)}">${hhmm(t)}</span>`;
  const segs = d.intervals.map(i => `<div class="seg ${i.open ? 'open' : ''}" style="left:${x(i.start)};width:${w(i.start, i.end)}" title="${hhmm(i.start)}–${i.open ? 'ahora' : hhmm(i.end)}"></div>`).join('');
  const goal = d.goalAt != null && d.goalAt <= b ? `<div class="goal" style="left:${x(d.goalAt)}" title="Completas las ${dur(d.target)}"></div>` : '';
  const now = d.nowMin >= a && d.nowMin <= b ? `<div class="now" style="left:${x(d.nowMin)}" title="Ahora"></div>` : '';

  let rows = '';
  d.marks.forEach((m, i) => {
    if (i > 0 && m.type === 'in' && d.marks[i - 1].type === 'out')
      rows += `<li class="pause">Pausa de ${dur(m.min - d.marks[i - 1].min)}</li>`;
    rows += `<li><span class="mk ${m.type === 'out' ? 'out' : ''}"></span><span class="t tnum">${m.time}</span>
      <span class="k">${m.type === 'in' ? 'Entrada' : 'Salida'}</span><span class="d tnum">${m.span ? dur(m.span) : ''}</span></li>`;
  });
  if (d.inside) rows += `<li><span class="mk"></span><span class="t tnum">${hhmm(d.nowMin)}</span><span class="k">Trabajando ahora</span><span class="d tnum">${dur(d.openSpan)}</span></li>`;

  return `<section class="card"><h2>Tu día</h2>
    <div class="timeline">${segs}${goal}${now}</div><div class="ticks tnum">${ticks}</div>
    <div class="legend"><span><i style="background:var(--work)"></i>Trabajado</span><span><i style="background:var(--track)"></i>Pausa / fuera</span>${goal ? '<span><i style="border:2px dashed var(--accent);width:8px;height:8px"></i>Completas el día</span>' : ''}</div>
    <ul class="marks">${rows}</ul></section>`;
}

function week(d) {
  const tm = d.weekTeams != null;
  const max = Math.max(d.target, ...d.week.map(x => Math.max(x.minutes, x.teams ?? 0))) * 1.1;
  const tgt = (x) => x.workday ? `<div class="tgt" style="bottom:${(d.target / max) * 100}%"></div>` : '';
  const cols = d.week.map(x => `<div class="col ${x.today ? 'today' : ''}" title="Ponctuel ${dur(x.minutes)}${tm ? ` · Teams ${x.teams != null ? dur(x.teams) : 'sin datos'}` : ''}">
      <span class="h tnum">${x.minutes ? dur(x.minutes) : ''}</span>
      ${tm ? `<span class="h2 tnum">${x.teams ? dur(x.teams) : ''}</span>` : ''}
      <div class="bars"><div class="bar"><div class="fill" style="height:${(x.minutes / max) * 100}%"></div>${tgt(x)}</div>
      ${tm ? `<div class="bar tm"><div class="fill" style="height:${((x.teams ?? 0) / max) * 100}%"></div>${tgt(x)}</div>` : ''}</div>
      <span class="n">${x.label}</span></div>`).join('');
  const left = d.weekTarget - d.weekTotal;
  const legend = tm ? `<div class="legend"><span><i style="background:var(--work)"></i>Ponctuel</span><span><i style="background:var(--teams)"></i>Teams válido</span></div>` : '';
  return `<section class="card"><h2>Semana</h2>
    <div class="week" style="grid-template-columns:repeat(${d.week.length},1fr)${tm ? ';height:100px' : ''}">${cols}</div>
    <div class="weeksum"><span>Total <b class="tnum">${dur(d.weekTotal)}</b> de ${dur(d.weekTarget)}${tm ? ` <span class="tm">· Teams <b class="tnum">${dur(d.weekTeams)}</b></span>` : ''}</span>
      <span>${left > 0 ? `Faltan <b class="tnum">${dur(left)}</b>` : `<b>Semana completa</b>`}</span></div>${legend}</section>`;
}

function teams(d) {
  const t = d.teams;
  if (!t) return '';
  const all = [...t.spans.map(s => s.start), ...d.intervals.map(i => i.start)];
  const ends = [...t.spans.map(s => s.end), ...d.intervals.map(i => i.end), d.nowMin];
  let a = Math.floor(Math.min(...all) / 60) * 60, b = Math.min(1440, Math.ceil(Math.max(...ends) / 60) * 60);
  if (b - a < 4 * 60) b = Math.min(1440, a + 4 * 60);
  const x = (m) => `${((m - a) / (b - a)) * 100}%`;
  const w = (s, e) => `${((e - s) / (b - a)) * 100}%`;
  const step = (b - a) > 12 * 60 ? 240 : (b - a) > 6 * 60 ? 120 : 60;
  let ticks = '';
  for (let m = a; m <= b; m += step) ticks += `<span style="left:${x(m)}">${hhmm(m)}</span>`;
  const work = d.intervals.map(i => `<div class="s work" style="left:${x(i.start)};width:${w(i.start, i.end)}" title="Ponctuel ${hhmm(i.start)}–${i.open ? 'ahora' : hhmm(i.end)}"></div>`).join('');
  const states = t.spans.map(s => `<div class="s ${s.cat}" style="left:${x(s.start)};width:${w(s.start, s.end)}" title="${esc(s.label)} ${hhmm(s.start)}–${hhmm(s.end)} (${dur(s.end - s.start)})"></div>`).join('');
  const unbacked = d.worked - t.backed;
  const cmp = d.worked > 0
    ? `Respalda <b class="tnum">${dur(t.backed)}</b> de tus <b class="tnum">${dur(d.worked)}</b> en Ponctuel` +
      (unbacked > 15 ? `<br><span class="gap">${dur(unbacked)} marcado sin tiempo válido en Teams</span>` : '')
    : 'Sin horas en Ponctuel hoy para comparar.';
  const chips = t.totals.map(c => `<div class="${c.minutes ? '' : 'no'}"><i class="${c.cat}"></i>${esc(c.label)}${c.valid ? '' : ' ✗'}<b class="tnum">${c.minutes ? dur(c.minutes) : '—'}</b></div>`).join('');
  const meet = `<div class="tmeet"><i></i><span>Reuniones <b class="tnum">${t.meetings ? dur(t.meetings) : '—'}</b> · ${t.countMeetings ? 'suman' : 'no suman'}</span>
    <label title="La herramienta de la empresa registra las reuniones"><input type="checkbox" ${t.countMeetings ? 'checked' : ''} onchange="post('teams-meetings:' + (this.checked ? 'on' : 'off'))">Sumar reuniones</label></div>`;
  const acc = t.accounts.length > 1 ? `Cuentas ahora: ${t.accounts.map(esc).join(' · ')} · se usa: ${esc(t.account)}.` : '';
  return `<section class="card"><h2>Teams</h2>
    <div class="tv"><div class="big2 tnum">${dur(t.valid)}</div><div class="sub">válidas hoy (${t.countMeetings ? 'verde + rojo' : 'solo verde'})<br>${cmp}</div></div>
    <div class="lanes">
      <div class="lane"><span>Ponctuel</span><div class="track">${work}</div></div>
      <div class="lane"><span>Teams</span><div class="track">${states}</div></div>
      <div class="ticks tnum">${ticks}</div>
    </div>
    <div class="tchips">${chips}</div>
    ${meet}
    ${acc ? `<div class="note">${acc}</div>` : ''}
  </section>`;
}

function alerts(d) {
  if (!d.alerts.length) return '';
  return `<div class="alerts">${d.alerts.map(a => `<div class="alert ${a.kind}"><span>${esc(a.text)}</span>${a.action ? `<button class="small" onclick="post('${a.action}')">${esc(a.actionLabel)}</button>` : ''}</div>`).join('')}</div>`;
}

function actions(d) {
  const type = d.inside ? 'checkout' : 'checkin';
  const label = d.inside ? 'Marcar salida ahora' : 'Marcar entrada ahora';
  return `<section class="actions">
    <button class="primary" id="mark" onclick="ask('${type}')">${label}</button>
    <div class="confirm" id="confirm"><span>¿Seguro? Se registra con la hora actual.</span>
      <button class="primary small" onclick="doMark()">Sí, marcar</button><button class="small" onclick="cancelMark()">No</button></div>
    <button class="ghost" onclick="post('refresh')">Actualizar</button>
    <button class="ghost" onclick="post('log')">Ver log</button>
    ${d.shadow ? `<button class="ghost" onclick="post('mode:real')">Activar modo real</button>`
               : `<button class="ghost" onclick="post('mode:shadow')">Pasar a modo sombra</button>`}
  </section>`;
}
function ask(type) { pending = type; $('#mark').style.display = 'none'; $('#confirm').classList.add('show'); }
function cancelMark() { pending = null; $('#confirm').classList.remove('show'); $('#mark').style.display = ''; }
function doMark() { if (pending) post(pending); cancelMark(); }

function render(d) {
  if (pending) return; // do not wipe an open confirmation
  if (!d.loaded) {
    $('#app').innerHTML = `<header><div class="date">${esc(d.date)}</div></header>${alerts(d)}<div class="loading">Leyendo tus marcas del servidor…</div>`;
    fit();
    return;
  }
  $('#app').innerHTML = `
    <header><div class="date">${esc(d.date)}</div>
      <div class="state ${d.inside ? 'in' : ''}"><span class="dot"></span>${esc(d.stateText)}${d.shadow ? '<span class="badge">SOMBRA</span>' : ''}</div></header>
    ${alerts(d)}<div class="grid">${hero(d)}${timeline(d) || '<section class="card"><h2>Tu día</h2><div class="empty">Sin marcas hoy.</div></section>'}</div>
    <div style="height:12px"></div>${d.teams ? `<div class="grid">${teams(d)}${week(d)}</div><div style="height:12px"></div>` : week(d)}
    <div class="foot">${actions(d)}<div class="note">Se actualiza solo · Esc para cerrar</div></div>`;
  fit();
}
function fit() { requestAnimationFrame(() => post('size:' + Math.ceil(document.body.getBoundingClientRect().height))); }
document.addEventListener('keydown', e => { if (e.key === 'Escape') post('close'); });
</script>
</body>
</html>
""";
}
