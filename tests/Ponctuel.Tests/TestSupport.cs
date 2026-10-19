using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Ponctuel.Core;

namespace Ponctuel.Tests;

public sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset Now { get; set; } = now;
    public void Advance(TimeSpan by) => Now += by;
}

public static class T
{
    /// <summary>Local time on a given October 2026 day (5 = Monday, 10 = Saturday).</summary>
    public static DateTimeOffset At(int hour, int minute, int second = 0, int day = 5)
    {
        var local = new DateTime(2026, 10, day, hour, minute, second);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    public static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ponctuel-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }
}

/// <summary>A data directory + the fake Ponctuel/Keycloak server in memory + fully wired services.</summary>
public sealed class FakeEnv : IDisposable
{
    readonly WebApplicationFactory<Program> _factory;
    public PonctuelServices S { get; }
    public FakeBackend Backend { get; }
    public string Root { get; }

    public FakeEnv(IClock? clock = null, Action<PonctuelConfig>? configure = null)
    {
        _factory = new WebApplicationFactory<Program>();
        Backend = _factory.Services.GetRequiredService<FakeBackend>();
        Root = T.TempDir();
        S = new PonctuelServices("test", new PonctuelPaths(Root), clock, _factory.Server.CreateHandler());
        S.Config.ApiBaseUrl = "http://localhost/";
        S.Config.PortalUrl = "http://localhost/";
        S.Config.Authority = "http://localhost/realms/fake";
        S.Config.HttpTimeoutSeconds = 2;
        configure?.Invoke(S.Config);
        Login();
    }

    public void Login()
    {
        var response = (System.Text.Json.JsonElement)System.Text.Json.JsonSerializer.SerializeToElement(Backend.Issue());
        S.Tokens.Save(TokenSet.FromTokenResponse(response, null, DateTimeOffset.Now));
        S.Auth.MarkLoggedIn("test");
    }

    public void Fault(string mode, int count = 1, string? path = null) => Backend.SetFault(mode, count, path);

    public List<System.Text.Json.Nodes.JsonObject> ServerEvents => Backend.Events(FakeBackend.UserId);

    public void Dispose()
    {
        S.Dispose();
        _factory.Dispose();
        try { Directory.Delete(Root, true); } catch { }
    }
}
