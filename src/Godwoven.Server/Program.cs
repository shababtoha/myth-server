using Godwoven.Persistence;
using Yggdrasil.Catalog;
using Yggdrasil.Protocol;
using Codec = Yggdrasil.Protocol.Protocol;
using Godwoven.Server;
using Godwoven.Server.Auth;
using Godwoven.Server.Matches;
using Godwoven.Server.Matchmaking;
using Godwoven.Server.Observability;
using Godwoven.Server.Rooms;
using Godwoven.Server.Stores;
using Godwoven.Server.Transport;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection("Auth"));
builder.Services.Configure<ServerOptions>(builder.Configuration.GetSection("Server"));
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<ITokenService, HmacTokenService>();
var databaseDisabled = builder.Configuration.GetValue("Database:Disable", false);
var connectionString = databaseDisabled ? null : builder.Configuration.GetConnectionString("Godwoven");
if (string.IsNullOrWhiteSpace(connectionString)) connectionString = null;
if (connectionString == null)
{
    builder.Services.AddSingleton<IPlayerRepository, InMemoryPlayerRepository>();
    builder.Services.AddSingleton<IMatchJournal, DiscardingMatchJournal>();
}
else
{
    builder.Services.AddDbContextFactory<GodwovenDb>(options => options.UseNpgsql(connectionString));
    builder.Services.AddSingleton<IPlayerRepository, PostgresPlayerRepository>();
    builder.Services.AddSingleton<PostgresMatchJournal>();
    builder.Services.AddSingleton<IMatchJournal>(services => services.GetRequiredService<PostgresMatchJournal>());
    builder.Services.AddHostedService<MatchJournalHost>();
}
builder.Services.AddSingleton<IMatchmaker, Matchmaker>();
builder.Services.AddSingleton<IRoomBook, RoomBook>();
builder.Services.AddSingleton<ServerMetrics>();
builder.Services.AddSingleton<LiveSessions>();
builder.Services.AddSingleton<IGameCoordinator, GameCoordinator>();
builder.Services.AddSingleton<GameGateway>();
builder.Services.AddHostedService<MatchmakingPump>();
builder.Services.AddHostedService<ShutdownDrain>();
var trustProxy = builder.Configuration.GetValue("Server:TrustProxy", false);
if (trustProxy)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        options.KnownNetworks.Clear();
        options.KnownProxies.Clear();
    });
}
var allowedOrigins = (builder.Configuration["Cors:AllowedOrigins"] ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    policy.AllowAnyHeader().AllowAnyMethod();
    if (allowedOrigins.Length == 0) policy.AllowAnyOrigin();
    else policy.WithOrigins(allowedOrigins);
}));

var app = builder.Build();
var auth = app.Services.GetRequiredService<IOptions<AuthOptions>>().Value;
var signingKey = auth.SigningKey ?? "";
var production = app.Environment.IsProduction();
if (production && (string.IsNullOrWhiteSpace(signingKey) || signingKey == AuthOptions.DevSigningKey || System.Text.Encoding.UTF8.GetByteCount(signingKey) < 32))
{
    app.Logger.LogCritical("Production requires Auth__SigningKey of at least 32 bytes, and it must not be the development key.");
    Environment.ExitCode = 1;
    await app.DisposeAsync();
    return;
}
if (connectionString != null)
{
    await DatabaseStartup.MigrateAsync(
        app.Services.GetRequiredService<IDbContextFactory<GodwovenDb>>(),
        app.Logger,
        CancellationToken.None);
    app.Logger.LogInformation("PostgreSQL is the store for players, ratings, and match history.");
}
else
    app.Logger.LogWarning("ConnectionStrings:Godwoven is empty. Players, ratings, and match history stay in memory and reset when this process stops.");
if (args.Contains("--migrate"))
{
    if (connectionString == null)
    {
        app.Logger.LogError("Cannot migrate without ConnectionStrings:Godwoven.");
        Environment.ExitCode = 1;
    }
    else
        app.Logger.LogInformation("Database migrations applied.");
    await app.DisposeAsync();
    return;
}
if (trustProxy) app.UseForwardedHeaders();
if (signingKey == AuthOptions.DevSigningKey)
    app.Logger.LogWarning("Auth:SigningKey is the development key. Set Auth__SigningKey before this process is reachable beyond your machine.");
var battle = BattleLibrary.Current;
app.Logger.LogInformation("Battle catalog {Catalog}: {Factions} factions, {Cards} cards, {Omitted} omitted.",
    BattleLibrary.Id, battle.Factions.Count, battle.Factions.Sum(faction => faction.Deck.Count), battle.Omitted.Count);
foreach (var omitted in battle.Omitted)
    app.Logger.LogInformation("Battle catalog omitted {CardId} {Name}: {Reason}", omitted.CardId, omitted.Name, omitted.Reason);

app.UseCors();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });

app.MapGet("/", (IOptions<ServerOptions> serverOptions) =>
{
    var publicBase = (serverOptions.Value.PublicBaseUrl ?? "").Trim().TrimEnd('/');
    string? socketUrl = null;
    if (!string.IsNullOrEmpty(publicBase))
    {
        var socketBase = publicBase;
        if (socketBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            socketBase = "wss://" + socketBase["https://".Length..];
        else if (socketBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            socketBase = "ws://" + socketBase["http://".Length..];
        socketUrl = socketBase + "/ws";
    }
    return Results.Json(new ServiceInfo
    {
        Service = "godwoven",
        Protocol = Codec.Version,
        Websocket = "/ws",
        PublicBaseUrl = string.IsNullOrEmpty(publicBase) ? null : publicBase,
        WebsocketUrl = socketUrl
    }, ProtocolJsonContext.Default.ServiceInfo);
});
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/ready", (ServerMetrics metrics) => metrics.Draining
    ? Results.Json(new { status = "draining" }, statusCode: StatusCodes.Status503ServiceUnavailable)
    : Results.Ok(new { status = "ready" }));
app.MapGet("/metrics", (ServerMetrics metrics) => Results.Text(metrics.Prometheus(), "text/plain; version=0.0.4"));
app.MapPost("/v1/auth/guest", async (GuestBody body, ITokenService tokens, IPlayerRepository players, IClock clock, IOptions<AuthOptions> options, CancellationToken cancellationToken) =>
{
    if (!DisplayNames.TryNormalize(body.DisplayName, out var name, out var nameError))
        return Results.Json(new ErrorPayload { Code = Err.DisplayName, Message = nameError }, ProtocolJsonContext.Default.ErrorPayload, statusCode: StatusCodes.Status400BadRequest);
    var id = Guid.NewGuid().ToString("N");
    await players.GetOrCreateAsync(new TokenIdentity(id, name), cancellationToken);
    var token = tokens.Issue(id, name);
    var hours = Math.Clamp(options.Value.TokenLifetimeHours, 1, 24 * 30);
    return Results.Json(new GuestAuthResponse
    {
        AccessToken = token,
        PlayerId = id,
        DisplayName = name,
        ExpiresAt = clock.UtcNow.AddHours(hours).ToString("O")
    }, ProtocolJsonContext.Default.GuestAuthResponse);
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
    readonly IMatchJournal _journal;
    readonly IOptions<ServerOptions> _options;
    readonly IHostApplicationLifetime _lifetime;
    readonly ILogger<ShutdownDrain> _logger;

    public ShutdownDrain(ServerMetrics metrics, LiveSessions sessions, IMatchJournal journal, IOptions<ServerOptions> options, IHostApplicationLifetime lifetime, ILogger<ShutdownDrain> logger)
    {
        _metrics = metrics;
        _sessions = sessions;
        _journal = journal;
        _options = options;
        _lifetime = lifetime;
        _logger = logger;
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
        try { await _journal.FlushAsync(cancellationToken); }
        catch (Exception ex) { _logger.LogError(ex, "Match history was not fully flushed during shutdown."); }
    }
}

public static class DatabaseStartup
{
    public static async Task MigrateAsync(IDbContextFactory<GodwovenDb> factory, ILogger logger, CancellationToken cancellationToken)
    {
        const int attempts = 15;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                await db.Database.MigrateAsync(cancellationToken);
                return;
            }
            catch (Exception ex) when (attempt < attempts)
            {
                logger.LogWarning(ex, "PostgreSQL is not ready (attempt {Attempt} of {Attempts}).", attempt, attempts);
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
        }
    }
}

sealed class MatchJournalHost : IHostedService
{
    readonly PostgresMatchJournal _journal;

    public MatchJournalHost(PostgresMatchJournal journal) => _journal = journal;

    public Task StartAsync(CancellationToken cancellationToken) => _journal.StartAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => _journal.StopAsync(cancellationToken);
}
