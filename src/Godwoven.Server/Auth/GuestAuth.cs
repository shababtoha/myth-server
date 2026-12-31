using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Godwoven.Server.Stores;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Yggdrasil.Protocol;

namespace Godwoven.Server.Auth;

/// <summary>
/// Body of <c>POST /v1/auth/guest</c>. A first login sends a display name. A returning guest sends the
/// device token from an earlier login, and may send a display name to rename.
/// </summary>
public sealed class GuestLoginRequest
{
    public string? DisplayName { get; set; }
    public string? DeviceToken { get; set; }
}

/// <summary>
/// The guest login answer. The first four fields match <see cref="GuestAuthResponse"/> so older clients
/// keep working. The device fields are what a client stores to come back as the same player.
/// </summary>
public sealed class GuestLoginResponse
{
    public string AccessToken { get; set; } = "";
    public string PlayerId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
    public string DeviceToken { get; set; } = "";
    public string DeviceTokenExpiresAt { get; set; } = "";
    public bool Returning { get; set; }

    /// <summary><c>google</c> when the player has linked a Google account, else <c>guest</c>.</summary>
    public string Account { get; set; } = "guest";

    /// <summary>Google sign-in only: linked, signed_in, switched or created.</summary>
    public string? Result { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GuestLoginRequest))]
[JsonSerializable(typeof(GuestLoginResponse))]
public partial class GuestAuthJsonContext : JsonSerializerContext { }

public static class GuestAuth
{
    public const string RateLimitPolicy = "guest-auth";

    /// <summary>HTTP 401 code when a device token is forged, expired, or signed with an older key.</summary>
    public const string DeviceTokenInvalid = "DEVICE_TOKEN";

    public static IServiceCollection AddGuestAuthRateLimit(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellationToken) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                await context.HttpContext.Response.WriteAsJsonAsync(
                    new ErrorPayload { Code = Err.RateLimited, Message = "Too many guest logins from this address. Try again shortly." },
                    ProtocolJsonContext.Default.ErrorPayload,
                    cancellationToken: cancellationToken);
            };
            options.AddPolicy(RateLimitPolicy, context =>
            {
                var perMinute = context.RequestServices.GetRequiredService<IOptions<ServerOptions>>().Value.GuestAuthPerMinute;
                if (perMinute <= 0) return RateLimitPartition.GetNoLimiter("off");
                var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetTokenBucketLimiter(address, _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = perMinute,
                    TokensPerPeriod = perMinute,
                    ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
        });
        return services;
    }

    public static async Task<IResult> LoginAsync(
        GuestLoginRequest? body,
        ITokenService tokens,
        IPlayerRepository players,
        ILoginRepository logins,
        IClock clock,
        IOptions<AuthOptions> options,
        CancellationToken cancellationToken)
    {
        body ??= new GuestLoginRequest();
        string playerId;
        PlayerRecord? existing = null;
        var returning = !string.IsNullOrWhiteSpace(body.DeviceToken);
        if (returning)
        {
            var fromDevice = tokens.ValidateDevice(body.DeviceToken!);
            if (fromDevice == null)
                return Error(DeviceTokenInvalid, "That device token is not valid. Clear it and log in with a display name.", StatusCodes.Status401Unauthorized);
            playerId = fromDevice;
            existing = await players.FindAsync(playerId, cancellationToken);
        }
        else
            playerId = Guid.NewGuid().ToString("N");

        string name;
        if (body.DisplayName != null || existing == null)
        {
            if (!DisplayNames.TryNormalize(body.DisplayName, out name, out var nameError))
                return Error(Err.DisplayName, nameError, StatusCodes.Status400BadRequest);
        }
        else
            name = existing.DisplayName;

        var player = await players.GetOrCreateAsync(new TokenIdentity(playerId, name), cancellationToken);
        var google = returning && await logins.FindSubjectAsync(player.Id, LoginProviders.Google, cancellationToken) != null;
        return Answer(player, tokens, clock, options.Value, returning, google ? LoginProviders.Google : "guest", result: null);
    }

    /// <summary>The login answer: a socket token, and a fresh device token that brings this device back as the player.</summary>
    public static IResult Answer(PlayerRecord player, ITokenService tokens, IClock clock, AuthOptions options, bool returning, string account, string? result)
    {
        var hours = Math.Clamp(options.TokenLifetimeHours, 1, 24 * 30);
        var device = tokens.IssueDevice(player.Id);
        return Results.Json(new GuestLoginResponse
        {
            AccessToken = tokens.Issue(player.Id, player.DisplayName),
            PlayerId = player.Id,
            DisplayName = player.DisplayName,
            ExpiresAt = clock.UtcNow.AddHours(hours).ToString("O"),
            DeviceToken = device.Token,
            DeviceTokenExpiresAt = device.ExpiresAt.ToString("O"),
            Returning = returning,
            Account = account,
            Result = result
        }, GuestAuthJsonContext.Default.GuestLoginResponse);
    }

    static IResult Error(string code, string message, int status) =>
        Results.Json(new ErrorPayload { Code = code, Message = message }, ProtocolJsonContext.Default.ErrorPayload, statusCode: status);
}
