using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using RealtimePatterns;
using RealtimePatterns.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<TickBroadcaster>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TickBroadcaster>());
builder.Services.AddSingleton<JobStore>();
builder.Services.AddSingleton<WebhookLedger>();
builder.Services.AddGrpc();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

// ---------------------------------------------------------------------------
// 1. Polling: async request-reply. The client asks again on its own schedule.
// ---------------------------------------------------------------------------

app.MapPost("/api/polling/jobs", (JobStore store) =>
{
    var job = store.Start(TimeSpan.FromSeconds(8));

    // 202 plus Location is the contract Azure Resource Manager itself uses.
    return Results.Accepted($"/api/polling/jobs/{job.Id}", new { id = job.Id, status = "running" });
});

app.MapGet("/api/polling/jobs/{id:guid}", (Guid id, JobStore store, HttpResponse response) =>
{
    if (!store.TryGet(id, out var job))
    {
        return Results.NotFound();
    }

    var polls = job.RecordPoll();

    if (!job.IsComplete)
    {
        // Retry-After is the only thing standing between you and a polling storm.
        response.Headers.RetryAfter = "2";
        return Results.Ok(new { id, status = "running", polls });
    }

    return Results.Ok(new { id, status = "completed", polls, result = "42" });
});

// ---------------------------------------------------------------------------
// 2. Long polling: hold the request until data arrives or the clock runs out.
// ---------------------------------------------------------------------------

app.MapGet("/api/longpoll/ticks", async (long? afterId, TickBroadcaster bus, CancellationToken cancellationToken) =>
{
    var since = afterId ?? 0;

    var buffered = bus.Replay(since);
    if (buffered.Count > 0)
    {
        return Results.Ok(buffered);
    }

    var (id, reader) = bus.Subscribe();

    try
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // 25 seconds sits well under every ceiling in the path. App Service and
        // Functions cap HTTP requests at a fixed 230 seconds, inherited from the
        // Azure Load Balancer idle timeout, and no setting raises it. Front Door
        // adds its own origin response timeout on top.
        // Pick a hold time from the shortest timeout in your path, not the longest.
        timeout.CancelAfter(TimeSpan.FromSeconds(25));

        var tick = await reader.ReadAsync(timeout.Token);
        return Results.Ok(new[] { tick });
    }
    catch (OperationCanceledException)
    {
        // 204 tells the client to come straight back. That is the whole protocol.
        return Results.NoContent();
    }
    finally
    {
        bus.Unsubscribe(id);
    }
});

// ---------------------------------------------------------------------------
// 3. Server-Sent Events: one long-lived HTTP response, many events.
// ---------------------------------------------------------------------------

app.MapGet("/api/sse/ticks", async (HttpContext context, TickBroadcaster bus, CancellationToken cancellationToken) =>
{
    context.Response.Headers.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";

    // Hints for reverse proxies that buffer by default.
    context.Response.Headers["X-Accel-Buffering"] = "no";

    // Kestrel buffers writes unless you say otherwise.
    context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

    // The browser sends Last-Event-ID automatically when it reconnects.
    // Honour it, or every reconnect silently loses events.
    var lastEventId = 0L;
    if (long.TryParse(context.Request.Headers["Last-Event-ID"], out var parsed))
    {
        lastEventId = parsed;
    }

    var (id, reader) = bus.Subscribe();

    try
    {
        foreach (var missed in bus.Replay(lastEventId))
        {
            await WriteEventAsync(context.Response, missed, cancellationToken);
        }

        await foreach (var tick in reader.ReadAllAsync(cancellationToken))
        {
            await WriteEventAsync(context.Response, tick, cancellationToken);
        }
    }
    catch (OperationCanceledException)
    {
        // The client went away. That is normal, not an error.
    }
    finally
    {
        bus.Unsubscribe(id);
    }

    async Task WriteEventAsync(HttpResponse response, Tick tick, CancellationToken token)
    {
        var payload = JsonSerializer.Serialize(tick, json);

        await response.WriteAsync($"id: {tick.Id}\n", token);
        await response.WriteAsync("event: tick\n", token);
        await response.WriteAsync($"data: {payload}\n\n", token);

        // Without this flush the events pile up in the response buffer.
        await response.Body.FlushAsync(token);
    }
});

// ---------------------------------------------------------------------------
// 4. WebSockets: both directions over one connection.
// ---------------------------------------------------------------------------

app.Map("/ws/ticks", async (HttpContext context, TickBroadcaster bus) =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    var (id, reader) = bus.Subscribe();

    // The client can raise this threshold at any time. That upstream message
    // is the reason to choose WebSockets over SSE.
    var minPrice = 0m;

    using var closing = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

    var receiveLoop = Task.Run(async () =>
    {
        var buffer = new byte[1024];

        try
        {
            while (socket.State == WebSocketState.Open && !closing.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, closing.Token);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                if (decimal.TryParse(text, out var threshold))
                {
                    minPrice = threshold;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            closing.Cancel();
        }
    }, closing.Token);

    try
    {
        await foreach (var tick in reader.ReadAllAsync(closing.Token))
        {
            if (tick.Price < minPrice)
            {
                continue;
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(tick, json);
            await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, closing.Token);
        }
    }
    catch (OperationCanceledException)
    {
    }
    catch (WebSocketException)
    {
    }
    finally
    {
        closing.Cancel();
        bus.Unsubscribe(id);
        await receiveLoop.ConfigureAwait(false);

        if (socket.State == WebSocketState.Open)
        {
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
    }
});

// ---------------------------------------------------------------------------
// 5. Webhooks: server to server, no session, three problems to solve.
// ---------------------------------------------------------------------------

// Abuse protection handshake for the CloudEvents 1.0 delivery schema.
// Event Grid sends an OPTIONS preflight before it delivers anything. Echo the
// origin back to grant permission. After the handshake, every delivery carries
// a matching Origin header, which you can verify here in production.
app.MapMethods("/api/webhooks/ticks", ["OPTIONS"], (HttpContext context) =>
{
    var origin = context.Request.Headers["WebHook-Request-Origin"].ToString();

    if (string.IsNullOrEmpty(origin))
    {
        return Results.BadRequest();
    }

    // A wildcard also works, but echoing the exact origin is tighter.
    context.Response.Headers["WebHook-Allowed-Origin"] = origin;

    // Optional. Declares the request rate this endpoint accepts.
    context.Response.Headers["WebHook-Allowed-Rate"] = "120";
    return Results.Ok();
});

app.MapPost("/api/webhooks/ticks", async (HttpContext context, WebhookLedger ledger, IConfiguration config) =>
{
    // Read the raw body once. Signature checks run over bytes, not over a
    // deserialised object, because serialization is not byte stable.
    using var reader = new StreamReader(context.Request.Body);
    var body = await reader.ReadToEndAsync();

    var secret = config["Webhooks:Secret"];
    if (!string.IsNullOrEmpty(secret) && !SignatureIsValid(body, secret, context.Request.Headers["x-signature"].ToString()))
    {
        return Results.Unauthorized();
    }

    JsonDocument document;

    try
    {
        document = JsonDocument.Parse(body);
    }
    catch (JsonException ex)
    {
        // A webhook receiver reads whatever the network hands it, so malformed
        // bodies are routine rather than exceptional. Answer 400 and stop.
        //
        // Never let this throw. An unhandled exception returns 500, and Event
        // Grid retries 5xx responses. A payload your parser cannot read will
        // therefore come back again and again until it dead-letters, even
        // though no retry can ever succeed.
        return Results.BadRequest(new { error = "invalid JSON", detail = ex.Message });
    }

    using var _ = document;
    var root = document.RootElement;

    // Event Grid validation handshake for the Event Grid delivery schema.
    if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
    {
        var first = root[0];

        if (first.TryGetProperty("eventType", out var eventType) &&
            eventType.GetString() == "Microsoft.EventGrid.SubscriptionValidationEvent")
        {
            // Echo the code back within 30 seconds or the subscription fails.
            // Do this before any slow work. A cold start plus a database call
            // is enough to miss the window.
            //
            // The payload also carries a validationUrl. Returning a plain 200
            // without the code puts the subscription into AwaitingManualAction,
            // where someone can GET that URL within 10 minutes instead.
            var code = first.GetProperty("data").GetProperty("validationCode").GetString();
            return Results.Ok(new { validationResponse = code });
        }
    }

    // At-least-once delivery means duplicates arrive. Deduplicate on the event id.
    // Valid JSON does not imply the shape you expect. Probe rather than index.
    var payload = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0
        ? root[0]
        : root;

    if (payload.ValueKind != JsonValueKind.Object ||
        !payload.TryGetProperty("id", out var idProperty) ||
        idProperty.GetString() is not { } eventId)
    {
        return Results.BadRequest(new { error = "missing event id" });
    }

    if (!ledger.TryRecord(eventId))
    {
        // Already processed. Return success so the sender stops retrying.
        return Results.Ok(new { status = "duplicate", eventId });
    }

    return Results.Ok(new { status = "accepted", eventId, delivered = ledger.Count });
});

app.MapGet("/api/webhooks/received", (WebhookLedger ledger) => Results.Ok(ledger.Recent()));

// ---------------------------------------------------------------------------
// 6. gRPC streaming: see Services/TickerService.cs and Protos/ticker.proto.
// ---------------------------------------------------------------------------

app.MapGrpcService<TickerService>();

// ---------------------------------------------------------------------------
// Counters, so you can compare the patterns instead of guessing.
// ---------------------------------------------------------------------------

app.MapGet("/api/stats", (TickBroadcaster bus) => Results.Ok(new
{
    subscribers = bus.SubscriberCount,
    latest = bus.Latest,
    serverTime = DateTimeOffset.UtcNow
}));

app.MapGet("/healthz", () => Results.Ok(new { status = "healthy" }));

app.Run();

static bool SignatureIsValid(string body, string secret, string providedSignature)
{
    if (string.IsNullOrEmpty(providedSignature))
    {
        return false;
    }

    var computed = Convert.ToHexString(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body)));

    // Fixed-time comparison. A plain string equals leaks the signature one byte at a time.
    return CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(computed),
        Encoding.UTF8.GetBytes(providedSignature.Replace("sha256=", string.Empty).ToUpperInvariant()));
}

/// <summary>Tracks processed webhook ids so retries stay harmless.</summary>
public sealed class WebhookLedger
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seen = new();

    public int Count => _seen.Count;

    public bool TryRecord(string eventId)
    {
        Prune();
        return _seen.TryAdd(eventId, DateTimeOffset.UtcNow);
    }

    public IEnumerable<object> Recent() =>
        _seen.OrderByDescending(entry => entry.Value)
             .Take(20)
             .Select(entry => new { eventId = entry.Key, receivedAt = entry.Value });

    private void Prune()
    {
        if (_seen.Count < 5000)
        {
            return;
        }

        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);

        foreach (var entry in _seen.Where(entry => entry.Value < cutoff))
        {
            _seen.TryRemove(entry.Key, out _);
        }
    }
}
