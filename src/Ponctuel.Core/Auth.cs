using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ponctuel.Core;

public sealed class TokenSet
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string TokenType { get; set; } = "Bearer";
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset ObtainedAt { get; set; }
    public string? Subject { get; set; }
    public string? Name { get; set; }
    public string? Email { get; set; }

    [JsonIgnore] public string Tail => RefreshToken.Length > 4 ? "…" + RefreshToken[^4..] : "????";

    public bool NeedsRefresh(DateTimeOffset now, int lifetimePct)
    {
        var lifetime = ExpiresAt - IssuedAt;
        if (lifetime <= TimeSpan.Zero) return true;
        return now >= IssuedAt + lifetime * (lifetimePct / 100.0);
    }

    /// <summary>Token endpoint response (refresh_token grant).</summary>
    public static TokenSet FromTokenResponse(JsonElement json, string? previousRefreshToken, DateTimeOffset now)
    {
        var set = new TokenSet
        {
            AccessToken = json.GetProperty("access_token").GetString()!,
            RefreshToken = json.TryGetProperty("refresh_token", out var rt) && rt.GetString() is { Length: > 0 } r ? r : previousRefreshToken ?? "",
            TokenType = json.TryGetProperty("token_type", out var tt) ? tt.GetString() ?? "Bearer" : "Bearer",
            ObtainedAt = now,
        };
        var expiresIn = json.TryGetProperty("expires_in", out var ei) ? ei.GetInt32() : 300;
        set.ApplyJwtClaims(now, expiresIn);
        return set;
    }

    /// <summary>The oidc-client user object the portal keeps in sessionStorage.</summary>
    public static TokenSet? FromOidcUser(string json, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("refresh_token", out var rt) || rt.GetString() is not { Length: > 0 } refresh) return null;
        if (!root.TryGetProperty("access_token", out var at) || at.GetString() is not { Length: > 0 } access) return null;
        var set = new TokenSet
        {
            AccessToken = access,
            RefreshToken = refresh,
            TokenType = root.TryGetProperty("token_type", out var tt) ? tt.GetString() ?? "Bearer" : "Bearer",
            ObtainedAt = now,
        };
        var expiresIn = root.TryGetProperty("expires_at", out var ea) && ea.ValueKind == JsonValueKind.Number
            ? (int)Math.Max(0, ea.GetInt64() - now.ToUnixTimeSeconds())
            : 300;
        set.ApplyJwtClaims(now, expiresIn);
        return set;
    }

    void ApplyJwtClaims(DateTimeOffset now, int fallbackExpiresIn)
    {
        IssuedAt = now;
        ExpiresAt = now.AddSeconds(fallbackExpiresIn);
        var claims = Jwt.Payload(AccessToken);
        if (claims is null) return;
        var c = claims.Value;
        if (c.TryGetProperty("iat", out var iat) && iat.TryGetInt64(out var i)) IssuedAt = DateTimeOffset.FromUnixTimeSeconds(i);
        if (c.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var e)) ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(e);
        Subject = c.TryGetProperty("sub", out var sub) ? sub.GetString() : Subject;
        Name = c.TryGetProperty("name", out var name) ? name.GetString() : Name;
        Email = c.TryGetProperty("email", out var email) ? email.GetString() : Email;
    }
}

public static class Jwt
{
    public static JsonElement? Payload(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2) return null;
            var p = parts[1].Replace('-', '+').Replace('_', '/');
            p = p.PadRight(p.Length + (4 - p.Length % 4) % 4, '=');
            return JsonDocument.Parse(Convert.FromBase64String(p)).RootElement.Clone();
        }
        catch { return null; }
    }
}

/// <summary>token.dat: refresh token encrypted with DPAPI (CurrentUser). The password is never stored (plan §1.6).</summary>
public sealed class TokenStore
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Ponctuel.Agent.TokenStore.v1");
    readonly PonctuelPaths _paths;
    readonly ForensicLog? _log;

    public TokenStore(PonctuelPaths paths, ForensicLog? log = null)
    {
        _paths = paths;
        _log = log;
    }

    public bool Exists => File.Exists(_paths.Token) || File.Exists(_paths.Token + ".bak");

    public TokenSet? Load()
    {
        TokenSet? result = null;
        DurableFile.ReadBytes(_paths.Token, why => _log?.Write("TOKEN_FALLBACK", why), bytes =>
        {
            try
            {
                var plain = ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser);
                result = JsonSerializer.Deserialize<TokenSet>(plain, Json.Data);
                return result is { RefreshToken.Length: > 0 };
            }
            catch { return false; }
        });
        return result;
    }

    public void Save(TokenSet tokens)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(tokens, Json.Data);
        DurableFile.WriteAllBytes(_paths.Token, ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser));
        _log?.Write("TOKEN_SAVED", $"refresh {tokens.Tail}, access expira {tokens.ExpiresAt.ToLocalTime():HH:mm:ss}");
    }

    public void Delete()
    {
        foreach (var f in new[] { _paths.Token, _paths.Token + ".bak", _paths.Token + ".tmp" })
            if (File.Exists(f)) File.Delete(f);
    }
}

// ---- Failure classes (plan §10.3) ----

public abstract class AuthException(string message, Exception? inner = null) : Exception(message, inner);
/// <summary>Timeout, DNS, 5xx: retry with backoff (L2).</summary>
public sealed class AuthTransientException(string message, Exception? inner = null) : AuthException(message, inner);
/// <summary>invalid_grant or no token: the session must be re-established (L3 silent, then L4 interactive).</summary>
public sealed class LoginRequiredException(string message) : AuthException(message);
/// <summary>invalid_client and friends: configuration changed, do not retry.</summary>
public sealed class AuthConfigException(string message) : AuthException(message);
/// <summary>429 / brute-force protection: stop everything for an hour.</summary>
public sealed class AuthRateLimitedException(string message) : AuthException(message);

public enum AuthStatus { Ok, Recovering, LoginRequired }

/// <summary>auth-state.json: survives reboots so LOGIN_REQUIRED and the breaker are never "forgotten".</summary>
public sealed class AuthState
{
    public AuthStatus Status { get; set; } = AuthStatus.Ok;
    public DateTimeOffset? Since { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? LastReminder { get; set; }
    public int SilentAttempts { get; set; }
    public DateTimeOffset? NextSilentAttempt { get; set; }
    public DateTimeOffset? BreakerUntil { get; set; }
    public string? BreakerReason { get; set; }
    /// <summary>Tail of the refresh token Keycloak rejected: it is not sent again (no hammering) until a new one is saved.</summary>
    public string? RejectedRefreshTail { get; set; }

    public static AuthState Load(PonctuelPaths paths, ForensicLog? log = null) =>
        DurableFile.ReadJson<AuthState>(paths.AuthState, why => log?.Write("AUTHSTATE_FALLBACK", why)) ?? new AuthState();

    public void Save(PonctuelPaths paths) => DurableFile.WriteJson(paths.AuthState, this);

    public bool BreakerOpen(DateTimeOffset now) => BreakerUntil is { } until && until > now;
}

/// <summary>
/// L0–L2 of the recovery ladder: in-memory access token, refresh at 60% of its lifetime, failure classification.
/// L3/L4 need a browser and live in the agent. A named mutex serialises refreshes between agent and CLI,
/// because Keycloak rotates refresh tokens and two concurrent refreshes would invalidate one of them.
/// </summary>
public sealed class AuthManager
{
    readonly PonctuelConfig _config;
    readonly PonctuelPaths _paths;
    readonly TokenStore _store;
    readonly HttpClient _http;
    readonly ForensicLog _log;
    readonly IClock _clock;

    public AuthManager(PonctuelConfig config, PonctuelPaths paths, TokenStore store, HttpClient http, ForensicLog log, IClock? clock = null)
    {
        _config = config;
        _paths = paths;
        _store = store;
        _http = http;
        _log = log;
        _clock = clock ?? SystemClock.Instance;
    }

    public TokenStore Store => _store;

    public async Task<string> GetAccessTokenAsync(CancellationToken ct, bool forceRefresh = false)
    {
        var state = AuthState.Load(_paths, _log);
        if (state.BreakerOpen(_clock.Now))
            throw new AuthRateLimitedException($"pausa anti-bloqueo activa hasta {state.BreakerUntil!.Value.ToLocalTime():HH:mm}");

        var tokens = _store.Load() ?? throw new LoginRequiredException("no hay sesión guardada (token.dat)");
        if (state.RejectedRefreshTail is { } rejected && rejected == tokens.Tail && tokens.ExpiresAt <= _clock.Now)
            throw new LoginRequiredException("la sesión venció y espera ser recuperada (no se reintenta con la misma credencial)");
        if (!forceRefresh && !tokens.NeedsRefresh(_clock.Now, _config.RefreshAtLifetimePct)) return tokens.AccessToken;
        if (state.RejectedRefreshTail == tokens.Tail) return tokens.AccessToken; // still valid access token, refresh known dead

        using var gate = NamedLock.Acquire(_paths.Token + ".lock", TimeSpan.FromSeconds(30));
        tokens = _store.Load() ?? throw new LoginRequiredException("no hay sesión guardada (token.dat)");
        if (!forceRefresh && !tokens.NeedsRefresh(_clock.Now, _config.RefreshAtLifetimePct)) return tokens.AccessToken;

        TokenSet refreshed;
        try
        {
            refreshed = await RefreshAsync(tokens, ct).ConfigureAwait(false);
        }
        catch (LoginRequiredException ex)
        {
            // Central place for a dead session (2026-11-04): before, a caller could swallow this and the recovery ladder
            // never started, while every caller kept hitting Keycloak with the dead token (~800 times a day).
            var st = AuthState.Load(_paths, _log);
            st.RejectedRefreshTail = tokens.Tail;
            if (st.Status == AuthStatus.Ok)
            {
                st.Status = AuthStatus.Recovering;
                st.Since = _clock.Now;
                st.Reason = ex.Message;
                st.SilentAttempts = 0;
                st.NextSilentAttempt = _clock.Now.AddMinutes(_config.SilentReauthDelayMinutes.FirstOrDefault(1));
                _log.Write("AUTH_TERMINAL", $"{ex.Message} → L3 (re-login silencioso)");
            }
            st.Save(_paths);
            throw;
        }
        _store.Save(refreshed);
        _log.Write("TOKEN_REFRESH", $"ok, refresh {refreshed.Tail}, access válido hasta {refreshed.ExpiresAt.ToLocalTime():HH:mm:ss}");
        return refreshed.AccessToken;
    }

    async Task<TokenSet> RefreshAsync(TokenSet tokens, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _config.TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = _config.ClientId,
                ["refresh_token"] = tokens.RefreshToken,
            }),
        };
        HttpResponseMessage response;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(60, _config.HttpTimeoutSeconds)));
            response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new AuthTransientException($"red: {ex.Message}", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                return TokenSet.FromTokenResponse(doc.RootElement, tokens.RefreshToken, _clock.Now);
            }

            var error = TryOAuthError(body);
            var status = (int)response.StatusCode;
            _log.Write("TOKEN_REFRESH_FAIL", $"HTTP {status} {error} {TryOAuthDescription(body)}".TrimEnd());
            throw (status, error) switch
            {
                (429, _) => new AuthRateLimitedException("Keycloak respondió 429 (demasiadas solicitudes)"),
                (>= 500, _) => new AuthTransientException($"Keycloak HTTP {status}"),
                (_, "invalid_grant") => new LoginRequiredException("la sesión expiró o fue revocada (invalid_grant)"),
                (_, "invalid_client" or "unauthorized_client" or "unsupported_grant_type") =>
                    new AuthConfigException($"cambió la configuración del cliente OIDC ({error})"),
                (403, _) when body.Contains("<html", StringComparison.OrdinalIgnoreCase) =>
                    new AuthTransientException("bloqueado por el proxy (HTTP 403 HTML)"),
                (401, _) => new LoginRequiredException($"Keycloak rechazó el refresh ({error})"),
                _ => new AuthTransientException($"Keycloak HTTP {status} {error}"),
            };
        }
    }

    static string TryOAuthDescription(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error_description", out var d) ? $"({d.GetString()})" : "";
        }
        catch { return ""; }
    }

    static string TryOAuthError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
        }
        catch { return ""; }
    }

    /// <summary>Records a successful login and clears LOGIN_REQUIRED / reminders.</summary>
    public void MarkLoggedIn(string how)
    {
        var state = AuthState.Load(_paths, _log);
        state.Status = AuthStatus.Ok;
        state.Since = _clock.Now;
        state.Reason = how;
        state.SilentAttempts = 0;
        state.NextSilentAttempt = null;
        state.LastReminder = null;
        state.RejectedRefreshTail = null;
        state.Save(_paths);
    }
}

/// <summary>
/// Cross-process lock (agent, CLI and watchdog share token, queue and state). A file opened with FileShare.None:
/// not thread-affine (safe across await, unlike a Mutex) and released by the OS if the process dies.
/// </summary>
public sealed class NamedLock : IDisposable
{
    readonly FileStream _handle;

    NamedLock(FileStream handle) => _handle = handle;

    public static NamedLock Acquire(string lockFile, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new NamedLock(new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None));
            }
            catch (IOException) when (DateTime.UtcNow < deadline) { Thread.Sleep(50); }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline) { Thread.Sleep(50); }
            catch (IOException ex) { throw new TimeoutException($"no se pudo tomar el lock {Path.GetFileName(lockFile)}", ex); }
        }
    }

    public void Dispose() => _handle.Dispose();
}

public static class HttpFactory
{
    public static string UserAgent => $"Ponctuel-Agent/{typeof(HttpFactory).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"}";

    /// <summary>
    /// Honest identification (plan §10.8). Transport is WinHTTP, the native Windows HTTP stack (same as Windows curl):
    /// Cloudflare answers 403 HTML to the managed SocketsHttpHandler even with identical headers and UA (verified),
    /// while WinHTTP gets the normal API responses. WinINet proxy settings are honoured (VPN/corporate proxy).
    /// </summary>
    public static HttpClient Create(HttpMessageHandler? handler = null)
    {
        var http = handler is null
            ? new HttpClient(new WinHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                WindowsProxyUsePolicy = WindowsProxyUsePolicy.UseWinInetProxy,
                CookieUsePolicy = CookieUsePolicy.IgnoreCookies,
                SendTimeout = TimeSpan.FromSeconds(30),
                ReceiveHeadersTimeout = TimeSpan.FromSeconds(30),
                ReceiveDataTimeout = TimeSpan.FromSeconds(30),
            })
            : new HttpClient(handler);
        http.Timeout = Timeout.InfiniteTimeSpan; // per-request timeouts are explicit
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        return http;
    }
}
