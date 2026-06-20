using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;

namespace CarsonCore
{
    /// <summary>
    /// Drag-jig that shows a ghost preview of the stair laid along the committed path plus the
    /// live cursor point. The first segment can be locked parallel to a nearby wall.
    /// </summary>
    internal sealed class StairJig : DrawJig
    {
        public readonly List<Point3d> Path;
        public double Going, Width;
        public int TotalTreads, OpenSide;
        public Vector3d? AlignDir; // lock the first segment parallel to a wall
        public Point3d Cursor;

        public StairJig(List<Point3d> path)
        {
            Path = path;
            Cursor = path[path.Count - 1];
        }

        protected override SamplerStatus Sampler(JigPrompts prompts)
        {
            var opts = new JigPromptPointOptions("\nNext point (Enter to finish): ")
            {
                UserInputControls = UserInputControls.Accept3dCoordinates
                                    | UserInputControls.NullResponseAccepted,
                UseBasePoint = true,
                BasePoint = Path[Path.Count - 1],
            };
            PromptPointResult res = prompts.AcquirePoint(opts);
            if (res.Status != PromptStatus.OK)
                return SamplerStatus.NoChange;

            Point3d p = Constrain(res.Value);
            if (p.DistanceTo(Cursor) < 1e-6)
                return SamplerStatus.NoChange;
            Cursor = p;
            return SamplerStatus.OK;
        }

        /// <summary>Project the cursor onto the wall-parallel line for the first segment.</summary>
        public Point3d Constrain(Point3d raw)
        {
            if (AlignDir.HasValue && Path.Count == 1 && AlignDir.Value.Length > 1e-6)
            {
                Vector3d u = AlignDir.Value.GetNormal();
                double t = (raw - Path[0]).DotProduct(u);
                return Path[0] + u * t;
            }
            return raw;
        }

        protected override bool WorldDraw(WorldDraw draw)
        {
            var ghost = new List<Point3d>(Path) { Cursor };
            foreach (StairSeg s in StairPath.Plan(ghost, Going, Width, TotalTreads, OpenSide))
                draw.Geometry.WorldLine(s.A, s.B);
            return true;
        }
    }
}
