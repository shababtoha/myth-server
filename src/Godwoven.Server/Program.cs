using Godwoven.Protocol;
using Codec = Godwoven.Protocol.Protocol;
using Godwoven.Server;
using Godwoven.Server.Auth;
using Godwoven.Server.Matches;
using Godwoven.Server.Matchmaking;
using Godwoven.Server.Observability;
using Godwoven.Server.Rooms;
using Godwoven.Server.Rules;
using Godwoven.Server.Stores;
using Godwoven.Server.Transport;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection("Auth"));
builder.Services.Configure<ServerOptions>(builder.Configuration.GetSection("Server"));
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<ITokenService, HmacTokenService>();
builder.Services.AddSingleton<IPlayerRepository, InMemoryPlayerRepository>();
builder.Services.AddSingleton<IMatchmaker, Matchmaker>();
builder.Services.AddSingleton<IRoomBook, RoomBook>();
builder.Services.AddSingleton<ServerMetrics>();
builder.Services.AddSingleton<LiveSessions>();
builder.Services.AddSingleton<IGameCoordinator, GameCoordinator>();
builder.Services.AddSingleton<GameGateway>();
builder.Services.AddHostedService<MatchmakingPump>();
builder.Services.AddHostedService<ShutdownDrain>();
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.AllowAnyHeader().AllowAnyMethod().AllowAnyOrigin()));

var app = builder.Build();
var auth = app.Services.GetRequiredService<IOptions<AuthOptions>>().Value;
if (auth.SigningKey == AuthOptions.DevSigningKey)
    app.Logger.LogWarning("Auth:SigningKey is the development key. Set Auth__SigningKey before this process is reachable beyond your machine.");
var battle = BattleLibrary.Current;
app.Logger.LogInformation("Battle catalog {Catalog}: {Factions} factions, {Cards} cards, {Omitted} omitted.",
    BattleLibrary.Id, battle.Factions.Count, battle.Factions.Sum(faction => faction.Deck.Count), battle.Omitted.Count);
foreach (var omitted in battle.Omitted)
    app.Logger.LogInformation("Battle catalog omitted {CardId} {Name}: {Reason}", omitted.CardId, omitted.Name, omitted.Reason);

app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapGet("/", () => Results.Ok(new
{
    service = "godwoven",
    protocol = Codec.Version,
    websocket = "/ws"
}));
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/ready", (ServerMetrics metrics) => metrics.Draining
    ? Results.Json(new { status = "draining" }, statusCode: StatusCodes.Status503ServiceUnavailable)
    : Results.Ok(new { status = "ready" }));
app.MapGet("/metrics", (ServerMetrics metrics) => Results.Text(metrics.Prometheus(), "text/plain; version=0.0.4"));
app.MapPost("/v1/auth/guest", (GuestBody body, ITokenService tokens, IPlayerRepository players, IClock clock, IOptions<AuthOptions> options) =>
{
    var name = DisplayNames.Clean(body.DisplayName);
    var id = Guid.NewGuid().ToString("N");
    players.GetOrCreate(new TokenIdentity(id, name));
    var token = tokens.Issue(id, name);
    var hours = Math.Clamp(options.Value.TokenLifetimeHours, 1, 24 * 30);
    return Results.Ok(new
    {
        accessToken = token,
        playerId = id,
        displayName = name,
        expiresAt = clock.UtcNow.AddHours(hours)
    });
});
app.Map("/ws", (HttpContext context, GameGateway gateway) => gateway.HandleAsync(context));

app.Run();

public partial class Program { }

public sealed record GuestBody(string? DisplayName);

public sealed class MatchmakingPump : BackgroundService
{
    readonly IGameCoordinator _coordinator;

    public MatchmakingPump(IGameCoordinator coordinator) => _coordinator = coordinator;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken); }
            catch (OperationCanceledException) { return; }
            await _coordinator.SweepAsync();
        }
    }
}

public sealed class ShutdownDrain : IHostedService
{
    readonly ServerMetrics _metrics;
    readonly LiveSessions _sessions;
    readonly IOptions<ServerOptions> _options;
    readonly IHostApplicationLifetime _lifetime;

    public ShutdownDrain(ServerMetrics metrics, LiveSessions sessions, IOptions<ServerOptions> options, IHostApplicationLifetime lifetime)
    {
        _metrics = metrics;
        _sessions = sessions;
        _options = options;
        _lifetime = lifetime;
        _lifetime.ApplicationStopping.Register(() => _metrics.Draining = true);
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _metrics.Draining = true;
        _sessions.CloseAll();
        var delay = TimeSpan.FromSeconds(Math.Max(0, _options.Value.ShutdownDrainSeconds));
        try { await Task.Delay(delay, cancellationToken); }
        catch (OperationCanceledException) { }
    }
}
