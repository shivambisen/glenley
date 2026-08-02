namespace CarsonGateway;

/// <summary>
/// The admin dashboard shell — a single self-contained HTML page (no CDN, no build step) served
/// at GET /admin. The page itself is public (just markup/JS, nothing sensitive), but every data
/// call it makes goes through /admin/api/* which AdminAuth gates to ADMIN_EMAILS — loading the
/// shell proves nothing; only a signed-in admin session gets real data back.
///
/// Sign-in model: the browser never handles Google credentials directly. Run CCADMIN in AutoCAD
/// (which already holds a valid id_token from its own loopback OAuth flow) — it POSTs to
/// /admin/session/mint and opens the default browser straight to /admin/enter?code=..., which
/// sets an HttpOnly session cookie and lands here already signed in. See AdminSession.cs.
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

  #gate { max-width: 560px; margin: 80px auto; text-align: center; background: var(--panel);
          border: 1px solid var(--line); padding: 28px; }
  #gate h2 { margin-top: 0; font-size: 15px; }
  #gate p { color: var(--dim); line-height: 1.6; }
  #gate code {
    display: block; background: var(--bg); border: 1px solid var(--line); padding: 8px;
    color: var(--accent); font-size: 12px; margin: 12px 0; text-align: left;
  }
  #gate.denied h2 { color: var(--bad); }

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
  <div id="gate" class="hidden">
    <h2 id="gateTitle">Not signed in</h2>
    <p id="gateText">This dashboard signs in through the AutoCAD plugin, which already holds a
       valid Google session — no password or token to paste here.</p>
    <code>In AutoCAD, type: CCADMIN</code>
    <p>That opens this page again, already signed in.</p>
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
let emailFilter = "";
let autoRefreshTimer = null;

const $ = (id) => document.getElementById(id);
function show(id, on) { $(id).classList.toggle("hidden", !on); }

function showGate(title, text, denied) {
  if (autoRefreshTimer) { clearInterval(autoRefreshTimer); autoRefreshTimer = null; }
  show("dash", false); show("refreshBtn", false); show("signOutBtn", false);
  $("whoami").textContent = "";
  $("gate").classList.toggle("denied", !!denied);
  $("gateTitle").textContent = title;
  $("gateText").textContent = text;
  show("gate", true);
}

async function api(path) {
  const r = await fetch(path, { credentials: "same-origin" });
  if (r.status === 401) { showGate("Not signed in", "Session expired or never started — sign in again.", false); throw new Error("unauthorized"); }
  if (r.status === 403) {
    let who = "";
    try { who = (await r.json()).error?.message || ""; } catch {}
    showGate("Access denied", who || "This dashboard is restricted to the Glenley admin account.", true);
    throw new Error("forbidden");
  }
  if (!r.ok) throw new Error("gateway " + r.status);
  return r.json();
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
    show("gate", false); show("dash", true);
    show("refreshBtn", true); show("signOutBtn", true);
    if (!autoRefreshTimer) autoRefreshTimer = setInterval(loadAll, 60 * 1000);
  } catch (e) {
    // api() already showed the right gate screen for 401/403; anything else, leave the
    // last good render up rather than blanking the page on a transient network hiccup.
  }
}

$("refreshBtn").addEventListener("click", loadAll);
$("signOutBtn").addEventListener("click", async () => {
  try { await fetch("/admin/logout", { method: "POST", credentials: "same-origin" }); } catch {}
  showGate("Signed out", "Run CCADMIN in AutoCAD to sign in again.", false);
});
$("clearFilterBtn").addEventListener("click", () => { emailFilter = ""; $("emailFilter").value = ""; loadAll(); });
$("emailFilter").addEventListener("keydown", (e) => {
  if (e.key === "Enter") { emailFilter = $("emailFilter").value.trim(); loadAll(); }
});

loadAll();
</script>
</body>
</html>
""";
}
