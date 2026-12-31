# Godwoven server

Authoritative multiplayer server for the Godwoven card game. Clients speak the WebSocket protocol in [docs/PROTOCOL.md](docs/PROTOCOL.md). The match rules and the wire contract come from the [Yggdrasil](https://github.com/shababtoha/yggdrasil) submodule at `external/yggdrasil`. Why that copy exists, and how a second process would share state, is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

The owner's tree for this repo is `E:\Godwoven - Server`. The Unity client is `E:\Godwoven`.

## Run locally

The rules come from a submodule, so a fresh clone does not build until it is fetched:

```powershell
git submodule update --init --recursive
```

Requires the .NET 8 SDK and Docker Desktop. Postgres stores guest accounts, ratings, saved decks, and finished-match history. Live boards stay in the match process.

Windows, from `E:\Godwoven - Server`:

```powershell
copy .env.example .env
docker compose up -d postgres
dotnet run --project src\Godwoven.Server
```

`dotnet run` uses the Development launch profile, which points `ConnectionStrings__Godwoven` at `localhost:5432` with the same user, password, and database as `.env.example`. If you change `.env`, set `ConnectionStrings__Godwoven` to match before starting the server. The process applies EF Core migrations on startup and waits for Postgres to accept connections.

macOS or Linux:

```bash
cp .env.example .env
docker compose up -d postgres
dotnet run --project src/Godwoven.Server
```

To apply migrations and exit:

```powershell
dotnet run --project src\Godwoven.Server -- --migrate
```

Leave `ConnectionStrings__Godwoven` empty and the server keeps players and history in memory. That path is what the fast unit tests use.

Development configuration listens on `http://localhost:8080` and signs guest tokens with the dev key in `src/Godwoven.Server/appsettings.Development.json`. The process logs a warning when that key is in use. Set a real key before anyone else can reach the port:

```powershell
$env:Auth__SigningKey = "replace-with-at-least-32-bytes-of-secret"
$env:ASPNETCORE_ENVIRONMENT = "Production"
dotnet run --project src\Godwoven.Server --urls http://localhost:8080
```

```bash
Auth__SigningKey="replace-with-at-least-32-bytes-of-secret" \
  ASPNETCORE_ENVIRONMENT=Production \
  dotnet run --project src/Godwoven.Server --urls http://localhost:8080
```

Docker, from the repo root. Compose starts Postgres, waits until it is healthy, then starts the server:

```bash
docker compose up --build
```

That publishes `http://localhost:8080` and the database on `localhost:5432`. Credentials come from `.env` or the defaults in `.env.example`. Override `Auth__SigningKey` when the port is not only yours. The database password in `.env.example` is a local default, not a production secret.

A public host is a different compose file. [docs/DEPLOY.md](docs/DEPLOY.md) covers the production image, the required signing key, Postgres, Caddy or nginx for `https` and `wss`, and backups. Android and Windows builds connect to `wss://<your-host>/ws`.

Smoke-test two players against a running server:

```powershell
dotnet run --project tools\Godwoven.Cli -- --url http://localhost:8080 --mode casual
dotnet run --project tools\Godwoven.Cli -- --url http://localhost:8080 --mode friend
```

```bash
dotnet run --project tools/Godwoven.Cli -- --url http://localhost:8080 --mode casual
dotnet run --project tools/Godwoven.Cli -- --url http://localhost:8080 --mode ranked
dotnet run --project tools/Godwoven.Cli -- --url http://localhost:8080 --mode friend
dotnet run --project tools/Godwoven.Cli -- --url http://localhost:8080 --mode session
```

The CLI logs in two guests, queues them or seats them in a private room, and plays the v3 match until `match.game_over`. `--mode ai` logs in one guest and plays the server's random AI. `--faction GREEK|NORSE|ROMAN` picks the faction.

## Tests

Unit tests keep using the in-memory stores. The integration tests start a throwaway Postgres 17 container with Testcontainers, apply migrations, and host the server, so nothing has to be installed besides Docker.

```powershell
dotnet test Godwoven.Server.sln -c Release
```

The compose end-to-end run builds the server image and a headless two-player client. It plays a named session (one full match, a rematch, then a quit and a fresh queue), then a casual match, a ranked match, and a friend-room match. The command exits non-zero if a match does not finish.

```powershell
.\scripts\e2e.ps1
```

```bash
./scripts/e2e.sh
```

GitHub Actions runs the test suite, the image build, and the compose end-to-end run.

## Configuration

`Auth` and `Server` in `appsettings.json`. Environment variables use a double underscore: `Server__TurnTimeoutSeconds`, `Server__DisconnectGraceSeconds`, `Auth__SigningKey`.

| Setting | Default | Effect |
| --- | --- | --- |
| `ConnectionStrings:Godwoven` | empty | Postgres connection string. Empty keeps players and match history in memory. |
| `Auth:SigningKey` | empty outside Development | HMAC secret, at least 32 bytes. |
| `Auth:Google:ClientId` / `ClientSecret` | empty | Google sign-in, off until both are set. The secret goes only in the host environment. See [DEPLOY.md](docs/DEPLOY.md#google-sign-in). |
| `Server:MaxMessageBytes` | 16384 | Largest accepted WebSocket frame. |
| `Server:RateLimitPerSecond` / `RateLimitBurst` | 30 / 60 | Per-connection token bucket. |
| `Server:HeartbeatIntervalSeconds` | 10 | How often the server sends `session.ping`. |
| `Server:HeartbeatTimeoutSeconds` | 30 | Silence after which the socket is closed. |
| `Server:DisconnectGraceSeconds` | 20 | How long a dropped match waits before a forfeit. `0` forfeits immediately. |
| `Server:TurnTimeoutSeconds` | 25 | Seconds per input before the server times the seat out. `0` disables the clock. |
| `Server:FriendTurnGraceMilliseconds` | 2000 | Silent extra time after each turn's deadline in friend matches. The clock shown to clients does not include it. |
| `Server:PatronPickSeconds` | 30 | Time to pick two patron Gods before each match. A seat that doesn't pick gets its faction's starter pair. `0` skips the pick and uses the starter pairs. |
| `Server:MaxDecksPerPlayer` | 12 | Saved decks (deck slots) each player may keep. |
| `Server:AiThinkMilliseconds` | 900 | The random AI's pause before each input. |
| `Server:MatchRetentionSeconds` | 600 | How long a finished match can still be resumed. |
| `Server:ShutdownDrainSeconds` | 8 | How long `/ready` stays failing while sockets close. |

`GET /health`, `GET /ready`, and `GET /metrics` are the process probes. `POST /v1/auth/guest` with `{ "displayName": "Aria" }` returns a guest token and a device token. Post the device token next time to come back as the same player. `POST /v1/auth/google/start`, `/status` and `/finish` sign in with Google (see [PROTOCOL.md](docs/PROTOCOL.md#google-sign-in)). `/metrics` needs `Server__MetricsToken` as a bearer token, or a loopback caller.

## Rules

Rules and protocol live in the `external/yggdrasil` submodule (`Yggdrasil.Rules` with the v0.3 `Mythic` engine, `Yggdrasil.Protocol`, and `Yggdrasil.Protocol.Mythic`). The pin is the commit recorded by the submodule. It moves to tag `v0.1.0` once that release exists. Clone with `git submodule update --init --recursive`.
