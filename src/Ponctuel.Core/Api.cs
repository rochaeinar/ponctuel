using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ponctuel.Core;

public enum EventType { CheckIn, CheckOut }

public static class EventTypes
{
    public static string Wire(this EventType t) => t == EventType.CheckIn ? "checkIn" : "checkOut";
    public static EventType? Parse(string? s) => s switch
    {
        "checkIn" => EventType.CheckIn,
        "checkOut" => EventType.CheckOut,
        _ => null,
    };
    public static string Label(this EventType t) => t == EventType.CheckIn ? "Check-In" : "Check-Out";
}

public sealed record ServerEvent(EventType Type, DateTimeOffset At, string? SourceApp, string? Id);

public sealed record UserInfo(string Id, string? Name, string? Email);

/// <summary>HTTP error from the API. <see cref="Transient"/> decides between retry and give-up.</summary>
public sealed class ApiException(int status, string message, bool transient) : Exception(message)
{
    public int Status { get; } = status;
    public bool Transient { get; } = transient;
}

/// <summary>
/// Contracts taken from the portal bundle (Rev. 6):
///   GET  /api/v1/users/me                      -> { data: { _id, ... } }
///   GET  /api/v1/events/{userId}/lastEvent     -> { data: event }
///   POST /api/v1/events                        { type, location, timezoneOffset, sourceApp }
///   (POST /api/v1/events/manual exists but answers 401 "Only administrators can create manual events": not used.)
///   GET  /api/v1/users/{userId}/events?startDate=&endDate=&tz=   -> { data: [ { type, userDateTime, sourceApp, ... } ] }  (history)
/// Verified against production (read-only, Rev. 7): lastEvent is a per-user state document, not an event: its createdAt
/// is when that document was created (2024) and updatedAt is when it was last written. The real event time is the
/// history's userDateTime, so the "last event" is taken from the history and lastEvent is only a fallback.
/// Authorization: "{token_type} {access_token}".
/// </summary>
public sealed partial class PonctuelApi
{
    readonly HttpClient _http;
    readonly PonctuelConfig _config;
    readonly AuthManager _auth;
    readonly IClock _clock;

    public PonctuelApi(HttpClient http, PonctuelConfig config, AuthManager auth, IClock? clock = null)
    {
        _http = http;
        _config = config;
        _auth = auth;
        _clock = clock ?? SystemClock.Instance;
    }

    public async Task<UserInfo> GetMeAsync(CancellationToken ct)
    {
        var data = await SendAsync(HttpMethod.Get, "api/v1/users/me", null, ct).ConfigureAwait(false);
        var id = Str(data, "_id") ?? Str(data, "id") ?? throw new ApiException(0, "users/me no devolvió _id", false);
        var name = Str(data, "name") ?? Str(data, "fullName")
                   ?? $"{Str(data, "firstName")} {Str(data, "lastName")}".Trim();
        return new UserInfo(id, string.IsNullOrWhiteSpace(name) ? null : name, Str(data, "email"));
    }

    /// <summary>Latest event by real time (history of the last 14 days); falls back to the lastEvent state document.</summary>
    public async Task<ServerEvent?> GetLastEventAsync(string userId, CancellationToken ct)
    {
        var now = _clock.Now;
        var history = await GetEventsAsync(userId, now.AddDays(-14), now.AddMinutes(5), ct).ConfigureAwait(false);
        if (history.Count > 0) return history[^1];
        var data = await SendAsync(HttpMethod.Get, $"api/v1/events/{Uri.EscapeDataString(userId)}/lastEvent", null, ct).ConfigureAwait(false);
        if (data.ValueKind != JsonValueKind.Object || EventTypes.Parse(Str(data, "type")) is not { } type) return null;
        var at = Date(data, "userDateTime") ?? Date(data, "dateTime") ?? Date(data, "updatedAt") ?? now;
        return new ServerEvent(type, at, Str(data, "sourceApp"), Str(data, "_id"));
    }

    /// <summary>The user's events between two instants, ordered by real time (userDateTime).</summary>
    /// <summary>
    /// The user's events between two instants, ordered by real time (userDateTime). Paginated: without "limit" the server
    /// silently returns only the 10 newest events (verified 2026-11-04: a week came back with 10 of 20). Pages of 100,
    /// "skip" is the 1-based page number, same parameters as the portal.
    /// </summary>
    public async Task<List<ServerEvent>> GetEventsAsync(string userId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        const int pageSize = 100;
        var tz = Uri.EscapeDataString(Offset(_clock.Now));
        var events = new List<ServerEvent>();
        for (var page = 1; page <= 50; page++)
        {
            var path = $"api/v1/users/{Uri.EscapeDataString(userId)}/events?startDate={Iso(from)}&endDate={Iso(to)}&tz={tz}" +
                       $"&limit={pageSize}&skip={page}&{Uri.EscapeDataString("orders[]")}=createdAt&";
            var data = await SendAsync(HttpMethod.Get, path, null, ct).ConfigureAwait(false);
            var count = 0;
            if (data.ValueKind == JsonValueKind.Array)
                foreach (var item in data.EnumerateArray())
                {
                    count++;
                    if (ParseEvent(item) is { } ev) events.Add(ev);
                }
            if (count < pageSize) break;
        }
        return events.Where(e => e.At >= from && e.At <= to).DistinctBy(e => e.Id ?? $"{e.Type}{e.At:O}").OrderBy(e => e.At).ToList();
    }

    static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    public async Task<ServerEvent?> CreateEventAsync(EventType type, CancellationToken ct)
    {
        var now = _clock.Now;
        var body = new JsonObject
        {
            ["type"] = type.Wire(),
            ["location"] = Location(),
            ["timezoneOffset"] = Offset(now),
            ["sourceApp"] = _config.SourceApp,
        };
        return ParseEvent(await SendAsync(HttpMethod.Post, "api/v1/events", body, ct).ConfigureAwait(false));
    }

    /// <summary>Events of the week (Monday–Sunday, local time) that contains <paramref name="day"/>.</summary>
    public Task<List<ServerEvent>> GetWeekEventsAsync(DateOnly day, string userId, CancellationToken ct)
    {
        var monday = day.AddDays(-(((int)day.DayOfWeek + 6) % 7)).ToDateTime(TimeOnly.MinValue);
        var start = new DateTimeOffset(monday, TimeZoneInfo.Local.GetUtcOffset(monday));
        return GetEventsAsync(userId, start, start.AddDays(7).AddTicks(-1), ct);
    }

    JsonNode? Location() => _config.FixedLocation is { } p
        ? new JsonObject { ["type"] = "Point", ["coordinates"] = new JsonArray(p.Longitude, p.Latitude) }
        : null;

    static string Offset(DateTimeOffset at) => at.ToString("zzz");

    async Task<JsonElement> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct, bool retried = false)
    {
        var token = await _auth.GetAccessTokenAsync(ct, forceRefresh: retried).ConfigureAwait(false);
        using var request = new HttpRequestMessage(method, new Uri(new Uri(_config.ApiBaseUrl), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(_config.HttpTimeoutSeconds));
            response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ApiException(0, $"red: {ex.Message}", transient: true);
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized && !retried)
                return await SendAsync(method, path, body, ct, retried: true).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var html = text.TrimStart().StartsWith('<');
                var message = html ? $"HTTP {status} (respuesta HTML del proxy)" : $"HTTP {status} {Truncate(text)}";
                throw new ApiException(status, message, transient: status is >= 500 or 408 or 429 || html && status == 403);
            }
            if (string.IsNullOrWhiteSpace(text)) return default;
            // The portal answers unknown API routes with its web page (200 + HTML): the path does not exist.
            if (text.TrimStart().StartsWith('<'))
                throw new ApiException(status, $"HTTP {status} con una página HTML en lugar de JSON: la ruta {path.Split('?')[0]} no existe en el servidor", transient: false);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            return (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) ? data : root).Clone();
        }
    }

    internal static ServerEvent? ParseEvent(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var type = EventTypes.Parse(Str(e, "type"));
        if (type is null) return null;
        var at = Date(e, "userDateTime") ?? Date(e, "dateTime") ?? Date(e, "createdAt");
        if (at is null) return null;
        return new ServerEvent(type.Value, at.Value, Str(e, "sourceApp"), Str(e, "_id") ?? Str(e, "id"));
    }

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static DateTimeOffset? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, out var d) ? d : null;

    static string Truncate(string s) => s.Length > 200 ? s[..200] + "…" : s;
}
