using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;

namespace CarsonCore
{
    /// <summary>
    /// The placement context handed to a type's <see cref="IObjectType.Draw"/>. It carries the
    /// resolved world placement (centre, along/across the host wall), size and hand, plus a
    /// helper to emit symbol geometry already tagged so healing can find and regenerate it.
    /// </summary>
    public class ObjectParams
    {
        public Guid Id;
        public Point3d Center;      // world centre of the opening on the host centerline
        public Vector3d Along;      // unit vector along the wall
        public Vector3d Across;     // unit vector across the wall (Along rotated +90°)
        public double Width;        // opening width (along the wall)
        public double WallWidth;    // host wall thickness (across)
        public int Hand;            // 0..3: bit0 = hinge jamb, bit1 = swing side
        public string Layer;        // A-DOOR or A-GLAZ

        // Stair parameters (used by stair types; ignored by openings). Width above = stair width.
        public int Risers;          // N
        public double Riser;        // R
        public double Going;        // T
        public int Flight1Risers;
        public int Flight2Risers;
        public double Height;       // H

        public double Half => Width / 2.0;
        public double HalfWall => WallWidth / 2.0;

        /// <summary>Jamb at the −Along end.</summary>
        public Point3d JambA => Center - Along * Half;
        /// <summary>Jamb at the +Along end.</summary>
        public Point3d JambB => Center + Along * Half;

        public bool HingeB => (Hand & 1) != 0;
        public Point3d Hinge => HingeB ? JambB : JambA;
        public Point3d FreeJamb => HingeB ? JambA : JambB;
        /// <summary>Direction the leaf swings (which side of the wall it opens to).</summary>
        public Vector3d SwingDir => (Hand & 2) != 0 ? -Across : Across;
        /// <summary>The two wall-face offsets (±half thickness).</summary>
        public Vector3d FaceOff => Across * HalfWall;

        /// <summary>A point in the opening's local frame: distance along the wall, distance across.</summary>
        public Point3d At(double along, double across) => Center + Along * along + Across * across;

        /// <summary>Append a symbol entity to model space, on the type's layer and tagged so the
        /// healer can erase/regenerate it and a pick can resolve back to the opening.</summary>
        public ObjectId Add(Transaction tr, BlockTableRecord ms, Entity e)
        {
            e.Layer = Layer;
            ObjectId id = ms.AppendEntity(e);
            tr.AddNewlyCreatedDBObject(e, true);
            e.XData = WallXData.SymbolXData(Id, Center);
            return id;
        }
    }

    /// <summary>
    /// A parametric object type drawn procedurally (never an imported block). One type can
    /// replace another of the same family without losing placement — this is the seam the swap
    /// feature and the deferred Stage-8 PresetBlockType plug into.
    /// </summary>
    public interface IObjectType
    {
        string Family { get; }   // "door" | "window" | "stair"
        string Key { get; }      // "single-swing", "casement", ...
        string Display { get; }  // shown in the swap dialog
        void Draw(ObjectParams p, Transaction tr, BlockTableRecord ms);
    }

    /// <summary>Registry of object types, grouped by family. Order of registration is preserved.</summary>
    public static class TypeCatalog
    {
        private static readonly Dictionary<string, List<IObjectType>> ByFamily =
            new Dictionary<string, List<IObjectType>>(StringComparer.OrdinalIgnoreCase);

        public static void Register(IObjectType type)
        {
            if (type == null)
                return;
            if (!ByFamily.TryGetValue(type.Family, out List<IObjectType> list))
            {
                list = new List<IObjectType>();
                ByFamily[type.Family] = list;
            }
            // Replace an existing same-key registration (idempotent re-registration).
            list.RemoveAll(t => string.Equals(t.Key, type.Key, StringComparison.OrdinalIgnoreCase));
            list.Add(type);
        }

        public static IEnumerable<IObjectType> ForFamily(string family)
        {
            return ByFamily.TryGetValue(family, out List<IObjectType> list)
                ? (IEnumerable<IObjectType>)list
                : Array.Empty<IObjectType>();
        }

        /// <summary>All registered family keys (door, window, and every component role).</summary>
        public static IEnumerable<string> Families() => ByFamily.Keys;

        public static IObjectType Get(string family, string key)
        {
            if (ByFamily.TryGetValue(family, out List<IObjectType> list))
            {
                foreach (IObjectType t in list)
                    if (string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase))
                        return t;
                if (list.Count > 0)
                    return list[0]; // graceful fallback to the family default
            }
            return null;
        }

        /// <summary>The default (first-registered) type of a family, or null.</summary>
        public static IObjectType Default(string family)
        {
            return ByFamily.TryGetValue(family, out List<IObjectType> list) && list.Count > 0
                ? list[0]
                : null;
        }

        /// <summary>Remove one registration. The catalog is process-global, so anything that
        /// registers a throwaway type (the eval's fake presets) must be able to take it back out
        /// — otherwise it leaks into every later drawing of the session. No-op when absent.</summary>
        public static void Unregister(string family, string key)
        {
            if (ByFamily.TryGetValue(family, out List<IObjectType> list))
                list.RemoveAll(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
        }
    }
}
