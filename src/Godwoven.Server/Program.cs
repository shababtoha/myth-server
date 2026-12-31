using Godwoven.Persistence;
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
    builder.Services.AddSingleton<IDeckRepository, InMemoryDeckRepository>();
    builder.Services.AddSingleton<ILoginRepository, InMemoryLoginRepository>();
    builder.Services.AddSingleton<IMatchJournal, DiscardingMatchJournal>();
}
else
{
    builder.Services.AddDbContextFactory<GodwovenDb>(options => options.UseNpgsql(connectionString));
    builder.Services.AddSingleton<IPlayerRepository, PostgresPlayerRepository>();
    builder.Services.AddSingleton<IDeckRepository, PostgresDeckRepository>();
    builder.Services.AddSingleton<ILoginRepository, PostgresLoginRepository>();
    builder.Services.AddSingleton<PostgresMatchJournal>();
    builder.Services.AddSingleton<IMatchJournal>(services => services.GetRequiredService<PostgresMatchJournal>());
    builder.Services.AddHostedService<MatchJournalHost>();
}
// No card collection yet: every card is owned. Swap this for the real collection when there is one.
builder.Services.AddSingleton<ICardCollection, EveryCardOwned>();
builder.Services.AddSingleton<Godwoven.Server.Decks.DeckService>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<IGoogleOAuth, GoogleOAuth>();
builder.Services.AddSingleton<GoogleLoginBook>();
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
var anyOrigin = allowedOrigins.Contains("*") || (allowedOrigins.Length == 0 && builder.Environment.IsDevelopment());
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    // Native Android and Windows builds send no Origin header, so CORS only matters for browser clients.
    policy.WithMethods("GET", "POST").WithHeaders("Content-Type", "Authorization");
    if (anyOrigin) policy.AllowAnyOrigin();
    else if (allowedOrigins.Length > 0) policy.WithOrigins(allowedOrigins);
}));
builder.Services.AddGuestAuthRateLimit();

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
    app.Logger.LogInformation("PostgreSQL is the store for players, ratings, saved decks, and match history.");
}
else
    app.Logger.LogWarning("ConnectionStrings:Godwoven is empty. Players, ratings, saved decks, and match history stay in memory and reset when this process stops.");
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
if (auth.Google.Enabled)
{
    app.Logger.LogInformation("Google sign-in is on. Its redirect URI is {Callback}.",
        string.IsNullOrWhiteSpace(app.Services.GetRequiredService<IOptions<ServerOptions>>().Value.PublicBaseUrl)
            ? "<this server's origin>" + GoogleAuth.CallbackPath
            : app.Services.GetRequiredService<IOptions<ServerOptions>>().Value.PublicBaseUrl.Trim().TrimEnd('/') + GoogleAuth.CallbackPath);
    if (connectionString == null)
        app.Logger.LogWarning("Google sign-in without a database: linked Google accounts are lost when the process restarts.");
}
else
    app.Logger.LogInformation("Google sign-in is off. Set Auth__Google__ClientId and Auth__Google__ClientSecret to turn it on.");
app.Logger.LogInformation("Match engine {Catalog}: {Cards} cards across {Factions}.",
    MatchActor.CatalogId, Yggdrasil.Rules.Mythic.MythicCatalog.All.Count, string.Join(", ", Yggdrasil.Rules.Mythic.MythicDecks.Factions));

app.UseCors();
app.UseRateLimiter();
var socketOptions = new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) };
if (!anyOrigin)
    foreach (var origin in allowedOrigins) socketOptions.AllowedOrigins.Add(origin);
app.UseWebSockets(socketOptions);

app.MapGet("/", (IOptions<ServerOptions> serverOptions, IGoogleOAuth google) =>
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
    return Results.Json(new ServerInfo
    {
        Service = "godwoven",
        Protocol = Codec.Version,
        Websocket = "/ws",
        PublicBaseUrl = string.IsNullOrEmpty(publicBase) ? null : publicBase,
        WebsocketUrl = socketUrl,
        Google = google.Enabled
    }, GoogleAuthJsonContext.Default.ServerInfo);
});
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/ready", (ServerMetrics metrics) => metrics.Draining
    ? Results.Json(new { status = "draining" }, statusCode: StatusCodes.Status503ServiceUnavailable)
    : Results.Ok(new { status = "ready" }));
app.MapGet("/metrics", (HttpContext context, ServerMetrics metrics, IOptions<ServerOptions> serverOptions) =>
    MetricsAccess.Check(context, serverOptions.Value.MetricsToken) ?? Results.Text(metrics.Prometheus(), "text/plain; version=0.0.4"));
app.MapPost("/v1/auth/guest", GuestAuth.LoginAsync).RequireRateLimiting(GuestAuth.RateLimitPolicy);
app.MapGoogleAuth();
app.Map("/ws", (HttpContext context, GameGateway gateway) => gateway.HandleAsync(context));

app.Run();

public partial class Program { }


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
    readonly IGameCoordinator _coordinator;
    readonly IOptions<ServerOptions> _options;
    readonly IHostApplicationLifetime _lifetime;
    readonly ILogger<ShutdownDrain> _logger;

    public ShutdownDrain(ServerMetrics metrics, LiveSessions sessions, IMatchJournal journal, IGameCoordinator coordinator, IOptions<ServerOptions> options, IHostApplicationLifetime lifetime, ILogger<ShutdownDrain> logger)
    {
        _coordinator = coordinator;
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
        // Live matches end here with no winner. A new process never resumes or replays them, so a
        // deploy with new rules cannot carry an old match over.
        try
        {
            await _coordinator.ShutdownAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
        }
        catch (Exception ex) { _logger.LogError(ex, "Live matches were not all ended during shutdown."); }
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
