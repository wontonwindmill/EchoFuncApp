using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// POST /api/talk: a free talk's next line. The app sends the talk (its
/// setting, tasks, words and what's been said); the instructions, notes and
/// answer shape are put together here, so they aren't in the app, and the
/// endpoint only ever plays a character in a talk.
/// </summary>
public class Talk
{
    private const string Model = "gpt-4.1";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString };

    private readonly ILogger<Talk> _log;
    private readonly IConfiguration _cfg;
    private readonly JwtValidator _jwt;
    private readonly IHttpClientFactory _httpFactory;
    private readonly PartitionedRateLimiter<string> _limiter;

    public Talk(ILogger<Talk> log, IConfiguration cfg, JwtValidator jwt, IHttpClientFactory httpFactory, PartitionedRateLimiter<string> limiter)
    {
        _log = log;
        _cfg = cfg;
        _jwt = jwt;
        _httpFactory = httpFactory;
        _limiter = limiter;
    }

    [Function("Talk")]
    public async Task<HttpResponseData> Run([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "talk")] HttpRequestData req)
    {
        if (!req.Headers.TryGetValues("Authorization", out var vals) || vals.FirstOrDefault() is not string raw || !raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return await UpstreamResponses.Text(req, HttpStatusCode.Unauthorized, "Missing Bearer token.");
        var principal = _jwt.Validate(raw["Bearer ".Length..], out var why);
        if (principal is null)
            return await UpstreamResponses.Text(req, HttpStatusCode.Unauthorized, "Invalid or expired token: " + why);
        var sub = principal.FindFirst("sub")?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "unknown";

        using var lease = await _limiter.AcquireAsync(sub, 1);
        if (!lease.IsAcquired) return await UpstreamResponses.Text(req, (HttpStatusCode)429, "Rate limit exceeded. Try again soon.");

        TalkRequest? talk;
        try { talk = await JsonSerializer.DeserializeAsync<TalkRequest>(req.Body, Json); }
        catch (JsonException) { return await UpstreamResponses.Text(req, HttpStatusCode.BadRequest, "Invalid JSON."); }
        if (talk is null) return await UpstreamResponses.Text(req, HttpStatusCode.BadRequest, "Empty body.");
        if (TalkPrompt.Problem(talk) is string problem) return await UpstreamResponses.Text(req, HttpStatusCode.BadRequest, problem);

        // (Something said that sounds like they might hurt themselves: not answered. The app shows where to find help.)
        if (await TalkSafety.Stop(talk, _cfg, _httpFactory, _log) is string how)
        {
            _log.LogWarning("Free talk stopped for safety ({How})", how);
            var stop = req.CreateResponse(HttpStatusCode.OK);
            stop.Headers.Add("Content-Type", "application/json; charset=utf-8");
            await stop.WriteStringAsync("{\"safety\":\"crisis\"}");
            return stop;
        }

        var node = new JsonObject
        {
            ["model"] = Model,
            ["input"] = TalkPrompt.Input(talk),
            ["temperature"] = 0.8,
            ["max_output_tokens"] = 300,
            ["text"] = new JsonObject { ["format"] = new JsonObject { ["type"] = "json_schema", ["name"] = "talk_reply", ["strict"] = true, ["schema"] = TalkPrompt.Schema(talk) } },
        };
        if (talk.Stream) node["stream"] = true;
        return await UpstreamResponses.Forward(req, node, _cfg, _httpFactory, _log);
    }
}
