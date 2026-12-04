# Godwoven server

Authoritative multiplayer server for the Godwoven card game. Clients speak the WebSocket protocol in [docs/PROTOCOL.md](docs/PROTOCOL.md). The match rules are the client's own C# engine, vendored from [shababtoha/myth](https://github.com/shababtoha/myth) and pinned in [vendor/godwoven/PIN](vendor/godwoven/PIN). Why that copy exists, and how a second process would share state, is in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

The owner's tree for this repo is `E:\Godwoven - Server`. The Unity client is `E:\Godwoven`.

## Run locally

Requires the .NET 8 SDK.

Windows, from `E:\Godwoven - Server`:

```powershell
dotnet run --project src\Godwoven.Server
```

macOS or Linux:

```bash
dotnet run --project src/Godwoven.Server
```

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

Docker, from the repo root:

```bash
docker compose up --build
```

That publishes `http://localhost:8080` and sets the dev signing key for the container. Override `Auth__SigningKey` in `docker-compose.yml` when the port is not only yours.

Smoke-test two players against a running server:

```powershell
dotnet run --project tools\Godwoven.Cli -- --url http://localhost:8080 --mode casual
dotnet run --project tools\Godwoven.Cli -- --url http://localhost:8080 --mode friend
```

```bash
dotnet run --project tools/Godwoven.Cli -- --url http://localhost:8080 --mode casual
dotnet run --project tools/Godwoven.Cli -- --url http://localhost:8080 --mode ranked
dotnet run --project tools/Godwoven.Cli -- --url http://localhost:8080 --mode friend
```

The CLI logs in two guests, queues them or seats them in a private room, and plays the starter Roman deck until `match.game_over`.

## Tests

```powershell
dotnet test Godwoven.Server.sln -c Release
```

GitHub Actions runs that command and builds the Docker image.

## Configuration

`Auth` and `Server` in `appsettings.json`. Environment variables use a double underscore: `Server__TurnTimeoutSeconds`, `Server__DisconnectGraceSeconds`, `Auth__SigningKey`.

| Setting | Default | Effect |
| --- | --- | --- |
| `Auth:SigningKey` | empty outside Development | HMAC secret, at least 32 bytes. |
| `Server:MaxMessageBytes` | 16384 | Largest accepted WebSocket frame. |
| `Server:RateLimitPerSecond` / `RateLimitBurst` | 30 / 60 | Per-connection token bucket. |
| `Server:HeartbeatIntervalSeconds` | 10 | How often the server sends `session.ping`. |
| `Server:HeartbeatTimeoutSeconds` | 30 | Silence after which the socket is closed. |
| `Server:DisconnectGraceSeconds` | 20 | How long a dropped match waits before a forfeit. `0` forfeits immediately. |
| `Server:TurnTimeoutSeconds` / `MulliganTimeoutSeconds` | 45 / 30 | `0` disables that clock. |
| `Server:RoundLimit` | 6 | Practice rounds before the engine ends the match. |
| `Server:MatchRetentionSeconds` | 600 | How long a finished match can still be resumed. |
| `Server:ShutdownDrainSeconds` | 8 | How long `/ready` stays failing while sockets close. |

`GET /health`, `GET /ready`, and `GET /metrics` are the process probes. `POST /v1/auth/guest` with `{ "displayName": "Aria" }` returns a guest token.

## Rules

The vendored engine is the same source the client's `dotnet test` compiles. Refresh it from a myth checkout with `scripts/sync-rules.ps1 -Myth "E:\Godwoven"` or `scripts/sync-rules.sh /path/to/myth`, then run the tests. Details are in [vendor/godwoven/README.md](vendor/godwoven/README.md).
