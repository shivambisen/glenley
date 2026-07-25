using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CarsonGateway;

/// <summary>
/// Development-only bridge to a Codex CLI login. The desktop client still sends the established
/// Anthropic-shaped conversation and tool schema; this class converts that payload to a constrained
/// Codex invocation and returns a provider-neutral result for Program.cs to relay as SSE.
///
/// This deliberately does not treat a ChatGPT/Codex subscription as production server credentials.
/// Production must use an OpenAI API integration and an OPENAI_API_KEY, rather than this CLI bridge.
/// </summary>
internal static class CodexCli
{
    private const int MaxAttachedImageBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan InvocationTimeout = TimeSpan.FromMinutes(10);

    internal static string Mode => "codex-cli";

    internal static string DescribeReadiness()
    {
        string executable = Environment.GetEnvironmentVariable("CODEX_CLI_PATH") ?? "codex";
        string home = CodexHome;
        string authFile = Path.Combine(home, "auth.json");
        if (!File.Exists(authFile))
            return "NOT READY - Codex login not found at " + authFile +
                   "; run `codex login` on the host before starting the gateway";

        return "ready (Codex CLI: " + executable + ")";
    }

    internal static async Task<CodexTurn> RunAsync(JsonObject request, CancellationToken cancellationToken)
    {
        List<string> images = ExtractImages(request);
        string outputPath = Path.Combine(Path.GetTempPath(), "carson-codex-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("CODEX_CLI_PATH") ?? "codex",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("exec");
            start.ArgumentList.Add("--ephemeral");
            start.ArgumentList.Add("--json");
            start.ArgumentList.Add("--skip-git-repo-check");
            start.ArgumentList.Add("--sandbox");
            start.ArgumentList.Add("read-only");
            start.ArgumentList.Add("--ask-for-approval");
            start.ArgumentList.Add("never");
            start.ArgumentList.Add("--output-schema");
            start.ArgumentList.Add("/app/codex-output-schema.json");
            start.ArgumentList.Add("--output-last-message");
            start.ArgumentList.Add(outputPath);
            start.ArgumentList.Add("-C");
            string workdir = Environment.GetEnvironmentVariable("CODEX_WORKDIR") ??
                Path.Combine(Path.GetTempPath(), "carson-codex-workspace");
            Directory.CreateDirectory(workdir);
            start.ArgumentList.Add(workdir);
            string? model = Environment.GetEnvironmentVariable("CARSON_CODEX_MODEL");
            if (!string.IsNullOrWhiteSpace(model))
            {
                start.ArgumentList.Add("--model");
                start.ArgumentList.Add(model);
            }
            foreach (string image in images)
            {
                start.ArgumentList.Add("--image");
                start.ArgumentList.Add(image);
            }
            start.ArgumentList.Add(BuildPrompt(request, images.Count));

            using Process process = Process.Start(start)
                ?? throw new InvalidOperationException("could not start the Codex CLI");
            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(InvocationTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                TryKill(process);
                throw new TimeoutException("Codex CLI did not finish within " + InvocationTimeout.TotalMinutes + " minutes");
            }
            catch
            {
                TryKill(process);
                throw;
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            if (process.ExitCode != 0)
                throw new InvalidOperationException("Codex CLI failed (exit " + process.ExitCode + "): " +
                    SummarizeFailure(stderr, stdout));
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Codex CLI completed without a final response file");

            JsonObject? result;
            try { result = JsonNode.Parse(await File.ReadAllTextAsync(outputPath, cancellationToken)) as JsonObject; }
            catch (Exception ex) { throw new InvalidOperationException("Codex CLI returned invalid structured output: " + ex.Message); }
            if (result == null)
                throw new InvalidOperationException("Codex CLI returned a non-object structured response");

            string text = result["text"]?.GetValue<string>() ?? string.Empty;
            var calls = new List<CodexToolCall>();
            if (result["tool_calls"] is JsonArray array)
            {
                foreach (JsonNode? item in array)
                {
                    if (item is not JsonObject call)
                        continue;
                    string name = call["name"]?.GetValue<string>() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    calls.Add(new CodexToolCall(
                        name,
                        call["input"] as JsonObject ?? new JsonObject()));
                }
            }

            int inputTokens = Math.Max(1, BuildPrompt(request, images.Count).Length / 4);
            int outputTokens = Math.Max(1, (text.Length + calls.Sum(c => c.Input.ToJsonString().Length)) / 4);
            return new CodexTurn(text, calls, inputTokens, outputTokens);
        }
        finally
        {
            TryDelete(outputPath);
            foreach (string image in images)
                TryDelete(image);
        }
    }

    private static string BuildPrompt(JsonObject request, int imageCount)
    {
        var portable = new JsonObject
        {
            ["system"] = TextOnlyClone(request["system"]),
            ["messages"] = TextOnlyClone(request["messages"]),
            ["tools"] = TextOnlyClone(request["tools"]),
        };
        return """
You are the Glenley AutoCAD architectural drafting assistant. You are serving an existing chat
client through a compatibility gateway. Answer the user using the supplied drawing context.

Never run shell commands, inspect files, modify files, or act as a coding agent. The workspace is
intentionally empty. To perform a drawing action, return one or more calls from the supplied tools;
do not invent tool names or arguments. If the request is ambiguous, ask a concise question in text
and do not call a mutating tool. Tool results in the message history are authoritative.

Return exactly the requested JSON schema: `text` is what the user sees and `tool_calls` is the list
of AutoCAD tool calls. Use an empty tool_calls list for a normal answer. Attached images, if any,
are floor-plan images referenced by the conversation; analyze them as drawing input.

Compatibility payload (Anthropic-shaped, with image bytes removed):
""" + portable.ToJsonString(new JsonSerializerOptions { WriteIndented = false }) +
"\nAttached image count: " + imageCount + ".";
    }

    private static JsonNode? TextOnlyClone(JsonNode? source)
    {
        JsonNode? clone = source?.DeepClone();
        if (clone is JsonArray array)
        {
            foreach (JsonNode? item in array)
                RemoveImageData(item);
        }
        else
            RemoveImageData(clone);
        return clone;
    }

    private static void RemoveImageData(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            if (string.Equals(obj["type"]?.GetValue<string>(), "image", StringComparison.Ordinal)
                && obj["source"] is JsonObject source)
            {
                source["data"] = "[attached separately]";
            }
            foreach (KeyValuePair<string, JsonNode?> property in obj.ToList())
                RemoveImageData(property.Value);
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? item in array)
                RemoveImageData(item);
        }
    }

    private static List<string> ExtractImages(JsonObject request)
    {
        var paths = new List<string>();
        CollectImages(request, paths);
        return paths;
    }

    private static void CollectImages(JsonNode? node, List<string> paths)
    {
        if (node is JsonObject obj)
        {
            if (string.Equals(obj["type"]?.GetValue<string>(), "image", StringComparison.Ordinal)
                && obj["source"] is JsonObject source
                && string.Equals(source["type"]?.GetValue<string>(), "base64", StringComparison.Ordinal))
            {
                string data = source["data"]?.GetValue<string>() ?? string.Empty;
                string mediaType = source["media_type"]?.GetValue<string>() ?? "image/png";
                byte[] bytes;
                try { bytes = Convert.FromBase64String(data); }
                catch { throw new InvalidOperationException("request contains an invalid base64 image"); }
                if (bytes.Length == 0 || bytes.Length > MaxAttachedImageBytes)
                    throw new InvalidOperationException("attached image must be between 1 byte and 16 MB");
                string extension = mediaType switch
                {
                    "image/jpeg" => ".jpg",
                    "image/webp" => ".webp",
                    "image/gif" => ".gif",
                    _ => ".png",
                };
                string path = Path.Combine(Path.GetTempPath(), "carson-image-" + Guid.NewGuid().ToString("N") + extension);
                File.WriteAllBytes(path, bytes);
                paths.Add(path);
            }
            foreach (KeyValuePair<string, JsonNode?> property in obj)
                CollectImages(property.Value, paths);
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? item in array)
                CollectImages(item, paths);
        }
    }

    private static string SummarizeFailure(string stderr, string stdout)
    {
        string value = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        value = value.Trim();
        return value.Length <= 800 ? value : value.Substring(0, 800) + "...";
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string CodexHome => Environment.GetEnvironmentVariable("CODEX_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
}

internal sealed record CodexToolCall(string Name, JsonObject Input);
internal sealed record CodexTurn(string Text, List<CodexToolCall> ToolCalls, int InputTokens, int OutputTokens);
