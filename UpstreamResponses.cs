// Uncomment to turn on the OpenAI fallback (when Azure blocks on policy); Azure only otherwise.
//#define ENABLE_OPENAI_FALLBACK

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Sends a Responses API request to Azure OpenAI (OpenAI as a fallback when
/// enabled) and relays the answer, streamed or whole. Shared by the general
/// proxy and the free-talk endpoint, which builds its request itself.
/// </summary>
public static class UpstreamResponses
{
    public static async Task<HttpResponseData> Forward(HttpRequestData req, JsonObject node, IConfiguration _cfg, IHttpClientFactory _httpFactory, ILogger _log)
    {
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

    internal static async Task<HttpResponseData> Text(HttpRequestData req, HttpStatusCode code, string msg)
    {
        var r = req.CreateResponse(code);
        r.Headers.Add("Content-Type", "text/plain; charset=utf-8");
        await r.WriteStringAsync(msg);
        return r;
    }

    private static string EscapeJson(string s)
        => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
