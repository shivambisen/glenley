using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    // Procedural door types. Each draws its symbol in the opening's local frame; the wall break
    // itself is produced by the healer (it subtracts the opening footprint from the wall region).

    public sealed class ProceduralDoorSingle : IObjectType
    {
        public string Family => "door";
        public string Key => "single-swing";
        public string Display => "Single swing";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Jambs(p, tr, ms);
            Sym.Leaf(p, tr, ms, p.Hinge, p.FreeJamb, p.Width);
        }
    }

    public sealed class ProceduralDoorDouble : IObjectType
    {
        public string Family => "door";
        public string Key => "double-swing";
        public string Display => "Double swing";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Jambs(p, tr, ms);
            double half = p.Width / 2.0;
            Sym.Leaf(p, tr, ms, p.JambA, p.Center, half); // left leaf
            Sym.Leaf(p, tr, ms, p.JambB, p.Center, half); // right leaf
        }
    }

    public sealed class ProceduralDoorSliding : IObjectType
    {
        public string Family => "door";
        public string Key => "sliding";
        public string Display => "Sliding";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Jambs(p, tr, ms);
            double t = p.WallWidth * 0.30;
            Sym.Line(p, tr, ms, p.At(-p.Half, 0), p.At(p.Half, 0)); // track
            Sym.Rect(p, tr, ms, -p.Half, p.Width * 0.05, 0, t);     // panel on +side
            Sym.Rect(p, tr, ms, -p.Width * 0.05, p.Half, -t, 0);    // panel on -side
        }
    }

    public sealed class ProceduralDoorPocket : IObjectType
    {
        public string Family => "door";
        public string Key => "pocket";
        public string Display => "Pocket";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Jambs(p, tr, ms);
            double t = p.WallWidth * 0.30;
            // Panel shown drawn across the opening...
            Sym.Rect(p, tr, ms, -p.Half, p.Half * 0.1, -t / 2, t / 2);
            // ...sliding into the wall pocket beyond the hinge jamb.
            double dir = p.HingeB ? 1.0 : -1.0;
            double j = p.HingeB ? p.Half : -p.Half;
            Sym.Line(p, tr, ms, p.At(j, 0), p.At(j + dir * p.Width, 0));
        }
    }

    public sealed class ProceduralDoorOpening : IObjectType
    {
        public string Family => "door";
        public string Key => "opening";
        public string Display => "Opening (hole only)";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Jambs(p, tr, ms);
        }
    }
}
