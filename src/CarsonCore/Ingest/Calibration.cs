using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.DatabaseServices;

namespace CarsonCore
{
    /// <summary>
    /// Scale/unit calibration for an ingest session: how many MILLIMETRES one SOURCE drawing unit
    /// represents. Glenley's model space is metric mm (see <see cref="Config"/>); imported plans
    /// arrive in anything — metres, feet, arbitrary raster pixels — so every ingest modality
    /// calibrates first (mandatory for images; also for unknown-unit DWGs) and the build step
    /// multiplies candidate geometry by <see cref="Factor"/> when materializing CC objects.
    /// </summary>
    public sealed class Calibration
    {
        /// <summary>Millimetres per source unit. 1.0 = the source is already mm.</summary>
        public double Factor = 1.0;
        public string Method = "default";   // points | dimension | manual | default
        public DateTime At = DateTime.MinValue;

        public double ToMm(double sourceUnits) => sourceUnits * Factor;
        public double FromMm(double mm) => Factor > 1e-12 ? mm / Factor : mm;

        public string Describe()
            => Math.Abs(Factor - 1.0) < 1e-9 && Method == "default"
                ? "1 source unit = 1 mm (default — CCCALIBRATE to change)"
                : $"1 source unit = {Factor:0.###} mm (set by {Method})";

        /// <summary>Two-points-plus-real-distance calibration: the user picked a span of
        /// <paramref name="drawnSourceUnits"/> and says it is really <paramref name="realMm"/>.</summary>
        public static Calibration FromDistance(double drawnSourceUnits, double realMm, string method = "points")
        {
            if (drawnSourceUnits < 1e-9)
                throw new ArgumentException("the picked points coincide — no span to calibrate from");
            if (realMm < 1e-9)
                throw new ArgumentException("the real distance must be positive");
            return new Calibration { Factor = realMm / drawnSourceUnits, Method = method, At = DateTime.Now };
        }

        /// <summary>Parse a real-world distance with an optional unit suffix into millimetres:
        /// "3000", "3000mm", "350cm", "3.5m", "12ft", "12'", "10in", "10\"", and the
        /// feet-and-inches architectural forms "27'-0\"", "5'-4\"", "12'6\"", "15'-9\"".
        /// Bare numbers are mm.</summary>
        public static bool TryParseDistance(string text, out double mm)
        {
            mm = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;

            // Feet-and-inches first: a foot/inch marker is unambiguous, and hand-drawn/OCR'd plans
            // dimension in feet — the tool must parse this itself, never lean on the LLM's arithmetic.
            if (TryParseFeetInches(text, out mm))
                return true;

            Match m = Regex.Match(text.Trim(),
                @"^([0-9]*\.?[0-9]+)\s*(mm|cm|m|ft|in|'|"")?$", RegexOptions.IgnoreCase);
            if (!m.Success)
                return false;
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture,
                                 out double v) || v <= 0)
                return false;
            switch (m.Groups[2].Value.ToLowerInvariant())
            {
                case "m": mm = v * 1000.0; break;
                case "cm": mm = v * 10.0; break;
                case "ft": case "'": mm = v * 304.8; break;
                case "in": case "\"": mm = v * 25.4; break;
                default: mm = v; break;   // mm or bare number
            }
            return true;
        }

        /// <summary>Parse an imperial feet-and-inches string into millimetres — "27'-0\"", "5'-4\"",
        /// "12'6\"", "8'", "6\"", tolerating unicode primes/quotes (’ ′ ” ″) and the word forms
        /// (ft, feet, in, inch). Returns false for anything without a foot/inch marker (a bare number
        /// is metric mm and belongs to <see cref="TryParseDistance"/>). Inches ≥ 12 is malformed.</summary>
        public static bool TryParseFeetInches(string text, out double mm)
        {
            mm = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string t = text.Trim()
                .Replace('’', '\'').Replace('′', '\'')   // ’ ′ → '
                .Replace('”', '"').Replace('″', '"');    // ” ″ → "
            t = Regex.Replace(t, @"\b(feet|foot|ft)\b\.?", "'", RegexOptions.IgnoreCase);
            t = Regex.Replace(t, @"\b(inches|inch|in)\b\.?", "\"", RegexOptions.IgnoreCase);
            if (t.IndexOf('\'') < 0 && t.IndexOf('"') < 0)
                return false;   // no imperial marker — not a feet-inches string

            Match m = Regex.Match(t,
                "^\\s*(?:([0-9]+(?:\\.[0-9]+)?)\\s*')?\\s*[-–\\s]?\\s*(?:([0-9]+(?:\\.[0-9]+)?)\\s*\")?\\s*$");
            if (!m.Success || (!m.Groups[1].Success && !m.Groups[2].Success))
                return false;
            double feet = m.Groups[1].Success
                ? double.Parse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture) : 0;
            double inch = m.Groups[2].Success
                ? double.Parse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture) : 0;
            if (inch >= 12.0)
                return false;   // inches must be a remainder < 12 — reject a mis-parse
            mm = feet * 304.8 + inch * 25.4;
            return mm > 1e-9;
        }
    }

    /// <summary>Per-drawing persistence of the ingest calibration (NOD xrecord), so it survives
    /// save/reopen for the whole ingest session — set once, every modality reads it.</summary>
    public static class CalibrationStore
    {
        public const string DictName = "CARSON_INGEST_CAL";
        private const string Key = "cal";

        public static void Save(Transaction tr, Database db, Calibration c)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            DBDictionary dict;
            if (nod.Contains(DictName))
            {
                dict = (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForWrite);
            }
            else
            {
                nod.UpgradeOpen();
                dict = new DBDictionary();
                nod.SetAt(DictName, dict);
                tr.AddNewlyCreatedDBObject(dict, true);
            }
            var xrec = new Xrecord
            {
                Data = new ResultBuffer(
                    new TypedValue((int)DxfCode.Real, c.Factor),
                    new TypedValue((int)DxfCode.Text, c.Method ?? ""),
                    new TypedValue((int)DxfCode.Text, c.At.ToString("o"))),
            };
            dict.SetAt(Key, xrec);
            tr.AddNewlyCreatedDBObject(xrec, true);
        }

        /// <summary>The stored calibration, or null when none was ever set.</summary>
        public static Calibration Load(Transaction tr, Database db)
        {
            try
            {
                var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
                if (!nod.Contains(DictName))
                    return null;
                var dict = (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForRead);
                if (!dict.Contains(Key))
                    return null;
                TypedValue[] v = ((Xrecord)tr.GetObject(dict.GetAt(Key), OpenMode.ForRead)).Data.AsArray();
                var c = new Calibration
                {
                    Factor = Convert.ToDouble(v[0].Value),
                    Method = v.Length > 1 ? Convert.ToString(v[1].Value) : "manual",
                };
                if (v.Length > 2 && DateTime.TryParse(Convert.ToString(v[2].Value), null,
                        DateTimeStyles.RoundtripKind, out DateTime at))
                    c.At = at;
                return c.Factor > 1e-12 ? c : null;
            }
            catch
            {
                return null;
            }
        }

        public static void Clear(Transaction tr, Database db)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (!nod.Contains(DictName))
                return;
            var dict = (DBDictionary)tr.GetObject(nod.GetAt(DictName), OpenMode.ForWrite);
            if (dict.Contains(Key))
                dict.Remove(Key);
        }
    }
}
