// ponctuel-fake: local stand-in for ponctuel.jalasoft.com + the Keycloak token endpoint (plan §11.1).
// All development and chaos tests run against this, never against production.
//
//   dotnet run --project src/Ponctuel.Fake            -> http://localhost:5179
//   POST /_token                 issue a refresh token (seed a dev session)
//   POST /_fault {mode,count}    none|5xx|timeout|401|429|drop|forbidManual|html403
//   POST /_revoke                invalidate every refresh token (forces invalid_grant)
//   GET  /_events                inspect stored events      DELETE /_reset  wipe everything

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("FAKE_URLS") ?? "http://localhost:5179");
builder.Services.AddSingleton<FakeBackend>();
var app = builder.Build();
var backend = app.Services.GetRequiredService<FakeBackend>();

app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    if (path.StartsWith("/_")) { await next(); return; }
    var fault = backend.TakeFault(path);
    switch (fault)
    {
        case "5xx": ctx.Response.StatusCode = 503; await ctx.Response.WriteAsync("fake 503"); return;
        case "timeout": await Task.Delay(TimeSpan.FromSeconds(60), ctx.RequestAborted); return;
        case "401": ctx.Response.StatusCode = 401; await ctx.Response.WriteAsJsonAsync(new { error = new { code = 401 } }); return;
        case "429": ctx.Response.StatusCode = 429; await ctx.Response.WriteAsync("slow down"); return;
        case "html403": ctx.Response.StatusCode = 403; ctx.Response.ContentType = "text/html"; await ctx.Response.WriteAsync("<!DOCTYPE html><title>Just a moment...</title>"); return;
    }
    ctx.Items["fault"] = fault;
    await next();
});

// ---- Keycloak token endpoint (refresh_token grant with rotation) ----
app.MapPost("/realms/fake/protocol/openid-connect/token", async (HttpContext ctx) =>
{
    var form = await ctx.Request.ReadFormAsync();
    if (form["grant_type"] != "refresh_token") return Results.Json(new { error = "unsupported_grant_type" }, statusCode: 400);
    if (form["client_id"] != "ponctuel") return Results.Json(new { error = "invalid_client" }, statusCode: 401);
    var issued = backend.Rotate(form["refresh_token"].ToString());
    return issued is null
        ? Results.Json(new { error = "invalid_grant", error_description = "Token is not active" }, statusCode: 400)
        : Results.Json(issued);
});

// ---- Ponctuel API ----
app.MapGet("/api/v1/users/me", (HttpContext ctx) =>
    backend.Authorized(ctx) ? Results.Json(new { data = new { _id = FakeBackend.UserId, name = "Dev User", email = "dev@example.test" } }) : Results.Unauthorized());

// Like production: lastEvent is a per-user state document (createdAt = when the document was created long ago,
// updatedAt = last write), not the event itself.
app.MapGet("/api/v1/events/{userId}/lastEvent", (HttpContext ctx, string userId) =>
{
    if (!backend.Authorized(ctx)) return Results.Unauthorized();
    var last = backend.Events(userId).OrderBy(e => e["createdAt"]!.GetValue<string>()).LastOrDefault();
    if (last is null) return Results.Json(new { data = (object?)null });
    return Results.Json(new
    {
        data = new
        {
            _id = "state-" + userId, userId, type = last["type"]!.GetValue<string>(), location = (object?)null,
            createdAt = "2024-07-24T21:43:51.146Z", updatedAt = last["createdAt"]!.GetValue<string>(),
        },
    });
});

// Like production: history with userDateTime (the real event time), newest first.
app.MapGet("/api/v1/users/{userId}/events", (HttpContext ctx, string userId, string startDate, string endDate) =>
{
    if (!backend.Authorized(ctx)) return Results.Unauthorized();
    var from = DateTimeOffset.Parse(startDate);
    var to = DateTimeOffset.Parse(endDate);
    var events = backend.Events(userId)
        .Where(e => DateTimeOffset.Parse(e["userDateTime"]!.GetValue<string>()) is var at && at >= from && at <= to)
        .OrderByDescending(e => e["createdAt"]!.GetValue<string>()).ToList();
    return Results.Json(new { data = events, removedRecordsDueToCheckoutLimit = false });
});

app.MapPost("/api/v1/events", async (HttpContext ctx) =>
{
    if (!backend.Authorized(ctx)) return Results.Unauthorized();
    var body = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject;
    if (body?["type"]?.GetValue<string>() is not ("checkIn" or "checkOut")) return Results.BadRequest(new { error = "type" });
    var ev = backend.Add(FakeBackend.UserId, body["type"]!.GetValue<string>(), DateTimeOffset.UtcNow, body["sourceApp"]?.GetValue<string>() ?? "web",
        persist: (string?)ctx.Items["fault"] != "drop");
    return Results.Json(new { data = ev });
});

app.MapPost("/api/v1/events/manual", async (HttpContext ctx) =>
{
    if (!backend.Authorized(ctx)) return Results.Unauthorized();
    if ((string?)ctx.Items["fault"] == "forbidManual") return Results.Json(new { error = "forbidden" }, statusCode: 403);
    var body = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject;
    if (body?["type"]?.GetValue<string>() is not ("checkIn" or "checkOut")) return Results.BadRequest(new { error = "type" });
    if (!DateTimeOffset.TryParse(body["dateTime"]?.GetValue<string>(), out var at)) return Results.BadRequest(new { error = "dateTime" });
    var ev = backend.Add(body["userId"]?.GetValue<string>() ?? FakeBackend.UserId, body["type"]!.GetValue<string>(), at, "manual",
        persist: (string?)ctx.Items["fault"] != "drop");
    return Results.Json(new { data = ev });
});

// ---- Fake portal: emulates the SPA storing the oidc user in sessionStorage after login (exercises the WebView2 capture) ----
app.MapGet("/", (HttpContext ctx) =>
{
    var issued = System.Text.Json.JsonSerializer.SerializeToElement(backend.Issue());
    var user = new
    {
        access_token = issued.GetProperty("access_token").GetString(),
        refresh_token = issued.GetProperty("refresh_token").GetString(),
        token_type = "Bearer",
        scope = "openid offline_access",
        expires_at = DateTimeOffset.UtcNow.AddSeconds(backend.AccessTtlSeconds).ToUnixTimeSeconds(),
    };
    var key = ctx.Request.Query["key"].FirstOrDefault() ?? "oidc.user:https://login.jala.systems/auth/realms/jalasoft:ponctuel";
    var html = $$"""
        <!doctype html><html><head><meta charset="utf-8"><title>Ponctuel (fake)</title></head>
        <body style="font-family:system-ui;padding:24px"><h2>Ponctuel fake portal</h2><p>Sesión simulada.</p>
        <script>setTimeout(() => sessionStorage.setItem({{System.Text.Json.JsonSerializer.Serialize(key)}}, {{System.Text.Json.JsonSerializer.Serialize(System.Text.Json.JsonSerializer.Serialize(user))}}), 1500);</script>
        </body></html>
        """;
    return Results.Content(html, "text/html");
});

// ---- Control plane for tests ----
app.MapPost("/_token", () => Results.Json(backend.Issue()));
app.MapPost("/_revoke", () => { backend.RevokeAll(); return Results.Ok(); });
app.MapPost("/_fault", async (HttpContext ctx) =>
{
    var body = await JsonNode.ParseAsync(ctx.Request.Body);
    backend.SetFault(body?["mode"]?.GetValue<string>() ?? "none", body?["count"]?.GetValue<int>() ?? 1, body?["path"]?.GetValue<string>());
    return Results.Ok();
});
app.MapGet("/_events", () => Results.Json(backend.Events(FakeBackend.UserId)));
app.MapDelete("/_reset", () => { backend.Reset(); return Results.Ok(); });

app.Run();

public partial class Program;

public sealed class FakeBackend
{
    public const string UserId = "fake-user-1";
    readonly ConcurrentDictionary<string, List<JsonObject>> _events = new();
    readonly ConcurrentDictionary<string, bool> _refresh = new();
    readonly ConcurrentDictionary<string, DateTimeOffset> _access = new();
    readonly object _gate = new();
    string _faultMode = "none";
    int _faultCount;
    string? _faultPath;

    public int AccessTtlSeconds { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("FAKE_ACCESS_TTL"), out var t) ? t : 300;
    public int RefreshCount { get; private set; }

    public object Issue()
    {
        var refresh = "rt-" + Guid.NewGuid().ToString("N");
        _refresh[refresh] = true;
        return TokenResponse(refresh);
    }

    public object? Rotate(string refreshToken)
    {
        if (!_refresh.TryRemove(refreshToken, out _)) return null;
        RefreshCount++;
        var next = "rt-" + Guid.NewGuid().ToString("N");
        _refresh[next] = true;
        return TokenResponse(next);
    }

    object TokenResponse(string refresh)
    {
        var now = DateTimeOffset.UtcNow;
        var payload = JsonSerializer.Serialize(new { iat = now.ToUnixTimeSeconds(), exp = now.AddSeconds(AccessTtlSeconds).ToUnixTimeSeconds(), sub = "kc-sub", name = "Dev User", email = "dev@example.test", jti = Guid.NewGuid() });
        var access = $"eyJhbGciOiJub25lIn0.{B64(payload)}.sig";
        _access[access] = now.AddSeconds(AccessTtlSeconds);
        return new { access_token = access, expires_in = AccessTtlSeconds, refresh_expires_in = 0, refresh_token = refresh, token_type = "Bearer", scope = "openid offline_access" };
    }

    public void RevokeAll() => _refresh.Clear();

    public bool Authorized(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ")) return false;
        return _access.TryGetValue(header[7..], out var exp) && exp > DateTimeOffset.UtcNow;
    }

    public List<JsonObject> Events(string userId)
    {
        lock (_gate) return _events.GetOrAdd(userId, _ => []).Select(e => (JsonObject)e.DeepClone()).ToList();
    }

    public JsonObject Add(string userId, string type, DateTimeOffset at, string sourceApp, bool persist = true)
    {
        var ev = new JsonObject
        {
            ["_id"] = Guid.NewGuid().ToString("N")[..24],
            ["userId"] = userId,
            ["type"] = type,
            ["timezoneOffset"] = at.ToString("zzz"),
            ["userDateTime"] = at.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz"),
            ["createdAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
            ["sourceApp"] = sourceApp,
            ["location"] = null,
        };
        if (persist) lock (_gate) _events.GetOrAdd(userId, _ => []).Add(ev);
        return (JsonObject)ev.DeepClone();
    }

    public void SetFault(string mode, int count, string? path = null)
    {
        lock (_gate)
        {
            _faultMode = mode;
            _faultCount = count;
            _faultPath = path;
        }
    }

    public string? TakeFault(string path)
    {
        lock (_gate)
        {
            if (_faultMode == "none" || _faultCount <= 0) return null;
            if (_faultPath is not null && !path.Contains(_faultPath)) return null;
            // forbidManual and drop only apply to the endpoints they target.
            if (_faultMode == "forbidManual" && !path.EndsWith("/manual")) return null;
            if (_faultMode == "drop" && !(path == "/api/v1/events" || path.EndsWith("/manual"))) return null;
            _faultCount--;
            return _faultMode;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _events.Clear();
            _refresh.Clear();
            _access.Clear();
            _faultMode = "none";
            RefreshCount = 0;
        }
    }

    static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
