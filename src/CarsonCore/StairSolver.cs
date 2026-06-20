using System;
using System.Collections.Generic;

namespace CarsonCore
{
    /// <summary>The result of solving a stair: the geometry params + validation verdict.</summary>
    public sealed class StairSolution
    {
        public bool Ok;                 // false => do not draw; see Message
        public string Message;          // "OK", warnings, or the reason it can't fit
        public List<string> Warnings = new List<string>();

        public double Height;           // H, floor-to-floor
        public double RunLength;        // L, available run (0 = unconstrained)
        public double Width;            // W
        public string TypeKey;          // straight / L-shaped / U-shaped

        public int Risers;              // N
        public double Riser;            // R = H / N
        public double Going;            // T (Blondel)
        public int Treads;             // N - 1
        public double TotalRun;         // (N-1) * T  (single straight flight)
        public double PitchDeg;         // atan(R/T)

        public bool NeedsLanding;       // straight run exceeds L
        public int Flight1Risers;       // turning stairs: risers before the landing
        public int Flight2Risers;       // turning stairs: risers after the landing
    }

    /// <summary>
    /// Pure-math stair solver (Blondel). Computes riser count / riser / going from the
    /// floor-to-floor height, validates against riser / going / Blondel / pitch limits, and
    /// reports whether a straight flight fits the available run (or needs a landing → L/U).
    /// No drawing — unit-testable.
    /// </summary>
    public static class StairSolver
    {
        public const double IdealRiser = 175.0;
        public const double RiserMin = 150.0, RiserMax = 190.0, RiserHardMax = 196.0;
        public const double GoingMin = 250.0, GoingMax = 300.0, GoingCodeMin = 254.0;
        public const double BlondelLo = 600.0, BlondelHi = 640.0, BlondelTarget = 620.0;
        public const double PitchWarn = 37.0, PitchMax = 42.0;

        public static StairSolution Solve(double height, double runLength, double width, string typeKey)
        {
            var s = new StairSolution
            {
                Height = height, RunLength = runLength, Width = width, TypeKey = typeKey,
            };

            if (height <= 0)
            {
                s.Ok = false;
                s.Message = "Floor-to-floor height must be positive.";
                return s;
            }

            // 1) Riser count and actual riser, nudging N until the riser lands in range.
            int n = Math.Max(1, (int)Math.Round(height / IdealRiser));
            double r = height / n;
            while (r > RiserMax && n < 400) { n++; r = height / n; }
            while (r < RiserMin && n > 1) { n--; r = height / n; }

            // 2) Going from Blondel, clamped to the comfortable tread band.
            double t = BlondelTarget - 2.0 * r;
            if (t < GoingMin) t = GoingMin;
            if (t > GoingMax) t = GoingMax;

            s.Risers = n;
            s.Riser = r;
            s.Going = t;
            s.Treads = Math.Max(1, n - 1);
            s.TotalRun = s.Treads * t;
            s.PitchDeg = Math.Atan2(r, t) * 180.0 / Math.PI;

            // 3) Validate (hard errors block drawing; soft issues are warnings).
            var errors = new List<string>();

            if (r < RiserMin || r > RiserHardMax)
                errors.Add($"riser {r:0.#} mm outside {RiserMin:0}-{RiserHardMax:0} mm");
            else if (r > RiserMax)
                s.Warnings.Add($"riser {r:0.#} mm above preferred {RiserMax:0} mm");

            if (t < GoingCodeMin)
                errors.Add($"going {t:0.#} mm below code min {GoingCodeMin:0} mm");

            double blondel = 2 * r + t;
            if (blondel < BlondelLo || blondel > BlondelHi)
                s.Warnings.Add($"Blondel 2R+T = {blondel:0.#} mm outside {BlondelLo:0}-{BlondelHi:0} mm");

            if (s.PitchDeg > PitchMax)
                errors.Add($"pitch {s.PitchDeg:0.#}° too steep (max {PitchMax:0}°)");
            else if (s.PitchDeg > PitchWarn)
                s.Warnings.Add($"pitch {s.PitchDeg:0.#}° steep (>{PitchWarn:0}°)");

            // 4/5) Fit + landing. A turning stair splits the run around a landing.
            bool turning = IsTurning(typeKey);
            if (turning)
            {
                s.Flight1Risers = (n + 1) / 2; // ceil
                s.Flight2Risers = n - s.Flight1Risers;
                double perFlightRun = (Math.Max(s.Flight1Risers, s.Flight2Risers) - 1) * t;
                if (runLength > 0 && perFlightRun > runLength)
                    s.Warnings.Add($"each flight run {perFlightRun:0} mm still exceeds available {runLength:0} mm");
            }
            else
            {
                s.Flight1Risers = n;
                s.Flight2Risers = 0;
                if (runLength > 0 && s.TotalRun > runLength)
                {
                    s.NeedsLanding = true;
                    errors.Add($"straight run {s.TotalRun:0} mm exceeds available {runLength:0} mm — " +
                               "use an L- or U-shaped stair");
                }
            }

            s.Ok = errors.Count == 0;
            if (!s.Ok)
                s.Message = "Cannot fit: " + string.Join("; ", errors);
            else if (s.Warnings.Count > 0)
                s.Message = "OK — warnings: " + string.Join("; ", s.Warnings);
            else
                s.Message = "OK";
            return s;
        }

        public static bool IsTurning(string typeKey) =>
            string.Equals(typeKey, "L-shaped", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(typeKey, "U-shaped", StringComparison.OrdinalIgnoreCase);
    }
}
