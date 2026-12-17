using Godwoven.Client;
using Yggdrasil.Protocol;

var url = "http://localhost:8080";
var mode = "casual";
string? faction = null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--url" && i + 1 < args.Length) url = args[++i];
    else if (args[i] == "--mode" && i + 1 < args.Length) mode = args[++i];
    else if (args[i] == "--faction" && i + 1 < args.Length) faction = args[++i];
    else if (args[i] is "-h" or "--help")
    {
        Console.WriteLine("""
            godwoven --url http://localhost:8080 --mode casual|ranked|friend|session|ai [--faction GREEK|NORSE|ROMAN]

            casual, ranked, and friend open two guest sockets and play until the match ends.
            ai opens one guest socket and plays the server's random AI.
            session uses the names Aria and Bryn, plays one match, rematches once, then Bryn quits
            and both queue again.
            """);
        return 0;
    }
}

var httpBase = url.TrimEnd('/');
var wsBase = httpBase.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
    .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase);

using var http = new HttpClient { BaseAddress = new Uri(httpBase + "/") };
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var left = await GodwovenClient.GuestAsync(http, "Aria", cts.Token);
var right = await GodwovenClient.GuestAsync(http, "Bryn", cts.Token);
if (left.DisplayName != "Aria" || right.DisplayName != "Bryn")
{
    Console.Error.WriteLine("Guest login did not return the display names.");
    return 1;
}
await using var seatA = new GodwovenClient();
await using var seatB = new GodwovenClient();
await seatA.ConnectAsync(new Uri(wsBase + "/ws?access_token=" + Uri.EscapeDataString(left.AccessToken)), cts.Token);
await seatB.ConnectAsync(new Uri(wsBase + "/ws?access_token=" + Uri.EscapeDataString(right.AccessToken)), cts.Token);
Console.WriteLine($"Connected {left.DisplayName} and {right.DisplayName} to {httpBase}.");

var vsAi = string.Equals(mode, "ai", StringComparison.OrdinalIgnoreCase);
if (vsAi)
{
    var queued = await seatA.SendCommandAsync(Commands.WithFaction(Msg.QueueJoin, faction, "ai"), cts.Token);
    if (queued.Kind == "error") throw new InvalidOperationException(queued.ReadPayload<ErrorPayload>()?.Message);
    Console.WriteLine($"Playing the random AI. Match {queued.ReadPayload<QueueResult>()?.MatchId}.");
}
else if (string.Equals(mode, "friend", StringComparison.OrdinalIgnoreCase))
{
    var created = await seatA.SendCommandAsync(Commands.WithFaction(Msg.RoomCreate, faction), cts.Token);
    var code = created.ReadPayload<RoomState>()?.Code ?? throw new InvalidOperationException("Room create returned no code.");
    Console.WriteLine($"Friend room {code}.");
    var joined = await seatB.CommandAsync(Msg.RoomJoin, new RoomJoinPayload { Code = code }, cts.Token);
    if (joined.Kind == "error") throw new InvalidOperationException(joined.ReadPayload<ErrorPayload>()?.Message);
    var started = await seatA.CommandAsync(Msg.RoomStart, new EmptyPayload(), cts.Token);
    if (started.Kind == "error") throw new InvalidOperationException(started.ReadPayload<ErrorPayload>()?.Message);
    Console.WriteLine($"Match {started.ReadPayload<RoomStartResult>()?.MatchId} started.");
}
else
{
    var queuedMode = string.Equals(mode, "session", StringComparison.OrdinalIgnoreCase) ? "casual" : mode;
    await seatA.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = queuedMode }, cts.Token);
    var matched = await seatB.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = queuedMode }, cts.Token);
    if (matched.Kind == "error") throw new InvalidOperationException(matched.ReadPayload<ErrorPayload>()?.Message);
    Console.WriteLine($"Queued {queuedMode}. Match {matched.ReadPayload<QueueResult>()?.MatchId}.");
}

var playA = ScriptedSeat.PlayUntilOver(seatA, cts.Token);
var playB = vsAi ? Task.CompletedTask : ScriptedSeat.PlayUntilOver(seatB, cts.Token);
await Task.WhenAll(playA, playB);
var over = seatA.History.LastOrDefault(item => item.Type == Msg.GameOver);
if (over == null)
{
    Console.Error.WriteLine("The match ended without a game-over event.");
    return 1;
}
var firstId = over.MatchId;
var startedView = seatA.History.First(item => item.Type == "match.v3.started");
var seatNames = startedView.Payload?.GetProperty("seats").EnumerateArray().Select(seat => seat.GetProperty("name").GetString()).ToArray() ?? Array.Empty<string?>();
var expectedOpponent = vsAi ? "Random AI" : "Bryn";
if (!seatNames.Contains("Aria") || !seatNames.Contains(expectedOpponent))
{
    Console.Error.WriteLine("match.v3.started did not name both seats.");
    return 1;
}
var finished = over.ReadPayload<GameOverPayload>();
Console.WriteLine($"Game over. Outcome {finished?.Outcome}, winner {finished?.WinnerSeat ?? "none"}, reason {finished?.Reason}.");

if (!string.Equals(mode, "session", StringComparison.OrdinalIgnoreCase)) return 0;

var waiting = await seatA.CommandAsync(Msg.MatchRematch, new EmptyPayload(), cts.Token);
if (waiting.Kind == "error") throw new InvalidOperationException(waiting.ReadPayload<ErrorPayload>()?.Message);
var again = await seatB.CommandAsync(Msg.MatchRematch, new EmptyPayload(), cts.Token);
var rematch = again.ReadPayload<RematchAcceptResult>();
if (rematch?.Matched != true)
{
    Console.Error.WriteLine("The rematch did not start.");
    return 1;
}
var secondId = rematch.MatchId;
if (string.IsNullOrEmpty(secondId) || secondId == firstId)
{
    Console.Error.WriteLine("The rematch reused the finished match id.");
    return 1;
}
Console.WriteLine($"Rematch {secondId}.");
var quit = await seatB.CommandAsync(Msg.MatchLeave, new EmptyPayload(), cts.Token);
if (quit.Kind == "error") throw new InvalidOperationException(quit.ReadPayload<ErrorPayload>()?.Message);
var told = await WaitFor(seatA, item => item.Type == Msg.GameOver && item.MatchId == secondId, cts.Token);
if (told.ReadPayload<GameOverPayload>()?.Reason != "leave")
{
    Console.Error.WriteLine("The opponent was not told that Bryn quit.");
    return 1;
}
var requeued = await seatA.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" }, cts.Token);
if (requeued.Kind == "error")
{
    Console.Error.WriteLine("queue.join failed after the match was left: " + requeued.ReadPayload<ErrorPayload>()?.Message);
    return 1;
}
var repaired = await seatB.CommandAsync(Msg.QueueJoin, new QueueJoinPayload { Mode = "casual" }, cts.Token);
var repairedId = repaired.ReadPayload<QueueResult>()?.MatchId;
if (string.IsNullOrWhiteSpace(repairedId))
{
    Console.Error.WriteLine("The two guests did not pair again after quitting.");
    return 1;
}
Console.WriteLine($"Queued again. Match {repairedId}.");
await seatA.CommandAsync(Msg.MatchLeave, new EmptyPayload(), cts.Token);
return 0;

static async Task<Envelope> WaitFor(GodwovenClient client, Func<Envelope, bool> match, CancellationToken cancellationToken)
{
    while (!cancellationToken.IsCancellationRequested)
    {
        var found = client.History.LastOrDefault(match);
        if (found != null) return found;
        await Task.Delay(50, cancellationToken);
    }
    throw new TimeoutException("Did not observe the expected event.");
}

static class Commands
{
    public static Envelope WithFaction(string type, string? faction, string? mode = null)
    {
        var body = new Dictionary<string, string>();
        if (faction != null) body["faction"] = faction;
        if (mode != null) body["mode"] = mode;
        return new Envelope
        {
            Kind = Kind.Command,
            Type = type,
            Id = Guid.NewGuid().ToString("N"),
            Payload = System.Text.Json.JsonSerializer.SerializeToElement(body)
        };
    }
}
