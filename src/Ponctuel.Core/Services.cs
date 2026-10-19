using System.IO.Pipes;
using System.Text;

namespace Ponctuel.Core;

/// <summary>Composition root shared by agent, CLI and watchdog.</summary>
public sealed class PonctuelServices : IDisposable
{
    public PonctuelPaths Paths { get; }
    public PonctuelConfig Config { get; }
    public ForensicLog Log { get; }
    public IClock Clock { get; }
    public HttpClient Http { get; }
    public TokenStore Tokens { get; }
    public AuthManager Auth { get; }
    public PonctuelApi Api { get; }
    public StateStore State { get; }
    public EventQueue Queue { get; }
    public EventHistory History { get; }
    public EventSender Sender { get; }
    public WorkCalendar Calendar { get; }
    public ReportBuilder Reports { get; }

    public PonctuelServices(string source, PonctuelPaths? paths = null, IClock? clock = null, HttpMessageHandler? handler = null)
    {
        Paths = paths ?? new PonctuelPaths();
        Clock = clock ?? SystemClock.Instance;
        Log = new ForensicLog(Paths, source, Clock);
        Config = PonctuelConfig.Load(Paths, Log);
        Http = HttpFactory.Create(handler);
        Tokens = new TokenStore(Paths, Log);
        Auth = new AuthManager(Config, Paths, Tokens, Http, Log, Clock);
        Api = new PonctuelApi(Http, Config, Auth, Clock);
        State = new StateStore(Paths, Log);
        Queue = new EventQueue(Paths, Log);
        History = new EventHistory(Paths);
        Sender = new EventSender(Config, Api, Queue, History, State, Log, Clock);
        Calendar = new WorkCalendar(Config);
        Reports = new ReportBuilder(Config, Paths, Clock);
    }

    /// <summary>Server marks for a day (best effort): null when the server cannot be read.</summary>
    public async Task<List<Mark>?> ServerMarksAsync(DateOnly day, CancellationToken ct)
    {
        try
        {
            var userId = await Sender.EnsureUserIdAsync(ct).ConfigureAwait(false);
            var events = await Api.GetWeekEventsAsync(day, userId, ct).ConfigureAwait(false);
            return events.Select(e => new Mark(e.Type, e.At)).ToList();
        }
        catch (Exception ex)
        {
            Log.Write("SERVER_READ_FAIL", ex.Message);
            return null;
        }
    }

    public void Dispose() => Http.Dispose();
}

/// <summary>ponctuel:// messages from toasts, CLI and second instances to the running agent.</summary>
public static class AgentPipe
{
    public static string Name => "Ponctuel.Agent." + Environment.UserName;

    public static bool TrySend(string message, int timeoutMs = 1500)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", Name, PipeDirection.Out);
            client.Connect(timeoutMs);
            var bytes = Encoding.UTF8.GetBytes(message + "\n");
            client.Write(bytes);
            client.Flush();
            return true;
        }
        catch { return false; }
    }

    public static bool AgentRunning()
    {
        try
        {
            return Mutex.TryOpenExisting(@"Local\Ponctuel.Agent.Instance." + Environment.UserName, out var m) && DisposeTrue(m);
        }
        catch { return false; }
    }

    static bool DisposeTrue(Mutex m)
    {
        m.Dispose();
        return true;
    }
}
