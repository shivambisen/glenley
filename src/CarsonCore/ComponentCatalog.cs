using System;

namespace CarsonCore
{
    /// <summary>
    /// Registers the procedural furniture / fixture library into the Type Catalog. Each entry's
    /// Family is its generic ROLE; the preset backend registers learned blocks under the same
    /// roles, and the arrangement engine resolves a role to the best available (preset first).
    /// Add a component = add a registration here, not new code.
    ///
    /// LOCAL FRAME CONTRACT (see FurnishingSolver): origin at the footprint centre, +X = width;
    /// the piece's BACK is the +Y side (headboard, backrest, cistern, tap wall) and its front
    /// faces −Y. Wall-based placement presses +Y against the wall — a symbol drawn back-to-front
    /// here shows up 180° rotated in EVERY plan, so keep new symbols to this contract.
    /// </summary>
    public static class ComponentCatalog
    {
        // Furniture layers (added to LayerStandards).
        public const string Furn = "A-FURN";       // furniture
        public const string Fixt = "A-FLOR-FIXT";  // plumbing fixtures
        public const string Eqpm = "A-EQPM";       // appliances / equipment
        public const string Site = "A-SITE";       // car / solar (external)

        private static bool registered;

        public static void RegisterAll()
        {
            if (registered)
                return;
            registered = true;

            // ---- beds (head AgainstWall) ----
            Bed("bed-single", "Bed — single", 900, 2000, 1);
            Bed("bed-double", "Bed — double", 1500, 2000, 2);
            Bed("bed-king", "Bed — king", 1800, 2000, 2);

            // ---- seating + tables ----
            Reg("sofa", "Sofa (3-seat)", 2100, 900, PlacementHint.AgainstWall, Furn, Sofa);
            Reg("coffee-table", "Coffee table", 1100, 600, PlacementHint.Centered, Furn,
                p => { p.Outline(); p.InsetRect(70); });
            Reg("dining-table", "Dining table", 1600, 900, PlacementHint.Centered, Furn,
                p => { p.Outline(); p.InsetRect(90); });
            Reg("conference-table", "Conference table", 3000, 1200, PlacementHint.Centered, Furn,
                p => { p.Oval(0, 0, p.HW, p.HD); p.Oval(0, 0, p.HW - 120, p.HD - 120); });
            Reg("chair", "Chair", 500, 500, PlacementHint.Free, Furn, Chair);

            // ---- storage / work ----
            Reg("wardrobe", "Wardrobe", 1200, 600, PlacementHint.AgainstWall, Furn, Wardrobe);
            Reg("desk", "Desk", 1400, 700, PlacementHint.AgainstWall, Furn, Desk);
            Reg("bedside-table", "Bedside table", 450, 400, PlacementHint.AgainstWall, Furn,
                p => { p.Outline(); p.InsetRect(60); });
            Reg("console", "Console table", 1200, 350, PlacementHint.AgainstWall, Furn,
                p => { p.Outline(); p.Line(-p.HW, 0, p.HW, 0); });
            // Stage 30 — foyer pieces: what makes the entrance a place, not a hole in a wall.
            Reg("shoe-rack", "Shoe rack", 900, 300, PlacementHint.AgainstWall, Furn,
                p => { p.Outline(); p.Line(-p.HW, -p.HD / 3, p.HW, -p.HD / 3); p.Line(-p.HW, p.HD / 3, p.HW, p.HD / 3); });
            Reg("showcase", "Showcase / display unit", 1500, 450, PlacementHint.AgainstWall, Furn,
                p => { p.Outline(); p.Line(-p.HW / 3, -p.HD, -p.HW / 3, p.HD); p.Line(p.HW / 3, -p.HD, p.HW / 3, p.HD); });
            Reg("mirror", "Mirror", 600, 40, PlacementHint.WallMounted, Furn,
                p => { p.Outline(); p.Line(-p.HW, -p.HD, p.HW, p.HD); });
            Reg("plant", "Plant", 600, 600, PlacementHint.Free, Furn, Plant);

            // ---- plumbing fixtures ----
            Reg("wc", "WC / toilet", 400, 680, PlacementHint.AgainstWall, Fixt, Wc);
            Reg("washbasin", "Washbasin / vanity", 600, 460, PlacementHint.AgainstWall, Fixt, Washbasin);
            Reg("shower", "Shower (corner)", 900, 900, PlacementHint.Corner, Fixt, Shower);
            Reg("bathtub", "Bathtub", 1700, 750, PlacementHint.AgainstWall, Fixt, Bathtub);

            // ---- kitchen ----
            Reg("kitchen-base", "Kitchen base cabinet", 600, 600, PlacementHint.AgainstWall, Furn,
                p => { p.Outline(); p.Line(-p.HW, -p.HD + 40, p.HW, -p.HD + 40); }); // counter nosing at the front (−Y)
            Reg("kitchen-overhead", "Kitchen overhead cabinet", 600, 350, PlacementHint.WallMounted, Furn,
                p => { p.Outline(); p.Line(-p.HW, -p.HD, p.HW, p.HD); p.Line(-p.HW, p.HD, p.HW, -p.HD); });
            Reg("sink", "Kitchen sink", 800, 500, PlacementHint.AgainstWall, Fixt, Sink);
            Reg("hob", "Hob / cooktop", 600, 600, PlacementHint.AgainstWall, Eqpm, Hob);
            Reg("fridge", "Refrigerator", 700, 700, PlacementHint.AgainstWall, Eqpm, Fridge);
            Reg("tv", "TV (wall-mounted)", 1200, 80, PlacementHint.WallMounted, Eqpm,
                p => { p.Outline(); p.Line(0, -p.HD, 0, p.HD); });

            // ---- site / external ----
            Reg("car", "Car / parking stall", 2500, 5000, PlacementHint.GridUnit, Site, Car);
            Reg("solar-panel", "Solar panel", 1000, 2000, PlacementHint.GridUnit, Site, SolarPanel);
        }

        private static void Reg(string family, string display, double w, double d,
                                PlacementHint hint, string layer, Action<ComponentPen> draw)
            => TypeCatalog.Register(new ProceduralComponent(family, display, w, d, hint, layer, draw));

        // ---- symbol drawing ----

        private static void Bed(string family, string display, double w, double d, int pillows)
        {
            Reg(family, display, w, d, PlacementHint.AgainstWall, Furn, p =>
            {
                p.Outline();
                p.Line(-p.HW, p.HD * 0.35, p.HW, p.HD * 0.35); // duvet fold (foot toward -Y)
                double py0 = p.HD * 0.55, py1 = p.HD * 0.92;
                if (pillows <= 1)
                {
                    p.Rect(-p.HW * 0.45, py0, p.HW * 0.45, py1);
                }
                else
                {
                    p.Rect(-p.HW * 0.88, py0, -p.HW * 0.08, py1);
                    p.Rect(p.HW * 0.08, py0, p.HW * 0.88, py1);
                }
            });
        }

        private static void Sofa(ComponentPen p)
        {
            p.Outline();
            double arm = p.W * 0.10, back = p.D * 0.28;
            p.Rect(-p.HW, p.HD - back, p.HW, p.HD);          // back rest
            p.Rect(-p.HW, -p.HD, -p.HW + arm, p.HD);         // left arm
            p.Rect(p.HW - arm, -p.HD, p.HW, p.HD);           // right arm
            // seat cushions
            double x0 = -p.HW + arm, x1 = p.HW - arm, yt = p.HD - back;
            p.Line(x0 + (x1 - x0) / 3, -p.HD, x0 + (x1 - x0) / 3, yt);
            p.Line(x0 + 2 * (x1 - x0) / 3, -p.HD, x0 + 2 * (x1 - x0) / 3, yt);
        }

        private static void Chair(ComponentPen p)
        {
            p.Rect(-p.HW * 0.8, -p.HD * 0.8, p.HW * 0.8, p.HD * 0.8); // seat
            p.Rect(-p.HW * 0.8, p.HD * 0.55, p.HW * 0.8, p.HD * 0.85); // back
        }

        private static void Wardrobe(ComponentPen p)
        {
            p.Outline();
            p.Line(0, -p.HD, 0, p.HD);                          // door split
            p.Line(-p.HW, p.HD, 0, -p.HD);                      // open-swing indicator toward the front (−Y)
            p.Line(p.HW, p.HD, 0, -p.HD);
        }

        private static void Desk(ComponentPen p)
        {
            p.Outline();
            p.Rect(p.HW - p.W * 0.28, -p.HD, p.HW, p.HD);       // drawer pedestal
            p.Line(p.HW - p.W * 0.28, 0, p.HW, 0);
        }

        private static void Wc(ComponentPen p)
        {
            p.Rect(-p.HW * 0.85, p.HD - p.D * 0.22, p.HW * 0.85, p.HD); // cistern
            p.Oval(0, -p.HD * 0.12, p.HW * 0.85, p.HD * 0.62);          // bowl
            p.Oval(0, -p.HD * 0.12, p.HW * 0.55, p.HD * 0.42);          // seat opening
        }

        private static void Washbasin(ComponentPen p)
        {
            p.Outline();                                       // counter
            p.Oval(0, -p.HD * 0.05, p.HW * 0.7, p.HD * 0.6);   // basin
            p.Circle(0, p.HD * 0.7, 25);                       // tap
        }

        private static void Shower(ComponentPen p)
        {
            p.Outline();
            p.Line(-p.HW, -p.HD, p.HW, p.HD);                  // diagonals
            p.Line(-p.HW, p.HD, p.HW, -p.HD);
            p.Circle(0, 0, p.HW * 0.10);                       // drain
        }

        private static void Bathtub(ComponentPen p)
        {
            p.Outline();
            p.Rect(-p.HW + 90, -p.HD + 90, p.HW - 90, p.HD - 90); // inner tub
            p.Circle(p.HW - 250, 0, 30);                          // drain (one end)
        }

        private static void Sink(ComponentPen p)
        {
            p.Outline();                                       // counter
            p.Rect(-p.HW * 0.85, -p.HD * 0.6, -p.HW * 0.05, p.HD * 0.6); // left basin
            p.Rect(p.HW * 0.05, -p.HD * 0.6, p.HW * 0.85, p.HD * 0.6);   // right basin
            p.Circle(0, p.HD * 0.75, 25);                      // tap
        }

        private static void Hob(ComponentPen p)
        {
            p.Outline();
            double rx = p.HW * 0.42, ry = p.HD * 0.42, br = p.HW * 0.22;
            p.Circle(-rx, ry, br); p.Circle(rx, ry, br);
            p.Circle(-rx, -ry, br); p.Circle(rx, -ry, br);
        }

        private static void Fridge(ComponentPen p)
        {
            p.Outline();
            p.Line(-p.HW, p.HD * 0.0, p.HW, p.HD * 0.0);        // door line (across)
            p.Line(-p.HW * 0.7, -p.HD, -p.HW * 0.7, p.HD * 0.0); // handle on the front half (−Y)
        }

        private static void Car(ComponentPen p)
        {
            p.Outline();                                       // parking stall
            // car body inset within the stall
            double bx = p.HW - 350, by = p.HD - 400;
            p.Poly(true,
                (-bx, -by), (bx, -by), (bx, by * 0.6), (bx * 0.6, by),
                (-bx * 0.6, by), (-bx, by * 0.6));
            p.Line(-bx, by * 0.15, bx, by * 0.15);             // windshield
            p.Line(-bx, -by * 0.45, bx, -by * 0.45);           // rear screen
        }

        private static void Plant(ComponentPen p)
        {
            double r = Math.Min(p.HW, p.HD);
            p.Circle(0, 0, r);
            p.Circle(0, 0, r * 0.45);
            for (int i = 0; i < 8; i++)
            {
                double a = i * Math.PI / 4;
                p.Line(r * 0.45 * Math.Cos(a), r * 0.45 * Math.Sin(a), r * Math.Cos(a), r * Math.Sin(a));
            }
        }

        private static void SolarPanel(ComponentPen p)
        {
            p.Outline();
            for (int i = 1; i < 3; i++)
                p.Line(-p.HW + i * p.W / 3, -p.HD, -p.HW + i * p.W / 3, p.HD); // columns
            for (int j = 1; j < 6; j++)
                p.Line(-p.HW, -p.HD + j * p.D / 6, p.HW, -p.HD + j * p.D / 6); // rows
            p.Line(-p.HW, -p.HD, p.HW, p.HD);                  // orientation diagonal
        }
    }
}
