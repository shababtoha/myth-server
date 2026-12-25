using System.Text.Json;
using System.Text.Json.Serialization;
using Godwoven.Server.Matches;
using Godwoven.Server.Stores;
using Microsoft.Extensions.Options;
using Yggdrasil.Protocol;
using Yggdrasil.Rules.Mythic;

namespace Godwoven.Server.Decks;

/// <summary>Server-local deck messages. Request and result, like every other command.</summary>
public static class DeckMsg
{
    public const string List = "deck.list";
    public const string Save = "deck.save";
    public const string Rename = "deck.rename";
    public const string Delete = "deck.delete";
}

/// <summary>Deck error codes, besides the shared PAYLOAD_INVALID.</summary>
public static class DeckErr
{
    /// <summary>The deck breaks a deck rule. The message is the rule, ready to show.</summary>
    public const string Invalid = "DECK_INVALID";
    public const string NotFound = "DECK_NOT_FOUND";
    /// <summary>The player already has the most decks allowed.</summary>
    public const string Limit = "DECK_LIMIT";
    /// <summary>The deck holds a card the player does not own. Never sent while every card is owned.</summary>
    public const string NotOwned = "CARD_NOT_OWNED";
}

public sealed class DeckRulesView
{
    public int? DeckSize { get; set; }
    public int MinGods { get; set; }
    public int? MaxGods { get; set; }
    public int? MaxHeroes { get; set; }
    public int? MaxHumans { get; set; }
    public int MinMortals { get; set; }
    public int HumanCopies { get; set; }
    public int HeroCopies { get; set; }
    public int GodCopies { get; set; }
    public int OpeningHand { get; set; }
    public int MaxDecks { get; set; }
    public int MaxNameLength { get; set; }
}

public sealed class DeckCounts
{
    public int Gods { get; set; }
    public int Heroes { get; set; }
    public int Humans { get; set; }
}

public sealed class DeckView
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Faction { get; set; }
    public string? Offense { get; set; }
    public string? Defense { get; set; }
    public string[]? Cards { get; set; }
    public DeckCounts? Counts { get; set; }
    /// <summary>False while the deck is unfinished, or when it no longer meets the current rules (limits can change after balance passes). Only a valid deck can be brought to a match.</summary>
    public bool Valid { get; set; }
    /// <summary>Why it is not valid, ready to show. Null when valid.</summary>
    public string? Problem { get; set; }
    public string? UpdatedAt { get; set; }
}

public sealed class DeckListResult
{
    public DeckView[]? Decks { get; set; }
    public DeckRulesView? Rules { get; set; }
}

public sealed class DeckResult
{
    public DeckView? Deck { get; set; }
}

public sealed class DeckDeletedResult
{
    public string? Id { get; set; }
    public bool Deleted { get; set; }
}

/// <summary>
/// deck.save: no id makes a new deck; an id replaces that deck (edit). An unfinished deck can be saved:
/// patrons may be left out and the cards need not meet the rules yet. Faction is needed only when
/// neither a patron nor a card says it.
/// </summary>
public sealed class DeckSaveCommand
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Faction { get; set; }
    public string? Offense { get; set; }
    public string? Defense { get; set; }
    public string[]? Cards { get; set; }
}

public sealed class DeckRenameCommand
{
    public string? Id { get; set; }
    public string? Name { get; set; }
}

public sealed class DeckIdCommand
{
    public string? Id { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DeckListResult))]
[JsonSerializable(typeof(DeckResult))]
[JsonSerializable(typeof(DeckDeletedResult))]
[JsonSerializable(typeof(DeckSaveCommand))]
[JsonSerializable(typeof(DeckRenameCommand))]
[JsonSerializable(typeof(DeckIdCommand))]
public partial class DeckJsonContext : JsonSerializerContext { }

/// <summary>A checked engine seat, or the refusal to show the player.</summary>
public sealed record SeatChoice(MythicSeatSetup? Seat, string? DeckId, string? Code, string? Message)
{
    public bool Ok => Seat != null;
}

/// <summary>
/// Saved decks and the one checked path from a patron pick to an engine seat. Deck limits come from the
/// rules package (<see cref="MythicDeckRules"/>), so a balance pass changes them without a server change.
/// </summary>
public sealed class DeckService
{
    public const int MaxNameLength = 32;
    /// <summary>Card cap for an unfinished deck if the rules ever set no deck size.</summary>
    const int MaxUnsizedDeck = 40;

    readonly IDeckRepository _decks;
    readonly ICardCollection _collection;
    readonly IClock _clock;
    readonly ServerOptions _options;
    /// <summary>One save at a time per player, so two creates sent together can't both pass the deck slot check.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _saving = new(StringComparer.Ordinal);

    public DeckService(IDeckRepository decks, ICardCollection collection, IClock clock, IOptions<ServerOptions> options)
    {
        _decks = decks;
        _collection = collection;
        _clock = clock;
        _options = options.Value;
    }

    /// <summary>The deck rules every check uses: the rules package's current defaults.</summary>
    public static MythicDeckRules Rules => MythicDeckRules.Default;

    public static bool Handles(string type) => type is DeckMsg.List or DeckMsg.Save or DeckMsg.Rename or DeckMsg.Delete;

    public async Task<Envelope> CommandAsync(string playerId, string type, string id, JsonElement? payload, CancellationToken ct)
    {
        try
        {
            return type switch
            {
                DeckMsg.List => await ListAsync(playerId, id, ct),
                DeckMsg.Save => await OneAtATimeAsync(playerId, () => SaveAsync(playerId, id, Read(payload, DeckJsonContext.Default.DeckSaveCommand), ct), ct),
                DeckMsg.Rename => await RenameAsync(playerId, id, Read(payload, DeckJsonContext.Default.DeckRenameCommand), ct),
                DeckMsg.Delete => await DeleteAsync(playerId, id, Read(payload, DeckJsonContext.Default.DeckIdCommand), ct),
                _ => Envelope.Error(id, Err.UnknownType, "Unknown message type " + type + ".")
            };
        }
        catch (JsonException)
        {
            return Envelope.Error(id, Err.Payload, type + " has a payload of the wrong shape.");
        }
    }

    async Task<Envelope> OneAtATimeAsync(string playerId, Func<Task<Envelope>> work, CancellationToken ct)
    {
        var gate = _saving.GetOrAdd(playerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try { return await work(); }
        finally { gate.Release(); }
    }

    async Task<Envelope> ListAsync(string playerId, string id, CancellationToken ct)
    {
        var decks = await _decks.ListAsync(playerId, ct);
        return Result(id, DeckMsg.List, JsonSerializer.SerializeToElement(new DeckListResult
        {
            Decks = decks.Select(View).ToArray(),
            Rules = RulesView()
        }, DeckJsonContext.Default.DeckListResult));
    }

    async Task<Envelope> SaveAsync(string playerId, string id, DeckSaveCommand? command, CancellationToken ct)
    {
        if (command == null) return Envelope.Error(id, Err.Payload, "deck.save needs a name, and offense, defense and cards so far.");
        if (!TryName(command.Name, out var name, out var nameError)) return Envelope.Error(id, Err.Payload, nameError!);
        var patrons = new List<string> { command.Offense?.Trim() ?? "", command.Defense?.Trim() ?? "" };
        var cards = (command.Cards ?? Array.Empty<string>()).ToList();
        // An unfinished deck is saved with its problem listed; only what can never become a deck is refused.
        var cap = Rules.DeckSize ?? MaxUnsizedDeck;
        if (cards.Count > cap) return Envelope.Error(id, DeckErr.Invalid, "A deck has at most " + cap + " cards (this one has " + cards.Count + ").");
        foreach (var cardId in cards)
            if (!MythicCatalog.TryGet(cardId ?? "", out var card) || card.IsToken)
                return Envelope.Error(id, DeckErr.Invalid, (cardId ?? "null") + " can't be in a deck.");
        foreach (var patron in patrons)
            if (patron.Length > 0 && (!MythicCatalog.TryGet(patron, out var god) || !god.IsGod))
                return Envelope.Error(id, DeckErr.Invalid, patron + " is not a God, so it can't be a patron.");
        string? faction;
        if (!string.IsNullOrWhiteSpace(command.Faction))
        {
            faction = V3Wire.NormalizeFaction(command.Faction);
            if (faction == null) return Envelope.Error(id, Err.Payload, "faction must be one of " + string.Join(", ", MythicDecks.Factions) + ".");
        }
        else
            faction = patrons.Concat(cards).Where(c => c.Length > 0).Select(c => MythicCatalog.Get(c).Faction).FirstOrDefault();
        if (faction == null) return Envelope.Error(id, Err.Payload, "An empty deck needs a faction.");
        var missing = await _collection.FirstMissingAsync(playerId, patrons.Where(p => p.Length > 0).Concat(cards), ct);
        if (missing != null) return Envelope.Error(id, DeckErr.NotOwned, NotOwnedMessage(missing));

        var now = _clock.UtcNow;
        DeckRecord deck;
        if (string.IsNullOrWhiteSpace(command.Id))
        {
            if (await _decks.CountAsync(playerId, ct) >= MaxDecks)
                return Envelope.Error(id, DeckErr.Limit, "You can keep up to " + MaxDecks + " decks. Delete one to make another.");
            deck = new DeckRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                PlayerId = playerId,
                Name = name!,
                Faction = faction,
                Offense = patrons[0],
                Defense = patrons[1],
                Cards = cards,
                CreatedAt = now,
                UpdatedAt = now
            };
        }
        else
        {
            var existing = await _decks.FindAsync(playerId, command.Id, ct);
            if (existing == null) return Envelope.Error(id, DeckErr.NotFound, "That deck was not found.");
            deck = existing;
            deck.Name = name!;
            deck.Faction = faction;
            deck.Offense = patrons[0];
            deck.Defense = patrons[1];
            deck.Cards = cards;
            deck.UpdatedAt = now;
        }
        await _decks.SaveAsync(deck, ct);
        return DeckResultEnvelope(id, DeckMsg.Save, deck);
    }

    async Task<Envelope> RenameAsync(string playerId, string id, DeckRenameCommand? command, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command?.Id)) return Envelope.Error(id, Err.Payload, "deck.rename needs id and name.");
        if (!TryName(command.Name, out var name, out var nameError)) return Envelope.Error(id, Err.Payload, nameError!);
        var deck = await _decks.FindAsync(playerId, command.Id, ct);
        if (deck == null) return Envelope.Error(id, DeckErr.NotFound, "That deck was not found.");
        deck.Name = name!;
        deck.UpdatedAt = _clock.UtcNow;
        await _decks.SaveAsync(deck, ct);
        return DeckResultEnvelope(id, DeckMsg.Rename, deck);
    }

    async Task<Envelope> DeleteAsync(string playerId, string id, DeckIdCommand? command, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command?.Id)) return Envelope.Error(id, Err.Payload, "deck.delete needs id.");
        if (!await _decks.DeleteAsync(playerId, command.Id, ct)) return Envelope.Error(id, DeckErr.NotFound, "That deck was not found.");
        return Result(id, DeckMsg.Delete, JsonSerializer.SerializeToElement(
            new DeckDeletedResult { Id = command.Id, Deleted = true }, DeckJsonContext.Default.DeckDeletedResult));
    }

    /// <summary>
    /// Turns a match.v3.patrons payload into a checked engine seat for a person. It takes a saved deck
    /// ("deckId"), a deck list ("deck") or only the two patrons (the faction's starter deck). The deck
    /// rules are checked again here, because a saved deck may predate a rules change, and so is
    /// ownership. A God list from the client ("deckGods") is never accepted.
    /// </summary>
    public async Task<SeatChoice> PickSeatAsync(string playerId, string name, string faction, JsonElement? payload, CancellationToken ct)
    {
        V3PatronPicksPayload? picks;
        string? deckId = null;
        try
        {
            picks = payload is { ValueKind: JsonValueKind.Object } element ? ProtocolJson.Read<V3PatronPicksPayload>(element) : null;
            if (payload is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("deckId", out var idValue) && idValue.ValueKind != JsonValueKind.Null)
                deckId = idValue.ValueKind == JsonValueKind.String ? idValue.GetString() : throw new JsonException("deckId must be a string.");
        }
        catch (JsonException)
        {
            picks = null;
        }
        if (picks == null) return Refuse(Err.Payload, "match.v3.patrons needs offense and defense God ids, a deck, or a deckId.");
        if (payload is { ValueKind: JsonValueKind.Object } sent && sent.TryGetProperty("deckGods", out _))
            return Refuse(Err.Payload, "deckGods is not accepted. Send a deck or a deckId.");

        if (!string.IsNullOrWhiteSpace(deckId))
        {
            if (picks.Deck != null || picks.Offense != null || picks.Defense != null)
                return Refuse(Err.Payload, "Send a deckId on its own, or offense, defense and deck, not both.");
            var saved = await _decks.FindAsync(playerId, deckId, ct);
            if (saved == null) return Refuse(DeckErr.NotFound, "That deck was not found.");
            picks = new V3PatronPicksPayload { Offense = saved.Offense, Defense = saved.Defense, Deck = saved.Cards.ToArray() };
        }
        else deckId = null;

        var patrons = new[] { picks.Offense ?? "", picks.Defense ?? "" };
        if (MythicCatalog.TryGet(patrons[0], out var first) && first.IsGod && first.Faction != faction)
            return Refuse(Err.Payload, "Pick two Gods of your faction, " + faction + ".");
        var missing = await _collection.FirstMissingAsync(playerId, patrons.Concat(picks.Deck ?? Array.Empty<string>()), ct);
        if (missing != null) return Refuse(DeckErr.NotOwned, NotOwnedMessage(missing));
        if (!MythicProtocol.TrySeat(picks, name, Rules, out var seat, out var error))
            return Refuse(picks.Deck != null ? DeckErr.Invalid : Err.Payload, error ?? "Those patrons are not allowed.");
        if (MythicCatalog.Get(seat!.Gods[0]).Faction != faction)
            return Refuse(Err.Payload, "Pick two Gods of your faction, " + faction + ".");
        return new SeatChoice(seat, deckId, null, null);
    }

    /// <summary>The checked seat for a pair of patrons with the faction's starter deck: the timeout pair, and the AI.</summary>
    public static MythicSeatSetup PatronSeat(IReadOnlyList<string> patrons, string name)
    {
        var picks = new V3PatronPicksPayload { Offense = patrons[0], Defense = patrons[1] };
        if (!MythicProtocol.TrySeat(picks, name, Rules, out var seat, out var error))
            throw new InvalidOperationException("Server-built seat is invalid: " + error);
        return seat!;
    }

    public static DeckRulesView RulesView(int maxDecks = 0)
    {
        var rules = Rules;
        return new DeckRulesView
        {
            DeckSize = rules.DeckSize,
            MinGods = rules.MinGods,
            MaxGods = rules.MaxGods,
            MaxHeroes = rules.MaxHeroes,
            MaxHumans = rules.MaxHumans,
            MinMortals = Math.Max(rules.MinMortals, rules.OpeningHand),
            HumanCopies = rules.HumanCopies,
            HeroCopies = rules.HeroCopies,
            GodCopies = rules.GodCopies,
            OpeningHand = rules.OpeningHand,
            MaxDecks = maxDecks,
            MaxNameLength = MaxNameLength
        };
    }

    DeckRulesView RulesView() => RulesView(MaxDecks);

    int MaxDecks => Math.Max(1, _options.MaxDecksPerPlayer);

    static SeatChoice Refuse(string code, string message) => new(null, null, code, message);

    static string NotOwnedMessage(string cardId) =>
        (MythicCatalog.TryGet(cardId, out var card) ? card.Name : cardId) + " is not in your collection.";

    static bool TryName(string? raw, out string? name, out string? error)
    {
        name = raw?.Trim();
        error = null;
        if (string.IsNullOrEmpty(name)) error = "A deck needs a name.";
        else if (name.Length > MaxNameLength) error = "A deck name has at most " + MaxNameLength + " characters.";
        else if (name.Any(char.IsControl)) error = "A deck name can't hold control characters.";
        return error == null;
    }

    /// <summary>
    /// Why a saved deck can't be played now, or null. Never throws: a card id the catalogue no longer has
    /// (a card removed in an update) is reported as the deck's problem, so the rest of the list still loads.
    /// </summary>
    static string? Problem(DeckRecord deck)
    {
        if (deck.Offense.Length == 0 || deck.Defense.Length == 0) return "Pick a patron God for each lane.";
        foreach (var patron in new[] { deck.Offense, deck.Defense })
        {
            if (!MythicCatalog.TryGet(patron, out var god) || !god.IsGod) return patron + " is no longer a God you can pick. Choose another patron.";
            if (god.Faction != deck.Faction) return god.Name + " is " + god.Faction + "; this deck is " + deck.Faction + ".";
        }
        foreach (var cardId in deck.Cards)
            if (!MythicCatalog.TryGet(cardId, out _)) return cardId + " is no longer in the game. Remove it from the deck.";
        try { return MythicDecks.CheckDeck(deck.Cards, new[] { deck.Offense, deck.Defense }, Rules); }
        catch (Exception ex) when (ex is KeyNotFoundException or ArgumentException) { return "This deck can't be checked. Edit it and save it again."; }
    }

    static DeckView View(DeckRecord deck)
    {
        var problem = Problem(deck);
        var (gods, heroes, humans) = MythicDecks.CountDeck(deck.Cards);
        return new DeckView
        {
            Id = deck.Id,
            Name = deck.Name,
            Faction = deck.Faction,
            Offense = deck.Offense.Length == 0 ? null : deck.Offense,
            Defense = deck.Defense.Length == 0 ? null : deck.Defense,
            Cards = deck.Cards.ToArray(),
            Counts = new DeckCounts { Gods = gods, Heroes = heroes, Humans = humans },
            Valid = problem == null,
            Problem = problem,
            UpdatedAt = deck.UpdatedAt.ToString("O")
        };
    }

    static Envelope DeckResultEnvelope(string id, string type, DeckRecord deck) =>
        Result(id, type, JsonSerializer.SerializeToElement(new DeckResult { Deck = View(deck) }, DeckJsonContext.Default.DeckResult));

    static Envelope Result(string id, string type, JsonElement payload) => new()
    {
        V = Yggdrasil.Protocol.Protocol.Version,
        Kind = Kind.Result,
        Type = type,
        Id = id,
        Payload = payload
    };

    static T? Read<T>(JsonElement? payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) where T : class
    {
        if (payload is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return JsonSerializer.Deserialize(element, info);
    }
}
