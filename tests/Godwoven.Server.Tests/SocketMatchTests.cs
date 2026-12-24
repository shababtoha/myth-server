using System.Net.WebSockets;
using Godwoven.Client;
using Yggdrasil.Protocol;
using Godwoven.Server;
using Godwoven.Server.Matches;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Godwoven.Server.Tests;

public class GodwovenApp : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("Database:Disable", "true");
        builder.UseSetting("Auth:SigningKey", AuthOptions.DevSigningKey);
        builder.UseSetting("Server:TurnTimeoutSeconds", "0");
        builder.UseSetting("Server:AiThinkMilliseconds", "0");
        builder.UseSetting("Server:DisconnectGraceSeconds", "30");
        builder.UseSetting("Server:HeartbeatIntervalSeconds", "30");
        builder.UseSetting("Server:HeartbeatTimeoutSeconds", "90");
        builder.UseSetting("Server:RateLimitPerSecond", "100");
        builder.UseSetting("Server:RateLimitBurst", "200");
        builder.UseSetting("Server:ShutdownDrainSeconds", "0");
        builder.UseSetting("Server:GuestAuthPerMinute", "0");
        builder.UseSetting("Server:MetricsToken", MetricsToken);
    }

    public const string MetricsToken = "test-metrics-token";
}

public class SocketMatchTests : IClassFixture<GodwovenApp>
{
    readonly GodwovenApp _app;

    public SocketMatchTests(GodwovenApp app) => _app = app;

    [Fact]
    public async Task Health_ready_and_metrics_respond()
    {
        var http = _app.CreateClient();
        var health = await http.GetAsync("/health");
        var ready = await http.GetAsync("/ready");
        using var metricsRequest = new HttpRequestMessage(HttpMethod.Get, "/metrics");
        metricsRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", GodwovenApp.MetricsToken);
        using var metricsResponse = await http.SendAsync(metricsRequest);
        Assert.True(metricsResponse.IsSuccessStatusCode);
        var metrics = await metricsResponse.Content.ReadAsStringAsync();
        Assert.True(health.IsSuccessStatusCode);
        Assert.True(ready.IsSuccessStatusCode);
        Assert.Contains("godwoven_connections", metrics);
        Assert.Equal(0, _app.Services.GetRequiredService<IOptions<ServerOptions>>().Value.ShutdownDrainSeconds);
    }

    [Fact]
    public async Task Two_players_queue_and_play_to_game_over()
    {
        var (a, b) = await Pair("casual");
        await using var _a = a;
        await using var _b = b;
        await Task.WhenAll(ScriptedSeat.PlayUntilOver(a, Cancel()), ScriptedSeat.PlayUntilOver(b, Cancel()));
        AssertEvents(a);
        AssertEvents(b);
    }

    [Fact]
    public async Task Friend_room_plays_to_game_over()
    {
        var http = _app.CreateClient();
        await using var host = await Connect(http, "Host");
        await using var guest = await Connect(http, "Guest");
        var created = await host.CommandAsync(Msg.RoomCreate, new EmptyPayload());
        Assert.Equal("result", created.Kind);
        var code = WireRead.String(created.Payload, "code");
        Assert.False(string.IsNullOrWhiteSpace(code));
        var joined = await guest.CommandAsync(Msg.RoomJoin, new RoomJoinPayload { Code = code });
        Assert.Equal("result", joined.Kind);
        var started = await host.CommandAsync(Msg.RoomStart, new EmptyPayload());
        Assert.Equal("result", started.Kind);
        Assert.False(string.IsNullOrWhiteSpace(WireRead.String(started.Payload, "matchId")));
        await Task.WhenAll(ScriptedSeat.PlayUntilOver(host, Cancel()), ScriptedSeat.PlayUntilOver(guest, Cancel()));
        AssertEvents(host);
    }

    [Fact]
    public async Task Guests_rematch_then_one_quits_and_both_can_queue()
    {
        var http = _app.CreateClient();
        await using var aria = await Connect(http, "Aria");
        await using var bryn = await Connect(http, "Bryn");
        await aria.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        var matched = await bryn.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        var firstId = WireRead.String(matched.Payload, "matchId");
        var started = await WaitUntil(aria, item => item.Type == V3Msg.Started, Cancel());
        var seats = started.Payload!.Value.GetProperty("seats");
        Assert.Equal("Aria", seats[0].GetProperty("name").GetString());
        Assert.Equal("Bryn", seats[1].GetProperty("name").GetString());
        Assert.Equal(0, started.Payload!.Value.GetProperty("yourSeat").GetInt32());

        var conceded = await aria.CommandAsync(Msg.MatchConcede, new EmptyPayload());
        Assert.Equal("result", conceded.Kind);
        var over = await WaitUntil(bryn, item => item.Type == Msg.GameOver && item.MatchId == firstId, Cancel());
        Assert.Equal("concede", WireRead.String(over.Payload, "reason"));
        Assert.Equal("b", WireRead.String(over.Payload, "winnerSeat"));
        Assert.Equal("Bryn", WireRead.String(over.Payload, "winnerName"));

        var waiting = await aria.CommandAsync(Msg.MatchRematch, new EmptyPayload());
        Assert.True(WireRead.Bool(waiting.Payload, "waiting"));
        var requested = await WaitUntil(bryn, item => item.Type == Msg.RematchRequested, Cancel());
        Assert.Equal("Aria", WireRead.String(requested.Payload, "displayName"));
        var again = await bryn.CommandAsync(Msg.MatchRematch, new EmptyPayload());
        Assert.True(WireRead.Bool(again.Payload, "matched"));
        var secondId = WireRead.String(again.Payload, "matchId");
        Assert.NotEqual(firstId, secondId);
        await WaitUntil(aria, item => item.Type == V3Msg.Started && item.MatchId == secondId, Cancel());

        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchLeave, new EmptyPayload())).Kind);
        var left = await WaitUntil(bryn, item => item.Type == Msg.GameOver && item.MatchId == secondId, Cancel());
        Assert.Equal("leave", WireRead.String(left.Payload, "reason"));
        Assert.Equal("b", WireRead.String(left.Payload, "winnerSeat"));

        var requeued = await aria.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.Equal("result", requeued.Kind);
        Assert.True(WireRead.Bool(requeued.Payload, "queued"));
        var repaired = await bryn.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.Equal("result", repaired.Kind);
        Assert.False(string.IsNullOrWhiteSpace(WireRead.String(repaired.Payload, "matchId")));
        Assert.NotEqual(secondId, WireRead.String(repaired.Payload, "matchId"));
    }

    [Fact]
    public async Task Leaving_a_rematch_tells_the_opponent()
    {
        var http = _app.CreateClient();
        await using var aria = await Connect(http, "Aria");
        await using var bryn = await Connect(http, "Bryn");
        await aria.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await bryn.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await WaitUntil(aria, item => item.Type == V3Msg.Started, Cancel());
        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchForfeit, new EmptyPayload())).Kind);
        await WaitUntil(bryn, item => item.Type == Msg.GameOver, Cancel());
        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchRematch, new EmptyPayload())).Kind);
        Assert.Equal("result", (await bryn.CommandAsync(Msg.MatchLeave, new EmptyPayload())).Kind);
        var declined = await WaitUntil(aria, item => item.Type == Msg.RematchDeclined, Cancel());
        Assert.Equal("left", WireRead.String(declined.Payload, "reason"));
        Assert.Equal("Bryn", WireRead.String(declined.Payload, "name"));
    }

    [Fact]
    public async Task Out_of_turn_and_retired_v2_inputs_are_rejected()
    {
        var (a, b) = await Pair("casual");
        await using var _a = a;
        await using var _b = b;
        var state = (await WaitUntil(a, item => item.Type == Msg.V3State, Cancel())).ReadPayload<V3StateView>()!;
        var waiting = state.SeatToAct == 0 ? b : a;
        var acting = state.SeatToAct == 0 ? a : b;
        var early = await waiting.CommandAsync(Msg.V3Pass, new EmptyPayload());
        Assert.Equal(Err.NotYourTurn, WireRead.String(early.Payload, "code"));
        var old = await acting.CommandAsync(Msg.MatchPlay, new PlayPayload { CardId = "RM01", Lane = "offense", Index = 0 });
        Assert.Equal(Err.UnknownType, WireRead.String(old.Payload, "code"));
        var bogus = await acting.CommandAsync(Msg.V3Play, new V3PlayPayload { CardInstanceId = 99999, Lane = 0, Stance = "Offense" });
        Assert.Equal(Err.Illegal, WireRead.String(bogus.Payload, "code"));
    }

    [Fact]
    public async Task Both_seats_get_state_first_then_every_input_resolved()
    {
        var (a, b) = await Pair("casual");
        await using var _a = a;
        await using var _b = b;
        var stateA = (await WaitUntil(a, item => item.Type == Msg.V3State, Cancel())).ReadPayload<V3StateView>()!;
        var stateB = (await WaitUntil(b, item => item.Type == Msg.V3State, Cancel())).ReadPayload<V3StateView>()!;
        Assert.Equal(0, stateA.YourSeat);
        Assert.Equal(1, stateB.YourSeat);
        Assert.Equal(5, stateA.Seats![0].Hand!.Length);
        Assert.Empty(stateA.Seats![1].Hand!);
        Assert.Equal(5, stateA.Seats![1].HandCount);
        var actor = stateA.SeatToAct == 0 ? a : b;
        var actorState = stateA.SeatToAct == 0 ? stateA : stateB;
        var play = actorState.LegalPlays![0];
        var accepted = await actor.CommandAsync(Msg.V3Play, new V3PlayPayload { CardInstanceId = play.CardInstanceId, Lane = play.Lane, Stance = play.Stance });
        Assert.Equal("result", accepted.Kind);
        // Some plays open a choice for the player who made it (Velites, Remus, Camilla, Numa).
        // Only that player's view shows the choice; both views then keep that seat to act.
        var mine = (await WaitUntil(actor, item => item.Type == Msg.V3Resolved, Cancel())).ReadPayload<V3ResolvedPayload>()!;
        var openedChoice = mine.State!.Choice?.Seat == actorState.YourSeat;
        var expectedSeat = openedChoice ? actorState.YourSeat : 1 - actorState.YourSeat;
        foreach (var seat in new[] { a, b })
        {
            var resolved = (await WaitUntil(seat, item => item.Type == Msg.V3Resolved, Cancel())).ReadPayload<V3ResolvedPayload>()!;
            Assert.Equal(0, resolved.ActionIndex);
            Assert.Contains(resolved.Events!, e => e.Kind == "CardPlayed" && e.CardInstanceId == play.CardInstanceId);
            Assert.Equal(expectedSeat, resolved.State!.SeatToAct);
        }
        var clock = await WaitUntil(a, item => item.Type == V3Msg.Clock, Cancel());
        Assert.True(clock.Payload!.Value.TryGetProperty("actionIndex", out _));
    }

    [Fact]
    public async Task A_guest_plays_the_random_ai_to_game_over()
    {
        var http = _app.CreateClient();
        await using var aria = await Connect(http, "Aria");
        var joined = await aria.SendCommandAsync(Command(Msg.QueueJoin, """{"mode":"ai","faction":"roman"}"""));
        Assert.Equal("result", joined.Kind);
        Assert.Equal("ai", WireRead.String(joined.Payload, "mode"));
        var started = await WaitUntil(aria, item => item.Type == V3Msg.Started, Cancel());
        var seats = started.Payload!.Value.GetProperty("seats");
        Assert.Equal("ROMAN", seats[0].GetProperty("faction").GetString());
        Assert.True(seats[1].GetProperty("isAi").GetBoolean());
        await ScriptedSeat.PlayUntilOver(aria, Cancel());
        var over = aria.History.Last(item => item.Type == Msg.GameOver).ReadPayload<GameOverPayload>()!;
        Assert.Equal("rounds", over.Reason);
        Assert.Contains(aria.History, item => item.Type == Msg.V3Resolved && item.ReadPayload<V3ResolvedPayload>()!.Events!.Any(e => e.Seat == 1 && e.Kind == "CardPlayed"));

        var rematch = await aria.CommandAsync(Msg.MatchRematch, new EmptyPayload());
        Assert.True(WireRead.Bool(rematch.Payload, "matched"));
        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchConcede, new EmptyPayload())).Kind);
    }

    [Fact]
    public async Task Friends_pick_factions_and_a_bad_faction_is_refused()
    {
        var http = _app.CreateClient();
        await using var host = await Connect(http, "Host");
        await using var guest = await Connect(http, "Guest");
        var bad = await host.SendCommandAsync(Command(Msg.RoomCreate, """{"faction":"atlantis"}"""));
        Assert.Equal(Err.Payload, WireRead.String(bad.Payload, "code"));
        var created = await host.SendCommandAsync(Command(Msg.RoomCreate, """{"faction":"GREEK"}"""));
        var code = WireRead.String(created.Payload, "code")!;
        await guest.SendCommandAsync(Command(Msg.RoomJoin, "{\"code\":\"" + code + "\",\"faction\":\"norse\"}"));
        await host.CommandAsync(Msg.RoomStart, new EmptyPayload());
        var started = await WaitUntil(guest, item => item.Type == V3Msg.Started, Cancel());
        var seats = started.Payload!.Value.GetProperty("seats");
        Assert.Equal("GREEK", seats[0].GetProperty("faction").GetString());
        Assert.Equal("NORSE", seats[1].GetProperty("faction").GetString());
        Assert.Equal(1, started.Payload!.Value.GetProperty("yourSeat").GetInt32());
        await host.CommandAsync(Msg.MatchLeave, new EmptyPayload());
    }

    static Envelope Command(string type, string json) => new()
    {
        Kind = Kind.Command,
        Type = type,
        Id = Guid.NewGuid().ToString("N"),
        Payload = System.Text.Json.JsonDocument.Parse(json).RootElement.Clone()
    };

    [Fact]
    public async Task A_player_can_resume_after_a_dropped_socket()
    {
        var http = _app.CreateClient();
        var login = await GodwovenClient.GuestAsync(http, "Aria");
        await using var a = await Connect(http, login);
        await using var b = await Connect(http, "Bryn");
        await a.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await b.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        using var first = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var playing = ScriptedSeat.PlayUntilOver(b, first.Token);
        await WaitFor(a, Msg.V3State, first.Token);
        var seen = a.History.Where(item => item.Seq.HasValue).Select(item => item.Seq!.Value).DefaultIfEmpty(0).Max();
        await a.DisposeAsync();
        await using var resumed = await Connect(http, login);
        var resume = await resumed.CommandAsync(Msg.SessionResume, new ResumeCommand { AfterSeq = seen });
        Assert.Equal("result", resume.Kind);
        Assert.True(WireRead.Long(resume.Payload, "currentSeq") >= seen);
        Assert.Equal(0, resume.Payload!.Value.GetProperty("state").GetProperty("yourSeat").GetInt32());
        await WaitFor(resumed, Msg.V3State, first.Token);
        await Task.WhenAll(ScriptedSeat.PlayUntilOver(resumed, first.Token), playing);
        Assert.Contains(resumed.History, item => item.Type == Msg.GameOver);
    }

    async Task<(GodwovenClient Left, GodwovenClient Right)> Pair(string mode)
    {
        var http = _app.CreateClient();
        var left = await Connect(http, "Aria");
        var right = await Connect(http, "Bryn");
        await left.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = mode });
        var matched = await right.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = mode });
        Assert.Equal("result", matched.Kind);
        Assert.False(string.IsNullOrWhiteSpace(WireRead.String(matched.Payload, "matchId")));
        return (left, right);
    }

    async Task<GodwovenClient> Connect(HttpClient http, string name)
    {
        var login = await GodwovenClient.GuestAsync(http, name);
        return await Connect(http, login);
    }

    async Task<GodwovenClient> Connect(HttpClient http, GuestLogin login)
    {
        var socket = await _app.Server.CreateWebSocketClient().ConnectAsync(
            new Uri(_app.Server.BaseAddress, "ws?access_token=" + Uri.EscapeDataString(login.AccessToken)),
            CancellationToken.None);
        var client = new GodwovenClient();
        await client.AdoptAsync(socket);
        return client;
    }

    static async Task WaitFor(GodwovenClient client, string type, CancellationToken cancellationToken)
    {
        await WaitUntil(client, item => item.Type == type, cancellationToken);
    }

    static async Task<Envelope> WaitUntil(GodwovenClient client, Func<Envelope, bool> match, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var found = client.History.LastOrDefault(match);
            if (found != null) return found;
            await Task.Delay(20, cancellationToken);
        }
        throw new TimeoutException("Did not observe the expected event.");
    }

    static CancellationToken Cancel() => new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token;

    static void AssertEvents(GodwovenClient client)
    {
        var types = client.History.Select(item => item.Type).ToHashSet();
        Assert.Contains(V3Msg.Started, types);
        Assert.Contains(Msg.V3State, types);
        Assert.Contains(Msg.V3Resolved, types);
        Assert.Contains(Msg.GameOver, types);
        var kinds = client.History.Where(item => item.Type == Msg.V3Resolved)
            .SelectMany(item => item.ReadPayload<V3ResolvedPayload>()!.Events!).Select(e => e.Kind).ToHashSet();
        Assert.Contains("CardPlayed", kinds);
        Assert.Contains("RoundEnded", kinds);
        Assert.Contains("MatchEnded", kinds);
        var sequences = client.History.Where(item => item.Seq.HasValue).Select(item => item.Seq!.Value).ToList();
        var ordered = sequences.OrderBy(value => value).ToList();
        Assert.Equal(ordered, sequences.Distinct().OrderBy(value => value).ToList());
    }
}

public class PlayClockTests
{
    sealed class ClockedApp : GodwovenApp
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Server:TurnTimeoutSeconds", "1");
        }
    }

    [Fact]
    public async Task The_server_times_out_an_idle_player()
    {
        await using var app = new ClockedApp();
        var http = app.CreateClient();
        await using var aria = await Connect(app, http, "Aria");
        var joined = await aria.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "ai" });
        Assert.Equal("result", joined.Kind);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        Envelope? timedOut = null;
        while (timedOut == null && DateTime.UtcNow < deadline)
        {
            timedOut = aria.History.FirstOrDefault(item => item.Type == Msg.V3Resolved
                && item.ReadPayload<V3ResolvedPayload>()!.Events!.Any(e => e.Kind == "TimedOut" && e.Seat == 0));
            await Task.Delay(50);
        }
        Assert.NotNull(timedOut);
        var clock = aria.History.First(item => item.Type == V3Msg.Clock && WireRead.Long(item.Payload, "seconds") == 1);
        Assert.False(string.IsNullOrEmpty(WireRead.String(clock.Payload, "deadline")));
        await aria.CommandAsync(Msg.MatchConcede, new EmptyPayload());
    }

    sealed class GraceApp : GodwovenApp
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Server:TurnTimeoutSeconds", "1");
            builder.UseSetting("Server:FriendTurnGraceMilliseconds", "1500");
        }
    }

    [Fact]
    public async Task A_friend_match_times_out_only_after_the_silent_grace()
    {
        await using var app = new GraceApp();
        var http = app.CreateClient();
        var (host, guest) = await FriendPair(app, http);
        await using var _h = host;
        await using var _g = guest;
        var (clock, deadline) = await FirstClock(host);
        Assert.Equal(1, WireRead.Long(clock.Payload, "seconds"));
        var late = await TimeOutSeenAt(host, TimeSpan.FromSeconds(15));
        Assert.True(late - deadline >= TimeSpan.FromSeconds(1.2), $"timed out {(late - deadline).TotalMilliseconds} ms after the shown deadline");
    }

    [Fact]
    public async Task A_friend_input_inside_the_grace_counts()
    {
        await using var app = new GraceApp();
        var http = app.CreateClient();
        var (host, guest) = await FriendPair(app, http);
        await using var _h = host;
        await using var _g = guest;
        var state = (await WaitFor(host, Msg.V3State)).ReadPayload<V3StateView>()!;
        var acting = state.SeatToAct == 0 ? host : guest;
        var (_, deadline) = await FirstClock(host);
        var wait = deadline + TimeSpan.FromMilliseconds(500) - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        var pass = await acting.CommandAsync(Msg.V3Pass, new EmptyPayload());
        Assert.Equal("result", pass.Kind);
        var resolved = (await WaitFor(host, Msg.V3Resolved)).ReadPayload<V3ResolvedPayload>()!;
        Assert.DoesNotContain(resolved.Events!, e => e.Kind == "TimedOut");
        await host.CommandAsync(Msg.MatchConcede, new EmptyPayload());
    }

    [Fact]
    public async Task Queue_matches_get_no_turn_grace()
    {
        await using var app = new GraceApp();
        var http = app.CreateClient();
        await using var a = await Connect(app, http, "Aria");
        await using var b = await Connect(app, http, "Bram");
        await a.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await b.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        var (_, deadline) = await FirstClock(a);
        var late = await TimeOutSeenAt(a, TimeSpan.FromSeconds(15));
        Assert.True(late - deadline < TimeSpan.FromSeconds(1.0), $"timed out {(late - deadline).TotalMilliseconds} ms after the shown deadline");
        await a.CommandAsync(Msg.MatchConcede, new EmptyPayload());
    }

    static async Task<(GodwovenClient Host, GodwovenClient Guest)> FriendPair(GodwovenApp app, HttpClient http)
    {
        var host = await Connect(app, http, "Host");
        var guest = await Connect(app, http, "Guest");
        var created = await host.CommandAsync(Msg.RoomCreate, new EmptyPayload());
        await guest.CommandAsync(Msg.RoomJoin, new RoomJoinPayload { Code = WireRead.String(created.Payload, "code") });
        await host.CommandAsync(Msg.RoomStart, new EmptyPayload());
        return (host, guest);
    }

    static async Task<Envelope> WaitFor(GodwovenClient client, string type)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            var found = client.History.FirstOrDefault(item => item.Type == type);
            if (found != null) return found;
            await Task.Delay(20);
        }
        throw new TimeoutException("No " + type);
    }

    static async Task<(Envelope Clock, DateTimeOffset Deadline)> FirstClock(GodwovenClient client)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            var clock = client.History.FirstOrDefault(item => item.Type == V3Msg.Clock && !string.IsNullOrEmpty(WireRead.String(item.Payload, "deadline")));
            if (clock != null) return (clock, DateTimeOffset.Parse(WireRead.String(clock.Payload, "deadline")!, null, System.Globalization.DateTimeStyles.RoundtripKind));
            await Task.Delay(20);
        }
        throw new TimeoutException("No clock");
    }

    static async Task<DateTimeOffset> TimeOutSeenAt(GodwovenClient client, TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until)
        {
            if (client.History.Any(item => item.Type == Msg.V3Resolved && item.ReadPayload<V3ResolvedPayload>()!.Events!.Any(e => e.Kind == "TimedOut")))
                return DateTimeOffset.UtcNow;
            await Task.Delay(20);
        }
        throw new TimeoutException("No time-out");
    }

    static async Task<GodwovenClient> Connect(GodwovenApp app, HttpClient http, string name)
    {
        var login = await GodwovenClient.GuestAsync(http, name);
        var socket = await app.Server.CreateWebSocketClient().ConnectAsync(
            new Uri(app.Server.BaseAddress, "ws?access_token=" + Uri.EscapeDataString(login.AccessToken)),
            CancellationToken.None);
        var client = new GodwovenClient();
        await client.AdoptAsync(socket);
        return client;
    }
}
