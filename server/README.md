# Glenley Gateway (dev)

The backend between the Glenley Core plugin and Anthropic. The plugin never talks to
`api.anthropic.com` directly and never holds upstream credentials: it signs in with **Google**,
POSTs each turn to this gateway, and the gateway attaches the upstream auth (the Claude Code
subscription login on this box for dev; the billed API key at launch), relays the streaming
reply byte-for-byte, and **logs every request** (SQLite summary + full JSONL bodies).

```
AutoCAD plugin ──(Bearer: Google id_token)──▶ Glenley Gateway ──(subscription/API key)──▶ Anthropic
```

## One-time setup

The dev deployment lives at **http://www.glenley.in** (Google OAuth Desktop-app client
`274426832608-uio4l4bhoe21ogqhblj39f66t4ru74lp`). Access control is the **Google sign-in +
ALLOWED_EMAILS allowlist** — the ports are open to the world by design; an account that isn't
on the allowlist gets a 401 no matter where it connects from.

### 1. Google OAuth client (already created)

Managed at https://console.cloud.google.com → APIs & Services. To onboard a dev: add their
Google account under **OAuth consent screen → Test users** AND to `ALLOWED_EMAILS` in the
server `.env` (then `docker compose up -d` to reload). Consent screen stays in *Testing* mode —
no Google verification needed for internal testing.

### 2. EC2 box

- Docker + the compose plugin installed; ports **80** and **8080** open in the security group.
- DNS: an **A record for `www.glenley.in` → the EC2 public IP** (the gateway itself doesn't
  care about the host name; this is only so the plugin URL has no port in it).
- Claude Code signed in on the box (run `claude` once) so `~/.claude/.credentials.json` exists —
  that login is the dev upstream. The gateway refreshes the token itself, so Claude Code does
  not need to stay running.

### 3. Run it

```bash
git clone <repo> carson && cd carson/server
cp .env.example .env && nano .env     # confirm ALLOWED_EMAILS (client id is pre-filled)
docker compose up -d --build
curl http://localhost:8080/health     # expect upstream_readiness: "ready (…)"
```

Redeploy after a `git pull`: `docker compose up -d --build`. Logs: `docker logs -f carson-gateway`.

### 4. Each dev machine (Windows, once)

```powershell
setx CARSON_GATEWAY_URL "http://www.glenley.in"
setx CARSON_GOOGLE_CLIENT_ID "274426832608-uio4l4bhoe21ogqhblj39f66t4ru74lp.apps.googleusercontent.com"
setx CARSON_GOOGLE_CLIENT_SECRET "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"
```

(The Desktop-app client secret is non-confidential by design — Google's installed-app flow
treats it as public; the PKCE exchange is what actually protects the sign-in.)

Restart AutoCAD, `CCAGENT`, click **SIGN IN** in the palette header — the browser opens Google's
consent page, and the palette confirms the signed-in account. To fall back to a direct Anthropic
connection (old dev behaviour):
`Remove-ItemProperty HKCU:\Environment -Name CARSON_GATEWAY_URL` and restart AutoCAD.

## Endpoints

| Endpoint | Auth | What |
|---|---|---|
| `GET /health` | none | liveness + upstream readiness |
| `POST /v1/turn` | Google id_token | relay one `/v1/messages` turn (SSE streamed back) |
| `GET /v1/requests?limit=50&email=x` | Google id_token | recent request log rows, newest first |

## Request logging

- **SQLite** `server/data/carson-gateway.db`, table `requests`: timestamp, email, IP, client
  version, model, status, stop reason, input/cache/output tokens, duration, message count, the
  last user message (truncated), error. Query it with any sqlite3 client, or over HTTP via
  `/v1/requests`.
- **JSONL** `server/data/requests/YYYY-MM-DD.jsonl`: the complete request body per line, for
  replaying a misbehaving turn exactly. Controlled by `LOG_FULL_REQUESTS` — bodies contain
  drawing data and attached images, so turn this **off before real users** touch the gateway.

## Switching to the billed API at launch

In `.env`: `CARSON_UPSTREAM=api`, set `ANTHROPIC_API_KEY`, `LOG_FULL_REQUESTS=false`, then
`docker compose up -d`. Nothing changes in the plugin. Also put the gateway behind HTTPS
(an ALB, or Caddy/nginx with a Let's Encrypt cert on glenley.in) before anything non-dev
touches it — on plain HTTP the sign-in tokens and drawing data cross the wire unencrypted,
which is acceptable for the dev team's own traffic only.
