using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>What a piece of source geometry is proposed to become.</summary>
    public enum CandidateKind { Wall, Opening, Room, Column, Stair, Furniture }

    /// <summary>Review state of a candidate. Only ACCEPTED candidates are ever built; a rejected
    /// candidate leaves nothing behind (it never existed in the drawing — the staging model and
    /// its ghost overlay are the only places it lives).</summary>
    public enum CandidateStatus { Pending, Accepted, Rejected }

    /// <summary>
    /// Pure-data snapshot of ONE source entity (or, for image/single-line modalities, one detected
    /// primitive). The classifier works exclusively on these — no database access — so it is
    /// name-independent, modality-independent and headless-testable. Every candidate carries the
    /// <see cref="Id"/>s of the shapes it came from (the back-reference the dry-run review shows).
    /// </summary>
    public sealed class SourceShape
    {
        public string Id = "";       // entity handle, or a synthetic id for non-DWG modalities
        public string Kind = "";     // line|polyline|circle|arc|text|block|dimension|hatch|other
        public string Layer = "";
        public List<Point3d> Pts = new List<Point3d>();  // vertices / [start,end] / [position]
        public bool Closed;
        public string Text = "";     // text string, or the block's name
        public Point3d Center;       // circle/arc centre
        public double Radius;        // circle/arc
        public double SweepDeg;      // arc sweep, degrees
        public double Rotation;      // block rotation, radians
        public bool Filled;          // solid hatch
        public double Measurement;   // dimension measured value, source units
        public Point3d Anchor;       // representative point (review display / hit-testing)

        /// <summary>Snapshot a database entity. Returns null for Glenley smart objects (they are
        /// already CC — ingestion only interprets PLAIN geometry) and for the unsnapshotable.</summary>
        public static SourceShape From(Transaction tr, Entity ent)
        {
            if (ent == null)
                return null;
            try
            {
                if (WallXData.Marker(ent) != null)
                    return null;   // already a Glenley object — not ingestion source

                var s = new SourceShape { Id = ent.Handle.ToString(), Layer = ent.Layer ?? "" };
                switch (ent)
                {
                    case Line l:
                        s.Kind = "line";
                        s.Pts.Add(l.StartPoint);
                        s.Pts.Add(l.EndPoint);
                        break;
                    case Polyline pl:
                        s.Kind = "polyline";
                        for (int i = 0; i < pl.NumberOfVertices; i++)
                            s.Pts.Add(pl.GetPoint3dAt(i));
                        s.Closed = pl.Closed ||
                                   (s.Pts.Count >= 4 && s.Pts[0].DistanceTo(s.Pts[s.Pts.Count - 1]) < 1e-6);
                        break;
                    case Circle c:
                        s.Kind = "circle";
                        s.Center = c.Center;
                        s.Radius = c.Radius;
                        break;
                    case Arc a:
                        s.Kind = "arc";
                        s.Center = a.Center;
                        s.Radius = a.Radius;
                        s.SweepDeg = a.TotalAngle * 180.0 / Math.PI;
                        s.Pts.Add(a.StartPoint);
                        s.Pts.Add(a.EndPoint);
                        break;
                    case DBText t:
                        s.Kind = "text";
                        s.Text = t.TextString ?? "";
                        s.Pts.Add(t.Position);
                        break;
                    case MText mt:
                        s.Kind = "text";
                        s.Text = mt.Text ?? "";
                        s.Pts.Add(mt.Location);
                        break;
                    case BlockReference br:
                        s.Kind = "block";
                        s.Rotation = br.Rotation;
                        s.Pts.Add(br.Position);
                        try
                        {
                            ObjectId defId = br.DynamicBlockTableRecord.IsNull
                                ? br.BlockTableRecord : br.DynamicBlockTableRecord;
                            s.Text = ((BlockTableRecord)tr.GetObject(defId, OpenMode.ForRead)).Name;
                        }
                        catch { s.Text = ""; }
                        break;
                    case Dimension dim:
                        s.Kind = "dimension";
                        s.Text = dim.DimensionText ?? "";
                        try { s.Measurement = dim.Measurement; } catch { }
                        // What exactly is dimensioned — lets the single-line reader (Stage 22)
                        // match a dimension to the wall nodes it spans.
                        if (dim is RotatedDimension rd)
                        { s.Pts.Add(rd.XLine1Point); s.Pts.Add(rd.XLine2Point); }
                        else if (dim is AlignedDimension ad)
                        { s.Pts.Add(ad.XLine1Point); s.Pts.Add(ad.XLine2Point); }
                        break;
                    case Hatch h:
                        s.Kind = "hatch";
                        s.Filled = string.Equals(h.PatternName, "SOLID", StringComparison.OrdinalIgnoreCase);
                        break;
                    default:
                        s.Kind = "other";
                        break;
                }

                // Representative point: first vertex / centre / extents centre.
                if (s.Pts.Count > 0)
                    s.Anchor = s.Pts[0];
                else if (s.Kind == "circle" || s.Kind == "arc")
                    s.Anchor = s.Center;
                else
                {
                    try
                    {
                        Extents3d ex = ent.GeometricExtents;
                        s.Anchor = new Point3d((ex.MinPoint.X + ex.MaxPoint.X) / 2,
                                               (ex.MinPoint.Y + ex.MaxPoint.Y) / 2, 0);
                    }
                    catch { }
                }
                return s;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// One proposed CC object: what it would become, how sure the classifier is, which source
    /// shapes it came from, and its review status. All geometry is in SOURCE units — the build
    /// step applies the calibration factor when materializing.
    /// </summary>
    public sealed class Candidate
    {
        public int Seq;                                   // unique within the session
        public CandidateKind Kind;
        public double Confidence;                         // 0..1 — shown in the dry-run, always confirmable
        public CandidateStatus Status = CandidateStatus.Pending;
        public List<string> SourceIds = new List<string>();  // back-reference to SourceShape.Id
        public List<Point3d> Path = new List<Point3d>();  // wall centerline / room boundary / arc chord
        public Point3d Center;                            // column/opening/furniture anchor
        public double Width;                              // wall/opening/stair width (source units)
        public double SizeA, SizeB;                       // column footprint (source units)
        public bool Round;                                // round column
        public double Rotation;                           // furniture rotation, radians
        public string Role = "";                          // wall: EXT-WALLS/INT-WALLS · furniture: catalog role
        public string Family = "";                        // opening: door | window
        public string TypeKey = "";                       // opening: catalog type key ("" = family default;
                                                          // "opening" = cased, no leaf — Stage 31)
        public int Hand;                                  // opening: resolved swing (0..3) — 0 until the build orients it
        public Point3d? SwingHint;                        // opening: a point on the side the leaf opens toward (AI/arc read)
        public Point3d? HingeHint;                        // opening: the hinge/pivot point (AI/arc read)
        public string Name = "";                          // room name (source label text)
        public string RoomType = "";                      // RoomTaxonomy key
        public string Note = "";                          // why the classifier thinks so
        public Guid BuiltId = Guid.Empty;                 // filled by the build step
        public string BuildError = "";                    // why it could not be built

        public string Label => Kind.ToString().Substring(0, 1) + Seq;   // W1, O2, R3, C4, F5

        /// <summary>Anchor point for overlays/labels: centre, else path centroid.</summary>
        public Point3d AnchorPoint()
        {
            if (Kind == CandidateKind.Wall || Kind == CandidateKind.Room)
                return Path.Count > 0 ? RoomGeometry.Centroid(Path) : Center;
            return Center;
        }

        /// <summary>One review line; sizes reported in real mm via the calibration factor.</summary>
        public string Describe(double mmPerUnit)
        {
            double f = mmPerUnit > 1e-12 ? mmPerUnit : 1.0;
            string what;
            switch (Kind)
            {
                case CandidateKind.Wall:
                    what = $"wall {Width * f:0} mm thick, {WallBuilder.TotalLength(Path) * f / 1000.0:0.0} m " +
                           $"long ({Role})";
                    break;
                case CandidateKind.Opening:
                    what = $"{(Family.Length > 0 ? Family : "opening")} {Width * f:0} mm wide at " +
                           $"({Center.X:0},{Center.Y:0})";
                    break;
                case CandidateKind.Room:
                    string nm = Name.Length > 0 ? $"'{Name}'" : "(unnamed)";
                    what = $"room {nm}{(RoomType.Length > 0 ? " · " + RoomType : "")}" +
                           (Path.Count >= 3 ? $", {RoomGeometry.Area(Path) * f * f / 1.0e6:0.0} m2" :
                                              " (boundary traced at build)");
                    break;
                case CandidateKind.Column:
                    what = Round ? $"round column D{SizeA * f:0} mm at ({Center.X:0},{Center.Y:0})"
                                 : $"column {SizeA * f:0}x{SizeB * f:0} mm at ({Center.X:0},{Center.Y:0})";
                    break;
                case CandidateKind.Stair:
                    what = $"default U stair {Width * f:0} mm wide" +
                           (SizeA > 0 ? $", floor height {SizeA * f:0} mm" : "");
                    break;
                default:
                    what = $"furniture '{Role}' at ({Center.X:0},{Center.Y:0})";
                    break;
            }
            string note = Note.Length > 0 ? $" — {Note}" : "";
            return $"{Label,-3} {what}  [conf {Confidence:0.00}]{note} ← {SourceIds.Count} source shape(s)";
        }
    }

    /// <summary>
    /// The staging model of one ingest run: proposed candidates + the source shapes NOTHING could
    /// classify (kept, flagged, never dropped) + the calibration in force. This is what the
    /// dry-run overlay renders and what the review commands edit; only its ACCEPTED entries are
    /// ever materialized.
    /// </summary>
    public sealed class CandidateModel
    {
        public Calibration Cal = new Calibration();
        public string SourceDesc = "";
        public List<Candidate> Items = new List<Candidate>();
        public List<SourceShape> Unclassified = new List<SourceShape>();
        public int DimsRead;                              // dimensions consumed as calibration hints
        public List<string> Notes = new List<string>();  // analysis reports (dimension checks, …)
        private int nextSeq;

        public Candidate Add(CandidateKind kind)
        {
            var c = new Candidate { Seq = ++nextSeq, Kind = kind };
            Items.Add(c);
            return c;
        }

        /// <summary>Adopt an externally created candidate (the AI-assist hook) into the model.</summary>
        public Candidate Adopt(Candidate c)
        {
            c.Seq = ++nextSeq;
            Items.Add(c);
            return c;
        }

        public int CountOf(CandidateStatus st) => Items.Count(c => c.Status == st);

        public Candidate Find(string label)
            => Items.FirstOrDefault(c => string.Equals(c.Label, label, StringComparison.OrdinalIgnoreCase));

        /// <summary>The full review listing (also printed by CCINGEST).</summary>
        public string Listing()
        {
            var sb = new StringBuilder();
            sb.Append($"INGEST CANDIDATES — {SourceDesc}");
            sb.Append($"\n  calibration: {Cal.Describe()}");
            foreach (string n in Notes)
                sb.Append("\n  " + n);
            foreach (Candidate c in Items)
                sb.Append($"\n  [{c.Status,-8}] {c.Describe(Cal.Factor)}");
            if (DimsRead > 0)
                sb.Append($"\n  {DimsRead} dimension(s) read (calibration hints — see CCCALIBRATE)");
            if (Unclassified.Count > 0)
            {
                sb.Append($"\n  {Unclassified.Count} entities unclassified — review (never deleted):");
                foreach (SourceShape s in Unclassified.Take(8))
                    sb.Append($"\n    {s.Kind} '{s.Id}' on layer {s.Layer} near ({s.Anchor.X:0},{s.Anchor.Y:0})");
                if (Unclassified.Count > 8)
                    sb.Append($"\n    … and {Unclassified.Count - 8} more");
            }
            sb.Append($"\n  {CountOf(CandidateStatus.Accepted)} accepted · {CountOf(CandidateStatus.Pending)} " +
                      $"pending · {CountOf(CandidateStatus.Rejected)} rejected — CCINGESTREVIEW to " +
                      "accept/reject/fix, CCINGESTBUILD to materialize, CCINGESTCANCEL to discard");
            return sb.ToString();
        }
    }

    /// <summary>The one live ingest session (a staging model under review). Modality readers
    /// (Stages 22–24) create it; the review/build commands operate on it.</summary>
    public static class IngestSession
    {
        public static CandidateModel Current;

        public static void Clear()
        {
            Current = null;
            IngestOverlay.Clear();
        }
    }
}
