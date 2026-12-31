# Deploying Godwoven

This is a single Linux host running Docker. The game server and Postgres stay on the private Docker network. Caddy or nginx is the only process that listens on 443. Android APKs and Windows builds connect to `https://<host>/v1/auth/guest` and `wss://<host>/ws`.

The production image is `Dockerfile.prod`: a multi-stage Alpine build, published without an app host, running as the image's non-root `app` user. `docker-compose.prod.yml` adds restart policies, a named database volume, and health checks. The development `docker-compose.yml` is not this file.

## What you set

Copy the example and fill the two required secrets. `.env` stays on the server and is not committed.

```bash
cp .env.example .env
openssl rand -base64 48
```

Put that output in `AUTH_SIGNING_KEY`. Put a different long password in `POSTGRES_PASSWORD`. Then set the public origin the clients will use:

```bash
PUBLIC_BASE_URL=https://play.example.com
POSTGRES_USER=godwoven
POSTGRES_DB=godwoven
LOG_LEVEL=Information
GODWOVEN_PORT=8080
```

`CORS_ALLOWED_ORIGINS` is optional. Native Android and Windows clients do not send an Origin header. Set it only if a browser client should call the HTTP API, as a comma-separated list such as `https://play.example.com`. Empty means no browser origin in Production.

`METRICS_TOKEN` is optional. Set it when a scraper outside the container reads `/metrics`, and send it as `Authorization: Bearer <token>`. Empty means `/metrics` answers only loopback callers, which with `TrustProxy` on excludes everyone who comes through the proxy.

The process reads configuration from the environment:

| Variable | Required in Production | Purpose |
| --- | --- | --- |
| `ConnectionStrings__Godwoven` | yes | Postgres connection string. Compose fills it from `POSTGRES_*`. |
| `Auth__SigningKey` | yes | HMAC key for guest JWTs. At least 32 bytes. The development key is rejected and the process exits before it listens. |
| `Cors__AllowedOrigins` | no | Comma-separated browser origins, or `*`. Empty allows none outside Development. |
| `Server__MetricsToken` | no | Bearer token for `/metrics`. Empty serves `/metrics` to loopback callers only. |
| `Server__GuestAuthPerMinute` | no | Guest logins per client address per minute. Default 20. `0` turns the limit off. Behind a proxy this needs `TrustProxy`, or every player shares the proxy's address. |
| `Server__OutboundQueueLimit` | no | Envelopes that may wait for one socket before the server drops it. Default 512. |
| `Auth__DeviceTokenLifetimeDays` | no | How long a returning-guest device token lasts. Default 365. Rotating `Auth__SigningKey` invalidates every device token, so every guest gets a new account. |
| `Server__PublicBaseUrl` | no | Public `https` origin. `GET /` then includes `websocketUrl` (`wss://…/ws` when the origin is `https`). Google sign-in builds its redirect URI from it, so set it whenever Google sign-in is on. |
| `Auth__Google__ClientId` | no | Google OAuth client id (type "Web application"). With the secret and `Server__PublicBaseUrl`, turns Google sign-in on. |
| `Auth__Google__ClientSecret` | no | That client's secret. Set it only in the host's environment, as a secret. |
| `Auth__Google__AppScheme` | no | The Android deep link scheme a sign-in may return to. Default `godwoven`. |
| `Server__TrustProxy` | compose sets `true` | Trust `X-Forwarded-For`, `X-Forwarded-Proto`, and `X-Forwarded-Host` from the reverse proxy. |
| `Logging__LogLevel__Default` | no | `Information` by default. `Debug` is noisier. |
| `ASPNETCORE_ENVIRONMENT` | compose sets `Production` | `Production` is what makes a missing signing key fatal. |

Compose binds the server to `127.0.0.1:8080` only. Leave `TrustProxy` on for that layout. Do not publish port 8080 on a public interface while `TrustProxy` is true, because a client could then spoof the forwarded headers.

## Start

From the repo root, on the VPS:

```bash
docker compose -f docker-compose.prod.yml up -d --build
docker compose -f docker-compose.prod.yml ps
curl -fsS http://127.0.0.1:8080/health
curl -fsS http://127.0.0.1:8080/ready
```

`/health` answers as soon as the process is up. `/ready` answers 503 while the process is draining on shutdown.

On shutdown the server ends every live match as a draw with reason `server_restart` (no Elo change) and cancels open patron picks, then closes the sockets. Matches are kept only in memory and a new process never resumes or replays them, so a deploy that changes the rules cannot carry an old match over.

Migrations run when the server starts, and they retry for about 15 seconds while Postgres becomes ready. To apply them once and exit, after the image exists:

```bash
docker compose -f docker-compose.prod.yml --profile tools run --rm migrate
```

A bad or missing `AUTH_SIGNING_KEY` fails that command too. The server log line is `Production requires Auth__SigningKey of at least 32 bytes`.

## HTTPS and WSS

Point a DNS name at the VPS. Open TCP 80 and 443 in the host firewall. Leave 8080 closed to the internet.

### Caddy

Install Caddy on the host (not in this compose file). `/etc/caddy/Caddyfile`:

```caddy
play.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

Caddy obtains a certificate, sets `X-Forwarded-Proto` and `X-Forwarded-Host`, and upgrades WebSocket requests to the upstream. Reload with `caddy reload`. Clients use:

- `POST https://play.example.com/v1/auth/guest` with `{ "displayName": "Aria" }`
- `wss://play.example.com/ws?access_token=<jwt>`

`GET https://play.example.com/` returns `websocketUrl` when `PUBLIC_BASE_URL` is that origin.

### nginx

```nginx
server {
    listen 443 ssl;
    server_name play.example.com;
    ssl_certificate     /etc/letsencrypt/live/play.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/play.example.com/privkey.pem;

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host $host;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_read_timeout 3600s;
    }
}
```

`Upgrade` and `Connection` are what turn the `/ws` request into a WebSocket. The long read timeout keeps a quiet match from being cut off between pings. Obtain the certificate with certbot, then `nginx -s reload`.

## Backups

The database volume is `godwoven-pg` in the `godwoven-prod` project. Guest accounts, ratings, saved decks, and the match log live there. Live boards do not.

Dump from the running container:

```bash
docker compose -f docker-compose.prod.yml exec -T postgres \
  pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" --format=custom \
  > "godwoven-$(date -u +%Y%m%dT%H%M%SZ).dump"
```

Copy that file off the VPS. A cron entry once a day is enough for this game. Restoring replaces the data in the volume, so stop the server first:

```bash
docker compose -f docker-compose.prod.yml stop godwoven
docker compose -f docker-compose.prod.yml exec -T postgres \
  pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists \
  < godwoven-20261207T000000Z.dump
docker compose -f docker-compose.prod.yml start godwoven
```

`pg_restore --clean` drops objects it is restoring. Take a fresh dump before you try a restore. Do not back up by copying the volume directory while Postgres is running. `docker compose down` does not delete the volume. `docker compose down -v` does.

## Upgrades

```bash
git pull
docker compose -f docker-compose.prod.yml up -d --build
```

The new process migrates on startup before it accepts play. Guest tokens signed with the previous key keep working only when `AUTH_SIGNING_KEY` stays the same.

## Free and cheap hosts

The process has to stay running. A match dies if the host sleeps or the free tier pauses the container.

- A small always-on VPS (any provider you already use) is the straightforward place for this compose file and Caddy.
- Oracle Cloud's Always Free ARM instance is large enough for one server and Postgres if you can get a capacity reservation. Install Docker and follow the steps above.
- A free web tier that sleeps will drop a live match. A paid Render web service can run `Dockerfile.prod`. Render clones submodules, and `external/yggdrasil` is the public `https://github.com/shababtoha/yggdrasil.git` URL. The process listens on `$PORT` when Render sets it, and on 8080 otherwise. Set the health check path to `GET /health`. Required environment: `Auth__SigningKey` (at least 32 bytes, not the development key) and `ConnectionStrings__Godwoven` (the Postgres connection string). Set `Server__PublicBaseUrl` to the public `https` origin so `GET /` returns `websocketUrl`.
- A home machine with a tunnel works for a private test. It is not a public match host unless the tunnel and the machine stay up.

Android and Windows clients do not need a store listing to talk to your host. Ship the APK or the Windows build with `PUBLIC_BASE_URL` baked in as the `wss` origin.

## Google sign-in

Google sign-in uses one OAuth client of type **Web application**. Windows and Android need no Google client of their own: the game opens Google's page in the system browser, and Google returns to this server, which returns to the game. See "Google sign-in" in `PROTOCOL.md`.

1. In the [Google Cloud console](https://console.cloud.google.com/), create or pick a project.
2. In **Google Auth Platform**, set up branding (app name "Godwoven", a support email) with the audience **External**. While the app is in **Testing**, only the listed test users can sign in. Add yours, and **Publish app** when players should be able to sign in. The game asks only for the `openid` scope, which needs no Google review. Do not add `profile` or `email` under **Data Access**: the server never uses the person's name or email.
3. In **Google Auth Platform → Clients**, create a client of type **Web application**. Under **Authorized redirect URIs**, add `<Server__PublicBaseUrl>/v1/auth/google/callback`, such as `https://godwoven-server.onrender.com/v1/auth/google/callback`. Use the exact origin, with no trailing slash. The server logs this URI at startup when Google sign-in is on.
4. Put the client id and secret straight into the host's environment as `Auth__Google__ClientId` and `Auth__Google__ClientSecret`. Never commit them or paste them into chat or issues. On Render: service → **Environment** → add both, then save and deploy.
5. Google sign-in also needs `Server__PublicBaseUrl`, the public `https` origin (on Render, `https://godwoven-server.onrender.com`). The redirect URI is built from it. Without it, or with a plain `http` origin that is not loopback, Google sign-in stays off, the rest of the server runs, and the startup log says why.
6. Check `GET /`: it now has `"google": true`.

Google accounts are linked to players in the `logins` table. Without `ConnectionStrings__Godwoven` they are kept in memory and lost on every restart, so run Google sign-in only with a database.
