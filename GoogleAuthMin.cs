using System.Net;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;

// Android sign-in. The app sends the Google ID token from Google Sign-In; we
// verify it and mint our own access token, the same shape as auth/apple_min.
public class AuthGoogleMin
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Function("auth-google-min")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "auth/google_min")] HttpRequestData req)
    {
        var body = await new StreamReader(req.Body).ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(body))
            return await Json(req, HttpStatusCode.BadRequest, new { error = "Empty body" });

        string? idToken;
        try
        {
            using var doc = JsonDocument.Parse(body);
            idToken = doc.RootElement.TryGetProperty("idToken", out var tokenEl) ? tokenEl.GetString() : null;
        }
        catch (JsonException) { return await Json(req, HttpStatusCode.BadRequest, new { error = "Invalid JSON" }); }

        if (string.IsNullOrWhiteSpace(idToken))
            return await Json(req, HttpStatusCode.BadRequest, new { error = "Missing idToken" });

        // The app requests the token for the Web client ID, so that is its audience.
        var clientId = Environment.GetEnvironmentVariable("GOOGLE_WEB_CLIENT_ID");
        if (string.IsNullOrWhiteSpace(clientId))
            throw new InvalidOperationException("Missing env var: GOOGLE_WEB_CLIENT_ID");

        string googleSub;
        try { googleSub = await IdTokenVerifier.Google.VerifyAsync(idToken, clientId); }
        catch (SecurityTokenException) { return await Json(req, HttpStatusCode.Unauthorized, new { error = "Invalid Google token" }); }
        catch (ArgumentException) { return await Json(req, HttpStatusCode.Unauthorized, new { error = "Invalid Google token" }); }

        var userId = $"google:{googleSub}";
        var accessToken = AuthAppleMin.MintAccessToken(userId);
        return await Json(req, HttpStatusCode.OK, new { accessToken, userId });
    }

    private static async Task<HttpResponseData> Json(HttpRequestData req, HttpStatusCode status, object obj)
    {
        var res = req.CreateResponse(status);
        res.Headers.Add("Content-Type", "application/json");
        await res.WriteStringAsync(JsonSerializer.Serialize(obj, JsonOpts));
        return res;
    }
}
