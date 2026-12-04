# Godwoven protocol

Version **1**. Transport is a WebSocket of UTF-8 JSON text frames. The server is authoritative: a client sends intents, and the server answers with results and a sequenced event log. A client never sends board state, and the server never applies a client's claim about power, energy, lanes, or glory.

The shared C# shapes live in `src/Godwoven.Protocol`. This document is the contract a Unity client can implement against.

## Envelope

Every frame is one JSON object:

| Field | Type | When |
| --- | --- | --- |
| `v` | number | Always `1`. Any other value is `UNSUPPORTED_VERSION`. |
| `kind` | string | `command` (client to server), `result`, `event`, or `error`. |
| `type` | string | Message name, for example `match.play`. |
| `id` | string | Required on commands. Results and errors copy it. Events omit it. |
| `seq` | number | Present on match events. Monotonic per match, starting at 1. Shared by both seats. |
| `matchId` | string | Present once a command or event belongs to a match. |
| `payload` | object | Type-specific body. Null fields are omitted. |

```json
{ "v": 1, "kind": "command", "type": "match.play", "id": "8f1c", "payload": { "cardId": "RM01", "lane": "offense", "index": 0 } }
```

```json
{ "v": 1, "kind": "result", "type": "match.play", "id": "8f1c", "matchId": "ab12", "payload": { "accepted": true } }
```

```json
{ "v": 1, "kind": "event", "type": "match.card_played", "seq": 11, "matchId": "ab12", "payload": { "seat": "a", "cardId": "RM01" } }
```

```json
{ "v": 1, "kind": "error", "type": "error", "id": "8f1c", "payload": { "code": "NOT_YOUR_TURN", "message": "It is not your turn." } }
```

Rules:

- Commands need `v`, `kind: "command"`, `type`, and `id`. Re-sending the same `id` on the same connection returns the original result and does not apply the command again. The server remembers the last 64 ids per connection.
- A result means the command was accepted. It does not describe the new board. Read the events.
- An error means the command was rejected. The board is unchanged.
- Match events carry `seq`. Session events (`queue.matched`, `room.started`, `session.ping`, `session.bye`) have no `seq`.
- Clients dedupe match events by `seq`. A resume can overlap events the socket already delivered.

### Error codes

| Code | Meaning |
| --- | --- |
| `BAD_MESSAGE` | The frame is not an envelope, is not text, is too large, or a command has no id. |
| `UNSUPPORTED_VERSION` | `v` is not 1. |
| `UNAUTHORIZED` | Missing or invalid token, or a command arrived before hello. |
| `RATE_LIMITED` | The connection exceeded its token bucket. |
| `PAYLOAD_INVALID` | A field is the wrong shape. `lane` must be `offense` or `defense`. |
| `NOT_YOUR_TURN` | Another seat is being prompted. |
| `ILLEGAL_ACTION` | The rules engine rejected the intent. `message` is safe to show. |
| `WRONG_PHASE` | The command does not match the prompt (mulligan still open, ability unresolved, match over). |
| `NOT_IN_MATCH` | Resume or a match command while this player has no match. |
| `ALREADY_QUEUED` | Already waiting in matchmaking. |
| `ALREADY_IN_MATCH` | Already seated. Leave happens when the match ends or a player forfeits. |
| `ALREADY_IN_ROOM` | Already in a friend room. |
| `ROOM_NOT_FOUND` | The code is unknown, or the caller is not in a room. |
| `ROOM_FULL` | The room already has a guest, or the host started with nobody to play. |
| `NOT_HOST` | Only the host can start the room. |
| `UNKNOWN_TYPE` | The server does not understand `type`. |
| `DRAINING` | The process is shutting down and is not accepting new play. |

## Connection lifecycle

1. `POST /v1/auth/guest` with `{ "displayName": "Aria" }`. The response is `{ "accessToken", "playerId", "displayName", "expiresAt" }`. Display names keep letters, digits, spaces, `-`, `_`, and `'`, and are trimmed to 24 characters. Anything else becomes `Wanderer`. Each call mints a new player id.
2. Open `GET /ws`. Pass the token in one of two ways:
   - Query: `/ws?access_token=<jwt>`
   - Header: `Authorization: Bearer <jwt>`
   - Or omit both and send `session.hello` as the first command: `{ "token": "<jwt>" }`. The result is `session.welcome`.
3. When the token arrives on the URL or header, the server sends an unsolicited `session.welcome` event (no `id`).
4. The client must answer every `session.ping` event with a `session.pong` command whose payload echoes `nonce`. Any inbound command refreshes the server's idle timer. Silence longer than `heartbeatTimeoutSeconds` closes the socket with `session.bye` `{ "reason": "heartbeat" }`.
5. `session.bye` reasons include `replaced` (a newer socket signed in as the same player), `heartbeat`, `unauthorized`, `hello-timeout`, `bad-message`, and `too-large`. After `bye` the socket closes.
6. Hello must arrive within `helloTimeoutSeconds` (default 5) or the server sends `UNAUTHORIZED` and closes.
7. A second connection for the same player replaces the first. The old socket gets `session.bye` / `replaced` and does **not** start the disconnect grace. The new socket should `session.resume` if `welcome.matchId` is set.

`session.welcome` payload:

```json
{
  "playerId": "…",
  "displayName": "Aria",
  "rating": 1000,
  "protocol": 1,
  "heartbeatSeconds": 10,
  "matchId": null,
  "roomCode": null,
  "queued": null
}
```

`matchId` is set when this player still has a match on this process. `queued` is `casual` or `ranked` when they are waiting. `roomCode` is set when they are in a friend room that has not started.

Inbound frames are capped at `maxMessageBytes` (default 16384). The default token bucket is 60 burst and 30 messages per second.

## Matchmaking

`queue.join` payload `{ "mode": "casual" }` or `{ "mode": "ranked" }`. Any other mode is treated as casual.

Result while waiting:

```json
{ "queued": true, "mode": "casual" }
```

Result when this command completed the pair:

```json
{ "queued": false, "matched": true, "matchId": "…", "mode": "casual" }
```

Both seats then receive `queue.matched` (no `seq`):

```json
{
  "matchId": "…",
  "mode": "casual",
  "yourSeat": "a",
  "you": { "playerId": "…", "displayName": "Aria" },
  "opponent": { "playerId": "…", "displayName": "Bryn" }
}
```

Seat `a` is the player who entered the queue first. Casual pairing is first-in, first-out. Ranked pairing waits until the rating gap fits a window of `min(600, 100 + waitedSeconds * 25)` and then pairs the closest legal couple. A background sweep retries ranked pairs about once a second. Ranked matches update Elo (K=24) and store the new ratings. Casual matches do not.

`queue.leave` returns `{ "left": true }` or `{ "left": false }`. Dropping the socket also leaves the queue. It does not leave a match; see reconnect.

## Friend rooms

`room.create` returns:

```json
{
  "roomId": "…",
  "code": "K7QMP2",
  "host": { "playerId": "…", "displayName": "Aria" },
  "guest": null
}
```

Codes are 6 characters from `ABCDEFGHJKLMNPQRSTUVWXYZ23456789`. Matching ignores case.

`room.join` payload `{ "code": "K7QMP2" }`. The guest receives the same room object as the result. The host receives `room.updated` with the same shape.

`room.leave` returns `{ "left": true }`. A guest leaving sends the host `room.updated` with `guest: null`. The host leaving closes the room and sends the guest `room.updated` `{ "closed": true, "code": "K7QMP2" }`.

`room.start` is host-only and requires a guest. Both sockets then receive `room.started`, which has the same payload shape as `queue.matched` with `"mode": "private"`. The host is seat `a`. The result is `{ "matchId", "mode": "private" }`. Friend matches do not change Elo.

Disconnecting before the match starts leaves the room the same way `room.leave` does.

## Match views

Match events that carry a view (`match.started`, `match.state`, `match.prompt`) are projected per seat. The other player's cards are not included. `yourSeat` is `a` or `b` from the engine's player and opponent seats: engine player is `a`, engine opponent is `b`.

Lanes are the two rows the rules engine already uses. Protocol lane `offense` is engine lane 1 (`BattleRow.PlayerOffense` / `PlayMode.Offense`). Protocol lane `defense` is engine lane 0 (`BattleRow.PlayerDefense` / `PlayMode.Support`). Both seats' offense rows face each other. `index` on a play is the insertion index among that seat's living units in the lane, 0 being the leftmost. The engine then recenters the group into slots 0..3. Views report both `slot` and `order`.

```json
{
  "yourSeat": "a",
  "phase": "ready",
  "awaitingYou": true,
  "promptSeat": "a",
  "openingSeat": "a",
  "round": 1,
  "roundLimit": 6,
  "yourEnergy": 5,
  "opponentEnergy": 5,
  "yourGlory": 0,
  "opponentGlory": 0,
  "yourHand": [
    {
      "cardId": "RM01",
      "name": "Legionary",
      "faction": "ROMAN",
      "classTag": "Human",
      "tier": "mortal",
      "energy": 1,
      "power": 3,
      "offense": "Strike",
      "defense": "Guard",
      "offenseLegal": true,
      "defenseLegal": false
    }
  ],
  "opponentHandCount": 5,
  "units": [
    {
      "unitId": 100,
      "cardId": "RM01",
      "name": "Legionary",
      "owner": "a",
      "yours": true,
      "lane": "offense",
      "slot": 1,
      "order": 0,
      "power": 3,
      "maxPower": 3,
      "classTag": "Human",
      "tier": "mortal",
      "ward": false,
      "armor": 0
    }
  ],
  "legalTargets": [],
  "canPass": true,
  "canFinish": false,
  "canSkip": false,
  "forecastChoices": 0,
  "gameOver": false,
  "outcome": "ongoing",
  "message": ""
}
```

`tier` is `mortal`, `hero`, or `god`, from the engine's `CardCategory`. `classTag` stays the engine string (`Human`, `Hero`, `God`). `offenseLegal` / `defenseLegal` are true only when it is your prompt, the phase can accept a card, you can pay the energy, and the engine accepts that mode on that lane.

`phase` is one of `mulligan`, `ready`, `target`, `move`, `resurrect`, `death`, `banish`, `forecast`, `discard`, `gameover`.

Act only when `awaitingYou` is true. During mulligan both seats are awaiting. Afterwards exactly one seat is prompted.

The opening catalog is `battle-catalog`, the same Unity battle library the client uses (`BattleCardCatalog`). Each seat receives one faction's cards. The opening hand is 10, or the whole faction when it is smaller, and the rest stay in the deck, so a mulligan may name cards that are actually in your hand. An empty `cardIds` array keeps the hand.

Grain Farmer (`GR05`), King Agamemnon (`GR08`), Loki (`NO17`), and Legionary (`RO01`) are not in the deck. A card whose ability the headless rules cannot build is left out as well and named in the server log. Egyptian cards are not part of the battle catalog.

The match seed is not in any payload. With a known catalog it would reveal the deck order and the faction pair.

## Match commands

Send these only while `awaitingYou` is true, unless noted.

| Type | Payload | Use |
| --- | --- | --- |
| `match.mulligan` | `{ "cardIds": ["GR01"] }` | Up to 4 distinct cards from your hand. Both seats must mulligan before play. `[]` keeps the hand. |
| `match.play` | `{ "cardId", "lane", "index" }` | Play that card. `lane` is `offense` or `defense`. |
| `match.target` | `{ "unitId" }` | Choose a legal target for a strike, support ability, banish, flood mark, or death choice. |
| `match.finish` | `{}` | Finish a support or banish that allows stopping. Escort needs this after its target. Strikes complete themselves. |
| `match.move` | `{ "retreat": false }` | Answer a self-move prompt. `false` stays. |
| `match.resurrect` | `{ "unitId", "lane", "index" }` | Answer a resurrection prompt. |
| `match.forecast` | `{ "index": 0, "bottom": false }` | Put forecast choice `index` on the top, or the bottom when `bottom` is true. |
| `match.discard` | `{ "index": 0 }` | Discard that index from the mortal-hand prompt. |
| `match.skip` | `{}` | Skip a death-choice prompt. |
| `match.pass` | `{}` | Spend the round's card without playing. Legal in `ready`. |
| `match.forfeit` | `{}` | The other seat wins immediately. |

An accepted result is `{ "accepted": true }` plus `matchId`. The events that follow are the effect.

## Match events

`match.started` is the first sequenced event. Its payload is the seat's view plus:

```json
{
  "catalog": "battle-catalog",
  "yourFaction": "GREEK",
  "opponentFaction": "NORSE",
  "mode": "casual",
  "slotsPerLane": 4,
  "lanes": [
    { "id": "defense", "engineLane": 0 },
    { "id": "offense", "engineLane": 1 }
  ],
  "checkpoints": [4],
  "seats": {
    "a": { "playerId": "…", "displayName": "Aria" },
    "b": { "playerId": "…", "displayName": "Bryn" }
  }
}
```

`checkpoints` are the engine glory rounds (`4`, `7`, `10`) that fall on or before `roundLimit`. Default `roundLimit` is 6, so a match ends when round 6 closes. Glory is awarded by the engine at each checkpoint. The outcome is `a`, `b`, or `draw`.

`match.state` and `match.prompt` repeat the view. `match.prompt` is the signal to act. Treat `awaitingYou` as the only permission to send a match command. A reconnect may deliver an extra `match.prompt` whose `seq` equals the current sequence and is not a new log entry. Dedupe by `seq`, and still act if `awaitingYou` is true and you have not answered that prompt.

Public events, in the order the engine produced them:

| Type | Payload |
| --- | --- |
| `match.mulligan_resolved` | `{ "seat", "swapped" }` |
| `match.turn_started` | `{ "seat", "round" }` |
| `match.turn_ended` | `{ "seat", "reason" }` where reason is `played`, `passed`, `targeted`, `finished`, or similar |
| `match.card_played` | `{ "seat", "cardId", "name", "tier", "lane", "slot", "unitId", "energy", "power", "mode" }` |
| `match.unit_moved` | `{ "unitId", "cardId", "fromLane", "fromSlot", "toLane", "toSlot" }` |
| `match.combat_resolved` | `{ "unitId", "cardId", "damage", "defeated", "remainingPower" }` |
| `match.ability_triggered` | `{ "seat", "cardId", "ability", "detail" }` |
| `match.round_advanced` | `{ "fromRound", "toRound", "gloryA", "gloryB", "matchEnded" }` |
| `match.game_over` | `{ "outcome", "winnerSeat", "reason", "gloryA", "gloryB" }` |
| `match.opponent_disconnected` | `{ "seat", "graceSeconds" }` |
| `match.opponent_reconnected` | `{ "seat" }` |

`match.card_played.mode` is the lane that was played (`offense` or `defense`). `match.ability_triggered.ability` is the engine ability name (`Strike`, `Escort`, `Guard`, `Summon`, `Boost`, `Forecast`, …). `match.game_over.reason` is `rounds`, `forfeit`, `disconnect`, or `timeout`. `winnerSeat` is null on a draw. `outcome` is `a`, `b`, or `draw`.

One card per seat per round. After both seats have acted the server advances the round itself. Passing spends the card. If the turn timer fires, the server mulligans an empty selection, passes a ready prompt, takes the first legal target, finishes when that is legal, or forfeits when nothing is legal. `turnTimeoutSeconds` and `mulliganTimeoutSeconds` of 0 disable those clocks.

## Reconnect and resume

Closing the socket during a match starts a grace timer (`disconnectGraceSeconds`, default 20). The opponent gets `match.opponent_disconnected`. Reconnect and `session.resume` before the timer ends. When it ends, the missing seat forfeits with reason `disconnect`.

Leaving the queue is immediate. Friend rooms that have not started are left immediately. A finished match stays in the process for `matchRetentionSeconds` (default 600) so a client can still resume the live log, and the public event log is also written to the database.

`session.resume` payload `{ "afterSeq": 12 }`. Result:

```json
{
  "matchId": "…",
  "yourSeat": "a",
  "currentSeq": 40,
  "snapshot": { },
  "events": [
    { "v": 1, "kind": "event", "type": "match.card_played", "seq": 13, "matchId": "…", "payload": { } }
  ]
}
```

`events` are this seat's projection of every log entry with `seq > afterSeq`. `snapshot` is the current private view. Apply the snapshot, then the events, deduping by `seq`. If it is your prompt, a `match.prompt` may also arrive on the socket with `seq` equal to `currentSeq`. That nudge is not a new log line.

Welcome's `matchId` tells the client that a resume is required. Until resume, the new socket is subscribed for future events, and anything that happened while the player was away is only in the resume list.

## HTTP

| Method | Path | Body |
| --- | --- | --- |
| `GET` | `/` | `{ "service": "godwoven", "protocol": 1, "websocket": "/ws" }` |
| `GET` | `/health` | `{ "status": "ok" }` |
| `GET` | `/ready` | `{ "status": "ready" }`, or 503 `{ "status": "draining" }` while shutting down |
| `GET` | `/metrics` | Prometheus text. Counters also sit on the `Godwoven.Server` meter. |
| `POST` | `/v1/auth/guest` | `{ "displayName" }` → `{ "accessToken", "playerId", "displayName", "expiresAt" }` |

CORS allows any origin so a local Unity editor can call the guest endpoint. Put a real origin list in front of a public deployment. Terminate TLS at a proxy. The process itself speaks HTTP.

## What the Unity client implements

- Guest login, then the WebSocket, then `session.ping` → `session.pong`.
- Queue and friend-room screens from the messages above.
- A board driven only by `match.started`, `match.state`, `match.prompt`, and the public events.
- Commands from the local seat only when `awaitingYou` is true.
- Reconnect: store the last applied `seq`, open a new socket with the same token, `session.resume` with that `afterSeq`, and dedupe.
- Show `payload.message` from errors. Do not infer a new board from a rejected command.

The server loads the client's authored card assets into the same `CardRules` types. Collection, chests, and the meta profile stay on the client until a separate service exists. The message names and envelopes live in `Godwoven.Protocol`, which has no ASP.NET dependency, so that contract can move into a shared library without the host.
