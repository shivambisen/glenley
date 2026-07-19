namespace CarsonGateway;

/// <summary>
/// The admin dashboard shell — a single self-contained HTML page (no CDN, no build step) served
/// at GET /admin. The page itself is public (just markup/JS, nothing sensitive), but every data
/// call it makes goes through /admin/api/* which AdminAuth gates to ADMIN_EMAILS — loading the
/// shell proves nothing; only a Bearer token for an admin email gets real data back.
///
/// Auth model: paste your Glenley refresh token ONCE (from the same google-auth.json the AutoCAD
/// plugin already uses — see the in-page instructions); the page then mints its own short-lived
/// id_tokens by POSTing to Google's token endpoint directly from the browser, exactly the same
/// grant the plugin's GoogleAuth.cs performs server-side. The Desktop-app client_id/secret here
/// are the SAME ones in server/.env.example and deploy/install.ps1's defaults — Google documents
/// installed-app client secrets as non-confidential (PKCE is what actually protects the flow), so
/// this is not a new exposure; if that OAuth client is ever rotated, update it in all three places.
/// The refresh token itself never leaves the admin's own browser except straight to Google.
/// </summary>
internal static class AdminPage
{
    internal const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Glenley Gateway — Admin</title>
<style>
  :root {
    --bg: #1d1c1a; --panel: #26251f; --ink: #e8e5db; --dim: #9b968a; --line: #3a382f;
    --accent: #e8a33d; --bad: #d9695a; --good: #6fae7a;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0; background: var(--bg); color: var(--ink);
    font-family: "IBM Plex Mono", ui-monospace, "SF Mono", Consolas, monospace;
    font-size: 13px;
  }
  header {
    display: flex; align-items: center; justify-content: space-between;
    padding: 14px 20px; border-bottom: 2px solid var(--line);
  }
  header h1 { font-size: 15px; margin: 0; letter-spacing: 0.03em; }
  header .sub { color: var(--dim); font-size: 11px; margin-top: 2px; }
  button, .btn {
    background: var(--panel); color: var(--ink); border: 1px solid var(--line);
    padding: 6px 12px; font-family: inherit; font-size: 12px; cursor: pointer;
  }
  button:hover, .btn:hover { border-color: var(--accent); }
  main { padding: 20px; max-width: 1200px; margin: 0 auto; }
  .hidden { display: none !important; }

  /* setup card */
  #setup { max-width: 640px; margin: 60px auto; background: var(--panel); border: 1px solid var(--line); padding: 24px; }
  #setup h2 { margin-top: 0; font-size: 14px; }
  #setup ol { color: var(--dim); line-height: 1.7; padding-left: 20px; }
  #setup code {
    background: var(--bg); border: 1px solid var(--line); padding: 1px 5px; color: var(--accent);
    font-size: 12px; word-break: break-all;
  }
  #setup textarea {
    width: 100%; background: var(--bg); color: var(--ink); border: 1px solid var(--line);
    font-family: inherit; font-size: 12px; padding: 8px; margin-top: 10px; resize: vertical;
  }
  #setupErr { color: var(--bad); font-size: 12px; margin-top: 8px; min-height: 1.4em; }

  /* summary cards */
  .cards { display: grid; grid-template-columns: repeat(6, 1fr); gap: 10px; margin-bottom: 20px; }
  .card { background: var(--panel); border: 1px solid var(--line); padding: 12px; }
  .card .num { font-size: 20px; font-weight: 600; }
  .card .lbl { color: var(--dim); font-size: 10px; text-transform: uppercase; letter-spacing: 0.05em; margin-top: 4px; }

  h3 { font-size: 12px; text-transform: uppercase; letter-spacing: 0.05em; color: var(--dim); margin: 24px 0 8px; }
  table { width: 100%; border-collapse: collapse; background: var(--panel); }
  th, td { text-align: left; padding: 7px 10px; border-bottom: 1px solid var(--line); font-size: 12px; }
  th { color: var(--dim); font-weight: 500; text-transform: uppercase; font-size: 10px; letter-spacing: 0.04em; }
  tbody tr:hover { background: #2d2c25; cursor: pointer; }
  tbody tr.sel { background: #33311f; }
  .status-200 { color: var(--good); }
  .status-err { color: var(--bad); }
  .mono-dim { color: var(--dim); }
  .msg { max-width: 360px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .toolbar { display: flex; gap: 8px; align-items: center; margin: 10px 0; }
  .toolbar input { background: var(--bg); color: var(--ink); border: 1px solid var(--line); padding: 6px 8px; font-family: inherit; font-size: 12px; }
  #denied { max-width: 560px; margin: 80px auto; text-align: center; color: var(--bad); }
</style>
</head>
<body>

<header>
  <div>
    <h1>GLENLEY GATEWAY — ADMIN</h1>
    <div class="sub" id="whoami"></div>
  </div>
  <div>
    <button id="refreshBtn" class="hidden">Refresh</button>
    <button id="signOutBtn" class="hidden">Sign out</button>
  </div>
</header>

<main>
  <div id="setup">
    <h2>One-time setup</h2>
    <p>This dashboard mints its own sign-in from your Glenley refresh token — paste it once, it's
       remembered on this browser only.</p>
    <ol>
      <li>On the machine where you signed in to the Glenley palette, open a PowerShell prompt.</li>
      <li>Run:
        <br><code>(Get-Content "$env:LOCALAPPDATA\CarsonCore\google-auth.json" -Raw | ConvertFrom-Json).refresh_token | Set-Clipboard</code>
      </li>
      <li>Paste it below.</li>
    </ol>
    <textarea id="tokenInput" rows="3" placeholder="paste your refresh token here"></textarea>
    <div style="margin-top:10px"><button id="saveTokenBtn">Save &amp; sign in</button></div>
    <div id="setupErr"></div>
  </div>

  <div id="denied" class="hidden">
    <h2>Access denied</h2>
    <p>This dashboard is restricted to the Glenley admin account. Signed in as
       <span id="deniedEmail"></span>, which is not on the admin list.</p>
    <button id="deniedSignOutBtn">Sign out</button>
  </div>

  <div id="dash" class="hidden">
    <div class="cards" id="cards"></div>

    <h3>Users</h3>
    <table>
      <thead><tr>
        <th>Email</th><th>Requests</th><th>Tokens</th><th>Est. cost (₹)</th>
        <th>Errors</th><th>First seen</th><th>Last active</th>
      </tr></thead>
      <tbody id="usersBody"></tbody>
    </table>

    <h3>Recent requests</h3>
    <div class="toolbar">
      <input id="emailFilter" placeholder="filter by email (click a user row instead)">
      <button id="clearFilterBtn">Clear filter</button>
      <span class="mono-dim" id="filterNote"></span>
    </div>
    <table>
      <thead><tr>
        <th>Time (UTC)</th><th>Email</th><th>Model</th><th>Status</th>
        <th>In</th><th>Cache R</th><th>Cache W</th><th>Out</th><th>ms</th><th>Message / error</th>
      </tr></thead>
      <tbody id="reqBody"></tbody>
    </table>
  </div>
</main>

<script>
// Same Desktop-app OAuth client the plugin uses (server/.env.example, deploy/install.ps1 defaults).
// Non-confidential by design for installed-app clients — see server/CarsonGateway/AdminPage.cs.
const CLIENT_ID = "274426832608-0npao8hrv9r8kccan2q4uftg675b3h2m.apps.googleusercontent.com";
const CLIENT_SECRET = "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";
const TOKEN_URL = "https://oauth2.googleapis.com/token";
const STORE_KEY = "glenley_admin_refresh_token";

let idToken = null;
let emailFilter = "";
let refreshTimer = null;

const $ = (id) => document.getElementById(id);

function show(id, on) { $(id).classList.toggle("hidden", !on); }

async function mintIdToken(refreshToken) {
  const body = new URLSearchParams({
    grant_type: "refresh_token", refresh_token: refreshToken,
    client_id: CLIENT_ID, client_secret: CLIENT_SECRET,
  });
  const r = await fetch(TOKEN_URL, { method: "POST", body });
  const j = await r.json();
  if (!r.ok) throw new Error(j.error_description || j.error || ("Google token endpoint " + r.status));
  return j.id_token;
}

function decodeEmail(jwt) {
  try {
    const payload = JSON.parse(atob(jwt.split(".")[1].replace(/-/g, "+").replace(/_/g, "/")));
    return payload.email || "";
  } catch { return ""; }
}

async function api(path) {
  const r = await fetch(path, { headers: { Authorization: "Bearer " + idToken } });
  if (r.status === 403) { showDenied(decodeEmail(idToken)); throw new Error("forbidden"); }
  if (!r.ok) throw new Error("gateway " + r.status);
  return r.json();
}

function showDenied(email) {
  stopAutoRefresh();
  show("setup", false); show("dash", false); show("denied", true);
  show("refreshBtn", false); show("signOutBtn", false);
  $("deniedEmail").textContent = email || "(unknown)";
}

function signOut() {
  localStorage.removeItem(STORE_KEY);
  idToken = null;
  stopAutoRefresh();
  show("dash", false); show("denied", false); show("setup", true);
  show("refreshBtn", false); show("signOutBtn", false);
  $("whoami").textContent = "";
}

function stopAutoRefresh() {
  if (refreshTimer) { clearInterval(refreshTimer); refreshTimer = null; }
}

function fmtTokens(u) {
  return (u.input_tokens || 0) + (u.cache_read_tokens || 0) + (u.cache_write_tokens || 0) + (u.output_tokens || 0);
}

function renderCards(s) {
  $("cards").innerHTML = [
    ["Total requests", s.total_requests],
    ["Users", s.total_users],
    ["Requests (24h)", s.requests_24h],
    ["Total tokens", s.total_tokens.toLocaleString()],
    ["Est. cost (₹)", s.est_cost_inr.toFixed(2)],
    ["Errors", s.total_errors],
  ].map(([lbl, num]) => `<div class="card"><div class="num">${num}</div><div class="lbl">${lbl}</div></div>`).join("");
}

function renderUsers(users) {
  $("usersBody").innerHTML = users.map(u => `
    <tr data-email="${u.email}" class="${u.email === emailFilter ? "sel" : ""}">
      <td>${u.email}</td>
      <td>${u.request_count}</td>
      <td>${fmtTokens(u).toLocaleString()}</td>
      <td>${u.est_cost_inr.toFixed(2)}</td>
      <td>${u.error_count}</td>
      <td class="mono-dim">${u.first_seen.slice(0, 19).replace("T", " ")}</td>
      <td class="mono-dim">${u.last_seen.slice(0, 19).replace("T", " ")}</td>
    </tr>`).join("");
  [...$("usersBody").querySelectorAll("tr")].forEach(tr =>
    tr.addEventListener("click", () => { emailFilter = tr.dataset.email; $("emailFilter").value = emailFilter; loadAll(); }));
}

function renderRequests(rows) {
  $("filterNote").textContent = emailFilter ? ("filtered: " + emailFilter) : "all users";
  $("reqBody").innerHTML = rows.map(r => {
    const bad = r.status !== 200;
    const text = (r.error || r.user_text || "").replace(/</g, "&lt;");
    return `<tr>
      <td class="mono-dim">${r.ts_utc.slice(0, 19).replace("T", " ")}</td>
      <td>${r.email || "(rejected)"}</td>
      <td>${r.model || "—"}</td>
      <td class="${bad ? "status-err" : "status-200"}">${r.status}</td>
      <td>${r.input_tokens}</td><td>${r.cache_read_tokens}</td>
      <td>${r.cache_write_tokens}</td><td>${r.output_tokens}</td>
      <td>${r.duration_ms}</td>
      <td class="msg" title="${text}">${text || "—"}</td>
    </tr>`;
  }).join("");
}

async function loadAll() {
  try {
    const [summary, users, reqs] = await Promise.all([
      api("/admin/api/summary"),
      api("/admin/api/users"),
      api("/admin/api/requests?limit=200" + (emailFilter ? "&email=" + encodeURIComponent(emailFilter) : "")),
    ]);
    renderCards(summary);
    renderUsers(users);
    renderRequests(reqs);
    show("setup", false); show("denied", false); show("dash", true);
    show("refreshBtn", true); show("signOutBtn", true);
  } catch (e) {
    if (e.message !== "forbidden")
      $("setupErr").textContent = "Load failed: " + e.message;
  }
}

async function signIn(refreshToken, persist) {
  try {
    idToken = await mintIdToken(refreshToken);
  } catch (e) {
    $("setupErr").textContent = "Sign-in failed: " + e.message + " — the token may be revoked; get a fresh one.";
    localStorage.removeItem(STORE_KEY);
    return;
  }
  if (persist) localStorage.setItem(STORE_KEY, refreshToken);
  $("whoami").textContent = "signed in as " + decodeEmail(idToken);
  await loadAll();
  if (!refreshTimer) refreshTimer = setInterval(async () => {
    try { idToken = await mintIdToken(refreshToken); await loadAll(); }
    catch (e) { $("setupErr").textContent = "Session refresh failed: " + e.message; }
  }, 5 * 60 * 1000);
}

$("saveTokenBtn").addEventListener("click", () => {
  const t = $("tokenInput").value.trim();
  if (!t) { $("setupErr").textContent = "Paste a refresh token first."; return; }
  $("setupErr").textContent = "";
  signIn(t, true);
});
$("refreshBtn").addEventListener("click", loadAll);
$("signOutBtn").addEventListener("click", signOut);
$("deniedSignOutBtn").addEventListener("click", signOut);
$("clearFilterBtn").addEventListener("click", () => { emailFilter = ""; $("emailFilter").value = ""; loadAll(); });
$("emailFilter").addEventListener("keydown", (e) => {
  if (e.key === "Enter") { emailFilter = $("emailFilter").value.trim(); loadAll(); }
});

const stored = localStorage.getItem(STORE_KEY);
if (stored) signIn(stored, false);
</script>
</body>
</html>
""";
}
