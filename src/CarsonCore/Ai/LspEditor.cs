#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// Stage 18 — the ATOMIC editor over the canonical script (old repo's atomic line editor,
    /// rebuilt for the export/reload model): apply model-emitted SEARCH/REPLACE diff blocks to ONE
    /// located region, validate the result parses in the entmake dialect, back the DWG up, then
    /// reload the region idempotently — erase every entity stamped with (or sourced by) the block
    /// id, recreate from the edited text, re-stamp, re-heal. Nothing outside the region can change
    /// (region-scoped by construction), and a failed parse changes nothing at all.
    /// </summary>
    internal static class LspEditor
    {
        // ---- diff format ----

        private const string SearchFence = "<<<<<<< SEARCH";
        private const string Divider = "=======";
        private const string ReplaceFence = ">>>>>>> REPLACE";

        /// <summary>Parse one or more SEARCH/REPLACE diff blocks. Throws with guidance on a
        /// malformed diff.</summary>
        internal static List<(string Search, string Replace)> ParseDiff(string diff)
        {
            var edits = new List<(string, string)>();
            string[] lines = (diff ?? "").Replace("\r\n", "\n").Split('\n');
            int i = 0;
            while (i < lines.Length)
            {
                if (lines[i].Trim() != SearchFence) { i++; continue; }
                i++;
                var search = new List<string>();
                while (i < lines.Length && lines[i].Trim() != Divider)
                    search.Add(lines[i++]);
                if (i >= lines.Length)
                    throw new InvalidOperationException("malformed diff: missing '" + Divider + "' after SEARCH");
                i++;
                var replace = new List<string>();
                while (i < lines.Length && lines[i].Trim() != ReplaceFence)
                    replace.Add(lines[i++]);
                if (i >= lines.Length)
                    throw new InvalidOperationException("malformed diff: missing '" + ReplaceFence + "'");
                i++;
                edits.Add((string.Join("\n", search), string.Join("\n", replace)));
            }
            if (edits.Count == 0)
                throw new InvalidOperationException(
                    "no diff blocks found — format:\n" + SearchFence + "\n(exact current lines)\n" +
                    Divider + "\n(new lines)\n" + ReplaceFence);
            return edits;
        }

        /// <summary>Apply the edits to a block body (exact match first, then trailing-whitespace
        /// tolerant). Throws naming the search text that failed.</summary>
        internal static string ApplyEdits(string body, List<(string Search, string Replace)> edits)
        {
            string text = body.Replace("\r\n", "\n");
            foreach ((string search, string replace) in edits)
            {
                string s = search.Replace("\r\n", "\n");
                int at = text.IndexOf(s, StringComparison.Ordinal);
                if (at < 0)
                {
                    // Tolerate trailing-space drift line by line.
                    string norm(string t) => string.Join("\n", t.Split('\n').Select(l => l.TrimEnd()));
                    string nText = norm(text), nSearch = norm(s);
                    int nAt = nText.IndexOf(nSearch, StringComparison.Ordinal);
                    if (nAt < 0)
                        throw new InvalidOperationException(
                            "SEARCH text not found in the block (it must match the CURRENT source exactly — " +
                            "re-read the region and re-emit the diff):\n" + s);
                    text = nText.Remove(nAt, nSearch.Length).Insert(nAt, replace.Replace("\r\n", "\n"));
                    continue;
                }
                text = text.Remove(at, s.Length).Insert(at, replace.Replace("\r\n", "\n"));
            }
            return text;
        }

        // ---- the s-expression / entmake-subset parser ----

        internal sealed class EntityProto
        {
            public string Kind = "";
            public string Layer = "0";
            public List<(int Code, List<double> Nums, string? Str)> Groups = new List<(int, List<double>, string?)>();
            public List<TypedValue>? XData;   // includes the leading 1001 app name
        }

        /// <summary>Parse a block body into entity prototypes. Only (entmake '(…)) forms in the
        /// canonical dialect are allowed; anything else throws with the offending text.</summary>
        internal static List<EntityProto> ParseBody(string body)
        {
            List<object> forms = ReadSExpressions(body);
            var protos = new List<EntityProto>();
            foreach (object form in forms)
            {
                if (!(form is List<object> call) || call.Count < 2
                    || !(call[0] is string head) || !head.Equals("entmake", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        "only (entmake '(…)) forms are allowed in an editable region — found: " + Preview(form));
                if (!(call[1] is List<object> groups))
                    throw new InvalidOperationException("entmake needs a quoted group list");
                protos.Add(ToProto(groups));
            }
            if (protos.Count == 0)
                throw new InvalidOperationException("the edited block contains no entmake forms — a region " +
                                                    "cannot be emptied; delete geometry through the tools instead");
            return protos;
        }

        private static string Preview(object form)
        {
            string s = form is List<object> l ? "(" + string.Join(" ", l.Take(3)) + " …)" : form.ToString() ?? "";
            return s.Length > 80 ? s.Substring(0, 80) : s;
        }

        private static EntityProto ToProto(List<object> groups)
        {
            var proto = new EntityProto();
            foreach (object g in groups)
            {
                if (!(g is List<object> grp) || grp.Count == 0 || !(grp[0] is string codeTok)
                    || !int.TryParse(codeTok, NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
                    throw new InvalidOperationException("bad group (expected (code . value) or (code x y …)): " + Preview(g));

                // Dotted scalar: (code . value). Point/list: (code x y z…).
                bool dotted = grp.Count >= 3 && grp[1] is string dot && dot == ".";
                if (code == -3)
                {
                    proto.XData = ParseXData(grp);
                    continue;
                }

                if (dotted)
                {
                    object v = grp[2];
                    if (v is string sv)
                    {
                        if (sv.StartsWith("\"", StringComparison.Ordinal))
                        {
                            string str = Unquote(sv);
                            if (code == 0) proto.Kind = str.ToUpperInvariant();
                            else if (code == 8) proto.Layer = str;
                            else proto.Groups.Add((code, new List<double>(), str));
                        }
                        else if (double.TryParse(sv, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                        {
                            proto.Groups.Add((code, new List<double> { num }, null));
                        }
                        else
                        {
                            throw new InvalidOperationException($"group {code}: unsupported value '{sv}'");
                        }
                    }
                    else
                    {
                        throw new InvalidOperationException($"group {code}: unsupported dotted value");
                    }
                }
                else
                {
                    var nums = new List<double>();
                    for (int i = 1; i < grp.Count; i++)
                    {
                        if (!(grp[i] is string nv)
                            || !double.TryParse(nv, NumberStyles.Float, CultureInfo.InvariantCulture, out double num))
                            throw new InvalidOperationException($"group {code}: expected numbers, got " + Preview(grp[i]));
                        nums.Add(num);
                    }
                    proto.Groups.Add((code, nums, null));
                }
            }
            if (proto.Kind.Length == 0)
                throw new InvalidOperationException("entmake group list has no (0 . \"TYPE\")");
            return proto;
        }

        private static List<TypedValue> ParseXData(List<object> grp)
        {
            // (-3 ("APP" (1000 . "…") (1010 x y z) …))
            var tvs = new List<TypedValue>();
            List<object>? app = grp.Skip(1).OfType<List<object>>().FirstOrDefault();
            if (app == null || app.Count == 0 || !(app[0] is string appName) || !appName.StartsWith("\""))
                throw new InvalidOperationException("bad -3 XData group (expected (-3 (\"APP\" …)))");
            tvs.Add(new TypedValue((int)DxfCode.ExtendedDataRegAppName, Unquote(appName)));

            foreach (object item in app.Skip(1))
            {
                if (!(item is List<object> g) || g.Count == 0 || !(g[0] is string codeTok)
                    || !int.TryParse(codeTok, out int code))
                    throw new InvalidOperationException("bad XData group: " + Preview(item));
                bool dotted = g.Count >= 3 && g[1] is string dot && dot == ".";
                if (dotted && g[2] is string sv)
                {
                    if (sv.StartsWith("\""))
                        tvs.Add(new TypedValue(code, Unquote(sv)));
                    else if (code == 1070)
                        tvs.Add(new TypedValue(code, short.Parse(sv, CultureInfo.InvariantCulture)));
                    else if (code == 1071)
                        tvs.Add(new TypedValue(code, int.Parse(sv, CultureInfo.InvariantCulture)));
                    else
                        tvs.Add(new TypedValue(code, double.Parse(sv, NumberStyles.Float, CultureInfo.InvariantCulture)));
                }
                else
                {
                    var nums = g.Skip(1).OfType<string>()
                        .Select(v => double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture)).ToList();
                    if (nums.Count < 3)
                        throw new InvalidOperationException($"XData group {code}: expected a 3d point");
                    tvs.Add(new TypedValue(code, new Point3d(nums[0], nums[1], nums[2])));
                }
            }
            return tvs;
        }

        private static string Unquote(string s)
        {
            s = s.Trim();
            if (s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"')
                s = s.Substring(1, s.Length - 2);
            return s.Replace("\\\"", "\"").Replace("\\\\", "\\");
        }

        /// <summary>Minimal s-expression reader: parens, "strings" (with escapes), atoms;
        /// ' (quote) is transparent; ;-comments ignored.</summary>
        private static List<object> ReadSExpressions(string text)
        {
            var stack = new Stack<List<object>>();
            var top = new List<object>();
            int i = 0, n = text.Length;
            while (i < n)
            {
                char c = text[i];
                if (c == ';') { while (i < n && text[i] != '\n') i++; continue; }
                if (char.IsWhiteSpace(c) || c == '\'') { i++; continue; }
                if (c == '(')
                {
                    var list = new List<object>();
                    if (stack.Count == 0) top.Add(list);
                    else stack.Peek().Add(list);
                    stack.Push(list);
                    i++;
                    continue;
                }
                if (c == ')')
                {
                    if (stack.Count == 0)
                        throw new InvalidOperationException("unbalanced ')' in the edited block");
                    stack.Pop();
                    i++;
                    continue;
                }
                if (c == '"')
                {
                    int start = i;
                    i++;
                    var sb = new StringBuilder("\"");
                    while (i < n)
                    {
                        if (text[i] == '\\' && i + 1 < n) { sb.Append(text[i]).Append(text[i + 1]); i += 2; continue; }
                        if (text[i] == '"') { sb.Append('"'); i++; break; }
                        sb.Append(text[i]);
                        i++;
                    }
                    Add(stack, top, sb.ToString());
                    continue;
                }
                // atom
                int a = i;
                while (i < n && !char.IsWhiteSpace(text[i]) && text[i] != '(' && text[i] != ')' && text[i] != ';')
                    i++;
                Add(stack, top, text.Substring(a, i - a));
            }
            if (stack.Count > 0)
                throw new InvalidOperationException("unbalanced '(' in the edited block");
            return top;

            void Add(Stack<List<object>> st, List<object> t, string atom)
            {
                if (st.Count == 0) t.Add(atom);
                else st.Peek().Add(atom);
            }
        }

        // ---- proto → entity ----

        internal static Entity Build(Transaction tr, Database db, EntityProto p)
        {
            Entity ent;
            switch (p.Kind)
            {
                case "LINE":
                    ent = new Line(Pt(p, 10), Pt(p, 11));
                    break;
                case "LWPOLYLINE":
                {
                    var pl = new Polyline();
                    bool closed = (int)Scalar(p, 70, 0) % 2 == 1;
                    var verts = p.Groups.Where(g => g.Code == 10).ToList();
                    var bulges = new Dictionary<int, double>();
                    int vi = -1;
                    foreach ((int code, List<double> nums, string? _) in p.Groups)
                    {
                        if (code == 10) vi++;
                        else if (code == 42 && vi >= 0) bulges[vi] = nums.Count > 0 ? nums[0] : 0;
                    }
                    for (int i = 0; i < verts.Count; i++)
                    {
                        List<double> v = verts[i].Nums;
                        if (v.Count < 2)
                            throw new InvalidOperationException("LWPOLYLINE vertex needs (10 x y)");
                        pl.AddVertexAt(i, new Point2d(v[0], v[1]), bulges.TryGetValue(i, out double bl) ? bl : 0, 0, 0);
                    }
                    if (pl.NumberOfVertices < 2)
                        throw new InvalidOperationException("LWPOLYLINE needs at least 2 vertices");
                    pl.Closed = closed;
                    ent = pl;
                    break;
                }
                case "CIRCLE":
                    ent = new Circle(Pt(p, 10), Vector3d.ZAxis, Scalar(p, 40, 1));
                    break;
                case "ARC":
                    ent = new Arc(Pt(p, 10), Scalar(p, 40, 1), Scalar(p, 50, 0), Scalar(p, 51, Math.PI));
                    break;
                case "TEXT":
                {
                    var t = new DBText
                    {
                        Position = Pt(p, 10),
                        Height = Scalar(p, 40, 250),
                        TextString = Str(p, 1) ?? "",
                        Rotation = Scalar(p, 50, 0),
                    };
                    double h72 = Scalar(p, 72, -1), v73 = Scalar(p, 73, -1);
                    if (h72 >= 0 || v73 >= 0)
                    {
                        if (h72 >= 0) t.HorizontalMode = (TextHorizontalMode)(int)h72;
                        if (v73 >= 0) t.VerticalMode = (TextVerticalMode)(int)v73;
                        t.AlignmentPoint = Pt(p, 11);
                    }
                    ent = t;
                    break;
                }
                default:
                    throw new InvalidOperationException(
                        $"entity type '{p.Kind}' is outside the editable dialect (LINE, LWPOLYLINE, CIRCLE, ARC, TEXT)");
            }

            ent.SetDatabaseDefaults(db);
            try { LayerStandards.EnsureLayer(tr, db, p.Layer); } catch { }
            try { ent.Layer = p.Layer; } catch { }
            Txn.AppendToModelSpace(tr, db, ent);

            if (p.XData != null && p.XData.Count > 0)
            {
                string app = p.XData[0].Value as string ?? "";
                if (string.Equals(app, WallXData.AppName, StringComparison.OrdinalIgnoreCase))
                    WallXData.EnsureRegApp(tr, db);
                else
                    EnsureApp(tr, db, app);
                ent.XData = new ResultBuffer(p.XData.ToArray());
            }
            return ent;
        }

        private static void EnsureApp(Transaction tr, Database db, string app)
        {
            var rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (rat.Has(app))
                return;
            rat.UpgradeOpen();
            var rec = new RegAppTableRecord { Name = app };
            rat.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }

        private static Point3d Pt(EntityProto p, int code)
        {
            foreach ((int c, List<double> nums, string? _) in p.Groups)
                if (c == code && nums.Count >= 2)
                    return new Point3d(nums[0], nums[1], nums.Count > 2 ? nums[2] : 0);
            throw new InvalidOperationException($"{p.Kind}: missing point group ({code} x y [z])");
        }

        private static double Scalar(EntityProto p, int code, double def)
        {
            foreach ((int c, List<double> nums, string? _) in p.Groups)
                if (c == code && nums.Count > 0)
                    return nums[0];
            return def;
        }

        private static string? Str(EntityProto p, int code)
        {
            foreach ((int c, List<double> _, string? s) in p.Groups)
                if (c == code && s != null)
                    return s;
            return null;
        }

        // ---- the full apply pipeline ----

        /// <summary>Apply a SEARCH/REPLACE diff to one block of one floor's canonical script and
        /// reload that region idempotently. Returns the human report; throws with guidance on any
        /// failure BEFORE the drawing is touched (validation-first).</summary>
        internal static string Apply(string floorSpec, string blockId, string diffText)
        {
            List<(string, string)> edits = ParseDiff(diffText);

            (FloorTarget target, string absDwg) = ResolveFloor(floorSpec);

            // Fresh export = the authoritative current source (line drift can't hurt: SEARCH is
            // content-matched inside the block only).
            LspDoc doc = ExportFor(target, absDwg);
            LspBlock? block = doc.Find(blockId);
            if (block == null)
                throw new InvalidOperationException(
                    $"no block '{blockId}' in {Path.GetFileName(doc.LspPath)}.\n" + doc.Index());
            if (block.ReadOnly)
                throw new InvalidOperationException(
                    $"block '{blockId}' is READ-ONLY (derived/procedural content) — change it through " +
                    "the CC tools, not the script");

            string newBody = ApplyEdits(block.BodyText, edits);
            List<EntityProto> protos = ParseBody(newBody);   // validate BEFORE touching anything

            // Checkpoint: a byte copy of the DWG next to it (host UNDO also reverses the edit).
            string backup = "";
            try
            {
                backup = absDwg + ".ccbak";
                File.Copy(absDwg, backup, overwrite: true);
            }
            catch { backup = "(backup copy failed — rely on UNDO)"; }

            int erased = 0, created = 0;
            void Mutate(Transaction t, Database d)
            {
                erased = EraseBlockEntities(t, d, block);
                foreach (EntityProto p in protos)
                {
                    Entity ent = Build(t, d, p);
                    LspScript.Stamp(t, d, ent, block.Id);
                    created++;
                }
                WallHealer.HealAll(t, d);   // walls re-derive around whatever changed
            }

            if (target.File.Length == 0)
            {
                WallReactor.Suspend();
                try { Txn.Run(Mutate); }
                finally { WallReactor.Resume(); }
                WallHealer.Heal();
                WallReactor.Start();
            }
            else
            {
                if (!ProjectEdit.EditFloor(absDwg, Mutate))
                    throw new InvalidOperationException($"edit of {target.File} failed — nothing was changed");
            }

            // Refresh the canonical script on disk (provenance maps included).
            ExportFor(target, absDwg);

            return $"applied {edits.Count} edit(s) to [{block.Id}] in {Path.GetFileName(doc.LspPath)}: " +
                   $"{erased} entity(ies) replaced by {created} — reload is idempotent (the block re-creates " +
                   $"from its text). Checkpoint: {backup}; host-side UNDO also reverses it.";
        }

        /// <summary>Erase everything the block currently owns: entities stamped with its id, plus
        /// its recorded source entities (e.g. the original stair block reference on first edit).</summary>
        private static int EraseBlockEntities(Transaction tr, Database db, LspBlock block)
        {
            var wanted = new HashSet<string>(block.SourceHandles, StringComparer.OrdinalIgnoreCase);
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
            var ids = new List<ObjectId>();
            foreach (ObjectId oid in ms)
                ids.Add(oid);

            int erased = 0;
            foreach (ObjectId oid in ids)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || ent.IsErased)
                    continue;
                bool ours = wanted.Contains(ent.Handle.ToString());
                if (!ours)
                {
                    string? stamp = LspScript.ReadStamp(ent);
                    ours = stamp != null && string.Equals(stamp, block.Id, StringComparison.OrdinalIgnoreCase);
                }
                if (!ours)
                    continue;
                ent.UpgradeOpen();
                ent.Erase();
                erased++;
            }
            return erased;
        }

        // ---- floor plumbing shared by the tools ----

        /// <summary>Resolve a floor spec to its target + absolute DWG. "" = the active floor
        /// (else the host drawing); "host" or the host DWG's name also address the host.</summary>
        internal static (FloorTarget Target, string AbsDwg) ResolveFloor(string floorSpec)
        {
            FloorTarget? t = null;
            string err = "";
            Txn.Run((tr, db) =>
            {
                string spec = (floorSpec ?? "").Trim();
                string hostName = "";
                try { hostName = Path.GetFileNameWithoutExtension(db.Filename); } catch { }
                if (spec.Length == 0)
                {
                    t = FloorReader.ActiveFloor(tr, db) ?? new FloorTarget();
                }
                else if (spec.Equals("host", StringComparison.OrdinalIgnoreCase)
                         || spec.Equals(hostName, StringComparison.OrdinalIgnoreCase)
                         || spec.Equals(hostName + ".dwg", StringComparison.OrdinalIgnoreCase))
                {
                    t = new FloorTarget();   // the host drawing itself
                }
                else
                {
                    t = FloorReader.Resolve(tr, db, spec, out err);
                }
            });
            if (t == null)
                throw new InvalidOperationException(err.Length > 0
                    ? err + " (use 'host' for the host drawing itself)"
                    : "floor not resolved");
            string abs = t.File.Length == 0 ? Txn.ActiveDb.Filename : t.AbsPath;
            return (t, abs);
        }

        /// <summary>Export the canonical script for a resolved floor (host db or side-loaded file).</summary>
        internal static LspDoc ExportFor(FloorTarget target, string absDwg)
        {
            LspDoc? doc = null;
            if (target.File.Length == 0)
                Txn.Run((tr, db) => doc = LspScript.Export(tr, db, "", absDwg));
            else
                ProjectEdit.ReadFloor(absDwg, (t, d) => doc = LspScript.Export(t, d, target.File, absDwg));
            return doc ?? throw new InvalidOperationException("script export failed");
        }
    }
}
