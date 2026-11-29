using System.Net;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Speaks a line from a villager in their own Azure Speech voice, the same
/// voice and SSML as their world's pre-recorded clips, so a free chat sounds
/// like the story: a Japanese-world villager (ja-JP voices), or someone in the
/// Chinese world (zh-CN voices). The app sends the line already split into
/// English and Japanese or Chinese parts (with each Japanese word's reading);
/// the SSML is built here, so clients never send markup. GET, so the app can
/// stream it.
/// </summary>
public class JapaneseSpeech
{
    private const string Format = "audio-24khz-96kbitrate-mono-mp3";
    private const int MaxChars = 700;
    private const int MaxParts = 80;
    private static readonly Regex VoiceName = new(@"^(ja-JP|zh-CN)-[A-Za-z0-9]+(:[A-Za-z]+)?$");
    private static readonly Regex Prosody = new(@"^[+-]?\d{1,2}%$");
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private sealed record Part(string T, bool Ja, string? Say);

    private readonly ILogger<JapaneseSpeech> _log;
    private readonly IConfiguration _cfg;
    private readonly IHttpClientFactory _httpFactory;
    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly JwtValidator _jwt;

    public JapaneseSpeech(ILogger<JapaneseSpeech> log, IConfiguration cfg, IHttpClientFactory httpFactory, PartitionedRateLimiter<string> limiter, JwtValidator jwt)
    {
        _log = log;
        _cfg = cfg;
        _jwt = jwt;
        _httpFactory = httpFactory;
        _limiter = limiter;
    }

    [Function("JapaneseSpeech")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "japanesespeech")] HttpRequestData req)
    {
        var q = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(req.Url.Query);
        string Param(string name) => q.TryGetValue(name, out var v) ? v.FirstOrDefault() ?? "" : "";

        // ---- 1) Auth: the same app token as the Responses proxy, in the query so the audio
        //      can be streamed by URL; then the shared per-user rate limit
        var principal = _jwt.Validate(Param("token"), out var why);
        if (principal is null) return await Text(req, HttpStatusCode.Unauthorized, "Invalid or expired token: " + why);
        var userId = principal.FindFirst("sub")?.Value
            ?? principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? "unknown";

        using var lease = await _limiter.AcquireAsync(userId, 1);
        if (!lease.IsAcquired) return await Text(req, (HttpStatusCode)429, "Rate limit exceeded. Try again soon.");

        // ---- 2) Validate: a Japanese or Mandarin voice, a small line, optional prosody
        var voice = Param("voice");
        if (!VoiceName.IsMatch(voice)) return await Text(req, HttpStatusCode.BadRequest, "Unsupported voice.");
        var rate = Param("rate");
        var pitch = Param("pitch");
        if ((rate != "" && !Prosody.IsMatch(rate)) || (pitch != "" && !Prosody.IsMatch(pitch)))
            return await Text(req, HttpStatusCode.BadRequest, "Invalid prosody.");

        List<Part>? parts;
        try { parts = JsonSerializer.Deserialize<List<Part>>(Param("parts"), JsonOpts); }
        catch { return await Text(req, HttpStatusCode.BadRequest, "Invalid parts."); }
        if (parts is null || parts.Count == 0 || parts.Count > MaxParts)
            return await Text(req, HttpStatusCode.BadRequest, "Missing or too many parts.");
        if (parts.Sum(p => (p.T?.Length ?? 0) + (p.Say?.Length ?? 0)) > MaxChars)
            return await Text(req, HttpStatusCode.BadRequest, "Line too long.");

        // ---- 3) SSML. Japanese: English and Japanese spans, Japanese words pinned to their
        //      readings. Mandarin: the whole line handed over as Mandarin (marked so, for a
        //      full DragonHD voice), so the English is read with a Mandarin speaker's accent,
        //      as the Chinese world's recordings are made.
        var mandarin = voice.StartsWith("zh-CN");
        var multilingual = !mandarin && (voice.Contains("DragonHD") || voice.Contains("Multilingual"));
        var body = new StringBuilder();
        foreach (var p in parts)
        {
            var text = SecurityElement.Escape(p.T ?? "") ?? "";
            if (p.Ja && !string.IsNullOrWhiteSpace(p.Say) && p.Say != p.T)
                text = $"<sub alias=\"{SecurityElement.Escape(p.Say)}\">{text}</sub>";
            body.Append(multilingual ? $"<lang xml:lang=\"{(p.Ja ? "ja-JP" : "en-US")}\">{text}</lang>" : text);
        }
        if (mandarin && (voice.Contains("DragonHDLatest") || voice.Contains("DragonHDOmni")))
            body.Insert(0, "<lang xml:lang=\"zh-CN\">").Append("</lang>");
        var shaped = rate == "" && pitch == ""
            ? body.ToString()
            : $"<prosody{(rate != "" ? $" rate=\"{rate}\"" : "")}{(pitch != "" ? $" pitch=\"{pitch}\"" : "")}>{body}</prosody>";
        var locale = mandarin ? "zh-CN" : multilingual ? "en-US" : "ja-JP";
        var ssml = $"<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xmlns:mstts=\"https://www.w3.org/2001/mstts\" xml:lang=\"{locale}\"><voice name=\"{voice}\">{shaped}</voice></speak>";

        // ---- 4) Azure Speech. The AI Services key works for speech too.
        var key = _cfg["AZURE_SPEECH_KEY"] ?? _cfg["AZURE_OPENAI_API_KEY"];
        var region = _cfg["AZURE_SPEECH_REGION"] ?? "eastus2";
        if (string.IsNullOrWhiteSpace(key)) return await Text(req, HttpStatusCode.InternalServerError, "Missing AZURE_SPEECH_KEY.");

        using var msg = new HttpRequestMessage(HttpMethod.Post, $"https://{region}.tts.speech.microsoft.com/cognitiveservices/v1");
        msg.Headers.TryAddWithoutValidation("Ocp-Apim-Subscription-Key", key);
        msg.Headers.TryAddWithoutValidation("X-Microsoft-OutputFormat", Format);
        msg.Headers.TryAddWithoutValidation("User-Agent", "TingJapaneseWorld");
        msg.Content = new StringContent(ssml, Encoding.UTF8, "application/ssml+xml");

        HttpResponseMessage upstream;
        try { upstream = await _httpFactory.CreateClient().SendAsync(msg, HttpCompletionOption.ResponseHeadersRead); }
        catch (Exception ex)
        {
            _log.LogError(ex, "Azure Speech call failed.");
            return await Text(req, HttpStatusCode.BadGateway, "Speech service unavailable.");
        }
        if (!upstream.IsSuccessStatusCode)
        {
            var detail = await upstream.Content.ReadAsStringAsync();
            _log.LogWarning("Azure Speech returned {Status}: {Detail}", (int)upstream.StatusCode, detail);
            return await Text(req, HttpStatusCode.BadGateway, $"Speech service returned {(int)upstream.StatusCode}.");
        }

        // ---- 5) Stream the audio straight through
        var res = req.CreateResponse(HttpStatusCode.OK);
        res.Headers.Add("Content-Type", "audio/mpeg");
        res.Headers.Add("Cache-Control", "private, max-age=86400");
        await using var audio = await upstream.Content.ReadAsStreamAsync();
        await audio.CopyToAsync(res.Body);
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
