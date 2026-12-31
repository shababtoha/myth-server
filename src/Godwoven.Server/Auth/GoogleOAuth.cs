using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Godwoven.Server.Auth;

/// <summary>The Google account a sign-in proved: <c>sub</c> is the stable id; the names are only for a first display name.</summary>
public sealed record GoogleUser(string Subject, string? GivenName, string? Name);

/// <summary>Talks to Google. Tests swap it for a fake.</summary>
public interface IGoogleOAuth
{
    bool Enabled { get; }

    /// <summary>Google's sign-in page for one attempt (authorization code with PKCE and a nonce).</summary>
    string AuthorizeUrl(string state, string codeChallenge, string nonce, string redirectUri);

    /// <summary>Trades the code for an ID token and checks it. Null when Google refuses or the token does not check out.</summary>
    Task<GoogleUser?> ExchangeAsync(string code, string codeVerifier, string redirectUri, string nonce, CancellationToken cancellationToken);
}

public sealed class GoogleOAuth : IGoogleOAuth
{
    public const string AuthorizeEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    const string Discovery = "https://accounts.google.com/.well-known/openid-configuration";
    static readonly string[] Issuers = { "https://accounts.google.com", "accounts.google.com" };

    readonly GoogleOptions _options;
    readonly IHttpClientFactory _http;
    readonly ILogger<GoogleOAuth> _log;
    readonly ConfigurationManager<OpenIdConnectConfiguration> _keys;

    public GoogleOAuth(IOptions<AuthOptions> options, IHttpClientFactory http, ILogger<GoogleOAuth> log)
    {
        _options = options.Value.Google;
        _http = http;
        _log = log;
        _keys = new ConfigurationManager<OpenIdConnectConfiguration>(Discovery, new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever());
    }

    public bool Enabled => _options.Enabled;

    public string AuthorizeUrl(string state, string codeChallenge, string nonce, string redirectUri) =>
        AuthorizeEndpoint + "?" + string.Join("&", new[]
        {
            "client_id=" + Uri.EscapeDataString(_options.ClientId.Trim()),
            "redirect_uri=" + Uri.EscapeDataString(redirectUri),
            "response_type=code",
            "scope=" + Uri.EscapeDataString("openid profile"),
            "state=" + Uri.EscapeDataString(state),
            "nonce=" + Uri.EscapeDataString(nonce),
            "code_challenge=" + Uri.EscapeDataString(codeChallenge),
            "code_challenge_method=S256",
            "prompt=select_account"
        });

    public async Task<GoogleUser?> ExchangeAsync(string code, string codeVerifier, string redirectUri, string nonce, CancellationToken cancellationToken)
    {
        string? idToken;
        try
        {
            using var client = _http.CreateClient(nameof(GoogleOAuth));
            client.Timeout = TimeSpan.FromSeconds(15);
            using var response = await client.PostAsync(TokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code,
                ["client_id"] = _options.ClientId.Trim(),
                ["client_secret"] = _options.ClientSecret.Trim(),
                ["redirect_uri"] = redirectUri,
                ["grant_type"] = "authorization_code",
                ["code_verifier"] = codeVerifier
            }), cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // Google's error body names the problem (invalid_grant, redirect_uri_mismatch…) and holds no secret.
                _log.LogWarning("Google token exchange failed with {Status}: {Body}", (int)response.StatusCode, body.Length > 300 ? body[..300] : body);
                return null;
            }
            using var json = JsonDocument.Parse(body);
            idToken = json.RootElement.TryGetProperty("id_token", out var token) ? token.GetString() : null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning(exception, "Google token exchange failed");
            return null;
        }
        if (string.IsNullOrEmpty(idToken)) return null;
        return await CheckIdTokenAsync(idToken, nonce, cancellationToken);
    }

    async Task<GoogleUser?> CheckIdTokenAsync(string idToken, string nonce, CancellationToken cancellationToken)
    {
        try
        {
            var configuration = await _keys.GetConfigurationAsync(cancellationToken);
            var principal = new JwtSecurityTokenHandler { MapInboundClaims = false }.ValidateToken(idToken, new TokenValidationParameters
            {
                ValidIssuers = Issuers,
                ValidAudience = _options.ClientId.Trim(),
                IssuerSigningKeys = configuration.SigningKeys,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromMinutes(2)
            }, out _);
            if (principal.FindFirst("nonce")?.Value != nonce) return null;
            var subject = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
            if (string.IsNullOrWhiteSpace(subject)) return null;
            return new GoogleUser(subject, principal.FindFirst("given_name")?.Value, principal.FindFirst("name")?.Value);
        }
        catch (Exception exception) when (exception is SecurityTokenException or ArgumentException or InvalidOperationException or IOException)
        {
            _log.LogWarning(exception, "Google ID token was refused");
            return null;
        }
    }
}
