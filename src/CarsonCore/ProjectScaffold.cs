#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.Geometry;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CarsonCore
{
    /// <summary>
    /// Field fix — the FILE/FLOOR STRUCTURE the AI could not plan: designing a building starts
    /// with deciding where things live (host + one DWG per floor, Stage 13), but CCPROJECT /
    /// CCFLOOR are interactive prompt flows the executor cannot drive, so every from-scratch
    /// design piled into one drawing. This is the same scaffold as those commands — manifest,
    /// stacked levels, empty floor files, xrefs side by side — as one deterministic,
    /// non-interactive call (the setup_project tool). Idempotent: existing levels/files/xrefs
    /// are reused, never duplicated; re-running with more floors adds only the new ones.
    /// </summary>
    internal static class ProjectScaffold
    {
        internal static string Run(string? projectName, int floors, string? namesCsv,
            double height, double baseX, double baseY, double spacing)
        {
            if (floors < 1 || floors > 50)
                return "error: floors must be 1..50 — pass the number of storeys the building needs";
            if (spacing < 5000)
                spacing = 40000;   // floors must not overlap side by side; a silly value gets the default
            if (height <= 0)
                height = Config.FloorToFloorHeight;

            var doc = AcadApp.DocumentManager.MdiActiveDocument;
            // ProjectDir alone is NOT an unsaved check: an unsaved drawing's db.Filename points
            // at its .dwt template — rooted, real directory — so the old guard passed and the
            // whole scaffold (manifest, floor files, xrefs) landed next to the TEMPLATE while
            // the user's geometry stayed in the host (field failure). IsSavedDwg checks what
            // actually matters: a saved .dwg on disk for the floor files to live beside.
            if (doc == null || ProjectModel.ProjectDir(doc.Database) == null
                || !ProjectModel.IsSavedDwg(doc.Database))
                return "error: the drawing is UNSAVED — it still runs on its template (" +
                       (doc == null ? "no document" : Path.GetFileName(doc.Database.Filename)) +
                       "), and the project's manifest + floor files must live NEXT TO the host " +
                       ".dwg on disk. Ask the user to File > Save As a real .dwg (its own project " +
                       "folder is best), wait for their confirmation, then call setup_project " +
                       "again. Nothing was set up.";

            string[] names = (namesCsv ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

            var sb = new StringBuilder();
            Txn.Run((tr, db) =>
            {
                ProjectManifest m = ProjectModel.Load(tr, db) ?? new ProjectManifest
                {
                    Project = string.IsNullOrWhiteSpace(projectName)
                        ? Path.GetFileNameWithoutExtension(db.Filename)
                        : projectName!.Trim(),
                    Host = Path.GetFileName(db.Filename),
                };
                List<Level> levels = BuildingModel.Load(tr, db);
                sb.AppendLine($"project '{m.Project}' — host {m.Host}:");

                int created = 0, reused = 0;
                for (int i = 0; i < floors; i++)
                {
                    Level? lvl = levels.FirstOrDefault(l => l.Index == i);
                    if (lvl != null && !string.IsNullOrEmpty(lvl.SourceFile))
                    {
                        reused++;
                        FloorEntry? fe = m.Floors.FirstOrDefault(f => f.Level == i);
                        sb.AppendLine($"  floor [{i}] '{lvl.Name}' -> {lvl.SourceFile} (already set up" +
                                      (fe != null ? $", xref @({fe.Insert.X:0},{fe.Insert.Y:0})" : "") + ")");
                        continue;
                    }

                    string name = i < names.Length ? names[i] : (i == 0 ? "Ground" : $"Level {i}");
                    Level? below = levels.Where(l => l.Index < i).OrderByDescending(l => l.Index).FirstOrDefault();
                    lvl = lvl ?? new Level
                    {
                        Index = i,
                        Name = name,
                        FFL = below != null ? below.FFL + below.Height : 0.0,
                        Height = height,
                        SlabThickness = 150.0,
                    };
                    if (i < names.Length)
                        lvl.Name = names[i];

                    string file = $"{San(m.Project)}-L{i}.dwg";
                    string? abs = ProjectModel.Resolve(db, file);
                    if (abs == null)
                    {
                        sb.AppendLine($"  floor [{i}]: could not resolve {file} — skipped");
                        continue;
                    }
                    bool newFile = !File.Exists(abs);
                    if (newFile)
                        ProjectModel.CreateEmptyDwg(abs);

                    var insert = new Point3d(baseX + i * spacing, baseY, 0);
                    if (ProjectModel.XrefOffset(tr, db, file, out Vector3d off))
                        insert = Point3d.Origin + off;   // already attached — keep its real spot
                    else
                        ProjectModel.AttachIntoHost(tr, db, abs, insert);

                    lvl.PlanOrigin = Point3d.Origin;
                    lvl.SourceFile = file;
                    BuildingModel.Upsert(tr, db, lvl);
                    levels.RemoveAll(l => l.Index == i);
                    levels.Add(lvl);
                    m.Floors.RemoveAll(f => f.Level == i);
                    m.Floors.Add(new FloorEntry
                    {
                        Level = i, Name = lvl.Name, File = file,
                        FFL = lvl.FFL, Height = lvl.Height, Insert = insert,
                    });
                    created++;
                    sb.AppendLine($"  floor [{i}] '{lvl.Name}' -> {file}" + (newFile ? " (new file)" : "") +
                                  $", xref @({insert.X:0},{insert.Y:0}), FFL {lvl.FFL:0}, h {lvl.Height:0}");
                }
                ProjectModel.Save(tr, db, m);
                sb.Append($"{created} floor(s) set up, {reused} already existed. Draw each floor's plan " +
                          "OVER ITS XREF SPOT (host coordinates near the insert above) — the drawing tools " +
                          "route it into that floor's FILE automatically; an empty floor claims a 24 m " +
                          "square around its insert until real walls exist. Work floor by floor: shell, " +
                          "partitions with a corridor spine, doors, detect_rooms, analyze_circulation.");
            });
            return sb.ToString();
        }

        /// <summary>File-name-safe project name (same rule as CCPROJECT).</summary>
        private static string San(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '-');
            return sb.Length == 0 ? "project" : sb.ToString();
        }
    }
}
