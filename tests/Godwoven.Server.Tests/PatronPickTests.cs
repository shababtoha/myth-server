using System.Text.Json;
using Godwoven.Client;
using Godwoven.Server.Matches;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Yggdrasil.Protocol;
using Yggdrasil.Rules.Mythic;

namespace Godwoven.Server.Tests;

/// <summary>The blind patron pick before every match.</summary>
public class PatronPickTests
{
    sealed class ShortPickApp : GodwovenApp
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Server:PatronPickSeconds", "1");
        }
    }

    [Fact]
    public async Task Picks_are_blind_until_both_are_in()
    {
        await using var app = new GodwovenApp();
        var (host, guest) = await FriendRoom(app, MythicCatalog.Greek, MythicCatalog.Norse);
        await using var _h = host;
        await using var _g = guest;

        var hostPick = await WaitFor(host, V3Msg.Pick);
        var guestPick = await WaitFor(guest, V3Msg.Pick);
        Assert.Equal(MythicCatalog.Greek, WireRead.String(hostPick.Payload, "faction"));
        Assert.Equal(MythicCatalog.Norse, WireRead.String(guestPick.Payload, "faction"));
        Assert.Equal(MythicCatalog.Gods(MythicCatalog.Greek).Select(g => g.Id), Strings(hostPick.Payload, "gods"));
        var starter = hostPick.Payload!.Value.GetProperty("starter");
        Assert.Equal(MythicDecks.StarterPatrons(MythicCatalog.Greek)[0], starter.GetProperty("offense").GetString());
        Assert.Equal(MythicDecks.StarterPatrons(MythicCatalog.Greek)[1], starter.GetProperty("defense").GetString());
        Assert.False(guestPick.Payload!.Value.GetRawText().Contains(MythicCatalog.Greek), "the guest must not learn the host's faction from its pick");

        // The host picks a pair that is not the starter one.
        var greek = MythicCatalog.Gods(MythicCatalog.Greek).Select(g => g.Id).ToArray();
        var hostGods = new[] { greek[^1], greek[0] };
        var accepted = await host.CommandAsync(Msg.V3Patrons, new V3PatronPicksPayload { Offense = hostGods[0], Defense = hostGods[1] });
        Assert.Equal("result", accepted.Kind);
        var picked = await WaitFor(guest, V3Msg.Picked);
        Assert.Equal(new[] { true, false }, picked.Payload!.Value.GetProperty("picked").EnumerateArray().Select(x => x.GetBoolean()));
        await Task.Delay(200);
        Assert.DoesNotContain(guest.History, item => item.Type == V3Msg.Started || item.Type == Msg.V3State);
        foreach (var item in guest.History)
            foreach (var god in hostGods)
                Assert.DoesNotContain(god, item.Payload?.GetRawText() ?? "");

        var norse = MythicCatalog.Gods(MythicCatalog.Norse).Select(g => g.Id).ToArray();
        var guestGods = new[] { norse[1], norse[^1] };
        Assert.Equal("result", (await guest.CommandAsync(Msg.V3Patrons, new V3PatronPicksPayload { Offense = guestGods[0], Defense = guestGods[1] })).Kind);

        var started = await WaitFor(guest, V3Msg.Started);
        var seats = started.Payload!.Value.GetProperty("seats");
        Assert.Equal(hostGods, Strings(seats[0], "patrons"));
        Assert.Equal(guestGods, Strings(seats[1], "patrons"));
        Assert.False(seats[0].GetProperty("autoPicked").GetBoolean());
        var state = (await WaitFor(host, Msg.V3State)).ReadPayload<V3StateView>()!;
        Assert.Equal(hostGods, state.Seats![0].Patrons);
        Assert.Equal(guestGods, state.Seats![1].Patrons);
        Assert.Equal(MythicCatalog.Gods(MythicCatalog.Greek).Count - 2, state.Seats![0].PantheonCount);
        await host.CommandAsync(Msg.MatchConcede, new EmptyPayload());
    }

    [Fact]
    public async Task Bad_picks_and_early_plays_are_refused()
    {
        await using var app = new GodwovenApp();
        var (host, guest) = await FriendRoom(app, MythicCatalog.Roman, MythicCatalog.Norse);
        await using var _h = host;
        await using var _g = guest;
        await WaitFor(host, V3Msg.Pick);

        var greek = MythicDecks.StarterPatrons(MythicCatalog.Greek);
        var roman = MythicDecks.StarterPatrons(MythicCatalog.Roman);
        var wrongFaction = await host.CommandAsync(Msg.V3Patrons, new V3PatronPicksPayload { Offense = greek[0], Defense = greek[1] });
        Assert.Equal(Err.Payload, WireRead.String(wrongFaction.Payload, "code"));
        var twice = await host.CommandAsync(Msg.V3Patrons, new V3PatronPicksPayload { Offense = roman[0], Defense = roman[0] });
        Assert.Equal(Err.Payload, WireRead.String(twice.Payload, "code"));
        var notAGod = await host.CommandAsync(Msg.V3Patrons, new V3PatronPicksPayload { Offense = "RO01", Defense = roman[1] });
        Assert.Equal(Err.Payload, WireRead.String(notAGod.Payload, "code"));
        var early = await host.CommandAsync(Msg.V3Pass, new EmptyPayload());
        Assert.Equal(Err.Phase, WireRead.String(early.Payload, "code"));
        var queue = await host.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.Equal(Err.AlreadyInMatch, WireRead.String(queue.Payload, "code"));
    }

    [Fact]
    public async Task A_seat_that_does_not_pick_gets_the_starter_pair()
    {
        await using var app = new ShortPickApp();
        var (host, guest) = await FriendRoom(app, MythicCatalog.Greek, MythicCatalog.Roman);
        await using var _h = host;
        await using var _g = guest;
        var roman = MythicCatalog.Gods(MythicCatalog.Roman).Select(g => g.Id).ToArray();
        var guestGods = new[] { roman[^1], roman[^2] };
        await guest.CommandAsync(Msg.V3Patrons, new V3PatronPicksPayload { Offense = guestGods[0], Defense = guestGods[1] });

        var started = await WaitFor(host, V3Msg.Started, TimeSpan.FromSeconds(10));
        var seats = started.Payload!.Value.GetProperty("seats");
        Assert.Equal(MythicDecks.StarterPatrons(MythicCatalog.Greek), Strings(seats[0], "patrons"));
        Assert.True(seats[0].GetProperty("autoPicked").GetBoolean());
        Assert.Equal(guestGods, Strings(seats[1], "patrons"));
        Assert.False(seats[1].GetProperty("autoPicked").GetBoolean());
        await host.CommandAsync(Msg.MatchConcede, new EmptyPayload());
    }

    [Fact]
    public async Task Leaving_during_the_pick_cancels_it_and_frees_both()
    {
        await using var app = new GodwovenApp();
        var (host, guest) = await FriendRoom(app, null, null);
        await using var _h = host;
        await using var _g = guest;
        await WaitFor(guest, V3Msg.Pick);
        Assert.Equal("result", (await host.CommandAsync(Msg.MatchLeave, new EmptyPayload())).Kind);
        var cancelled = await WaitFor(guest, V3Msg.PickCancelled);
        Assert.Equal("left", WireRead.String(cancelled.Payload, "reason"));
        Assert.Equal("a", WireRead.String(cancelled.Payload, "seat"));
        var late = await guest.CommandAsync(Msg.V3Patrons, MythicProtocol.StarterPatrons(MythicCatalog.Greek));
        Assert.Equal(Err.Phase, WireRead.String(late.Payload, "code"));
        Assert.True(WireRead.Bool((await host.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" })).Payload, "queued"));
        Assert.False(string.IsNullOrEmpty(WireRead.String((await guest.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" })).Payload, "matchId")));
    }

    [Fact]
    public async Task A_resume_during_the_pick_returns_the_pick()
    {
        await using var app = new GodwovenApp();
        var (host, guest) = await FriendRoom(app, MythicCatalog.Norse, null);
        await using var _h = host;
        await using var _g = guest;
        await WaitFor(host, V3Msg.Pick);
        var tyrLoki = MythicProtocol.StarterPatrons(MythicCatalog.Norse);
        await host.CommandAsync(Msg.V3Patrons, tyrLoki);
        var resumed = await host.CommandAsync(Msg.SessionResume, new ResumeCommand { AfterSeq = 0 });
        Assert.Equal("result", resumed.Kind);
        var pick = resumed.Payload!.Value.GetProperty("pick");
        Assert.Equal(MythicCatalog.Norse, pick.GetProperty("faction").GetString());
        Assert.Equal(tyrLoki.Offense, pick.GetProperty("current").GetProperty("offense").GetString());
        Assert.False(resumed.Payload!.Value.TryGetProperty("state", out _));
    }

    [Fact]
    public async Task A_resume_tells_the_player_the_opponent_has_picked()
    {
        await using var app = new GodwovenApp();
        var (host, guest) = await FriendRoom(app, MythicCatalog.Norse, MythicCatalog.Roman);
        await using var _h = host;
        await using var _g = guest;
        await WaitFor(guest, V3Msg.Pick);
        var tyrLoki = MythicProtocol.StarterPatrons(MythicCatalog.Norse);
        await host.CommandAsync(Msg.V3Patrons, tyrLoki);
        await WaitFor(guest, V3Msg.Picked);
        var before = guest.History.Count(item => item.Type == V3Msg.Picked);

        var resumed = await guest.CommandAsync(Msg.SessionResume, new ResumeCommand { AfterSeq = 0 });
        Assert.Equal("result", resumed.Kind);
        for (var i = 0; i < 100 && guest.History.Count(item => item.Type == V3Msg.Picked) == before; i++) await Task.Delay(20);
        var again = guest.History.Last(item => item.Type == V3Msg.Picked);
        Assert.Equal(before + 1, guest.History.Count(item => item.Type == V3Msg.Picked));
        Assert.Equal("a", WireRead.String(again.Payload, "seat"));
        Assert.Equal(new[] { true, false }, again.Payload!.Value.GetProperty("picked").EnumerateArray().Select(x => x.GetBoolean()));
        var raw = again.Payload!.Value.GetRawText();
        Assert.DoesNotContain(MythicCatalog.Norse, raw);
        Assert.DoesNotContain(tyrLoki.Offense!, raw);
        Assert.DoesNotContain(tyrLoki.Defense!, raw);

        // Nobody has picked for the guest yet, so a resume by the host sends no extra update.
        var hostBefore = host.History.Count(item => item.Type == V3Msg.Picked);
        await host.CommandAsync(Msg.SessionResume, new ResumeCommand { AfterSeq = 0 });
        await Task.Delay(200);
        Assert.Equal(hostBefore, host.History.Count(item => item.Type == V3Msg.Picked));
    }

    [Fact]
    public async Task The_ai_picks_its_own_patrons_and_favoured_gods_stay_hidden()
    {
        await using var app = new GodwovenApp();
        var http = app.CreateClient();
        await using var aria = await Connect(app, http, "Aria", autoPick: true);
        var sawHiddenFavour = false;
        for (var game = 0; game < 4 && !sawHiddenFavour; game++)
        {
            var joined = await aria.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "ai" });
            var matchId = WireRead.String(joined.Payload, "matchId");
            var started = await WaitFor(aria, V3Msg.Started, TimeSpan.FromSeconds(10), matchId);
            var ai = started.Payload!.Value.GetProperty("seats")[1];
            var aiGods = Strings(ai, "patrons");
            Assert.Equal(2, aiGods.Length);
            Assert.Null(MythicMatch.ValidatePatrons(aiGods.ToList()));
            Assert.All(aiGods, id => Assert.Equal(ai.GetProperty("faction").GetString(), MythicCatalog.Get(id).Faction));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await ScriptedSeat.PlayUntilOver(aria, cts.Token);
            foreach (var item in aria.History.Where(i => i.Type == Msg.V3Resolved && i.MatchId == matchId))
                foreach (var e in item.ReadPayload<V3ResolvedPayload>()!.Events!.Where(e => e.Kind == "DivineFavour"))
                {
                    if (e.Seat == 1)
                    {
                        Assert.Null(e.CardId);
                        Assert.Equal(-1, e.CardInstanceId);
                        sawHiddenFavour = true;
                    }
                    else Assert.False(string.IsNullOrEmpty(e.CardId));
                }
            await aria.CommandAsync(Msg.MatchLeave, new EmptyPayload());
            await Task.Delay(100);
        }
        Assert.True(sawHiddenFavour, "the AI never received a Divine Favour in four matches");
    }

    [Fact]
    public async Task Shutdown_ends_live_matches_and_picks_without_a_winner()
    {
        await using var app = new GodwovenApp();
        var http = app.CreateClient();
        await using var aria = await Connect(app, http, "Aria", autoPick: true);
        await using var bryn = await Connect(app, http, "Bryn", autoPick: true);
        await aria.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await bryn.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await WaitFor(aria, V3Msg.Started);
        var (host, guest) = await FriendRoom(app, null, null);
        await using var _h = host;
        await using var _g = guest;
        await WaitFor(host, V3Msg.Pick);

        await app.Services.GetRequiredService<IGameCoordinator>().ShutdownAsync();

        var over = await WaitFor(bryn, Msg.GameOver);
        Assert.Equal(MatchActor.ServerRestart, WireRead.String(over.Payload, "reason"));
        Assert.Equal("draw", WireRead.String(over.Payload, "outcome"));
        var cancelled = await WaitFor(guest, V3Msg.PickCancelled);
        Assert.Equal(MatchActor.ServerRestart, WireRead.String(cancelled.Payload, "reason"));
    }

    [Fact]
    public async Task A_match_that_fails_to_start_releases_both_players()
    {
        await using var app = new GodwovenApp();
        var coordinator = (GameCoordinator)app.Services.GetRequiredService<IGameCoordinator>();
        coordinator.FailStartForTest = _ => true;
        var (host, guest) = await FriendRoom(app, MythicCatalog.Greek, MythicCatalog.Norse);
        await using var _h = host;
        await using var _g = guest;
        await WaitFor(host, V3Msg.Pick);
        await host.CommandAsync(Msg.V3Patrons, MythicProtocol.StarterPatrons(MythicCatalog.Greek));
        var last = await guest.CommandAsync(Msg.V3Patrons, MythicProtocol.StarterPatrons(MythicCatalog.Norse));
        Assert.Equal("error", last.Kind);
        var cancelled = await WaitFor(host, V3Msg.PickCancelled);
        Assert.Equal(GameCoordinator.StartFailed, WireRead.String(cancelled.Payload, "reason"));
        coordinator.FailStartForTest = null;
        Assert.True(WireRead.Bool((await host.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" })).Payload, "queued"));
        var paired = await guest.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.False(string.IsNullOrEmpty(WireRead.String(paired.Payload, "matchId")));
    }

    [Fact]
    public async Task An_old_app_is_told_to_update()
    {
        await using var app = new GodwovenApp();
        var http = app.CreateClient();
        await using var old = await Connect(app, http, "Oldie", autoPick: true);
        var socketField = typeof(GodwovenClient).GetField("_socket", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var socket = (System.Net.WebSockets.WebSocket)socketField.GetValue(old)!;
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"v\":1,\"kind\":\"command\",\"type\":\"session.ping\",\"id\":\"old-1\",\"payload\":{}}");
        await socket.SendAsync(bytes, System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
        var refused = await WaitFor(old, "error");
        Assert.Equal(Err.UnsupportedVersion, WireRead.String(refused.Payload, "code"));
        Assert.Contains("update", WireRead.String(refused.Payload, "message"));
        var bye = await WaitFor(old, Msg.SessionBye);
        Assert.Equal("unsupported-version", WireRead.String(bye.Payload, "reason"));
        Assert.All(old.History, item => Assert.Equal(GodwovenClient.ProtocolVersion, item.V));
    }

    internal static async Task<(GodwovenClient Host, GodwovenClient Guest)> FriendRoom(GodwovenApp app, string? hostFaction, string? guestFaction)
    {
        var http = app.CreateClient();
        var host = await Connect(app, http, "Host", autoPick: false);
        var guest = await Connect(app, http, "Guest", autoPick: false);
        var created = await host.SendCommandAsync(Command(Msg.RoomCreate, hostFaction == null ? "{}" : "{\"faction\":\"" + hostFaction + "\"}"));
        var code = WireRead.String(created.Payload, "code");
        await guest.SendCommandAsync(Command(Msg.RoomJoin, "{\"code\":\"" + code + "\"" + (guestFaction == null ? "" : ",\"faction\":\"" + guestFaction + "\"") + "}"));
        Assert.Equal("result", (await host.CommandAsync(Msg.RoomStart, new EmptyPayload())).Kind);
        return (host, guest);
    }

    internal static Envelope Command(string type, string json) => new()
    {
        V = GodwovenClient.ProtocolVersion,
        Kind = Kind.Command,
        Type = type,
        Id = Guid.NewGuid().ToString("N"),
        Payload = JsonDocument.Parse(json).RootElement.Clone()
    };

    internal static async Task<GodwovenClient> Connect(GodwovenApp app, HttpClient http, string name, bool autoPick)
    {
        var login = await GodwovenClient.GuestAsync(http, name);
        var socket = await app.Server.CreateWebSocketClient().ConnectAsync(
            new Uri(app.Server.BaseAddress, "ws?access_token=" + Uri.EscapeDataString(login.AccessToken)),
            CancellationToken.None);
        var client = new GodwovenClient { AutoPickPatrons = autoPick };
        await client.AdoptAsync(socket);
        return client;
    }

    internal static string[] Strings(JsonElement? node, string name) =>
        node!.Value.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();

    internal static async Task<Envelope> WaitFor(GodwovenClient client, string type, TimeSpan? limit = null, string? matchId = null)
    {
        var until = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < until)
        {
            var found = client.History.LastOrDefault(item => item.Type == type && (matchId == null || item.MatchId == matchId));
            if (found != null) return found;
            await Task.Delay(20);
        }
        throw new TimeoutException("No " + type);
    }
}
