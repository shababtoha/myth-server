using System.Net.WebSockets;
using Godwoven.Client;
using Yggdrasil.Protocol;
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
        var started = await WaitUntil(aria, item => item.Type == Msg.MatchStarted, Cancel());
        Assert.Equal("Aria", WireRead.String(started.Payload, "yourName"));
        Assert.Equal("Bryn", WireRead.String(started.Payload, "opponentName"));
        Assert.Equal("Aria", started.ReadPayload<MatchStartedPayload>()?.Seats?["a"].Name);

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
        await WaitUntil(aria, item => item.Type == Msg.MatchStarted && item.MatchId == secondId, Cancel());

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
        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchForfeit, new EmptyPayload())).Kind);
        await WaitUntil(bryn, item => item.Type == Msg.GameOver, Cancel());
        Assert.Equal("result", (await aria.CommandAsync(Msg.MatchRematch, new EmptyPayload())).Kind);
        Assert.Equal("result", (await bryn.CommandAsync(Msg.MatchLeave, new EmptyPayload())).Kind);
        var declined = await WaitUntil(aria, item => item.Type == Msg.RematchDeclined, Cancel());
        Assert.Equal("left", WireRead.String(declined.Payload, "reason"));
        Assert.Equal("Bryn", WireRead.String(declined.Payload, "name"));
    }

    [Fact]
    public async Task A_play_during_mulligan_is_rejected()
    {
        var (a, b) = await Pair("casual");
        await using var _a = a;
        await using var _b = b;
        var rejected = await a.CommandAsync(Msg.MatchPlay, new PlayPayload { CardId = "RM01", Lane = "offense", Index = 0 });
        Assert.Equal("error", rejected.Kind);
        Assert.Equal(Err.Phase, WireRead.String(rejected.Payload, "code"));
    }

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
        await WaitFor(a, Msg.MatchStarted, first.Token);
        var seen = a.History.Where(item => item.Seq.HasValue).Select(item => item.Seq!.Value).DefaultIfEmpty(0).Max();
        await a.DisposeAsync();
        await using var resumed = await Connect(http, login);
        var resume = await resumed.CommandAsync(Msg.SessionResume, new ResumeCommand { AfterSeq = seen });
        Assert.Equal("result", resume.Kind);
        var resumedBody = resume.ReadPayload<ResumeResult>();
        Assert.True((resumedBody?.CurrentSeq ?? 0) >= seen);
        Assert.NotNull(resumedBody?.Snapshot);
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
        Assert.Contains(Msg.CardPlayed, types);
        Assert.Contains(Msg.CombatResolved, types);
        Assert.Contains(Msg.AbilityTriggered, types);
        Assert.Contains(Msg.GameOver, types);
        var sequences = client.History.Where(item => item.Seq.HasValue).Select(item => item.Seq!.Value).ToList();
        var ordered = sequences.OrderBy(value => value).ToList();
        Assert.Equal(ordered, sequences.Distinct().OrderBy(value => value).ToList());
    }
}
