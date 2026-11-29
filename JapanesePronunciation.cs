using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Scores how well a player said a Japanese sentence out loud, for the
/// Japanese world's speaking practice. The app sends a short WAV (16 kHz,
/// 16-bit mono PCM) and the sentence it expected; Azure Speech's pronunciation
/// assessment hears it and scores it, word by word. Only Japanese text up to a
/// short sentence is accepted, so this can't be used as a general recognizer.
/// </summary>
public class JapanesePronunciation
{
    private const int MaxAudioBytes = 16000 * 2 * 12 + 1024;   // twelve seconds, and the WAV header
    private const int MaxTextChars = 40;
    private static readonly Regex JapaneseOnly = new(@"^[々぀-ヿ㐀-䶿一-鿿、。！？!?ー\s]+$");

    private readonly ILogger<JapanesePronunciation> _log;
    private readonly IConfiguration _cfg;
    private readonly IHttpClientFactory _httpFactory;
    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly JwtValidator _jwt;

    public JapanesePronunciation(ILogger<JapanesePronunciation> log, IConfiguration cfg, IHttpClientFactory httpFactory, PartitionedRateLimiter<string> limiter, JwtValidator jwt)
    {
        _log = log;
        _cfg = cfg;
        _jwt = jwt;
        _httpFactory = httpFactory;
        _limiter = limiter;
    }

    [Function("JapanesePronunciation")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "japanesepronunciation")] HttpRequestData req)
    {
        // ---- 1) Auth: the app's Bearer token, then the shared per-user rate limit
        if (!req.Headers.TryGetValues("Authorization", out var vals) ||
            vals.FirstOrDefault() is not string raw ||
            !raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return await Text(req, HttpStatusCode.Unauthorized, "Missing Bearer token.");
        var principal = _jwt.Validate(raw["Bearer ".Length..], out var why);
        if (principal is null) return await Text(req, HttpStatusCode.Unauthorized, "Invalid or expired token: " + why);
        var userId = principal.FindFirst("sub")?.Value
            ?? principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? "unknown";
        using var lease = await _limiter.AcquireAsync(userId, 1);
        if (!lease.IsAcquired) return await Text(req, (HttpStatusCode)429, "Rate limit exceeded. Try again soon.");

        // ---- 2) Validate: a short Japanese sentence, and a short WAV
        var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(req.Url.Query);
        var text = q.TryGetValue("text", out var t) ? t.FirstOrDefault() ?? "" : "";
        if (text.Length == 0 || text.Length > MaxTextChars || !JapaneseOnly.IsMatch(text))
            return await Text(req, HttpStatusCode.BadRequest, "Expected a short Japanese sentence.");
        using var buffer = new MemoryStream();
        await req.Body.CopyToAsync(buffer);
        var audio = buffer.ToArray();
        if (audio.Length < 1000 || audio.Length > MaxAudioBytes) return await Text(req, HttpStatusCode.BadRequest, "Audio is missing or too long.");
        if (Encoding.ASCII.GetString(audio, 0, 4) != "RIFF" || Encoding.ASCII.GetString(audio, 8, 4) != "WAVE")
            return await Text(req, HttpStatusCode.BadRequest, "Expected WAV audio.");

        // ---- 3) Azure Speech: recognize it, scored against the sentence it should be
        var key = _cfg["AZURE_SPEECH_KEY"] ?? _cfg["AZURE_OPENAI_API_KEY"];
        var region = _cfg["AZURE_SPEECH_REGION"] ?? "eastus2";
        if (string.IsNullOrWhiteSpace(key)) return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_SPEECH_KEY.");
        var assessment = JsonSerializer.Serialize(new
        {
            ReferenceText = text,
            GradingSystem = "HundredMark",
            Granularity = "Word",
            Dimension = "Comprehensive",
            EnableMiscue = true,
        });
        using var msg = new HttpRequestMessage(HttpMethod.Post,
            $"https://{region}.stt.speech.microsoft.com/speech/recognition/conversation/cognitiveservices/v1?language=ja-JP&format=detailed");
        msg.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", key);
        msg.Headers.TryAddWithoutValidation("Pronunciation-Assessment", Convert.ToBase64String(Encoding.UTF8.GetBytes(assessment)));
        msg.Headers.TryAddWithoutValidation("Accept", "application/json");
        msg.Content = new ByteArrayContent(audio);
        msg.Content.Headers.TryAddWithoutValidation("Content-Type", "audio/wav; codecs=audio/pcm; samplerate=16000");

        HttpResponseMessage upstream;
        try { upstream = await _httpFactory.CreateClient().SendAsync(msg); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Azure Speech recognition failed.");
            return await Text(req, HttpStatusCode.BadGateway, "Speech service unavailable.");
        }
        var body = await upstream.Content.ReadAsStringAsync();
        if (!upstream.IsSuccessStatusCode)
        {
            _log.LogWarning("Azure Speech returned {Status}: {Detail}", (int)upstream.StatusCode, body);
            return await Text(req, HttpStatusCode.BadGateway, $"Speech service returned {(int)upstream.StatusCode}.");
        }

        // ---- 4) Just the scores the app shows: overall, and each word
        var root = JsonNode.Parse(body);
        var best = root?["NBest"]?[0];
        var result = new JsonObject
        {
            ["heard"] = root?["DisplayText"]?.GetValue<string>() ?? "",
            ["score"] = Number(best?["PronScore"]),
            ["accuracy"] = Number(best?["AccuracyScore"]),
            ["fluency"] = Number(best?["FluencyScore"]),
            ["completeness"] = Number(best?["CompletenessScore"]),
            ["words"] = new JsonArray((best?["Words"]?.AsArray() ?? new JsonArray()).Select(w => (JsonNode)new JsonObject
            {
                ["word"] = w?["Word"]?.GetValue<string>() ?? "",
                ["score"] = Number(w?["AccuracyScore"]),
                ["error"] = w?["ErrorType"]?.GetValue<string>() ?? "None",
            }).ToArray()),
        };
        var res = req.CreateResponse(HttpStatusCode.OK);
        res.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await res.WriteStringAsync(result.ToJsonString());
        return res;
    }

    private static double Number(JsonNode? node) => node is null ? 0 : node.GetValue<double>();

    private static async Task<HttpResponseData> Text(HttpRequestData req, HttpStatusCode code, string message)
    {
        var r = req.CreateResponse(code);
        r.Headers.Add("Content-Type", "text/plain; charset=utf-8");
        await r.WriteStringAsync(message);
        return r;
    }
}
