using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

namespace CarsonGateway;

/// <summary>One logged gateway request — written after the relay finishes (or fails).</summary>
internal sealed class RequestRecord
{
    public string TsUtc = DateTime.UtcNow.ToString("o");
    public string Email = "";
    public string Ip = "";
    public string ClientVersion = "";
    public string Model = "";
    public int Status;
    public string StopReason = "";
    public int InputTokens;
    public int CacheReadTokens;
    public int CacheWriteTokens;
    public int OutputTokens;
    public long DurationMs;
    public int MessageCount;
    public string UserText = "";
    public string Error = "";
}

/// <summary>
/// Stores every user request: a queryable summary row in SQLite (who, when, model, tokens,
/// outcome) plus — LOG_FULL_REQUESTS (default on, dev) — the complete request body appended to a
/// per-day JSONL file, so a misbehaving turn can be replayed exactly. Everything lives on the
/// mounted /data volume and survives container rebuilds.
/// NOTE for launch: full bodies contain the customer's drawing data — turn LOG_FULL_REQUESTS
/// off (or get consent) before real users touch this.
/// </summary>
internal static class RequestLog
{
    private static string dataDir = "/data";
    private static readonly object JsonlGate = new();

    private static string DbPath => Path.Combine(dataDir, "carson-gateway.db");

    private static bool LogFullRequests =>
        !string.Equals(Environment.GetEnvironmentVariable("LOG_FULL_REQUESTS"), "false",
            StringComparison.OrdinalIgnoreCase);

    internal static void Init(string dir)
    {
        dataDir = dir;
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(dataDir, "requests"));

        using var conn = new SqliteConnection("Data Source=" + DbPath);
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = @"
            CREATE TABLE IF NOT EXISTS requests (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts_utc TEXT NOT NULL,
                email TEXT NOT NULL,
                ip TEXT,
                client_version TEXT,
                model TEXT,
                status INTEGER,
                stop_reason TEXT,
                input_tokens INTEGER,
                cache_read_tokens INTEGER,
                cache_write_tokens INTEGER,
                output_tokens INTEGER,
                duration_ms INTEGER,
                message_count INTEGER,
                user_text TEXT,
                error TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_requests_ts ON requests(ts_utc);
            CREATE INDEX IF NOT EXISTS idx_requests_email ON requests(email);";
        cmd.ExecuteNonQuery();
    }

    internal static void Write(RequestRecord r)
    {
        using var conn = new SqliteConnection("Data Source=" + DbPath);
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO requests (ts_utc, email, ip, client_version, model, status, stop_reason,
                input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, duration_ms,
                message_count, user_text, error)
            VALUES ($ts, $email, $ip, $cv, $model, $status, $stop, $in, $cr, $cw, $out, $dur,
                $mc, $ut, $err)";
        cmd.Parameters.AddWithValue("$ts", r.TsUtc);
        cmd.Parameters.AddWithValue("$email", r.Email);
        cmd.Parameters.AddWithValue("$ip", r.Ip);
        cmd.Parameters.AddWithValue("$cv", r.ClientVersion);
        cmd.Parameters.AddWithValue("$model", r.Model);
        cmd.Parameters.AddWithValue("$status", r.Status);
        cmd.Parameters.AddWithValue("$stop", r.StopReason);
        cmd.Parameters.AddWithValue("$in", r.InputTokens);
        cmd.Parameters.AddWithValue("$cr", r.CacheReadTokens);
        cmd.Parameters.AddWithValue("$cw", r.CacheWriteTokens);
        cmd.Parameters.AddWithValue("$out", r.OutputTokens);
        cmd.Parameters.AddWithValue("$dur", r.DurationMs);
        cmd.Parameters.AddWithValue("$mc", r.MessageCount);
        cmd.Parameters.AddWithValue("$ut", r.UserText);
        cmd.Parameters.AddWithValue("$err", r.Error);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Append the complete request body to today's JSONL (one line per request).</summary>
    internal static void AppendFullBody(string email, string body)
    {
        if (!LogFullRequests)
            return;
        try
        {
            var line = new JsonObject
            {
                ["ts_utc"] = DateTime.UtcNow.ToString("o"),
                ["email"] = email,
                ["body"] = JsonNode.Parse(body),
            };
            string path = Path.Combine(dataDir, "requests",
                DateTime.UtcNow.ToString("yyyy-MM-dd") + ".jsonl");
            lock (JsonlGate)
                File.AppendAllText(path, line.ToJsonString() + "\n");
        }
        catch
        {
            // Logging must never break a live turn; the SQLite summary row still lands.
        }
    }

    /// <summary>Most recent rows for /v1/requests — newest first.</summary>
    internal static JsonArray Recent(int limit, string? email)
    {
        var rows = new JsonArray();
        using var conn = new SqliteConnection("Data Source=" + DbPath);
        conn.Open();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ts_utc, email, ip, client_version, model, status, stop_reason, " +
                          "input_tokens, cache_read_tokens, cache_write_tokens, output_tokens, " +
                          "duration_ms, message_count, user_text, error FROM requests " +
                          (string.IsNullOrEmpty(email) ? "" : "WHERE email = $email ") +
                          "ORDER BY id DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 500));
        if (!string.IsNullOrEmpty(email))
            cmd.Parameters.AddWithValue("$email", email);
        using SqliteDataReader rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            rows.Add(new JsonObject
            {
                ["ts_utc"] = rd.GetString(0),
                ["email"] = rd.GetString(1),
                ["ip"] = rd.GetString(2),
                ["client_version"] = rd.GetString(3),
                ["model"] = rd.GetString(4),
                ["status"] = rd.GetInt32(5),
                ["stop_reason"] = rd.GetString(6),
                ["input_tokens"] = rd.GetInt32(7),
                ["cache_read_tokens"] = rd.GetInt32(8),
                ["cache_write_tokens"] = rd.GetInt32(9),
                ["output_tokens"] = rd.GetInt32(10),
                ["duration_ms"] = rd.GetInt64(11),
                ["message_count"] = rd.GetInt32(12),
                ["user_text"] = rd.GetString(13),
                ["error"] = rd.GetString(14),
            });
        }
        return rows;
    }
}
