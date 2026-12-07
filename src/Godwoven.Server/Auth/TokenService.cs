using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Godwoven.Server.Auth;

public interface ITokenService
{
    string Issue(string playerId, string displayName);
    TokenIdentity? Validate(string token);
}

public sealed record TokenIdentity(string PlayerId, string DisplayName);

/// <summary>
/// HMAC guest tokens. Replace this type with a validator for a real identity provider;
/// the rest of the server only depends on <see cref="ITokenService"/>.
/// </summary>
public sealed class HmacTokenService : ITokenService
{
    readonly AuthOptions _options;
    readonly IClock _clock;
    readonly SigningCredentials _credentials;
    readonly TokenValidationParameters _validation;

    public HmacTokenService(IOptions<AuthOptions> options, IClock clock)
    {
        _options = options.Value;
        _clock = clock;
        if (string.IsNullOrWhiteSpace(_options.SigningKey) || Encoding.UTF8.GetByteCount(_options.SigningKey) < 32)
            throw new InvalidOperationException("Auth:SigningKey must be at least 32 bytes. Set it with the Auth__SigningKey environment variable.");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(_options.SigningKey));
        _credentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        _validation = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            ValidateIssuer = true,
            ValidIssuer = _options.Issuer,
            ValidateAudience = true,
            ValidAudience = _options.Audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1)
        };
    }

    public string Issue(string playerId, string displayName)
    {
        var now = _clock.UtcNow;
        var token = new JwtSecurityToken(
            issuer: _options.Issuer,
            audience: _options.Audience,
            claims: new[]
            {
                new Claim(JwtRegisteredClaimNames.Sub, playerId),
                new Claim(JwtRegisteredClaimNames.Name, displayName)
            },
            notBefore: now.UtcDateTime,
            expires: now.AddHours(Math.Clamp(_options.TokenLifetimeHours, 1, 24 * 30)).UtcDateTime,
            signingCredentials: _credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public TokenIdentity? Validate(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        try
        {
            var principal = new JwtSecurityTokenHandler().ValidateToken(token, _validation, out _);
            var id = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
                     ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            var name = principal.FindFirst(JwtRegisteredClaimNames.Name)?.Value
                       ?? principal.FindFirst(ClaimTypes.Name)?.Value
                       ?? "Wanderer";
            if (string.IsNullOrWhiteSpace(id)) return null;
            return new TokenIdentity(id, name);
        }
        catch (Exception)
        {
            return null;
        }
    }
}

public static class DisplayNames
{
    public const int MinLength = 3;
    public const int MaxLength = 16;

    public static bool TryNormalize(string? raw, out string name, out string error)
    {
        name = (raw ?? "").Trim();
        if (name.Length < MinLength || name.Length > MaxLength)
        {
            error = "Display name must be 3 to 16 characters after trimming.";
            return false;
        }
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch) || ch is ' ' or '_' or '-') continue;
            error = "Display name may use letters, digits, spaces, underscores, and hyphens.";
            return false;
        }
        error = "";
        return true;
    }
}
