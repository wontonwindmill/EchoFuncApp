using System.IdentityModel.Tokens.Jwt;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

// Verifies ID tokens from a sign-in provider (signature against the provider's
// published keys, issuer, audience, lifetime). Keys are fetched once and cached.
public sealed class IdTokenVerifier
{
    public static readonly IdTokenVerifier Google = new(
        "https://accounts.google.com/.well-known/openid-configuration",
        new[] { "https://accounts.google.com", "accounts.google.com" });

    private readonly ConfigurationManager<OpenIdConnectConfiguration> _config;
    private readonly string[] _issuers;

    private IdTokenVerifier(string metadataUrl, string[] issuers)
    {
        _config = new ConfigurationManager<OpenIdConnectConfiguration>(
            metadataUrl, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever());
        _issuers = issuers;
    }

    /// Returns the verified token's subject (the provider's stable user id).
    public async Task<string> VerifyAsync(string idToken, string audience)
    {
        var config = await _config.GetConfigurationAsync(CancellationToken.None);
        var parameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = config.SigningKeys,
            ValidateIssuer = true,
            ValidIssuers = _issuers,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
        };

        try
        {
            return Subject(new JwtSecurityTokenHandler().ValidateToken(idToken, parameters, out var validated), validated);
        }
        catch (SecurityTokenSignatureKeyNotFoundException)
        {
            // The provider rotated its keys since we cached them.
            _config.RequestRefresh();
            config = await _config.GetConfigurationAsync(CancellationToken.None);
            parameters.IssuerSigningKeys = config.SigningKeys;
            return Subject(new JwtSecurityTokenHandler().ValidateToken(idToken, parameters, out var validated), validated);
        }
    }

    private static string Subject(System.Security.Claims.ClaimsPrincipal principal, SecurityToken validated)
    {
        var sub = (validated as JwtSecurityToken)?.Subject ?? principal.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(sub)) throw new SecurityTokenException("Token missing sub");
        return sub;
    }
}
