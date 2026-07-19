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
    /// <summary>One region of the canonical script: a fenced, id-tagged LISP block representing
    /// one drawable object (or a read-only summary of derived/procedural content).</summary>
    public sealed class LspBlock
    {
        public string Id = "";
        public string Label = "";                                // human header after the id
        public bool ReadOnly;
        public List<string> Body = new List<string>();           // source lines between the fences
        public int StartLine, EndLine;                           // 1-based fence lines in the doc
        public List<string> SourceHandles = new List<string>();  // db entities this block represents
        public Point3d Anchor;                                   // representative point (file coords)
        public bool HasAnchor;

        public string BodyText => string.Join("\n", Body);
    }

    /// <summary>The canonical .lsp of one project file: blocks + provenance maps
    /// (blockId → line range via the blocks; entity handle → blockId).</summary>
    public sealed class LspDoc
    {
        public string FloorFile = "";    // project-relative ("" = the host drawing)
        public string DwgPath = "";      // absolute DWG path
        public string LspPath = "";      // absolute .lsp path (written on export)
        public string Text = "";
        public List<LspBlock> Blocks = new List<LspBlock>();
        public Dictionary<string, string> HandleToBlock =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public LspBlock? Find(string id)
            => Blocks.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));

        /// <summary>Compact index — block ids with line ranges, the map the AI navigates by.</summary>
        public string Index()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"CANONICAL LISP {Path.GetFileName(LspPath)} ({Blocks.Count} block(s)):");
            foreach (LspBlock b in Blocks)
                sb.AppendLine($"  [{b.Id}] lines {b.StartLine}-{b.EndLine}{(b.ReadOnly ? " (READ-ONLY)" : "")} — {b.Label}");
            return sb.ToString();
        }
    }

    /// <summary>
    /// Stage 18 — the per-file CANONICAL LISP script + provenance tracking (ai-controller.md §5,
    /// LISP-EDITORIAL path). The script is a deterministic EXPORT of the drawable model: every
    /// editable object becomes one fenced entmake block (identity-preserving — Glenley XData rides
    /// along), block references (stairs, components) are exploded to primitives so their geometry
    /// is textually editable, and derived/procedural content (wall faces, opening symbols, rooms,
    /// hatches, views) is summarized read-only because it regenerates from its masters.
    ///
    /// The dialect is a strict entmake subset (LINE / LWPOLYLINE / CIRCLE / ARC / TEXT with DXF
    /// dotted-pair groups + -3 XData) that <see cref="LspEditor"/> can parse back — so a reload
    /// is synchronous .NET entity creation, never an async command-line (load), and works on
    /// side-loaded floor DBs. Blocks re-stamp their entities with CARSON_LSP XData, which is what
    /// makes reloads IDEMPOTENT: apply = erase everything stamped with the block id, recreate.
    /// </summary>
    internal static class LspScript
    {
        public const string LspApp = "CARSON_LSP";
        private const int ExplodeDepth = 3;

        // ---- export ----

        /// <summary>Build the canonical script for one database and write it next to the DWG.
        /// Deterministic: same model → same text (blocks sorted by id).</summary>
        internal static LspDoc Export(Transaction tr, Database db, string floorFile, string dwgAbsPath)
        {
            var doc = new LspDoc
            {
                FloorFile = floorFile,
                DwgPath = dwgAbsPath,
                LspPath = Path.ChangeExtension(dwgAbsPath, ".lsp"),
            };

            var derived = new Dictionary<string, int>();   // marker -> count (read-only summary)
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

            foreach (ObjectId oid in ms)
            {
                if (!(tr.GetObject(oid, OpenMode.ForRead) is Entity ent) || ent.IsErased)
                    continue;

                string? stamp = ReadStamp(ent);
                string? marker = null;
                try { marker = WallXData.Marker(ent); } catch { }

                // Entities stamped by a previous editorial edit group under their block id.
                if (stamp != null)
                {
                    LspBlock b = doc.Find(stamp) ?? NewBlock(doc, stamp, "editorial geometry (AI-edited)");
                    AppendEntity(b, ent);
                    continue;
                }

                if (marker == null)
                {
                    if (Serializable(ent))
                    {
                        LspBlock b = NewBlock(doc, "raw-" + ent.Handle, $"hand-drawn {ent.GetType().Name.ToLowerInvariant()} on {ent.Layer}");
                        AppendEntity(b, ent);
                    }
                    else
                    {
                        Count(derived, "untagged " + ent.GetType().Name);
                    }
                    continue;
                }

                switch (marker)
                {
                    case WallXData.AxisMarker:
                        AppendMaster(doc, ent, marker, "wall centerline master (faces regenerate from it on reload)");
                        break;
                    case WallXData.ColMarker:
                        AppendMaster(doc, ent, marker, "column (walls heal around it on reload)");
                        break;
                    case WallXData.BeamMarker:
                    case WallXData.SlabMarker:
                    case WallXData.PlinthMarker:
                    case WallXData.ParapetMarker:
                        AppendMaster(doc, ent, marker, marker.ToLowerInvariant() + " master (sections read its level/size XData)");
                        break;
                    case WallXData.StairMarker when ent is BlockReference sbr:
                        AppendExploded(doc, sbr, "stair-" + IdOf(ent, marker),
                            "stair plan geometry — WARNING: editing this region REPLACES the parametric stair " +
                            "block (sections/readers lose it). Editorial edits are for cosmetic line tweaks only; " +
                            "structural stair changes go through delete_objects + draw_stair");
                        break;
                    case WallXData.CompMarker when ent is BlockReference cbr:
                        AppendExploded(doc, cbr, "comp-" + IdOf(ent, marker), "component geometry (exploded from its block)");
                        break;
                    case WallXData.CompMarker:
                        AppendMaster(doc, ent, marker, "component geometry");
                        break;
                    default:
                        Count(derived, marker);
                        break;
                }
            }

            doc.Blocks.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));

            if (derived.Count > 0)
            {
                var b = NewBlock(doc, "derived", "derived/procedural content — regenerated from records; edit through the tools, not here");
                b.ReadOnly = true;
                foreach (KeyValuePair<string, int> kv in derived.OrderBy(k => k.Key))
                    b.Body.Add($";; {kv.Value} x {kv.Key}");
                doc.Blocks.Remove(b);
                doc.Blocks.Add(b);   // read-only summary always last
            }

            Render(doc);
            try { File.WriteAllText(doc.LspPath, doc.Text); } catch { /* read-only folder — doc still usable */ }
            return doc;
        }

        private static LspBlock NewBlock(LspDoc doc, string id, string label)
        {
            var b = new LspBlock { Id = id, Label = label };
            doc.Blocks.Add(b);
            return b;
        }

        private static void AppendMaster(LspDoc doc, Entity ent, string marker, string note)
        {
            if (!Serializable(ent))
            {
                return;
            }
            string id = marker.ToLowerInvariant() + "-" + IdOf(ent, marker);
            LspBlock b = doc.Find(id) ?? NewBlock(doc, id, note);
            AppendEntity(b, ent);
        }

        private static void AppendEntity(LspBlock b, Entity ent)
        {
            b.SourceHandles.Add(ent.Handle.ToString());
            b.Body.AddRange(Serialize(ent));
            SetAnchor(b, ent);
        }

        private static void SetAnchor(LspBlock b, Entity ent)
        {
            if (b.HasAnchor)
                return;
            try
            {
                Extents3d e = ent.GeometricExtents;
                b.Anchor = new Point3d((e.MinPoint.X + e.MaxPoint.X) / 2, (e.MinPoint.Y + e.MaxPoint.Y) / 2, 0);
                b.HasAnchor = true;
            }
            catch { }
        }

        /// <summary>Explode a block reference (recursively) into serializable world-space
        /// primitives and write them as ONE editable block. On the first edit the reference
        /// itself is erased and the primitives take over.</summary>
        private static void AppendExploded(LspDoc doc, BlockReference br, string id, string label)
        {
            var protos = new List<Entity>();
            try { ExplodeInto(br, protos, ExplodeDepth); }
            catch { }
            if (protos.Count == 0)
                return;
            LspBlock b = doc.Find(id) ?? NewBlock(doc, id, label);
            b.SourceHandles.Add(br.Handle.ToString());
            SetAnchor(b, br);
            foreach (Entity e in protos)
            {
                if (Serializable(e))
                    b.Body.AddRange(Serialize(e));
                e.Dispose();   // exploded clones are non-resident
            }
        }

        private static void ExplodeInto(Entity ent, List<Entity> into, int depth)
        {
            var parts = new DBObjectCollection();
            ent.Explode(parts);
            foreach (DBObject o in parts)
            {
                if (o is BlockReference nested && depth > 0)
                {
                    ExplodeInto(nested, into, depth - 1);
                    nested.Dispose();
                }
                else if (o is Entity e)
                {
                    into.Add(e);
                }
                else
                {
                    o.Dispose();
                }
            }
        }

        private static string IdOf(Entity ent, string marker)
        {
            if (WallXData.TryReadId(ent, marker, out Guid id) && id != Guid.Empty)
                return id.ToString("N").Substring(0, 8);
            return ent.Handle.ToString();
        }

        private static void Count(Dictionary<string, int> d, string key)
            => d[key] = d.TryGetValue(key, out int n) ? n + 1 : 1;

        // ---- rendering ----

        private static void Render(LspDoc doc)
        {
            var sb = new StringBuilder();
            sb.AppendLine(";;; CARSON CANONICAL SCRIPT — generated from " + Path.GetFileName(doc.DwgPath));
            sb.AppendLine(";;; Region-edited by the AI via SEARCH/REPLACE diffs. Dialect: entmake subset");
            sb.AppendLine(";;; (LINE LWPOLYLINE CIRCLE ARC TEXT, DXF dotted-pair groups, -3 XData).");
            sb.AppendLine(";;; A reload erases every entity stamped with a block's id and recreates it —");
            sb.AppendLine(";;; idempotent by construction. Do not edit the fences.");
            sb.AppendLine();

            int line = 7;   // next line number (1-based; the header + blank used 6)
            foreach (LspBlock b in doc.Blocks)
            {
                b.StartLine = line;
                sb.AppendLine($";;#begin {b.Id}{(b.ReadOnly ? " readonly" : "")} — {b.Label}");
                line++;
                foreach (string s in b.Body)
                {
                    sb.AppendLine(s);
                    line++;
                }
                sb.AppendLine($";;#end {b.Id}");
                b.EndLine = line;
                line++;
                sb.AppendLine();
                line++;

                foreach (string h in b.SourceHandles)
                    doc.HandleToBlock[h] = b.Id;
            }

            doc.Text = sb.ToString();
        }

        // ---- entity → entmake serialization ----

        private static bool Serializable(Entity ent)
            => ent is Line || ent is Polyline || ent is Circle || ent is Arc || ent is DBText;

        private static List<string> Serialize(Entity ent)
        {
            var g = new StringBuilder("(entmake '(");
            switch (ent)
            {
                case Line l:
                    g.Append("(0 . \"LINE\") ").Append(Layer(l));
                    g.Append(Pt(10, l.StartPoint)).Append(Pt(11, l.EndPoint));
                    break;
                case Polyline p:
                    g.Append("(0 . \"LWPOLYLINE\") (100 . \"AcDbEntity\") ").Append(Layer(p));
                    g.Append("(100 . \"AcDbPolyline\") ");
                    g.Append($"(90 . {p.NumberOfVertices}) (70 . {(p.Closed ? 1 : 0)}) ");
                    for (int i = 0; i < p.NumberOfVertices; i++)
                    {
                        Point2d v = p.GetPoint2dAt(i);
                        g.Append($"(10 {N(v.X)} {N(v.Y)}) ");
                        double bulge = p.GetBulgeAt(i);
                        if (Math.Abs(bulge) > 1e-9)
                            g.Append($"(42 . {N(bulge)}) ");
                    }
                    break;
                case Circle c:
                    g.Append("(0 . \"CIRCLE\") ").Append(Layer(c));
                    g.Append(Pt(10, c.Center)).Append($"(40 . {N(c.Radius)}) ");
                    break;
                case Arc a:
                    g.Append("(0 . \"ARC\") ").Append(Layer(a));
                    g.Append(Pt(10, a.Center)).Append($"(40 . {N(a.Radius)}) ");
                    g.Append($"(50 . {N(a.StartAngle)}) (51 . {N(a.EndAngle)}) ");
                    break;
                case DBText t:
                    g.Append("(0 . \"TEXT\") ").Append(Layer(t));
                    g.Append(Pt(10, t.Position)).Append($"(40 . {N(t.Height)}) ");
                    g.Append($"(1 . {Q(t.TextString)}) ");
                    if (Math.Abs(t.Rotation) > 1e-9)
                        g.Append($"(50 . {N(t.Rotation)}) ");
                    if (t.HorizontalMode != TextHorizontalMode.TextLeft || t.VerticalMode != TextVerticalMode.TextBase)
                    {
                        g.Append($"(72 . {(int)t.HorizontalMode}) (73 . {(int)t.VerticalMode}) ");
                        g.Append(Pt(11, t.AlignmentPoint));
                    }
                    break;
                default:
                    return new List<string>();
            }

            string? xd = SerializeXData(ent);
            if (xd != null)
                g.Append(xd);

            g.Append("))");
            return new List<string> { g.ToString() };
        }

        /// <summary>The CARSON_WALL identity XData, verbatim — recreated entities keep their guid,
        /// so healers/sections/readers still recognise them. (The CARSON_LSP stamp is NOT exported;
        /// it is re-applied on every reload.)</summary>
        private static string? SerializeXData(Entity ent)
        {
            ResultBuffer? rb = null;
            try { rb = ent.GetXDataForApplication(WallXData.AppName); } catch { }
            if (rb == null)
                return null;

            var g = new StringBuilder($"(-3 ({Q(WallXData.AppName)} ");
            foreach (TypedValue tv in rb)
            {
                switch ((DxfCode)tv.TypeCode)
                {
                    case DxfCode.ExtendedDataRegAppName:
                        break;   // implied by the app list head
                    case DxfCode.ExtendedDataAsciiString:
                        g.Append($"(1000 . {Q((string)tv.Value)}) ");
                        break;
                    case DxfCode.ExtendedDataControlString:
                        g.Append($"(1002 . {Q((string)tv.Value)}) ");
                        break;
                    case DxfCode.ExtendedDataLayerName:
                        g.Append($"(1003 . {Q((string)tv.Value)}) ");
                        break;
                    case DxfCode.ExtendedDataHandle:
                        g.Append($"(1005 . {Q(tv.Value.ToString())}) ");
                        break;
                    case DxfCode.ExtendedDataXCoordinate:
                    case DxfCode.ExtendedDataWorldXCoordinate:
                    case DxfCode.ExtendedDataWorldXDisp:
                    case DxfCode.ExtendedDataWorldXDir:
                        var p = (Point3d)tv.Value;
                        g.Append($"({tv.TypeCode} {N(p.X)} {N(p.Y)} {N(p.Z)}) ");
                        break;
                    case DxfCode.ExtendedDataReal:
                    case DxfCode.ExtendedDataDist:
                    case DxfCode.ExtendedDataScale:
                        g.Append($"({tv.TypeCode} . {N(Convert.ToDouble(tv.Value, CultureInfo.InvariantCulture))}) ");
                        break;
                    case DxfCode.ExtendedDataInteger16:
                        g.Append($"(1070 . {Convert.ToInt32(tv.Value, CultureInfo.InvariantCulture)}) ");
                        break;
                    case DxfCode.ExtendedDataInteger32:
                        g.Append($"(1071 . {Convert.ToInt32(tv.Value, CultureInfo.InvariantCulture)}) ");
                        break;
                }
            }
            g.Append(")) ");
            return g.ToString();
        }

        private static string Layer(Entity e) => $"(8 . {Q(e.Layer)}) ";

        private static string Pt(int code, Point3d p) => $"({code} {N(p.X)} {N(p.Y)} {N(p.Z)}) ";

        internal static string N(double v)
        {
            string s = v.ToString("0.######", CultureInfo.InvariantCulture);
            return s.Contains(".") || s.Contains("e") || s.Contains("E") ? s : s + ".0";
        }

        private static string Q(string s)
            => "\"" + (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

        // ---- the CARSON_LSP provenance stamp ----

        internal static void EnsureLspApp(Transaction tr, Database db)
        {
            var rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (rat.Has(LspApp))
                return;
            rat.UpgradeOpen();
            var rec = new RegAppTableRecord { Name = LspApp };
            rat.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }

        internal static void Stamp(Transaction tr, Database db, Entity ent, string blockId)
        {
            EnsureLspApp(tr, db);
            ent.XData = new ResultBuffer(
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, LspApp),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, blockId));
        }

        internal static string? ReadStamp(Entity ent)
        {
            ResultBuffer? rb = null;
            try { rb = ent.GetXDataForApplication(LspApp); } catch { }
            if (rb == null)
                return null;
            foreach (TypedValue tv in rb)
                if (tv.TypeCode == (int)DxfCode.ExtendedDataAsciiString)
                    return tv.Value as string;
            return null;
        }
    }
}
