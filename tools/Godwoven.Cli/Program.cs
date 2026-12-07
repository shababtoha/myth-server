using System.Text.Json.Nodes;
using Godwoven.Client;
using Godwoven.Protocol;

var url = "http://localhost:8080";
var mode = "casual";
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--url" && i + 1 < args.Length) url = args[++i];
    else if (args[i] == "--mode" && i + 1 < args.Length) mode = args[++i];
    else if (args[i] is "-h" or "--help")
    {
        Console.WriteLine("""
            godwoven --url http://localhost:8080 --mode casual|ranked|friend|session

            casual, ranked, and friend open two guest sockets and play until the match ends.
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

if (string.Equals(mode, "friend", StringComparison.OrdinalIgnoreCase))
{
    var created = await seatA.CommandAsync(Msg.RoomCreate, new JsonObject(), cts.Token);
    var code = JsonRead.String(created.Payload, "code") ?? throw new InvalidOperationException("Room create returned no code.");
    Console.WriteLine($"Friend room {code}.");
    var joined = await seatB.CommandAsync(Msg.RoomJoin, new JsonObject { ["code"] = code }, cts.Token);
    if (joined.Kind == "error") throw new InvalidOperationException(JsonRead.String(joined.Payload, "message"));
    var started = await seatA.CommandAsync(Msg.RoomStart, new JsonObject(), cts.Token);
    if (started.Kind == "error") throw new InvalidOperationException(JsonRead.String(started.Payload, "message"));
    Console.WriteLine($"Match {JsonRead.String(started.Payload, "matchId")} started.");
}
else
{
    await seatA.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = mode == "session" ? "casual" : mode }, cts.Token);
    var matched = await seatB.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = mode == "session" ? "casual" : mode }, cts.Token);
    if (matched.Kind == "error") throw new InvalidOperationException(JsonRead.String(matched.Payload, "message"));
    var queuedMode = string.Equals(mode, "session", StringComparison.OrdinalIgnoreCase) ? "casual" : mode;
    Console.WriteLine($"Queued {queuedMode}. Match {JsonRead.String(matched.Payload, "matchId")}.");
}

var playA = ScriptedSeat.PlayUntilOver(seatA, cts.Token);
var playB = ScriptedSeat.PlayUntilOver(seatB, cts.Token);
await Task.WhenAll(playA, playB);
var over = seatA.History.LastOrDefault(item => item.Type == Msg.GameOver);
if (over == null)
{
    Console.Error.WriteLine("The match ended without a game-over event.");
    return 1;
}
var firstId = over.MatchId;
var startedView = seatA.History.First(item => item.Type == Msg.MatchStarted);
if (JsonRead.String(startedView.Payload, "yourName") != "Aria" || JsonRead.String(startedView.Payload, "opponentName") != "Bryn")
{
    Console.Error.WriteLine("match.started did not carry yourName and opponentName.");
    return 1;
}
Console.WriteLine($"Game over. Outcome {JsonRead.String(over.Payload, "outcome")}, winner {JsonRead.String(over.Payload, "winnerSeat") ?? "none"}, reason {JsonRead.String(over.Payload, "reason")}.");

if (!string.Equals(mode, "session", StringComparison.OrdinalIgnoreCase)) return 0;

var waiting = await seatA.CommandAsync(Msg.MatchRematch, new JsonObject(), cts.Token);
if (waiting.Kind == "error") throw new InvalidOperationException(JsonRead.String(waiting.Payload, "message"));
var again = await seatB.CommandAsync(Msg.MatchRematch, new JsonObject(), cts.Token);
if (!JsonRead.Bool(again.Payload, "matched"))
{
    Console.Error.WriteLine("The rematch did not start.");
    return 1;
}
var secondId = JsonRead.String(again.Payload, "matchId");
if (string.IsNullOrEmpty(secondId) || secondId == firstId)
{
    Console.Error.WriteLine("The rematch reused the finished match id.");
    return 1;
}
Console.WriteLine($"Rematch {secondId}.");
var quit = await seatB.CommandAsync(Msg.MatchLeave, new JsonObject(), cts.Token);
if (quit.Kind == "error") throw new InvalidOperationException(JsonRead.String(quit.Payload, "message"));
var told = await WaitFor(seatA, item => item.Type == Msg.GameOver && item.MatchId == secondId, cts.Token);
if (JsonRead.String(told.Payload, "reason") != "leave")
{
    Console.Error.WriteLine("The opponent was not told that Bryn quit.");
    return 1;
}
var requeued = await seatA.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" }, cts.Token);
if (requeued.Kind == "error")
{
    Console.Error.WriteLine("queue.join failed after the match was left: " + JsonRead.String(requeued.Payload, "message"));
    return 1;
}
var repaired = await seatB.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = "casual" }, cts.Token);
if (string.IsNullOrWhiteSpace(JsonRead.String(repaired.Payload, "matchId")))
{
    Console.Error.WriteLine("The two guests did not pair again after quitting.");
    return 1;
}
Console.WriteLine($"Queued again. Match {JsonRead.String(repaired.Payload, "matchId")}.");
await seatA.CommandAsync(Msg.MatchLeave, new JsonObject(), cts.Token);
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
