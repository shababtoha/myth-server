# Architecture

Godwoven's match server is an ASP.NET Core 8 process. One match is one loop. Sockets, timers, and matchmaking never touch a `BoardState` except by posting work onto that loop.

```
HTTP /health /ready /metrics /v1/auth/guest
        │
WebSocket GameGateway ── token bucket, size cap, heartbeats, command ids
        │
GameCoordinator ── players, queue, friend rooms, Elo, reconnect binding
        │
MatchActor (one channel per match) ── event log, per-seat projection, clocks
        │
GodwovenRulesSession ── the vendored BoardState
```

## Projects

| Project | Role |
| --- | --- |
| `src/Godwoven.Rules` | Compiles the vendored client engine. |
| `src/Godwoven.Protocol` | Envelope, message names, error codes. No ASP.NET. Shared with the CLI and tests, and the piece that can move into myth-shared. |
| `src/Godwoven.Server` | Host, auth, stores, matchmaking, rooms, actors, gateway, battle-catalog loader. |
| `src/Godwoven.Client` | WebSocket client plus a scripted seat for the battle catalog. |
| `tools/Godwoven.Cli` | Two local guests that play a match. |
| `tests/Godwoven.Server.Tests` | Unit tests and in-process WebSocket matches. |

## Rules sharing

The client repo (`shababtoha/myth`, Unity `6000.6.5f1`) keeps the match rules as plain C# under `Assets/Godwoven/Runtime`. Its `dotnet test` project already compiles that folder, minus presentation files, with tiny Unity stubs and no editor. This server vendors that same slice at `vendor/godwoven`, pinned in `vendor/godwoven/PIN` to myth commit `fe8c584b1a0aa620d26e425a1716a4c7ab7d1ebd`.

A git submodule of myth would have required CI to hold a token for the private Unity repo and would have checked out art. There is no published package. Vendoring the headless slice keeps `dotnet test` and the Docker build self-contained. `scripts/sync-rules.ps1` (and `sync-rules.sh`) copies a newer myth checkout using the client's own compile-remove list, copies the battle catalog and card assets, and rewrites `PIN`. The rules sources and the protocol contracts are the pieces intended to move into myth-shared (`netstandard2.1`, no UnityEngine) and come back as a submodule plus a `ProjectReference`. That move is not done here. `Godwoven.Protocol` stays free of ASP.NET so the contracts can leave as one assembly.

`GodwovenRulesSession` is the only type that calls `BoardState`. The match actor depends on the snapshot and the fact list, not on engine fields. `BattleLibrary` reads `vendor/godwoven/content` (the Unity `BattleCardCatalog` plus `Cards/**/*.asset`) and builds one `CardRules` list per faction. Each match gives the two seats two of those factions, with an opening hand of 10. Grain Farmer, King Agamemnon, Loki, and Legionary stay out, matching the client. A card whose `CreateRules()` throws is omitted and logged, and its ability is not invented. The meta systems (collection, chests) stay client-side.

Seats: engine "player" is protocol seat `a`, engine "opponent" is seat `b`. The actor calls `BeginOpponentTurn` only inside the rules session, before it builds a snapshot, so a view already shows the seat that may act.

## Authority and isolation

`MatchActor` owns a `Channel` with a single reader. `BoardState` is used only on that reader. Timers and socket handlers enqueue delegates. Two matches share nothing mutable. The coordinator's dictionaries sit behind one lock and do not call back into an actor while holding it. When a match ends, a background task waits on `MatchActor.Ended`, applies ranked Elo, and drops the match after the retention window.

The event log stores public facts once and renders private views per seat at send time and again at resume time. Hands are not written into the public facts. The opening seed is kept on the server.

## Auth

`ITokenService` issues and validates HMAC JWTs (`sub`, `name`, issuer `godwoven`, audience `godwoven-client`). `POST /v1/auth/guest` creates a player id. The signing key comes from `Auth:SigningKey` or `Auth__SigningKey` and must be at least 32 bytes. `appsettings.Development.json` carries a dev key so a local `dotnet run` works. The process logs a warning when that dev key is in use. A real identity provider replaces `HmacTokenService` without touching matches.

## Realtime edge

`GameGateway` accepts `/ws`, limits frame size, rate-limits with a token bucket, and requires a token before any other command. One send loop owns the socket. The match actor and the coordinator write to an unbounded channel. Command ids are cached so a retried id does not play a card twice. Heartbeats are `session.ping` events. Any inbound command refreshes the idle clock.

`LiveSessions` remembers which connection is current. A new login closes the old socket with `session.bye` / `replaced`. Only the current connection's disconnect starts match grace. Grace forfeits through the same actor channel as a player forfeit.

## Process lifecycle

`/health` is liveness. `/ready` returns 503 once shutdown has started. A hosted service sets that flag, asks sockets to close, and waits `shutdownDrainSeconds`. Matchmaking's ranked sweep is another hosted service. Logs are the standard ASP.NET categories. Do not log tokens. `/metrics` writes Prometheus text from the same counters as the `Godwoven.Server` `Meter`.

## Configuration

`appsettings.json` and the `Auth` and `Server` sections bind to `AuthOptions` and `ServerOptions`. Environment variables use `__`, for example `Server__TurnTimeoutSeconds` and `Auth__SigningKey`. A turn or mulligan timeout of 0 disables that clock. The disconnect grace of 0 forfeits immediately.

## Scaling

State today is in memory behind `IPlayerRepository`, `IMatchmaker`, `IRoomBook`, and the match actor. One process can run many matches because they do not share boards.

More than one process needs three changes, and the interfaces are the seam:

1. A shared player, queue, and room store (Redis or similar) so two gateways see the same queue and the same room code.
2. A match lease so each match actor lives on exactly one process. The gateway that holds the sockets either is that process (sticky sessions keyed by `matchId`) or forwards commands over a bus to the process that owns the actor.
3. A replay log in that store so a client can resume against any gateway. The projection code stays the same. The seed and both hands stay server-side.

Until those exist, run one replica. Sticky sessions alone are not enough, because a queue join on replica A cannot see a waiter on replica B.

## Tests

Unit tests cover casual and ranked pairing, friend rooms, JWT round-trip, the token bucket, and a scripted rules match that plays a strike, Escort's lane change, and a game over. Integration tests host the real pipeline in `WebApplicationFactory`, open two WebSockets, and play a queued match and a friend-room match through to `match.game_over`. They also reject a play during mulligan and resume a seat after the socket is dropped.
