using Godwoven.Server.Matchmaking;
using Godwoven.Server.Rooms;
using Godwoven.Server.Stores;

namespace Godwoven.Server.Tests;

public class MatchmakerTests
{
    [Fact]
    public void Casual_pairs_the_oldest_two_and_leaves_the_third()
    {
        var clock = new ManualClock();
        var maker = new Matchmaker(clock);
        var first = Player("a");
        var second = Player("b");
        var third = Player("c");
        Assert.Null(maker.Join(first, "casual"));
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        var pair = maker.Join(second, "casual");
        Assert.NotNull(pair);
        Assert.Equal("a", pair!.First.Player.Id);
        Assert.Equal("b", pair.Second.Player.Id);
        Assert.Equal("casual", pair.Mode);
        Assert.Null(maker.Join(third, "casual"));
        Assert.Equal(1, maker.Count());
        Assert.True(maker.Leave("c"));
        Assert.Equal(0, maker.Count());
    }

    [Fact]
    public void Ranked_waits_until_the_window_covers_the_gap()
    {
        var clock = new ManualClock();
        var maker = new Matchmaker(clock);
        var low = Player("low", 1000);
        var high = Player("high", 1300);
        Assert.Null(maker.Join(low, "ranked"));
        Assert.Null(maker.Join(high, "ranked"));
        Assert.Empty(maker.Sweep());
        clock.UtcNow = clock.UtcNow.AddSeconds(10);
        var pairs = maker.Sweep();
        Assert.Single(pairs);
        Assert.Equal("ranked", pairs[0].Mode);
        Assert.Equal("low", pairs[0].First.Player.Id);
    }

    [Fact]
    public void Modes_do_not_pair_across_each_other()
    {
        var maker = new Matchmaker(new ManualClock());
        Assert.Null(maker.Join(Player("a"), "casual"));
        Assert.Null(maker.Join(Player("b"), "ranked"));
        Assert.Empty(maker.Sweep());
        Assert.Equal(2, maker.Count());
    }

    [Fact]
    public void Joining_twice_is_rejected()
    {
        var maker = new Matchmaker(new ManualClock());
        maker.Join(Player("a"), "casual");
        Assert.Throws<InvalidOperationException>(() => maker.Join(Player("a"), "casual"));
    }

    static PlayerRecord Player(string id, int rating = 1000) => new()
    {
        Id = id,
        DisplayName = id,
        Rating = rating,
        CreatedAt = DateTimeOffset.UnixEpoch
    };
}

public class RoomTests
{
    [Fact]
    public void Host_creates_a_code_and_a_guest_joins()
    {
        var book = new RoomBook(new ManualClock());
        var host = new PlayerRecord { Id = "h", DisplayName = "Host", CreatedAt = DateTimeOffset.UnixEpoch };
        var guest = new PlayerRecord { Id = "g", DisplayName = "Guest", CreatedAt = DateTimeOffset.UnixEpoch };
        var other = new PlayerRecord { Id = "o", DisplayName = "Other", CreatedAt = DateTimeOffset.UnixEpoch };
        var room = book.Create(host);
        Assert.Equal(6, room.Code.Length);
        Assert.True(book.Join(guest, room.Code.ToLowerInvariant(), out var joined, out var error), error);
        Assert.Equal(guest.Id, joined!.Guest!.Id);
        Assert.False(book.Join(other, room.Code, out _, out error));
        Assert.Equal("full", error);
        Assert.True(book.Leave(host.Id, out var remaining));
        Assert.Null(remaining);
        Assert.Null(book.FindByCode(room.Code));
        Assert.Null(book.FindByPlayer(guest.Id));
    }

    [Fact]
    public void Guest_can_leave_without_closing_the_room()
    {
        var book = new RoomBook(new ManualClock());
        var host = new PlayerRecord { Id = "h", DisplayName = "Host", CreatedAt = DateTimeOffset.UnixEpoch };
        var guest = new PlayerRecord { Id = "g", DisplayName = "Guest", CreatedAt = DateTimeOffset.UnixEpoch };
        var room = book.Create(host);
        Assert.True(book.Join(guest, room.Code, out _, out _));
        Assert.True(book.Leave(guest.Id, out var remaining));
        Assert.NotNull(remaining);
        Assert.Null(remaining!.Guest);
        Assert.NotNull(book.FindByPlayer(host.Id));
    }
}
