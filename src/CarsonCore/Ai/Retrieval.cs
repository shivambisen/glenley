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
    /// Stage 19c — retrieval (ai-controller.md §6 RAG): the building-index entries most relevant to
    /// the request are attached automatically, WITHIN A CHARACTER BUDGET, so the model starts every
    /// turn already knowing which real objects the request is probably about (Cursor's semantic
    /// codebase search). Ranking is the index's deterministic local embedding (feature-hashed
    /// cosine over each object's description) — retrieval, not design. Entries an @-mention already
    /// attached are excluded; the budget is enforced line-by-line and the drop count is stated, so
    /// the prompt never silently overflows.
    /// </summary>
    internal static class Retrieval
    {
        private const int MaxHits = 8;

        /// <summary>The retrieval block for <paramref name="userText"/> ("" when nothing relevant
        /// or the budget is too small). Call under a host transaction.</summary>
        internal static string Attach(Transaction tr, Database db, string userText,
                                      ISet<string>? excludeKeys, int budgetChars)
        {
            if (budgetChars < 200)
                return "";
            // The mention tokens already attached their own context — retrieve on the rest.
            string query = Regex.Replace(userText ?? "", @"@\S+", " ").Trim();
            if (query.Length < 8)
                return "";

            BuildingIndex.EnsureFresh(tr, db);
            List<IndexRecord> hits = BuildingIndex.Query(db, new IndexFilter { Text = query, Limit = MaxHits });
            if (excludeKeys != null && excludeKeys.Count > 0)
                hits = hits.Where(r => !excludeKeys.Contains(r.Key)).ToList();
            if (hits.Count == 0)
                return "";

            var sb = new StringBuilder();
            sb.Append("\nRETRIEVED CONTEXT (building index — the objects most relevant to this request, ")
              .Append("ranked; verify with resolve_target/read_drawing before mutating):\n");
            int shown = 0;
            foreach (IndexRecord r in hits)
            {
                string line = Mentions.Entry(r) + "\n";
                if (sb.Length + line.Length > budgetChars)
                    break;
                sb.Append(line);
                shown++;
            }
            if (shown == 0)
                return "";
            if (shown < hits.Count)
                sb.Append($"  ({hits.Count - shown} more relevant entr{(hits.Count - shown == 1 ? "y" : "ies")} " +
                          "dropped for the context budget)\n");
            return sb.ToString();
        }
    }
}
