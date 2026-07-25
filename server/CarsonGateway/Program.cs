using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using CarsonGateway;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 64 * 1024 * 1024);
WebApplication app = builder.Build();

string dataDir = Environment.GetEnvironmentVariable("CARSON_DATA_DIR") ?? "/data";
RequestLog.Init(dataDir);
UpdateFeed.Init(dataDir);

app.MapGet("/health", () => Results.Json(new
{
    ok = true,
    service = "carson-gateway",
    upstream = CodexCli.Mode,
    upstream_readiness = CodexCli.DescribeReadiness(),
    update_published = UpdateFeed.Scan()?.Version ?? "",
    time_utc = DateTime.UtcNow.ToString("o"),
}));

app.MapGet("/v1/update/latest", () =>
{
    UpdateFeed.Latest? update = UpdateFeed.Scan();
    return Results.Json(update == null
        ? new { version = "", file = "", size = 0L, sha256 = "" }
        : new { version = update.Version, file = update.File, size = update.Size, sha256 = update.Sha256 });
});

app.MapGet("/v1/update/download", () =>
{
    UpdateFeed.Latest? update = UpdateFeed.Scan();
    return update == null
        ? Results.NotFound(new { error = "no update published" })
        : Results.File(update.Path, "application/zip", update.File);
});

// The desktop client sends its established Anthropic-shaped conversation. This development
// gateway invokes Codex CLI, then emits compatible SSE events for the existing client/tool loop.
app.MapPost("/v1/turn", async (HttpContext ctx) =>
{
    var sw = Stopwatch.StartNew();
    var rec = new RequestRecord
    {
        Ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "",
        ClientVersion = ctx.Request.Headers["x-carson-client"].ToString(),
        Model = Environment.GetEnvironmentVariable("CARSON_CODEX_MODEL") ?? "codex-cli",
        CacheReadTokens = 0,
        CacheWriteTokens = 0,
    };

    try { rec.Email = await GoogleVerifier.VerifyAsync(ctx.Request.Headers.Authorization); }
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
    JsonObject? body;
    try { body = JsonNode.Parse(bodyText) as JsonObject; } catch { body = null; }
    if (body == null)
    {
        rec.Status = 400;
        rec.Error = "request body is not a JSON object";
        rec.DurationMs = sw.ElapsedMilliseconds;
        RequestLog.Write(rec);
        await WriteJsonError(ctx, 400, rec.Error);
        return;
    }

    (rec.MessageCount, rec.UserText) = SummarizeMessages(body);
    RequestLog.AppendFullBody(rec.Email, bodyText);
    CodexTurn turn;
    try { turn = await CodexCli.RunAsync(body, ctx.RequestAborted); }
    catch (Exception ex)
    {
        rec.Status = 502;
        rec.Error = "Codex CLI failed: " + ex.Message;
        rec.DurationMs = sw.ElapsedMilliseconds;
        RequestLog.Write(rec);
        await WriteJsonError(ctx, 502, rec.Error);
        return;
    }

    try
    {
        await WriteCodexSse(ctx, turn);
        rec.Status = 200;
        rec.StopReason = turn.ToolCalls.Count > 0 ? "tool_use" : "end_turn";
        rec.InputTokens = turn.InputTokens;
        rec.OutputTokens = turn.OutputTokens;
    }
    catch (OperationCanceledException) { rec.Error = "client disconnected mid-stream"; }
    catch (Exception ex) { rec.Error = "SSE relay failed: " + ex.Message; }
    rec.DurationMs = sw.ElapsedMilliseconds;
    RequestLog.Write(rec);
});

app.MapGet("/v1/requests", async (HttpContext ctx) =>
{
    if (!(await RequireAdmin(ctx)).Ok) return;
    int limit = int.TryParse(ctx.Request.Query["limit"], out int parsed) ? parsed : 50;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(RequestLog.Recent(limit, ctx.Request.Query["email"]).ToJsonString());
});

app.MapGet("/admin", () => Results.Content(AdminPage.Html, "text/html"));
app.MapPost("/admin/session/mint", async (HttpContext ctx) =>
{
    (bool ok, string email) = await RequireAdmin(ctx);
    if (!ok) return;
    string code = AdminSession.MintCode(email, ctx.Connection.RemoteIpAddress?.ToString() ?? "");
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(new JsonObject { ["code"] = code }.ToJsonString());
});
app.MapGet("/admin/enter", (HttpContext ctx) =>
{
    string code = ctx.Request.Query["code"].ToString();
    if (string.IsNullOrEmpty(code) || !AdminSession.TryConsumeCode(code,
        ctx.Connection.RemoteIpAddress?.ToString() ?? "", out string email))
        return Results.Content("<h3>Sign-in link expired or already used.</h3>Run CCADMIN in AutoCAD again.", "text/html");
    AdminSession.IssueCookie(ctx, email);
    return Results.Redirect("/admin");
});
app.MapPost("/admin/logout", (HttpContext ctx) => { AdminSession.ClearCookie(ctx); return Results.Ok(); });
app.MapGet("/admin/api/summary", async (HttpContext ctx) =>
{
    if (!(await RequireAdmin(ctx)).Ok) return;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(RequestLog.OverallSummary().ToJsonString());
});
app.MapGet("/admin/api/users", async (HttpContext ctx) =>
{
    if (!(await RequireAdmin(ctx)).Ok) return;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(RequestLog.UserSummary().ToJsonString());
});
app.MapGet("/admin/api/requests", async (HttpContext ctx) =>
{
    if (!(await RequireAdmin(ctx)).Ok) return;
    int limit = int.TryParse(ctx.Request.Query["limit"], out int parsed) ? parsed : 200;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(RequestLog.Recent(limit, ctx.Request.Query["email"]).ToJsonString());
});

app.Run();

async Task<(bool Ok, string Email)> RequireAdmin(HttpContext ctx)
{
    if (AdminSession.TryReadCookie(ctx, out string cookieEmail)) return (true, cookieEmail);
    string email;
    try { email = await GoogleVerifier.VerifyAsync(ctx.Request.Headers.Authorization); }
    catch (UnauthorizedAccessException ex)
    {
        await WriteJsonError(ctx, 401, ex.Message);
        return (false, "");
    }
    if (!AdminAuth.IsAdmin(email))
    {
        await WriteJsonError(ctx, 403, email + " is not on the admin list (ADMIN_EMAILS)");
        return (false, "");
    }
    return (true, email);
}

static async Task WriteJsonError(HttpContext ctx, int status, string message)
{
    ctx.Response.StatusCode = status;
    ctx.Response.ContentType = "application/json";
    await ctx.Response.WriteAsync(new JsonObject
    {
        ["type"] = "error",
        ["error"] = new JsonObject { ["type"] = "gateway_error", ["message"] = message },
    }.ToJsonString());
}

static async Task WriteCodexSse(HttpContext ctx, CodexTurn turn)
{
    ctx.Response.StatusCode = 200;
    ctx.Response.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    await Send(new JsonObject
    {
        ["type"] = "message_start",
        ["message"] = new JsonObject
        {
            ["id"] = "msg_codex_" + Guid.NewGuid().ToString("N"), ["type"] = "message",
            ["role"] = "assistant", ["model"] = "codex-cli", ["content"] = new JsonArray(),
            ["stop_reason"] = null,
            ["usage"] = new JsonObject { ["input_tokens"] = turn.InputTokens, ["output_tokens"] = 0 },
        },
    });
    int index = 0;
    if (!string.IsNullOrEmpty(turn.Text))
    {
        await Send(new JsonObject { ["type"] = "content_block_start", ["index"] = index,
            ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } });
        foreach (string chunk in Chunk(turn.Text, 1200))
            await Send(new JsonObject { ["type"] = "content_block_delta", ["index"] = index,
                ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = chunk } });
        await Send(new JsonObject { ["type"] = "content_block_stop", ["index"] = index++ });
    }
    foreach (CodexToolCall call in turn.ToolCalls)
    {
        string toolId = "toolu_codex_" + Guid.NewGuid().ToString("N");
        await Send(new JsonObject { ["type"] = "content_block_start", ["index"] = index,
            ["content_block"] = new JsonObject { ["type"] = "tool_use", ["id"] = toolId,
                ["name"] = call.Name, ["input"] = new JsonObject() } });
        await Send(new JsonObject { ["type"] = "content_block_delta", ["index"] = index,
            ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = call.Input.ToJsonString() } });
        await Send(new JsonObject { ["type"] = "content_block_stop", ["index"] = index++ });
    }
    await Send(new JsonObject
    {
        ["type"] = "message_delta",
        ["delta"] = new JsonObject { ["stop_reason"] = turn.ToolCalls.Count > 0 ? "tool_use" : "end_turn" },
        ["usage"] = new JsonObject { ["output_tokens"] = turn.OutputTokens },
    });
    await Send(new JsonObject { ["type"] = "message_stop" });

    async Task Send(JsonObject item)
    {
        await ctx.Response.WriteAsync("data: " + item.ToJsonString() + "\n\n", ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }
    static IEnumerable<string> Chunk(string value, int maxLength)
    {
        for (int offset = 0; offset < value.Length; offset += maxLength)
            yield return value.Substring(offset, Math.Min(maxLength, value.Length - offset));
    }
}

static (int Count, string UserText) SummarizeMessages(JsonObject body)
{
    if (body["messages"] is not JsonArray messages) return (0, "");
    string text = "";
    for (int i = messages.Count - 1; i >= 0; i--)
    {
        if (messages[i] is not JsonObject message || message["role"]?.GetValue<string>() != "user") continue;
        if (message["content"] is JsonArray blocks)
        {
            foreach (JsonNode? block in blocks)
                if (block is JsonObject item && item["type"]?.GetValue<string>() == "text")
                { text = item["text"]?.GetValue<string>() ?? ""; break; }
        }
        else if (message["content"] != null)
        {
            try { text = message["content"]!.GetValue<string>(); } catch { }
        }
        break;
    }
    return (messages.Count, text.Length > 300 ? text.Substring(0, 300) + "..." : text);
}
