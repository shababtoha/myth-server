using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Godwoven.Client;
using Godwoven.Protocol;
using Godwoven.Server;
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
        builder.UseSetting("Server:MulliganTimeoutSeconds", "0");
        builder.UseSetting("Server:DisconnectGraceSeconds", "30");
        builder.UseSetting("Server:RoundLimit", "4");
        builder.UseSetting("Server:HeartbeatIntervalSeconds", "30");
        builder.UseSetting("Server:HeartbeatTimeoutSeconds", "90");
        builder.UseSetting("Server:RateLimitPerSecond", "100");
        builder.UseSetting("Server:RateLimitBurst", "200");
        builder.UseSetting("Server:ShutdownDrainSeconds", "0");
    }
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
        var metrics = await http.GetStringAsync("/metrics");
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
        var created = await host.CommandAsync(Msg.RoomCreate, new JsonObject());
        Assert.Equal("result", created.Kind);
        var code = JsonRead.String(created.Payload, "code");
        Assert.False(string.IsNullOrWhiteSpace(code));
        var joined = await guest.CommandAsync(Msg.RoomJoin, new JsonObject { ["code"] = code });
        Assert.Equal("result", joined.Kind);
        var started = await host.CommandAsync(Msg.RoomStart, new JsonObject());
        Assert.Equal("result", started.Kind);
        Assert.False(string.IsNullOrWhiteSpace(JsonRead.String(started.Payload, "matchId")));
        await Task.WhenAll(ScriptedSeat.PlayUntilOver(host, Cancel()), ScriptedSeat.PlayUntilOver(guest, Cancel()));
        AssertEvents(host);
    }

    [Fact]
    public async Task Guests_rematch_then_one_quits_and_both_can_queue()
    {
        var http = _app.CreateClient();
        await using var aria = await Connect(http, "Aria");
        await using var bryn = await Connect(http, "Bryn");
        await aria.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" });
        var matched = await bryn.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" });
        var firstId = JsonRead.String(matched.Payload, "matchId");
        var started = await WaitUntil(aria, item => item.Type == Msg.MatchStarted, Cancel());
        Assert.Equal("Aria", JsonRead.String(started.Payload, "yourName"));
        Assert.Equal("Bryn", JsonRead.String(started.Payload, "opponentName"));
        Assert.Equal("Aria", JsonRead.String(started.Payload!["seats"]!["a"], "name"));

        var conceded = await aria.CommandAsync(Msg.MatchConcede, new JsonObject());
        Assert.Equal("result", conceded.Kind);
        var over = await WaitUntil(bryn, item => item.Type == Msg.GameOver && item.MatchId == firstId, Cancel());
        Assert.Equal("concede", JsonRead.String(over.Payload, "reason"));
        Assert.Equal("b", JsonRead.String(over.Payload, "winnerSeat"));
        Assert.Equal("Bryn", JsonRead.String(over.Payload, "winnerName"));

        var waiting = await aria.CommandAsync(Msg.MatchRematch, new JsonObject());
        Assert.True(JsonRead.Bool(waiting.Payload, "waiting"));
        var requested = await WaitUntil(bryn, item => item.Type == Msg.RematchRequested, Cancel());
        Assert.Equal("Aria", JsonRead.String(requested.Payload, "displayName"));
        var again = await bryn.CommandAsync(Msg.MatchRematch, new JsonObject());
        Assert.True(JsonRead.Bool(again.Payload, "matched"));
        var secondId = JsonRead.String(again.Payload, "matchId");
        Assert.NotEqual(firstId, secondId);
        await WaitUntil(aria, item => item.Type == Msg.MatchStarted && item.MatchId == secondId, Cancel());

        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchLeave, new JsonObject())).Kind);
        var left = await WaitUntil(bryn, item => item.Type == Msg.GameOver && item.MatchId == secondId, Cancel());
        Assert.Equal("leave", JsonRead.String(left.Payload, "reason"));
        Assert.Equal("b", JsonRead.String(left.Payload, "winnerSeat"));

        var requeued = await aria.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" });
        Assert.Equal("result", requeued.Kind);
        Assert.True(JsonRead.Bool(requeued.Payload, "queued"));
        var repaired = await bryn.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" });
        Assert.Equal("result", repaired.Kind);
        Assert.False(string.IsNullOrWhiteSpace(JsonRead.String(repaired.Payload, "matchId")));
        Assert.NotEqual(secondId, JsonRead.String(repaired.Payload, "matchId"));
    }

    [Fact]
    public async Task Leaving_a_rematch_tells_the_opponent()
    {
        var http = _app.CreateClient();
        await using var aria = await Connect(http, "Aria");
        await using var bryn = await Connect(http, "Bryn");
        await aria.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" });
        await bryn.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" });
        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchForfeit, new JsonObject())).Kind);
        await WaitUntil(bryn, item => item.Type == Msg.GameOver, Cancel());
        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchRematch, new JsonObject())).Kind);
        Assert.Equal("result", (await bryn.CommandAsync(Msg.MatchLeave, new JsonObject())).Kind);
        var declined = await WaitUntil(aria, item => item.Type == Msg.RematchDeclined, Cancel());
        Assert.Equal("left", JsonRead.String(declined.Payload, "reason"));
        Assert.Equal("Bryn", JsonRead.String(declined.Payload, "name"));
    }

    [Fact]
    public async Task A_play_during_mulligan_is_rejected()
    {
        var (a, b) = await Pair("casual");
        await using var _a = a;
        await using var _b = b;
        var rejected = await a.CommandAsync(Msg.MatchPlay, new JsonObject
        {
            ["cardId"] = "RM01",
            ["lane"] = "offense",
            ["index"] = 0
        });
        Assert.Equal("error", rejected.Kind);
        Assert.Equal(Err.Phase, JsonRead.String(rejected.Payload, "code"));
    }

    [Fact]
    public async Task A_player_can_resume_after_a_dropped_socket()
    {
        var http = _app.CreateClient();
        var login = await GodwovenClient.GuestAsync(http, "Aria");
        await using var a = await Connect(http, login);
        await using var b = await Connect(http, "Bryn");
        await a.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" });
        await b.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" });
        using var first = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var playing = ScriptedSeat.PlayUntilOver(b, first.Token);
        await WaitFor(a, Msg.MatchStarted, first.Token);
        var seen = a.History.Where(item => item.Seq.HasValue).Select(item => item.Seq!.Value).DefaultIfEmpty(0).Max();
        await a.DisposeAsync();
        await using var resumed = await Connect(http, login);
        var resume = await resumed.CommandAsync(Msg.SessionResume, new JsonObject { ["afterSeq"] = seen });
        Assert.Equal("result", resume.Kind);
        Assert.True(JsonRead.Long(resume.Payload, "currentSeq") >= seen);
        Assert.NotNull(resume.Payload?["snapshot"]);
        await Task.WhenAll(ScriptedSeat.PlayUntilOver(resumed, first.Token), playing);
        Assert.Contains(resumed.History, item => item.Type == Msg.GameOver);
    }

    async Task<(GodwovenClient Left, GodwovenClient Right)> Pair(string mode)
    {
        var http = _app.CreateClient();
        var left = await Connect(http, "Aria");
        var right = await Connect(http, "Bryn");
        await left.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = mode });
        var matched = await right.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = mode });
        Assert.Equal("result", matched.Kind);
        Assert.False(string.IsNullOrWhiteSpace(JsonRead.String(matched.Payload, "matchId")));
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
        Assert.Contains(Msg.CardPlayed, types);
        Assert.Contains(Msg.CombatResolved, types);
        Assert.Contains(Msg.AbilityTriggered, types);
        Assert.Contains(Msg.GameOver, types);
        var sequences = client.History.Where(item => item.Seq.HasValue).Select(item => item.Seq!.Value).ToList();
        var ordered = sequences.OrderBy(value => value).ToList();
        Assert.Equal(ordered, sequences.Distinct().OrderBy(value => value).ToList());
    }
}
