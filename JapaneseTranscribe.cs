using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Turns what a player said into text, for speaking a reply in the Japanese
/// world's free chats. Players mix English and Japanese ("I'd like a
/// dorayaki, ありがとう!"), so this uses Azure Speech's fast transcription
/// with no fixed language: it follows the speaker from one to the other. The
/// app sends a short WAV (16 kHz, 16-bit mono PCM) and gets back the text.
/// </summary>
public class JapaneseTranscribe
{
    private const int MaxAudioBytes = 16000 * 2 * 20 + 1024;   // twenty seconds, and the WAV header
    private const string ApiVersion = "2025-10-15";

    private readonly ILogger<JapaneseTranscribe> _log;
    private readonly IConfiguration _cfg;
    private readonly IHttpClientFactory _httpFactory;
    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly JwtValidator _jwt;

    public JapaneseTranscribe(ILogger<JapaneseTranscribe> log, IConfiguration cfg, IHttpClientFactory httpFactory, PartitionedRateLimiter<string> limiter, JwtValidator jwt)
    {
        _log = log;
        _cfg = cfg;
        _jwt = jwt;
        _httpFactory = httpFactory;
        _limiter = limiter;
    }

    [Function("JapaneseTranscribe")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "japanesetranscribe")] HttpRequestData req)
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

        // ---- 2) Validate: a short WAV
        using var buffer = new MemoryStream();
        await req.Body.CopyToAsync(buffer);
        var audio = buffer.ToArray();
        if (audio.Length < 1000 || audio.Length > MaxAudioBytes) return await Text(req, HttpStatusCode.BadRequest, "Audio is missing or too long.");
        if (Encoding.ASCII.GetString(audio, 0, 4) != "RIFF" || Encoding.ASCII.GetString(audio, 8, 4) != "WAVE")
            return await Text(req, HttpStatusCode.BadRequest, "Expected WAV audio.");

        // ---- 3) Azure Speech fast transcription, any language (English and Japanese mixed)
        var key = _cfg["AZURE_SPEECH_KEY"] ?? _cfg["AZURE_OPENAI_API_KEY"];
        var region = _cfg["AZURE_SPEECH_REGION"] ?? "eastus2";
        if (string.IsNullOrWhiteSpace(key)) return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_SPEECH_KEY.");
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(audio);
        file.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(file, "audio", "speech.wav");
        form.Add(new StringContent("{}", Encoding.UTF8, "application/json"), "definition");
        using var msg = new HttpRequestMessage(HttpMethod.Post,
            $"https://{region}.api.cognitive.microsoft.com/speechtotext/transcriptions:transcribe?api-version={ApiVersion}");
        msg.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", key);
        msg.Content = form;

        HttpResponseMessage upstream;
        try { upstream = await _httpFactory.CreateClient().SendAsync(msg); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Azure Speech transcription failed.");
            return await Text(req, HttpStatusCode.BadGateway, "Speech service unavailable.");
        }
        var body = await upstream.Content.ReadAsStringAsync();
        if (!upstream.IsSuccessStatusCode)
        {
            _log.LogWarning("Azure Speech returned {Status}: {Detail}", (int)upstream.StatusCode, body);
            return await Text(req, HttpStatusCode.BadGateway, $"Speech service returned {(int)upstream.StatusCode}.");
        }

        // ---- 4) Just the text
        var phrases = JsonNode.Parse(body)?["combinedPhrases"]?.AsArray() ?? new JsonArray();
        var text = string.Join(" ", phrases.Select(p => p?["text"]?.GetValue<string>() ?? "").Where(t => t.Length > 0));
        var res = req.CreateResponse(HttpStatusCode.OK);
        res.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await res.WriteStringAsync(new JsonObject { ["text"] = text }.ToJsonString());
        return res;
    }

    private static async Task<HttpResponseData> Text(HttpRequestData req, HttpStatusCode code, string message)
    {
        var r = req.CreateResponse(code);
        r.Headers.Add("Content-Type", "text/plain; charset=utf-8");
        await r.WriteStringAsync(message);
        return r;
    }
}
