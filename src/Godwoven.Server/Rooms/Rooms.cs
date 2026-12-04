using Godwoven.Server.Stores;

namespace Godwoven.Server.Rooms;

public sealed class FriendRoom
{
    public required string Id { get; init; }
    public required string Code { get; init; }
    public required PlayerRecord Host { get; init; }
    public PlayerRecord? Guest { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
}

public interface IRoomBook
{
    FriendRoom Create(PlayerRecord host);
    FriendRoom? FindByCode(string code);
    FriendRoom? FindByPlayer(string playerId);
    bool Join(PlayerRecord guest, string code, out FriendRoom? room, out string? error);
    bool Leave(string playerId, out FriendRoom? remaining);
}

public sealed class RoomBook : IRoomBook
{
    readonly Dictionary<string, FriendRoom> _byCode = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, string> _playerCode = new(StringComparer.Ordinal);
    readonly IClock _clock;
    readonly object _gate = new();
    readonly Random _random = new();

    public RoomBook(IClock clock) => _clock = clock;

    public FriendRoom Create(PlayerRecord host)
    {
        lock (_gate)
        {
            if (_playerCode.ContainsKey(host.Id))
                throw new InvalidOperationException("already-in-room");
            string code;
            do code = Code();
            while (_byCode.ContainsKey(code));
            var room = new FriendRoom
            {
                Id = Guid.NewGuid().ToString("N"),
                Code = code,
                Host = host,
                CreatedAt = _clock.UtcNow
            };
            _byCode[code] = room;
            _playerCode[host.Id] = code;
            return room;
        }
    }

    public FriendRoom? FindByCode(string code)
    {
        lock (_gate) return _byCode.TryGetValue(code.Trim(), out var room) ? room : null;
    }

    public FriendRoom? FindByPlayer(string playerId)
    {
        lock (_gate)
            return _playerCode.TryGetValue(playerId, out var code) && _byCode.TryGetValue(code, out var room) ? room : null;
    }

    public bool Join(PlayerRecord guest, string code, out FriendRoom? room, out string? error)
    {
        lock (_gate)
        {
            room = null;
            error = null;
            if (_playerCode.ContainsKey(guest.Id))
            {
                error = "already-in-room";
                return false;
            }
            if (!_byCode.TryGetValue(code.Trim(), out var found))
            {
                error = "missing";
                return false;
            }
            if (found.Guest != null)
            {
                error = "full";
                return false;
            }
            if (found.Host.Id == guest.Id)
            {
                error = "host";
                return false;
            }
            found.Guest = guest;
            _playerCode[guest.Id] = found.Code;
            room = found;
            return true;
        }
    }

    public bool Leave(string playerId, out FriendRoom? remaining)
    {
        lock (_gate)
        {
            remaining = null;
            if (!_playerCode.TryGetValue(playerId, out var code) || !_byCode.TryGetValue(code, out var room))
                return false;
            _playerCode.Remove(playerId);
            if (room.Host.Id == playerId)
            {
                if (room.Guest != null)
                {
                    _playerCode.Remove(room.Guest.Id);
                }
                _byCode.Remove(code);
                return true;
            }
            room.Guest = null;
            remaining = room;
            return true;
        }
    }

    string Code()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[6];
        for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[_random.Next(alphabet.Length)];
        return new string(chars);
    }
}
