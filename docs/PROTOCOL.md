# Godwoven protocol

Version **1**. Transport is a WebSocket of UTF-8 JSON text frames. The server is authoritative: a client sends intents, and the server answers with results and a sequenced event log. A client never sends board state, and the server never applies a client's claim about power, energy, lanes, or glory.

The shared C# shapes live in `Yggdrasil.Protocol` (`external/yggdrasil`). This document is the contract a Unity client can implement against. Read a payload with `Envelope.ReadPayload<T>()`.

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
| `PAYLOAD_INVALID` | A field is the wrong shape. `lane` must be `offense` or `defense`. `match.lane` `engineLane` must be `0` or `1`. |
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
| `DISPLAY_NAME` | `POST /v1/auth/guest` rejected the display name. HTTP 400, not a WebSocket error. |
| `DEVICE_TOKEN` | `POST /v1/auth/guest` rejected the device token. HTTP 401, not a WebSocket error. Clear the stored token and log in with a display name. |
| `RATE_LIMITED` (HTTP) | `POST /v1/auth/guest` was called too often from one address. HTTP 429 with a `Retry-After` header in seconds. |

## Connection lifecycle

1. `POST /v1/auth/guest`. See [Guest login and returning players](#guest-login-and-returning-players). Keep `accessToken` for the socket and store `deviceToken` on the device.
2. Open `GET /ws`. Pass the token in one of two ways:
   - Query: `/ws?access_token=<jwt>`
   - Header: `Authorization: Bearer <jwt>`
   - Or omit both and send `session.hello` as the first command: `{ "token": "<jwt>" }`. The result is `session.welcome`.
3. When the token arrives on the URL or header, the server sends an unsolicited `session.welcome` event (no `id`).
4. The client must answer every `session.ping` event with a `session.pong` command whose payload echoes `nonce`. Any inbound command refreshes the server's idle timer. Silence longer than `heartbeatTimeoutSeconds` closes the socket with `session.bye` `{ "reason": "heartbeat" }`.
5. `session.bye` reasons include `replaced` (a newer socket signed in as the same player), `heartbeat`, `unauthorized`, `hello-timeout`, `bad-message`, and `too-large`. After `bye` the socket closes.
   A socket that stops reading, so that more than `outboundQueueLimit` (default 512) envelopes wait for it, is closed without a `bye`. Treat any unexpected close the same way: reconnect, then `session.resume` from the last `seq` you applied. The disconnect grace (`disconnectGraceSeconds`) still applies.
6. Hello must arrive within `helloTimeoutSeconds` (default 5) or the server sends `UNAUTHORIZED` and closes.
7. A second connection for the same player replaces the first. The old socket gets `session.bye` / `replaced` and does **not** start the disconnect grace. The new socket should `session.resume` if `welcome.matchId` is set.

## Guest login and returning players

`POST /v1/auth/guest`, JSON body, `Content-Type: application/json`.

| Field | When | Meaning |
| --- | --- | --- |
| `displayName` | Required on a first login. Optional with `deviceToken`. | Trimmed, then 3 to 16 letters, digits, spaces, `_`, or `-`. Names do not have to be unique. With a device token it renames the player. |
| `deviceToken` | Send it whenever the device has one. | Proves the device already owns a player id. The server answers with the same `playerId`, rating, and history. |

Response, HTTP 200:

```json
{
  "accessToken": "<jwt>",
  "playerId": "8f0c…",
  "displayName": "Aria",
  "expiresAt": "2026-12-18T11:00:00.0000000+00:00",
  "deviceToken": "<jwt>",
  "deviceTokenExpiresAt": "2027-12-17T11:00:00.0000000+00:00",
  "returning": true
}
```

- `accessToken` opens `/ws`. It lasts `tokenLifetimeHours` (default 24). Do not store it as the identity.
- `deviceToken` is the identity. Store it on the device (`PlayerPrefs` is fine; it is not a password and opens no socket). It lasts `deviceTokenLifetimeDays` (default 365). Every login returns a fresh one. Replace the stored copy each time, which keeps an active player from ever expiring.
- `returning` is `true` when the login used a device token.
- The first four fields are unchanged, so a client that ignores the new fields keeps working, but it gets a new player id on every login.

Client flow:

1. On launch, if a device token is stored, post `{ "deviceToken": "<stored>", "displayName": "<stored name>" }`. Sending the name as well lets the server recreate the row if a development server lost its memory store.
2. If there is none, post `{ "displayName": "<what the player typed>" }`.
3. Save `deviceToken` and `displayName` from the response, then open the socket with `accessToken`.
4. When `accessToken` is close to `expiresAt`, or the socket answers `UNAUTHORIZED`, repeat step 1 for a new one.
5. HTTP 401 `DEVICE_TOKEN`: the token is forged, expired, or was signed with a key the server no longer uses. Delete the stored token and go to step 2. The old account cannot be recovered.
6. HTTP 400 `DISPLAY_NAME`: show the message and ask for another name.
7. HTTP 429 `RATE_LIMITED`: wait `Retry-After` seconds before trying again. The default limit is `guestAuthPerMinute` = 20 logins per client address per minute, which a person never reaches.

`session.welcome` payload:

```json
{
  "playerId": "…",
  "displayName": "Aria",
  "rating": 1000,
  "protocol": 1,
  "heartbeatSeconds": 10,
  "matchId": null,
  "rematchMatchId": null,
  "roomCode": null,
  "queued": null
}
```

`matchId` is set while this player is in a match that has not ended. `rematchMatchId` is the finished match id during the 60 second rematch window, and null otherwise. `queued` is `casual` or `ranked` when they are waiting. `roomCode` is set when they are in a friend room that has not started.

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
  "yourName": "Aria",
  "opponentName": "Bryn",
  "you": { "playerId": "…", "displayName": "Aria", "name": "Aria" },
  "opponent": { "playerId": "…", "displayName": "Bryn", "name": "Bryn" }
}
```

Seat `a` is the player who entered the queue first. Casual pairing is first-in, first-out. Ranked pairing waits until the rating gap fits a window of `min(600, 100 + waitedSeconds * 25)` and then pairs the closest legal couple. A background sweep retries ranked pairs about once a second. Ranked matches update Elo (K=24) and store the new ratings. Casual matches do not.

`queue.leave` returns `{ "left": true }` or `{ "left": false }`. Dropping the socket also leaves the queue. It does not resign a match that is still being played; `match.leave` does that. A finished match does not block `queue.join`. Joining the queue during a rematch window declines the rematch.

When the pairing is a rematch, `queue.matched` and `room.started` also include `"rematch": true` and `"previousMatchId"`. A fresh queue omits both.

## Friend rooms

`room.create` returns:

```json
{
  "roomId": "…",
  "code": "K7QMP2",
  "host": { "playerId": "…", "displayName": "Aria", "name": "Aria" },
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
  "yourName": "Aria",
  "opponentName": "Bryn",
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
      "armor": 0,
      "shield": false,
      "fireImmune": false,
      "halvePhysical": false,
      "halveAllDamage": false,
      "interceptArmed": false
    }
  ],
  "legalTargets": [],
  "laneEffects": [],
  "banishedUnitIds": [],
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

`phase` is one of `mulligan`, `ready`, `target`, `move`, `resurrect`, `death`, `banish`, `forecast`, `discard`, `lane`, `gameover`.

`lane` means the engine is in `BattlePhase.LaneChoice`. Zeus's defense (Stormguard) and Apollo's offense (Power of the Sun) both stop here. Send `match.lane`. Both engine lanes are legal: `0` is defense, `1` is offense. The choice covers the whole lane, both seats.

`shield` negates the next positive damage instance, then is spent. `fireImmune` is Fire Immunity (Apollo, and any unit that has it). `halvePhysical` is Heracles's Nemean Lion Armor. `halveAllDamage` is Athena's Aegis. `interceptArmed` is Achilles's Over My Dead Body, armed and not yet spent. `hunterMasterId` is set only on an Artemis Hunter (`cardId` `GR20H`, `classTag` `Summon`) and is Artemis's `unitId`. It is omitted on every other unit. Hunters are ordinary units. `classTag` stays `Summon`; `tier` stays `mortal` because the engine category has no summon bucket.

`laneEffects` lists active lane auras. `kind` is `burn`, `lightningImmunity`, `floodPlayer`, or `floodOpponent`. `engineLane` is `0` or `1`. A burn's `remaining` is how many round starts are left. A lightning aura's `expiresAfterRound` is the last round it covers, and `remaining` is `0`. A flood damages only the row of the seat that does not control it, on `engineLane`. `remaining` is how many round starts are left. `floodPlayer` means that row belongs to the seat reading this view. `floodOpponent` means it belongs to the other seat. The same flood is `floodOpponent` for the controller and `floodPlayer` for the victim. Seat `a` is the engine player and seat `b` is the engine opponent, so a flood controlled by seat `a` lands on seat `b`. `banishedUnitIds` are units Hades or Close the Gates removed from the board and from the fallen list. They are not in `units`, they are not legal resurrection targets, and they do not come back.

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
| `match.lane` | `{ "engineLane": 0 }` | Answer a lane-choice prompt. `engineLane` is `0` or `1`. |
| `match.discard` | `{ "index": 0 }` | Discard that index from the mortal-hand prompt. |
| `match.skip` | `{}` | Skip a death-choice prompt. |
| `match.pass` | `{}` | Spend the round's card without playing. Legal in `ready`. |
| `match.forfeit` | `{}` | The other seat wins immediately. Reason `forfeit`. Legal even during mulligan. |
| `match.concede` | `{}` | Same as forfeit, with reason `concede`. Legal even when it is not your turn. |
| `match.leave` | `{}` | Same as forfeit, with reason `leave`. During the rematch window it declines instead of starting a loss. |
| `match.rematch` | `{}` | Accept a rematch. Only after `match.game_over`, while `rematchMatchId` is set. |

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
    "a": { "playerId": "…", "displayName": "Aria", "name": "Aria" },
    "b": { "playerId": "…", "displayName": "Bryn", "name": "Bryn" }
  }
}
```

`checkpoints` are the engine glory rounds (`4`, `7`, `10`) that fall on or before `roundLimit`. Default `roundLimit` is 6, so a match ends when round 6 closes. Glory is awarded by the engine at each checkpoint. The outcome is `a`, `b`, or `draw`.

`match.state` and `match.prompt` repeat the view. `match.prompt` is the signal to act. Treat `awaitingYou` as the only permission to send a match command. A reconnect may deliver an extra `match.prompt` whose `seq` equals the current sequence and is not a new log entry. Dedupe by `seq`, and still act if `awaitingYou` is true and you have not answered that prompt.

Public events, in the order the engine produced them:

| Type | Payload |
| --- | --- |
| `match.mulligan_resolved` | `{ "seat", "name", "swapped" }` |
| `match.turn_started` | `{ "seat", "name", "round" }` |
| `match.turn_ended` | `{ "seat", "name", "reason" }` where reason is `played`, `passed`, `targeted`, `finished`, or similar |
| `match.card_played` | `{ "seat", "playerName", "cardId", "name", "tier", "lane", "slot", "unitId", "energy", "power", "mode" }` |
| `match.unit_moved` | `{ "unitId", "cardId", "fromLane", "fromSlot", "toLane", "toSlot" }` |
| `match.combat_resolved` | `{ "unitId", "cardId", "damage", "defeated", "remainingPower" }` |
| `match.ability_triggered` | `{ "seat", "name", "cardId", "ability", "detail" }` |
| `match.round_advanced` | `{ "fromRound", "toRound", "gloryA", "gloryB", "matchEnded" }` |
| `match.game_over` | `{ "outcome", "winnerSeat", "winnerName", "reason", "gloryA", "gloryB", "nameA", "nameB" }` |
| `match.opponent_disconnected` | `{ "seat", "name", "graceSeconds" }` |
| `match.opponent_reconnected` | `{ "seat", "name" }` |

`match.card_played.mode` is the lane that was played (`offense` or `defense`). `match.card_played.name` is the card. `playerName` on that event, and `name` on the other seat events, is the guest display name. `match.ability_triggered.ability` is the engine ability name (`Strike`, `Escort`, `Guard`, `Summon`, `Boost`, `Forecast`, …). Greek notices use the same event. `ability` is the notice kind: `Duel`, `Burn`, `HunterSpawn`, `HunterStrike`, `Banish`, `LaneLightning`, `ShieldRemoved`, `Intercept`, `Destroy`, `DispelPositive`, `DispelNegative`, `ArtemisLane`, or `PowerReduced`. `detail` is `source=<unitId> target=<unitId> lane=<engineLane> amount=<n> detail=<text>`, omitting any piece the notice did not set. `cardId` is the source unit's card when that unit can still be found. Burn ticks and hunter hits are also `match.combat_resolved` events: `damage` is the amount that got through, and `remainingPower` is the target's power after the hit. `match.game_over.reason` is `rounds`, `forfeit`, `concede`, `leave`, `disconnect`, or `timeout`. `winnerSeat` and `winnerName` are null on a draw. `outcome` is `a`, `b`, or `draw`. `nameA` and `nameB` are the two guest names.

Every seat view (`match.started`, `match.state`, `match.prompt`, and the resume snapshot) includes `yourName` and `opponentName`. `match.started.seats.a.name` and `seats.b.name` are the same strings.

## Rematch

After `match.game_over` the server frees both seats immediately, so `queue.join` works again, and opens a rematch window of `rematchWindowSeconds` (default 60). `session.welcome.rematchMatchId` is that finished match id until the window closes.

`match.rematch` accepts. The first accept returns `{ "accepted": true, "waiting": true, "matchId", "expiresAt" }`. Both sockets receive `match.rematch_requested` (no `seq`):

```json
{ "matchId": "…", "seat": "a", "playerId": "…", "displayName": "Aria", "name": "Aria", "expiresAt": "2026-12-07T16:40:00.0000000+00:00" }
```

When the second player also sends `match.rematch` before `expiresAt`, the server deals a new match: new `matchId`, new seed, same two players and the same mode. The second result is `{ "accepted": true, "waiting": false, "matched": true, "matchId", "previousMatchId" }`. Both then receive `queue.matched` or `room.started` with `rematch: true` and `previousMatchId`, then a normal `match.started`.

If the other player sends `match.leave` or `match.concede`, queues, or disconnects during the window, both sockets receive `match.rematch_declined` (no `seq`):

```json
{ "matchId": "…", "reason": "left", "seat": "b", "playerId": "…", "displayName": "Bryn", "name": "Bryn" }
```

`reason` is `left`, `concede`, `queued`, or `disconnected`.

If the window ends without two accepts, both sockets receive `match.rematch_timeout` (no `seq`):

```json
{ "matchId": "…", "reason": "timeout" }
```

A later `match.rematch` is `WRONG_PHASE`. These three events are not part of the match log and have no `seq`.

## Quit

`match.leave` and `match.concede` during a live match end it at once. The quitter loses. `match.game_over.reason` is `leave` or `concede`, and `winnerSeat` is the other seat. Both seats are free as soon as that event is produced, so either player can `queue.join` or `match.rematch` without waiting for the other. `match.forfeit` is the same shape with reason `forfeit`.

One card per seat per round. After both seats have acted the server advances the round itself. Passing spends the card. If the turn timer fires, the server mulligans an empty selection, passes a ready prompt, takes the first legal target, finishes when that is legal, or forfeits when nothing is legal. `turnTimeoutSeconds` and `mulliganTimeoutSeconds` of 0 disable those clocks.

## Reconnect and resume

Closing the socket during a match starts a grace timer (`disconnectGraceSeconds`, default 20). The opponent gets `match.opponent_disconnected`. Reconnect and `session.resume` before the timer ends. When it ends, the missing seat forfeits with reason `disconnect`.

Leaving the queue is immediate. Friend rooms that have not started are left immediately. A match that is still being played can be resumed until it ends. When it ends, `matchId` is cleared and `session.resume` returns `NOT_IN_MATCH`. The process keeps the finished actor for `matchRetentionSeconds` (default 600) and writes the public event log to the database. Play again with `match.rematch` or `queue.join`.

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
| `GET` | `/metrics` | Prometheus text. Counters also sit on the `Godwoven.Server` meter. Needs `Authorization: Bearer <Server:MetricsToken>` when that is set. Otherwise only loopback callers get it, and everyone else gets 403. Clients never call it. |
| `POST` | `/v1/auth/guest` | `{ "displayName", "deviceToken" }` → `{ "accessToken", "playerId", "displayName", "expiresAt", "deviceToken", "deviceTokenExpiresAt", "returning" }`. See [Guest login and returning players](#guest-login-and-returning-players). Rate limited per client address. |

Native Android and Windows builds send no `Origin` header, so CORS does not affect them. In Development, an empty `Cors:AllowedOrigins` allows any origin so a local browser build can call the guest endpoint. In every other environment an empty list allows no browser origin. List origins comma-separated, or `*` to allow all. A non-empty list also limits which browser origins may open `/ws`. Terminate TLS at a proxy. The process itself speaks HTTP.

## What the Unity client implements

- Guest login, then the WebSocket, then `session.ping` → `session.pong`.
- Queue and friend-room screens from the messages above.
- A board driven only by `match.started`, `match.state`, `match.prompt`, and the public events.
- Shield, Fire Immunity, the two halve auras, an armed intercept, Artemis Hunters (`GR20H` with `hunterMasterId`), a burn on a lane, lightning immunity on a lane, and a flood (`floodPlayer` on your row, `floodOpponent` on the other seat's row).
- When `phase` is `lane`, the player picks engine lane `0` or `1` with `match.lane`. A banished unit leaves the board and the fallen pile. Demigod has no widget.
- Commands from the local seat only when `awaitingYou` is true. `match.concede`, `match.leave`, `match.forfeit`, and `match.rematch` are the exceptions above.
- Show `yourName` and `opponentName` from the seat view. After `match.game_over`, offer rematch until `match.rematch_declined` or `match.rematch_timeout`.
- Reconnect: store the last applied `seq`, open a new socket with the same token, `session.resume` with that `afterSeq`, and dedupe.
- Show `payload.message` from errors. Do not infer a new board from a rejected command.

The server loads the authored card assets through `Yggdrasil.Catalog` into the same `CardRules` types. Collection, chests, and the meta profile stay on the client until a separate service exists. Message names, error codes, and payload DTOs live in `Yggdrasil.Protocol`. New wire messages are added there, not copied into this server.
