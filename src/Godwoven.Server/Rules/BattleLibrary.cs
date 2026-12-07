namespace Godwoven.Server.Rules;

/// <summary>
/// The Unity battle deck: every card in <c>BattleCardCatalog</c> whose rules the
/// headless engine can build. Grain Farmer, King Agamemnon, Loki, and Legionary
/// stay out, matching the client.
/// </summary>
public static class BattleLibrary
{
    public const string Id = "battle-catalog";

    public static readonly string[] KeptOutOfBattleDeck = ["GR05", "GR08", "NO17", "RO01"];

    static readonly Lazy<Loaded> Cache = new(Load);

    public static Loaded Current => Cache.Value;

    public sealed class Faction
    {
        public required string Id { get; init; }
        public required string DisplayName { get; init; }
        public required IReadOnlyList<Godwoven.CardRules> Deck { get; init; }
    }

    public sealed class Omission
    {
        public required string CardId { get; init; }
        public required string Name { get; init; }
        public required string Reason { get; init; }
    }

    public sealed class Loaded
    {
        public required IReadOnlyList<Faction> Factions { get; init; }
        public required IReadOnlyList<Omission> Omitted { get; init; }
    }

    static Loaded Load()
    {
        var loader = new CardAssetLoader(CardAssetLoader.FindContentRoot());
        var catalog = loader.LoadCatalog();
        var factions = new List<Faction>();
        var omitted = new List<Omission>();
        var included = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var faction in catalog.factions ?? [])
        {
            if (faction == null) continue;
            if (faction.cards != null && faction.cards.Any(card => card == null))
                throw new InvalidOperationException($"{faction.id} has a card reference whose asset did not resolve. A .meta guid is missing from the vendored content.");
            var deck = new List<Godwoven.CardRules>();
            foreach (var card in faction.cards ?? [])
            {
                if (card == null || string.IsNullOrWhiteSpace(card.cardId)) continue;
                if (IsKeptOut(card.cardId))
                {
                    omitted.Add(new Omission { CardId = card.cardId, Name = card.displayName ?? card.cardId, Reason = ExclusionReason(card.cardId) });
                    continue;
                }
                try
                {
                    deck.Add(card.CreateRules());
                    included.Add(card.cardId);
                }
                catch (Exception ex)
                {
                    omitted.Add(new Omission
                    {
                        CardId = card.cardId,
                        Name = card.displayName ?? card.cardId,
                        Reason = "The headless rules slice cannot build this card: " + ex.Message
                    });
                }
            }
            if (deck.Count > 0)
                factions.Add(new Faction { Id = faction.id, DisplayName = faction.displayName, Deck = deck });
        }

        foreach (var path in loader.CardAssetPaths())
        {
            var identity = ReadIdentity(path);
            if (identity == null || included.Contains(identity.Value.Id) || omitted.Any(item => item.CardId.Equals(identity.Value.Id, StringComparison.OrdinalIgnoreCase)))
                continue;
            omitted.Add(new Omission
            {
                CardId = identity.Value.Id,
                Name = identity.Value.Name,
                Reason = IsKeptOut(identity.Value.Id)
                    ? ExclusionReason(identity.Value.Id)
                    : "Authored on disk, but not part of the Unity battle catalog."
            });
        }

        if (factions.Count == 0)
            throw new InvalidOperationException("The battle catalog produced no playable cards.");
        return new Loaded { Factions = factions, Omitted = omitted };
    }

    public static List<Godwoven.CardRules> CopyDeck(Faction faction) => faction.Deck.ToList();

    static bool IsKeptOut(string cardId) =>
        KeptOutOfBattleDeck.Any(id => id.Equals(cardId, StringComparison.OrdinalIgnoreCase));

    static string ExclusionReason(string cardId) => cardId.ToUpperInvariant() switch
    {
        "GR05" => "Excluded from the battle deck, same as the Unity client (Grain Farmer).",
        "GR08" => "Excluded from the battle deck, same as the Unity client (King Agamemnon).",
        "NO17" => "Excluded from the battle deck, same as the Unity client (Loki).",
        "RO01" => "Excluded from the battle deck, same as the Unity client (Legionary).",
        _ => "Excluded from the battle deck, same as the Unity client."
    };

    static (string Id, string Name)? ReadIdentity(string path)
    {
        string? id = null;
        string? name = null;
        foreach (var line in File.ReadLines(path))
        {
            if (id == null && line.StartsWith("  cardId:", StringComparison.Ordinal))
                id = line["  cardId:".Length..].Trim();
            else if (name == null && line.StartsWith("  displayName:", StringComparison.Ordinal))
                name = line["  displayName:".Length..].Trim().Trim('\'', '"');
            if (id != null && name != null) break;
        }
        return id == null ? null : (id, name ?? id);
    }
}
