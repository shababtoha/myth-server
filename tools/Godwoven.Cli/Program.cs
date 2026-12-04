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
            godwoven --url http://localhost:8080 --mode casual|ranked|friend

            Opens two guest sockets against a local server, queues them (or sits them in a
            friend room), and plays the battle catalog until the match ends.
            """);
        return 0;
    }
}

var httpBase = url.TrimEnd('/');
var wsBase = httpBase.Replace("https://", "wss://", StringComparison.OrdinalIgnoreCase)
    .Replace("http://", "ws://", StringComparison.OrdinalIgnoreCase);

using var http = new HttpClient { BaseAddress = new Uri(httpBase + "/") };
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var left = await GodwovenClient.GuestAsync(http, "Aria", cts.Token);
var right = await GodwovenClient.GuestAsync(http, "Bryn", cts.Token);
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
    await seatA.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = mode }, cts.Token);
    var matched = await seatB.CommandAsync(Msg.QueueJoin, new JsonObject { ["mode"] = mode }, cts.Token);
    if (matched.Kind == "error") throw new InvalidOperationException(JsonRead.String(matched.Payload, "message"));
    Console.WriteLine($"Queued {mode}. Match {JsonRead.String(matched.Payload, "matchId")}.");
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
Console.WriteLine($"Game over. Outcome {JsonRead.String(over.Payload, "outcome")}, winner {JsonRead.String(over.Payload, "winnerSeat") ?? "none"}, reason {JsonRead.String(over.Payload, "reason")}.");
return 0;
