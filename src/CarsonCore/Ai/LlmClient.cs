#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace CarsonCore
{
    /// <summary>
    /// Stage 14 (ported from old Carson's Server.cs, without the HttpListener — the palette talks
    /// to this class directly): the Anthropic /v1/messages bridge with STREAMING and PROMPT
    /// CACHING. One call = one assistant turn; deltas, token usage and errors are pushed to the
    /// caller through an event callback (the palette forwards them to the web UI).
    ///
    /// Prompt caching (what keeps a growing conversation cheap): ephemeral breakpoints cache the
    /// request PREFIX at Anthropic's end — a cache read bills ~0.1x the input rate, a write ~1.25x.
    ///   - the static system prompt gets a breakpoint (it never changes → cache hit every turn);
    ///   - the per-turn drawing summary goes AFTER that breakpoint, so a changed drawing never
    ///     busts the system cache;
    ///   - the LAST message gets a moving-tail breakpoint, so on the next turn the entire prior
    ///     conversation is a cache read and only the newest delta is full-price.
    /// (Tools will get their own breakpoint in Stage 15; the plumbing already supports it.)
    /// </summary>
    internal static class LlmClient
    {
        private const string AnthropicUrl = "https://api.anthropic.com/v1/messages";
        // Gateway development builds use Codex CLI; it ignores this metadata model field but the
        // palette should not report the retired Claude default to testers.
        private const string DefaultModel = "codex-cli";
        private const int MaxTokens = 8192;
        // Field fix — thinking turns TERMINATED mid-task: max_tokens is shared between the
        // thinking budget and the visible output, so 8192 let a deep design turn burn its whole
        // allowance on reasoning and truncate the tool call. Thinking mode gets real headroom.
        private const int MaxTokensThinking = 32000;

        // Cost accounting (badges): base $/MTok for the default model; cache writes ~1.25x,
        // cache reads ~0.1x of the input rate — the multiplier is what makes caching a saving.
        private const double InputUsdPerMTok = 3.0;
        private const double OutputUsdPerMTok = 15.0;
        private const double CacheWriteMultiplier = 1.25;
        private const double CacheReadMultiplier = 0.1;
        private const double UsdToInr = 90.0;
        private const int ApproxContextWindowTokens = 200_000;

        private static readonly HttpClient Http = new HttpClient
        {
            // Streaming responses can legitimately run for minutes; per-request cancellation
            // (not implemented yet) is the right way to abort, not a short client timeout.
            Timeout = TimeSpan.FromMinutes(10)
        };

        /// <summary>claude model id — env CARSON_LLM_MODEL, else HKCU\Software\CarsonCore\LlmModel,
        /// else the latest Sonnet.</summary>
        internal static string Model
        {
            get
            {
                string? m = Environment.GetEnvironmentVariable("CARSON_LLM_MODEL");
                if (!string.IsNullOrWhiteSpace(m)) return m!;
                try { m = Registry.CurrentUser.OpenSubKey(@"Software\CarsonCore")?.GetValue("LlmModel") as string; }
                catch { m = null; }
                return string.IsNullOrWhiteSpace(m) ? DefaultModel : m!;
            }
        }

        /// <summary>Palette speed toggle — "quick" (thinking off, low effort: fast tool-call turns
        /// for routine drafting) or "thinking" (adaptive thinking, high effort: deeper reasoning
        /// for ambiguous/complex requests). env CARSON_LLM_MODE, else HKCU\Software\CarsonCore\LlmMode,
        /// else "quick" (most palette turns are routine draw/edit calls, not hard reasoning).</summary>
        internal static string Mode
        {
            get
            {
                string? v = Environment.GetEnvironmentVariable("CARSON_LLM_MODE");
                if (!string.IsNullOrWhiteSpace(v)) return v!;
                try { v = Registry.CurrentUser.OpenSubKey(@"Software\CarsonCore")?.GetValue("LlmMode") as string; }
                catch { v = null; }
                return string.Equals(v, "thinking", StringComparison.OrdinalIgnoreCase) ? "thinking" : "quick";
            }
        }

        /// <summary>Persist the palette's quick/thinking toggle.</summary>
        internal static void SetMode(string mode)
        {
            string v = string.Equals(mode, "thinking", StringComparison.OrdinalIgnoreCase) ? "thinking" : "quick";
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\CarsonCore");
                key.SetValue("LlmMode", v);
            }
            catch { /* registry unavailable — falls back to the in-process default next read */ }
        }

        /// <summary>One assistant turn: POSTs the conversation, streams the reply. Every stream
        /// event is pushed to <paramref name="onEvent"/>: {type:"text", content} deltas,
        /// {type:"token_usage", …} accounting (with the cache breakdown for the badges). Returns
        /// the completed assistant content blocks (append them to the history as the assistant
        /// message) and the stop reason. Pass <paramref name="tools"/> (Anthropic tool schemas) to
        /// let the model call them — stop reason "tool_use" then carries tool_use blocks in the
        /// content (the Stage-17 executor loop). Throws on transport/HTTP errors — the caller
        /// reports.</summary>
        internal static async Task<(JsonArray Content, string StopReason)> ChatTurnAsync(
            JsonArray messages, string systemPrompt, string? contextBlock, Action<JsonObject> onEvent,
            JsonArray? tools = null, int maxTokens = MaxTokens)
        {
            string payload = BuildBody(messages, systemPrompt, contextBlock, tools, maxTokens).ToJsonString();

            // Proactively refresh whichever token authenticates the next hop — the Google session
            // toward the gateway, or the direct subscription token — so we don't even send a
            // request that's destined to 401.
            if (LlmAuth.UseGateway)
                _ = await GoogleAuth.GetIdTokenAsync();
            else
                await LlmAuth.EnsureFreshTokenAsync(force: false);

            HttpResponseMessage response;
            try
            {
                response = await SendAsync(payload);
            }
            catch (HttpRequestException)
            {
                // Transient transport hiccup ("an error occurred while sending the request") —
                // one retry after a beat before surfacing it to the user.
                await Task.Delay(1200);
                response = await SendAsync(payload);
            }
            // Tokens expire; on an auth rejection force a refresh and retry once (gateway mode
            // refreshes the Google id_token, direct mode the subscription OAuth token).
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
                if (LlmAuth.UseGateway)
                {
                    response.Dispose();
                    _ = await GoogleAuth.GetIdTokenAsync(forceRefresh: true);
                    response = await SendAsync(payload);
                }
                else if (LlmAuth.UseSubscription)
                {
                    response.Dispose();
                    LlmAuth.InvalidateSubscriptionToken();
                    await LlmAuth.EnsureFreshTokenAsync(force: true);
                    response = await SendAsync(payload);
                }
            }

            using HttpResponseMessage scope = response;
            if (!response.IsSuccessStatusCode)
            {
                string detail = string.Empty;
                try { detail = await response.Content.ReadAsStringAsync(); } catch { }
                if (detail.Length > 600) detail = detail.Substring(0, 600) + "…";
                // An auth rejection that SURVIVED the forced refresh above means the stored
                // refresh token is dead too — only a real re-login fixes that. Say so plainly.
                bool authFail = response.StatusCode == HttpStatusCode.Unauthorized
                                || response.StatusCode == HttpStatusCode.Forbidden;
                // FIELD FIX — an 'untrusted aud claim' rejection means the gateway's GOOGLE_CLIENT_ID
                // does not match the OAuth client this machine signs in with (a server-side config
                // mismatch, e.g. after switching OAuth client types). Re-signing in mints a token with
                // the SAME client_id every time, so it can never fix this — but the generic "sign in
                // again" hint below told the dev to do exactly that, and in the field they did, and
                // hit the identical error immediately. Distinguish it explicitly.
                bool audMismatch = authFail && LlmAuth.UseGateway
                                   && detail.IndexOf("aud", StringComparison.OrdinalIgnoreCase) >= 0
                                   && detail.IndexOf("untrusted", StringComparison.OrdinalIgnoreCase) >= 0;
                // FIELD FIX — a 404/405 with an EMPTY body from gateway mode means the request never
                // reached the Glenley Gateway app at all: something in front of the domain (DNS
                // forwarding/parking, a load balancer, a proxy) answered instead. That reads nothing
                // like a sign-in failure, but the bare "gateway 405:" message gave no way to tell the
                // two apart — a dev spent real time re-signing-in against a DNS problem.
                bool routingFail = LlmAuth.UseGateway && detail.Length == 0
                                   && (response.StatusCode == HttpStatusCode.NotFound
                                       || response.StatusCode == HttpStatusCode.MethodNotAllowed);
                string hint = audMismatch
                    ? " — this is NOT fixable by signing in again: the gateway's GOOGLE_CLIENT_ID does " +
                      "not match the OAuth client this machine uses (CARSON_GOOGLE_CLIENT_ID) to sign " +
                      "in — update the gateway's .env on the server to the SAME Desktop-app client ID " +
                      "this machine has, then restart it (docker compose up -d --build)"
                    : authFail && LlmAuth.UseGateway
                    ? " — the gateway rejected the sign-in; click the account chip in the palette " +
                      "header to sign in with Google again"
                    : authFail && LlmAuth.UseSubscription
                    ? " — the subscription token was rejected and auto-refresh could not obtain a new one; " +
                      "run `claude` once to sign in again, or set CARSON_LLM_PROVIDER=api"
                    : routingFail
                    ? $" — {LlmAuth.GatewayUrl} answered with an EMPTY {(int)response.StatusCode}, which the " +
                      "Glenley Gateway app never returns; something in front of the domain (DNS forwarding/" +
                      "parking, a load balancer, a proxy) is intercepting the request before it reaches the " +
                      "gateway container. This is NOT a sign-in problem — verify the domain's DNS routes " +
                      "directly to the gateway, then confirm the container answers (curl its /health)"
                    : string.Empty;
                string who = LlmAuth.UseGateway ? "Glenley gateway" : "Anthropic API";
                throw new InvalidOperationException($"{who} {(int)response.StatusCode}: {detail}{hint}");
            }

            using Stream stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var usage = new UsageTracker();
            var contentBlocks = new JsonArray();
            var pending = new Dictionary<int, PendingContentBlock>();
            string stopReason = string.Empty;
            string? streamError = null;

            while (await reader.ReadLineAsync() is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal))
                    continue;
                string data = line.Substring(6);
                if (string.IsNullOrWhiteSpace(data))
                    continue;
                ReadSseData(data, pending, contentBlocks, onEvent, usage, v => stopReason = v,
                            e => streamError = e);
            }

            // A dropped stream can leave blocks without their content_block_stop — flush them.
            foreach (PendingContentBlock p in pending.Values)
            {
                JsonObject? block = p.ToContentBlock();
                if (block != null)
                    contentBlocks.Add(block);
            }

            // An in-stream error event (overload, mid-stream abort) that produced NO content must
            // SURFACE, not return as an empty reply — in the field the discarded error read as
            // "the vision reply was empty" with the real cause invisible. Partial content still
            // returns (the palette already showed the error via onEvent and the turn continues).
            if (contentBlocks.Count == 0 && streamError != null)
                throw new InvalidOperationException("Anthropic stream error: " + streamError);

            return (contentBlocks, stopReason);
        }

        // ---- request building ----

        private static async Task<HttpResponseMessage> SendAsync(string payload)
        {
            HttpRequestMessage request;
            if (LlmAuth.UseGateway)
            {
                // Ship path: the Glenley Gateway (server/) holds the Anthropic credentials and
                // logs the request; this machine only proves WHO is asking (Google id_token).
                // The gateway relays Anthropic's SSE verbatim, so everything downstream of here
                // (stream parsing, usage badges) is identical in both modes.
                request = new HttpRequestMessage(HttpMethod.Post, LlmAuth.GatewayUrl + "/v1/turn");
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", await GoogleAuth.GetIdTokenAsync());
                request.Headers.Add("x-carson-client",
                    Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "");
            }
            else
            {
                request = new HttpRequestMessage(HttpMethod.Post, AnthropicUrl);
                LlmAuth.ApplyAuth(request, "prompt-caching-2024-07-31");
            }
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        }

        private static JsonObject BuildBody(JsonArray messages, string systemPrompt, string? contextBlock,
            JsonArray? tools = null, int maxTokens = MaxTokens)
        {
            JsonArray msgs = messages.DeepClone() as JsonArray ?? new JsonArray();
            MarkMessagesForCaching(msgs);

            // Static prompt CACHED; the volatile drawing summary AFTER the breakpoint so its
            // changes never invalidate the cached prefix.
            var system = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = systemPrompt,
                    ["cache_control"] = new JsonObject { ["type"] = "ephemeral" }
                }
            };
            if (!string.IsNullOrWhiteSpace(contextBlock))
                system.Add(new JsonObject { ["type"] = "text", ["text"] = contextBlock });

            var body = new JsonObject
            {
                ["model"] = Model,
                ["max_tokens"] = Math.Max(1, maxTokens),
                ["stream"] = true,
                ["system"] = system,
                ["messages"] = msgs
            };

            // Quick/Thinking toggle (chat.html mode chip). Sonnet 5 runs adaptive thinking by
            // default when "thinking" is omitted — fine for "Thinking" mode, but that's the wrong
            // default for routine draw/edit turns, so "Quick" disables it explicitly and drops
            // effort to "low" for fast, cheap tool-call turns. "Thinking" asks for the deepest
            // reasoning Sonnet 5 offers on agentic/tool-calling work.
            bool quick = string.Equals(Mode, "quick", StringComparison.OrdinalIgnoreCase);
            body["thinking"] = new JsonObject { ["type"] = quick ? "disabled" : "adaptive" };
            body["output_config"] = new JsonObject { ["effort"] = quick ? "low" : "xhigh" };
            if (!quick)
                body["max_tokens"] = Math.Max(maxTokens, MaxTokensThinking);

            // Tool definitions are static per build — a breakpoint on the LAST tool caches the
            // whole tools block (it precedes system in Anthropic's prompt order, so the system
            // breakpoint alone would not cover it).
            if (tools is { Count: > 0 })
            {
                JsonArray t = tools.DeepClone() as JsonArray ?? new JsonArray();
                if (t[t.Count - 1] is JsonObject lastTool)
                    lastTool["cache_control"] = new JsonObject { ["type"] = "ephemeral" };
                body["tools"] = t;
            }

            // Gateway mode sends the body as-is — the gateway applies the upstream-specific
            // mutations (e.g. the subscription identity block) with the credentials it holds.
            if (!LlmAuth.UseGateway)
                LlmAuth.FinalizeBody(body);
            return body;
        }

        // Incremental prompt caching. Every turn re-sends the WHOLE growing message array;
        // without a breakpoint on the messages that history bills at full input price each time.
        // Marking the LAST message ephemeral caches the entire prefix (system + every prior
        // message), so the next turn reads it from cache (~10% price) and only the newest delta
        // is full price. We mutate only the per-request clone, so the live history stays free of
        // stale markers.
        private static void MarkMessagesForCaching(JsonArray messages)
        {
            if (messages.Count == 0 || messages[messages.Count - 1] is not JsonObject last)
                return;

            var ephemeral = new JsonObject { ["type"] = "ephemeral" };
            if (last["content"] is JsonArray arr && arr.Count > 0)
            {
                if (arr[arr.Count - 1] is JsonObject block)
                    block["cache_control"] = ephemeral;
            }
            else
            {
                // String content (a plain user message) → wrap as a single text block so the
                // cache_control marker has somewhere to attach.
                string text = last["content"]?.GetValue<string>() ?? string.Empty;
                last["content"] = new JsonArray
                {
                    new JsonObject { ["type"] = "text", ["text"] = text, ["cache_control"] = ephemeral }
                };
            }
        }

        // ---- SSE stream parsing ----

        /// <summary>Eval hook: drive canned SSE data payloads through the REAL stream assembler
        /// and return the finished content blocks — the regression seam proving thinking blocks
        /// (and their signatures) survive into the assistant history instead of being dropped.</summary>
        internal static JsonArray ParseSseForTest(IEnumerable<string> dataPayloads)
        {
            var pending = new Dictionary<int, PendingContentBlock>();
            var blocks = new JsonArray();
            var usage = new UsageTracker();
            foreach (string d in dataPayloads)
                ReadSseData(d, pending, blocks, _ => { }, usage, _ => { }, _ => { });
            foreach (PendingContentBlock p in pending.Values)
            {
                JsonObject? b = p.ToContentBlock();
                if (b != null)
                    blocks.Add(b);
            }
            return blocks;
        }

        private static void ReadSseData(
            string data,
            Dictionary<int, PendingContentBlock> pending,
            JsonArray contentBlocks,
            Action<JsonObject> onEvent,
            UsageTracker usage,
            Action<string> setStopReason,
            Action<string> setStreamError)
        {
            JsonObject? item;
            try { item = JsonNode.Parse(data) as JsonObject; }
            catch (JsonException) { return; }
            if (item == null)
                return;

            string type = item["type"]?.GetValue<string>() ?? string.Empty;
            if (type == "message_start" && item["message"] is JsonObject message)
            {
                if (message["usage"] is JsonObject startUsage)
                    usage.Update(startUsage, onEvent);
            }
            else if (type == "content_block_start")
            {
                int index = item["index"]?.GetValue<int>() ?? 0;
                if (item["content_block"] is JsonObject block)
                    pending[index] = PendingContentBlock.FromStartBlock(block);
            }
            else if (type == "content_block_delta")
            {
                int index = item["index"]?.GetValue<int>() ?? 0;
                if (!pending.TryGetValue(index, out PendingContentBlock? p)
                    || item["delta"] is not JsonObject delta)
                    return;

                string deltaType = delta["type"]?.GetValue<string>() ?? string.Empty;
                if (deltaType == "input_json_delta")
                {
                    p.InputJson.Append(delta["partial_json"]?.GetValue<string>() ?? string.Empty);
                }
                else if (deltaType == "text_delta")
                {
                    string text = delta["text"]?.GetValue<string>() ?? string.Empty;
                    p.Text.Append(text);
                    if (text.Length > 0)
                        onEvent(new JsonObject { ["type"] = "text", ["content"] = text });
                }
                else if (deltaType == "thinking_delta")
                {
                    p.Text.Append(delta["thinking"]?.GetValue<string>() ?? string.Empty);
                }
                else if (deltaType == "signature_delta")
                {
                    p.Signature.Append(delta["signature"]?.GetValue<string>() ?? string.Empty);
                }
            }
            else if (type == "content_block_stop")
            {
                int index = item["index"]?.GetValue<int>() ?? 0;
                if (pending.TryGetValue(index, out PendingContentBlock? p))
                {
                    pending.Remove(index);
                    JsonObject? block = p.ToContentBlock();
                    if (block != null)
                        contentBlocks.Add(block);
                }
            }
            else if (type == "message_delta" && item["delta"] is JsonObject messageDelta)
            {
                if (item["usage"] is JsonObject deltaUsage)
                    usage.Update(deltaUsage, onEvent);

                string? stop = messageDelta["stop_reason"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(stop))
                    setStopReason(stop!);
            }
            else if (type == "error")
            {
                string msg = (item["error"] as JsonObject)?["message"]?.GetValue<string>() ?? "stream error";
                onEvent(new JsonObject { ["type"] = "error", ["error"] = msg });
                setStreamError(msg);
            }
        }

        // ---- token / cache accounting (drives the per-message badges) ----

        private sealed class UsageTracker
        {
            // Anthropic reports the input side in three buckets; total = new + cache write + read.
            private int lastNewInputTokens;    // billed at full input rate
            private int lastCacheWriteTokens;  // cache_creation_input_tokens, ~1.25x
            private int lastCacheReadTokens;   // cache_read_input_tokens, ~0.1x (the savings)
            private int lastInputTokens;
            private int lastOutputTokens;
            private double sessionCostInr;
            private double currentCallCostInr;

            public void Update(JsonObject usage, Action<JsonObject> onEvent)
            {
                int newInput = ReadInt(usage, "input_tokens");
                int cacheWrite = ReadInt(usage, "cache_creation_input_tokens");
                int cacheRead = ReadInt(usage, "cache_read_input_tokens");
                int inputTokens = newInput + cacheWrite + cacheRead;
                int outputTokens = ReadInt(usage, "output_tokens");

                // input_tokens arrives once per call (message_start); message_delta only carries
                // the running output count.
                if (inputTokens > 0)
                {
                    lastNewInputTokens = newInput;
                    lastCacheWriteTokens = cacheWrite;
                    lastCacheReadTokens = cacheRead;
                    lastInputTokens = inputTokens;
                    lastOutputTokens = 0;
                    currentCallCostInr = 0;
                }
                if (outputTokens > 0)
                    lastOutputTokens = outputTokens;

                double callCostInr = CostInr(lastNewInputTokens, lastCacheWriteTokens, lastCacheReadTokens, lastOutputTokens);
                sessionCostInr += Math.Max(0, callCostInr - currentCallCostInr);
                currentCallCostInr = callCostInr;
                double contextPct = Math.Min(100.0, (lastInputTokens + lastOutputTokens) * 100.0 / ApproxContextWindowTokens);
                string verdict = lastCacheReadTokens > 0 ? "HIT" : (lastCacheWriteTokens > 0 ? "WRITE" : "MISS");

                onEvent(new JsonObject
                {
                    ["type"] = "token_usage",
                    ["cache"] = verdict,
                    ["input_tokens"] = lastInputTokens,
                    ["output_tokens"] = lastOutputTokens,
                    ["new_input_tokens"] = lastNewInputTokens,
                    ["cache_read_tokens"] = lastCacheReadTokens,
                    ["cache_creation_tokens"] = lastCacheWriteTokens,
                    ["context_pct"] = contextPct,
                    ["cost_inr"] = callCostInr,
                    ["session_cost_inr"] = sessionCostInr
                });
            }

            private static int ReadInt(JsonObject obj, string name)
                => obj.TryGetPropertyValue(name, out JsonNode? node) && node != null ? node.GetValue<int>() : 0;

            private static double CostInr(int newInput, int cacheWrite, int cacheRead, int output)
            {
                double inputUsd = (newInput + cacheWrite * CacheWriteMultiplier + cacheRead * CacheReadMultiplier)
                                  * InputUsdPerMTok / 1_000_000.0;
                double outputUsd = output * OutputUsdPerMTok / 1_000_000.0;
                return (inputUsd + outputUsd) * UsdToInr;
            }
        }

        // ---- streamed content block assembly ----

        private sealed class PendingContentBlock
        {
            private PendingContentBlock(string type, string id, string name)
            {
                Type = type;
                Id = id;
                Name = name;
            }

            public string Type { get; }
            public string Id { get; }
            public string Name { get; }
            public StringBuilder Text { get; } = new StringBuilder();
            public StringBuilder InputJson { get; } = new StringBuilder();
            public StringBuilder Signature { get; } = new StringBuilder();
            private JsonObject? raw;   // redacted_thinking: the start block, preserved verbatim

            public static PendingContentBlock FromStartBlock(JsonObject block)
            {
                string type = block["type"]?.GetValue<string>() ?? string.Empty;
                var pending = new PendingContentBlock(
                    type,
                    block["id"]?.GetValue<string>() ?? string.Empty,
                    block["name"]?.GetValue<string>() ?? string.Empty);
                if (type == "text")
                    pending.Text.Append(block["text"]?.GetValue<string>() ?? string.Empty);
                else if (type == "redacted_thinking")
                    pending.raw = block.DeepClone() as JsonObject;
                return pending;
            }

            public JsonObject? ToContentBlock()
            {
                if (Type == "text")
                {
                    string text = Text.ToString();
                    return string.IsNullOrEmpty(text)
                        ? null
                        : new JsonObject { ["type"] = "text", ["text"] = text };
                }

                if (Type == "tool_use")
                {
                    // The Stage-17 executor runs these against the ToolRegistry.
                    JsonObject input;
                    try { input = JsonNode.Parse(InputJson.Length == 0 ? "{}" : InputJson.ToString()) as JsonObject ?? new JsonObject(); }
                    catch (JsonException) { input = new JsonObject(); }
                    return new JsonObject { ["type"] = "tool_use", ["id"] = Id, ["name"] = Name, ["input"] = input };
                }

                // FIELD FIX — thinking blocks were DROPPED here (fall-through to null), which is
                // what killed thinking-mode turns: with extended thinking + tool use the API
                // requires the assistant's thinking blocks (signature and all) to be sent back
                // with the tool results; a history missing them is rejected, the executor threw,
                // and the palette turn "just terminated". Preserve them exactly.
                if (Type == "thinking")
                    return new JsonObject
                    {
                        ["type"] = "thinking",
                        ["thinking"] = Text.ToString(),
                        ["signature"] = Signature.ToString(),
                    };
                if (Type == "redacted_thinking")
                    return raw;

                return null;
            }
        }
    }
}
