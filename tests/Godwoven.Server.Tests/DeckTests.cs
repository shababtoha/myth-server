using System.Text.Json;
using Godwoven.Client;
using Godwoven.Persistence;
using Godwoven.Server.Decks;
using Godwoven.Server.Matches;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Yggdrasil.Protocol;
using Yggdrasil.Rules.Mythic;
using static Godwoven.Server.Tests.PatronPickTests;

namespace Godwoven.Server.Tests;

/// <summary>Saved decks and bringing one to a match.</summary>
public class DeckTests
{
    sealed class RecordingJournal : IMatchJournal
    {
        public readonly List<StoredEvent> Events = new();
        public void Begin(StoredMatch match) { }
        public void Append(StoredEvent evt) { lock (Events) Events.Add(evt); }
        public void Complete(StoredResult result) { }
        public Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyList<StoredEvent>> ReadAsync(string matchId, long afterSeq, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
        public Task<ArchivedMatch?> FindAsync(string matchId, CancellationToken cancellationToken) => Task.FromResult<ArchivedMatch?>(null);
    }

    sealed class DeckApp : GodwovenApp
    {
        public readonly RecordingJournal Journal = new();

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Server:MaxDecksPerPlayer", "2");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IMatchJournal>();
                services.AddSingleton<IMatchJournal>(Journal);
            });
        }
    }

    /// <summary>A legal deck: the starter patrons, 2 other Gods, 4 Heroes and 9 Humans of the faction.</summary>
    internal static (string[] Patrons, string[] Cards) LegalDeck(string faction)
    {
        var patrons = MythicDecks.StarterPatrons(faction).ToArray();
        var cards = MythicCatalog.All.Where(c => c.Faction == faction && !c.IsToken).ToList();
        var gods = cards.Where(c => c.IsGod && !patrons.Contains(c.Id)).Take(2).Select(c => c.Id);
        var heroes = cards.Where(c => !c.IsGod && c.Class == CardClass.Hero).Take(4).Select(c => c.Id);
        var humans = cards.Where(c => !c.IsGod && c.Class == CardClass.Human).SelectMany(c => new[] { c.Id, c.Id }).Take(9);
        var deck = gods.Concat(heroes).Concat(humans).ToArray();
        Assert.Null(MythicDecks.CheckDeck(deck, patrons));
        return (patrons, deck);
    }

    static object SaveBody(string? id, string name, string[] patrons, string[] cards) =>
        new { id, name, offense = patrons[0], defense = patrons[1], cards };

    static async Task<Envelope> Send(GodwovenClient client, string type, object body) =>
        await client.SendCommandAsync(Command(type, JsonSerializer.Serialize(body)));

    static string Code(Envelope error) => error.ReadPayload<ErrorPayload>()!.Code!;

    static async Task<GodwovenClient> Player(GodwovenApp app, string name) =>
        await Connect(app, app.CreateClient(), name, autoPick: false);

    [Fact]
    public async Task Decks_are_saved_listed_renamed_edited_and_deleted()
    {
        await using var app = new DeckApp();
        await using var player = await Player(app, "Dana");
        await using var other = await Player(app, "Omar");
        var (patrons, cards) = LegalDeck(MythicCatalog.Greek);

        var empty = await Send(player, DeckMsg.List, new { });
        Assert.Equal("result", empty.Kind);
        Assert.Empty(empty.Payload!.Value.GetProperty("decks").EnumerateArray());
        var rules = empty.Payload!.Value.GetProperty("rules");
        Assert.Equal(MythicDeckRules.Default.DeckSize, rules.GetProperty("deckSize").GetInt32());
        Assert.Equal(MythicDeckRules.Default.MaxGods, rules.GetProperty("maxGods").GetInt32());
        Assert.Equal(MythicDeckRules.Default.MinGods, rules.GetProperty("minGods").GetInt32());
        Assert.Equal(MythicDeckRules.Default.MaxHeroes, rules.GetProperty("maxHeroes").GetInt32());
        Assert.Equal(MythicDeckRules.Default.MaxHumans, rules.GetProperty("maxHumans").GetInt32());
        Assert.Equal(2, rules.GetProperty("maxDecks").GetInt32());

        var saved = await Send(player, DeckMsg.Save, SaveBody(null, "  Storm  ", patrons, cards));
        Assert.Equal("result", saved.Kind);
        var deck = saved.Payload!.Value.GetProperty("deck");
        var id = deck.GetProperty("id").GetString()!;
        Assert.Equal("Storm", deck.GetProperty("name").GetString());
        Assert.Equal(MythicCatalog.Greek, deck.GetProperty("faction").GetString());
        Assert.True(deck.GetProperty("valid").GetBoolean());
        Assert.Equal(2, deck.GetProperty("counts").GetProperty("gods").GetInt32());
        Assert.Equal(4, deck.GetProperty("counts").GetProperty("heroes").GetInt32());
        Assert.Equal(9, deck.GetProperty("counts").GetProperty("humans").GetInt32());

        Assert.Equal("result", (await Send(player, DeckMsg.Rename, new { id, name = "Thunder" })).Kind);
        var edited = cards.ToArray();
        edited[0] = MythicCatalog.All.First(c => c.Faction == MythicCatalog.Greek && c.IsGod && !patrons.Contains(c.Id) && !cards.Contains(c.Id)).Id;
        var edit = await Send(player, DeckMsg.Save, SaveBody(id, "Thunder", patrons, edited));
        Assert.Equal(id, edit.Payload!.Value.GetProperty("deck").GetProperty("id").GetString());

        var list = (await Send(player, DeckMsg.List, new { })).Payload!.Value.GetProperty("decks").EnumerateArray().ToList();
        Assert.Single(list);
        Assert.Equal("Thunder", list[0].GetProperty("name").GetString());
        Assert.Equal(edited, Strings(list[0], "cards"));

        // Another player can't see, rename or delete it.
        Assert.Empty((await Send(other, DeckMsg.List, new { })).Payload!.Value.GetProperty("decks").EnumerateArray());
        Assert.Equal(DeckErr.NotFound, Code(await Send(other, DeckMsg.Rename, new { id, name = "Mine" })));
        Assert.Equal(DeckErr.NotFound, Code(await Send(other, DeckMsg.Delete, new { id })));
        Assert.Equal(DeckErr.NotFound, Code(await Send(other, DeckMsg.Save, SaveBody(id, "Mine", patrons, cards))));

        // Two decks at most here.
        Assert.Equal("result", (await Send(player, DeckMsg.Save, SaveBody(null, "Second", patrons, cards))).Kind);
        Assert.Equal(DeckErr.Limit, Code(await Send(player, DeckMsg.Save, SaveBody(null, "Third", patrons, cards))));

        var deleted = await Send(player, DeckMsg.Delete, new { id });
        Assert.True(deleted.Payload!.Value.GetProperty("deleted").GetBoolean());
        Assert.Equal(DeckErr.NotFound, Code(await Send(player, DeckMsg.Delete, new { id })));
        Assert.Single((await Send(player, DeckMsg.List, new { })).Payload!.Value.GetProperty("decks").EnumerateArray());
    }

    [Fact]
    public async Task A_card_removed_from_the_game_flags_its_deck_and_the_list_still_loads()
    {
        await using var app = new DeckApp();
        await using var player = await Player(app, "Dana");
        var (patrons, cards) = LegalDeck(MythicCatalog.Greek);
        var good = await Send(player, DeckMsg.Save, SaveBody(null, "Good", patrons, cards));
        var playerId = player.History.First(e => e.Type == Msg.SessionWelcome).ReadPayload<WelcomePayload>()!.PlayerId!;
        var now = DateTimeOffset.UtcNow.AddMinutes(1);
        await app.Services.GetRequiredService<Godwoven.Server.Stores.IDeckRepository>().SaveAsync(new Godwoven.Server.Stores.DeckRecord
        {
            Id = "old", PlayerId = playerId, Name = "Old", Faction = MythicCatalog.Greek,
            Offense = "GR99", Defense = patrons[1], Cards = cards.Take(14).Append("GR98").ToList(), CreatedAt = now, UpdatedAt = now
        });

        var list = await Send(player, DeckMsg.List, new { });
        Assert.Equal("result", list.Kind);
        var decks = list.Payload!.Value.GetProperty("decks").EnumerateArray().ToList();
        Assert.Equal(2, decks.Count);
        Assert.True(decks[0].GetProperty("valid").GetBoolean());
        Assert.False(decks[1].GetProperty("valid").GetBoolean());
        Assert.Contains("GR99", decks[1].GetProperty("problem").GetString());
    }

    [Fact]
    public async Task Creates_sent_together_never_pass_the_deck_slots()
    {
        await using var app = new DeckApp();
        await using var player = await Player(app, "Dana");
        var (patrons, cards) = LegalDeck(MythicCatalog.Greek);
        var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Send(player, DeckMsg.Save, SaveBody(null, "Deck " + i, patrons, cards))));
        Assert.Equal(2, replies.Count(r => r.Kind == "result"));
        Assert.Equal(4, replies.Count(r => r.Kind == "error" && Code(r) == DeckErr.Limit));
        Assert.Equal(2, (await Send(player, DeckMsg.List, new { })).Payload!.Value.GetProperty("decks").GetArrayLength());
    }

    [Fact]
    public async Task Unfinished_decks_are_saved_with_their_problem_and_cannot_be_played()
    {
        await using var app = new DeckApp();
        var (host, guest) = await FriendRoom(app, MythicCatalog.Greek, MythicCatalog.Norse);
        await using var _h = host;
        await using var _g = guest;
        var (patrons, cards) = LegalDeck(MythicCatalog.Greek);

        // Too many Gods: saved, flagged, and refused at the pick with the same rule.
        var otherGods = MythicCatalog.All.Where(c => c.Faction == MythicCatalog.Greek && c.IsGod && !patrons.Contains(c.Id)).Select(c => c.Id).Take(4).ToArray();
        var mortals = cards.Where(c => !MythicCatalog.Get(c).IsGod).Take(11);
        var gods = await Send(host, DeckMsg.Save, SaveBody(null, "Gods", patrons, otherGods.Concat(mortals).ToArray()));
        Assert.Equal("result", gods.Kind);
        var godsDeck = gods.Payload!.Value.GetProperty("deck");
        Assert.False(godsDeck.GetProperty("valid").GetBoolean());
        Assert.StartsWith("Too many Gods", godsDeck.GetProperty("problem").GetString());

        // A deck in progress: no patrons yet, a few cards.
        var draft = await Send(host, DeckMsg.Save, new { name = "Draft", cards = cards.Take(3) });
        var draftDeck = draft.Payload!.Value.GetProperty("deck");
        Assert.Equal(MythicCatalog.Greek, draftDeck.GetProperty("faction").GetString());
        Assert.False(draftDeck.GetProperty("valid").GetBoolean());
        Assert.False(draftDeck.TryGetProperty("offense", out _));
        var empty = await Send(guest, DeckMsg.Save, new { name = "Empty", faction = "norse", cards = Array.Empty<string>() });
        Assert.Equal(MythicCatalog.Norse, empty.Payload!.Value.GetProperty("deck").GetProperty("faction").GetString());
        Assert.Equal(Err.Payload, Code(await Send(guest, DeckMsg.Save, new { name = "Nothing", cards = Array.Empty<string>() })));

        // Still refused: too many cards, unknown cards, a non-God patron and bad names. The host is at its 2 decks here,
        // so these edit the draft, and a refusal leaves it as it was.
        var draftId = draftDeck.GetProperty("id").GetString();
        Assert.Equal(DeckErr.Limit, Code(await Send(host, DeckMsg.Save, SaveBody(null, "Over", patrons, cards))));
        Assert.Equal(DeckErr.Invalid, Code(await Send(host, DeckMsg.Save, SaveBody(draftId, "Big", patrons, cards.Concat(cards.Take(1)).ToArray()))));
        Assert.Equal(DeckErr.Invalid, Code(await Send(host, DeckMsg.Save, SaveBody(draftId, "Odd", patrons, cards.Take(14).Append("XX99").ToArray()))));
        var mortal = cards.First(c => !MythicCatalog.Get(c).IsGod);
        Assert.Equal(DeckErr.Invalid, Code(await Send(host, DeckMsg.Save, SaveBody(draftId, "Odd", new[] { mortal, patrons[1] }, cards))));
        Assert.Equal(Err.Payload, Code(await Send(host, DeckMsg.Save, SaveBody(draftId, " ", patrons, cards))));
        Assert.Equal(Err.Payload, Code(await Send(host, DeckMsg.Save, SaveBody(draftId, new string('x', 33), patrons, cards))));

        await WaitFor(host, V3Msg.Pick);
        var godsId = godsDeck.GetProperty("id").GetString();
        var refused = await Send(host, Msg.V3Patrons, new { deckId = godsId });
        Assert.Equal(DeckErr.Invalid, Code(refused));
        Assert.StartsWith("Too many Gods", refused.ReadPayload<ErrorPayload>()!.Message);
        Assert.Equal(DeckErr.Invalid, Code(await Send(host, Msg.V3Patrons, new { deckId = draftDeck.GetProperty("id").GetString() })));
        Assert.DoesNotContain(guest.History, item => item.Type == V3Msg.Picked);
    }

    [Fact]
    public async Task A_saved_deck_is_brought_to_a_match_and_the_opponent_never_sees_it()
    {
        await using var app = new DeckApp();
        var (host, guest) = await FriendRoom(app, MythicCatalog.Greek, MythicCatalog.Norse);
        await using var _h = host;
        await using var _g = guest;
        var (patrons, cards) = LegalDeck(MythicCatalog.Greek);
        var saved = await Send(host, DeckMsg.Save, SaveBody(null, "Storm", patrons, cards));
        var deckId = saved.Payload!.Value.GetProperty("deck").GetProperty("id").GetString()!;
        await WaitFor(host, V3Msg.Pick);

        Assert.Equal("result", (await Send(host, Msg.V3Patrons, new { deckId })).Kind);
        Assert.Equal("result", (await guest.CommandAsync(Msg.V3Patrons, MythicProtocol.StarterPatrons(MythicCatalog.Norse))).Kind);

        var state = (await WaitFor(host, Msg.V3State)).ReadPayload<V3StateView>()!;
        var mine = state.Seats![0];
        Assert.Equal(patrons, mine.Patrons);
        var deckGods = cards.Where(c => MythicCatalog.Get(c).IsGod).ToArray();
        Assert.Equal(deckGods.Length, mine.PantheonCount);
        Assert.All(mine.Hand!, card => Assert.Contains(card.CardId, cards));
        Assert.All(mine.Hand!, card => Assert.False(MythicCatalog.Get(card.CardId!).IsGod));
        Assert.Equal(MythicDeckRules.Default.OpeningHand, mine.HandCount);
        Assert.Equal(cards.Length - deckGods.Length - mine.HandCount, mine.DeckCount);

        // The guest learns the host's patrons at the start, and nothing of the deck.
        await WaitFor(guest, Msg.V3State);
        foreach (var item in guest.History)
        {
            var raw = item.Payload?.GetRawText() ?? "";
            Assert.DoesNotContain(deckId, raw);
            foreach (var god in deckGods) Assert.DoesNotContain(god, raw);
        }
        var guestView = (await WaitFor(guest, Msg.V3State)).ReadPayload<V3StateView>()!.Seats![0];
        Assert.True(guestView.Hand == null || guestView.Hand.Length == 0, "the guest must not see the host's hand");
        Assert.Equal(-1, guestView.PantheonCount);
        Assert.Equal(-1, guestView.FavoursLeft);

        // The private audit keeps what a replay needs: the deck, its Gods and the deck rules.
        var opening = app.Journal.Events.First(e => e.Type == V3Msg.Started);
        using var audit = JsonDocument.Parse(opening.PayloadJson);
        var seat = audit.RootElement.GetProperty("seats")[0];
        Assert.Equal(deckId, seat.GetProperty("deckId").GetString());
        Assert.Equal(deckGods, seat.GetProperty("deckGods").EnumerateArray().Select(x => x.GetString()));
        // The seat without a deck plays the fixed starter deck, whose Gods are recorded too.
        var starter = MythicDecks.StarterSeat(MythicDecks.StarterPatrons(MythicCatalog.Norse).ToList());
        Assert.Equal(starter.DeckGods, audit.RootElement.GetProperty("seats")[1].GetProperty("deckGods").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(MythicDeckRules.Default.MaxGods, audit.RootElement.GetProperty("deckRules").GetProperty("maxGods").GetInt32());
        await host.CommandAsync(Msg.MatchConcede, new EmptyPayload());
    }

    [Fact]
    public async Task Picks_never_take_an_unchecked_deck_or_a_god_list()
    {
        await using var app = new DeckApp();
        var (host, guest) = await FriendRoom(app, MythicCatalog.Greek, MythicCatalog.Norse);
        await using var _h = host;
        await using var _g = guest;
        await WaitFor(host, V3Msg.Pick);
        var (patrons, cards) = LegalDeck(MythicCatalog.Greek);
        var gods = cards.Where(c => MythicCatalog.Get(c).IsGod).ToArray();

        Assert.Equal(Err.Payload, Code(await Send(host, Msg.V3Patrons, new { offense = patrons[0], defense = patrons[1], deckGods = gods })));
        Assert.Equal(DeckErr.Invalid, Code(await Send(host, Msg.V3Patrons, new { offense = patrons[0], defense = patrons[1], deck = cards.Take(14) })));
        Assert.Equal(DeckErr.NotFound, Code(await Send(host, Msg.V3Patrons, new { deckId = "nope" })));
        Assert.Equal(Err.Payload, Code(await Send(host, Msg.V3Patrons, new { deckId = "x", offense = patrons[0], defense = patrons[1] })));
        var (norsePatrons, norseCards) = LegalDeck(MythicCatalog.Norse);
        Assert.Equal(Err.Payload, Code(await Send(host, Msg.V3Patrons, new { offense = norsePatrons[0], defense = norsePatrons[1], deck = norseCards })));
        Assert.DoesNotContain(guest.History, item => item.Type == V3Msg.Picked);

        // An inline deck list is checked and used.
        Assert.Equal("result", (await Send(host, Msg.V3Patrons, new { offense = patrons[0], defense = patrons[1], deck = cards })).Kind);
        Assert.Equal("result", (await guest.CommandAsync(Msg.V3Patrons, MythicProtocol.StarterPatrons(MythicCatalog.Norse))).Kind);
        var state = (await WaitFor(host, Msg.V3State)).ReadPayload<V3StateView>()!;
        Assert.Equal(gods.Length, state.Seats![0].PantheonCount);
        await host.CommandAsync(Msg.MatchConcede, new EmptyPayload());
    }
}
