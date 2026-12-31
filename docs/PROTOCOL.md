# Godwoven protocol

Version **3**. Transport is a WebSocket of UTF-8 JSON text frames. The server is authoritative: a client sends intents, and the server answers with results and a sequenced event log. A client never sends board state, and the server never applies a client's claim about power, energy, lanes, or glory.

The shared C# shapes live in `Yggdrasil.Protocol` (`external/yggdrasil`). This document is the contract a Unity client can implement against. Read a payload with `Envelope.ReadPayload<T>()`.

## Envelope

Every frame is one JSON object:

| Field | Type | When |
| --- | --- | --- |
| `v` | number | Always `3`. A command with any other value gets `UNSUPPORTED_VERSION` (its message asks the player to update the app), then `session.bye` with reason `unsupported-version`, and the socket closes. Version 2 added the [patron pick](#patron-pick) and version 3 [decks](#decks): the Divine Favour pantheon is the deck's Gods, and every match is played with a 15-card deck. Every server envelope carries `v: 3`. |
| `kind` | string | `command` (client to server), `result`, `event`, or `error`. |
| `type` | string | Message name, for example `match.play`. |
| `id` | string | Required on commands. Results and errors copy it. Events omit it. |
| `seq` | number | Present on match events. Monotonic per match, starting at 1. Shared by both seats. |
| `matchId` | string | Present once a command or event belongs to a match. |
| `payload` | object | Type-specific body. Null fields are omitted. |

```json
{ "v": 3, "kind": "command", "type": "match.play", "id": "8f1c", "payload": { "cardId": "RM01", "lane": "offense", "index": 0 } }
```

```json
{ "v": 3, "kind": "result", "type": "match.play", "id": "8f1c", "matchId": "ab12", "payload": { "accepted": true } }
```

```json
{ "v": 3, "kind": "event", "type": "match.card_played", "seq": 11, "matchId": "ab12", "payload": { "seat": "a", "cardId": "RM01" } }
```

```json
{ "v": 3, "kind": "error", "type": "error", "id": "8f1c", "payload": { "code": "NOT_YOUR_TURN", "message": "It is not your turn." } }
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
| `UNSUPPORTED_VERSION` | `v` is not 3. |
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
| `DECK_INVALID` | The deck breaks a deck rule. `message` is the rule, ready to show, such as "Too many Gods: at most 2 besides the patrons (this deck has 3).". |
| `DECK_NOT_FOUND` | You have no saved deck with that id. |
| `DECK_LIMIT` | You already keep the most decks allowed (`rules.maxDecks`). |
| `CARD_NOT_OWNED` | The deck holds a card you don't own. Not sent yet: every card is owned until there is a collection. |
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
  "returning": true,
  "account": "guest"
}
```

- `accessToken` opens `/ws`. It lasts `tokenLifetimeHours` (default 24). Do not store it as the identity.
- `deviceToken` is the identity. Store it on the device (`PlayerPrefs` is fine; it is not a password and opens no socket). It lasts `deviceTokenLifetimeDays` (default 365). Every login returns a fresh one. Replace the stored copy each time, which keeps an active player from ever expiring.
- `returning` is `true` when the login used a device token.
- `account` is `google` when the player has linked a Google account (see [Google sign-in](#google-sign-in)), and `guest` otherwise.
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
  "protocol": 2,
  "heartbeatSeconds": 10,
  "matchId": null,
  "rematchMatchId": null,
  "roomCode": null,
  "queued": null
}
```

`matchId` is set while this player is in a match that has not ended. `rematchMatchId` is the finished match id during the 60 second rematch window, and null otherwise. `queued` is `casual` or `ranked` when they are waiting. `roomCode` is set when they are in a friend room that has not started.

Inbound frames are capped at `maxMessageBytes` (default 16384). The default token bucket is 60 burst and 30 messages per second.

## Google sign-in

Players can sign in with Google on Windows and Android with no Google SDK in the game. The game opens Google's page in the system browser, the server talks to Google, and the browser hands a one-time ticket back to the game that started the sign-in. Guest play stays: Google is optional.

### What it does to accounts

- A guest who signs in with Google keeps their account. The Google account is **linked** to it: same `playerId`, display name, rating, saved decks and match history.
- Signing in with that Google account on another device, or after reinstalling, returns the same account.
- A player has at most one Google account, and a Google account belongs to at most one player. Accounts are never merged.
- **The Google account already belongs to another player.** If this device plays as a guest that has no Google account, the server refuses with HTTP 409 `GOOGLE_IN_USE` and the other account's display name, and changes nothing. Show "This Google account is already used by `<accountName>`. Switch to it? Your guest account `<current name>` can't be recovered after you switch." On **Switch**, call `finish` again with `"switchAccount": true`. On **Cancel**, stay as the guest. If this device's account already has its own Google account, nothing would be lost, so the switch happens without asking.

### Flow

1. `POST /v1/auth/google/start` `{ "returnUrl": "…" }` → HTTP 200:

   ```json
   { "loginId": "…", "secret": "…", "url": "https://accounts.google.com/o/oauth2/v2/auth?…", "expiresAt": "2026-12-31T16:10:00.0000000+00:00" }
   ```

   Keep `secret` in memory only. It never appears in any URL, and only the game that started the sign-in has it. The sign-in lasts 10 minutes.

   `returnUrl` is where the browser comes back to the game:
   - Windows: a loopback listener the game opened, `http://127.0.0.1:<port>/<path>` (or `localhost`). Serve a short "You can return to Godwoven" page on it.
   - Android: the app's deep link, `godwoven://<path>` (the scheme is the server's `Auth:Google:AppScheme`, default `godwoven`). Read it with `Application.deepLinkActivated` / `Application.absoluteURL`.

   Anything else gets HTTP 400 `PAYLOAD_INVALID`.

2. Open `url` with `Application.OpenURL`. The player picks a Google account. Google sends the browser to the server (`/v1/auth/google/callback`), the server checks the Google account, and then redirects the browser to `returnUrl` with these query parameters added:
   - `loginId` and `ticket`: success.
   - `loginId` and `error=cancelled`: the player closed or refused Google's page.
   - `loginId` and `error=failed`: Google's answer couldn't be checked. Try again.

   An expired or unknown sign-in shows a plain page in the browser asking the player to go back to the game and try again.

3. `POST /v1/auth/google/finish`:

   ```json
   { "loginId": "…", "secret": "…", "ticket": "…", "deviceToken": "<stored, if any>", "displayName": "<optional>", "switchAccount": false }
   ```

   → HTTP 200, the guest login answer plus `account` and `result`:

   ```json
   {
     "accessToken": "<jwt>", "playerId": "8f0c…", "displayName": "Aria", "expiresAt": "…",
     "deviceToken": "<jwt>", "deviceTokenExpiresAt": "…", "returning": true,
     "account": "google", "result": "linked"
   }
   ```

   | `result` | Meaning |
   | --- | --- |
   | `linked` | The device's guest account is now linked to this Google account. Same `playerId`. |
   | `signed_in` | The Google account's player, on a device that had no account or already played as it. |
   | `switched` | The device had another account and now plays as the Google account's player. |
   | `created` | A new player linked to this Google account: the device had no account, or its account already had a different Google account. |

   `displayName` is used only for `linked` (it renames the device's own account, as in the guest login) and `created` (the new player's name). For `signed_in` and `switched` it is ignored: an existing account keeps its name. A new player without one is named `Wanderer` and four digits, such as `Wanderer4821`, which meets the display name rules. Ask such a player to choose a public name. The server asks Google only for `openid`, so it never receives the person's name, email or picture, and never shows them to other players. Check `displayName` in the answer rather than assuming the one sent. `returning` is false only for `created`.

   A sign-in is used once: after a 200, its `loginId`, `secret` and `ticket` stop working. After `GOOGLE_IN_USE` it stays open, so `finish` can be sent again with `switchAccount: true` until it expires.

4. Store the new `deviceToken`, replacing the old one, and keep using `POST /v1/auth/guest` with it on later launches exactly as before. That answer now also has `account`: `guest` or `google`, so the game knows whether to offer "Link Google account".

`POST /v1/auth/google/status` `{ "loginId", "secret" }` → `{ "state": "waiting" | "ready" | "cancelled" | "failed" }`. It never returns the ticket. Use it while waiting: `ready` with no ticket after a few seconds means the sign-in was finished in another browser or on another device; tell the player to finish it on this device and start again. `cancelled` and `failed` match the redirect errors.

### Errors

All are HTTP errors with `{ "code", "message" }`, not WebSocket errors.

| HTTP | `code` | When |
| --- | --- | --- |
| 503 | `GOOGLE_OFF` | Google sign-in is off on this server: no Google client, or no public `https` origin to return to. Hide the Google button when `GET /` has `"google": false`. |
| 400 | `PAYLOAD_INVALID` | Missing fields or a `returnUrl` that is not allowed. |
| 404 | `LOGIN_NOT_FOUND` | Unknown, expired or used sign-in, or a wrong `secret`. Start again. |
| 401 | `TICKET_INVALID` | The ticket doesn't match, or the browser step hasn't finished. |
| 409 | `GOOGLE_IN_USE` | See above. The body also has `accountName`. |
| 401 | `DEVICE_TOKEN` | The `deviceToken` sent is not valid. Send `finish` again without it. |
| 400 | `DISPLAY_NAME` | The `displayName` sent breaks the name rules (checked even when it would be ignored). |
| 429 | `RATE_LIMITED` | Too many `start` calls from one address (same limit as the guest login). |

### Forwarded links

`url` is safe to leak. Someone who starts a sign-in and sends its `url` to another person gets nothing: that person's browser returns to *their own* device's `returnUrl`, so the ticket never reaches the person who started the sign-in, and the ticket is useless without the `secret`, which never leaves the starting game.

### Signing out and the socket

- There is no sign-out call: tokens are not stored on the server. To sign out, close the socket, delete the stored `deviceToken` and `accessToken`, and return to the first-launch screen (type a name to play as a new guest, or sign in with Google). Signing out of a Google account loses nothing: signing in again returns it. Warn before signing out a guest with no Google account, because that account can't be recovered.
- The socket uses `accessToken` exactly as with the guest login (`session.hello`). After `linked`, the player id is unchanged, so the open socket can stay. After `signed_in`, `switched` or `created` with a different `playerId`, close the socket and connect again with the new `accessToken`. Offer sign-in only outside a match.

## Matchmaking

`queue.join` payload `{ "mode": "casual", "faction": "GREEK" }`. `mode` is `casual`, `ranked`, or `ai` (see [Against the AI](#against-the-ai)). Any other mode is treated as casual. `faction` is optional: `GREEK`, `NORSE`, or `ROMAN`, in any case. Leave it out for a random faction. Any other value is `PAYLOAD_INVALID`.

Result while waiting:

```json
{ "queued": true, "mode": "casual" }
```

Result when this command completed the pair:

```json
{ "queued": false, "matched": true, "matchId": "…", "mode": "casual" }
```

The pairing first opens the blind [patron pick](#patron-pick): each person gets `match.v3.pick`. When both picks are in, or the pick time runs out, both seats receive `queue.matched` (no `seq`):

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

`room.create` and `room.join` also take the optional `faction`, as `queue.join` does. `room.join` payload `{ "code": "K7QMP2", "faction": "NORSE" }`. The guest receives the same room object as the result. The host receives `room.updated` with the same shape.

`room.leave` returns `{ "left": true }`. A guest leaving sends the host `room.updated` with `guest: null`. The host leaving closes the room and sends the guest `room.updated` `{ "closed": true, "code": "K7QMP2" }`.

`room.start` is host-only and requires a guest. Both sockets then receive `room.started`, which has the same payload shape as `queue.matched` with `"mode": "private"`. The host is seat `a`. The result is `{ "matchId", "mode": "private" }`. Friend matches do not change Elo.

Disconnecting before the match starts leaves the room the same way `room.leave` does.

## Decks

Players keep several decks on the server. A deck is a name, the two patron Gods (one per lane) and `deckSize` (15) card ids of the patrons' faction: Humans, Heroes and Gods other than the patrons. The deck's Humans and Heroes are the draw pile, and the opening hand is drawn from them at random. Its Gods are never drawn: they are the only Gods Divine Favour can give, and a deck with no other Gods gets no Favour. The limits come from the rules package (`MythicDeckRules`) and may change after balance passes, so read them from `rules` instead of hard-coding them. Decks are private: no message tells another player anything about your decks.

All four are commands with a result, sent at any time, also during a match.

`deck.list` `{}` →

```json
{
  "decks": [
    {
      "id": "3f0c…", "name": "Storm", "faction": "GREEK",
      "offense": "GR17", "defense": "GR15",
      "cards": ["GR16", "GR18", "GR06", "…"],
      "counts": { "gods": 2, "heroes": 4, "humans": 9 },
      "valid": true,
      "updatedAt": "2026-12-25T11:20:00.0000000+00:00"
    }
  ],
  "rules": {
    "deckSize": 15, "minGods": 0, "maxGods": 2, "maxHeroes": 5, "maxHumans": 10, "minMortals": 5,
    "humanCopies": 2, "heroCopies": 1, "godCopies": 1, "openingHand": 5,
    "maxDecks": 12, "maxNameLength": 32
  }
}
```

Decks are oldest first. `maxGods`, `maxHeroes` and `maxHumans` are absent when that limit is off; `maxGods` counts Gods besides the two patrons, and `minGods` is the fewest such Gods a deck needs (0: no minimum). `minMortals` is the fewest Humans and Heroes together. `valid` is false, with the reason in `problem`, while a deck is unfinished or when it no longer meets the current rules. Only a valid deck can be brought to a match; picking any other gets `DECK_INVALID` with the same reason.

`deck.save` `{ "id"?, "name", "faction"?, "offense"?, "defense"?, "cards" }` → `{ "deck": { … } }`. Without `id` it makes a new deck; with one it replaces that deck (edit). An unfinished deck can be saved: patrons may be left out, and the cards need not meet the rules yet; the result shows `valid: false` and the `problem`. `faction` is needed only when no patron or card says it (an empty deck). Refused: `DECK_INVALID` for more than `deckSize` cards, an unknown card or token, or a patron that is not a God; `DECK_LIMIT`; `DECK_NOT_FOUND` for an id you don't have; `PAYLOAD_INVALID` for an empty name, a name over `maxNameLength` characters, a name with control characters, an unknown `faction`, or an empty deck with no `faction`. Names are trimmed.

`deck.rename` `{ "id", "name" }` → `{ "deck": { … } }`.

`deck.delete` `{ "id" }` → `{ "id", "deleted": true }`, or `DECK_NOT_FOUND`.

On a server with no database (`ConnectionStrings:Godwoven` empty) decks are kept in memory and are lost when the process restarts.

## Match (v3)

Matches run the v0.3 rules engine (`Yggdrasil.Rules.Mythic`, 60 cards plus Baldr): two lanes, best of 9, first to 5 round wins. The rules are in Yggdrasil's `Docs/MYTHIC-V03.md`. The wire DTOs are in `Yggdrasil.Protocol` (`MythicPayloads.cs`), and the server maps the engine with `MythicProtocol` from `Yggdrasil.Protocol.Mythic`.

Seats are `0` and `1` inside v3 payloads. Lifecycle messages (`queue.matched`, `room.started`, `match.game_over`, rematch) still say `"a"` and `"b"`. Seat `a` is `0`. Lane `0` is the Offense lane and lane `1` the Defense lane, for both seats. Stances are `"Offense"` and `"Defense"`. Every per-seat array of lane numbers, such as `laneScores`, is indexed `seat * 2 + lane`.

### Patron pick

Every match (queue, friend room, against the AI, and rematches) starts with a blind pick of two patron Gods per seat. The match does not exist yet: no `queue.matched`, `room.started`, `match.v3.started` or state is sent, and nothing about one seat's pick reaches the other, until both seats have picked or the time is up. The opponent's faction is not shown during the pick either.

1. Each person receives `match.v3.pick` (no `seq`; `matchId` is the id the match will have, the same id the `queue.join`, `room.start` or `match.rematch` result gave):

   ```json
   {
     "matchId": "…", "mode": "private", "yourSeat": "a", "seatIndex": 0,
     "faction": "GREEK",
     "gods": ["GR15", "GR16", "GR18", "GR17", "GR19", "GR20"],
     "starter": { "offense": "GR17", "defense": "GR15" },
     "seconds": 30, "deadline": "2026-12-24T12:00:30.0000000+00:00",
     "opponent": { "playerId": "…", "displayName": "Bryn", "name": "Bryn" },
     "rematch": false
   }
   ```

   `gods` are every God of your faction. `starter` is the pair you get if you don't pick in time: Greek Athena / Zeus, Norse Hel / Baldr, Roman Jupiter / Neptune (Offense / Defense). `current` is your own pick so far, if any; it appears when the pick is sent again after a reconnect or a resume.

2. Send `match.v3.patrons` with `V3PatronPicksPayload`:

   ```json
   { "offense": "GR19", "defense": "GR18" }
   ```

   `offense` goes in the Offense lane and `defense` in the Defense lane. Both must be different Gods of your faction. With only the two patrons you play your faction's fixed starter deck (15 cards, its Gods are the Favour pantheon). To bring a deck, send one of:

   ```json
   { "deckId": "3f0c…" }
   { "offense": "GR17", "defense": "GR15", "deck": ["GR16", "GR18", "GR06", "…"] }
   ```

   `deckId` is a saved deck; its patrons and cards are used, so send it on its own. `deck` is a deck list checked like `deck.save`. Either way the deck must be of your faction for this match (the faction from `queue.join`, `room.create` or `room.join`), so queue with the deck's faction. The deck is checked again here, because the rules may have changed since it was saved. `deckGods` is refused: the server works out the Divine Favour Gods from the deck. The result is `{ "accepted": true }`. You can send it again to change your pick until both seats have picked. Errors: `PAYLOAD_INVALID` (missing ids, not a God, the same God twice, another faction's God, `deckGods`, or `deckId` together with other fields, with the reason as `message`), `DECK_INVALID`, `DECK_NOT_FOUND`, `CARD_NOT_OWNED`, and `WRONG_PHASE` when no pick is open. After a reconnect, `current` in `match.v3.pick` shows your patrons and `deckId` your saved deck, if you picked with one.

   The opponent never sees your deck, its id or its cards. Their state shows your patrons once the match starts and how many cards you hold and have left to draw. Your `pantheonCount` and `favoursLeft` show as `-1` to them, so they can't count the Gods in your deck.

3. After each accepted pick both seats receive `match.v3.picked` (no `seq`). It says who has picked, never what:

   ```json
   { "matchId": "…", "seat": "a", "seatIndex": 0, "picked": [true, false] }
   ```

4. When both have picked, or after `patronPickSeconds` (default 30), the match starts as described in [Start](#start). A seat that had not picked gets its starter pair and starter deck, and `match.v3.started` marks it `"autoPicked": true`. The AI picks two random Gods of its faction at once.

While the pick is open, `match.v3.play`, `match.v3.choose` and `match.v3.pass` are `WRONG_PHASE`, and `queue.join`, `room.create` and `room.join` are `ALREADY_IN_MATCH`. `match.leave`, `match.concede` and `match.forfeit` cancel the pick for both seats, which then receive `match.v3.pick_cancelled` (no `seq`) and are free again:

```json
{ "matchId": "…", "reason": "left", "seat": "a" }
```

`reason` is `left`, `server_restart`, or `start_failed` (the server could not start the match after the pick; both players are free again). Dropping the socket does not cancel the pick: reconnect and `session.resume` (or reconnect with the token) and `match.v3.pick` is sent again, followed by `match.v3.picked` if the opponent has already picked (it still says only who has picked). If you are still away when the pick ends, the match starts with your starter pair and the usual disconnect grace.

### Start

After `queue.matched` or `room.started`, each seat receives, in order and with `seq`:

1. `match.v3.started`: the match header. It is the same for both seats except `yourSeat`.

   ```json
   {
     "matchId": "…", "mode": "private", "catalog": "mythic-v0.3-gods", "yourSeat": 0,
     "roundsToWin": 5, "maxRounds": 9, "playSeconds": 25,
     "seats": [
       { "index": 0, "seat": "a", "playerId": "…", "name": "Aria", "faction": "GREEK", "patrons": ["GR19", "GR18"], "autoPicked": false, "isAi": false },
       { "index": 1, "seat": "b", "playerId": "ai-random", "name": "Random AI", "faction": "NORSE", "patrons": ["NO19", "NO17"], "autoPicked": false, "isAi": true }
     ]
   }
   ```

2. `match.v3.state`: the full `V3StateView` for that seat. Your hand is listed; the other hand is only `handCount`. `seatToAct` says who must act, `choice` is the open choice (if any), and `legalPlays` lists every affordable card, lane and stance for you right now (empty when it is not your turn).

`patrons` are `[Offense lane, Defense lane]`. This is the first message that shows the other seat's faction and patrons.

Nothing else is needed before the first input. Each player uses the deck from the pick: a saved or sent deck, or else the faction's starter deck from the rules package (the balance team's 15 cards for the starter patrons), with the patrons from the pick.

Each seat in `V3StateView.seats` has `patrons` (same order), `pantheonCount` (the Gods of that seat's deck not yet given, kept aside face down), `favoursReceived` and `favoursLeft`; the other seat sees `pantheonCount` and `favoursLeft` as `-1`. There is no God reserve: a round loser gets a random God from its pantheon into hand (Divine Favour), and a deck with no Gods gets none. The `DivineFavour` event goes to both seats, but only its owner sees which God: for the other seat `cardId` and `cardIds` are left out, `cardInstanceId` is `-1` and `text` is the public line. `PatronPassive` events mark a patron's passive firing.

### Inputs

All three are commands. The result is `{ "accepted": true }` or an error. The board change arrives as `match.v3.resolved`, never in the result.

| Type | Payload | Notes |
| --- | --- | --- |
| `match.v3.play` | `{ "cardInstanceId": 12, "lane": 0, "stance": "Offense" }` | A hand card from `legalPlays`. The stance is always the lane's own: Offense in lane 0, Defense in lane 1. |
| `match.v3.choose` | `{ "picks": [57] }` | Answers `state.choice`: between `min` and `max` ids from `options`. |
| `match.v3.pass` | `{}` | Passes the rest of your round. |

Errors: `NOT_YOUR_TURN` when `seatToAct` is the other seat, `ILLEGAL_ACTION` (with the engine's reason as `message`) when the engine refuses, `PAYLOAD_INVALID` for a malformed play, `WRONG_PHASE` after the match ended. The retired v2 inputs (`match.play`, `match.mulligan`, `match.target`, …) return `UNKNOWN_TYPE`.

### Resolved

Every accepted input, from either seat and including choices, AI inputs and timeouts, produces one `match.v3.resolved` event to both seats:

```json
{ "actionIndex": 14, "events": [ { "index": 61, "kind": "CardPlayed", "seat": 0, "cardId": "RO07", "lane": 0, "text": "Aria played …" } ], "state": { } }
```

`events` are that input's engine events in resolution order, filtered for this seat: the other seat's draws and hands revealed only to them are left out. `state` is this seat's new `V3StateView`. Play the events as animation, then adopt `state`.

Use `actionIndex` (or `seq`) to tell inputs apart. Do not use `state.eventCount`: a choice that leads to another choice adds no events, so two `match.v3.resolved` in a row can carry the same `eventCount`.

### Play clock

The server owns the clock. Each human input has `turnTimeoutSeconds` (default 25). When it runs out, the server applies the engine's `TimeOut` for that seat and sends the result as a normal `match.v3.resolved` with a `TimedOut` event. The engine decides what a timeout means: it passes the turn, two in a row pass the round, and during a choice it takes the first allowed options.

After every input the server sends `match.v3.clock` (no `seq`, not in the resume log):

```json
{ "seatToAct": 0, "seconds": 25, "deadline": "2026-12-17T12:00:25.0000000+00:00", "actionIndex": 15 }
```

`seatToAct` is `-1` when no clock is running, for example while the AI is thinking. `deadline` is server time; count down from `seconds` locally rather than trusting the device clock.

In friend (`private`) matches the server waits a silent `friendTurnGraceMilliseconds` (default 2000) past the deadline before it times the seat out. The clock still shows the normal deadline, and a play, pick or pass that arrives in the grace counts as usual. Queue matches have no grace.

### Against the AI

`queue.join` with `{ "mode": "ai" }` starts a match at once against the server's random AI (`MythicRandomAI`): it plays a random legal, affordable card and random legal picks. You are seat `a`. The AI waits `aiThinkMilliseconds` (default 900) before each input so the client can show the previous one. It has no clock and never disconnects. `match.rematch` after an AI match starts a new one at once, because the AI always accepts. AI matches do not change Elo.

### End

When the engine ends the match, or a player quits or runs out of disconnect grace, both seats get `match.game_over`:

```json
{ "outcome": "a", "winnerSeat": "a", "winnerName": "Aria", "reason": "rounds", "gloryA": 5, "gloryB": 3, "nameA": "Aria", "nameB": "Random AI" }
```

`outcome` is `a`, `b`, or `draw`. `reason` is `rounds` (the engine finished it), `concede`, `leave`, `forfeit`, `disconnect`, or `server_restart`.

`server_restart` means the server is shutting down, for example for a deploy. The match ends as a draw with no Elo change. Matches live only in the server's memory and are never resumed or replayed by a new process, so a deploy with new rules cannot carry an old match over; open pick phases get `match.v3.pick_cancelled` with the same reason. `gloryA` and `gloryB` are round wins.

Other match-log events keep their v2 names: `match.opponent_disconnected` and `match.opponent_reconnected`.

## Rematch

After `match.game_over` the server frees both seats immediately, so `queue.join` works again, and opens a rematch window of `rematchWindowSeconds` (default 60). `session.welcome.rematchMatchId` is that finished match id until the window closes.

`match.rematch` accepts. The first accept returns `{ "accepted": true, "waiting": true, "matchId", "expiresAt" }`. Both sockets receive `match.rematch_requested` (no `seq`):

```json
{ "matchId": "…", "seat": "a", "playerId": "…", "displayName": "Aria", "name": "Aria", "expiresAt": "2026-12-07T16:40:00.0000000+00:00" }
```

When the second player also sends `match.rematch` before `expiresAt`, the server deals a new match: new `matchId`, new seed, same two players and the same mode. The second result is `{ "accepted": true, "waiting": false, "matched": true, "matchId", "previousMatchId" }`. Both then receive `queue.matched` or `room.started` with `rematch: true` and `previousMatchId`, then a normal `match.v3.started` and `match.v3.state`. A rematch opens a new [patron pick](#patron-pick) first. Each player keeps the faction from their last `queue.join`, `room.create` or `room.join`.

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

The play clock is in [Play clock](#play-clock). `turnTimeoutSeconds` of 0 disables it.

## Reconnect and resume

Closing the socket during a match starts a grace timer (`disconnectGraceSeconds`, default 20). The opponent gets `match.opponent_disconnected`. Reconnect and `session.resume` before the timer ends. When it ends, the missing seat forfeits with reason `disconnect`.

Leaving the queue is immediate. Friend rooms that have not started are left immediately. A match that is still being played can be resumed until it ends. When it ends, `matchId` is cleared and `session.resume` returns `NOT_IN_MATCH`. The process keeps the finished actor for `matchRetentionSeconds` (default 600) and writes the public event log to the database. Play again with `match.rematch` or `queue.join`.

`session.resume` payload `{ "afterSeq": 12 }`. Result:

```json
{
  "matchId": "…",
  "yourSeat": "a",
  "seatIndex": 0,
  "currentSeq": 40,
  "info": { },
  "state": { },
  "clock": { "seatToAct": 1, "seconds": 25, "deadline": "…", "actionIndex": 17 },
  "events": [
    { "v": 3, "kind": "event", "type": "match.v3.resolved", "seq": 13, "matchId": "…", "payload": { } }
  ]
}
```

`info` is the `match.v3.started` header. `state` is your current `V3StateView`, and the socket also receives it as a `match.v3.state` event with `seq` equal to `currentSeq`. `events` are your projection of every log entry with `seq > afterSeq`, for catching up on animation; `state` already includes their effect. A socket that reconnects with a token while a match is live also gets `match.v3.state` and `match.v3.clock` straight away.

During a patron pick the result has `matchId`, `yourSeat`, `seatIndex` and `pick` (the `match.v3.pick` payload) instead of `info`, `state`, `clock` and `events`, and the socket also receives `match.v3.pick` again.

The database's match event log (`match_events`) records every input with its events unfiltered, including which God each Divine Favour gave. It is private: no endpoint serves it, and it must not be shared with players.

Welcome's `matchId` tells the client that a resume is required. Until resume, the new socket is subscribed for future events, and anything that happened while the player was away is only in the resume list.

## HTTP

| Method | Path | Body |
| --- | --- | --- |
| `GET` | `/` | `{ "service": "godwoven", "protocol": 3, "websocket": "/ws", "google": true }`. `google` is true when Google sign-in is set up on this server. |
| `GET` | `/health` | `{ "status": "ok" }` |
| `GET` | `/ready` | `{ "status": "ready" }`, or 503 `{ "status": "draining" }` while shutting down |
| `GET` | `/metrics` | Prometheus text. Counters also sit on the `Godwoven.Server` meter. Needs `Authorization: Bearer <Server:MetricsToken>` when that is set. Otherwise only loopback callers get it, and everyone else gets 403. Clients never call it. |
| `POST` | `/v1/auth/guest` | `{ "displayName", "deviceToken" }` → `{ "accessToken", "playerId", "displayName", "expiresAt", "deviceToken", "deviceTokenExpiresAt", "returning" }`. See [Guest login and returning players](#guest-login-and-returning-players). Rate limited per client address. |
| `POST` | `/v1/auth/google/start` | `{ "returnUrl" }` → `{ "loginId", "secret", "url", "expiresAt" }`. See [Google sign-in](#google-sign-in). Rate limited per client address. |
| `GET` | `/v1/auth/google/callback` | Google sends the browser here. Clients never call it. |
| `POST` | `/v1/auth/google/status` | `{ "loginId", "secret" }` → `{ "state" }`. |
| `POST` | `/v1/auth/google/finish` | `{ "loginId", "secret", "ticket", "deviceToken", "displayName", "switchAccount" }` → the guest login answer plus `account` and `result`. |

Native Android and Windows builds send no `Origin` header, so CORS does not affect them. In Development, an empty `Cors:AllowedOrigins` allows any origin so a local browser build can call the guest endpoint. In every other environment an empty list allows no browser origin. List origins comma-separated, or `*` to allow all. A non-empty list also limits which browser origins may open `/ws`. Terminate TLS at a proxy. The process itself speaks HTTP.

## What a client needs

- Guest login, then the WebSocket, then `session.ping` → `session.pong`.
- Queue (`casual`, `ranked`, `ai`) and friend-room screens from the messages above, with an optional faction picker.
- A deck screen from `deck.list`, `deck.save`, `deck.rename` and `deck.delete`, with counters and limits from `rules`, and `problem` shown on decks that are no longer valid.
- A patron pick screen: on `match.v3.pick`, show the faction's Gods (or the player's decks of that faction) and a countdown to `deadline`, send `match.v3.patrons` with the patrons or a `deckId`, show `match.v3.picked`, and handle `match.v3.pick_cancelled`.
- A board driven only by `match.v3.state` and `match.v3.resolved`. Animate `resolved.events` in order, then adopt `resolved.state`.
- Inputs from the local seat only when `state.seatToAct` is your seat: `match.v3.choose` when `state.choice` is set, otherwise `match.v3.play` from `state.legalPlays` or `match.v3.pass`. `match.concede`, `match.leave`, `match.forfeit`, and `match.rematch` can be sent any time.
- A countdown from `match.v3.clock`.
- Names and factions from `match.v3.started`. After `match.game_over`, offer rematch until `match.rematch_declined` or `match.rematch_timeout`.
- Reconnect: store the last applied `seq`, open a new socket with the same token, `session.resume` with that `afterSeq`, adopt `state`, and dedupe by `seq`.
- Show `payload.message` from errors. Do not infer a new board from a rejected command.

Saved decks live on the server. Collection, chests, and the meta profile stay on the client until a separate service exists. Message names, error codes, and payload DTOs live in `Yggdrasil.Protocol`. `match.v3.started`, `match.v3.clock`, and the v3 resume result are defined in this server (`src/Godwoven.Server/Matches/V3Wire.cs`) until they move there.
