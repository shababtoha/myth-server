using Godwoven.Server.Auth;
using Godwoven.Server.Observability;
using Godwoven.Server.Stores;
using Microsoft.Extensions.Options;

namespace Godwoven.Server.Tests;

public class TokenAndLimitTests
{
    [Fact]
    public void Guest_token_round_trips_the_player()
    {
        var clock = new ManualClock { UtcNow = DateTimeOffset.Parse("2026-12-04T00:00:00Z") };
        var tokens = new HmacTokenService(Options.Create(new AuthOptions
        {
            SigningKey = AuthOptions.DevSigningKey
        }), clock);
        var issued = tokens.Issue("player-1", "Aria");
        var identity = tokens.Validate(issued);
        Assert.NotNull(identity);
        Assert.Equal("player-1", identity!.PlayerId);
        Assert.Equal("Aria", identity.DisplayName);
        Assert.Null(tokens.Validate(issued + "x"));
    }

    [Fact]
    public void Short_signing_keys_are_rejected()
    {
        var clock = new SystemClock();
        Assert.Throws<InvalidOperationException>(() => new HmacTokenService(Options.Create(new AuthOptions
        {
            SigningKey = "too-short"
        }), clock));
    }

    [Fact]
    public void Display_names_drop_punctuation_and_blank_input()
    {
        Assert.Equal("Wanderer", DisplayNames.Clean("   "));
        Assert.Equal("Aria of Rome", DisplayNames.Clean("  Aria of Rome!!! "));
    }

    [Fact]
    public void Ratings_move_toward_the_winner()
    {
        var (left, right) = Elo.Apply(1000, 1000, "a");
        Assert.True(left > 1000);
        Assert.True(right < 1000);
        Assert.Equal(2000, left + right);
    }

    [Fact]
    public void Token_bucket_refills_after_the_burst()
    {
        var now = DateTimeOffset.UnixEpoch;
        var bucket = new TokenBucket(1, 2, now);
        Assert.True(bucket.TryTake(now));
        Assert.True(bucket.TryTake(now));
        Assert.False(bucket.TryTake(now));
        Assert.True(bucket.TryTake(now.AddSeconds(1)));
    }
}
