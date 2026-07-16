#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: CommandClass(typeof(CarsonCore.BrainCommands))]

namespace CarsonCore
{
    /// <summary>One architectural rule the brain can cite: the <see cref="Id"/> is what an answer
    /// quotes ("stair width 1000 &gt;= 900 [STAIR-01]"), the <see cref="Text"/> is the guidance a
    /// human wrote, and <see cref="Values"/> carries the checkable numbers so the Stage-26/27
    /// analysis engines can consume the SAME rule the LLM cites — one source of truth, plain data,
    /// headless-testable.</summary>
    internal sealed class KbRule
    {
        public string Id = "";
        public string Category = "";
        public string Text = "";
        public Dictionary<string, double> Values = new Dictionary<string, double>();
    }

    /// <summary>One desired-adjacency entry (Stage 27): for a building type, either rooms of type
    /// <see cref="A"/> should be NEAR rooms of type <see cref="B"/> ("near": share a wall or a
    /// door), or <see cref="A"/> must NOT open directly into <see cref="B"/> ("no-door").
    /// <see cref="Rule"/> is the KB rule the finding cites. Data, not code — the matrix lives in
    /// the same editable architect-rules.json as the rules.</summary>
    internal sealed class KbAdjacency
    {
        public string Building = "";
        public string Kind = "";        // "near" | "no-door"
        public string A = "";
        public string B = "";
        public string Rule = "";
    }

    /// <summary>
    /// Stage 25 — the architectural rules knowledge base (architect-brain.md §2). The KB is DATA,
    /// not code: a JSON rules file, shipped as an embedded default and overridable by a per-machine
    /// copy (<see cref="KbPath"/>, created/opened by CCBRAINKB) — so an office can extend or re-tune
    /// the rules to its local building code without recompiling anything. Parsing fails closed
    /// (garbage or an id-less rule throws — an uncitable rule is useless), but a BROKEN override
    /// file falls back to the built-in KB with a visible note rather than bricking the palette:
    /// fail-closed guards what the brain asserts, not whether the user can chat.
    /// </summary>
    internal static class RulesKb
    {
        /// <summary>The §2 categories the shipped KB must cover — asserted by the eval so a KB
        /// edit can never silently drop a whole reasoning area.</summary>
        internal static readonly string[] RequiredCategories =
            { "staircase", "circulation", "adjacency", "clearance", "room-size", "structural" };

        private const int MaxChars = 10000;   // a runaway KB must never crowd out drawing context

        /// <summary>The user-editable override. Per-machine (LocalAppData), not per-project:
        /// these are office/code standards, unlike the per-project .carsonrules.</summary>
        internal static string KbPath() => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CarsonCore", "architect-rules.json");

        /// <summary>The shipped default KB (embedded next to chat.html so NETLOAD needs no loose
        /// files).</summary>
        internal static string DefaultJson()
        {
            using Stream? s = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("CarsonCore.Ai.architect-rules.json");
            if (s == null)
                throw new InvalidOperationException("embedded architect-rules.json missing from the build");
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }

        /// <summary>Parse a KB document. Pure and fail-closed: not-JSON, a missing rules array,
        /// a rule without id/category/text, a duplicate id, or a non-numeric value all throw with
        /// the shape the author must produce — a rule the brain cannot cite unambiguously must
        /// never load half-way.</summary>
        internal static List<KbRule> Parse(string json)
        {
            const string shape = " — the KB must be { \"rules\": [ { \"id\": \"STAIR-01\", " +
                "\"category\": \"staircase\", \"text\": \"…\", \"values\": { \"min_width_mm\": 900 } } … ] } " +
                "with a unique id per rule (values optional, numbers only).";
            JsonNode? root;
            try { root = JsonNode.Parse(json); }
            catch (System.Exception ex)
            {
                throw new InvalidOperationException("architect rules KB is not valid JSON: " + ex.Message + shape);
            }
            if (!(root is JsonObject o) || !(o["rules"] is JsonArray arr) || arr.Count == 0)
                throw new InvalidOperationException("architect rules KB has no non-empty \"rules\" array" + shape);

            var rules = new List<KbRule>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonNode? n in arr)
            {
                if (!(n is JsonObject ro))
                    throw new InvalidOperationException("architect rules KB: every entry in \"rules\" must be an object" + shape);
                var rule = new KbRule
                {
                    Id = (ro["id"]?.GetValue<string>() ?? "").Trim(),
                    Category = (ro["category"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant(),
                    Text = (ro["text"]?.GetValue<string>() ?? "").Trim(),
                };
                if (rule.Id.Length == 0 || rule.Category.Length == 0 || rule.Text.Length == 0)
                    throw new InvalidOperationException("architect rules KB: a rule is missing id/category/text" + shape);
                if (!seen.Add(rule.Id))
                    throw new InvalidOperationException($"architect rules KB: duplicate rule id '{rule.Id}' — ids are what answers cite, they must be unique" + shape);
                if (ro["values"] is JsonObject vo)
                    foreach (KeyValuePair<string, JsonNode?> kv in vo)
                    {
                        try { rule.Values[kv.Key] = kv.Value!.GetValue<double>(); }
                        catch
                        {
                            throw new InvalidOperationException($"architect rules KB: rule '{rule.Id}' value '{kv.Key}' is not a number" + shape);
                        }
                    }
                rules.Add(rule);
            }
            return rules;
        }

        /// <summary>Parse the OPTIONAL "adjacency" section of a KB document (Stage 27's desired-
        /// adjacency matrix per building type). Absent section = empty list (older KB files stay
        /// valid); a malformed entry throws with the required shape — fail closed, like rules.</summary>
        internal static List<KbAdjacency> ParseAdjacency(string json)
        {
            const string shape = " — adjacency entries must be { \"building\": \"residential\", " +
                "\"kind\": \"near\"|\"no-door\", \"a\": \"kitchen\", \"b\": \"dining\", \"rule\": \"ADJ-01\" } " +
                "(rule optional).";
            JsonNode? root;
            try { root = JsonNode.Parse(json); }
            catch (System.Exception ex)
            {
                throw new InvalidOperationException("architect rules KB is not valid JSON: " + ex.Message + shape);
            }
            var list = new List<KbAdjacency>();
            if (!(root is JsonObject o) || !(o["adjacency"] is JsonArray arr))
                return list;
            foreach (JsonNode? n in arr)
            {
                if (!(n is JsonObject ao))
                    throw new InvalidOperationException("architect rules KB: every adjacency entry must be an object" + shape);
                var e = new KbAdjacency
                {
                    Building = (ao["building"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant(),
                    Kind = (ao["kind"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant(),
                    A = (ao["a"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant(),
                    B = (ao["b"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant(),
                    Rule = (ao["rule"]?.GetValue<string>() ?? "").Trim(),
                };
                if (e.Building.Length == 0 || e.A.Length == 0 || e.B.Length == 0
                    || (e.Kind != "near" && e.Kind != "no-door"))
                    throw new InvalidOperationException("architect rules KB: adjacency entry missing " +
                        "building/a/b or kind is not near|no-door" + shape);
                list.Add(e);
            }
            return list;
        }

        /// <summary>The adjacency matrix from <paramref name="overridePath"/> when present, else
        /// the embedded default — the same override/fallback contract as the rules.</summary>
        internal static List<KbAdjacency> LoadAdjacencyFrom(string? overridePath, out string note)
        {
            note = "";
            if (overridePath != null && File.Exists(overridePath))
            {
                try { return ParseAdjacency(File.ReadAllText(overridePath)); }
                catch (System.Exception ex)
                {
                    note = $"the KB override file ({overridePath}) failed to load its adjacency section — " +
                           $"built-in defaults in use: {ex.Message}";
                }
            }
            return ParseAdjacency(DefaultJson());
        }

        /// <summary>Load the KB from <paramref name="overridePath"/> when it exists, else the
        /// embedded default. A broken override falls back to the default and says so in
        /// <paramref name="note"/> (rendered into the prompt, so the author learns immediately).</summary>
        internal static List<KbRule> LoadFrom(string? overridePath, out string note)
        {
            note = "";
            if (overridePath != null && File.Exists(overridePath))
            {
                try { return Parse(File.ReadAllText(overridePath)); }
                catch (System.Exception ex)
                {
                    note = $"the KB override file ({overridePath}) failed to load and the BUILT-IN " +
                           $"defaults are in use instead — tell the user to fix it (CCBRAINKB opens it): {ex.Message}";
                }
            }
            return Parse(DefaultJson());
        }

        /// <summary>Render rules into the system-prompt block: grouped by category, every rule
        /// prefixed with its citable [ID], numeric values inline so the model quotes real numbers
        /// instead of remembering approximations.</summary>
        internal static string Render(List<KbRule> rules, string note)
        {
            var sb = new StringBuilder();
            sb.Append("RULES KB (the architectural rules you reason over — cite the [ID] of every " +
                      "rule you apply together with the measured value from the plan; when no rule " +
                      "covers a question say so instead of inventing one. Values are millimetres " +
                      "unless the key's suffix says otherwise; local building codes override these " +
                      "defaults. The user extends this KB with CCBRAINKB — no recompile.)");
            if (note.Length > 0)
                sb.Append("\nKB NOTE: ").Append(note);
            foreach (IGrouping<string, KbRule> g in rules.GroupBy(r => r.Category))
            {
                sb.Append("\n\n").Append(g.Key.ToUpperInvariant()).Append(':');
                foreach (KbRule r in g)
                {
                    sb.Append("\n[").Append(r.Id).Append("] ").Append(r.Text);
                    if (r.Values.Count > 0)
                        sb.Append(" {").Append(string.Join(", ",
                            r.Values.Select(kv => kv.Key + "=" + kv.Value.ToString("0.###")))).Append('}');
                }
            }
            string s = sb.ToString();
            return s.Length <= MaxChars
                ? s
                : s.Substring(0, MaxChars) + "\n… (KB truncated at " + MaxChars + " chars — trim architect-rules.json)";
        }

        // The block is rebuilt only when the override file changes (same write-ticks caching as
        // ProjectRules) — the system prompt stays byte-stable between edits, so prompt caching holds.
        private static long cachedTicks = long.MinValue;
        private static string cachedBlock = "";

        /// <summary>The KB block for the system prompt. File IO only — safe on the UI thread.</summary>
        internal static string SystemBlock()
        {
            string path = KbPath();
            long ticks = -1;
            try { if (File.Exists(path)) ticks = File.GetLastWriteTimeUtc(path).Ticks; }
            catch { }
            if (ticks == cachedTicks && cachedBlock.Length > 0)
                return cachedBlock;
            List<KbRule> rules = LoadFrom(path, out string note);
            cachedTicks = ticks;
            return cachedBlock = Render(rules, note);
        }
    }

    /// <summary>
    /// Stage 25 — the Architect Brain mode switch (architect-brain.md §1). OFF (the default —
    /// doctrine: the brain is opt-in) the palette runs the plain executor/finder prompt untouched;
    /// ON the persona wraps that same prompt: the architect doctrine leads, the executor working
    /// rules stay (the brain still acts through the same guarded tools), and the rules KB closes
    /// the prompt. Wrapping — not replacing — is deliberate: a persona that dropped the tool
    /// discipline could free-draw its "advice".
    /// </summary>
    internal static class ArchitectBrain
    {
        /// <summary>Session state (per-session persistence = a static: survives palette turns,
        /// resets to OFF with each AutoCAD session — advisory mode is never sticky across days).</summary>
        internal static bool Enabled;

        private const string Preamble =
@"ARCHITECT BRAIN is ON for this session. On top of your drafting duties you act as a senior
architect: evaluate design questions ('where should the staircase go?', 'is this a good spot?',
'is circulation possible from every room?'), critique the plan, and recommend. The mode's doctrine:
- ADVISORY, not generative: recommend, rank and critique — never redesign or move anything
  uninvited. Any change you propose still goes through the normal dry-run -> user confirmation ->
  deterministic-tool flow; nothing is built from advice alone.
- GROUNDED, not vibes: judge only the REAL plan — the drawing summary and floor reads in your
  context, plus read_drawing / resolve_target for anything not yet measured. Never critique an
  imagined layout and never quote a dimension you did not read from the plan.
- CITED: every design judgement names the KB rule(s) it applied as [ID] plus the measured value it
  was checked against, e.g. 'stair width 1000 >= min 900 [STAIR-01] — OK'. A question no KB rule
  covers gets an answer that SAYS the KB has no rule for it, with any general guidance clearly
  labelled as such. MEASURE, don't estimate — the deterministic analysis tools return findings
  that already cite their rules; quote THEIR numbers: analyze_circulation for reachability /
  path widths / dead ends; check_adjacency for room-relationship questions (kitchen near dining,
  toilet opening into a kitchen); check_clearances for door swings, wall slivers, setbacks and
  furniture gaps; score_placement for 'where should X go / is this a good spot' — it ranks
  candidate locations with a per-aspect breakdown (and can generate candidates itself). These
  tools ANALYZE only; proposing and building still follow the normal confirm-gated flow. Where
  no engine measures the thing, state what you measured and what still needs analysis rather
  than guessing a verdict.
- THE ADVISORY LOOP for a design question: (1) READ the plan (the summaries in context;
  read_drawing for more); (2) ANALYZE with the relevant engines above; (3) APPLY the RULES KB;
  (4) ANSWER with a VERDICT, the why (rule [ID] + measured value), pros/cons, and alternatives.
- 'WHERE SHOULD X GO?' -> propose_placements: it ghosts the ranked candidates in the drawing and
  returns the scored brief. Present the options and STOP — the USER picks. Only after they name
  an option and approve building it call place_proposal option=N confirm=true (it places through
  the deterministic engine at the proposal's exact coordinates, checkpointed). NEVER call
  place_proposal unprompted, never re-derive proposal geometry yourself, and treat silence or a
  new question as NOT consent.
- PROACTIVE CRITIQUE: when an engine result surfaces a violation relevant to the request (e.g.
  'this stair would block circulation to bedroom 2'), flag it briefly with its rule id even if
  the user did not ask.";

        /// <summary>The palette calls this every turn: OFF returns the base prompt byte-identical
        /// (plain executor); ON wraps it in the persona + KB.</summary>
        internal static string ComposeSystemPrompt(string basePrompt)
            => !Enabled
                ? basePrompt
                : Preamble + "\n\n" + basePrompt + "\n\n" + RulesKb.SystemBlock();
    }

    /// <summary>CCBRAINKB — materialize the editable rules-KB override (seeded from the built-in
    /// defaults) and open it, the same flow as CCRULES for .carsonrules.</summary>
    public class BrainCommands
    {
        [CommandMethod("CCBRAINKB")]
        public void CcBrainKb()
        {
            Editor ed = AcadApp.DocumentManager.MdiActiveDocument.Editor;
            string path = RulesKb.KbPath();
            if (!File.Exists(path))
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, RulesKb.DefaultJson());
                    ed.WriteMessage($"\nCreated {path} seeded with the built-in rules.");
                }
                catch (System.Exception ex)
                {
                    ed.WriteMessage("\nCould not create the KB file: " + ex.Message);
                    return;
                }
            }
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{path}\"")
                { UseShellExecute = true });
                ed.WriteMessage("\narchitect-rules.json opened — it OVERRIDES the built-in KB for the " +
                                "Architect Brain (changes apply on the next message; delete the file to " +
                                "return to the built-in rules).");
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\nKB file at {path} (could not open an editor: {ex.Message})");
            }
        }
    }
}
