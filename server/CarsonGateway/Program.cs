using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CarsonGateway;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o =>
{
    // A turn with an attached floor-plan photo is a few MB of base64 inside a JSON body.
    o.Limits.MaxRequestBodySize = 64 * 1024 * 1024;
});

WebApplication app = builder.Build();

string dataDir = Environment.GetEnvironmentVariable("CARSON_DATA_DIR") ?? "/data";
RequestLog.Init(dataDir);

// One shared upstream client; streaming turns legitimately run for minutes.
var anthropic = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
const string AnthropicUrl = "https://api.anthropic.com/v1/messages";

app.MapGet("/health", () => Results.Json(new
{
    ok = true,
    service = "carson-gateway",
    upstream = UpstreamAuth.Mode,
    upstream_readiness = UpstreamAuth.DescribeReadiness(),
    time_utc = DateTime.UtcNow.ToString("o"),
}));

// The whole product funnels through here: the plugin POSTs the exact Anthropic /v1/messages
// body it builds today; the gateway authenticates the DEV (Google id_token), attaches the
// UPSTREAM credentials it alone holds, relays the SSE stream back verbatim, and logs the
// request. The plugin's SSE parser needs no changes — bytes in, bytes out.
app.MapPost("/v1/turn", async (HttpContext ctx) =>
{
    var sw = Stopwatch.StartNew();
    var rec = new RequestRecord
    {
        Ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "",
        ClientVersion = ctx.Request.Headers["x-carson-client"].ToString(),
    };

    try
    {
        rec.Email = await GoogleVerifier.VerifyAsync(ctx.Request.Headers.Authorization);
    }
    catch (UnauthorizedAccessException ex)
    {
        rec.Status = 401;
        rec.Error = ex.Message;
        rec.DurationMs = sw.ElapsedMilliseconds;
        RequestLog.Write(rec);
        await WriteJsonError(ctx, 401, ex.Message);
        return;
    }

    string bodyText;
    using (var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8))
        bodyText = await reader.ReadToEndAsync();

    JsonObject? body = null;
    try { body = JsonNode.Parse(bodyText) as JsonObject; }
    catch { /* handled below */ }
    if (body == null)
    {
        rec.Status = 400;
        rec.Error = "request body is not a JSON object";
        rec.DurationMs = sw.ElapsedMilliseconds;
        RequestLog.Write(rec);
        await WriteJsonError(ctx, 400, rec.Error);
        return;
    }

    rec.Model = body["model"]?.GetValue<string>() ?? "";
    (rec.MessageCount, rec.UserText) = SummarizeMessages(body);
    RequestLog.AppendFullBody(rec.Email, bodyText);

    // Subscription upstream requires the Claude Code identity as the FIRST system block —
    // added here, server-side, so the shipped client no longer knows or cares how the
    // upstream authenticates.
    UpstreamAuth.FinalizeBody(body);
    string payload = body.ToJsonString();

    HttpResponseMessage upstream;
    try
    {
        await UpstreamAuth.EnsureFreshTokenAsync(force: false);
        upstream = await SendUpstream(payload);
        // An expired subscription token 401s — force one refresh and retry once.
        if ((upstream.StatusCode == HttpStatusCode.Unauthorized ||
             upstream.StatusCode == HttpStatusCode.Forbidden) && UpstreamAuth.UseSubscription)
        {
            upstream.Dispose();
            UpstreamAuth.InvalidateToken();
            await UpstreamAuth.EnsureFreshTokenAsync(force: true);
            upstream = await SendUpstream(payload);
        }
    }
    catch (Exception ex)
    {
        rec.Status = 502;
        rec.Error = "upstream unreachable: " + ex.Message;
        rec.DurationMs = sw.ElapsedMilliseconds;
        RequestLog.Write(rec);
        await WriteJsonError(ctx, 502, rec.Error);
        return;
    }

    using HttpResponseMessage scope = upstream;
    if (!upstream.IsSuccessStatusCode)
    {
        string detail = "";
        try { detail = await upstream.Content.ReadAsStringAsync(); } catch { }
        rec.Status = (int)upstream.StatusCode;
        rec.Error = detail.Length > 600 ? detail.Substring(0, 600) + "…" : detail;
        rec.DurationMs = sw.ElapsedMilliseconds;
        RequestLog.Write(rec);
        ctx.Response.StatusCode = (int)upstream.StatusCode;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(detail.Length > 0 ? detail : "{\"error\":\"upstream error\"}");
        return;
    }

    // Relay the SSE stream line-by-line, tee-parsing usage/stop_reason for the log. Flushing
    // per line keeps the palette's streaming feel identical to a direct connection.
    ctx.Response.StatusCode = 200;
    ctx.Response.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    rec.Status = 200;

    try
    {
        using Stream stream = await upstream.Content.ReadAsStreamAsync();
        using var lines = new StreamReader(stream, Encoding.UTF8);
        while (await lines.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
                ParseForLog(line.Substring(6), rec);
            await ctx.Response.WriteAsync(line + "\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        }
    }
    catch (OperationCanceledException)
    {
        rec.Error = "client disconnected mid-stream";
    }
    catch (Exception ex)
    {
        rec.Error = "relay failed mid-stream: " + ex.Message;
    }

    rec.DurationMs = sw.ElapsedMilliseconds;
    RequestLog.Write(rec);
});

// Admin-only: the request log over HTTP, newest first. Same data the dashboard's requests table
// shows — kept as its own endpoint for scripted/curl access (see server/README.md).
//   GET /v1/requests?limit=50&email=dev@x.com
app.MapGet("/v1/requests", async (HttpContext ctx) =>
{
    if (!await RequireAdmin(ctx)) return;
    int limit = int.TryParse(ctx.Request.Query["limit"], out int l) ? l : 50;
    string? email = ctx.Request.Query["email"];
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(RequestLog.Recent(limit, email).ToJsonString());
});

// The dashboard shell — public markup/JS, no data. Every /admin/api/* call it makes is what's
// actually gated (see RequireAdmin below); loading this page proves nothing on its own.
app.MapGet("/admin", () => Results.Content(AdminPage.Html, "text/html"));

app.MapGet("/admin/api/summary", async (HttpContext ctx) =>
{
    if (!await RequireAdmin(ctx)) return;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(RequestLog.OverallSummary().ToJsonString());
});

app.MapGet("/admin/api/users", async (HttpContext ctx) =>
{
    if (!await RequireAdmin(ctx)) return;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(RequestLog.UserSummary().ToJsonString());
});

app.MapGet("/admin/api/requests", async (HttpContext ctx) =>
{
    if (!await RequireAdmin(ctx)) return;
    int limit = int.TryParse(ctx.Request.Query["limit"], out int l) ? l : 200;
    string? email = ctx.Request.Query["email"];
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(RequestLog.Recent(limit, email).ToJsonString());
});

app.Run();

// Verifies the Google id_token AND that its email is on ADMIN_EMAILS; writes the 401/403 and
// returns false on any failure so the caller can just `if (!await RequireAdmin(ctx)) return;`.
async Task<bool> RequireAdmin(HttpContext ctx)
{
    string email;
    try
    {
        email = await GoogleVerifier.VerifyAsync(ctx.Request.Headers.Authorization);
    }
    catch (UnauthorizedAccessException ex)
    {
        await WriteJsonError(ctx, 401, ex.Message);
        return false;
    }
    if (!AdminAuth.IsAdmin(email))
    {
        await WriteJsonError(ctx, 403, email + " is not on the admin list (ADMIN_EMAILS)");
        return false;
    }
    return true;
}

async Task<HttpResponseMessage> SendUpstream(string payload)
{
    var request = new HttpRequestMessage(HttpMethod.Post, AnthropicUrl);
    UpstreamAuth.Apply(request);
    request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));
    request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
    return await anthropic.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
}

static async Task WriteJsonError(HttpContext ctx, int status, string message)
{
    ctx.Response.StatusCode = status;
    ctx.Response.ContentType = "application/json";
    var err = new JsonObject
    {
        ["type"] = "error",
        ["error"] = new JsonObject { ["type"] = "gateway_error", ["message"] = message },
    };
    await ctx.Response.WriteAsync(err.ToJsonString());
}

// The last user message's text (truncated) + message count — enough to scan the SQLite log
// and know what each dev asked without opening the full JSONL body.
static (int Count, string UserText) SummarizeMessages(JsonObject body)
{
    if (body["messages"] is not JsonArray messages)
        return (0, "");

    string text = "";
    for (int i = messages.Count - 1; i >= 0; i--)
    {
        if (messages[i] is not JsonObject m || m["role"]?.GetValue<string>() != "user")
            continue;
        JsonNode? content = m["content"];
        if (content is JsonArray blocks)
        {
            foreach (JsonNode? b in blocks)
                if (b is JsonObject o && o["type"]?.GetValue<string>() == "text")
                {
                    text = o["text"]?.GetValue<string>() ?? "";
                    break;
                }
        }
        else if (content != null)
        {
            try { text = content.GetValue<string>(); } catch { }
        }
        break;
    }

    if (text.Length > 300)
        text = text.Substring(0, 300) + "…";
    return (messages.Count, text);
}

// Token accounting from the SSE stream: message_start carries the input buckets once,
// message_delta carries the running output count + stop_reason.
static void ParseForLog(string data, RequestRecord rec)
{
    if (string.IsNullOrWhiteSpace(data))
        return;
    JsonObject? item;
    try { item = JsonNode.Parse(data) as JsonObject; }
    catch { return; }
    if (item == null)
        return;

    string type = item["type"]?.GetValue<string>() ?? "";
    if (type == "message_start" && item["message"] is JsonObject msg && msg["usage"] is JsonObject u0)
    {
        rec.InputTokens = ReadInt(u0, "input_tokens");
        rec.CacheWriteTokens = ReadInt(u0, "cache_creation_input_tokens");
        rec.CacheReadTokens = ReadInt(u0, "cache_read_input_tokens");
    }
    else if (type == "message_delta")
    {
        if (item["usage"] is JsonObject u1)
        {
            int output = ReadInt(u1, "output_tokens");
            if (output > 0)
                rec.OutputTokens = output;
        }
        string? stop = (item["delta"] as JsonObject)?["stop_reason"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(stop))
            rec.StopReason = stop!;
    }
    else if (type == "error")
    {
        rec.Error = (item["error"] as JsonObject)?["message"]?.GetValue<string>() ?? "stream error";
    }

    static int ReadInt(JsonObject obj, string name)
        => obj.TryGetPropertyValue(name, out JsonNode? node) && node != null ? node.GetValue<int>() : 0;
}
