namespace Godwoven.Server;

public sealed class AuthOptions
{
    public string Issuer { get; set; } = "godwoven";
    public string Audience { get; set; } = "godwoven-client";
    public string SigningKey { get; set; } = "";
    public int TokenLifetimeHours { get; set; } = 24;

    public const string DevSigningKey = "dev-only-change-me-please-use-32b-or-more";
}

public sealed class ServerOptions
{
    public int MaxMessageBytes { get; set; } = 16 * 1024;
    public double RateLimitPerSecond { get; set; } = 30;
    public double RateLimitBurst { get; set; } = 60;
    public int HeartbeatIntervalSeconds { get; set; } = 10;
    public int HeartbeatTimeoutSeconds { get; set; } = 30;
    public int DisconnectGraceSeconds { get; set; } = 20;
    public int TurnTimeoutSeconds { get; set; } = 45;
    public int MulliganTimeoutSeconds { get; set; } = 30;
    public int ShutdownDrainSeconds { get; set; } = 8;
    public int RoundLimit { get; set; } = 6;
    public int HelloTimeoutSeconds { get; set; } = 5;
    public int MatchRetentionSeconds { get; set; } = 600;
    public int RematchWindowSeconds { get; set; } = 60;
    public string PublicBaseUrl { get; set; } = "";
    public bool TrustProxy { get; set; }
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
