// Comment this line out to disable OpenAI fallback (Azure-only testing).
//#define ENABLE_OPENAI_FALLBACK

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

public class OpenAIResponsesProxy
{
    private readonly ILogger<OpenAIResponsesProxy> _log;
    private readonly IConfiguration _cfg;
    private readonly JwtValidator _jwt;
    private readonly IHttpClientFactory _httpFactory;
    private readonly PartitionedRateLimiter<string> _limiter;

    public OpenAIResponsesProxy(
        ILogger<OpenAIResponsesProxy> log,
        IConfiguration cfg,
        JwtValidator jwt,
        IHttpClientFactory httpFactory,
        PartitionedRateLimiter<string> limiter)
    {
        _log = log;
        _cfg = cfg;
        _jwt = jwt;
        _httpFactory = httpFactory;
        _limiter = limiter;
    }

    [Function("OpenAIResponsesProxy")]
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

        var sub = principal.FindFirst("sub")?.Value
               ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
               ?? "unknown";

        // ---- 2) Per-user rate limit
        using var lease = await _limiter.AcquireAsync(sub, 1);
        if (!lease.IsAcquired)
        {
            return await Text(req, (HttpStatusCode)429, "Rate limit exceeded. Try again soon.");
        }

        // ---- 3) Read & parse JSON body
        var body = await new StreamReader(req.Body, Encoding.UTF8).ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(body))
        {
            return await Text(req, HttpStatusCode.BadRequest, "Empty body.");
        }

        JsonObject node;
        try
        {
            node = JsonNode.Parse(body) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return await Text(req, HttpStatusCode.BadRequest, "Invalid JSON.");
        }

        // ---- 4) Strict validation for Responses API (no shims)
        if (!node.TryGetPropertyValue("model", out var modelNode) ||
            string.IsNullOrWhiteSpace(modelNode?.ToString()))
        {
            return await Text(req, HttpStatusCode.BadRequest,
                "Missing 'model' (e.g., \"gpt-4.1\"). Use Responses API shape.");
        }

        if (node.TryGetPropertyValue("messages", out _))
            return await Text(req, HttpStatusCode.BadRequest, "Unsupported parameter: 'messages'. Use 'input'.");

        if (node.TryGetPropertyValue("response_format", out _))
            return await Text(req, HttpStatusCode.BadRequest, "Unsupported parameter: 'response_format'. Use 'text.format'.");

        if (node.TryGetPropertyValue("max_tokens", out _))
            return await Text(req, HttpStatusCode.BadRequest, "Unsupported parameter: 'max_tokens'. Use 'max_output_tokens'.");

        if (!node.TryGetPropertyValue("input", out var inputNode) || inputNode is not JsonArray)
        {
            return await Text(req, HttpStatusCode.BadRequest,
                "Missing or invalid 'input'. Provide an array of {role, content} items.");
        }

        if (node.TryGetPropertyValue("text", out var textNode) && textNode is not null)
        {
            if (textNode is not JsonObject textObj)
                return await Text(req, HttpStatusCode.BadRequest, "'text' must be an object.");

            if (textObj.TryGetPropertyValue("format", out var fmtNode) &&
                fmtNode is not null &&
                fmtNode is not JsonObject)
            {
                return await Text(req, HttpStatusCode.BadRequest, "'text.format' must be an object.");
            }
        }

        // ---- 5) Config: Azure (primary) + OpenAI (fallback)
        var azureKey       = _cfg["AZURE_OPENAI_API_KEY"];
        var azureEndpoint  = _cfg["AZURE_OPENAI_ENDPOINT"]?.TrimEnd('/');
        var azureApiVer    = _cfg["AZURE_OPENAI_API_VERSION"];     // you have: 2024-10-21
        var azureDeploy    = _cfg["AZURE_OPENAI_DEPLOYMENT"];      // deployment name

        if (string.IsNullOrWhiteSpace(azureKey))      return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_OPENAI_API_KEY.");
        if (string.IsNullOrWhiteSpace(azureEndpoint)) return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_OPENAI_ENDPOINT.");
        if (string.IsNullOrWhiteSpace(azureApiVer))   return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_OPENAI_API_VERSION.");
        if (string.IsNullOrWhiteSpace(azureDeploy))   return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_OPENAI_DEPLOYMENT.");

#if ENABLE_OPENAI_FALLBACK
        var openaiKey  = _cfg["OPENAI_API_KEY"];
        var openaiBase = _cfg["OPENAI_API_BASE"]?.TrimEnd('/') ?? "https://api.openai.com";
        if (string.IsNullOrWhiteSpace(openaiKey))
            return await Text(req, HttpStatusCode.InternalServerError, "Missing OPENAI_API_KEY (fallback enabled).");
#endif

        // ---- 6) Streaming?
        var wantsStream = node.TryGetPropertyValue("stream", out var s) && s?.GetValue<bool>() == true;

        // Keep original model for fallback (OpenAI wants real model names)
        var originalModel = node["model"]?.ToString() ?? "";

        // Azure "model" should be the *deployment name* in practice for the Azure endpoint.
        // (If your Azure endpoint accepts raw model IDs, you can remove this rewrite.)
        node["model"] = azureDeploy;

        var jsonForAzure = node.ToJsonString(new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        });

        // Prepare HTTP
        var http = _httpFactory.CreateClient();

        async Task<(HttpResponseMessage resp, string body)> SendAsync(HttpRequestMessage msg, bool stream)
        {
            var resp = await http.SendAsync(
                msg,
                stream ? HttpCompletionOption.ResponseHeadersRead
                       : HttpCompletionOption.ResponseContentRead);

            // If failing (or non-stream), read body for diagnostics/fallback checks
            if (!resp.IsSuccessStatusCode || !stream)
            {
                var b = await resp.Content.ReadAsStringAsync();
                return (resp, b);
            }

            return (resp, "");
        }

        static bool IsAzurePolicyOrFilterBlock(HttpStatusCode status, string body)
        {
            // Azure commonly blocks with 400/403; body often contains content_filter / ResponsibleAIPolicyViolation.
            if ((int)status != 400 && (int)status != 403) return false;
            if (string.IsNullOrWhiteSpace(body)) return false;

            return body.Contains("content_filter", StringComparison.OrdinalIgnoreCase)
                || body.Contains("ResponsibleAIPolicyViolation", StringComparison.OrdinalIgnoreCase)
                || body.Contains("content management policy", StringComparison.OrdinalIgnoreCase);
        }

        // ---- 7) Call Azure Responses API
        // Using your existing env vars: endpoint + api-version in query string
        var azureUrl = $"{azureEndpoint}/openai/v1/responses";

        HttpResponseMessage upstream;
        string upstreamBody;

        try
        {
            using var msgAzure = new HttpRequestMessage(HttpMethod.Post, azureUrl);
            msgAzure.Headers.TryAddWithoutValidation("api-key", azureKey);
            msgAzure.Content = new StringContent(jsonForAzure, Encoding.UTF8, "application/json");

            (upstream, upstreamBody) = await SendAsync(msgAzure, wantsStream);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Azure upstream call failed.");
            // Treat transport errors like a 502 from upstream
            upstream = new HttpResponseMessage(HttpStatusCode.BadGateway)
            {
                Content = new StringContent($"{{\"error\":\"azure_upstream_failed\",\"message\":\"{EscapeJson(ex.Message)}\"}}", Encoding.UTF8, "application/json")
            };
            upstreamBody = await upstream.Content.ReadAsStringAsync();
        }

        var usedFallback = false;

#if ENABLE_OPENAI_FALLBACK
        // ---- 8) Fallback decision (only when Azure blocks due to policy/filter)
        // IMPORTANT: We only fallback when Azure did NOT succeed (no mid-stream switching).
        if (!upstream.IsSuccessStatusCode && IsAzurePolicyOrFilterBlock(upstream.StatusCode, upstreamBody))
        {
            usedFallback = true;

            // Restore original model for OpenAI call
            node["model"] = originalModel;

            var jsonForOpenAI = node.ToJsonString(new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                WriteIndented = false
            });

            try
            {
                using var msgOpenAI = new HttpRequestMessage(HttpMethod.Post, $"{openaiBase}/v1/responses");
                msgOpenAI.Headers.TryAddWithoutValidation("Authorization", $"Bearer {openaiKey}");
                msgOpenAI.Content = new StringContent(jsonForOpenAI, Encoding.UTF8, "application/json");

                (upstream, upstreamBody) = await SendAsync(msgOpenAI, wantsStream);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "OpenAI fallback call failed.");
                return await Text(req, HttpStatusCode.BadGateway, $"Azure blocked (policy/filter) AND OpenAI fallback failed: {ex.Message}");
            }
        }
#endif

        // ---- 9) Relay response (JSON or SSE stream)
        var clientResp = req.CreateResponse((HttpStatusCode)upstream.StatusCode);
        clientResp.Headers.Add("x-upstream", usedFallback ? "openai-v1-responses" : "azure-openai-v1-responses");
        clientResp.Headers.Add("x-upstream-status", ((int)upstream.StatusCode).ToString());

        // If streaming success, passthrough the upstream stream
        if (wantsStream && upstream.IsSuccessStatusCode)
        {
            clientResp.Headers.Add("Cache-Control", "no-cache");
            clientResp.Headers.Add("Connection", "keep-alive");
            clientResp.Headers.Add("Content-Type", "text/event-stream");

            await using var inStream = await upstream.Content.ReadAsStreamAsync();
            await inStream.CopyToAsync(clientResp.Body);
            return clientResp;
        }

        // Non-stream (or error): write the already-read body if we have it
        if (string.IsNullOrWhiteSpace(upstreamBody))
            upstreamBody = await upstream.Content.ReadAsStringAsync();

        await clientResp.WriteStringAsync(string.IsNullOrWhiteSpace(upstreamBody) ? "(empty upstream body)" : upstreamBody);
        return clientResp;
    }

    // ----------------- helpers -----------------

    private static async Task<HttpResponseData> Text(HttpRequestData req, HttpStatusCode code, string msg)
    {
        var r = req.CreateResponse(code);
        r.Headers.Add("Content-Type", "text/plain; charset=utf-8");
        await r.WriteStringAsync(msg);
        return r;
    }

    private static string EscapeJson(string s)
        => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
