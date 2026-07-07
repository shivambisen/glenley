#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Stage 19a — @-mentions (ai-controller.md §6): Cursor's @file/@symbol for the building.
    /// The user references context EXPLICITLY in the chat text — <c>@floor4</c> / <c>@floor:ground</c>,
    /// <c>@room:kitchen</c>, <c>@component:stair-core</c>, <c>@view:section</c>,
    /// <c>@handle:2B4A</c> — and exactly that context is attached to the prompt: a full floor read
    /// for floors, matching building-index entries for rooms/components/views, and for a handle its
    /// index entry PLUS the canonical .lsp region that draws it (provenance). Deterministic
    /// resolution only; an unresolvable mention becomes a visible chip, never a guess.
    /// </summary>
    internal static class Mentions
    {
        internal sealed class Result
        {
            public string Context = "";                              // block appended to the prompt context
            public List<(string Name, bool Ok, string Note)> Chips = new List<(string, bool, string)>();
            public HashSet<int> FloorLevels = new HashSet<int>();    // floors attached (callers skip re-reading)
        }

        // @kind, @kind4, @kind:value — value runs to whitespace/comma (file names, "section-AA", hex handles).
        private static readonly Regex Token =
            new Regex(@"@([A-Za-z]+)(?:(\d+)|:([^\s,;]+))?", RegexOptions.Compiled);

        private const int MaxRegionChars = 2500;   // one attached .lsp region body
        private const int MaxEntries = 6;          // index entries per mention

        /// <summary>Parse every @-mention in <paramref name="text"/> and resolve it against the
        /// project (floor reader / building index / canonical .lsp). Call under a host
        /// transaction on the UI thread.</summary>
        internal static Result Collect(Transaction tr, Database db, string text)
        {
            var res = new Result();
            MatchCollection matches = Token.Matches(text ?? "");
            if (matches.Count == 0)
                return res;

            var sb = new StringBuilder();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in matches)
            {
                string token = m.Value;
                if (!seen.Add(token))
                    continue;
                string kind = m.Groups[1].Value.ToLowerInvariant();
                string arg = m.Groups[2].Success ? m.Groups[2].Value
                           : m.Groups[3].Success ? m.Groups[3].Value : "";

                switch (kind)
                {
                    case "floor":
                    case "level":
                    case "l":
                        AttachFloor(tr, db, token, arg, sb, res);
                        break;
                    case "room":
                        AttachIndex(tr, db, token, sb, res,
                            new IndexFilter { Type = "room", Room = arg, Limit = MaxEntries },
                            new IndexFilter { Type = "room", Text = arg, Limit = MaxEntries });
                        break;
                    case "component":
                    case "comp":
                        AttachIndex(tr, db, token, sb, res,
                            new IndexFilter { Type = arg, Limit = MaxEntries },              // Sub match: wc, sofa…
                            new IndexFilter { Type = "component", Text = arg, Limit = MaxEntries });
                        break;
                    case "view":
                        AttachView(tr, db, token, arg, sb, res);
                        break;
                    case "handle":
                    case "h":
                        AttachHandle(tr, db, token, arg, sb, res);
                        break;
                    default:
                        // Bare floor words: @ground, @terrace, @gf, a level name.
                        AttachFloor(tr, db, token, (kind + " " + arg).Trim(), sb, res, quiet: true);
                        break;
                }
            }

            if (sb.Length > 0)
                res.Context = "\nMENTIONED CONTEXT (@-mentions — the user explicitly attached these; " +
                              "treat them as the authoritative targets):\n" + sb;
            return res;
        }

        // ---- one resolver per mention kind ----

        private static void AttachFloor(Transaction tr, Database db, string token, string spec,
                                        StringBuilder sb, Result res, bool quiet = false)
        {
            if (spec.Length == 0)
            {
                res.Chips.Add((token, false, "needs a floor — @floor:ground, @floor4, @L2"));
                return;
            }
            FloorTarget? t = FloorReader.Resolve(tr, db, spec, out string err);
            if (t == null)
            {
                if (!quiet)
                    res.Chips.Add((token, false, err));
                return;
            }
            if (!res.FloorLevels.Add(t.Level))
            {
                res.Chips.Add((token, true, $"floor {t.Level} already attached"));
                return;
            }
            FloorModel model = FloorReader.Read(tr, db, t);
            sb.AppendLine($"{token} ->");
            sb.AppendLine(model.Summary());
            res.Chips.Add((token, true, $"attached floor {t.Level} ({model.FileName}) read"));
        }

        private static void AttachIndex(Transaction tr, Database db, string token, StringBuilder sb,
                                        Result res, params IndexFilter[] filters)
        {
            EnsureIndex(tr, db);
            List<IndexRecord> hits = new List<IndexRecord>();
            foreach (IndexFilter f in filters)
            {
                if ((f.Type ?? "").Length == 0 && (f.Room ?? "").Length == 0 && (f.Text ?? "").Length == 0)
                    continue;
                hits = BuildingIndex.Query(db, f);
                if (hits.Count > 0)
                    break;
            }
            if (hits.Count == 0)
            {
                res.Chips.Add((token, false, "no index entry matches (CCINDEX rebuilds the index)"));
                return;
            }
            sb.AppendLine($"{token} -> {hits.Count} match(es):");
            foreach (IndexRecord r in hits)
                sb.AppendLine(Entry(r));
            res.Chips.Add((token, true, $"{hits.Count} index entr{(hits.Count == 1 ? "y" : "ies")} attached"));
        }

        private static void AttachView(Transaction tr, Database db, string token, string arg,
                                       StringBuilder sb, Result res)
        {
            EnsureIndex(tr, db);
            string a = arg.ToLowerInvariant();
            string? type = a.Contains("elev") ? "elevation" : a.Contains("sec") ? "section" : null;
            List<IndexRecord> hits = BuildingIndex
                .Query(db, new IndexFilter { Type = type, Text = arg, Limit = MaxEntries })
                .Where(r => r.Type == "section" || r.Type == "elevation")
                .ToList();
            if (hits.Count == 0)
            {
                res.Chips.Add((token, false, "no section/elevation view matches"));
                return;
            }
            sb.AppendLine($"{token} -> {hits.Count} view(s):");
            foreach (IndexRecord r in hits)
                sb.AppendLine(Entry(r));
            res.Chips.Add((token, true, $"{hits.Count} view(s) attached"));
        }

        /// <summary>A handle attaches the object's index entry AND its provenance — the canonical
        /// .lsp region that draws it — so 'change @handle:2B4A' can go straight down the editorial
        /// path with the region source already in context.</summary>
        private static void AttachHandle(Transaction tr, Database db, string token, string handle,
                                         StringBuilder sb, Result res)
        {
            if (handle.Length == 0)
            {
                res.Chips.Add((token, false, "needs a handle — @handle:2B4A"));
                return;
            }
            EnsureIndex(tr, db);
            IndexRecord? rec = BuildingIndex.Query(db, new IndexFilter { Limit = int.MaxValue })
                .FirstOrDefault(r => string.Equals(r.Handle, handle, StringComparison.OrdinalIgnoreCase));
            if (rec == null)
            {
                res.Chips.Add((token, false, $"no indexed object with handle {handle}"));
                return;
            }
            sb.AppendLine($"{token} ->");
            sb.AppendLine(Entry(rec));

            string note = "index entry attached";
            try
            {
                (FloorTarget target, string absDwg) = LspEditor.ResolveFloor(rec.File.Length == 0 ? "host" : rec.File);
                LspDoc doc = LspEditor.ExportFor(target, absDwg);
                if (doc.HandleToBlock.TryGetValue(handle.ToUpperInvariant(), out string? blockId)
                    || doc.HandleToBlock.TryGetValue(handle, out blockId))
                {
                    LspBlock? b = doc.Find(blockId!);
                    if (b != null)
                    {
                        // Fill the reserved provenance fields on the way through (§3).
                        rec.LspBlockId = b.Id;
                        rec.LineRange = $"{b.StartLine}-{b.EndLine}";
                        string body = b.BodyText;
                        if (body.Length > MaxRegionChars)
                            body = body.Substring(0, MaxRegionChars) + "\n;; … truncated — read_lsp_region for the rest";
                        sb.AppendLine($"  .lsp region [{b.Id}] lines {b.StartLine}-{b.EndLine} of " +
                                      $"{System.IO.Path.GetFileName(doc.LspPath)} (FILE coordinates):");
                        sb.AppendLine(body);
                        note = $"entry + .lsp region [{b.Id}] attached";
                    }
                }
            }
            catch { /* provenance is best-effort — the index entry alone is still useful */ }
            res.Chips.Add((token, true, note));
        }

        // ---- helpers ----

        private static string Entry(IndexRecord r)
        {
            double cx = (r.Bbox[0] + r.Bbox[2]) / 2, cy = (r.Bbox[1] + r.Bbox[3]) / 2;
            var s = new StringBuilder("  - ").Append(r.Desc);
            s.Append($" [centre ({cx:0},{cy:0})");
            if (r.Handle.Length > 0) s.Append(", handle ").Append(r.Handle);
            if (r.Params.Length > 0) s.Append(", ").Append(r.Params);
            return s.Append(']').ToString();
        }

        /// <summary>The index self-serves here: load the persisted snapshot, full-build when empty,
        /// incrementally refresh stale files — mention resolution must not depend on the user
        /// remembering CCINDEX.</summary>
        private static void EnsureIndex(Transaction tr, Database db)
        {
            try
            {
                BuildingIndex.EnsureLoaded(db);
                if (BuildingIndex.Count == 0)
                    BuildingIndex.Build(tr, db, full: true);
                else if (BuildingIndex.StaleFiles(tr, db).Count > 0)
                    BuildingIndex.Build(tr, db, full: false);
            }
            catch { /* a stale index still answers; a missing one just yields no matches */ }
        }
    }
}
