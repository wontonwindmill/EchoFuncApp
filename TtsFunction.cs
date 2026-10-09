using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens; // for SecurityTokenException

public sealed class TtsFunction
{
    private readonly ILogger _log;

    private static readonly HttpClient _http = new HttpClient(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public TtsFunction(ILoggerFactory loggerFactory)
    {
        _log = loggerFactory.CreateLogger<TtsFunction>();
    }

    private sealed record TtsRequest(string text, string? voice, string? format);

    [Function("Tts")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "get", Route = "tts")] HttpRequestData req)
    {
        try
        {
            // ✅ AUTH GATE (JWT) — header for POST, query param for GET
            string userId;
            try
            {
                if (req.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                {
                    var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(req.Url.Query);
                    var rawToken = query.TryGetValue("token", out var t) ? (string?)t.FirstOrDefault() : null;
                    userId = AuthHelpers.RequireUserIdFromToken(rawToken ?? "");
                }
                else
                {
                    userId = AuthHelpers.RequireUserIdFromRequest(req);
                }
            }
            catch (SecurityTokenException e)
            {
                _log.LogWarning(e, "Unauthorized TTS request.");
                return await JsonError(req, HttpStatusCode.Unauthorized, "Unauthorized");
            }
            catch (InvalidOperationException e)
            {
                _log.LogError(e, "Auth not configured.");
                return await JsonError(req, HttpStatusCode.InternalServerError, "Auth not configured.");
            }

            _log.LogInformation("TTS request authorized for user {UserId}", userId);

            // 1) Parse request — query params for GET, JSON body for POST
            TtsRequest? input;
            if (req.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                var query   = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(req.Url.Query);
                var qText   = query.TryGetValue("text",   out var tv) ? (string?)tv.FirstOrDefault() : null;
                var qVoice  = query.TryGetValue("voice",  out var vv) ? (string?)vv.FirstOrDefault() : null;
                var qFormat = query.TryGetValue("format", out var fv) ? (string?)fv.FirstOrDefault() : null;
                input = new TtsRequest(qText ?? "", qVoice, qFormat);
            }
            else
            {
                string body = await new StreamReader(req.Body).ReadToEndAsync();
                if (string.IsNullOrWhiteSpace(body))
                    return await JsonError(req, HttpStatusCode.BadRequest, "Missing JSON body.");
                try
                {
                    input = JsonSerializer.Deserialize<TtsRequest>(body, JsonOpts);
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "Invalid JSON body.");
                    return await JsonError(req, HttpStatusCode.BadRequest, "Invalid JSON.");
                }
            }

            if (input is null || string.IsNullOrWhiteSpace(input.text))
                return await JsonError(req, HttpStatusCode.BadRequest, "Missing required field: text.");

            string voice = string.IsNullOrWhiteSpace(input.voice) ? "alloy" : input.voice!;
            string format = string.IsNullOrWhiteSpace(input.format) ? "wav" : input.format!;

            // 2) Load env config
            string? endpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT");
            string? deployment = Environment.GetEnvironmentVariable("AZURE_OPENAI_TTS_DEPLOYMENT");
            string? apiKey = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY");
            string apiVersion = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_VERSION") ?? "2025-03-01-preview";

            if (string.IsNullOrWhiteSpace(endpoint) ||
                string.IsNullOrWhiteSpace(deployment) ||
                string.IsNullOrWhiteSpace(apiKey))
            {
                _log.LogError("TTS server not configured.");
                return await JsonError(
                    req,
                    HttpStatusCode.InternalServerError,
                    "Server not configured. Set AZURE_OPENAI_ENDPOINT, AZURE_OPENAI_TTS_DEPLOYMENT, AZURE_OPENAI_API_KEY.");
            }

            // 3) Build upstream URL
            string url =
                $"{endpoint.TrimEnd('/')}/openai/deployments/{deployment}/audio/speech?api-version={Uri.EscapeDataString(apiVersion)}";

            // 4) Build upstream payload
            var payload = new
            {
                model = "gpt-4o-mini-tts",
                input = input.text,
                voice = voice,
                format = format
            };

            using var msg = new HttpRequestMessage(HttpMethod.Post, url);
            msg.Headers.Accept.Clear();
            msg.Headers.Add("api-key", apiKey);
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            msg.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOpts), Encoding.UTF8, "application/json");

            // 5) Call upstream
            HttpResponseMessage upstream;
            try
            {
                upstream = await _http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead);
            }
            catch (Exception e)
            {
                _log.LogError(e, "Failed to reach Azure OpenAI TTS endpoint.");
                return await JsonError(req, HttpStatusCode.BadGateway, "Failed to reach TTS service.");
            }

            // 6) Handle non-2xx
            if (!upstream.IsSuccessStatusCode)
            {
                string errText = await upstream.Content.ReadAsStringAsync();
                _log.LogWarning("Upstream TTS error {Status}: {Body}", (int)upstream.StatusCode, errText);

                var resp = req.CreateResponse(upstream.StatusCode);
                resp.Headers.Add("Content-Type", "application/json");
                await resp.WriteStringAsync(errText);
                return resp;
            }

            // 7) Stream audio bytes directly — no buffer, client starts receiving immediately
            var outResp = req.CreateResponse(HttpStatusCode.OK);
            outResp.Headers.Add("Cache-Control", "no-store");
            string? contentType = upstream.Content.Headers.ContentType?.ToString();
            outResp.Headers.Add("Content-Type", contentType ?? "audio/mp3");

            await using var audioStream = await upstream.Content.ReadAsStreamAsync();
            await audioStream.CopyToAsync(outResp.Body);
            return outResp;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Tts crashed.");
            return await JsonError(req, HttpStatusCode.InternalServerError, "Tts crashed.");
        }
    }

    private static async Task<HttpResponseData> JsonError(HttpRequestData req, HttpStatusCode code, string message)
    {
        var resp = req.CreateResponse(code);
        resp.Headers.Add("Content-Type", "application/json");
        await resp.WriteStringAsync($@"{{""error"":{JsonSerializer.Serialize(message)}}}");
        return resp;
    }
}
