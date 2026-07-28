# Glenley Gateway (dev)

The development backend between the Glenley Core plugin and the **Codex CLI**. The plugin signs
in with **Google**, POSTs each turn to this gateway, and the gateway runs the EC2 host's existing
`codex exec` login. It converts the structured Codex response back into the existing
SSE/tool-call protocol and **logs every request** (SQLite summary + full JSONL bodies).

This CLI bridge is for the developer test phase only. Do not put a personal Codex/ChatGPT login
behind a production service. Production must use a dedicated OpenAI API integration and
`OPENAI_API_KEY`.

```
AutoCAD plugin ──(Bearer: Google id_token)──▶ Glenley Gateway ──(subscription/API key)──▶ Anthropic
```

## One-time setup

The dev deployment lives at **http://api.glenley.in** (Google OAuth Desktop-app client
`274426832608-0npao8hrv9r8kccan2q4uftg675b3h2m`). Access control is **Google sign-in alone** —
no email/domain allowlist in the gateway; any account that completes Google's sign-in flow gets
a token the gateway accepts. The ports are open to the world by design, so the flow itself is
the only gate: whoever can sign in, gets in.

### 1. Google OAuth client (already created)

Managed at https://console.cloud.google.com → APIs & Services → OAuth consent screen. While the
app is in **Testing** mode, ONLY accounts added under **Test users** can complete sign-in at
all — that list is the actual access control today, and it still means adding each dev's Google
account by hand (Google's requirement, not this codebase's). Two ways off that treadmill:
- **Publish the app to Production** (may need Google's verification review) — then any Google
  account can sign in, matching what the gateway itself now allows.
- **Set the consent screen's User type to Internal** (only available if the OAuth client lives
  in a Google Workspace org) — every member of that Workspace can sign in, nobody outside it can,
  and there's no per-person list to maintain.

Either way, once someone can complete sign-in, they immediately have gateway access (and the
upstream Anthropic credentials it holds) — there is no second approval step, so treat opening
this up as a real decision, not just an onboarding convenience.

### 2. EC2 box

- Docker + the compose plugin installed; ports **80** and **8080** open in the security group.
- DNS: an **A record for `api.glenley.in` → the EC2 public IP** (the gateway itself doesn't
  care about the host name; this is only so the plugin URL has no port in it).
- Codex CLI signed in on the box (run `codex login`) so `~/.codex/auth.json` exists.
  Start the gateway directly on that host so it can invoke the installed CLI.

### 3. Run it

```bash
git clone <repo> carson && cd carson/server
cp .env.example .env && nano .env     # confirm GOOGLE_CLIENT_ID (pre-filled) and CARSON_UPSTREAM
bash ./run-dev.sh
curl http://localhost:8080/health     # expect upstream_readiness: "ready (…)"
```

Redeploy after a `git pull`: restart `bash ./run-dev.sh` (run it under systemd, tmux, or another host
service manager so it stays available after you disconnect).

### 4. Each dev machine (Windows, once)

```powershell
setx CARSON_GATEWAY_URL "http://api.glenley.in"
setx CARSON_GOOGLE_CLIENT_ID "274426832608-0npao8hrv9r8kccan2q4uftg675b3h2m.apps.googleusercontent.com"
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
| `GET /health` | none | liveness + upstream readiness + published update version |
| `POST /v1/turn` | Google id_token | relay one `/v1/messages` turn (SSE streamed back) |
| `GET /v1/update/latest` | none | newest published plugin bundle: version, size, sha256 |
| `GET /v1/update/download` | none | streams that bundle zip |
| `GET /v1/requests?limit=50&email=x` | Google id_token **+ admin** | recent request log rows, newest first |
| `GET /admin` | none (page shell only) | the admin dashboard — see below |
| `POST /admin/session/mint` | Google id_token **+ admin** | called by `CCADMIN`, not by hand |
| `GET /admin/enter?code=` | one-time code | trades it for a session cookie, redirects to `/admin` |
| `GET /admin/api/summary` \| `/users` \| `/requests` | session cookie or Google id_token **+ admin** | data the dashboard renders |

## Admin dashboard

`http://api.glenley.in/admin` — a self-contained page (no build step, no CDN) showing every
user's request history in one place: summary cards (total requests/users/tokens/est. cost/
errors), a per-user rollup table, and a filterable recent-requests table with per-turn token
counts, duration, status and message/error previews.

**Access control is separate from chat sign-in**: chat has no allowlist (see above), but the
dashboard checks the signed-in email against `ADMIN_EMAILS` in `.env` (comma-separated) —
anyone else gets a 403, even with a perfectly valid Google sign-in.

**Signing in to the dashboard**: in AutoCAD, type `CCADMIN`. It reuses the palette's existing
Google sign-in (running the normal consent flow first if you haven't signed in yet), mints a
short-lived one-time code from the gateway, and opens your default browser straight to it — no
token to copy or paste. That lands you on `/admin` with an HttpOnly session cookie good for
24 hours; run `CCADMIN` again any time it expires. (There's no plain "click Sign in with Google"
button on the page itself: the OAuth client here is a Desktop-app client, which Google only lets
redirect to `localhost`, not to a real page — hence bridging through the plugin's own session
instead of registering a second, web-type OAuth client just for this.)

## Publishing a plugin update

Testers never re-download a zip by hand: the palette checks `/v1/update/latest` when it opens
and shows an **UPDATE vX.Y.Z AVAILABLE — INSTALL** bar when the gateway has something newer
(the `CCUPDATE` command is the same flow from the AutoCAD command line). One click downloads,
sha256-verifies and swaps the installed `GlenleyCore.bundle` in place — AutoCAD keeps running
the old build (locked DLLs are renamed aside as `*.ccold`), and the new version loads at the
next AutoCAD start.

To publish:

```bash
# on your dev machine
powershell -File deploy\make-bundle.ps1          # produces deploy\out\GlenleyCore-<version>.zip

# copy it into the gateway's data volume (the compose file mounts ./data at /data)
scp deploy/out/GlenleyCore-0.29.0.zip ec2:carson/server/data/updates/
curl http://localhost:8080/v1/update/latest      # confirm the feed picked it up
```

The **highest version by file name wins** (`GlenleyCore-<version>.zip` — the exact artifact
`make-bundle.ps1` emits); older zips can stay for rollback — delete the newest file to roll the
feed back. No gateway restart needed; the folder is scanned per request. Bump `<Version>` in
`CarsonCore.csproj` before building, or the clients will see their own version and stay quiet.
Only bundle installs self-update — dev NETLOAD machines keep using git pull + build.

## Request logging

- **SQLite** `server/data/carson-gateway.db`, table `requests`: timestamp, email, IP, client
  version, model, status, stop reason, input/cache/output tokens, duration, message count, the
  last user message (truncated), error. Query it with any sqlite3 client, over HTTP via
  `/v1/requests`, or through the admin dashboard above.
- **JSONL** `server/data/requests/YYYY-MM-DD.jsonl`: the complete request body per line, for
  replaying a misbehaving turn exactly. Controlled by `LOG_FULL_REQUESTS` — bodies contain
  drawing data and attached images, so turn this **off before real users** touch the gateway.

## Switching to the billed API at launch

Replace the Codex CLI bridge with a direct OpenAI API integration using `OPENAI_API_KEY`, set
`LOG_FULL_REQUESTS=false`, then `docker compose up -d`. Nothing changes in the plugin. Also put the gateway behind HTTPS
(an ALB, or Caddy/nginx with a Let's Encrypt cert on glenley.in) before anything non-dev
touches it — on plain HTTP the sign-in tokens and drawing data cross the wire unencrypted,
which is acceptable for the dev team's own traffic only.
