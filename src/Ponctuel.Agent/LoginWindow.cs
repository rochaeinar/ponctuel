using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Ponctuel.Core;

namespace Ponctuel.Agent;

/// <summary>
/// L3 (hidden) and L4 (visible) login, plan §10.2/§10.4. Loads the REAL portal in WebView2 with a persistent profile;
/// the SPA does the OIDC code+PKCE exchange with its own redirect_uri, the agent never sees the password.
/// When the oidc user appears in sessionStorage the agent copies the tokens, then removes that key (cookies stay,
/// so the next silent login works) so the SPA cannot rotate the refresh token behind the agent's back.
/// kc_idp_hint skips the Jala 360ID account picker and goes straight to Microsoft (@jalasoft.com).
/// </summary>
sealed class LoginWindow : Form
{
    readonly PonctuelServices _s;
    readonly bool _silent;
    readonly TimeSpan _timeout;
    readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    readonly System.Windows.Forms.Timer _poll = new() { Interval = 1000 };
    readonly TaskCompletionSource<TokenSet?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Label _hint;
    DateTime _deadline;
    bool _completing;
    bool _clickedPicker;
    bool _warnedNoRefresh;

    public string? FailureReason { get; private set; }
    public string? LastUrl { get; private set; }

    LoginWindow(PonctuelServices services, bool silent, TimeSpan timeout)
    {
        _s = services;
        _silent = silent;
        _timeout = timeout;
        Text = "Ponctuel — Iniciar sesión";
        Icon = Icons.For(Icons.Alert, false);
        _hint = new Label
        {
            Dock = DockStyle.Bottom, Height = 44, TextAlign = ContentAlignment.MiddleCenter,
            Text = "Iniciá sesión normalmente. Esta ventana se cierra sola cuando termines.",
            Font = new Font("Segoe UI", 10f),
        };
        Controls.Add(_web);
        Controls.Add(_hint);
        if (silent)
        {
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(900, 700);
            Opacity = 0;
        }
        else
        {
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(560, 780);
            MinimumSize = new Size(420, 560);
        }
        _poll.Tick += async (_, _) => await PollAsync();
        FormClosed += (_, _) =>
        {
            _poll.Stop();
            FailureReason ??= _silent ? "el inicio silencioso no completó" : "ventana cerrada sin terminar";
            _result.TrySetResult(null);
        };
    }

    public static async Task<(TokenSet? Tokens, string? Failure)> RunAsync(PonctuelServices services, bool silent)
    {
        var timeout = silent ? TimeSpan.FromSeconds(services.Config.SilentLoginTimeoutSeconds) : TimeSpan.FromMinutes(services.Config.LoginWindowTimeoutMinutes);
        using var window = new LoginWindow(services, silent, timeout);
        window.Show();
        if (!silent)
        {
            window.TopMost = true;
            window.Activate();
            window.TopMost = false;
        }
        var tokens = await window._result.Task;
        if (!window.IsDisposed) window.Close();
        return (tokens, tokens is null ? $"{window.FailureReason} (última URL: {Host(window.LastUrl)})" : null);
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            var options = new CoreWebView2EnvironmentOptions { AllowSingleSignOnUsingOSPrimaryAccount = true };
            var env = await CoreWebView2Environment.CreateAsync(null, _s.Paths.WebView, options);
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NavigationStarting += OnNavigationStarting;
            core.NavigationCompleted += async (_, _) => await OnNavigationCompletedAsync();
            core.NewWindowRequested += (_, a) => { a.Handled = true; core.Navigate(a.Uri); };
            _deadline = DateTime.UtcNow + _timeout;
            _poll.Start();
            core.Navigate(_s.Config.PortalUrl);
        }
        catch (Exception ex)
        {
            FailureReason = $"WebView2 no disponible: {ex.Message}";
            _s.Log.Error("WEBVIEW_FAIL", ex);
            _result.TrySetResult(null);
            Close();
        }
    }

    string AuthEndpoint => _s.Config.Authority.TrimEnd('/') + "/protocol/openid-connect/auth";

    void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        LastUrl = e.Uri;
        if (string.IsNullOrEmpty(_s.Config.IdpHint)) return;
        if (e.Uri.StartsWith(AuthEndpoint, StringComparison.OrdinalIgnoreCase) && !e.Uri.Contains("kc_idp_hint=", StringComparison.Ordinal))
        {
            e.Cancel = true;
            _web.CoreWebView2.Navigate(e.Uri + (e.Uri.Contains('?') ? "&" : "?") + "kc_idp_hint=" + Uri.EscapeDataString(_s.Config.IdpHint));
        }
    }

    async Task OnNavigationCompletedAsync()
    {
        LastUrl = _web.Source?.ToString();
        // Fallback when kc_idp_hint is ignored: click "Your @jalasoft.com account" on the 360ID picker, once.
        if (_clickedPicker || _web.Source is null || !_s.Config.Authority.StartsWith(_web.Source.GetLeftPart(UriPartial.Authority))) return;
        var script = $$"""
            (() => { const a = [...document.querySelectorAll('a')].find(x => (x.textContent || '').includes({{JsonSerializer.Serialize(_s.Config.IdpButtonText)}}));
                     if (a) { a.click(); return true; } return false; })()
            """;
        try
        {
            if (await _web.CoreWebView2.ExecuteScriptAsync(script) == "true")
            {
                _clickedPicker = true;
                _s.Log.Write("LOGIN_PICKER", $"selección automática de la cuenta {_s.Config.IdpButtonText}");
            }
        }
        catch { }
    }

    async Task PollAsync()
    {
        if (_completing || _web.CoreWebView2 is null) return;
        if (DateTime.UtcNow > _deadline)
        {
            FailureReason = _silent ? $"sin sesión reutilizable tras {_timeout.TotalSeconds:0}s" : $"tiempo agotado ({_timeout.TotalMinutes:0} min)";
            Close();
            return;
        }
        try
        {
            if (!(_web.Source?.ToString() ?? "").StartsWith(_s.Config.PortalUrl, StringComparison.OrdinalIgnoreCase)) return;
            // The portal keeps the oidc user in sessionStorage (verified in the bundle: getUserToken); localStorage as fallback.
            var key = JsonSerializer.Serialize(_s.Config.OidcStorageKey);
            string? store = null, json = null;
            foreach (var candidate in new[] { "sessionStorage", "localStorage" })
            {
                var raw = await _web.CoreWebView2.ExecuteScriptAsync($"{candidate}.getItem({key})");
                if (raw is null or "null") continue;
                json = JsonSerializer.Deserialize<string>(raw);
                store = candidate;
                if (json is not null) break;
            }
            if (json is null) return;
            var tokens = TokenSet.FromOidcUser(json, DateTimeOffset.Now);
            if (tokens is null)
            {
                if (!_warnedNoRefresh)
                {
                    _warnedNoRefresh = true;
                    _s.Log.Write("LOGIN_NO_REFRESH", $"sesión encontrada en {store} pero sin refresh_token (¿falta offline_access?)");
                }
                return;
            }
            _completing = true;
            _poll.Stop();
            await _web.CoreWebView2.ExecuteScriptAsync($"{store}.removeItem({key})");
            _result.TrySetResult(tokens);
            Close();
        }
        catch (Exception ex)
        {
            _s.Log.Write("LOGIN_POLL", ex.Message);
        }
    }

    static string Host(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host + u.AbsolutePath : "?";
}
