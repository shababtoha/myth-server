# Architecture

Godwoven's match server is an ASP.NET Core 8 process. One match is one loop. Sockets, timers, and matchmaking never touch a `BoardState` except by posting work onto that loop.

```
HTTP /health /ready /metrics /v1/auth/guest
        │
WebSocket GameGateway ── token bucket, size cap, heartbeats, command ids
        │
GameCoordinator ── players, queue, friend rooms, Elo, reconnect binding
        │
MatchActor (one channel per match) ── in-memory board, per-seat projection, clocks
        │
GodwovenRulesSession ── the vendored BoardState

Postgres (when ConnectionStrings:Godwoven is set)
        players, ratings, match rows, public event log
        written off the match loop by a batched journal
```

## Projects

| Project | Role |
| --- | --- |
| `external/yggdrasil` | `Yggdrasil.Rules`, `Yggdrasil.Protocol`, and `Yggdrasil.Catalog`. No ASP.NET and no UnityEngine. |
| `src/Godwoven.Persistence` | EF Core model, migrations, and the match journal. No rules engine and no ASP.NET. |
| `src/Godwoven.Server` | Host, auth, stores, matchmaking, rooms, actors, and the gateway. |
| `src/Godwoven.Client` | WebSocket client plus a scripted v3 seat for tests and the CLI. |
| `tools/Godwoven.Cli` | Two local guests that play a match. |
| `tests/Godwoven.Server.Tests` | Unit tests and in-process WebSocket matches. |

## Rules sharing

The rules, the wire DTOs, and the battle-card loader live in the [Yggdrasil](https://github.com/shababtoha/yggdrasil) submodule at `external/yggdrasil` (`Yggdrasil.Rules`, `Yggdrasil.Protocol`, `Yggdrasil.Catalog`, netstandard2.1, no UnityEngine). The server references those three projects. `Godwoven.Persistence` does not reference them. CI checks the submodule out with `submodules: recursive`. The submodule is pinned to yggdrasil `237311fededc88637ce386a2288a8537d17de3c7` on `main` (updated Greek abilities: lane choice, shield, burns, hunters, banish, and the deploy-interaction fixes). The submodule URL is public `https://github.com/shababtoha/yggdrasil.git`. It moves to tag `v0.1.0` once that tag exists.

`MatchActor` owns one `Yggdrasil.Rules.Mythic.MythicMatch` (the v0.3 engine) and is the only server type that calls it. Each seat gets the starter deck and default Gods of the faction it asked for, or a random faction. Every input goes through `MythicMatch.Apply`, and `MythicProtocol` renders the per-seat `match.v3.resolved` and `match.v3.state`. The journal stores the setup (seed, decks, Gods) and every input, so `MythicMatch.Replay` can rebuild any archived match. An AI seat is driven by `MythicRandomAI` from the same actor loop. The meta systems (collection, chests) stay client-side, so this server does not reference `Yggdrasil.Meta`.

Seats: engine "player" is protocol seat `a`, engine "opponent" is seat `b`. The actor calls `BeginOpponentTurn` only inside the rules session, before it builds a snapshot, so a view already shows the seat that may act.

## Authority and isolation

`MatchActor` owns a `Channel` with a single reader. `BoardState` is used only on that reader. Timers and socket handlers enqueue delegates. Two matches share nothing mutable. The coordinator's dictionaries sit behind one lock and do not call back into an actor while holding it. When a match ends, a background task waits on `MatchActor.Ended`, applies ranked Elo, writes the result, and drops the in-memory match after the retention window.

The in-memory event log stores public facts once and renders private views per seat at send time and again at resume time. Hands are not written into the public facts. The opening seed is kept on the server.

## Persistence

`ConnectionStrings:Godwoven` selects PostgreSQL. An empty string keeps `InMemoryPlayerRepository` and a journal that discards writes, which is what the unit tests and a database-free `dotnet run` use. On startup the host applies EF Core migrations, retrying while Postgres is still opening. `dotnet run -- --migrate` applies them and exits. `docker compose up` waits until the `postgres:17-alpine` healthcheck passes before it starts the server.

Players (guest id, display name, created time) and ranked ratings live in `players`. Each match row records the mode, both seats, the catalog, the factions, glory, the outcome, and the ratings before and after. `match_events` stores the public event log (`match.started` without either hand, plus card, combat, ability, and game-over facts) as jsonb, uniquely indexed by `(match_id, seq)`. That log is what a later replay or audit reads. Private `match.state` and `match.prompt` views stay in the actor.

The actor calls `IMatchJournal.Append`, which only enqueues. A background loop inserts batches so the game loop never waits on the database. Ranked Elo is calculated when the match ends, then the rating columns and the match result are enqueued the same way. Friend rooms and the matchmaking queue stay in memory behind `IRoomBook` and `IMatchmaker`.

## Auth

`ITokenService` issues and validates HMAC JWTs (`sub`, `name`, issuer `godwoven`, audience `godwoven-client`). `POST /v1/auth/guest` creates a player id, or with a device token returns the existing one. Device tokens are JWTs on the same key with a separate audience (`godwoven-device`), so one cannot open a socket and an access token cannot act as one. Nothing about them is stored, so they work with the in-memory store too. The endpoint is rate limited per client address with the ASP.NET Core rate limiter. `/metrics` needs `Server:MetricsToken` as a bearer token, or a loopback caller when that is empty. The signing key comes from `Auth:SigningKey` or `Auth__SigningKey` and must be at least 32 bytes. `appsettings.Development.json` carries a dev key so a local `dotnet run` works. The process logs a warning when that dev key is in use. A real identity provider replaces `HmacTokenService` without touching matches.

## Realtime edge

`GameGateway` accepts `/ws`, limits frame size, rate-limits with a token bucket, and requires a token before any other command. One send loop owns the socket. The match actor and the coordinator write to an `OutboundQueue`. They never wait on it. When more than `outboundQueueLimit` envelopes are waiting, the queue closes and the socket is aborted, so a stalled client cannot grow server memory. The client reconnects and resumes from the match log. Command ids are cached so a retried id does not play a card twice. Heartbeats are `session.ping` events. Any inbound command refreshes the idle clock.

`LiveSessions` remembers which connection is current. A new login closes the old socket with `session.bye` / `replaced`. Only the current connection's disconnect starts match grace. Grace forfeits through the same actor channel as a player forfeit.

## Process lifecycle

`/health` is liveness. `/ready` returns 503 once shutdown has started. A hosted service sets that flag, asks sockets to close, and waits `shutdownDrainSeconds`. Matchmaking's ranked sweep is another hosted service. Logs are the standard ASP.NET categories. Do not log tokens. `/metrics` writes Prometheus text from the same counters as the `Godwoven.Server` `Meter`.

## Configuration

`appsettings.json` and the `Auth` and `Server` sections bind to `AuthOptions` and `ServerOptions`. Environment variables use `__`, for example `Server__TurnTimeoutSeconds` and `Auth__SigningKey`. A turn timeout of 0 disables the play clock. The disconnect grace of 0 forfeits immediately.

## Scaling

Players, ratings, finished matches, and the public event log are in Postgres. The queue, friend rooms, and the live board are still in this process. One process can run many matches because they do not share boards.

More than one process still needs two changes:

1. A shared queue and room store so two gateways see the same waiter and the same room code. `IMatchmaker` and `IRoomBook` are that seam.
2. A match lease so each live actor lives on exactly one process. The gateway that holds the sockets either is that process or forwards commands to the process that owns the actor. Resume of a live match reads the in-memory log on that process. The Postgres log is the record of a finished match.

Until those exist, run one replica. Sticky sessions alone are not enough, because a queue join on replica A cannot see a waiter on replica B.

## Tests

Unit tests cover casual and ranked pairing, friend rooms, JWT round-trip, the token bucket, and a scripted rules match. They force `Database:Disable` so they do not need Postgres.

Integration tests (`PostgresIntegrationTests`) start Postgres 17 with Testcontainers, migrate, and host the server in `WebApplicationFactory`. They cover guest auth, heartbeats, casual and ranked queues, queue cancel, friend rooms, a full match, rejected commands, rate and size limits, resume, turn timeout, shutdown during a match, twenty matches at once, and the rows written for accounts, ratings, and the event log.

`docker-compose.test.yml` runs the server image against Postgres and a headless client that plays casual, ranked, and friend matches over the network. `scripts/e2e.sh` and `scripts/e2e.ps1` are that command.
