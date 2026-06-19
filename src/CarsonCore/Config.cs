using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Project-wide drawing defaults. Mutable so later stages / commands can override
    /// at runtime; values are in drawing units (see <see cref="Units"/>).
    /// </summary>
    public static class Config
    {
        /// <summary>Drawing units these defaults are expressed in.</summary>
        public static UnitsValue Units { get; set; } = UnitsValue.Inches;

        /// <summary>Default wall thickness, drawing units. 6" nominal exterior stud wall.</summary>
        public static double DefaultWallWidth { get; set; } = 6.0;

        /// <summary>Floor-to-floor height, drawing units. 10'-0" = 120".</summary>
        public static double FloorToFloorHeight { get; set; } = 120.0;

        /// <summary>Plot/annotation scale factor. 48 = 1/4" = 1'-0".</summary>
        public static double AnnotationScale { get; set; } = 48.0;
    }
}
