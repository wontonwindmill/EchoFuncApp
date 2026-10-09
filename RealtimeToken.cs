using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

public class RealtimeToken
{
    private readonly ILogger<RealtimeToken> _log;
    private readonly IConfiguration _cfg;
    private readonly JwtValidator _jwt;

    public RealtimeToken(
        ILogger<RealtimeToken> log,
        IConfiguration cfg,
        JwtValidator jwt)
    {
        _log = log;
        _cfg = cfg;
        _jwt = jwt;
    }

    [Function("RealtimeToken")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post")] HttpRequestData req)
    {
        // ---- 1) Auth: Bearer JWT required
        if (!req.Headers.TryGetValues("Authorization", out var vals) ||
            vals.FirstOrDefault() is not string raw ||
            !raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return await Text(req, HttpStatusCode.Unauthorized, "Missing Bearer token.");
        }

        var token = raw["Bearer ".Length..];
        var principal = _jwt.Validate(token, out var why);
        if (principal is null)
        {
            return await Text(req, HttpStatusCode.Unauthorized, "Invalid or expired token: " + why);
        }

        // ---- 2) Read optional voice/model params from body
        string voice = "shimmer";
        string? requestedModel = null;
        try
        {
            var body = await new StreamReader(req.Body, Encoding.UTF8).ReadToEndAsync();
            if (!string.IsNullOrWhiteSpace(body))
            {
                var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var parsed = JsonSerializer.Deserialize<RealtimeTokenRequest>(body, opts);
                if (!string.IsNullOrWhiteSpace(parsed?.Voice)) voice = parsed.Voice;
                if (!string.IsNullOrWhiteSpace(parsed?.Model)) requestedModel = parsed.Model;
            }
        }
        catch { /* body is optional */ }

        // ---- 3) Azure OpenAI config
        var azureKey      = _cfg["AZURE_OPENAI_API_KEY"];
        var azureEndpoint = _cfg["AZURE_OPENAI_ENDPOINT"]?.TrimEnd('/');
        // Realtime requires a preview API version — separate from the Responses API version
        var apiVersion    = _cfg["AZURE_OPENAI_REALTIME_API_VERSION"] ?? "2025-04-01-preview";
        // Realtime needs a gpt-4o-realtime-preview deployment — may differ from the text deployment
        var deployment    = _cfg["AZURE_OPENAI_REALTIME_DEPLOYMENT"] ?? requestedModel ?? "gpt-4o-realtime-preview";

        if (string.IsNullOrWhiteSpace(azureKey))
            return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_OPENAI_API_KEY.");
        if (string.IsNullOrWhiteSpace(azureEndpoint))
            return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_OPENAI_ENDPOINT.");

        // ---- 4) Build WebSocket URL and return connection details
        // This Azure endpoint accepts api-key directly on the WebSocket connection —
        // no ephemeral token endpoint is needed. The API key is protected here
        // behind the caller's JWT, so it's safe to return for immediate use.
        var wsUrl = $"{azureEndpoint.Replace("https://", "wss://")}/openai/v1/realtime?model={deployment}";

        var resp = req.CreateResponse(HttpStatusCode.OK);
        resp.Headers.Add("Content-Type", "application/json");
        await resp.WriteStringAsync(JsonSerializer.Serialize(new
        {
            token = azureKey,   // used as api-key header on the WebSocket
            wsUrl,
            deployment,
            voice,
        }));
        return resp;
    }

    private static async Task<HttpResponseData> Text(HttpRequestData req, HttpStatusCode code, string msg)
    {
        var r = req.CreateResponse(code);
        r.Headers.Add("Content-Type", "text/plain; charset=utf-8");
        await r.WriteStringAsync(msg);
        return r;
    }
}

internal class RealtimeTokenRequest
{
    public string? Voice { get; set; }
    public string? Model { get; set; }
}
