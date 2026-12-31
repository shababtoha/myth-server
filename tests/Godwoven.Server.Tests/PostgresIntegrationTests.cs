using Godwoven.Server.Matches;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Godwoven.Client;
using Godwoven.Persistence;
using Yggdrasil.Protocol;
using Codec = Yggdrasil.Protocol.Protocol;
using Godwoven.Server;
using Godwoven.Server.Auth;
using Godwoven.Server.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;

namespace Godwoven.Server.Tests;

public sealed class PostgresFixture : IAsyncLifetime
{
    readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:17-alpine")
        .Build();

    public string ConnectionString => _container.GetConnectionString().Replace("Host=localhost", "Host=127.0.0.1", StringComparison.Ordinal);

    public Task InitializeAsync() => _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();
}

/// <summary>
/// One throwaway Postgres 17 for the class. Each test hosts the real server against it.
/// </summary>
public sealed class PostgresIntegrationTests : IClassFixture<PostgresFixture>
{
    readonly PostgresFixture _postgres;

    public PostgresIntegrationTests(PostgresFixture postgres) => _postgres = postgres;

    [Fact]
    public async Task Migrations_reject_a_duplicate_event_sequence()
    {
        var options = new DbContextOptionsBuilder<GodwovenDb>().UseNpgsql(_postgres.ConnectionString).Options;
        await using var db = new GodwovenDb(options);
        await db.Database.MigrateAsync();
        var now = DateTimeOffset.UtcNow;
        db.Players.Add(new PlayerRow { Id = "dup-a", DisplayName = "A", Rating = 1000, CreatedAt = now, UpdatedAt = now });
        db.Players.Add(new PlayerRow { Id = "dup-b", DisplayName = "B", Rating = 1000, CreatedAt = now, UpdatedAt = now });
        db.Matches.Add(new MatchRow
        {
            Id = "dup-match",
            Mode = "casual",
            PlayerAId = "dup-a",
            PlayerBId = "dup-b",
            PlayerAName = "A",
            PlayerBName = "B",
            Catalog = "battle-catalog",
            FactionA = "GREEK",
            FactionB = "NORSE",
            Outcome = "ongoing",
            StartedAt = now
        });
        db.MatchEvents.Add(new MatchEventRow { MatchId = "dup-match", Seq = 1, Type = "match.started", PayloadJson = "{}", RecordedAt = now });
        await db.SaveChangesAsync();
        db.MatchEvents.Add(new MatchEventRow { MatchId = "dup-match", Seq = 1, Type = "match.note", PayloadJson = "{}", RecordedAt = now });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Google_links_survive_a_restart()
    {
        string playerId;
        await using (var first = PlayHost().WithWebHostBuilder(builder => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(builder.UseSetting("Server:PublicBaseUrl", GoogleSignInTests.PublicBase), GoogleSignInTests.UseFakeGoogle)))
        {
            var http = GoogleSignInTests.Http(first);
            var guest = await GoogleSignInTests.Guest(http, "Linker");
            playerId = guest.GetProperty("playerId").GetString()!;
            var linked = await GoogleSignInTests.SignIn(http, "pg-linker", guest.GetProperty("deviceToken").GetString());
            Assert.Equal("linked", linked.GetProperty("result").GetString());
        }
        await using (var second = PlayHost().WithWebHostBuilder(builder => Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(builder.UseSetting("Server:PublicBaseUrl", GoogleSignInTests.PublicBase), GoogleSignInTests.UseFakeGoogle)))
        {
            var http = GoogleSignInTests.Http(second);
            var again = await GoogleSignInTests.SignIn(http, "pg-linker");
            Assert.Equal("signed_in", again.GetProperty("result").GetString());
            Assert.Equal(playerId, again.GetProperty("playerId").GetString());
            Assert.Equal("Linker", again.GetProperty("displayName").GetString());

            var other = await GoogleSignInTests.Guest(http, "Taker");
            var started = await GoogleSignInTests.Start(http);
            var returned = await GoogleSignInTests.Browser(http, started, "pg-linker");
            var (status, _) = await GoogleSignInTests.Finish(http, started, returned.Ticket, other.GetProperty("deviceToken").GetString());
            Assert.Equal(System.Net.HttpStatusCode.Conflict, status);
        }
    }

    [Fact]
    public async Task Saved_decks_survive_a_restart()
    {
        var (patrons, cards) = DeckTests.LegalDeck(Yggdrasil.Rules.Mythic.MythicCatalog.Roman);
        GuestLogin login;
        string deckId;
        await using (var first = PlayHost())
        {
            login = await GodwovenClient.GuestAsync(first.CreateClient(), "Deck Keeper");
            var seat = await Connect(first, login);
            await using var _ = seat.Client;
            var saved = await seat.Client.SendCommandAsync(PatronPickTests.Command(Godwoven.Server.Decks.DeckMsg.Save,
                JsonSerializer.Serialize(new { name = "Legion", offense = patrons[0], defense = patrons[1], cards })));
            Assert.Equal("result", saved.Kind);
            deckId = saved.Payload!.Value.GetProperty("deck").GetProperty("id").GetString()!;
        }
        await using (var second = PlayHost())
        {
            var seat = await Connect(second, login);
            await using var _ = seat.Client;
            var list = await seat.Client.SendCommandAsync(PatronPickTests.Command(Godwoven.Server.Decks.DeckMsg.List, "{}"));
            var deck = Assert.Single(list.Payload!.Value.GetProperty("decks").EnumerateArray());
            Assert.Equal(deckId, deck.GetProperty("id").GetString());
            Assert.Equal("Legion", deck.GetProperty("name").GetString());
            Assert.Equal(cards, deck.GetProperty("cards").EnumerateArray().Select(x => x.GetString()));
            Assert.True(deck.GetProperty("valid").GetBoolean());
            var renamed = await seat.Client.SendCommandAsync(PatronPickTests.Command(Godwoven.Server.Decks.DeckMsg.Rename,
                JsonSerializer.Serialize(new { id = deckId, name = "Legio X" })));
            Assert.Equal("result", renamed.Kind);
            var deleted = await seat.Client.SendCommandAsync(PatronPickTests.Command(Godwoven.Server.Decks.DeckMsg.Delete,
                JsonSerializer.Serialize(new { id = deckId })));
            Assert.Equal("result", deleted.Kind);
            Assert.Empty(await second.Services.GetRequiredService<IDeckRepository>().ListAsync(login.PlayerId));
        }
    }

    [Fact]
    public async Task Guest_token_is_persisted_and_a_bad_token_is_rejected()
    {
        await using var host = PlayHost();
        var http = host.CreateClient();
        using var rejectedName = new StringContent("""{"displayName":"Aria of Rome!!!"}""", Encoding.UTF8, "application/json");
        var rejected = await http.PostAsync("/v1/auth/guest", rejectedName);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        var login = await GodwovenClient.GuestAsync(http, "  Aria of Rome  ");
        Assert.Equal("Aria of Rome", login.DisplayName);
        var tokens = host.Services.GetRequiredService<ITokenService>();
        var identity = tokens.Validate(login.AccessToken);
        Assert.Equal(login.PlayerId, identity!.PlayerId);
        Assert.Null(tokens.Validate(login.AccessToken + "x"));

        var players = host.Services.GetRequiredService<IPlayerRepository>();
        var stored = await players.FindAsync(login.PlayerId);
        Assert.NotNull(stored);
        Assert.Equal("Aria of Rome", stored!.DisplayName);
        Assert.Equal(1000, stored.Rating);

        var denied = await ReadUntil(host, "not-a-token", item => item.Kind == "error" || item.Type == Msg.SessionBye, TimeSpan.FromSeconds(5));
        Assert.Contains(denied, item => WireRead.String(item.Payload, "code") == Err.Unauthorized);
    }

    [Fact]
    public async Task Heartbeat_closes_a_silent_socket_and_keeps_one_that_pongs()
    {
        await using var host = Host(new Dictionary<string, string?>
        {
            ["Server:HeartbeatIntervalSeconds"] = "1",
            ["Server:HeartbeatTimeoutSeconds"] = "3"
        });
        var http = host.CreateClient();
        var login = await GodwovenClient.GuestAsync(http, "Pulse");
        var silent = await ReadUntil(host, login.AccessToken, item => item.Type == Msg.SessionBye, TimeSpan.FromSeconds(8));
        Assert.Contains(silent, item => item.Type == Msg.SessionPing);
        Assert.Contains(silent, item => item.Type == Msg.SessionBye && WireRead.String(item.Payload, "reason") == "heartbeat");

        await using var alive = await Connect(host, await GodwovenClient.GuestAsync(http, "Pulse2"));
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(alive.Client.History, item => item.Type == Msg.SessionBye);
        var pong = await alive.Client.CommandAsync(Msg.SessionPing, new PingPayload { Nonce = "n" });
        Assert.Equal("result", pong.Kind);
    }

    [Fact]
    public async Task Casual_queue_cancel_illegal_commands_resume_and_archive()
    {
        await using var host = PlayHost();
        var http = host.CreateClient();
        await using var left = await Connect(host, await GodwovenClient.GuestAsync(http, "Left"));
        await using var right = await Connect(host, await GodwovenClient.GuestAsync(http, "Right"));
        var queued = await left.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.Equal("result", queued.Kind);
        Assert.True(WireRead.Bool(queued.Payload, "queued"));

        var matched = await right.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.Equal("result", matched.Kind);
        var matchId = WireRead.String(matched.Payload, "matchId");
        Assert.False(string.IsNullOrWhiteSpace(matchId));
        await using var extra = await Connect(host, await GodwovenClient.GuestAsync(http, "Extra"));
        var joined = await extra.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.True(WireRead.Bool(joined.Payload, "queued"));
        var leftQueue = await extra.Client.CommandAsync(Msg.QueueLeave, new EmptyPayload());
        Assert.Equal("result", leftQueue.Kind);
        Assert.True(WireRead.Bool(leftQueue.Payload, "left"));
        await WaitFor(left.Client, V3Msg.Started, TimeSpan.FromSeconds(10));
        var startedView = left.Client.History.Last(item => item.Type == V3Msg.Started);
        var startedSeats = startedView.Payload!.Value.GetProperty("seats");
        Assert.Equal("Left", startedSeats[0].GetProperty("name").GetString());
        Assert.Equal("Right", startedSeats[1].GetProperty("name").GetString());

        var unknown = await left.Client.CommandAsync("match.nope", new EmptyPayload());
        Assert.Equal(Err.UnknownType, WireRead.String(unknown.Payload, "code"));

        await WaitFor(left.Client, Msg.V3State, TimeSpan.FromSeconds(10));
        var leftState = left.Client.History.Last(item => item.Type == Msg.V3State).ReadPayload<V3StateView>()!;
        var waiting = leftState.SeatToAct == 0 ? right : left;
        var late = await waiting.Client.CommandAsync(Msg.V3Pass, new EmptyPayload());
        Assert.Equal(Err.NotYourTurn, WireRead.String(late.Payload, "code"));
        var actor = leftState.SeatToAct == 0 ? left : right;
        var illegal = await actor.Client.CommandAsync(Msg.V3Play, new V3PlayPayload { CardInstanceId = 9999, Lane = 0, Stance = "Offense" });
        Assert.Equal(Err.Illegal, WireRead.String(illegal.Payload, "code"));

        await left.DisposeAsync();
        await using var resumed = await Connect(host, left.Login);
        var resume = await resumed.Client.CommandAsync(Msg.SessionResume, new ResumeCommand { AfterSeq = 0 });
        Assert.Equal("result", resume.Kind);
        Assert.Equal(matchId, WireRead.String(resume.Payload, "matchId"));
        Assert.Equal(0, resume.Payload!.Value.GetProperty("state").GetProperty("yourSeat").GetInt32());
        var replay = resume.Payload!.Value.GetProperty("events").EnumerateArray()
            .Select(item => item.Deserialize(ProtocolJsonContext.Default.Envelope)!).ToList();
        Assert.NotEmpty(replay);
        Assert.Contains(replay, item => item.Type == V3Msg.Started);
        long previous = 0;
        foreach (var item in replay)
        {
            var seq = item.Seq ?? 0;
            Assert.True(seq > previous);
            previous = seq;
        }

        using var play = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await Task.WhenAll(
            ScriptedSeat.PlayUntilOver(resumed.Client, play.Token, TimeSpan.FromSeconds(15)),
            ScriptedSeat.PlayUntilOver(right.Client, play.Token, TimeSpan.FromSeconds(15)));
        Assert.Contains(resumed.Client.History, item => item.Type == Msg.GameOver);

        var archived = await WaitUntilArchived(host, matchId!);
        Assert.Equal("casual", archived.Mode);
        Assert.Equal(MatchActor.CatalogId, archived.Catalog);
        Assert.NotEqual("", archived.FactionA);
        Assert.NotNull(archived.EndedAt);
        var events = await host.Services.GetRequiredService<IMatchJournal>().ReadAsync(matchId!, 0, CancellationToken.None);
        Assert.Contains(events, item => item.Type == Msg.V3Resolved && item.PayloadJson.Contains("CardPlayed", StringComparison.Ordinal));
        Assert.Contains(events, item => item.Type == Msg.GameOver);
        Assert.Equal(events.Select(item => item.Seq).OrderBy(seq => seq).ToList(), events.Select(item => item.Seq).Distinct().OrderBy(seq => seq).ToList());
        var started = events.First(item => item.Type == V3Msg.Started);
        Assert.Contains("\"deck\"", started.PayloadJson, StringComparison.Ordinal);
        Assert.DoesNotContain("yourHand", started.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Ranked_queue_can_be_cancelled_and_a_loss_changes_the_rating()
    {
        await using var host = PlayHost();
        var http = host.CreateClient();
        await using var lone = await Connect(host, await GodwovenClient.GuestAsync(http, "Lone"));
        await lone.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "ranked" });
        var cancelled = await lone.Client.CommandAsync(Msg.QueueLeave, new EmptyPayload());
        Assert.True(WireRead.Bool(cancelled.Payload, "left"));

        await using var winner = await Connect(host, await GodwovenClient.GuestAsync(http, "Winner"));
        await using var loser = await Connect(host, await GodwovenClient.GuestAsync(http, "Loser"));
        await winner.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "ranked" });
        var matched = await loser.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "ranked" });
        var matchId = WireRead.String(matched.Payload, "matchId");
        Assert.False(string.IsNullOrWhiteSpace(matchId));
        await WaitFor(winner.Client, V3Msg.Started, TimeSpan.FromSeconds(10));
        var forfeited = await loser.Client.CommandAsync(Msg.MatchForfeit, new EmptyPayload());
        Assert.Equal("result", forfeited.Kind);
        await WaitFor(winner.Client, Msg.GameOver, TimeSpan.FromSeconds(10));

        var players = host.Services.GetRequiredService<IPlayerRepository>();
        PlayerRecord? winnerRow = null;
        PlayerRecord? loserRow = null;
        for (var i = 0; i < 40; i++)
        {
            await host.Services.GetRequiredService<IMatchJournal>().FlushAsync(CancellationToken.None);
            winnerRow = await players.FindAsync(winner.Login.PlayerId);
            loserRow = await players.FindAsync(loser.Login.PlayerId);
            if (winnerRow != null && loserRow != null && winnerRow.Rating != 1000) break;
            await Task.Delay(50);
        }
        Assert.NotNull(winnerRow);
        Assert.NotNull(loserRow);
        Assert.True(winnerRow!.Rating > 1000);
        Assert.True(loserRow!.Rating < 1000);
        Assert.Equal(2000, winnerRow.Rating + loserRow.Rating);
        var archived = await WaitUntilArchived(host, matchId!);
        Assert.Equal("ranked", archived.Mode);
        Assert.Equal("a", archived.WinnerSeat);
        Assert.Equal(winnerRow.Rating, archived.RatingAAfter);
        Assert.Equal(loserRow.Rating, archived.RatingBAfter);
    }

    [Fact]
    public async Task Friend_room_rejects_a_bad_code_and_plays_to_game_over()
    {
        await using var host = PlayHost();
        var http = host.CreateClient();
        await using var hostSeat = await Connect(host, await GodwovenClient.GuestAsync(http, "Host"));
        await using var guest = await Connect(host, await GodwovenClient.GuestAsync(http, "Guest"));
        var missing = await guest.Client.CommandAsync(Msg.RoomJoin, new RoomJoinPayload { Code = "ZZZZZZ" });
        Assert.Equal(Err.RoomNotFound, WireRead.String(missing.Payload, "code"));
        var created = await hostSeat.Client.CommandAsync(Msg.RoomCreate, new EmptyPayload());
        Assert.Equal("result", created.Kind);
        var code = WireRead.String(created.Payload, "code");
        Assert.False(string.IsNullOrWhiteSpace(code));
        var tooSoon = await hostSeat.Client.CommandAsync(Msg.RoomStart, new EmptyPayload());
        Assert.Equal(Err.RoomFull, WireRead.String(tooSoon.Payload, "code"));
        var joined = await guest.Client.CommandAsync(Msg.RoomJoin, new RoomJoinPayload { Code = code });
        Assert.Equal("result", joined.Kind);
        var notHost = await guest.Client.CommandAsync(Msg.RoomStart, new EmptyPayload());
        Assert.Equal(Err.NotHost, WireRead.String(notHost.Payload, "code"));
        var started = await hostSeat.Client.CommandAsync(Msg.RoomStart, new EmptyPayload());
        Assert.Equal("result", started.Kind);
        var matchId = WireRead.String(started.Payload, "matchId");
        using var play = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await Task.WhenAll(
            ScriptedSeat.PlayUntilOver(hostSeat.Client, play.Token, TimeSpan.FromSeconds(15)),
            ScriptedSeat.PlayUntilOver(guest.Client, play.Token, TimeSpan.FromSeconds(15)));
        Assert.Contains(hostSeat.Client.History, item => item.Type == Msg.GameOver);
        Assert.Contains(guest.Client.History, item => item.Type == Msg.V3Resolved);
        var archived = await WaitUntilArchived(host, matchId!);
        Assert.Equal("private", archived.Mode);
        Assert.NotNull(archived.EndedAt);
    }

    [Fact]
    public async Task Rate_limit_and_oversized_frames_are_rejected()
    {
        await using var limited = Host(new Dictionary<string, string?>
        {
            ["Server:RateLimitPerSecond"] = "1",
            ["Server:RateLimitBurst"] = "2"
        });
        var http = limited.CreateClient();
        await using var seat = await Connect(limited, await GodwovenClient.GuestAsync(http, "Burst"));
        Assert.Equal("result", (await seat.Client.CommandAsync(Msg.QueueLeave, new EmptyPayload())).Kind);
        Assert.Equal("result", (await seat.Client.CommandAsync(Msg.QueueLeave, new EmptyPayload())).Kind);
        var blocked = await seat.Client.CommandAsync(Msg.QueueLeave, new EmptyPayload());
        Assert.Equal(Err.RateLimited, WireRead.String(blocked.Payload, "code"));

        await using var sized = Host(new Dictionary<string, string?> { ["Server:MaxMessageBytes"] = "200" });
        var login = await GodwovenClient.GuestAsync(sized.CreateClient(), "Wide");
        var frames = await ReadUntil(sized, login.AccessToken, item => item.Type == Msg.SessionBye, TimeSpan.FromSeconds(5), new string('x', 400));
        Assert.Contains(frames, item => WireRead.String(item.Payload, "code") == Err.BadMessage);
        Assert.Contains(frames, item => item.Type == Msg.SessionBye);
    }

    [Fact]
    public async Task Turn_timeout_ends_the_match()
    {
        await using var host = Host(new Dictionary<string, string?>
        {
            ["Server:TurnTimeoutSeconds"] = "1"
        });
        var http = host.CreateClient();
        await using var left = await Connect(host, await GodwovenClient.GuestAsync(http, "SlowA"));
        await using var right = await Connect(host, await GodwovenClient.GuestAsync(http, "SlowB"));
        await left.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        var matched = await right.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        var matchId = WireRead.String(matched.Payload, "matchId");
        // Nobody plays: each seat is timed out, every round is a tie, and the match ends after round 9.
        await WaitFor(left.Client, Msg.GameOver, TimeSpan.FromSeconds(90));
        var archived = await WaitUntilArchived(host, matchId!);
        Assert.NotNull(archived.EndedAt);
        Assert.NotEqual("ongoing", archived.Outcome);
    }

    [Fact(Timeout = 30000)]
    public async Task Shutdown_mid_match_drains_and_closes_the_socket()
    {
        await using var host = Host(new Dictionary<string, string?> { ["Server:ShutdownDrainSeconds"] = "1" });
        var http = host.CreateClient();
        await using var left = await Connect(host, await GodwovenClient.GuestAsync(http, "StopA"));
        await using var right = await Connect(host, await GodwovenClient.GuestAsync(http, "StopB"));
        await left.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await right.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await WaitFor(left.Client, V3Msg.Started, TimeSpan.FromSeconds(10));
        var ready = Task.Run(async () =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var response = await http.GetAsync("/ready");
                    if ((int)response.StatusCode == 503) return true;
                }
                catch (Exception) { return false; }
                await Task.Delay(15);
            }
            return false;
        });
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        var sawDraining = await ready;
        var sawBye = left.Client.History.Any(item => item.Type == Msg.SessionBye)
                     || right.Client.History.Any(item => item.Type == Msg.SessionBye);
        Assert.True(sawDraining || sawBye);
    }

    [Fact(Timeout = 180000)]
    public async Task Twenty_matches_run_at_once_and_all_are_archived()
    {
        await using var host = PlayHost();
        var http = host.CreateClient();
        var seats = new List<Seat>();
        var matchIds = new List<string>();
        for (var i = 0; i < 40; i++)
        {
            var seat = await Connect(host, await GodwovenClient.GuestAsync(http, "Seat" + i.ToString("00")));
            seats.Add(seat);
            var joined = await seat.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
            var matchId = WireRead.String(joined.Payload, "matchId");
            if (!string.IsNullOrWhiteSpace(matchId)) matchIds.Add(matchId!);
        }
        Assert.Equal(20, matchIds.Count);
        using var play = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await Task.WhenAll(seats.Select(seat => ScriptedSeat.PlayUntilOver(seat.Client, play.Token, TimeSpan.FromSeconds(20))));
        foreach (var seat in seats)
            Assert.Contains(seat.Client.History, item => item.Type == Msg.GameOver);
        foreach (var matchId in matchIds)
        {
            var archived = await WaitUntilArchived(host, matchId);
            Assert.NotNull(archived.EndedAt);
        }
        foreach (var seat in seats)
            await seat.DisposeAsync();
    }

    [Fact]
    public async Task An_unanswered_rematch_times_out()
    {
        await using var host = Host(new Dictionary<string, string?> { ["Server:RematchWindowSeconds"] = "1" });
        var http = host.CreateClient();
        await using var aria = await Connect(host, await GodwovenClient.GuestAsync(http, "Aria"));
        await using var bryn = await Connect(host, await GodwovenClient.GuestAsync(http, "Bryn"));
        await aria.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await bryn.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        await WaitFor(aria.Client, V3Msg.Started, TimeSpan.FromSeconds(10));
        Assert.Equal("result", (await aria.Client.CommandAsync(Msg.MatchForfeit, new EmptyPayload())).Kind);
        await WaitFor(bryn.Client, Msg.RematchTimeout, TimeSpan.FromSeconds(5));
        var timedOut = bryn.Client.History.Last(item => item.Type == Msg.RematchTimeout);
        Assert.Equal("timeout", WireRead.String(timedOut.Payload, "reason"));
        var late = await aria.Client.CommandAsync(Msg.MatchRematch, new EmptyPayload());
        Assert.Equal(Err.Phase, WireRead.String(late.Payload, "code"));
    }

    [Fact]
    public async Task Rematch_and_a_quit_free_both_seats_for_another_queue()
    {
        await using var host = Host(new Dictionary<string, string?> { ["Server:RematchWindowSeconds"] = "2" });
        var http = host.CreateClient();
        await using var aria = await Connect(host, await GodwovenClient.GuestAsync(http, "Aria"));
        await using var bryn = await Connect(host, await GodwovenClient.GuestAsync(http, "Bryn"));
        await aria.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        var matched = await bryn.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        var firstId = WireRead.String(matched.Payload, "matchId");
        await WaitFor(aria.Client, V3Msg.Started, TimeSpan.FromSeconds(10));
        Assert.Equal("result", (await aria.Client.CommandAsync(Msg.MatchConcede, new EmptyPayload())).Kind);
        await WaitFor(bryn.Client, Msg.GameOver, TimeSpan.FromSeconds(10));

        Assert.True(WireRead.Bool((await aria.Client.CommandAsync(Msg.MatchRematch, new EmptyPayload())).Payload, "waiting"));
        var again = await bryn.Client.CommandAsync(Msg.MatchRematch, new EmptyPayload());
        var secondId = WireRead.String(again.Payload, "matchId");
        Assert.NotEqual(firstId, secondId);
        // The rematch opens a new patron pick first; leave once its match has started.
        for (var i = 0; i < 100 && !bryn.Client.History.Any(item => item.Type == V3Msg.Started && item.MatchId == secondId); i++)
            await Task.Delay(50);
        Assert.Equal("result", (await bryn.Client.CommandAsync(Msg.MatchLeave, new EmptyPayload())).Kind);
        Envelope? left = null;
        for (var i = 0; i < 50 && left == null; i++)
        {
            left = aria.Client.History.LastOrDefault(item => item.Type == Msg.GameOver && item.MatchId == secondId);
            if (left == null) await Task.Delay(100);
        }
        Assert.NotNull(left);
        Assert.Equal("leave", WireRead.String(left!.Payload, "reason"));
        Assert.Equal("a", WireRead.String(left.Payload, "winnerSeat"));

        var queued = await aria.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.Equal("result", queued.Kind);
        Assert.True(WireRead.Bool(queued.Payload, "queued"));
        var repaired = await bryn.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" });
        Assert.False(string.IsNullOrWhiteSpace(WireRead.String(repaired.Payload, "matchId")));
    }

    [Fact]
    public async Task A_match_against_the_ai_is_archived_with_the_ai_seat()
    {
        await using var host = PlayHost();
        var http = host.CreateClient();
        await using var solo = await Connect(host, await GodwovenClient.GuestAsync(http, "Solo"));
        var joined = await solo.Client.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "ai" });
        var matchId = WireRead.String(joined.Payload, "matchId");
        Assert.False(string.IsNullOrWhiteSpace(matchId));
        using var play = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await ScriptedSeat.PlayUntilOver(solo.Client, play.Token, TimeSpan.FromSeconds(15));
        var archived = await WaitUntilArchived(host, matchId!);
        Assert.Equal("ai", archived.Mode);
        Assert.Equal("ai", archived.Mode);
        Assert.NotNull(archived.EndedAt);
    }

    PostgresHost PlayHost() => Host(null);

    PostgresHost Host(Dictionary<string, string?>? overrides) => new(_postgres.ConnectionString, overrides);

    static async Task<Seat> Connect(PostgresHost host, GuestLogin login)
    {
        var socket = await host.Server.CreateWebSocketClient().ConnectAsync(
            new Uri(host.Server.BaseAddress, "ws?access_token=" + Uri.EscapeDataString(login.AccessToken)),
            CancellationToken.None);
        var client = new GodwovenClient();
        await client.AdoptAsync(socket);
        return new Seat(client, login);
    }

    static async Task<List<Envelope>> ReadUntil(PostgresHost host, string token, Func<Envelope, bool> done, TimeSpan timeout, string? extraFrame = null)
    {
        var socket = await host.Server.CreateWebSocketClient().ConnectAsync(
            new Uri(host.Server.BaseAddress, "ws?access_token=" + Uri.EscapeDataString(token)),
            CancellationToken.None);
        var found = new List<Envelope>();
        using var limit = new CancellationTokenSource(timeout);
        try
        {
            if (extraFrame != null)
            {
                var bytes = Encoding.UTF8.GetBytes(extraFrame);
                await socket.SendAsync(bytes, WebSocketMessageType.Text, true, limit.Token);
            }
            var buffer = new byte[4096];
            while (!limit.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), limit.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return found;
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                var envelope = Codec.Deserialize(text);
                if (envelope == null) continue;
                found.Add(envelope);
                if (done(envelope)) return found;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { socket.Abort(); } catch (WebSocketException) { }
            socket.Dispose();
        }
        return found;
    }

    static async Task WaitFor(GodwovenClient client, string type, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (client.History.Any(item => item.Type == type)) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Did not observe " + type + ".");
    }

    static async Task<ArchivedMatch> WaitUntilArchived(PostgresHost host, string matchId)
    {
        var journal = host.Services.GetRequiredService<IMatchJournal>();
        for (var i = 0; i < 50; i++)
        {
            await journal.FlushAsync(CancellationToken.None);
            var match = await journal.FindAsync(matchId, CancellationToken.None);
            if (match?.EndedAt != null) return match;
            await Task.Delay(50);
        }
        throw new TimeoutException("Match " + matchId + " was not archived.");
    }

    public sealed record Seat(GodwovenClient Client, GuestLogin Login) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }
}

public sealed class PostgresHost : WebApplicationFactory<Program>
{
    readonly string _connectionString;
    readonly Dictionary<string, string?>? _overrides;

    public PostgresHost(string connectionString, Dictionary<string, string?>? overrides)
    {
        _connectionString = connectionString;
        _overrides = overrides;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Set(builder, "Database:Disable", "false");
        Set(builder, "ConnectionStrings:Godwoven", _connectionString);
        Set(builder, "Auth:SigningKey", AuthOptions.DevSigningKey);
        Set(builder, "Server:TurnTimeoutSeconds", "0");
        Set(builder, "Server:AiThinkMilliseconds", "0");
        Set(builder, "Server:DisconnectGraceSeconds", "30");
        Set(builder, "Server:RematchWindowSeconds", "60");
        Set(builder, "Server:HeartbeatIntervalSeconds", "30");
        Set(builder, "Server:HeartbeatTimeoutSeconds", "90");
        Set(builder, "Server:RateLimitPerSecond", "100");
        Set(builder, "Server:RateLimitBurst", "200");
        Set(builder, "Server:ShutdownDrainSeconds", "0");
        Set(builder, "Server:MaxMessageBytes", "16384");
        Set(builder, "Server:GuestAuthPerMinute", "0");
    }

    void Set(IWebHostBuilder builder, string key, string? value)
    {
        if (_overrides != null && _overrides.TryGetValue(key, out var custom)) value = custom;
        builder.UseSetting(key, value);
    }
}
