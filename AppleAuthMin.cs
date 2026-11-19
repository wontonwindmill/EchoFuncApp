using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;

public class AuthAppleMin
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [Function("auth-apple-min")]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "auth/apple_min")] HttpRequestData req)
    {
        var body = await new StreamReader(req.Body).ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(body))
            return await Json(req, HttpStatusCode.BadRequest, new { error = "Empty body" });

        string? identityToken;
        try
        {
            using var doc = JsonDocument.Parse(body);
            identityToken = doc.RootElement.TryGetProperty("identityToken", out var tokenEl) ? tokenEl.GetString() : null;
        }
        catch (JsonException) { return await Json(req, HttpStatusCode.BadRequest, new { error = "Invalid JSON" }); }

        if (string.IsNullOrWhiteSpace(identityToken))
            return await Json(req, HttpStatusCode.BadRequest, new { error = "Missing identityToken" });

        // The token must be Apple's, signed with Apple's published keys, for us, and in date. Its audience is the
        // iOS app's bundle id, or (on the web, Ting Studio) the Services ID, if one is set.
        string appleSub;
        try { appleSub = await IdTokenVerifier.Apple.VerifyAsync(identityToken, AppleAudiences()); }
        catch (SecurityTokenException) { return await Json(req, HttpStatusCode.Unauthorized, new { error = "Invalid Apple token" }); }
        catch (ArgumentException) { return await Json(req, HttpStatusCode.Unauthorized, new { error = "Invalid Apple token" }); }

        // The account is Apple's user id, as it always has been (so existing accounts are the same).
        var userId = $"apple:{appleSub}";

        // The app's own token for that account.
        var accessToken = MintAccessToken(userId);

        return await Json(req, HttpStatusCode.OK, new { accessToken, userId });
    }

    internal static string MintAccessToken(string userId)
    {
        var secret = GetEnv("APP_JWT_SECRET");
        var issuer = GetEnv("APP_JWT_ISSUER");
        var audience = GetEnv("APP_JWT_AUDIENCE");

        var keyBytes = Convert.FromBase64String(secret);
        var signingKey = new SymmetricSecurityKey(keyBytes);
        var creds = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);

        var now = DateTimeOffset.UtcNow;

        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, userId),
            },
            notBefore: now.UtcDateTime,
            expires: now.AddHours(6).UtcDateTime,  // keep it simple for now
            signingCredentials: creds
        );

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    /// Who Apple's tokens may be for: the iOS app (APPLE_BUNDLE_ID, else its bundle id), and the web's Services ID
    /// (APPLE_SERVICES_ID), if one is set.
    private static string[] AppleAudiences()
    {
        var bundle = Environment.GetEnvironmentVariable("APPLE_BUNDLE_ID");
        var services = Environment.GetEnvironmentVariable("APPLE_SERVICES_ID");
        return new[] { string.IsNullOrWhiteSpace(bundle) ? "com.tinglanguagelearning.tingapp01" : bundle, services }
            .Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!).ToArray();
    }

    private static string GetEnv(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v))
            throw new InvalidOperationException($"Missing env var: {name}");
        return v;
    }

    private static async Task<HttpResponseData> Json(HttpRequestData req, HttpStatusCode status, object obj)
    {
        var res = req.CreateResponse(status);
        res.Headers.Add("Content-Type", "application/json");
        await res.WriteStringAsync(JsonSerializer.Serialize(obj, JsonOpts));
        return res;
    }
}
