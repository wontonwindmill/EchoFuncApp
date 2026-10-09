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

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("identityToken", out var tokenEl))
            return await Json(req, HttpStatusCode.BadRequest, new { error = "Missing identityToken" });

        var identityToken = tokenEl.GetString();
        if (string.IsNullOrWhiteSpace(identityToken))
            return await Json(req, HttpStatusCode.BadRequest, new { error = "Empty identityToken" });

        // 1) Decode Apple JWT payload (NO verification in phase 0)
        var applePayload = DecodeJwtPayload(identityToken);
        if (!applePayload.TryGetProperty("sub", out var subEl))
            return await Json(req, HttpStatusCode.Unauthorized, new { error = "Apple token missing sub" });

        var appleSub = subEl.GetString();
        if (string.IsNullOrWhiteSpace(appleSub))
            return await Json(req, HttpStatusCode.Unauthorized, new { error = "Invalid sub" });

        // 2) "Find or create user"
        // For phase 0, simplest is: treat appleSub as your userId
        var userId = $"apple:{appleSub}";

        // 3) Mint YOUR access token (JWT)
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

    private static JsonElement DecodeJwtPayload(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length != 3) throw new InvalidOperationException("Not a JWT");

        var payload = parts[1];
        payload = payload.Replace('-', '+').Replace('_', '/');

        // Pad Base64
        switch (payload.Length % 4)
        {
            case 2: payload += "=="; break;
            case 3: payload += "="; break;
        }

        var bytes = Convert.FromBase64String(payload);
        var json = Encoding.UTF8.GetString(bytes);

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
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
