using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Godwoven.Server.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Godwoven.Server.Tests;

/// <summary>Google sign-in: linking a guest, the same account on another device, accounts already in use, and stolen links.</summary>
public class GoogleSignInTests
{
    /// <summary>Stands in for Google. The code the "browser" brings back names the Google account; "deny" fails the check.</summary>
    internal sealed class FakeGoogle : IGoogleOAuth
    {
        public bool Enabled => true;

        public string AuthorizeUrl(string state, string codeChallenge, string nonce, string redirectUri) =>
            "https://google.test/auth?state=" + Uri.EscapeDataString(state) + "&redirect_uri=" + Uri.EscapeDataString(redirectUri);

        public Task<GoogleUser?> ExchangeAsync(string code, string codeVerifier, string redirectUri, string nonce, CancellationToken cancellationToken) =>
            Task.FromResult(code == "deny" ? null : new GoogleUser("sub-" + code, code, code + " Example"));
    }

    internal static void UseFakeGoogle(IServiceCollection services)
    {
        services.RemoveAll<IGoogleOAuth>();
        services.AddSingleton<IGoogleOAuth, FakeGoogle>();
    }

    sealed class GoogleApp : GodwovenApp
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(UseFakeGoogle);
        }
    }

    internal const string Loopback = "http://127.0.0.1:52345/done";

    internal sealed record Started(string LoginId, string Secret, string Url);

    internal sealed record Returned(string LoginId, string? Ticket, string? Error);

    internal static HttpClient Http(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    internal static async Task<Started> Start(HttpClient http, string returnUrl = Loopback)
    {
        using var response = await http.PostAsJsonAsync("/v1/auth/google/start", new { returnUrl });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var started = new Started(body.GetProperty("loginId").GetString()!, body.GetProperty("secret").GetString()!, body.GetProperty("url").GetString()!);
        Assert.DoesNotContain(started.Secret, started.Url);
        return started;
    }

    /// <summary>What the browser does: Google sends it to the callback, which sends it to returnUrl.</summary>
    internal static async Task<Returned> Browser(HttpClient http, Started started, string? code, string? error = null)
    {
        var state = Query(new Uri(started.Url))["state"];
        var path = "/v1/auth/google/callback?state=" + Uri.EscapeDataString(state) +
                   (code != null ? "&code=" + Uri.EscapeDataString(code) : "") +
                   (error != null ? "&error=" + Uri.EscapeDataString(error) : "");
        using var response = await http.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.StartsWith(Loopback + "?loginId=", location.OriginalString);
        var query = Query(location);
        query.TryGetValue("ticket", out var ticket);
        query.TryGetValue("error", out var failed);
        return new Returned(query["loginId"], ticket, failed);
    }

    internal static async Task<(HttpStatusCode Status, JsonElement Body)> Finish(HttpClient http, Started started, string? ticket, string? deviceToken = null, bool switchAccount = false, string? displayName = null, string? secret = null)
    {
        using var response = await http.PostAsJsonAsync("/v1/auth/google/finish", new
        {
            loginId = started.LoginId,
            secret = secret ?? started.Secret,
            ticket,
            deviceToken,
            displayName,
            switchAccount
        });
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    /// <summary>The whole sign-in, expecting HTTP 200.</summary>
    internal static async Task<JsonElement> SignIn(HttpClient http, string googleAccount, string? deviceToken = null, bool switchAccount = false)
    {
        var started = await Start(http);
        var returned = await Browser(http, started, googleAccount);
        var (status, body) = await Finish(http, started, returned.Ticket, deviceToken, switchAccount);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    internal static async Task<JsonElement> Guest(HttpClient http, string? name, string? deviceToken = null)
    {
        using var response = await http.PostAsJsonAsync("/v1/auth/guest", new { displayName = name, deviceToken });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    static Dictionary<string, string> Query(Uri uri) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : "");

    static string S(JsonElement body, string name) => body.GetProperty(name).GetString()!;

    [Fact]
    public async Task A_guest_links_Google_and_keeps_the_account_on_every_device()
    {
        await using var app = new GoogleApp();
        var phone = Http(app);
        var guest = await Guest(phone, "Aria");
        Assert.Equal("guest", S(guest, "account"));

        var linked = await SignIn(phone, "aria", S(guest, "deviceToken"));
        Assert.Equal("linked", S(linked, "result"));
        Assert.Equal("google", S(linked, "account"));
        Assert.Equal(S(guest, "playerId"), S(linked, "playerId"));
        Assert.Equal("Aria", S(linked, "displayName"));
        Assert.True(linked.GetProperty("returning").GetBoolean());

        var again = await Guest(phone, null, S(linked, "deviceToken"));
        Assert.Equal(S(guest, "playerId"), S(again, "playerId"));
        Assert.Equal("google", S(again, "account"));

        var laptop = Http(app);
        var other = await SignIn(laptop, "aria");
        Assert.Equal("signed_in", S(other, "result"));
        Assert.Equal(S(guest, "playerId"), S(other, "playerId"));
        Assert.Equal("Aria", S(other, "displayName"));

        // The socket takes the new access token as before.
        var socket = await app.Server.CreateWebSocketClient().ConnectAsync(
            new Uri(app.Server.BaseAddress, "ws?access_token=" + Uri.EscapeDataString(S(other, "accessToken"))), CancellationToken.None);
        await using var client = new Godwoven.Client.GodwovenClient();
        await client.AdoptAsync(socket);
    }

    [Fact]
    public async Task A_Google_account_with_a_player_is_never_taken_by_another_guest_without_asking()
    {
        await using var app = new GoogleApp();
        var http = Http(app);
        var owner = await SignIn(http, "bram");
        Assert.Equal("created", S(owner, "result"));
        Assert.Equal("bram", S(owner, "displayName"));
        Assert.False(owner.GetProperty("returning").GetBoolean());

        var guest = await Guest(http, "Cleo");
        var started = await Start(http);
        var returned = await Browser(http, started, "bram");
        var (status, refused) = await Finish(http, started, returned.Ticket, S(guest, "deviceToken"));
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("GOOGLE_IN_USE", S(refused, "code"));
        Assert.Equal("bram", S(refused, "accountName"));

        // Nothing changed: the guest is still a guest.
        Assert.Equal("guest", S(await Guest(http, null, S(guest, "deviceToken")), "account"));

        // The same sign-in can still switch.
        var (switchedStatus, switched) = await Finish(http, started, returned.Ticket, S(guest, "deviceToken"), switchAccount: true);
        Assert.Equal(HttpStatusCode.OK, switchedStatus);
        Assert.Equal("switched", S(switched, "result"));
        Assert.Equal(S(owner, "playerId"), S(switched, "playerId"));

        // Used once.
        var (reused, error) = await Finish(http, started, returned.Ticket, S(guest, "deviceToken"), switchAccount: true);
        Assert.Equal(HttpStatusCode.NotFound, reused);
        Assert.Equal("LOGIN_NOT_FOUND", S(error, "code"));
    }

    [Fact]
    public async Task A_player_with_Google_switches_to_another_Google_account_without_asking()
    {
        await using var app = new GoogleApp();
        var http = Http(app);
        var dana = await SignIn(http, "dana");
        var eli = await SignIn(http, "eli");
        var switched = await SignIn(http, "eli", S(dana, "deviceToken"));
        Assert.Equal("switched", S(switched, "result"));
        Assert.Equal(S(eli, "playerId"), S(switched, "playerId"));

        // A new Google account on a device whose account already has Google makes a new player.
        var fresh = await SignIn(http, "fern", S(dana, "deviceToken"));
        Assert.Equal("created", S(fresh, "result"));
        Assert.NotEqual(S(dana, "playerId"), S(fresh, "playerId"));
    }

    [Fact]
    public async Task A_forwarded_link_or_ticket_is_useless_without_the_secret()
    {
        await using var app = new GoogleApp();
        var attacker = Http(app);
        var started = await Start(attacker);

        // The victim opens the link and signs in: their browser returns to their own device.
        var victimReturn = await Browser(Http(app), started, "gwen");
        Assert.NotNull(victimReturn.Ticket);

        using var status = await attacker.PostAsJsonAsync("/v1/auth/google/status", new { loginId = started.LoginId, secret = started.Secret });
        Assert.Equal("ready", S(await status.Content.ReadFromJsonAsync<JsonElement>(), "state"));

        // Without the ticket the starter gets nothing; with the ticket but not the secret neither does anyone else.
        var (noTicket, noTicketBody) = await Finish(attacker, started, "guessed-ticket");
        Assert.Equal(HttpStatusCode.Unauthorized, noTicket);
        Assert.Equal("TICKET_INVALID", S(noTicketBody, "code"));
        var (noSecret, noSecretBody) = await Finish(attacker, started, victimReturn.Ticket, secret: "guessed-secret");
        Assert.Equal(HttpStatusCode.NotFound, noSecret);
        Assert.Equal("LOGIN_NOT_FOUND", S(noSecretBody, "code"));

        // A ticket belongs to its own sign-in.
        var other = await Start(attacker);
        await Browser(attacker, other, "hal");
        var (crossed, _) = await Finish(attacker, other, victimReturn.Ticket);
        Assert.Equal(HttpStatusCode.Unauthorized, crossed);

        // The callback works once.
        using var replay = await attacker.GetAsync("/v1/auth/google/callback?state=" + Uri.EscapeDataString(Query(new Uri(started.Url))["state"]) + "&code=ivy");
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
    }

    [Fact]
    public async Task Cancelled_and_failed_sign_ins_return_to_the_game_with_an_error()
    {
        await using var app = new GoogleApp();
        var http = Http(app);
        var cancelled = await Start(http);
        var back = await Browser(http, cancelled, code: null, error: "access_denied");
        Assert.Equal("cancelled", back.Error);
        Assert.Null(back.Ticket);
        using var status = await http.PostAsJsonAsync("/v1/auth/google/status", new { loginId = cancelled.LoginId, secret = cancelled.Secret });
        Assert.Equal("cancelled", S(await status.Content.ReadFromJsonAsync<JsonElement>(), "state"));
        var (finish, _) = await Finish(http, cancelled, "anything");
        Assert.Equal(HttpStatusCode.Unauthorized, finish);

        var failed = await Start(http);
        Assert.Equal("failed", (await Browser(http, failed, "deny")).Error);

        using var unknown = await http.GetAsync("/v1/auth/google/callback?state=nope&code=x");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Contains("try again", await unknown.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("http://127.0.0.1:5000/done", true)]
    [InlineData("http://localhost:61000/cb?x=1", true)]
    [InlineData("godwoven://auth", true)]
    [InlineData("https://evil.example/steal", false)]
    [InlineData("http://example.com/done", false)]
    [InlineData("http://127.0.0.1:5000/done#frag", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("", false)]
    public async Task Only_loopback_and_the_app_link_can_be_returned_to(string returnUrl, bool allowed)
    {
        Assert.Equal(allowed, GoogleAuth.ReturnUrlAllowed(returnUrl, "godwoven"));
        await using var app = new GoogleApp();
        using var response = await Http(app).PostAsJsonAsync("/v1/auth/google/start", new { returnUrl });
        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task The_app_link_gets_the_ticket_too()
    {
        await using var app = new GoogleApp();
        var http = Http(app);
        using var response = await http.PostAsJsonAsync("/v1/auth/google/start", new { returnUrl = "godwoven://auth" });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var state = Query(new Uri(S(body, "url")))["state"];
        using var callback = await http.GetAsync("/v1/auth/google/callback?state=" + Uri.EscapeDataString(state) + "&code=jo");
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.StartsWith("godwoven://auth?loginId=", callback.Headers.Location!.OriginalString);
        Assert.Contains("&ticket=", callback.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Names_come_from_Google_when_none_is_sent()
    {
        Assert.Equal("Zoe", GoogleAuth.NameFromGoogle(new GoogleUser("1", "Zoe", "Zoe Example")));
        Assert.Equal("Jean-Luc", GoogleAuth.NameFromGoogle(new GoogleUser("1", "Jean-Luc!", null)));
        Assert.Equal("Maximiliano Alej", GoogleAuth.NameFromGoogle(new GoogleUser("1", "Maximiliano Alejandro", null)));
        Assert.Matches("^Wanderer[0-9]{4}$", GoogleAuth.NameFromGoogle(new GoogleUser("1", "李", "!!")));

        await using var app = new GoogleApp();
        var http = Http(app);
        var started = await Start(http);
        var returned = await Browser(http, started, "kim");
        var (status, body) = await Finish(http, started, returned.Ticket, displayName: "Kim the Bold");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Kim the Bold", S(body, "displayName"));
    }

    [Fact]
    public async Task Without_a_Google_client_the_server_says_it_is_off()
    {
        await using var app = new GodwovenApp();
        var http = Http(app);
        using var info = await http.GetAsync("/");
        Assert.False((await info.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("google").GetBoolean());
        using var start = await http.PostAsJsonAsync("/v1/auth/google/start", new { returnUrl = Loopback });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, start.StatusCode);
        Assert.Equal("GOOGLE_OFF", S(await start.Content.ReadFromJsonAsync<JsonElement>(), "code"));

        await using var on = new GoogleApp();
        using var onInfo = await Http(on).GetAsync("/");
        Assert.True((await onInfo.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("google").GetBoolean());
    }
}
