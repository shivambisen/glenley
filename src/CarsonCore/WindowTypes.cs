using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    // Procedural window types. Windows redraw the wall faces across the opening (the healer cut
    // the gap) plus glazing and any opening indication.

    public sealed class ProceduralWindowFixed : IObjectType
    {
        public string Family => "window";
        public string Key => "fixed";
        public string Display => "Fixed";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Faces(p, tr, ms);
            Sym.Glazing(p, tr, ms);
            Sym.Jambs(p, tr, ms);
        }
    }

    public sealed class ProceduralWindowSliding : IObjectType
    {
        public string Family => "window";
        public string Key => "sliding";
        public string Display => "Sliding";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Faces(p, tr, ms);
            Sym.Jambs(p, tr, ms);
            double g = p.WallWidth * 0.12;
            Sym.Line(p, tr, ms, p.At(-p.Half, -g), p.At(p.Width * 0.05, -g)); // panel 1
            Sym.Line(p, tr, ms, p.At(-p.Width * 0.05, g), p.At(p.Half, g));   // panel 2 (overlap)
        }
    }

    public sealed class ProceduralWindowCasement : IObjectType
    {
        public string Family => "window";
        public string Key => "casement";
        public string Display => "Casement";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Faces(p, tr, ms);
            Sym.Glazing(p, tr, ms);
            Sym.Jambs(p, tr, ms);
            Sym.Leaf(p, tr, ms, p.Hinge, p.FreeJamb, p.Width); // single casement swing
        }
    }

    public sealed class ProceduralWindowDoubleCasement : IObjectType
    {
        public string Family => "window";
        public string Key => "double-casement";
        public string Display => "Double casement";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Faces(p, tr, ms);
            Sym.Glazing(p, tr, ms);
            Sym.Jambs(p, tr, ms);
            double half = p.Width / 2.0;
            Sym.Leaf(p, tr, ms, p.JambA, p.Center, half);
            Sym.Leaf(p, tr, ms, p.JambB, p.Center, half);
        }
    }

    public sealed class ProceduralWindowBay : IObjectType
    {
        public string Family => "window";
        public string Key => "bay";
        public string Display => "Bay";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Jambs(p, tr, ms);
            double proj = System.Math.Max(p.Width * 0.30, p.WallWidth);
            double inset = p.Width * 0.20;
            double outer = p.HalfWall;        // start at the +face
            double front = p.HalfWall + proj; // projected front face
            double g = p.WallWidth / 5.0;

            Sym.Poly(p, tr, ms, new[]
            {
                (-p.Half, outer), (-p.Half + inset, front), (p.Half - inset, front), (p.Half, outer),
            });
            Sym.Poly(p, tr, ms, new[]
            {
                (-p.Half, outer - g), (-p.Half + inset, front - g), (p.Half - inset, front - g), (p.Half, outer - g),
            });
        }
    }

    public sealed class ProceduralWindowPocket : IObjectType
    {
        public string Family => "window";
        public string Key => "pocket";
        public string Display => "Pocket / slot";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Faces(p, tr, ms);
            Sym.Jambs(p, tr, ms);
            Sym.Line(p, tr, ms, p.At(-p.Half, 0), p.At(p.Half, 0)); // single slot line
        }
    }

    public sealed class ProceduralWindowOpening : IObjectType
    {
        public string Family => "window";
        public string Key => "opening";
        public string Display => "Opening (hole only)";
        public void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms)
        {
            Sym.Jambs(p, tr, ms);
        }
    }
}
