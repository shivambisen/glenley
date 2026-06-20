using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;

namespace CarsonCore
{
    /// <summary>
    /// Drag-jig ghost for the corner-based stair. The committed corners plus the live cursor form
    /// the corner path; the centerline is derived from it. Shows the footprint, treads, per-flight
    /// arrows, railings (double lines) and a live "placed/total treads" readout. Keywords Side
    /// (flip width side) and Rail (cycle railing) are handled by the command loop.
    /// </summary>
    internal sealed class StairJig : DrawJig
    {
        public readonly List<Point3d> Corners;
        public double Going, Width;
        public int TotalTreads, Side;     // Side: +1 / -1 = which side the width extends
        public RailMode Rail;             // already resolved to a concrete mode
        public Vector3d? AlignDir;        // lock the first segment parallel to a wall
        public Point3d Cursor;
        public int Placed;

        public StairJig(List<Point3d> corners)
        {
            Corners = corners;
            Cursor = corners[corners.Count - 1];
        }

        protected override SamplerStatus Sampler(JigPrompts prompts)
        {
            var opts = new JigPromptPointOptions
            {
                UserInputControls = UserInputControls.Accept3dCoordinates
                                    | UserInputControls.NullResponseAccepted,
                UseBasePoint = true,
                BasePoint = Corners[Corners.Count - 1],
            };
            opts.SetMessageAndKeywords(
                $"\nNext corner or [Side/Rail] (rail={Rail}, Enter to finish): ", "Side Rail");

            PromptPointResult res = prompts.AcquirePoint(opts);
            if (res.Status != PromptStatus.OK)
                return SamplerStatus.NoChange; // keyword / Enter handled by the command loop

            Point3d p = Constrain(res.Value);
            if (p.DistanceTo(Cursor) < 1e-6)
                return SamplerStatus.NoChange;
            Cursor = p;
            return SamplerStatus.OK;
        }

        /// <summary>Lock the first segment to the wall direction, if set.</summary>
        public Point3d Constrain(Point3d raw)
        {
            if (AlignDir.HasValue && Corners.Count == 1 && AlignDir.Value.Length > 1e-6)
            {
                Vector3d u = AlignDir.Value.GetNormal();
                return Corners[0] + u * (raw - Corners[0]).DotProduct(u);
            }
            return raw;
        }

        protected override bool WorldDraw(WorldDraw draw)
        {
            var corners = new List<Point3d>(Corners) { Cursor };
            List<Point3d> centerline = StairPath.Centerline(corners, Width, Side);
            foreach (StairSeg s in StairPath.Plan(centerline, Going, Width, TotalTreads, Rail, out Placed))
                draw.Geometry.WorldLine(s.A, s.B);

            string msg = $"{Placed}/{TotalTreads} treads";
            double h = Math.Max(180, Math.Min(Width * 0.25, 300));
            draw.Geometry.Text(Cursor + new Vector3d(h, h, 0), Vector3d.ZAxis, Vector3d.XAxis, h, 1.0, 0.0, msg);
            return true;
        }
    }
}
