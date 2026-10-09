using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.IdentityModel.Tokens;

public static class AuthHelpers
{
    public static string RequireUserIdFromRequest(HttpRequestData req)
    {
        // 1) Read Authorization header
        if (!req.Headers.TryGetValues("Authorization", out var values))
            throw new SecurityTokenException("Missing Authorization header");

        var header = values.FirstOrDefault() ?? "";
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new SecurityTokenException("Expected 'Bearer <token>'");

        var token = header["Bearer ".Length..].Trim();
        if (string.IsNullOrWhiteSpace(token))
            throw new SecurityTokenException("Empty bearer token");

        return ValidateToken(token);
    }

    public static string RequireUserIdFromToken(string rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
            throw new SecurityTokenException("Empty token");
        return ValidateToken(rawToken);
    }

    private static string ValidateToken(string token)
    {
        // 2) Load env config
        var secret = GetEnv("APP_JWT_SECRET");
        var issuer = GetEnv("APP_JWT_ISSUER");
        var audience = GetEnv("APP_JWT_AUDIENCE");

        var keyBytes = Convert.FromBase64String(secret);
        var signingKey = new SymmetricSecurityKey(keyBytes);

        // 3) Validate token (signature, issuer, audience, lifetime)
        var handler = new JwtSecurityTokenHandler();

        var parameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = signingKey,

            ValidateIssuer = true,
            ValidIssuer = issuer,

            ValidateAudience = true,
            ValidAudience = audience,

            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),

            // Helps avoid unexpected claim mapping behavior
            NameClaimType = "sub",
            RoleClaimType = "role",
        };

        var principal = handler.ValidateToken(token, parameters, out var validatedToken);

        // 4) Extract user id robustly
        var sub =
            (validatedToken as JwtSecurityToken)?.Subject
            ?? principal.FindFirst("sub")?.Value
            ?? principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;

        if (string.IsNullOrWhiteSpace(sub))
            throw new SecurityTokenException("Token missing sub");

        return sub;
    }

    private static string GetEnv(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v))
            throw new InvalidOperationException($"Missing env var: {name}");
        return v;
    }
}
