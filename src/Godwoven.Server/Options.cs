namespace Godwoven.Server;

public sealed class AuthOptions
{
    public string Issuer { get; set; } = "godwoven";
    public string Audience { get; set; } = "godwoven-client";
    public string SigningKey { get; set; } = "";
    public int TokenLifetimeHours { get; set; } = 24;

    /// <summary>Audience of the long-lived device token that lets a returning guest keep their player id.</summary>
    public string DeviceAudience { get; set; } = "godwoven-device";

    /// <summary>How long a device token stays valid. Every guest login with a device token issues a fresh one.</summary>
    public int DeviceTokenLifetimeDays { get; set; } = 365;

    /// <summary>Google sign-in. Off until both the client id and secret are set.</summary>
    public GoogleOptions Google { get; set; } = new();

    public const string DevSigningKey = "dev-only-change-me-please-use-32b-or-more";
}

/// <summary>
/// Google sign-in through one OAuth client of type "Web application". The secret is set only in the host's
/// environment (<c>Auth__Google__ClientSecret</c>), never in a file.
/// </summary>
public sealed class GoogleOptions
{
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";

    /// <summary>The Android app's deep link scheme that a sign-in may return to.</summary>
    public string AppScheme { get; set; } = "godwoven";

    public int LoginMinutes { get; set; } = 10;
    public int MaxPendingLogins { get; set; } = 10000;

    public bool Enabled => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}

public sealed class ServerOptions
{
    public int MaxMessageBytes { get; set; } = 16 * 1024;
    public double RateLimitPerSecond { get; set; } = 30;
    public double RateLimitBurst { get; set; } = 60;
    public int HeartbeatIntervalSeconds { get; set; } = 10;
    public int HeartbeatTimeoutSeconds { get; set; } = 30;
    public int DisconnectGraceSeconds { get; set; } = 20;
    /// <summary>Seconds a player has for each input (play, choice or pass). The engine then times the seat out. 0 turns the clock off.</summary>
    public int TurnTimeoutSeconds { get; set; } = 25;
    /// <summary>Silent extra time after each turn's deadline in friend matches, so a card dropped at 0 still counts. Clients are still shown the normal deadline.</summary>
    public int FriendTurnGraceMilliseconds { get; set; } = 2000;
    /// <summary>Seconds each player has to pick two patron Gods before a match. A seat that doesn't pick gets its faction's starter pair. 0 skips the pick.</summary>
    public int PatronPickSeconds { get; set; } = 30;
    /// <summary>Saved decks each player may keep.</summary>
    public int MaxDecksPerPlayer { get; set; } = 12;
    /// <summary>How long the random AI waits before each input, so a client can show the previous one.</summary>
    public int AiThinkMilliseconds { get; set; } = 900;
    public int ShutdownDrainSeconds { get; set; } = 8;
    public int HelloTimeoutSeconds { get; set; } = 5;
    public int MatchRetentionSeconds { get; set; } = 600;
    public int RematchWindowSeconds { get; set; } = 60;
    public string PublicBaseUrl { get; set; } = "";
    public bool TrustProxy { get; set; }

    /// <summary>Guest logins each client IP may make per minute. 0 turns the limit off.</summary>
    public int GuestAuthPerMinute { get; set; } = 20;

    /// <summary>Envelopes that may wait for one socket. A client that falls this far behind is disconnected and must resume.</summary>
    public int OutboundQueueLimit { get; set; } = 512;

    /// <summary>Bearer token for GET /metrics. Empty serves /metrics only to loopback callers.</summary>
    public string MetricsToken { get; set; } = "";
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public sealed class ManualClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
}
