using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Azure.Cosmos;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;

// POST /api/events: what players do, a batch at a time, for the numbers (who
// finishes a quest, reaches a day, remembers a word). One document per event
// in the existing container, in the player's /userId partition (`type: event`);
// the app's own id makes a resend harmless. Query example, in Data Explorer:
//   SELECT c.name, COUNT(1) AS n FROM c WHERE c.type = 'event' GROUP BY c.name
public class Events
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static readonly Regex Id = new("^[a-zA-Z0-9_-]{1,100}$");
    private static readonly Regex Name = new("^[a-z][a-z0-9_]{0,39}$");
    private const int MaxEvents = 50, MaxProps = 12, MaxValue = 200;

    private class Batch { public string? app { get; set; } public List<EventBody>? events { get; set; } }
    private class EventBody { public string? id { get; set; } public string? name { get; set; } public string? at { get; set; } public Dictionary<string, string>? props { get; set; } }

    [Function("events-post")]
    public async Task<HttpResponseData> Post(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "events")] HttpRequestData req)
    {
        try
        {
            var userId = AuthHelpers.RequireUserIdFromRequest(req);
            var batch = await Read<Batch>(req);
            var events = batch?.events;
            if (events is null || events.Count is 0 or > MaxEvents)
                return await Json(req, HttpStatusCode.BadRequest, new { error = $"Send 1–{MaxEvents} events" });
            var app = batch!.app?.Length > 40 ? batch.app[..40] : batch.app;
            var received = DateTimeOffset.UtcNow.ToString("O");
            var cosmos = CosmosStore.Container.CreateTransactionalBatch(new PartitionKey(userId));
            foreach (var e in events)
            {
                var props = e.props ?? new Dictionary<string, string>();
                if (e.id is null || !Id.IsMatch(e.id) || e.name is null || !Name.IsMatch(e.name)
                    || !DateTimeOffset.TryParse(e.at, out var at)
                    || props.Count > MaxProps || props.Any(p => !Name.IsMatch(p.Key) || p.Value is null || p.Value.Length > MaxValue))
                    return await Json(req, HttpStatusCode.BadRequest, new { error = "Each event needs an id, a lowercase name, a time and at most 12 short properties" });
                cosmos.UpsertItem(new EventDoc
                {
                    id = $"{userId}_ev_{e.id}", userId = userId, name = e.name, at = at.ToUniversalTime().ToString("O"),
                    receivedAt = received, app = app, props = props,
                });
            }
            using var result = await cosmos.ExecuteAsync();
            if (!result.IsSuccessStatusCode) return await Json(req, HttpStatusCode.BadGateway, new { error = "Could not store the events" });
            return await Json(req, HttpStatusCode.OK, new { stored = events.Count });
        }
        catch (SecurityTokenException) { return await Json(req, HttpStatusCode.Unauthorized, new { error = "Sign in required" }); }
        catch (JsonException) { return await Json(req, HttpStatusCode.BadRequest, new { error = "Invalid body" }); }
    }

    private static async Task<T?> Read<T>(HttpRequestData req)
    {
        using var reader = new StreamReader(req.Body);
        var buffer = new char[65537];
        var length = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
        if (length > 65536) throw new JsonException("Body too large");
        return JsonSerializer.Deserialize<T>(new string(buffer, 0, length), JsonOpts);
    }

    private static async Task<HttpResponseData> Json(HttpRequestData req, HttpStatusCode status, object body)
    {
        var response = req.CreateResponse(status);
        response.Headers.Add("Content-Type", "application/json");
        await response.WriteStringAsync(JsonSerializer.Serialize(body, JsonOpts));
        return response;
    }
}

public class EventDoc
{
    public string id { get; set; } = "";
    public string userId { get; set; } = "";
    public string type { get; set; } = "event";
    public string name { get; set; } = "";
    /// <summary>When it happened, on the device; `receivedAt` is when it arrived.</summary>
    public string at { get; set; } = "";
    public string receivedAt { get; set; } = "";
    public string? app { get; set; }
    public Dictionary<string, string> props { get; set; } = new();
}
