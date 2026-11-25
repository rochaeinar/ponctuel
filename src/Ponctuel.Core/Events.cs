namespace Ponctuel.Core;

public enum QueueOp { Pending, Sent, Skipped, Failed }

/// <summary>One line of queue.jsonl. An event is pending until a later line with the same id closes it.</summary>
public sealed record QueueRecord
{
    public required string Id { get; init; }
    public required QueueOp Op { get; init; }
    public required EventType Type { get; init; }
    public required DateTimeOffset At { get; init; }
    public DateTimeOffset RecordedAt { get; init; }
    public string? Origin { get; init; }
    public string? Reason { get; init; }
}

/// <summary>queue.jsonl — write-ahead log (plan §9.1.1). Nothing is sent before it is on disk.</summary>
public sealed class EventQueue
{
    readonly PonctuelPaths _paths;
    readonly ForensicLog _log;

    public EventQueue(PonctuelPaths paths, ForensicLog log)
    {
        _paths = paths;
        _log = log;
    }

    public string LockFile => _paths.Queue + ".lock";

    public void Append(QueueRecord record) =>
        DurableFile.AppendLine(_paths.Queue, System.Text.Json.JsonSerializer.Serialize(record, Json.Data));

    public List<QueueRecord> ReadAll() =>
        DurableFile.ReadJsonLines<QueueRecord>(_paths.Queue, (line, text) =>
            _log.Write("QUEUE_BAD_LINE", $"línea {line} descartada (truncada o corrupta): {text}"));

    public List<QueueRecord> Pending()
    {
        var all = ReadAll();
        var closed = all.Where(r => r.Op != QueueOp.Pending).Select(r => r.Id).ToHashSet();
        return all.Where(r => r.Op == QueueOp.Pending && !closed.Contains(r.Id))
                  .GroupBy(r => r.Id).Select(g => g.First())
                  .OrderBy(r => r.At).ToList();
    }

    /// <summary>Drops closed entries once nothing is pending, so the file does not grow forever.</summary>
    public void CompactIfIdle(int maxLines = 400)
    {
        var all = ReadAll();
        if (all.Count < maxLines || Pending().Count > 0) return;
        DurableFile.WriteAllBytes(_paths.Queue, []);
        _log.Write("QUEUE_COMPACT", $"{all.Count} líneas cerradas archivadas");
    }
}

/// <summary>events.jsonl — events confirmed by the server: my independent record (plan §7).</summary>
public sealed record HistoryRecord
{
    public required string Id { get; init; }
    public required EventType Type { get; init; }
    public required DateTimeOffset At { get; init; }
    public DateTimeOffset SentAt { get; init; }
    public string Via { get; init; } = "auto";
    public string? Origin { get; init; }
    public string? Reason { get; init; }
}

public sealed class EventHistory(PonctuelPaths paths)
{
    public void Append(HistoryRecord r) => DurableFile.AppendLine(paths.History, System.Text.Json.JsonSerializer.Serialize(r, Json.Data));
    public List<HistoryRecord> ReadAll() => DurableFile.ReadJsonLines<HistoryRecord>(paths.History);
}

public enum SubmitOutcome { Sent, Queued, AlreadyInState, Stale, Failed, DryRun }

public sealed record SubmitResult(SubmitOutcome Outcome, string Message, Exception? Error = null);

public sealed record DrainResult(int Sent, int Skipped, int Remaining, string? StopReason, Exception? Error = null);

/// <summary>
/// Write → send → verify (plan §9 items 7–8, §9.1.1).
/// 1. append {pending} with Flush(true)   2. POST to the automatic endpoint (the server stamps the time)
/// 3. GET lastEvent to verify             4. append {sent}
/// A crash between steps leaves the event pending; the next drain checks the server first so it is never duplicated.
/// </summary>
public sealed class EventSender
{
    readonly PonctuelConfig _config;
    readonly PonctuelApi _api;
    readonly EventQueue _queue;
    readonly EventHistory _history;
    readonly StateStore _state;
    readonly ForensicLog _log;
    readonly IClock _clock;

    public EventSender(PonctuelConfig config, PonctuelApi api, EventQueue queue, EventHistory history, StateStore state, ForensicLog log, IClock? clock = null)
    {
        _config = config;
        _api = api;
        _queue = queue;
        _history = history;
        _state = state;
        _log = log;
        _clock = clock ?? SystemClock.Instance;
    }

    /// <summary>Raised after an event is confirmed by the server (agent shows the toast).</summary>
    public event Action<QueueRecord, ServerEvent?, string>? Confirmed;
    /// <summary>Raised when a pending event can never be sent (stale, rejected).</summary>
    public event Action<QueueRecord, string>? Dropped;

    public async Task<SubmitResult> SubmitAsync(EventType type, DateTimeOffset at, string origin, string reason, CancellationToken ct)
    {
        var record = new QueueRecord
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Op = QueueOp.Pending,
            Type = type,
            At = at,
            RecordedAt = _clock.Now,
            Origin = origin,
            Reason = reason,
        };
        _queue.Append(record);
        _log.Write("QUEUE_WRITE", $"{type.Label()} {at:HH:mm:ss} ({reason}) id={record.Id}");

        var drain = await DrainAsync(ct).ConfigureAwait(false);
        var closed = _queue.ReadAll().LastOrDefault(r => r.Id == record.Id && r.Op != QueueOp.Pending);
        return closed?.Op switch
        {
            QueueOp.Sent => new SubmitResult(SubmitOutcome.Sent, $"{type.Label()} registrado — {at.ToLocalTime():HH:mm}"),
            QueueOp.Skipped when closed.Reason?.StartsWith("stale") == true => new SubmitResult(SubmitOutcome.Stale, closed.Reason!),
            QueueOp.Skipped => new SubmitResult(SubmitOutcome.AlreadyInState, closed.Reason ?? "el servidor ya estaba en ese estado"),
            QueueOp.Failed => new SubmitResult(SubmitOutcome.Failed, closed.Reason ?? "rechazado por el servidor"),
            _ => new SubmitResult(SubmitOutcome.Queued, $"guardado en la cola: {drain.StopReason ?? "pendiente"}", drain.Error),
        };
    }

    public async Task<DrainResult> DrainAsync(CancellationToken ct)
    {
        using var gate = NamedLock.Acquire(_queue.LockFile, TimeSpan.FromSeconds(60));
        var pending = _queue.Pending();
        int sent = 0, skipped = 0;
        if (pending.Count == 0) return new DrainResult(0, 0, 0, null);

        try
        {
            var userId = await EnsureUserIdAsync(ct).ConfigureAwait(false);
            foreach (var p in pending)
            {
                var last = await _api.GetLastEventAsync(userId, ct).ConfigureAwait(false);
                if (last is not null && last.Type == p.Type)
                {
                    var dup = (last.At - p.At).Duration() < TimeSpan.FromMinutes(2);
                    Close(p, QueueOp.Skipped, dup ? "ya registrado en el servidor (no se duplica)" : $"el servidor ya estaba en {p.Type.Wire()}");
                    if (dup) Confirm(p, last, "verificado");
                    skipped++;
                    continue;
                }
                // Stale = superseded by a mark made elsewhere (portal) after this decision. Our own earlier sends are
                // stamped with their send time, so they can be later than a queued decision without superseding it.
                if (last is not null && p.At < last.At && !IsOwn(last))
                {
                    var why = $"stale: {p.Type.Label()} {p.At.ToLocalTime():dd/MM HH:mm} es anterior al último evento del servidor ({last.Type.Label()} {last.At.ToLocalTime():dd/MM HH:mm})";
                    Close(p, QueueOp.Skipped, why);
                    Dropped?.Invoke(p, why);
                    skipped++;
                    continue;
                }

                // Only the automatic endpoint: the server stamps the time of sending. A past time is not possible
                // (the manual endpoint is for administrators only, verified 2026-11-04).
                var late = _clock.Now - p.At;
                const string via = "auto";
                try
                {
                    _log.Write(p.Type == EventType.CheckIn ? "CHECKIN_SEND" : "CHECKOUT_SEND",
                        $"decidido {p.At.ToLocalTime():HH:mm:ss}{(late > TimeSpan.FromMinutes(2) ? $", se registra con la hora actual ({Spanish.Duration(late)} después)" : "")} id={p.Id}");
                    await _api.CreateEventAsync(p.Type, ct).ConfigureAwait(false);
                }
                catch (ApiException ex) when (!ex.Transient && ex.Status is >= 400 and < 500 && ex.Status != 401)
                {
                    Close(p, QueueOp.Failed, $"rechazado: {ex.Message}");
                    Dropped?.Invoke(p, ex.Message);
                    continue;
                }

                var verify = await _api.GetLastEventAsync(userId, ct).ConfigureAwait(false);
                if (verify is null || verify.Type != p.Type)
                {
                    _log.Write("VERIFY_FAIL", $"el servidor no confirma {p.Type.Wire()} (último: {verify?.Type.Wire() ?? "ninguno"}); queda pendiente");
                    return new DrainResult(sent, skipped, _queue.Pending().Count, "el servidor no confirmó el evento");
                }
                Close(p, QueueOp.Sent, via);
                _log.Write(p.Type == EventType.CheckIn ? "CHECKIN_VERIFY" : "CHECKOUT_VERIFY",
                    $"servidor confirma lastEvent={verify.Type.Wire()} {verify.At.ToLocalTime():HH:mm:ss} ✓");
                Confirm(p, verify, via);
                sent++;
            }
            _queue.CompactIfIdle();
            return new DrainResult(sent, skipped, 0, null);
        }
        catch (Exception ex) when (ex is ApiException or AuthException)
        {
            var reason = ex switch
            {
                LoginRequiredException => "hace falta iniciar sesión",
                AuthRateLimitedException => "pausa anti-bloqueo",
                ApiException { Transient: true } or AuthTransientException => "sin conexión con Ponctuel",
                _ => ex.Message,
            };
            _log.Write("QUEUE_HOLD", $"{reason}: {ex.Message}");
            return new DrainResult(sent, skipped, _queue.Pending().Count, reason, ex);
        }
    }

    void Close(QueueRecord p, QueueOp op, string reason)
    {
        _queue.Append(p with { Op = op, Reason = reason, RecordedAt = _clock.Now });
        if (op != QueueOp.Sent) _log.Write("QUEUE_" + op.ToString().ToUpperInvariant(), $"{p.Type.Label()} {p.At:HH:mm:ss}: {reason}");
    }

    bool IsOwn(ServerEvent e) =>
        _history.ReadAll().Any(h => h.Type == e.Type && (h.At - e.At).Duration() < TimeSpan.FromMinutes(2));

    void Confirm(QueueRecord p, ServerEvent? server, string via)
    {
        _history.Append(new HistoryRecord
        {
            // The time the server registered (the time of sending), not the decision time.
            Id = p.Id, Type = p.Type, At = server?.At ?? _clock.Now,
            SentAt = _clock.Now, Via = via, Origin = p.Origin, Reason = p.Reason,
        });
        _state.Update(s =>
        {
            s.LastServerEventType = p.Type;
            s.LastServerEventAt = server?.At ?? p.At;
        });
        Confirmed?.Invoke(p, server, via);
    }

    public async Task<string> EnsureUserIdAsync(CancellationToken ct)
    {
        var s = _state.Load();
        if (!string.IsNullOrEmpty(s.UserId)) return s.UserId!;
        var me = await _api.GetMeAsync(ct).ConfigureAwait(false);
        _state.Update(x => { x.UserId = me.Id; x.UserName = me.Name; x.UserEmail = me.Email; });
        _log.Write("USER", $"userId={me.Id} {me.Name}");
        return me.Id;
    }
}
