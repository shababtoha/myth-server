using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Godwoven.Server.Stores;
using Microsoft.Extensions.Options;
using Yggdrasil.Protocol;

namespace Godwoven.Server.Auth;

public sealed class GoogleStartRequest
{
    public string? ReturnUrl { get; set; }
}

public sealed class GoogleStartResponse
{
    public string LoginId { get; set; } = "";
    public string Secret { get; set; } = "";
    public string Url { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
}

public sealed class GoogleStatusRequest
{
    public string? LoginId { get; set; }
    public string? Secret { get; set; }
}

public sealed class GoogleStatusResponse
{
    public string State { get; set; } = "";
}

public sealed class GoogleFinishRequest
{
    public string? LoginId { get; set; }
    public string? Secret { get; set; }
    public string? Ticket { get; set; }
    public string? DeviceToken { get; set; }
    public string? DisplayName { get; set; }
    public bool SwitchAccount { get; set; }
}

/// <summary><c>GET /</c>: the protocol's service info, plus whether Google sign-in is set up.</summary>
public sealed class ServerInfo
{
    public string? Service { get; set; }
    public int Protocol { get; set; }
    public string? Websocket { get; set; }
    public string? PublicBaseUrl { get; set; }
    public string? WebsocketUrl { get; set; }
    public bool Google { get; set; }
}

/// <summary>HTTP 409 <c>GOOGLE_IN_USE</c>: the Google account has another player, named here so the client can offer to switch.</summary>
public sealed class GoogleInUseResponse
{
    public string Code { get; set; } = GoogleAuth.InUse;
    public string Message { get; set; } = "";
    public string AccountName { get; set; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GoogleStartRequest))]
[JsonSerializable(typeof(GoogleStartResponse))]
[JsonSerializable(typeof(GoogleStatusRequest))]
[JsonSerializable(typeof(GoogleStatusResponse))]
[JsonSerializable(typeof(GoogleFinishRequest))]
[JsonSerializable(typeof(GoogleInUseResponse))]
[JsonSerializable(typeof(ServerInfo))]
public partial class GoogleAuthJsonContext : JsonSerializerContext { }

/// <summary>One sign-in attempt, from <c>start</c> until <c>finish</c> succeeds or it expires. Held in memory only.</summary>
public sealed class PendingGoogleLogin
{
    public string Id { get; init; } = "";
    public byte[] SecretHash { get; init; } = Array.Empty<byte>();
    public string State { get; init; } = "";
    public string Verifier { get; init; } = "";
    public string Nonce { get; init; } = "";
    public string ReturnUrl { get; init; } = "";
    public string RedirectUri { get; init; } = "";
    public DateTimeOffset ExpiresAt { get; init; }
    public readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>waiting, ready, cancelled or failed. Changed under the book's lock.</summary>
    public string Status { get; set; } = GoogleAuth.Waiting;
    public byte[]? TicketHash { get; set; }
    public GoogleUser? User { get; set; }
}

/// <summary>
/// Sign-ins in progress. The secret and the ticket are kept only as hashes. The ticket reaches the game through the
/// browser's return to <c>returnUrl</c>; the secret never leaves the game that started the sign-in. Both are needed.
/// </summary>
public sealed class GoogleLoginBook
{
    readonly object _gate = new();
    readonly Dictionary<string, PendingGoogleLogin> _byId = new(StringComparer.Ordinal);
    readonly Dictionary<string, PendingGoogleLogin> _byState = new(StringComparer.Ordinal);
    readonly IClock _clock;
    readonly GoogleOptions _options;

    public GoogleLoginBook(IClock clock, IOptions<AuthOptions> options)
    {
        _clock = clock;
        _options = options.Value.Google;
    }

    public static string NewSecret() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Opens a sign-in. Null when too many are open.</summary>
    public (PendingGoogleLogin Login, string Secret)? Open(string returnUrl, string redirectUri)
    {
        var secret = NewSecret();
        var login = new PendingGoogleLogin
        {
            Id = NewSecret(),
            SecretHash = Hash(secret),
            State = NewSecret(),
            Verifier = NewSecret() + NewSecret(),
            Nonce = NewSecret(),
            ReturnUrl = returnUrl,
            RedirectUri = redirectUri,
            ExpiresAt = _clock.UtcNow.AddMinutes(Math.Clamp(_options.LoginMinutes, 1, 60))
        };
        lock (_gate)
        {
            Sweep();
            if (_byId.Count >= Math.Max(1, _options.MaxPendingLogins)) return null;
            _byId[login.Id] = login;
            _byState[login.State] = login;
        }
        return (login, secret);
    }

    public PendingGoogleLogin? ByState(string? state)
    {
        if (string.IsNullOrEmpty(state)) return null;
        lock (_gate)
        {
            Sweep();
            return _byState.TryGetValue(state, out var login) ? login : null;
        }
    }

    /// <summary>The sign-in, if it is open and the secret matches.</summary>
    public PendingGoogleLogin? Find(string? loginId, string? secret)
    {
        if (string.IsNullOrEmpty(loginId) || string.IsNullOrEmpty(secret)) return null;
        PendingGoogleLogin? login;
        lock (_gate)
        {
            Sweep();
            if (!_byId.TryGetValue(loginId, out login)) return null;
        }
        return CryptographicOperations.FixedTimeEquals(login.SecretHash, Hash(secret)) ? login : null;
    }

    public bool IsOpen(PendingGoogleLogin login)
    {
        lock (_gate) return _byId.TryGetValue(login.Id, out var open) && ReferenceEquals(open, login) && login.ExpiresAt > _clock.UtcNow;
    }

    /// <summary>The browser step ended. Returns the ticket on success, or null; false if it had already ended.</summary>
    public bool Complete(PendingGoogleLogin login, GoogleUser? user, string failedStatus, out string? ticket)
    {
        ticket = null;
        lock (_gate)
        {
            if (login.Status != GoogleAuth.Waiting) return false;
            if (user == null)
            {
                login.Status = failedStatus;
                return true;
            }
            ticket = NewSecret();
            login.TicketHash = Hash(ticket);
            login.User = user;
            login.Status = GoogleAuth.Ready;
            return true;
        }
    }

    public string StatusOf(PendingGoogleLogin login)
    {
        lock (_gate) return login.Status;
    }

    public static bool TicketMatches(PendingGoogleLogin login, string? ticket) =>
        login.TicketHash != null && !string.IsNullOrEmpty(ticket) && CryptographicOperations.FixedTimeEquals(login.TicketHash, Hash(ticket));

    public void Close(PendingGoogleLogin login)
    {
        lock (_gate)
        {
            _byId.Remove(login.Id);
            _byState.Remove(login.State);
        }
    }

    void Sweep()
    {
        var now = _clock.UtcNow;
        List<PendingGoogleLogin>? expired = null;
        foreach (var login in _byId.Values)
            if (login.ExpiresAt <= now) (expired ??= new()).Add(login);
        if (expired == null) return;
        foreach (var login in expired)
        {
            _byId.Remove(login.Id);
            _byState.Remove(login.State);
        }
    }
}

public static class GoogleAuth
{
    public const string Off = "GOOGLE_OFF";
    public const string LoginNotFound = "LOGIN_NOT_FOUND";
    public const string TicketInvalid = "TICKET_INVALID";
    public const string InUse = "GOOGLE_IN_USE";

    public const string Waiting = "waiting", Ready = "ready", Cancelled = "cancelled", Failed = "failed";
    public const string ResultLinked = "linked", ResultSignedIn = "signed_in", ResultSwitched = "switched", ResultCreated = "created";
    public const string CallbackPath = "/v1/auth/google/callback";

    public static IEndpointRouteBuilder MapGoogleAuth(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/auth/google/start", StartAsync).RequireRateLimiting(GuestAuth.RateLimitPolicy);
        app.MapGet(CallbackPath, CallbackAsync);
        app.MapPost("/v1/auth/google/status", Status);
        app.MapPost("/v1/auth/google/finish", FinishAsync).RequireRateLimiting(GuestAuth.RateLimitPolicy);
        return app;
    }

    /// <summary>Windows returns to a loopback listener, Android to the app's deep link. Nothing else.</summary>
    public static bool ReturnUrlAllowed(string? returnUrl, string appScheme)
    {
        if (string.IsNullOrWhiteSpace(returnUrl) || returnUrl.Length > 512) return false;
        if (!Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Fragment.Length > 0 || uri.UserInfo.Length > 0) return false;
        if (uri.Scheme == Uri.UriSchemeHttp) return uri.IsLoopback;
        return !string.IsNullOrWhiteSpace(appScheme) && string.Equals(uri.Scheme, appScheme.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    static string WithQuery(string url, string query) => url + (url.Contains('?') ? "&" : "?") + query;

    static string CallbackUri(HttpRequest request, ServerOptions server)
    {
        var publicBase = (server.PublicBaseUrl ?? "").Trim().TrimEnd('/');
        if (publicBase.Length == 0) publicBase = request.Scheme + "://" + request.Host.Value;
        return publicBase + CallbackPath;
    }

    static async Task<IResult> StartAsync(
        GoogleStartRequest? body,
        HttpRequest request,
        IGoogleOAuth google,
        GoogleLoginBook book,
        IOptions<AuthOptions> auth,
        IOptions<ServerOptions> server)
    {
        await Task.CompletedTask;
        if (!google.Enabled) return Error(Off, "Google sign-in is not set up on this server.", StatusCodes.Status503ServiceUnavailable);
        var returnUrl = body?.ReturnUrl?.Trim();
        if (!ReturnUrlAllowed(returnUrl, auth.Value.Google.AppScheme))
            return Error(Err.Payload, "returnUrl must be a loopback http address or the app's " + auth.Value.Google.AppScheme + ":// link.", StatusCodes.Status400BadRequest);
        var opened = book.Open(returnUrl!, CallbackUri(request, server.Value));
        if (opened == null) return Error(Err.RateLimited, "Too many sign-ins are open. Try again shortly.", StatusCodes.Status429TooManyRequests);
        var (login, secret) = opened.Value;
        var challenge = GoogleLoginBook.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(login.Verifier)));
        return Results.Json(new GoogleStartResponse
        {
            LoginId = login.Id,
            Secret = secret,
            Url = google.AuthorizeUrl(login.State, challenge, login.Nonce, login.RedirectUri),
            ExpiresAt = login.ExpiresAt.ToString("O")
        }, GoogleAuthJsonContext.Default.GoogleStartResponse);
    }

    static async Task<IResult> CallbackAsync(HttpRequest request, IGoogleOAuth google, GoogleLoginBook book, CancellationToken cancellationToken)
    {
        var login = book.ByState(request.Query["state"]);
        if (login == null || book.StatusOf(login) != Waiting)
            return Page("This sign-in has expired or was already used. Go back to Godwoven and try again.", StatusCodes.Status400BadRequest);
        string code = request.Query["code"].ToString();
        GoogleUser? user = null;
        var failure = Failed;
        if (!string.IsNullOrEmpty(request.Query["error"]))
            failure = request.Query["error"] == "access_denied" ? Cancelled : Failed;
        else if (string.IsNullOrEmpty(code))
            failure = Failed;
        else
            user = await google.ExchangeAsync(code, login.Verifier, login.RedirectUri, login.Nonce, cancellationToken);

        if (!book.Complete(login, user, failure, out var ticket))
            return Page("This sign-in was already used. Go back to Godwoven.", StatusCodes.Status400BadRequest);
        var query = "loginId=" + Uri.EscapeDataString(login.Id) + (ticket != null
            ? "&ticket=" + Uri.EscapeDataString(ticket)
            : "&error=" + book.StatusOf(login));
        return Results.Redirect(WithQuery(login.ReturnUrl, query));
    }

    static IResult Status(GoogleStatusRequest? body, IGoogleOAuth google, GoogleLoginBook book)
    {
        if (!google.Enabled) return Error(Off, "Google sign-in is not set up on this server.", StatusCodes.Status503ServiceUnavailable);
        var login = book.Find(body?.LoginId, body?.Secret);
        if (login == null) return NotFound();
        return Results.Json(new GoogleStatusResponse { State = book.StatusOf(login) }, GoogleAuthJsonContext.Default.GoogleStatusResponse);
    }

    static async Task<IResult> FinishAsync(
        GoogleFinishRequest? body,
        IGoogleOAuth google,
        GoogleLoginBook book,
        ITokenService tokens,
        IPlayerRepository players,
        ILoginRepository logins,
        IClock clock,
        IOptions<AuthOptions> options,
        CancellationToken cancellationToken)
    {
        if (!google.Enabled) return Error(Off, "Google sign-in is not set up on this server.", StatusCodes.Status503ServiceUnavailable);
        if (body == null || string.IsNullOrEmpty(body.LoginId) || string.IsNullOrEmpty(body.Secret) || string.IsNullOrEmpty(body.Ticket))
            return Error(Err.Payload, "Send loginId, secret and ticket.", StatusCodes.Status400BadRequest);
        var login = book.Find(body.LoginId, body.Secret);
        if (login == null) return NotFound();

        await login.Gate.WaitAsync(cancellationToken);
        try
        {
            if (!book.IsOpen(login)) return NotFound();
            if (book.StatusOf(login) != Ready || !GoogleLoginBook.TicketMatches(login, body.Ticket))
                return Error(TicketInvalid, "That sign-in ticket is not valid. Finish the sign-in in the browser, or start again.", StatusCodes.Status401Unauthorized);

            string? rename = null;
            if (body.DisplayName != null)
            {
                if (!DisplayNames.TryNormalize(body.DisplayName, out var normalized, out var nameError))
                    return Error(Err.DisplayName, nameError, StatusCodes.Status400BadRequest);
                rename = normalized;
            }

            PlayerRecord? device = null;
            if (!string.IsNullOrWhiteSpace(body.DeviceToken))
            {
                var deviceId = tokens.ValidateDevice(body.DeviceToken);
                if (deviceId == null)
                    return Error(GuestAuth.DeviceTokenInvalid, "That device token is not valid. Send the sign-in again without it.", StatusCodes.Status401Unauthorized);
                device = await players.FindAsync(deviceId, cancellationToken);
            }

            var subject = login.User!.Subject;
            string? playerId = null, result = null;
            // Two passes at most: a link can lose a race to another device signing in with the same Google account.
            for (var attempt = 0; attempt < 3 && playerId == null; attempt++)
            {
                var owner = await logins.FindPlayerAsync(LoginProviders.Google, subject, cancellationToken);
                if (owner != null)
                {
                    if (device == null || device.Id == owner)
                        result = ResultSignedIn;
                    else
                    {
                        var deviceGoogle = await logins.FindSubjectAsync(device.Id, LoginProviders.Google, cancellationToken);
                        if (deviceGoogle == null && !body.SwitchAccount)
                        {
                            var other = await players.FindAsync(owner, cancellationToken);
                            var accountName = other?.DisplayName ?? "another player";
                            return Results.Json(new GoogleInUseResponse
                            {
                                Message = "This Google account is already used by " + accountName + ". Switch to it? Your guest account " + device.DisplayName + " can't be recovered after you switch.",
                                AccountName = accountName
                            }, GoogleAuthJsonContext.Default.GoogleInUseResponse, statusCode: StatusCodes.Status409Conflict);
                        }
                        result = ResultSwitched;
                    }
                    playerId = owner;
                    break;
                }

                if (device != null && await logins.FindSubjectAsync(device.Id, LoginProviders.Google, cancellationToken) == null)
                {
                    var linked = await logins.LinkAsync(LoginProviders.Google, subject, device.Id, cancellationToken);
                    if (linked is LinkOutcome.Linked or LinkOutcome.AlreadyLinked)
                    {
                        playerId = device.Id;
                        result = ResultLinked;
                    }
                    continue;
                }

                var created = await players.GetOrCreateAsync(new TokenIdentity(Guid.NewGuid().ToString("N"), rename ?? NameFromGoogle(login.User)), cancellationToken);
                var outcome = await logins.LinkAsync(LoginProviders.Google, subject, created.Id, cancellationToken);
                if (outcome == LinkOutcome.Linked)
                {
                    playerId = created.Id;
                    result = ResultCreated;
                }
            }
            if (playerId == null)
                return Error("GOOGLE_FAILED", "The sign-in could not be finished. Try again.", StatusCodes.Status500InternalServerError);

            var existing = await players.FindAsync(playerId, cancellationToken);
            var name = rename ?? existing?.DisplayName ?? NameFromGoogle(login.User);
            var player = await players.GetOrCreateAsync(new TokenIdentity(playerId, name), cancellationToken);
            book.Close(login);
            return GuestAuth.Answer(player, tokens, clock, options.Value, returning: result != ResultCreated, account: LoginProviders.Google, result: result);
        }
        finally
        {
            login.Gate.Release();
        }
    }

    /// <summary>A first display name from the Google profile, cleaned up to the name rules.</summary>
    public static string NameFromGoogle(GoogleUser user)
    {
        foreach (var raw in new[] { user.GivenName, user.Name })
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var cleaned = new string(raw.Where(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '_' or '-').ToArray()).Trim();
            if (cleaned.Length > DisplayNames.MaxLength) cleaned = cleaned[..DisplayNames.MaxLength].Trim();
            if (DisplayNames.TryNormalize(cleaned, out var name, out _)) return name;
        }
        return "Wanderer" + RandomNumberGenerator.GetInt32(1000, 10000);
    }

    static IResult NotFound() =>
        Error(LoginNotFound, "This sign-in has expired or was already used. Start again.", StatusCodes.Status404NotFound);

    static IResult Page(string message, int status) =>
        Results.Content(
            "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>Godwoven</title></head>" +
            "<body style=\"font-family:sans-serif;max-width:32rem;margin:4rem auto;padding:0 1rem\"><h1>Godwoven</h1><p>" +
            System.Net.WebUtility.HtmlEncode(message) + "</p></body></html>",
            "text/html; charset=utf-8", Encoding.UTF8, status);

    static IResult Error(string code, string message, int status) =>
        Results.Json(new ErrorPayload { Code = code, Message = message }, ProtocolJsonContext.Default.ErrorPayload, statusCode: status);
}
