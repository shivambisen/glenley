using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(CarsonCore.DevTest))]

namespace CarsonCore
{
    /// <summary>
    /// Headless smoke test (run via accoreconsole). Exercises wall + opening + slide + delete
    /// through the real heal pipeline and writes PASS/FAIL lines to a log file, so the core
    /// geometry can be verified without the GUI.
    /// </summary>
    public class DevTest
    {
        private const string LogPath = @"C:\dev\carson_2\selftest.log";

        [CommandMethod("CCSELFTEST")]
        public void CcSelfTest()
        {
            var log = new StringBuilder();
            void Line(string s) => log.AppendLine(s);

            WallReactor.Suspend(); // keep the test deterministic
            try
            {
                CarsonTypes.RegisterAll();

                // 1) A straight wall.
                Guid wallId = Guid.Empty;
                var center = new List<Point3d> { new Point3d(0, 0, 0), new Point3d(5000, 0, 0) };
                Txn.Run((tr, db) => wallId = WallBuilder.CreateAxis(tr, db, center, 200, "EXT-WALLS", false));
                Txn.Run((tr, db) => WallHealer.HealAll(tr, db));
                int faces1 = Count(WallXData.FaceMarker);
                Line($"[1] wall created. faces={faces1}  => {(faces1 >= 2 ? "PASS" : "FAIL")}");

                // 2) A door at the middle.
                Guid host = Guid.Empty; double pos = 0; bool found = false;
                Txn.Run((tr, db) =>
                {
                    found = OpeningStore.FindHostWall(tr, db, new Point3d(2500, 0, 0),
                        out Guid h, out double pd, out double _, out string _);
                    if (found) { host = h; pos = pd; }
                });
                Line($"[2a] host found={found} pos={pos:0}  => {(found ? "PASS" : "FAIL")}");

                var door = new OpeningRecord
                {
                    Id = Guid.NewGuid(), Family = "door", TypeKey = "single-swing",
                    HostId = host, PosDist = pos, Width = 900, Hand = 0,
                };
                Txn.Run((tr, db) => OpeningStore.Save(tr, db, door));
                Txn.Run((tr, db) => WallHealer.HealAll(tr, db));
                int sym2 = Count(WallXData.SymMarker);
                int faces2 = Count(WallXData.FaceMarker);
                Line($"[2b] door placed. symbols={sym2} faces={faces2}  => " +
                     $"{(sym2 == 1 && faces2 >= 2 ? "PASS" : "FAIL")}");

                // 3) Slide: move the block off-axis; heal should snap it back onto the wall.
                MoveFirstSymbol(new Point3d(1500, 300, 0));
                Txn.Run((tr, db) => WallHealer.HealAll(tr, db));
                double newPos = FirstOpeningPos();
                int sym3 = Count(WallXData.SymMarker);
                Line($"[3] slid. posDist={newPos:0} symbols={sym3}  => " +
                     $"{(Math.Abs(newPos - 1500) < 60 && sym3 == 1 ? "PASS" : "FAIL")}");

                // 4) Delete: remove the record; heal should drop the symbol and close the wall.
                Txn.Run((tr, db) => OpeningStore.Remove(tr, db, door.Id));
                Txn.Run((tr, db) => WallHealer.HealAll(tr, db));
                int sym4 = Count(WallXData.SymMarker);
                int faces4 = Count(WallXData.FaceMarker);
                Line($"[4] deleted. symbols={sym4} faces={faces4}  => " +
                     $"{(sym4 == 0 && faces4 >= 2 ? "PASS" : "FAIL")}");
            }
            catch (System.Exception ex)
            {
                Line("EXCEPTION: " + ex);
            }
            finally
            {
                WallReactor.Resume();
            }

            try { File.WriteAllText(LogPath, log.ToString()); } catch { }
            Application.DocumentManager.MdiActiveDocument?.Editor.WriteMessage("\n" + log);
        }

        private static int Count(string marker)
        {
            int n = 0;
            Txn.Run((tr, db) =>
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId oid in ms)
                    if (tr.GetObject(oid, OpenMode.ForRead) is Entity e && WallXData.Marker(e) == marker)
                        n++;
            });
            return n;
        }

        private static void MoveFirstSymbol(Point3d target)
        {
            Txn.Run((tr, db) =>
            {
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                foreach (ObjectId oid in ms)
                {
                    if (tr.GetObject(oid, OpenMode.ForRead) is BlockReference bref
                        && WallXData.Marker(bref) == WallXData.SymMarker)
                    {
                        bref.UpgradeOpen();
                        bref.Position = target;
                        break;
                    }
                }
            });
        }

        private static double FirstOpeningPos()
        {
            double pos = -1;
            Txn.Run((tr, db) =>
            {
                List<OpeningRecord> all = OpeningStore.LoadAll(tr, db);
                if (all.Count > 0) pos = all[0].PosDist;
            });
            return pos;
        }
    }
}
