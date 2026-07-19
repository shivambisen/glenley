using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Project-wide drawing defaults. Mutable so later stages / commands can override
    /// at runtime; values are in drawing units (see <see cref="Units"/>).
    /// Glenley is metric / millimetre-based (YQArch convention), so wall presets are mm.
    /// </summary>
    public static class Config
    {
        /// <summary>Drawing units these defaults are expressed in.</summary>
        public static UnitsValue Units { get; set; } = UnitsValue.Millimeters;

        /// <summary>Default wall thickness, drawing units. 200 mm nominal exterior wall.</summary>
        public static double DefaultWallWidth { get; set; } = 200.0;

        /// <summary>Selectable wall-width presets, drawing units (exterior / interior).</summary>
        public static double[] WallWidthPresets { get; set; } = { 200.0, 150.0 };

        /// <summary>Floor-to-floor height, drawing units. 3000 mm.</summary>
        public static double FloorToFloorHeight { get; set; } = 3000.0;

        /// <summary>Plot/annotation scale factor. 100 = 1:100.</summary>
        public static double AnnotationScale { get; set; } = 100.0;

        /// <summary>Diameter of grid bubble tags, drawing units.</summary>
        public static double GridBubbleSize { get; set; } = 300.0;

        /// <summary>Default column size (square side / diameter), drawing units.</summary>
        public static double ColumnSize { get; set; } = 300.0;

        /// <summary>Default door leaf width, drawing units.</summary>
        public static double DoorWidth { get; set; } = 900.0;

        /// <summary>Default window width, drawing units.</summary>
        public static double WindowWidth { get; set; } = 1200.0;

        // ---- section level/datum heights (Stage 12D annotation; all above FFL unless noted) ----

        /// <summary>Lintel / opening-head height above FFL (door & window head), drawing units.</summary>
        public static double LintelHeight { get; set; } = 2100.0;

        /// <summary>Window sill height above FFL, drawing units.</summary>
        public static double SillHeight { get; set; } = 900.0;

        /// <summary>Representative beam depth, for the BEAM BOTTOM datum (FFL + height − this), drawing units.</summary>
        public static double BeamDepth { get; set; } = 450.0;

        /// <summary>Plinth height above road level (the ground floor sits on the plinth), drawing units.</summary>
        public static double PlinthHeight { get; set; } = 600.0;

        /// <summary>Parapet height above the terrace slab, drawing units.</summary>
        public static double ParapetHeight { get; set; } = 1000.0;
    }
}
