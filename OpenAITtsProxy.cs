using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

public class OpenAITtsProxy
{
    private readonly ILogger<OpenAITtsProxy> _log;
    private readonly IConfiguration _cfg;
    private readonly IHttpClientFactory _httpFactory;
    private readonly PartitionedRateLimiter<string> _limiter;

    public OpenAITtsProxy(
        ILogger<OpenAITtsProxy> log,
        IConfiguration cfg,
        IHttpClientFactory httpFactory,
        PartitionedRateLimiter<string> limiter)
    {
        _log = log;
        _cfg = cfg;
        _httpFactory = httpFactory;
        _limiter = limiter;
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private sealed class TtsRequest
    {
        [JsonPropertyName("text")]
        public string? Text { get; set; }

        [JsonPropertyName("voice")]
        public string? Voice { get; set; } // e.g. "alloy"

        [JsonPropertyName("format")]
        public string? Format { get; set; } // "mp3" or "wav"

        [JsonPropertyName("speed")]
        public double? Speed { get; set; } // 0.25–4.0, default 1.0
    }

    [Function("OpenAITtsProxy")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", "get", Route = "openaittsproxy")] HttpRequestData req)
    {
        // ---- 1) Auth — header for POST, query param for GET
        string userId;
        try
        {
            if (req.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(req.Url.Query);
                var rawToken = q.TryGetValue("token", out var tv) ? (string?)tv.FirstOrDefault() : null;
                userId = AuthHelpers.RequireUserIdFromToken(rawToken ?? "");
            }
            else
            {
                userId = AuthHelpers.RequireUserIdFromRequest(req);
            }
        }
        catch (Microsoft.IdentityModel.Tokens.SecurityTokenException e)
        {
            return await Json(req, HttpStatusCode.Unauthorized, new { error = e.Message });
        }

        // ---- 2) Per-user rate limit
        using var lease = await _limiter.AcquireAsync(userId, 1);
        if (!lease.IsAcquired)
            return await Json(req, (HttpStatusCode)429, new { error = "Rate limit exceeded. Try again soon." });

        // ---- 3) Parse params — query string for GET, JSON body for POST
        string? text;
        string voice, format;
        double speed;

        if (req.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(req.Url.Query);
            text   = q.TryGetValue("text",   out var t) ? (string?)t.FirstOrDefault() : null;
            voice  = q.TryGetValue("voice",  out var v) ? (v.FirstOrDefault() ?? "shimmer") : "shimmer";
            format = q.TryGetValue("format", out var f) ? (f.FirstOrDefault() ?? "mp3")     : "mp3";
            speed  = q.TryGetValue("speed",  out var s) && double.TryParse(s.FirstOrDefault(), out var sp) ? sp : 1.0;
            text   = text?.Trim();
        }
        else
        {
            var raw = await new StreamReader(req.Body, Encoding.UTF8).ReadToEndAsync();
            if (string.IsNullOrWhiteSpace(raw))
                return await Json(req, HttpStatusCode.BadRequest, new { error = "Empty body" });

            TtsRequest? body;
            try { body = JsonSerializer.Deserialize<TtsRequest>(raw, JsonOpts); }
            catch { return await Json(req, HttpStatusCode.BadRequest, new { error = "Invalid JSON" }); }

            text   = body?.Text?.Trim();
            voice  = string.IsNullOrWhiteSpace(body?.Voice)  ? "shimmer" : body!.Voice!.Trim();
            format = string.IsNullOrWhiteSpace(body?.Format) ? "mp3"     : body!.Format!.Trim().ToLowerInvariant();
            speed  = body?.Speed is double sp2 && sp2 >= 0.25 && sp2 <= 4.0 ? sp2 : 1.0;
        }

        if (string.IsNullOrWhiteSpace(text))
            return await Json(req, HttpStatusCode.BadRequest, new { error = "Missing 'text'" });

        // Basic safety: keep payloads small-ish (adjust if you want)
        if (text.Length > 4000)
            return await Json(req, HttpStatusCode.BadRequest, new { error = "Text too long (max 4000 chars)" });

        // ---- 4) Azure config
        var azureKey      = _cfg["AZURE_OPENAI_API_KEY"];
        var azureEndpoint = _cfg["AZURE_OPENAI_ENDPOINT"]?.TrimEnd('/');
        var azureApiVer   = _cfg["AZURE_OPENAI_API_VERSION"];
        var ttsDeploy     = _cfg["AZURE_OPENAI_TTS_DEPLOYMENT"];

        if (string.IsNullOrWhiteSpace(azureKey))      return await Json(req, HttpStatusCode.InternalServerError, new { error = "Missing AZURE_OPENAI_API_KEY" });
        if (string.IsNullOrWhiteSpace(azureEndpoint)) return await Json(req, HttpStatusCode.InternalServerError, new { error = "Missing AZURE_OPENAI_ENDPOINT" });
        if (string.IsNullOrWhiteSpace(azureApiVer))   return await Json(req, HttpStatusCode.InternalServerError, new { error = "Missing AZURE_OPENAI_API_VERSION" });
        if (string.IsNullOrWhiteSpace(ttsDeploy))     return await Json(req, HttpStatusCode.InternalServerError, new { error = "Missing AZURE_OPENAI_TTS_DEPLOYMENT" });

        // ---- 5) Call Azure TTS
        // Azure OpenAI supports the OpenAI-style "audio/speech" route on the v1 surface.
        // We include api-version query param (your endpoint may require it).
        var url = $"{azureEndpoint}/openai/v1/audio/speech";

        var upstreamPayload = new
        {
            model = ttsDeploy,
            voice = voice,
            input = text,
            format = format,
            speed = speed
        };

        var http = _httpFactory.CreateClient();
        using var msg = new HttpRequestMessage(HttpMethod.Post, url);
        msg.Headers.TryAddWithoutValidation("api-key", azureKey);
        msg.Content = new StringContent(JsonSerializer.Serialize(upstreamPayload, JsonOpts), Encoding.UTF8, "application/json");

        HttpResponseMessage upstream;

        try
        {
            upstream = await http.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead);
            if (!upstream.IsSuccessStatusCode)
            {
                var err = await upstream.Content.ReadAsStringAsync();
                _log.LogWarning("Azure TTS failed. status={Status} body={Body}", (int)upstream.StatusCode, err);
                return await Json(req, (HttpStatusCode)upstream.StatusCode, new { error = "azure_tts_failed", details = err });
            }
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Azure TTS upstream call failed");
            return await Json(req, HttpStatusCode.BadGateway, new { error = "azure_upstream_failed", message = ex.Message });
        }

        // ---- 6) Stream audio bytes directly to client
        var res = req.CreateResponse(HttpStatusCode.OK);
        res.Headers.Add("Cache-Control", "no-store");

        // Set a reasonable content-type
        var ct = format == "wav" ? "audio/wav" : "audio/mpeg";
        res.Headers.Add("Content-Type", ct);

        await using var audioStream = await upstream.Content.ReadAsStreamAsync();
        await audioStream.CopyToAsync(res.Body);
        return res;
    }

    private static async Task<HttpResponseData> Json(HttpRequestData req, HttpStatusCode status, object obj)
    {
        var res = req.CreateResponse(status);
        res.Headers.Add("Content-Type", "application/json");
        await res.WriteStringAsync(JsonSerializer.Serialize(obj, JsonOpts));
        return res;
    }
}
