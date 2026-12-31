namespace Godwoven.Persistence;

/// <summary>
/// A guest identity and the ranked rating that must survive a process restart.
/// Plain columns only: this project does not reference the rules engine.
/// </summary>
public sealed class PlayerRow
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Rating { get; set; } = 1000;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class MatchRow
{
    public string Id { get; set; } = "";
    public string Mode { get; set; } = "";
    public string PlayerAId { get; set; } = "";
    public string PlayerBId { get; set; } = "";
    public string PlayerAName { get; set; } = "";
    public string PlayerBName { get; set; } = "";
    public string Catalog { get; set; } = "";
    public string FactionA { get; set; } = "";
    public string FactionB { get; set; } = "";
    public string Outcome { get; set; } = "ongoing";
    public string? WinnerSeat { get; set; }
    public string Reason { get; set; } = "";
    public int GloryA { get; set; }
    public int GloryB { get; set; }
    public int RatingABefore { get; set; }
    public int RatingBBefore { get; set; }
    public int? RatingAAfter { get; set; }
    public int? RatingBAfter { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}

public sealed class MatchEventRow
{
    public long Id { get; set; }
    public string MatchId { get; set; } = "";
    public long Seq { get; set; }
    public string Type { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset RecordedAt { get; set; }
}

/// <summary>
/// An outside sign-in linked to a player, such as a Google account. A provider subject belongs to one player, and
/// a player has at most one subject per provider.
/// </summary>
public sealed class LoginRow
{
    public string Provider { get; set; } = "";
    public string Subject { get; set; } = "";
    public string PlayerId { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A player-built deck: a name, the two patron Gods and the card ids. Checked by the server, not here.</summary>
public sealed class DeckRow
{
    public string Id { get; set; } = "";
    public string PlayerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Faction { get; set; } = "";
    public string Offense { get; set; } = "";
    public string Defense { get; set; } = "";
    public List<string> Cards { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
