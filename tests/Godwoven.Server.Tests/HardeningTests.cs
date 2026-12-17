using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Godwoven.Server.Auth;
using Godwoven.Server.Stores;
using Godwoven.Server.Transport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Yggdrasil.Protocol;

namespace Godwoven.Server.Tests;

public class HardeningTests : IClassFixture<GodwovenApp>
{
    readonly GodwovenApp _app;

    public HardeningTests(GodwovenApp app) => _app = app;

    static async Task<(HttpStatusCode Status, JsonElement Body)> Login(HttpClient http, object body)
    {
        using var response = await http.PostAsJsonAsync("/v1/auth/guest", body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (response.StatusCode, json);
    }

    static string Text(JsonElement body, string name) => body.GetProperty(name).GetString() ?? "";

    [Fact]
    public async Task Returning_guest_keeps_player_id_and_rating()
    {
        var http = _app.CreateClient();
        var (status, first) = await Login(http, new { displayName = "Aria" });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(first.GetProperty("returning").GetBoolean());
        var playerId = Text(first, "playerId");
        var device = Text(first, "deviceToken");
        Assert.False(string.IsNullOrWhiteSpace(device));
        Assert.False(string.IsNullOrWhiteSpace(Text(first, "deviceTokenExpiresAt")));

        var players = _app.Services.GetRequiredService<IPlayerRepository>();
        await players.UpdateRatingAsync(playerId, 1137);

        var (againStatus, again) = await Login(http, new { deviceToken = device });
        Assert.Equal(HttpStatusCode.OK, againStatus);
        Assert.True(again.GetProperty("returning").GetBoolean());
        Assert.Equal(playerId, Text(again, "playerId"));
        Assert.Equal("Aria", Text(again, "displayName"));
        Assert.NotEqual(device, Text(again, "deviceToken"));
        Assert.Equal(1137, (await players.FindAsync(playerId))!.Rating);

        var tokens = _app.Services.GetRequiredService<ITokenService>();
        Assert.Equal(playerId, tokens.Validate(Text(again, "accessToken"))!.PlayerId);

        var (_, renamed) = await Login(http, new { displayName = "Aria Reborn", deviceToken = Text(again, "deviceToken") });
        Assert.Equal(playerId, Text(renamed, "playerId"));
        Assert.Equal("Aria Reborn", Text(renamed, "displayName"));
        Assert.Equal("Aria Reborn", (await players.FindAsync(playerId))!.DisplayName);
    }

    [Fact]
    public async Task Bad_device_token_is_rejected_and_creates_nothing()
    {
        var http = _app.CreateClient();
        var (status, body) = await Login(http, new { displayName = "Bryn", deviceToken = "not-a-device-token" });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal(GuestAuth.DeviceTokenInvalid, Text(body, "code"));

        var (_, first) = await Login(http, new { displayName = "Bryn" });
        var (accessStatus, accessBody) = await Login(http, new { deviceToken = Text(first, "accessToken") });
        Assert.Equal(HttpStatusCode.Unauthorized, accessStatus);
        Assert.Equal(GuestAuth.DeviceTokenInvalid, Text(accessBody, "code"));
    }

    [Fact]
    public async Task First_login_still_needs_a_valid_name()
    {
        var http = _app.CreateClient();
        var (status, body) = await Login(http, new { });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(Err.DisplayName, Text(body, "code"));
    }

    [Fact]
    public void Device_and_access_tokens_cannot_stand_in_for_each_other()
    {
        var tokens = new HmacTokenService(Options.Create(new AuthOptions { SigningKey = AuthOptions.DevSigningKey }), new SystemClock());
        var access = tokens.Issue("p1", "Aria");
        var device = tokens.IssueDevice("p1");
        Assert.Equal("p1", tokens.ValidateDevice(device.Token));
        Assert.Null(tokens.ValidateDevice(access));
        Assert.Null(tokens.Validate(device.Token));
        Assert.Null(tokens.ValidateDevice(device.Token + "x"));
        Assert.True(device.ExpiresAt > DateTimeOffset.UtcNow.AddDays(300));
    }

    [Fact]
    public async Task Metrics_need_the_configured_token()
    {
        var http = _app.CreateClient();
        using var anonymous = await http.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var wrong = new HttpRequestMessage(HttpMethod.Get, "/metrics");
        wrong.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "nope");
        using var wrongResponse = await http.SendAsync(wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongResponse.StatusCode);
    }

    [Fact]
    public void Outbound_queue_drops_a_socket_that_falls_behind()
    {
        var overflows = 0;
        var queue = new OutboundQueue(3, () => overflows++);
        var ping = Envelope.Event(Msg.SessionPing, new PingPayload { Nonce = "n" });
        Assert.True(queue.Writer.TryWrite(ping));
        Assert.True(queue.Writer.TryWrite(ping));
        Assert.True(queue.Writer.TryWrite(ping));
        Assert.False(queue.Writer.TryWrite(ping));
        Assert.False(queue.Writer.TryWrite(ping));
        Assert.Equal(1, overflows);
        Assert.True(queue.Overflowed);
    }

    [Fact]
    public async Task Outbound_queue_frees_slots_as_the_socket_reads()
    {
        var queue = new OutboundQueue(2, () => throw new InvalidOperationException("should not overflow"));
        var ping = Envelope.Event(Msg.SessionPing, new PingPayload { Nonce = "n" });
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = queue.ReadAllAsync(cancel.Token).GetAsyncEnumerator(cancel.Token);
        for (var i = 0; i < 10; i++)
        {
            Assert.True(queue.Writer.TryWrite(ping));
            Assert.True(queue.Writer.TryWrite(ping));
            Assert.True(await reader.MoveNextAsync());
            Assert.True(await reader.MoveNextAsync());
        }
        Assert.Equal(0, queue.Waiting);
    }
}

public class GuestRateLimitTests
{
    sealed class LimitedApp : GodwovenApp
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Server:GuestAuthPerMinute", "2");
            builder.UseSetting("Server:MetricsToken", "");
        }
    }

    [Fact]
    public async Task Guest_login_is_rate_limited_per_address()
    {
        await using var app = new LimitedApp();
        var http = app.CreateClient();
        for (var i = 0; i < 2; i++)
        {
            using var ok = await http.PostAsJsonAsync("/v1/auth/guest", new { displayName = "Caro" });
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }
        using var limited = await http.PostAsJsonAsync("/v1/auth/guest", new { displayName = "Caro" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        var body = await limited.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Err.RateLimited, body.GetProperty("code").GetString());
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task Metrics_without_a_token_refuse_non_loopback_callers()
    {
        await using var app = new LimitedApp();
        var http = app.CreateClient();
        using var response = await http.GetAsync("/metrics");
        // The in-process test host has no remote address, so it is not loopback.
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}

public class CorsDefaultTests
{
    sealed class ProductionApp : WebApplicationFactory<Program>
    {
        readonly string _origins;

        public ProductionApp(string origins) => _origins = origins;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Database:Disable", "true");
            builder.UseSetting("Auth:SigningKey", "production-test-key-that-is-at-least-32-bytes");
            builder.UseSetting("Cors:AllowedOrigins", _origins);
            builder.UseSetting("Server:ShutdownDrainSeconds", "0");
        }
    }

    static async Task<HttpResponseMessage> Preflight(HttpClient http, string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/v1/auth/guest");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "POST");
        request.Headers.Add("Access-Control-Request-Headers", "content-type");
        return await http.SendAsync(request);
    }

    [Fact]
    public async Task Production_without_origins_allows_no_browser_origin()
    {
        await using var app = new ProductionApp("");
        using var response = await Preflight(app.CreateClient(), "https://evil.example");
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Production_allows_only_listed_origins()
    {
        await using var app = new ProductionApp("https://play.example.com");
        var http = app.CreateClient();
        using var allowed = await Preflight(http, "https://play.example.com");
        Assert.Equal("https://play.example.com", allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());
        using var denied = await Preflight(http, "https://evil.example");
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
    }
}
